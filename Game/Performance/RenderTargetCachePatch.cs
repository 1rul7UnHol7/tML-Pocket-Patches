using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Light;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Reduces redundant offscreen world RenderTarget rebuilds (<c>RenderTiles</c>,
/// <c>RenderTiles2</c>, <c>RenderWalls</c>, <c>RenderBackground</c>, <c>RenderWater</c>,
/// <c>RenderBlack</c>) across all Android devices:
/// 1. Skips rebuilding offscreen targets that are provably 100% empty/transparent in the
///    padded viewport once cleared once (zero visual difference).
/// 2. Paces the background <c>Main.renderCount</c> round-robin refresh when paused or when
///    the camera stays safely inside <c>Main.offScreenRange</c>, while leaving Terraria's
///    own camera-edge overflow checks and <c>Main.renderNow</c> / tile-edit rebuilds intact.
/// </summary>
public static class RenderTargetCachePatch
{
    private const int ExtraScanMarginPixels = 64;
    private const int EmptyRecheckFrameInterval = 4;
    private const float EmptyRecheckMovePixelsSq = 64f * 64f;
    internal const int PhaseTilesMask = 1 << 0;
    internal const int PhaseWallsMask = 1 << 1;
    internal const int PhaseBgWaterMask = 1 << 2;
    internal const int PhaseBlackMask = 1 << 3;
    internal const int AllPhasesMask = PhaseTilesMask | PhaseWallsMask | PhaseBgWaterMask | PhaseBlackMask;

    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);
    private delegate void MainNoArgOrig(Main main);
    private delegate void MainNoArgHook(MainNoArgOrig orig, Main main);
    private delegate void InitTargets2Orig(Main main, int width, int height);
    private delegate void InitTargets2Hook(InitTargets2Orig orig, Main main, int width, int height);
    private delegate void SquareFrameOrig(int i, int j, bool resetFrame);
    private delegate void SquareFrameHook(SquareFrameOrig orig, int i, int j, bool resetFrame);

    private readonly record struct ViewportScan(bool HasTiles, bool HasWalls, bool HasLiquid, bool IsAboveSurface);

    private static int _cadence;
    private static bool _thermalCadenceStepDown;
    private static Func<int>? _getGovernorState;
    private static int _cadenceCounter;
    private static bool _hasBuiltWorldTargets;
    private static int _dirtyPhaseMask;
    private static int _worldTileMutationEpoch;
    private static bool _waterCleanEmpty;
    private static bool _bgCleanEmpty;
    private static bool _wallCleanEmpty;
    private static bool _blackCleanEmpty;
    private static bool _allowWaterEmptySkip = true;
    private static bool _allowBgEmptySkip = true;
    private static bool _allowWallEmptySkip = true;
    private static bool _allowBlackEmptySkip = true;
    private static bool _allowRoundRobinParking = true;
    private static bool _bgNeedsNonSubworldGuard;
    private static bool _bgNeedsCalamityLayerGuard;
    private static PropertyInfo? _subworldCurrentProp;
    private static FieldInfo? _calamityOnBeforeAllTilesField;
    private static FieldInfo? _calamityOnDrawLayerField;
    private static FieldInfo? _calamityOnDrawLayerLateField;
    private static LightMode _lastLightMode;
    private static bool _hasLastState;
    private static Vector2 _lastScreenPos;
    private static Vector2 _lastZoom;
    private static int _lastOffScreenRange;
    private static int _scanFrameId;
    private static int _lastScanFrameId = -1;
    private static int _lastEmptyRecheckFrame = -EmptyRecheckFrameInterval;
    private static Vector2 _lastEmptyRecheckPos;
    private static bool _hasTileRectCache;
    private static int _cachedTileMutationEpoch;
    private static uint _cachedScanTick;
    private static int _cachedFirstX;
    private static int _cachedLastX;
    private static int _cachedFirstY;
    private static int _cachedLastY;
    private static bool _cachedShimmerActive;
    private static ViewportScan _cachedScan;
    private static int _forcedRenderNowCount;
    private static int _backbufferRestoreMatches;
    internal static string BackBufferRestoreStatus => _backbufferRestoreMatches > 0 ? "on" : "off";

    private static readonly string[] CleanEmptyMaskLabels =
    {
        "0", "w", "b", "wb", "l", "wl", "bl", "wbl",
        "k", "wk", "bk", "wbk", "lk", "wlk", "blk", "wblk"
    };

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetCount")]
    private static extern ref int DeviceRenderTargetCountRef(GraphicsDevice device);

    private static readonly bool HasRenderTargetCountField =
        typeof(GraphicsDevice).GetField("renderTargetCount", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is not null;

    internal static bool IsWaterCleanEmpty => _waterCleanEmpty;
    internal static bool IsBackgroundCleanEmpty => _bgCleanEmpty;
    internal static bool IsWallCleanEmpty => _wallCleanEmpty;
    internal static bool IsBlackCleanEmpty => _blackCleanEmpty;
    internal static bool AllowRoundRobinParking => _allowRoundRobinParking;
    internal static bool IsRoundRobinManaged => _cadence > 0;
    internal static bool RebuildRequiredThisFrame { get; private set; }
    internal static int CurrentCleanEmptyMask =>
        (_wallCleanEmpty ? 1 : 0) |
        (_bgCleanEmpty ? 2 : 0) |
        (_waterCleanEmpty ? 4 : 0) |
        (_blackCleanEmpty ? 8 : 0);

    internal static int ConsumeForcedRenderNowCount() =>
        Interlocked.Exchange(ref _forcedRenderNowCount, 0);

    internal static string FormatCleanEmptyMask(int mask) =>
        CleanEmptyMaskLabels[mask & 0xF];

    /// <summary>
    /// Set by <c>SectionsAheadPatch</c> while pre-framing offscreen sections so offscreen
    /// <c>WorldGen.SquareTileFrame</c>/<c>SquareWallFrame</c> calls do not mark the visible viewport dirty.
    /// </summary>
    internal static volatile bool SuppressOffscreenFrameDirty;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config, Func<int>? getGovernorState = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        int cadence = config.RenderTargetCadence;
        if (cadence <= 0)
        {
            ResetState();
            return created;
        }

        _cadence = Math.Clamp(cadence, PerfConfig.MinRenderTargetCadence, PerfConfig.MaxRenderTargetCadence);
        _thermalCadenceStepDown = string.Equals(config.EffectiveThermalStepDownMode, PerfConfig.ThermalModeOn, StringComparison.Ordinal);
        _getGovernorState = getGovernorState;
        ResetTransientState();
        DetectExternalTargetDrawHooks();

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.rendertargets", priority: 850);
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "DoDraw", typeof(GameTime)),
                (DoDrawHook)OnMainDoDraw,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "RenderWater"),
                (MainNoArgHook)OnRenderWater,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "RenderBackground"),
                (MainNoArgHook)OnRenderBackground,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "RenderWalls"),
                (MainNoArgHook)OnRenderWalls,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "RenderBlack"),
                (MainNoArgHook)OnRenderBlack,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "InitTargets"),
                (MainNoArgHook)OnTargetsReset,
                hookOrder));
            MethodInfo? initTargets2 = typeof(Main).GetMethod(
                "InitTargets",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(int), typeof(int) },
                null);
            if (initTargets2 is not null)
            {
                created.Add(new Hook(
                    initTargets2,
                    (InitTargets2Hook)OnTargetsReset2,
                    hookOrder));
            }
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "ReleaseTargets"),
                (MainNoArgHook)OnTargetsReset,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(WorldGen), "SquareTileFrame", typeof(int), typeof(int), typeof(bool)),
                (SquareFrameHook)OnSquareFrame,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(WorldGen), "SquareWallFrame", typeof(int), typeof(int), typeof(bool)),
                (SquareFrameHook)OnSquareFrame,
                hookOrder));

            int compositeSkips = InstallEmptyCompositeSkips(created, hookOrder);
            created.Insert(0, new StateResetDisposable());

            Console.WriteLine(
                $"[MobilePerfRenderTarget] Active: cadence={_cadence}, parking={(_allowRoundRobinParking ? "on" : "mod")}, " +
                $"emptySkip=(water:{(_allowWaterEmptySkip ? "on" : "mod")},bg:{(_allowBgEmptySkip ? "on" : "mod")}," +
                $"wall:{(_allowWallEmptySkip ? "on" : "mod")},black:{(_allowBlackEmptySkip ? "on" : "mod")}), " +
                $"compositeSkip={compositeSkips}/2, backbufferRestore={BackBufferRestoreStatus}.");
            return created;
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            throw;
        }
    }

    private static int InstallEmptyCompositeSkips(List<IDisposable> created, DetourConfig hookOrder)
    {
        int installed = 0;
        try
        {
            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.rendertarget.end", priority: null);
            MethodInfo? doDraw = typeof(Main).GetMethod(
                "DoDraw", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(GameTime) }, null);
            if (doDraw is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Main.DoDrawEmptyCompositeSkip",
                    doDraw,
                    TryPatchDoDrawEmptyTargets,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    installed++;
                }
            }

            MethodInfo? wallsAndBlacks = typeof(Main).GetMethod(
                "DoDraw_WallsAndBlacks", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (wallsAndBlacks is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Main.DoDrawWallsAndBlacksEmptyCompositeSkip",
                    wallsAndBlacks,
                    TryPatchWallsAndBlacksEmptyTargets,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    installed++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderTarget] compositeSkip skipped: {ex.Message}");
        }

        return installed;
    }

    private static bool TryPatchDoDrawEmptyTargets(ILContext il)
    {
        int patched = 0;
        patched += ReplaceTargetSpriteDraw(il, "backgroundTarget", nameof(DrawBackgroundTargetIfNotEmpty));
        patched += ReplaceTargetSpriteDraw(il, "waterTarget", nameof(DrawWaterTargetIfNotEmpty));
        patched += TryPatchDoDrawBackBufferRestore(il);
        return patched > 0;
    }

    // Mods such as Fargo's Souls (EridanusDeathrayRenderer, BlackHoleRenderer, etc.) bind offscreen
    // targets in Main.OnPreDraw without calling SetRenderTarget(null), relying on vanilla's per-frame
    // round-robin Render*() calls to unbind them before Main.DoDraw clears the backbuffer.
    internal static int TryPatchDoDrawBackBufferRestore(ILContext il)
    {
        _backbufferRestoreMatches = 0;
        MethodInfo? ensureMethod = typeof(RenderTargetCachePatch).GetMethod(
            nameof(EnsureBackBufferBound), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (ensureMethod is null)
        {
            return 0;
        }

        int patched = 0;
        for (int i = 0; i + 2 < il.Instrs.Count; i++)
        {
            Mono.Cecil.Cil.Instruction getGd = il.Instrs[i];
            Mono.Cecil.Cil.Instruction getBlack = il.Instrs[i + 1];
            Mono.Cecil.Cil.Instruction clear = il.Instrs[i + 2];

            if ((getGd.OpCode == CecilOpCodes.Call || getGd.OpCode == CecilOpCodes.Callvirt) &&
                getGd.Operand is MethodReference gdMr &&
                gdMr.Name == "get_GraphicsDevice" &&
                getBlack.OpCode == CecilOpCodes.Call &&
                getBlack.Operand is MethodReference blackMr &&
                blackMr.Name == "get_Black" &&
                blackMr.DeclaringType.FullName == "Microsoft.Xna.Framework.Color" &&
                clear.OpCode == CecilOpCodes.Callvirt &&
                clear.Operand is MethodReference clearMr &&
                clearMr.Name == "Clear" &&
                clearMr.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.GraphicsDevice" &&
                clearMr.Parameters.Count == 1)
            {
                il.Instrs.Insert(i + 1, Mono.Cecil.Cil.Instruction.Create(CecilOpCodes.Dup));
                il.Instrs.Insert(i + 2, Mono.Cecil.Cil.Instruction.Create(CecilOpCodes.Call, il.Import(ensureMethod)));
                patched++;
                _backbufferRestoreMatches++;
                i += 4;
            }
        }

        return patched;
    }

    internal static void EnsureBackBufferBound(GraphicsDevice? gd)
    {
        if (gd is null || gd.IsDisposed)
        {
            return;
        }

        if (HasRenderTargetCountField)
        {
            if (DeviceRenderTargetCountRef(gd) > 0)
            {
                gd.SetRenderTarget(null);
            }
        }
        else if (gd.GetRenderTargets().Length > 0)
        {
            gd.SetRenderTarget(null);
        }
    }

    private static bool TryPatchWallsAndBlacksEmptyTargets(ILContext il)
    {
        int patched = 0;
        patched += ReplaceTargetSpriteDraw(il, "blackTarget", nameof(DrawBlackTargetIfNotEmpty));
        patched += ReplaceTargetSpriteDraw(il, "wallTarget", nameof(DrawWallTargetIfNotEmpty));
        return patched > 0;
    }

    private static int ReplaceTargetSpriteDraw(ILContext il, string targetFieldName, string wrapperMethodName)
    {
        MethodInfo? wrapper = typeof(RenderTargetCachePatch).GetMethod(
            wrapperMethodName, BindingFlags.Static | BindingFlags.NonPublic);
        if (wrapper is null) return 0;

        int replaced = 0;
        var cursor = new ILCursor(il);
        while (cursor.TryGotoNext(MoveType.After, i =>
            (i.OpCode == CecilOpCodes.Ldfld || i.OpCode == CecilOpCodes.Ldsfld) &&
            i.Operand is FieldReference fr &&
            fr.Name == targetFieldName &&
            fr.DeclaringType.FullName == "Terraria.Main"))
        {
            int startIdx = cursor.Index;
            int limit = Math.Min(startIdx + 16, il.Instrs.Count);
            for (int k = startIdx; k < limit; k++)
            {
                Mono.Cecil.Cil.Instruction ins = il.Instrs[k];
                if (ins.OpCode == CecilOpCodes.Callvirt &&
                    ins.Operand is MethodReference mr &&
                    mr.Name == "Draw" &&
                    mr.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch" &&
                    mr.Parameters.Count == 3)
                {
                    ins.OpCode = CecilOpCodes.Call;
                    ins.Operand = il.Import(wrapper);
                    replaced++;
                    cursor.Index = k + 1;
                    break;
                }
            }
        }

        return replaced;
    }

    private static void DrawBackgroundTargetIfNotEmpty(SpriteBatch sb, Texture2D tex, Vector2 pos, Color color)
    {
        if (_bgCleanEmpty) return;
        sb.Draw(tex, pos, color);
    }

    private static void DrawWaterTargetIfNotEmpty(SpriteBatch sb, Texture2D tex, Vector2 pos, Color color)
    {
        if (_waterCleanEmpty) return;
        sb.Draw(tex, pos, color);
    }

    private static void DrawBlackTargetIfNotEmpty(SpriteBatch sb, Texture2D tex, Vector2 pos, Color color)
    {
        if (_blackCleanEmpty) return;
        sb.Draw(tex, pos, color);
    }

    private static void DrawWallTargetIfNotEmpty(SpriteBatch sb, Texture2D tex, Vector2 pos, Color color)
    {
        if (_wallCleanEmpty) return;
        sb.Draw(tex, pos, color);
    }

    internal static bool IsApproachingEdge(
        Vector2 screenPosition,
        Vector2 targetOrigin,
        int offScreenRange,
        float thresholdFraction = 0.45f,
        float zoomX = 1f,
        float zoomY = 1f,
        int screenWidth = 0,
        int screenHeight = 0)
    {
        if (offScreenRange <= 0)
        {
            return false;
        }

        float centerX = targetOrigin.X + offScreenRange;
        float centerY = targetOrigin.Y + offScreenRange;
        float dx = Math.Abs(screenPosition.X - centerX);
        float dy = Math.Abs(screenPosition.Y - centerY);

        float marginX = offScreenRange;
        float marginY = offScreenRange;
        if (screenWidth > 0 && zoomX > 0f && zoomX < 1f)
        {
            float safeZoomX = Math.Max(zoomX, 0.1f);
            marginX -= screenWidth * (1f / safeZoomX - 1f) * 0.5f;
        }
        if (screenHeight > 0 && zoomY > 0f && zoomY < 1f)
        {
            float safeZoomY = Math.Max(zoomY, 0.1f);
            marginY -= screenHeight * (1f / safeZoomY - 1f) * 0.5f;
        }

        bool hitX = marginX <= 0f ? dx > 1f : dx >= marginX * thresholdFraction;
        bool hitY = marginY <= 0f ? dy > 1f : dy >= marginY * thresholdFraction;
        return hitX || hitY;
    }

    internal static bool IsAnyTargetApproachingEdge(
        Vector2 screenPosition,
        int offScreenRange,
        Vector2 sceneTilePos,
        Vector2 sceneTile2Pos,
        Vector2 sceneWallPos,
        bool wallCleanEmpty,
        Vector2 sceneBackgroundPos,
        bool bgCleanEmpty,
        Vector2 sceneWaterPos,
        bool waterCleanEmpty,
        float thresholdFraction = 0.45f,
        float zoomX = 1f,
        float zoomY = 1f,
        int screenWidth = 0,
        int screenHeight = 0)
    {
        return IsApproachingEdge(screenPosition, sceneTilePos, offScreenRange, thresholdFraction, zoomX, zoomY, screenWidth, screenHeight) ||
               IsApproachingEdge(screenPosition, sceneTile2Pos, offScreenRange, thresholdFraction, zoomX, zoomY, screenWidth, screenHeight) ||
               (!wallCleanEmpty && IsApproachingEdge(screenPosition, sceneWallPos, offScreenRange, thresholdFraction, zoomX, zoomY, screenWidth, screenHeight)) ||
               (!bgCleanEmpty && IsApproachingEdge(screenPosition, sceneBackgroundPos, offScreenRange, thresholdFraction, zoomX, zoomY, screenWidth, screenHeight)) ||
               (!waterCleanEmpty && IsApproachingEdge(screenPosition, sceneWaterPos, offScreenRange, thresholdFraction, zoomX, zoomY, screenWidth, screenHeight));
    }

    internal static void NotifyWorldTilesMutated(bool includeLiquid = true)
    {
        unchecked
        {
            _worldTileMutationEpoch++;
        }

        _dirtyPhaseMask |= AllPhasesMask;
        _hasTileRectCache = false;
        _lastEmptyRecheckFrame = _scanFrameId - EmptyRecheckFrameInterval;
        if (includeLiquid)
        {
            _lastScanFrameId = -1;
        }
    }

    internal static int ComputeEmptyTransitionDirtyMask(
        bool waterCleanEmpty,
        bool bgCleanEmpty,
        bool wallCleanEmpty,
        bool blackCleanEmpty,
        bool hasTiles,
        bool hasWalls,
        bool hasLiquid,
        bool isAboveSurface)
    {
        int mask = 0;
        if (wallCleanEmpty && hasWalls)
        {
            mask |= PhaseWallsMask;
        }

        if ((waterCleanEmpty && hasLiquid) || (bgCleanEmpty && (!isAboveSurface || hasLiquid)))
        {
            mask |= PhaseBgWaterMask;
        }

        if (blackCleanEmpty && (hasTiles || hasWalls || !isAboveSurface))
        {
            mask |= PhaseBlackMask;
        }

        return mask;
    }

    internal static int ClearRenderedPhase(int dirtyPhaseMask, int renderCount)
    {
        if (renderCount is >= 0 and <= 3)
        {
            return dirtyPhaseMask & ~(1 << renderCount);
        }

        return dirtyPhaseMask;
    }

    internal static bool CanReuseViewportTileScanCache(
        bool hasTileRectCache,
        int dirtyPhaseMask,
        int cachedEpoch,
        int currentEpoch,
        int netMode,
        int numLiquid,
        uint cachedTick,
        uint currentTick)
    {
        if (!hasTileRectCache || dirtyPhaseMask != 0 || cachedEpoch != currentEpoch)
        {
            return false;
        }

        // Direct Main.tile edits in single-player do not always bump the mutation
        // epoch. A short TTL keeps the cache useful while guaranteeing visibility.
        return unchecked(currentTick - cachedTick) < 15u && (netMode == 1 || numLiquid == 0);
    }

    internal static bool HasZoomOrRangeChanged(
        Vector2 currentZoom,
        Vector2 lastZoom,
        int currentOffScreenRange,
        int lastOffScreenRange) =>
        Math.Abs(currentZoom.X - lastZoom.X) > 0.001f ||
        Math.Abs(currentZoom.Y - lastZoom.Y) > 0.001f ||
        currentOffScreenRange != lastOffScreenRange;

    internal static bool ShouldParkRoundRobin(
        int cadence,
        bool isPaused,
        bool hasBuiltWorldTargets,
        bool worldDirty,
        bool cameraJumped,
        bool modeChanged,
        int counter,
        bool approachingEdge = false)
    {
        if (!hasBuiltWorldTargets || worldDirty || cameraJumped || modeChanged || approachingEdge)
        {
            return false;
        }

        if (isPaused)
        {
            return true;
        }

        if (cadence <= 1)
        {
            return false;
        }

        return (counter % cadence) != 0;
    }

    private static void OnMainDoDraw(DoDrawOrig orig, Main main, GameTime gameTime)
    {
        if (Main.dedServ || Main.gameMenu || Main.drawSkip || Main.drawToScreen || !Main.targetSet)
        {
            if (Main.gameMenu || Main.drawToScreen || !Main.targetSet)
            {
                ResetTransientState();
            }

            orig(main, gameTime);
            return;
        }

        _scanFrameId++;

        Vector2 currentZoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
        int currentOffScreenRange = Main.offScreenRange;

        if (Main.renderNow)
        {
            Interlocked.Increment(ref _forcedRenderNowCount);
            ClearEmptyFlags();
            _dirtyPhaseMask = 0;
            _hasBuiltWorldTargets = true;
            _lastScreenPos = Main.screenPosition;
            _lastLightMode = Lighting.Mode;
            _lastZoom = currentZoom;
            _lastOffScreenRange = currentOffScreenRange;
            _hasLastState = true;
            orig(main, gameTime);
            return;
        }

        bool cameraJumped = _hasLastState &&
            Vector2.DistanceSquared(Main.screenPosition, _lastScreenPos) > 128f * 128f;
        bool modeChanged = _hasLastState && Lighting.Mode != _lastLightMode;
        bool zoomOrRangeChanged = _hasLastState &&
            HasZoomOrRangeChanged(currentZoom, _lastZoom, currentOffScreenRange, _lastOffScreenRange);
        if (cameraJumped || modeChanged || zoomOrRangeChanged)
        {
            ClearEmptyFlags();
            _dirtyPhaseMask |= AllPhasesMask;
            _hasTileRectCache = false;
        }

        // If any previously-empty target now has visible content in the padded viewport,
        // mark that target's renderCount phase dirty so round-robin does not park until it runs.
        // Throttle full-viewport scans during continuous surface/sky flight (64px is well inside
        // Main.offScreenRange = 192px) so empty sky targets do not scan ~15k tiles every frame.
        if (_waterCleanEmpty || _bgCleanEmpty || _wallCleanEmpty || _blackCleanEmpty)
        {
            bool shouldRecheckEmpty = _dirtyPhaseMask != 0 ||
                cameraJumped ||
                modeChanged ||
                (_scanFrameId - _lastEmptyRecheckFrame) >= EmptyRecheckFrameInterval ||
                Vector2.DistanceSquared(Main.screenPosition, _lastEmptyRecheckPos) >= EmptyRecheckMovePixelsSq;
            if (shouldRecheckEmpty)
            {
                _lastEmptyRecheckFrame = _scanFrameId;
                _lastEmptyRecheckPos = Main.screenPosition;
                ViewportScan scan = GetCurrentViewportScan();
                int transitionMask = ComputeEmptyTransitionDirtyMask(
                    _waterCleanEmpty,
                    _bgCleanEmpty,
                    _wallCleanEmpty,
                    _blackCleanEmpty,
                    scan.HasTiles,
                    scan.HasWalls,
                    scan.HasLiquid,
                    scan.IsAboveSurface);
                if (transitionMask != 0)
                {
                    _dirtyPhaseMask |= transitionMask;
                }
            }
        }

        int savedRenderCount = -1;
        bool parked = false;
        RebuildRequiredThisFrame = false;
        if (Main.renderCount is >= 0 and <= 3)
        {
            bool approachingEdge = _hasBuiltWorldTargets && !Main.gamePaused &&
                IsAnyTargetApproachingEdge(
                    Main.screenPosition,
                    Main.offScreenRange,
                    Main.sceneTilePos,
                    Main.sceneTile2Pos,
                    Main.sceneWallPos,
                    _wallCleanEmpty,
                    Main.sceneBackgroundPos,
                    _bgCleanEmpty,
                    Main.sceneWaterPos,
                    _waterCleanEmpty,
                    zoomX: currentZoom.X,
                    zoomY: currentZoom.Y,
                    screenWidth: Main.screenWidth,
                    screenHeight: Main.screenHeight);
            int effectiveCadence = _cadence;
            if (_thermalCadenceStepDown && _getGovernorState is not null && _getGovernorState() >= 2)
            {
                effectiveCadence = Math.Min(PerfConfig.MaxRenderTargetCadence, effectiveCadence + 1);
            }

            bool hasDirtyPhase = _dirtyPhaseMask != 0;
            int counter = Main.gamePaused ? 1 : ++_cadenceCounter;
            if (_allowRoundRobinParking &&
                ShouldParkRoundRobin(effectiveCadence, Main.gamePaused, _hasBuiltWorldTargets, hasDirtyPhase, cameraJumped, modeChanged, counter, approachingEdge))
            {
                savedRenderCount = Main.renderCount;
                Main.renderCount = -1;
                parked = true;
            }
            else
            {
                RebuildRequiredThisFrame = !_hasBuiltWorldTargets || hasDirtyPhase || cameraJumped || modeChanged || approachingEdge;
                _dirtyPhaseMask = ClearRenderedPhase(_dirtyPhaseMask, Main.renderCount);
            }
        }

        _lastScreenPos = Main.screenPosition;
        _lastLightMode = Lighting.Mode;
        _lastZoom = currentZoom;
        _lastOffScreenRange = currentOffScreenRange;
        _hasLastState = true;

        try
        {
            orig(main, gameTime);
        }
        finally
        {
            RebuildRequiredThisFrame = false;
            if (parked && savedRenderCount >= 0 && Main.renderCount <= 0)
            {
                Main.renderCount = savedRenderCount;
            }

            if (!_hasBuiltWorldTargets && Main.targetSet && !Main.gameMenu)
            {
                _hasBuiltWorldTargets = true;
            }
        }
    }

    internal static void ReleaseIdleCachedTargetsHint()
    {
        // Mark clean-empty flags so cached targets do not trigger extra rebuilds during critical trim,
        // and request tile paint cache trim if safe when in menu/paused.
        if (Main.gameMenu || Main.gamePaused)
        {
            ClearEmptyFlags();
        }
    }

    private static void OnRenderWater(MainNoArgOrig orig, Main main)
    {
        if (!_allowWaterEmptySkip || IsForcedOrInactive())
        {
            _waterCleanEmpty = false;
            orig(main);
            return;
        }

        ViewportScan scan = GetCurrentViewportScan();
        if (!scan.HasLiquid)
        {
            if (_waterCleanEmpty)
            {
                return;
            }

            orig(main);
            _waterCleanEmpty = true;
            return;
        }

        _waterCleanEmpty = false;
        orig(main);
    }

    private static void OnRenderBackground(MainNoArgOrig orig, Main main)
    {
        if (!_allowBgEmptySkip ||
            IsForcedOrInactive() ||
            (_bgNeedsNonSubworldGuard && IsInsideSubworld()) ||
            (_bgNeedsCalamityLayerGuard && HasCalamityBeforeAllTilesSubscribers()))
        {
            _bgCleanEmpty = false;
            orig(main);
            return;
        }

        ViewportScan scan = GetCurrentViewportScan();
        if (scan.IsAboveSurface && !scan.HasLiquid)
        {
            if (_bgCleanEmpty)
            {
                return;
            }

            orig(main);
            _bgCleanEmpty = true;
            return;
        }

        _bgCleanEmpty = false;
        orig(main);
    }

    private static void OnRenderWalls(MainNoArgOrig orig, Main main)
    {
        if (!_allowWallEmptySkip || IsForcedOrInactive())
        {
            _wallCleanEmpty = false;
            orig(main);
            return;
        }

        ViewportScan scan = GetCurrentViewportScan();
        if (!scan.HasWalls)
        {
            if (_wallCleanEmpty)
            {
                return;
            }

            orig(main);
            _wallCleanEmpty = true;
            return;
        }

        _wallCleanEmpty = false;
        orig(main);
    }

    private static void OnRenderBlack(MainNoArgOrig orig, Main main)
    {
        if (!_allowBlackEmptySkip || IsForcedOrInactive())
        {
            _blackCleanEmpty = false;
            orig(main);
            return;
        }

        ViewportScan scan = GetCurrentViewportScan();
        if (scan.IsAboveSurface && !scan.HasTiles && !scan.HasWalls)
        {
            if (_blackCleanEmpty)
            {
                return;
            }

            orig(main);
            _blackCleanEmpty = true;
            return;
        }

        _blackCleanEmpty = false;
        orig(main);
    }

    private static void OnTargetsReset(MainNoArgOrig orig, Main main)
    {
        ResetTransientState();
        orig(main);
    }

    private static void OnTargetsReset2(InitTargets2Orig orig, Main main, int width, int height)
    {
        ResetTransientState();
        orig(main, width, height);
    }

    private static void OnSquareFrame(SquareFrameOrig orig, int i, int j, bool resetFrame)
    {
        if (!SuppressOffscreenFrameDirty)
        {
            unchecked
            {
                _worldTileMutationEpoch++;
            }
            _dirtyPhaseMask |= AllPhasesMask;
            _hasTileRectCache = false;
        }
        orig(i, j, resetFrame);
    }

    private static bool IsForcedOrInactive() =>
        Main.dedServ || Main.gameMenu || Main.drawToScreen || !Main.targetSet || Main.renderNow || Main.renderCount == 99;

    private static ViewportScan GetCurrentViewportScan()
    {
        if (_lastScanFrameId == _scanFrameId)
        {
            return _cachedScan;
        }

        _lastScanFrameId = _scanFrameId;
        int maxW = Math.Min(Main.maxTilesX, Main.tile.Width);
        int maxH = Math.Min(Main.maxTilesY, Main.tile.Height);
        if (maxW <= 0 || maxH <= 0 || Main.screenWidth <= 0 || Main.screenHeight <= 0)
        {
            _cachedScan = new ViewportScan(true, true, true, false);
            return _cachedScan;
        }

        int padPx = Math.Max(0, Main.offScreenRange) + ExtraScanMarginPixels;
        float viewLeft = Main.screenPosition.X;
        float viewTop = Main.screenPosition.Y;
        float viewRight = viewLeft + Main.screenWidth;
        float viewBottom = viewTop + Main.screenHeight;
        if (Main.Camera is not null)
        {
            Vector2 sp = Main.Camera.ScaledPosition;
            Vector2 ss = Main.Camera.ScaledSize;
            if (ss.X > 0f && ss.Y > 0f)
            {
                if (sp.X < viewLeft) viewLeft = sp.X;
                if (sp.Y < viewTop) viewTop = sp.Y;
                if (sp.X + ss.X > viewRight) viewRight = sp.X + ss.X;
                if (sp.Y + ss.Y > viewBottom) viewBottom = sp.Y + ss.Y;
            }
        }

        // Expand for zoom-out mods (e.g. BetterZoom) even when Camera.ScaledSize lags behind Zoom.
        Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
        if (zoom.X > 0.05f && zoom.X < 1f)
        {
            float extraX = Main.screenWidth * (1f / zoom.X - 1f) * 0.5f;
            float zLeft = Main.screenPosition.X - extraX;
            float zRight = Main.screenPosition.X + Main.screenWidth + extraX;
            if (zLeft < viewLeft) viewLeft = zLeft;
            if (zRight > viewRight) viewRight = zRight;
        }
        if (zoom.Y > 0.05f && zoom.Y < 1f)
        {
            float extraY = Main.screenHeight * (1f / zoom.Y - 1f) * 0.5f;
            float zTop = Main.screenPosition.Y - extraY;
            float zBottom = Main.screenPosition.Y + Main.screenHeight + extraY;
            if (zTop < viewTop) viewTop = zTop;
            if (zBottom > viewBottom) viewBottom = zBottom;
        }

        int firstX = Math.Clamp((int)((viewLeft - padPx) / 16f), 0, maxW - 1);
        int lastX = Math.Clamp((int)((viewRight + padPx) / 16f) + 1, firstX, maxW - 1);
        int firstY = Math.Clamp((int)((viewTop - padPx) / 16f), 0, maxH - 1);
        int lastY = Math.Clamp((int)((viewBottom + padPx) / 16f) + 1, firstY, maxH - 1);
        bool shimmerActive = Main.shimmerAlpha > 0f;

        if (CanReuseViewportTileScanCache(
                _hasTileRectCache,
                _dirtyPhaseMask,
                _cachedTileMutationEpoch,
                _worldTileMutationEpoch,
                Main.netMode,
                Liquid.numLiquid,
                _cachedScanTick,
                Main.GameUpdateCount) &&
            firstX == _cachedFirstX &&
            lastX == _cachedLastX &&
            firstY == _cachedFirstY &&
            lastY == _cachedLastY &&
            shimmerActive == _cachedShimmerActive)
        {
            return _cachedScan;
        }

        bool hasTiles = false;
        bool hasWalls = false;
        bool hasLiquid = false;
        Tilemap tiles = Main.tile;

        if (NativeRenderKernels.TryGetTileDataPointers(tiles.Width, tiles.Height, out NativeRenderKernels.TileDataPointers td))
        {
            unsafe
            {
                uint flags = NativeRenderKernels.ScanViewportTiles(
                    td.TileStates,
                    td.WallTypes,
                    td.Liquids,
                    tiles.Height,
                    firstX,
                    lastX,
                    firstY,
                    lastY,
                    stopWhenAnyLiquid: 1);
                if (flags != NativeRenderKernels.ViewportScanError)
                {
                    hasTiles = (flags & NativeRenderKernels.ViewportFlagHasTiles) != 0u;
                    hasWalls = (flags & NativeRenderKernels.ViewportFlagHasWalls) != 0u;
                    hasLiquid = (flags & (NativeRenderKernels.ViewportFlagHasNormalLiquid | NativeRenderKernels.ViewportFlagHasShimmerLiquid)) != 0u;
                    goto ScanDone;
                }
            }
        }

        for (int x = firstX; x <= lastX; x++)
        {
            for (int y = firstY; y <= lastY; y++)
            {
                Tile tile = tiles[x, y];
                if (!hasTiles && tile.HasTile)
                {
                    hasTiles = true;
                }

                if (!hasWalls && tile.WallType > 0)
                {
                    hasWalls = true;
                }

                if (!hasLiquid && tile.LiquidAmount > 0)
                {
                    hasLiquid = true;
                }

                if (hasTiles && hasWalls && hasLiquid)
                {
                    goto ScanDone;
                }
            }
        }

    ScanDone:
        bool isAboveSurface = Main.worldSurface > 0 &&
            !shimmerActive &&
            (viewBottom + padPx) < (float)((Main.worldSurface - 2.0) * 16.0);

        _cachedFirstX = firstX;
        _cachedLastX = lastX;
        _cachedFirstY = firstY;
        _cachedLastY = lastY;
        _cachedShimmerActive = shimmerActive;
        _cachedTileMutationEpoch = _worldTileMutationEpoch;
        _cachedScanTick = Main.GameUpdateCount;
        _hasTileRectCache = true;
        _cachedScan = new ViewportScan(hasTiles, hasWalls, hasLiquid, isAboveSurface);
        return _cachedScan;
    }

    internal static bool TryGetCachedViewportHasLiquid(Rectangle drawArea, out bool hasLiquid)
    {
        if (_lastScanFrameId != _scanFrameId ||
            !CanReuseViewportTileScanCache(
                _hasTileRectCache,
                _dirtyPhaseMask,
                _cachedTileMutationEpoch,
                _worldTileMutationEpoch,
                Main.netMode,
                Liquid.numLiquid,
                _cachedScanTick,
                Main.GameUpdateCount))
        {
            hasLiquid = true;
            return false;
        }

        int reqFirstX = Math.Max(0, drawArea.X - 2);
        int reqFirstY = Math.Max(0, drawArea.Y - 2);
        int reqLastX = Math.Min(Main.maxTilesX - 1, drawArea.X + drawArea.Width + 1);
        int reqLastY = Math.Min(Main.maxTilesY - 1, drawArea.Y + drawArea.Height + 1);

        if (_cachedFirstX <= reqFirstX &&
            _cachedLastX >= reqLastX &&
            _cachedFirstY <= reqFirstY &&
            _cachedLastY >= reqLastY)
        {
            hasLiquid = _cachedScan.HasLiquid;
            return true;
        }

        hasLiquid = true;
        return false;
    }

    private static void ClearEmptyFlags()
    {
        _waterCleanEmpty = false;
        _bgCleanEmpty = false;
        _wallCleanEmpty = false;
        _blackCleanEmpty = false;
    }

    private static void ResetTransientState()
    {
        _cadenceCounter = 0;
        _hasBuiltWorldTargets = false;
        _dirtyPhaseMask = 0;
        _worldTileMutationEpoch = 0;
        _cachedTileMutationEpoch = 0;
        _cachedScanTick = 0;
        _hasLastState = false;
        _lastScreenPos = Vector2.Zero;
        _lastLightMode = default;
        _lastZoom = Vector2.One;
        _lastOffScreenRange = 0;
        _lastScanFrameId = -1;
        _lastEmptyRecheckFrame = -EmptyRecheckFrameInterval;
        _lastEmptyRecheckPos = Vector2.Zero;
        _hasTileRectCache = false;
        SuppressOffscreenFrameDirty = false;
        ClearEmptyFlags();
    }

    internal static void DetectExternalTargetDrawHooks()
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        _bgNeedsNonSubworldGuard = false;
        _bgNeedsCalamityLayerGuard = false;
        _subworldCurrentProp = null;
        _calamityOnBeforeAllTilesField = null;
        _calamityOnDrawLayerField = null;
        _calamityOnDrawLayerLateField = null;

        static bool HasUnhandledHooks(Type type, string name, Func<string, bool>? allowSource, params Type[] paramTypes)
        {
            MethodInfo? m = paramTypes.Length == 0
                ? type.GetMethod(name, any, null, Type.EmptyTypes, null)
                : type.GetMethod(name, any, null, paramTypes, null);
            if (m is null) return false;
            IlInspectionResult info = IlConflictGuard.Inspect(m);
            foreach (string src in info.ExternalILHookSources)
            {
                if (allowSource is null || !allowSource(src)) return true;
            }
            foreach (string src in info.ExternalDetourSources)
            {
                if (allowSource is null || !allowSource(src)) return true;
            }
            return false;
        }

        _allowWaterEmptySkip =
            !HasUnhandledHooks(typeof(Main), "RenderWater", null) &&
            !HasUnhandledHooks(typeof(Main), "DrawWaters",
                static src => src.StartsWith("NoxusBoss:NoxusBoss.Core.World.TileDisabling.TileDisablingSystem.DisableWaterRendering", StringComparison.Ordinal),
                typeof(bool));

        bool AllowBgSource(string src)
        {
            if (src.StartsWith("NoxusBoss:NoxusBoss.Core.World.TileDisabling.TileDisablingSystem.", StringComparison.Ordinal) ||
                src.StartsWith("NoxusBoss:NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.NamelessDeitySkyScene.", StringComparison.Ordinal) ||
                src.StartsWith("CalamityMod:CalamityMod.Backgrounds.SunkenSeaBurrowsBG.", StringComparison.Ordinal))
            {
                return true;
            }

            if (src.StartsWith("SubworldLibrary:", StringComparison.Ordinal))
            {
                _bgNeedsNonSubworldGuard = true;
                return true;
            }

            if (src.StartsWith("CalamityMod:CalamityMod.Systems.Graphic.GeneralDrawLayerSystem.", StringComparison.Ordinal))
            {
                _bgNeedsCalamityLayerGuard = true;
                return true;
            }

            return false;
        }

        _allowBgEmptySkip =
            !HasUnhandledHooks(typeof(Main), "RenderBackground", null) &&
            !HasUnhandledHooks(typeof(Main), "DrawBackground", AllowBgSource) &&
            !HasUnhandledHooks(typeof(Main), "DrawUnderworldBackground",
                static src => src.StartsWith("NoxusBoss:NoxusBoss.Core.World.TileDisabling.TileDisablingSystem.", StringComparison.Ordinal),
                typeof(bool)) &&
            !HasUnhandledHooks(typeof(Main), "DrawBackgroundBlackFill", AllowBgSource);

        if (_allowBgEmptySkip && _bgNeedsNonSubworldGuard)
        {
            if (Terraria.ModLoader.ModLoader.TryGetMod("SubworldLibrary", out Terraria.ModLoader.Mod? subworldMod))
            {
                _subworldCurrentProp = subworldMod.Code.GetType("SubworldLibrary.SubworldSystem", false)
                    ?.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            if (_subworldCurrentProp is null)
            {
                _allowBgEmptySkip = false;
            }
        }

        if (_allowBgEmptySkip && _bgNeedsCalamityLayerGuard)
        {
            if (Terraria.ModLoader.ModLoader.TryGetMod("CalamityMod", out Terraria.ModLoader.Mod? calMod))
            {
                Type? gdl = calMod.Code.GetType("CalamityMod.Systems.Graphic.GeneralDrawLayerSystem", false);
                const BindingFlags staticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                _calamityOnBeforeAllTilesField = gdl?.GetField("OnBeforeAllTiles", staticAny);
                _calamityOnDrawLayerField = gdl?.GetField("OnDrawLayer", staticAny);
                _calamityOnDrawLayerLateField = gdl?.GetField("OnDrawLayerLate", staticAny);
            }
            if (_calamityOnBeforeAllTilesField is null || _calamityOnDrawLayerField is null || _calamityOnDrawLayerLateField is null)
            {
                _allowBgEmptySkip = false;
            }
        }

        _allowWallEmptySkip =
            !HasUnhandledHooks(typeof(Main), "RenderWalls", null) &&
            !HasUnhandledHooks(typeof(Terraria.GameContent.Drawing.WallDrawing), "DrawWalls",
                static src => src.StartsWith("CalamityMod:CalamityMod.Systems.MultiVariantWallDrawingSystem.", StringComparison.Ordinal));

        _allowBlackEmptySkip =
            !HasUnhandledHooks(typeof(Main), "RenderBlack", null) &&
            !HasUnhandledHooks(typeof(Main), "DrawBlack",
                static src => src.StartsWith("CalamityMod:CalamityMod.BiomeManagers.SunkenSeaBiome.", StringComparison.Ordinal),
                typeof(bool));

        // Only disable round-robin renderCount parking when a mod hooks RenderTiles/RenderTiles2
        // (e.g. FancyLighting); wall-only hooks like SpiritReforged remain safe with rtCadence.
        _allowRoundRobinParking =
            !HasUnhandledHooks(typeof(Main), "RenderTiles", null) &&
            !HasUnhandledHooks(typeof(Main), "RenderTiles2", null);
    }

    private static bool IsInsideSubworld()
    {
        PropertyInfo? prop = _subworldCurrentProp;
        if (prop is null) return true;
        try { return prop.GetValue(null) is not null; }
        catch { return true; }
    }

    private static bool HasCalamityBeforeAllTilesSubscribers()
    {
        try
        {
            return _calamityOnBeforeAllTilesField?.GetValue(null) is not null ||
                _calamityOnDrawLayerField?.GetValue(null) is not null ||
                _calamityOnDrawLayerLateField?.GetValue(null) is not null;
        }
        catch
        {
            return true;
        }
    }

    private static void ResetState()
    {
        _cadence = 0;
        _allowWaterEmptySkip = true;
        _allowBgEmptySkip = true;
        _allowWallEmptySkip = true;
        _allowBlackEmptySkip = true;
        _allowRoundRobinParking = true;
        _bgNeedsNonSubworldGuard = false;
        _bgNeedsCalamityLayerGuard = false;
        _subworldCurrentProp = null;
        _calamityOnBeforeAllTilesField = null;
        _calamityOnDrawLayerField = null;
        _calamityOnDrawLayerLateField = null;
        Interlocked.Exchange(ref _forcedRenderNowCount, 0);
        _backbufferRestoreMatches = 0;
        ResetTransientState();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
