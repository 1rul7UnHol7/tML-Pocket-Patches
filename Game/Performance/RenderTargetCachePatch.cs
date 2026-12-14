using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Light;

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

    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);
    private delegate void MainNoArgOrig(Main main);
    private delegate void MainNoArgHook(MainNoArgOrig orig, Main main);
    private delegate void SquareFrameOrig(int i, int j, bool resetFrame);
    private delegate void SquareFrameHook(SquareFrameOrig orig, int i, int j, bool resetFrame);

    private readonly record struct ViewportScan(bool HasTiles, bool HasWalls, bool HasLiquid, bool IsAboveSurface);

    private static int _cadence;
    private static int _cadenceCounter;
    private static bool _hasBuiltWorldTargets;
    private static bool _worldDirty;
    private static bool _waterCleanEmpty;
    private static bool _bgCleanEmpty;
    private static bool _wallCleanEmpty;
    private static bool _blackCleanEmpty;
    private static bool _allowWaterEmptySkip = true;
    private static bool _allowBgEmptySkip = true;
    private static bool _allowWallEmptySkip = true;
    private static bool _allowBlackEmptySkip = true;
    private static bool _bgNeedsNonSubworldGuard;
    private static bool _bgNeedsCalamityLayerGuard;
    private static PropertyInfo? _subworldCurrentProp;
    private static FieldInfo? _calamityOnBeforeAllTilesField;
    private static FieldInfo? _calamityOnDrawLayerField;
    private static FieldInfo? _calamityOnDrawLayerLateField;
    private static LightMode _lastLightMode;
    private static bool _hasLastState;
    private static Vector2 _lastScreenPos;
    private static int _scanFrameId;
    private static int _lastScanFrameId = -1;
    private static bool _hasTileRectCache;
    private static int _cachedFirstX;
    private static int _cachedLastX;
    private static int _cachedFirstY;
    private static int _cachedLastY;
    private static bool _cachedShimmerActive;
    private static ViewportScan _cachedScan;

    /// <summary>
    /// Set by <c>SectionsAheadPatch</c> while pre-framing offscreen sections so offscreen
    /// <c>WorldGen.SquareTileFrame</c>/<c>SquareWallFrame</c> calls do not mark the visible viewport dirty.
    /// </summary>
    internal static volatile bool SuppressOffscreenFrameDirty;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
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
            created.Insert(0, new StateResetDisposable());

            Console.WriteLine(
                $"[MobilePerfRenderTarget] Active: cadence={_cadence}, emptySkip(water={_allowWaterEmptySkip},bg={_allowBgEmptySkip},wall={_allowWallEmptySkip},black={_allowBlackEmptySkip}).");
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

    internal static bool IsApproachingEdge(
        Vector2 screenPosition,
        Vector2 targetOrigin,
        int offScreenRange,
        float thresholdFraction = 0.45f)
    {
        if (offScreenRange <= 0)
        {
            return false;
        }

        float limit = offScreenRange * thresholdFraction;
        float centerX = targetOrigin.X + offScreenRange;
        float centerY = targetOrigin.Y + offScreenRange;
        return Math.Abs(screenPosition.X - centerX) >= limit ||
               Math.Abs(screenPosition.Y - centerY) >= limit;
    }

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

        if (Main.renderNow)
        {
            ClearEmptyFlags();
            _worldDirty = false;
            _hasBuiltWorldTargets = true;
            _lastScreenPos = Main.screenPosition;
            _lastLightMode = Lighting.Mode;
            _hasLastState = true;
            orig(main, gameTime);
            return;
        }

        bool cameraJumped = _hasLastState &&
            Vector2.DistanceSquared(Main.screenPosition, _lastScreenPos) > 128f * 128f;
        bool modeChanged = _hasLastState && Lighting.Mode != _lastLightMode;
        if (cameraJumped || modeChanged)
        {
            ClearEmptyFlags();
        }

        // If any previously-empty target now has visible content in the padded viewport,
        // avoid parking the round-robin so the target refreshes promptly.
        if (_waterCleanEmpty || _bgCleanEmpty || _wallCleanEmpty || _blackCleanEmpty)
        {
            ViewportScan scan = GetCurrentViewportScan();
            if ((_waterCleanEmpty && scan.HasLiquid) ||
                (_bgCleanEmpty && (!scan.IsAboveSurface || scan.HasLiquid)) ||
                (_wallCleanEmpty && scan.HasWalls) ||
                (_blackCleanEmpty && (scan.HasTiles || scan.HasWalls || !scan.IsAboveSurface)))
            {
                _worldDirty = true;
            }
        }

        int savedRenderCount = -1;
        bool parked = false;
        if (Main.renderCount is >= 0 and <= 3)
        {
            bool approachingEdge = _hasBuiltWorldTargets && !Main.gamePaused &&
                (IsApproachingEdge(Main.screenPosition, Main.sceneTilePos, Main.offScreenRange) ||
                 (!_wallCleanEmpty && IsApproachingEdge(Main.screenPosition, Main.sceneWallPos, Main.offScreenRange)));
            int counter = Main.gamePaused ? 1 : ++_cadenceCounter;
            if (ShouldParkRoundRobin(_cadence, Main.gamePaused, _hasBuiltWorldTargets, _worldDirty, cameraJumped, modeChanged, counter, approachingEdge))
            {
                savedRenderCount = Main.renderCount;
                Main.renderCount = -1;
                parked = true;
            }
            else
            {
                _worldDirty = false;
            }
        }

        _lastScreenPos = Main.screenPosition;
        _lastLightMode = Lighting.Mode;
        _hasLastState = true;

        try
        {
            orig(main, gameTime);
        }
        finally
        {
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

    private static void OnSquareFrame(SquareFrameOrig orig, int i, int j, bool resetFrame)
    {
        if (!SuppressOffscreenFrameDirty)
        {
            _worldDirty = true;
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
        int firstX = Math.Clamp((int)((Main.screenPosition.X - padPx) / 16f), 0, maxW - 1);
        int lastX = Math.Clamp((int)((Main.screenPosition.X + Main.screenWidth + padPx) / 16f) + 1, firstX, maxW - 1);
        int firstY = Math.Clamp((int)((Main.screenPosition.Y - padPx) / 16f), 0, maxH - 1);
        int lastY = Math.Clamp((int)((Main.screenPosition.Y + Main.screenHeight + padPx) / 16f) + 1, firstY, maxH - 1);
        bool shimmerActive = Main.shimmerAlpha > 0f;

        if (_hasTileRectCache &&
            !_worldDirty &&
            Liquid.numLiquid == 0 &&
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
            (Main.screenPosition.Y + Main.screenHeight + padPx) < (float)((Main.worldSurface - 2.0) * 16.0);

        _cachedFirstX = firstX;
        _cachedLastX = lastX;
        _cachedFirstY = firstY;
        _cachedLastY = lastY;
        _cachedShimmerActive = shimmerActive;
        _hasTileRectCache = true;
        _cachedScan = new ViewportScan(hasTiles, hasWalls, hasLiquid, isAboveSurface);
        return _cachedScan;
    }

    internal static bool TryGetCachedViewportHasLiquid(Rectangle drawArea, out bool hasLiquid)
    {
        if (!_hasTileRectCache || _worldDirty || Liquid.numLiquid != 0 || _lastScanFrameId != _scanFrameId)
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
        _worldDirty = false;
        _hasLastState = false;
        _lastScreenPos = Vector2.Zero;
        _lastLightMode = default;
        _lastScanFrameId = -1;
        _hasTileRectCache = false;
        SuppressOffscreenFrameDirty = false;
        ClearEmptyFlags();
    }

    private static void DetectExternalTargetDrawHooks()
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
        _bgNeedsNonSubworldGuard = false;
        _bgNeedsCalamityLayerGuard = false;
        _subworldCurrentProp = null;
        _calamityOnBeforeAllTilesField = null;
        _calamityOnDrawLayerField = null;
        _calamityOnDrawLayerLateField = null;
        ResetTransientState();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
