using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics;
using Terraria.Graphics.Effects;
using Terraria.Map;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Cuts GPU render-target bandwidth and FNA state-submission overhead across all Android devices:
/// <list type="bullet">
/// <item><c>#19 Main.DrawToMap</c>: coalesces frequent minimap tile updates so mobile TBDR GPUs
/// stop loading/storing ~10 MiB <c>PreserveContents</c> map targets every frame while still
/// flushing immediately on <c>clearMap</c>, <c>loadMap</c>, <c>mapFullscreen</c>, or large bursts.</item>
/// <item><c>#20 FilterManager.CanCapture / BeginCapture</c>: skips offscreen <c>screenTarget1</c>
/// full-screen capture passes when <c>OnPostDraw == null</c> and no active filter is actually visible.</item>
/// <item><c>#25 GraphicsDevice &amp; TileBatch</c>: fast-skips <c>ApplyState</c> when blend/depth/
/// rasterizer+RT-orientation/samplers are all clean, skips the <c>PrepareVertexBindingArray</c>
/// copy loop when <c>!vertexBuffersUpdated</c>, and skips <c>TileBatch.SortAndApplyIndexData</c>
/// sort &amp; upload when a single-texture batch already matches the identity quad index buffer.</item>
/// </list>
/// </summary>
internal static class GpuBandwidthFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int MinimapCoalesceIntervalVisible = 10;
    private const int MinimapCoalesceIntervalHidden = 45;
    private const int MinimapImmediateTileThreshold = 200;

    private delegate void MainNoArgOrig(Main self);
    private delegate void MainNoArgHook(MainNoArgOrig orig, Main self);
    private delegate void MainDoDrawOrig(Main self, GameTime gameTime);
    private delegate void MainDoDrawHook(MainDoDrawOrig orig, Main self, GameTime gameTime);

    private delegate bool FilterCanCaptureOrig(FilterManager self);
    private delegate bool FilterCanCaptureHook(FilterCanCaptureOrig orig, FilterManager self);
    private delegate void FilterBeginCaptureOrig(FilterManager self, RenderTarget2D screenTarget1, Color clearColor);
    private delegate void FilterBeginCaptureHook(FilterBeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor);

    private delegate void DeviceResetOrig(GraphicsDevice self, PresentationParameters pp, GraphicsAdapter adapter);
    private delegate void DeviceResetHook(DeviceResetOrig orig, GraphicsDevice self, PresentationParameters pp, GraphicsAdapter adapter);

    // ---- #19 Main.DrawToMap state ----
    private static bool _hasPendingMapBounds;
    private static int _pendingMapMinX;
    private static int _pendingMapMaxX;
    private static int _pendingMapMinY;
    private static int _pendingMapMaxY;
    private static int _mapThrottleCounter;

    // ---- #20 FilterManager accessors ----
    private static bool _checkLuminanceScreenModifiers;
    private static bool _checkInfernumEndCapture;
    private static bool _checkNoxusBossEndCapture;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeFilters")]
    private static extern ref LinkedList<Filter> FilterActiveListRef(FilterManager self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeFilterCount")]
    private static extern ref int FilterActiveCountRef(FilterManager self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_priorityThreshold")]
    private static extern ref EffectPriority FilterPriorityThresholdRef(FilterManager self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_filterLimit")]
    private static extern ref int FilterLimitRef(FilterManager self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_captureThisFrame")]
    private static extern ref bool FilterCaptureThisFrameRef(FilterManager self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "OnPostDraw")]
    private static extern ref Action? FilterOnPostDrawRef(FilterManager self);

    // ---- #25 GraphicsDevice accessors & cache ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "currentBlend")]
    private static extern ref BlendState? DeviceCurrentBlendRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "nextBlend")]
    private static extern ref BlendState? DeviceNextBlendRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "currentDepthStencil")]
    private static extern ref DepthStencilState? DeviceCurrentDepthRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "nextDepthStencil")]
    private static extern ref DepthStencilState? DeviceNextDepthRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modifiedSamplers")]
    private static extern ref bool[] DeviceModifiedSamplersRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modifiedVertexSamplers")]
    private static extern ref bool[] DeviceModifiedVertexSamplersRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetCount")]
    private static extern ref int DeviceRenderTargetCountRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetBindings")]
    private static extern ref RenderTargetBinding[] DeviceRenderTargetBindingsRef(GraphicsDevice dev);

    private static GraphicsDevice? _lastRasterDevice;
    internal static EffectPass? LastAppliedPass { get; private set; }

    internal static void RecordEffectPass(EffectPass pass)
    {
        LastAppliedPass = pass;
        _lastRasterDevice = null;
    }
    private static RasterizerState? _lastRasterState;
    private static CullMode _lastCullMode;
    private static FillMode _lastFillMode;
    private static bool _lastScissor;
    private static bool _lastMsaa;
    private static bool _lastRtBound;
    private static object? _lastRenderTarget;
    private static int _lastViewportHeight;
    private static Rectangle _lastScissorRectangle;

    // ---- #25 TileBatch identity index cache ----
    private sealed class TileBatchSortState
    {
        public int IdentityValidSprites;
        public DynamicIndexBuffer? LastIndexBuffer;
        public int ResetEpoch;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sortedIndexBuffer")]
    private static extern ref DynamicIndexBuffer? TileBatchSortedIndexBufferRef(TileBatch self);

    private static int _deviceResetEpoch;
    private delegate int InspectBatchDrawGroupDelegate(object group, out int firstIndex, out int firstCount);
    private static readonly ConditionalWeakTable<TileBatch, TileBatchSortState> TileBatchSortStates = new();
    private static InspectBatchDrawGroupDelegate? _inspectBatchDrawGroup;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();

        var order = new DetourConfig("app.com.tmlpocket.perf.gpubandwidth", priority: 902);

        bool mapOk = TryInstallDrawToMapCoalesce(created, order);
        bool filterOk = TryInstallFilterBypass(created, order);
        int gdHooks = InstallGraphicsDeviceFastPaths(created, order);
        bool tbSortOk = TryInstallTileBatchSortSkip(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfGpuBw] Active: mapCoalesce={(mapOk ? "on" : "off")}, " +
                $"filterBypass={(filterOk ? "on" : "off")}, " +
                $"gdState={gdHooks}/2, tileSortSkip={(tbSortOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #19: Main.DrawToMap RT thrash coalescing
    // =========================================================================

    private static bool TryInstallDrawToMapCoalesce(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawToMap = typeof(Main).GetMethod("DrawToMap", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? doDraw = typeof(Main).GetMethod("DoDraw", AnyFlags, null, new[] { typeof(GameTime) }, null);
            if (drawToMap is null || HasExternalHooks(drawToMap))
            {
                return false;
            }

            created.Add(new Hook(drawToMap, (MainNoArgHook)OnDrawToMap, order));
            if (doDraw is not null)
            {
                // Arm Main.updateMap before Main.DoDraw runs its render-target prep phase (and before
                // spriteBatch.Begin) so coalesced minimap updates flush cleanly without nested Begin/RT thrash.
                created.Add(new Hook(doDraw, (MainDoDrawHook)OnDoDrawFlushPendingMap, order));
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfGpuBw] mapCoalesce skipped: {ex.Message}");
            return false;
        }
    }

    private static readonly Action? NotifyEntityReplayDirectDraw = ResolveNotifyDirectDraw();

    private static Action? ResolveNotifyDirectDraw()
    {
        try
        {
            MethodInfo? m = typeof(PerfFixes.EntityReplayPatch).GetMethod(
                "NotifyDirectDraw",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);
            return m is not null ? (Action)Delegate.CreateDelegate(typeof(Action), m) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void OnDoDrawFlushPendingMap(MainDoDrawOrig orig, Main self, GameTime gameTime)
    {
        if (_hasPendingMapBounds && Main.mapEnabled && Main.mapReady && !Main.gameMenu)
        {
            if (Main.mapFullscreen)
            {
                _mapThrottleCounter = MinimapCoalesceIntervalHidden;
                Main.updateMap = true;
            }
            else if (Main.mapStyle != 0 && ++_mapThrottleCounter >= MinimapCoalesceIntervalVisible)
            {
                Main.updateMap = true;
            }
        }

        orig(self, gameTime);
    }

    private static void OnDrawToMap(MainNoArgOrig orig, Main self)
    {
        if (!Main.mapReady || Main.clearMap || Main.loadMap)
        {
            // Discard any stale coalesced bounds from a prior world or subworld before clearing/loading.
            _hasPendingMapBounds = false;
            _mapThrottleCounter = 0;
            orig(self);
            return;
        }

        if (!Main.mapEnabled ||
            Main.mapFullscreen ||
            MapHelper.numUpdateTile >= MinimapImmediateTileThreshold)
        {
            MergePendingMapBoundsIntoMain();
            _mapThrottleCounter = 0;
            orig(self);
            return;
        }

        int interval = Main.mapStyle == 0 ? MinimapCoalesceIntervalHidden : MinimapCoalesceIntervalVisible;
        if (_mapThrottleCounter++ < interval)
        {
            AccumulatePendingMapBounds(Main.mapMinX, Main.mapMaxX, Main.mapMinY, Main.mapMaxY);
            return;
        }

        MergePendingMapBoundsIntoMain();
        _mapThrottleCounter = 0;
        orig(self);
    }

    internal static void AccumulatePendingMapBounds(int minX, int maxX, int minY, int maxY)
    {
        if (maxX <= minX || maxY <= minY)
        {
            return;
        }

        if (!_hasPendingMapBounds)
        {
            _pendingMapMinX = minX;
            _pendingMapMaxX = maxX;
            _pendingMapMinY = minY;
            _pendingMapMaxY = maxY;
            _hasPendingMapBounds = true;
            return;
        }

        if (minX < _pendingMapMinX) _pendingMapMinX = minX;
        if (maxX > _pendingMapMaxX) _pendingMapMaxX = maxX;
        if (minY < _pendingMapMinY) _pendingMapMinY = minY;
        if (maxY > _pendingMapMaxY) _pendingMapMaxY = maxY;
    }

    private static void MergePendingMapBoundsIntoMain()
    {
        if (!_hasPendingMapBounds)
        {
            return;
        }

        int minX = _pendingMapMinX;
        int maxX = _pendingMapMaxX;
        int minY = _pendingMapMinY;
        int maxY = _pendingMapMaxY;
        _hasPendingMapBounds = false;

        int maxTilesX = Main.maxTilesX;
        int maxTilesY = Main.maxTilesY;
        if (maxTilesX > 0 && maxTilesY > 0)
        {
            if (minX < 0) minX = 0;
            if (minY < 0) minY = 0;
            if (maxX > maxTilesX) maxX = maxTilesX;
            if (maxY > maxTilesY) maxY = maxTilesY;
        }

        if (maxX <= minX || maxY <= minY)
        {
            return;
        }

        if (Main.mapMaxX <= Main.mapMinX || Main.mapMaxY <= Main.mapMinY)
        {
            Main.mapMinX = minX;
            Main.mapMaxX = maxX;
            Main.mapMinY = minY;
            Main.mapMaxY = maxY;
        }
        else
        {
            if (minX < Main.mapMinX) Main.mapMinX = minX;
            if (maxX > Main.mapMaxX) Main.mapMaxX = maxX;
            if (minY < Main.mapMinY) Main.mapMinY = minY;
            if (maxY > Main.mapMaxY) Main.mapMaxY = maxY;
        }
    }

    // =========================================================================
    // #20: FilterManager.CanCapture & BeginCapture visibility-aware bypass
    // =========================================================================

    private static bool TryInstallFilterBypass(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type fm = typeof(FilterManager);
            if (fm.GetField("_activeFilters", AnyFlags) is null ||
                fm.GetField("_activeFilterCount", AnyFlags) is null ||
                fm.GetField("_priorityThreshold", AnyFlags) is null ||
                fm.GetField("_filterLimit", AnyFlags) is null ||
                fm.GetField("_captureThisFrame", AnyFlags) is null ||
                fm.GetField("OnPostDraw", AnyFlags) is null)
            {
                return false;
            }

            MethodInfo? canCapture = fm.GetMethod(nameof(FilterManager.CanCapture), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? beginCapture = fm.GetMethod(
                nameof(FilterManager.BeginCapture), AnyFlags, null, new[] { typeof(RenderTarget2D), typeof(Color) }, null);
            MethodInfo? endCapture = fm.GetMethod(
                nameof(FilterManager.EndCapture),
                AnyFlags,
                null,
                new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                null);
            if (canCapture is null || beginCapture is null || endCapture is null ||
                HasExternalHooks(beginCapture))
            {
                return false;
            }

            IlInspectionResult canInfo = IlConflictGuard.Inspect(canCapture);
            if (canInfo.HasExternalILHooks)
            {
                return false;
            }

            if (canInfo.HasExternalDetours)
            {
                foreach (string src in canInfo.ExternalDetourSources)
                {
                    if (src != InfernumPerfPatch.NoScreenShaderCanCaptureSource)
                    {
                        return false;
                    }
                }
            }

            IlInspectionResult endInfo = IlConflictGuard.Inspect(endCapture);
            if (endInfo.HasExternalILHooks)
            {
                return false;
            }

            bool checkLuminance = false;
            bool checkInfernum = false;
            bool checkNoxusBoss = false;
            if (endInfo.HasExternalDetours)
            {
                foreach (string src in endInfo.ExternalDetourSources)
                {
                    if (src == "Luminance:Luminance.Core.Graphics.ScreenModifierManager.EndCaptureDetour" &&
                        LuminancePerfPatch.CanInspectScreenModifiers)
                    {
                        checkLuminance = true;
                    }
                    else if (src == InfernumPerfPatch.FilterCaptureEndCaptureSource &&
                             InfernumPerfPatch.CanInspectEndCapture)
                    {
                        checkInfernum = true;
                    }
                    else if (src == NoxusBossPerfPatch.ScreenShatterEndCaptureSource &&
                             NoxusBossPerfPatch.CanInspectEndCapture)
                    {
                        checkNoxusBoss = true;
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            _checkLuminanceScreenModifiers = checkLuminance;
            _checkInfernumEndCapture = checkInfernum;
            _checkNoxusBossEndCapture = checkNoxusBoss;
            created.Add(new Hook(canCapture, (FilterCanCaptureHook)OnFilterCanCapture, order));
            created.Add(new Hook(beginCapture, (FilterBeginCaptureHook)OnFilterBeginCapture, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfGpuBw] filterBypass skipped: {ex.Message}");
            return false;
        }
    }

    private static bool HasVisibleActiveFilter(FilterManager self)
    {
        if (FilterOnPostDrawRef(self) is not null)
        {
            return true;
        }

        if (_checkLuminanceScreenModifiers && LuminancePerfPatch.HasActiveScreenModifiers())
        {
            return true;
        }

        if (_checkInfernumEndCapture && InfernumPerfPatch.HasActiveEndCaptureEffects())
        {
            return true;
        }

        if (_checkNoxusBossEndCapture && NoxusBossPerfPatch.HasActiveEndCaptureEffects())
        {
            return true;
        }

        int activeCount = FilterActiveCountRef(self);
        if (activeCount <= 0)
        {
            return false;
        }

        LinkedList<Filter>? filters = FilterActiveListRef(self);
        if (filters is null || filters.Count == 0)
        {
            return false;
        }

        EffectPriority threshold = FilterPriorityThresholdRef(self);
        int limit = FilterLimitRef(self);
        int seen = 0;
        for (LinkedListNode<Filter>? node = filters.First; node is not null; node = node.Next)
        {
            Filter f = node.Value;
            if (f.GetType() != typeof(Filter))
            {
                return true;
            }

            if (f.Priority >= threshold)
            {
                seen++;
                if (seen > activeCount - limit && f.IsVisible())
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool OnFilterCanCapture(FilterCanCaptureOrig orig, FilterManager self)
    {
        if (self is null) return orig(self!);
        if (!HasVisibleActiveFilter(self)) return false;
        return orig(self);
    }

    private static void OnFilterBeginCapture(
        FilterBeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor)
    {
        if (self is not null && !HasVisibleActiveFilter(self))
        {
            FilterCaptureThisFrameRef(self) = false;
            return;
        }

        orig(self!, screenTarget1, clearColor);
    }

    // =========================================================================
    // #25: GraphicsDevice ApplyState fast skip & PrepareVertexBindingArray skip
    // =========================================================================

    private static int InstallGraphicsDeviceFastPaths(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type gdType = typeof(GraphicsDevice);
            MethodInfo? applyState = gdType.GetMethod("ApplyState", AnyFlags, null, Type.EmptyTypes, null);
            bool fieldsOk =
                gdType.GetField("currentBlend", AnyFlags) is not null &&
                gdType.GetField("nextBlend", AnyFlags) is not null &&
                gdType.GetField("currentDepthStencil", AnyFlags) is not null &&
                gdType.GetField("nextDepthStencil", AnyFlags) is not null &&
                gdType.GetField("modifiedSamplers", AnyFlags) is not null &&
                gdType.GetField("modifiedVertexSamplers", AnyFlags) is not null &&
                gdType.GetField("renderTargetCount", AnyFlags) is not null &&
                gdType.GetField("renderTargetBindings", AnyFlags)?.FieldType == typeof(RenderTargetBinding[]);

            if (applyState is not null && fieldsOk)
            {
                // FNA consumes native effect state changes inside EffectPass.Apply.
                // Never carry the previous rasterizer shortcut across that boundary.
                MethodInfo applyPass = typeof(EffectPass).GetMethod(nameof(EffectPass.Apply), Type.EmptyTypes)!;
                created.Add(new ILHook(applyPass, il =>
                {
                    var c = new ILCursor(il);
                    while (c.TryGotoNext(MoveType.Before, i => i.MatchRet()))
                    {
                        c.MoveAfterLabels();
                        c.Emit(CecilOpCodes.Ldarg_0);
                        c.Emit(CecilOpCodes.Call, il.Import(typeof(GpuBandwidthFastPathPatch).GetMethod(nameof(RecordEffectPass), AnyFlags)!));
                        c.Index++;
                    }
                }, order));

                // Patch GraphicsDevice.ApplyState itself so ALL 9 draw paths (including generic
                // DrawUserPrimitives<T> / DrawUserIndexedPrimitives<T>) stay synchronized and accelerated.
                GuardedHookResult applyRes = IlConflictGuard.TryInstallILHook(
                    "GraphicsDevice.ApplyStateFast",
                    applyState,
                    TryPatchApplyStateEntry,
                    config: order);
                if (applyRes.Hook is not null)
                {
                    created.Add(applyRes.Hook);
                    count++;

                    MethodInfo? resetMethod = gdType.GetMethod(
                        nameof(GraphicsDevice.Reset),
                        AnyFlags,
                        null,
                        new[] { typeof(PresentationParameters), typeof(GraphicsAdapter) },
                        null);
                    if (resetMethod is not null)
                    {
                        created.Add(new Hook(resetMethod, (DeviceResetHook)OnDeviceReset, order));
                    }
                }
            }

            MethodInfo? prepVb = gdType.GetMethod(
                "PrepareVertexBindingArray", AnyFlags, null, new[] { typeof(int) }, null);
            if (prepVb is not null && gdType.GetField("vertexBuffersUpdated", AnyFlags) is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "GraphicsDevice.PrepareVertexBindingArrayFast",
                    prepVb,
                    TryPatchPrepareVertexBindingArray,
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfGpuBw] gdState skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnDeviceReset(
        DeviceResetOrig orig, GraphicsDevice self, PresentationParameters pp, GraphicsAdapter adapter)
    {
        _lastRasterDevice = null;
        _lastRasterState = null;
        Interlocked.Increment(ref _deviceResetEpoch);
        orig(self, pp, adapter);
    }

    private static bool TryPatchApplyStateEntry(ILContext il)
    {
        MethodInfo? trySkip = typeof(GpuBandwidthFastPathPatch).GetMethod(nameof(TryFastSkipApplyState), AnyFlags);
        MethodInfo? recordApplied = typeof(GpuBandwidthFastPathPatch).GetMethod(nameof(RecordAppliedRasterizerState), AnyFlags);
        if (trySkip is null || recordApplied is null || il.Instrs.Count == 0)
        {
            return false;
        }

        var rets = new List<Instruction>(2);
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            if (il.Instrs[i].OpCode == CecilOpCodes.Ret)
            {
                rets.Add(il.Instrs[i]);
            }
        }

        if (rets.Count == 0)
        {
            return false;
        }

        MethodReference trySkipRef = il.Import(trySkip);
        MethodReference recordRef = il.Import(recordApplied);
        Instruction originalFirst = il.Instrs[0];

        // Mutate each original `ret` in-place to `ldarg.0` so incoming branch targets still hit RecordAppliedRasterizerState.
        for (int i = 0; i < rets.Count; i++)
        {
            Instruction retInstr = rets[i];
            int idx = il.Instrs.IndexOf(retInstr);
            if (idx < 0)
            {
                return false;
            }

            retInstr.OpCode = CecilOpCodes.Ldarg_0;
            retInstr.Operand = null;
            il.Instrs.Insert(idx + 1, Instruction.Create(CecilOpCodes.Call, recordRef));
            il.Instrs.Insert(idx + 2, Instruction.Create(CecilOpCodes.Ret));
        }

        il.Instrs.Insert(0, Instruction.Create(CecilOpCodes.Ldarg_0));
        il.Instrs.Insert(1, Instruction.Create(CecilOpCodes.Call, trySkipRef));
        il.Instrs.Insert(2, Instruction.Create(CecilOpCodes.Brfalse, originalFirst));
        il.Instrs.Insert(3, Instruction.Create(CecilOpCodes.Ret));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryFastSkipApplyState(GraphicsDevice dev)
    {
        if (ReferenceEquals(DeviceCurrentBlendRef(dev), DeviceNextBlendRef(dev)) &&
            ReferenceEquals(DeviceCurrentDepthRef(dev), DeviceNextDepthRef(dev)))
        {
            RasterizerState? rs = dev.RasterizerState;
            bool rtBound = DeviceRenderTargetCountRef(dev) > 0;
            if (ReferenceEquals(dev, _lastRasterDevice) &&
                rs is not null &&
                ReferenceEquals(rs, _lastRasterState) &&
                rtBound == _lastRtBound &&
                _lastViewportHeight == dev.Viewport.Height &&
                _lastScissorRectangle == dev.ScissorRectangle &&
                ReferenceEquals(_lastRenderTarget, rtBound && DeviceRenderTargetCountRef(dev) > 0
                    ? DeviceRenderTargetBindingsRef(dev)[0].RenderTarget : null) &&
                rs.CullMode == _lastCullMode &&
                rs.FillMode == _lastFillMode &&
                rs.ScissorTestEnable == _lastScissor &&
                rs.MultiSampleAntiAlias == _lastMsaa &&
                rs.DepthBias == 0f &&
                rs.SlopeScaleDepthBias == 0f)
            {
                bool[] modS = DeviceModifiedSamplersRef(dev);
                bool[] modV = DeviceModifiedVertexSamplersRef(dev);
                if (modS.Length == 16 && modV.Length == 4)
                {
                    ulong sDirty =
                        Unsafe.As<bool, ulong>(ref modS[0]) |
                        Unsafe.As<bool, ulong>(ref modS[8]);
                    uint vDirty = Unsafe.As<bool, uint>(ref modV[0]);
                    if ((sDirty | vDirty) == 0UL)
                    {
                        NotifyEntityReplayDirectDraw?.Invoke();
                        return true;
                    }
                }
            }
        }

        _lastRasterDevice = null;
        _lastRasterState = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordAppliedRasterizerState(GraphicsDevice dev)
    {
        RasterizerState? applied = dev.RasterizerState;
        if (applied is not null && applied.DepthBias == 0f && applied.SlopeScaleDepthBias == 0f)
        {
            _lastRasterDevice = dev;
            _lastRasterState = applied;
            _lastRtBound = DeviceRenderTargetCountRef(dev) > 0;
            _lastViewportHeight = dev.Viewport.Height;
            _lastScissorRectangle = dev.ScissorRectangle;
            _lastRenderTarget = _lastRtBound && DeviceRenderTargetBindingsRef(dev).Length > 0
                ? DeviceRenderTargetBindingsRef(dev)[0].RenderTarget : null;
            _lastCullMode = applied.CullMode;
            _lastFillMode = applied.FillMode;
            _lastScissor = applied.ScissorTestEnable;
            _lastMsaa = applied.MultiSampleAntiAlias;
        }
        else
        {
            _lastRasterDevice = null;
            _lastRasterState = null;
        }
    }

    private static bool TryPatchPrepareVertexBindingArray(ILContext il)
    {
        FieldInfo? updatedField = typeof(GraphicsDevice).GetField("vertexBuffersUpdated", AnyFlags);
        if (updatedField is null) return false;

        // Locate the call to FNA3D_ApplyVertexBufferBindings and the start of the for-loop right after pinning.
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(MoveType.Before, i =>
            i.OpCode == CecilOpCodes.Call &&
            i.Operand is MethodReference mr &&
            mr.Name == "FNA3D_ApplyVertexBufferBindings"))
        {
            return false;
        }

        // Walk back to the `ldarg.0; ldfld GLDevice` that begins the FNA3D_ApplyVertexBufferBindings argument push.
        int callIdx = cursor.Index;
        int targetIdx = -1;
        for (int k = callIdx - 1; k >= Math.Max(0, callIdx - 12); k--)
        {
            if (il.Instrs[k].OpCode == CecilOpCodes.Ldfld &&
                il.Instrs[k].Operand is FieldReference fr &&
                fr.Name == "GLDevice" &&
                k > 0 && il.Instrs[k - 1].OpCode == CecilOpCodes.Ldarg_0)
            {
                targetIdx = k - 1;
                break;
            }
        }

        if (targetIdx < 0) return false;

        // Find the loop-init `ldc.i4.0; stloc` strictly AFTER `conv.u; stloc` (which pins nativeBufferBindings[0] into ptr).
        int loopInitIdx = -1;
        for (int k = 0; k + 3 < targetIdx; k++)
        {
            if (il.Instrs[k].OpCode == CecilOpCodes.Conv_U &&
                (il.Instrs[k + 1].OpCode == CecilOpCodes.Stloc_0 ||
                 il.Instrs[k + 1].OpCode == CecilOpCodes.Stloc_1 ||
                 il.Instrs[k + 1].OpCode == CecilOpCodes.Stloc_2 ||
                 il.Instrs[k + 1].OpCode == CecilOpCodes.Stloc_3 ||
                 il.Instrs[k + 1].OpCode == CecilOpCodes.Stloc_S ||
                 il.Instrs[k + 1].OpCode == CecilOpCodes.Stloc) &&
                il.Instrs[k + 2].OpCode == CecilOpCodes.Ldc_I4_0)
            {
                loopInitIdx = k + 2;
                break;
            }
        }

        if (loopInitIdx < 0) return false;

        ILLabel skipLoopLabel = il.DefineLabel();
        skipLoopLabel.Target = il.Instrs[targetIdx];

        cursor.Index = loopInitIdx;
        cursor.Emit(CecilOpCodes.Ldarg_0);
        cursor.Emit(CecilOpCodes.Ldfld, il.Import(updatedField));
        cursor.Emit(CecilOpCodes.Brfalse, skipLoopLabel);
        return true;
    }

    // =========================================================================
    // #25: TileBatch.SortAndApplyIndexData single-texture identity skip
    // =========================================================================

    private static bool TryInstallTileBatchSortSkip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type tbType = typeof(TileBatch);
            Type? groupType = tbType.GetNestedType("BatchDrawGroup", AnyFlags);
            Type? infoType = tbType.GetNestedType("BatchDrawInfo", AnyFlags);
            MethodInfo? sortAndApply = tbType.GetMethod("SortAndApplyIndexData", AnyFlags);
            if (groupType is null || infoType is null || sortAndApply is null)
            {
                return false;
            }

            FieldInfo? drawCountField = groupType.GetField("BatchDrawCount", AnyFlags);
            FieldInfo? drawsField = groupType.GetField("BatchDraws", AnyFlags);
            FieldInfo? infoIndexField = infoType.GetField("Index", AnyFlags);
            FieldInfo? infoCountField = infoType.GetField("Count", AnyFlags);
            if (drawCountField is null || drawsField is null ||
                infoIndexField is null || infoCountField is null)
            {
                return false;
            }

            _inspectBatchDrawGroup = EmitInspectBatchDrawGroup(
                tbType, groupType, infoType, drawCountField, drawsField, infoIndexField, infoCountField);

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "TileBatch.SortAndApplyIndexDataSkip",
                sortAndApply,
                TryPatchTileBatchSortAndApply,
                config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfGpuBw] tileSortSkip skipped: {ex.Message}");
            return false;
        }
    }

    private static bool TryPatchTileBatchSortAndApply(ILContext il)
    {
        MethodInfo? checkSkip = typeof(GpuBandwidthFastPathPatch).GetMethod(
            nameof(ShouldSkipTileBatchSortAndUpload), AnyFlags);
        if (checkSkip is null) return false;

        // Emit the Array.Sort guard first so the entry skip label targets it cleanly.
        var cursor = new ILCursor(il);
        if (cursor.TryGotoNext(MoveType.Before, i =>
            i.OpCode == CecilOpCodes.Call &&
            i.Operand is MethodReference mr &&
            mr.Name == "Sort" &&
            mr.DeclaringType.FullName == "System.Array"))
        {
            MethodInfo? shouldSort = typeof(GpuBandwidthFastPathPatch).GetMethod(
                nameof(ShouldRunArraySort), AnyFlags);
            if (shouldSort is not null)
            {
                // Find the `ldarg.1; ldfld BatchDraws` that begins Array.Sort's argument list (empty stack).
                int sortIdx = cursor.Index;
                int pushStart = -1;
                for (int k = sortIdx - 2; k >= Math.Max(0, sortIdx - 14); k--)
                {
                    if (il.Instrs[k].OpCode == CecilOpCodes.Ldarg_1 &&
                        il.Instrs[k + 1].OpCode == CecilOpCodes.Ldfld &&
                        il.Instrs[k + 1].Operand is FieldReference fr &&
                        fr.Name == "BatchDraws")
                    {
                        pushStart = k;
                        break;
                    }
                }
                if (pushStart >= 0 && sortIdx + 1 < il.Instrs.Count)
                {
                    ILLabel afterSort = il.DefineLabel();
                    afterSort.Target = il.Instrs[sortIdx + 1];
                    cursor.Index = pushStart;
                    cursor.Emit(CecilOpCodes.Ldarg_1);
                    cursor.Emit(CecilOpCodes.Call, il.Import(shouldSort));
                    cursor.Emit(CecilOpCodes.Brfalse_S, afterSort);
                }
            }
        }

        // Emit entry identity-cache skip: if (ShouldSkipTileBatchSortAndUpload(this, batchDrawGroup)) return;
        cursor.Index = 0;
        ILLabel continueLabel = il.DefineLabel();
        continueLabel.Target = il.Instrs[0];
        cursor.Emit(CecilOpCodes.Ldarg_0);
        cursor.Emit(CecilOpCodes.Ldarg_1);
        cursor.Emit(CecilOpCodes.Call, il.Import(checkSkip));
        cursor.Emit(CecilOpCodes.Brfalse_S, continueLabel);
        cursor.Emit(CecilOpCodes.Ret);

        return true;
    }

    private static InspectBatchDrawGroupDelegate EmitInspectBatchDrawGroup(
        Type tbType, Type groupType, Type infoType,
        FieldInfo drawCountField, FieldInfo drawsField,
        FieldInfo infoIndexField, FieldInfo infoCountField)
    {
        var dm = new System.Reflection.Emit.DynamicMethod(
            "TileBatch_InspectBatchDrawGroup",
            typeof(int),
            new[] { typeof(object), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
            tbType,
            skipVisibility: true);
        System.Reflection.Emit.ILGenerator il = dm.GetILGenerator();
        System.Reflection.Emit.LocalBuilder gLocal = il.DeclareLocal(groupType);
        System.Reflection.Emit.LocalBuilder countLocal = il.DeclareLocal(typeof(int));
        System.Reflection.Emit.Label notOneLabel = il.DefineLabel();

        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, groupType);
        il.Emit(System.Reflection.Emit.OpCodes.Stloc, gLocal);

        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, gLocal);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, drawCountField);
        il.Emit(System.Reflection.Emit.OpCodes.Stloc, countLocal);

        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, countLocal);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
        il.Emit(System.Reflection.Emit.OpCodes.Bne_Un_S, notOneLabel);

        // Read BatchDraws[0].Index and BatchDraws[0].Count without boxing.
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, gLocal);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, drawsField);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldelema, infoType);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, infoIndexField);
        il.Emit(System.Reflection.Emit.OpCodes.Stind_I4);

        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, gLocal);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, drawsField);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldelema, infoType);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, infoCountField);
        il.Emit(System.Reflection.Emit.OpCodes.Stind_I4);

        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);

        il.MarkLabel(notOneLabel);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
        il.Emit(System.Reflection.Emit.OpCodes.Stind_I4);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
        il.Emit(System.Reflection.Emit.OpCodes.Stind_I4);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, countLocal);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);

        return (InspectBatchDrawGroupDelegate)dm.CreateDelegate(typeof(InspectBatchDrawGroupDelegate));
    }

    private static bool ShouldRunArraySort(object batchDrawGroup) =>
        _inspectBatchDrawGroup!(batchDrawGroup, out _, out _) > 1;

    private static bool ShouldSkipTileBatchSortAndUpload(TileBatch self, object batchDrawGroup)
    {
        int drawCount = _inspectBatchDrawGroup!(batchDrawGroup, out int startIndex, out int spriteCount);
        TileBatchSortState state = TileBatchSortStates.GetOrCreateValue(self);
        DynamicIndexBuffer? buf = TileBatchSortedIndexBufferRef(self);
        int epoch = Volatile.Read(ref _deviceResetEpoch);
        if (buf is null || buf.IsDisposed || buf.IsContentLost ||
            !ReferenceEquals(state.LastIndexBuffer, buf) || state.ResetEpoch != epoch)
        {
            state.IdentityValidSprites = 0;
            state.LastIndexBuffer = buf;
            state.ResetEpoch = epoch;
        }

        if (drawCount <= 0)
        {
            return true;
        }

        if (drawCount == 1 && startIndex == 0 && buf is not null)
        {
            if (spriteCount <= state.IdentityValidSprites)
            {
                return true;
            }

            // This call will fill [0..spriteCount-1] with identity quad indices and upload them.
            state.IdentityValidSprites = spriteCount;
            state.LastIndexBuffer = buf;
            state.ResetEpoch = epoch;
            return false;
        }

        // Non-identity multi-texture sort overwrites _sortedIndexBuffer; invalidate identity cache.
        state.IdentityValidSprites = 0;
        return false;
    }

    // ---- Helpers & cleanup ------------------------------------------------------------------

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    internal static void OnWorldUnload()
    {
        LastAppliedPass = null;
        _hasPendingMapBounds = false;
        _mapThrottleCounter = 0;
        _lastRasterDevice = null;
        _lastRasterState = null;
    }

    private static void ResetState()
    {
        LastAppliedPass = null;
        _checkLuminanceScreenModifiers = false;
        _checkInfernumEndCapture = false;
        _checkNoxusBossEndCapture = false;
        _hasPendingMapBounds = false;
        _mapThrottleCounter = 0;
        _lastRasterDevice = null;
        _lastRasterState = null;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
