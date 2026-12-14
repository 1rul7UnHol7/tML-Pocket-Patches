using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 8 #13: Zero-alloc <see cref="PlayerDrawLayer"/> DAG traversal &amp; visibility-bitmask
/// active-layer list caching.
/// <list type="bullet">
/// <item>Eliminates 200–400+ boxed <see cref="IEnumerator{T}"/> heap allocations per player per frame
/// inside <see cref="PlayerDrawLayer.ResetVisibility"/> and
/// <see cref="PlayerDrawLayer.DrawWithTransformationAndChildren"/> via direct indexed
/// <c>_childrenBefore</c>/<c>_childrenAfter</c> traversal.</item>
/// <item>Skips virtual <see cref="PlayerDrawLayer.GetDefaultVisibility"/> calls on layers that do
/// not override it, and caches exact-length visible root <see cref="PlayerDrawLayer"/> arrays
/// keyed by visibility bitmask so <c>LegacyPlayerRenderer.DrawPlayerInternal</c> only iterates
/// visible layers instead of 100+ modded layers every frame.</item>
/// </list>
/// </summary>
internal static class PlayerDrawLayerCachePatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int VisibleCacheSlots = 16;

    private delegate PlayerDrawLayer[] GetDrawLayersOrig(PlayerDrawSet drawInfo);
    private delegate PlayerDrawLayer[] GetDrawLayersHook(GetDrawLayersOrig orig, PlayerDrawSet drawInfo);
    private delegate void DrawWithChildrenOrig(PlayerDrawLayer self, ref PlayerDrawSet drawInfo);
    private delegate void DrawWithChildrenHook(DrawWithChildrenOrig orig, PlayerDrawLayer self, ref PlayerDrawSet drawInfo);

    private struct VisibleCacheEntry
    {
        public ulong MaskLo;
        public ulong MaskHi;
        public PlayerDrawLayer[]? Layers;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Visible>k__BackingField")]
    private static extern ref bool LayerVisibleRef(PlayerDrawLayer layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_childrenBefore")]
    private static extern ref List<PlayerDrawLayer> ChildrenBeforeRef(PlayerDrawLayer layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_childrenAfter")]
    private static extern ref List<PlayerDrawLayer> ChildrenAfterRef(PlayerDrawLayer layer);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Draw")]
    private static extern void CallLayerDraw(PlayerDrawLayer layer, ref PlayerDrawSet drawInfo);

    private static FieldInfo? _drawOrderField;
    private static PlayerDrawLayer[]? _cachedOrderRef;
    private static bool[]? _hasCustomDefaultVis;
    private static readonly Dictionary<PlayerDrawLayer, bool> CustomVisByLayer = new(ReferenceEqualityComparer.Instance);
    private static readonly VisibleCacheEntry[] VisibleCache = new VisibleCacheEntry[VisibleCacheSlots];
    private static int _visibleCacheWriteCursor;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        Reset();

        var created = new List<IDisposable>();
        if (Main.dedServ || !config.HotLoopPooling ||
            string.Equals(Environment.GetEnvironmentVariable("TML_PLAYER_DRAW_CACHE"), "0", StringComparison.Ordinal))
        {
            return created;
        }

        try
        {
            _drawOrderField = typeof(PlayerDrawLayerLoader).GetField("_drawOrder", AnyFlags);
            MethodInfo? getDrawLayers = typeof(PlayerDrawLayerLoader).GetMethod(
                nameof(PlayerDrawLayerLoader.GetDrawLayers),
                AnyFlags,
                null,
                new[] { typeof(PlayerDrawSet) },
                null);
            MethodInfo? drawWithChildren = typeof(PlayerDrawLayer).GetMethod(
                nameof(PlayerDrawLayer.DrawWithTransformationAndChildren),
                AnyFlags,
                null,
                new[] { typeof(PlayerDrawSet).MakeByRefType() },
                null);

            if (_drawOrderField is null || getDrawLayers is null || drawWithChildren is null)
            {
                return created;
            }

            var order = new DetourConfig("app.com.tmlpocket.perf.playerdrawlayers", priority: 902);
            bool getLayersOk = false;
            bool drawChildrenOk = false;

            IlInspectionResult getInspect = IlConflictGuard.Inspect(getDrawLayers);
            if (!getInspect.HasExternalDetours && !getInspect.HasExternalILHooks)
            {
                created.Add(new Hook(getDrawLayers, (GetDrawLayersHook)OnGetDrawLayers, order));
                getLayersOk = true;
            }

            IlInspectionResult drawInspect = IlConflictGuard.Inspect(drawWithChildren);
            if (!drawInspect.HasExternalDetours && !drawInspect.HasExternalILHooks)
            {
                created.Add(new Hook(drawWithChildren, (DrawWithChildrenHook)OnDrawWithTransformationAndChildren, order));
                drawChildrenOk = true;
            }

            if (created.Count > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine(
                    $"[MobilePerfPlayerLayers] Active: getDrawLayers={(getLayersOk ? "on" : "off")}, " +
                    $"zeroAllocDag={(drawChildrenOk ? "on" : "off")}.");
            }
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            Reset();
            Console.WriteLine($"[MobilePerfPlayerLayers] Skipped: {ex.Message}");
        }

        return created;
    }

    private static void Reset()
    {
        _cachedOrderRef = null;
        _hasCustomDefaultVis = null;
        CustomVisByLayer.Clear();
        Array.Clear(VisibleCache);
        _visibleCacheWriteCursor = 0;
    }

    private static void EnsureOrderMetadata(PlayerDrawLayer[] drawOrder)
    {
        if (ReferenceEquals(_cachedOrderRef, drawOrder) && _hasCustomDefaultVis is not null)
        {
            return;
        }

        CustomVisByLayer.Clear();
        Array.Clear(VisibleCache);
        _visibleCacheWriteCursor = 0;

        var customFlags = new bool[drawOrder.Length];
        for (int i = 0; i < drawOrder.Length; i++)
        {
            PlayerDrawLayer layer = drawOrder[i];
            customFlags[i] = RegisterLayerMetaRecursive(layer);
        }

        _hasCustomDefaultVis = customFlags;
        _cachedOrderRef = drawOrder;
    }

    private static bool RegisterLayerMetaRecursive(PlayerDrawLayer layer)
    {
        if (CustomVisByLayer.TryGetValue(layer, out bool cached))
        {
            return cached;
        }

        MethodInfo? m = layer.GetType().GetMethod(
            nameof(PlayerDrawLayer.GetDefaultVisibility),
            AnyFlags,
            null,
            new[] { typeof(PlayerDrawSet) },
            null);
        bool custom = m is not null && m.DeclaringType != typeof(PlayerDrawLayer);
        CustomVisByLayer[layer] = custom;

        List<PlayerDrawLayer>? before = ChildrenBeforeRef(layer);
        if (before is not null)
        {
            for (int i = 0; i < before.Count; i++)
            {
                RegisterLayerMetaRecursive(before[i]);
            }
        }

        List<PlayerDrawLayer>? after = ChildrenAfterRef(layer);
        if (after is not null)
        {
            for (int i = 0; i < after.Count; i++)
            {
                RegisterLayerMetaRecursive(after[i]);
            }
        }

        return custom;
    }

    private static PlayerDrawLayer[] OnGetDrawLayers(GetDrawLayersOrig orig, PlayerDrawSet drawInfo)
    {
        if (_drawOrderField?.GetValue(null) is not PlayerDrawLayer[] drawOrder || drawOrder.Length == 0)
        {
            return orig(drawInfo);
        }

        EnsureOrderMetadata(drawOrder);
        bool[] customFlags = _hasCustomDefaultVis!;

        // 1. Zero-alloc recursive visibility reset (skips non-overridden virtual GetDefaultVisibility).
        for (int i = 0; i < drawOrder.Length; i++)
        {
            ResetVisibilityFast(drawOrder[i], customFlags[i], drawInfo);
        }

        // 2. Run mod HideDrawLayers hooks (pre-flattened by Wave 8 #12).
        PlayerLoader.HideDrawLayers(drawInfo);

        // 3. Compact visible root layers using a 128-bit visibility mask cache.
        if (drawOrder.Length > 128)
        {
            return drawOrder;
        }

        ulong maskLo = 0UL;
        ulong maskHi = 0UL;
        int visibleCount = 0;
        for (int i = 0; i < drawOrder.Length; i++)
        {
            if (LayerVisibleRef(drawOrder[i]))
            {
                if (i < 64)
                {
                    maskLo |= 1UL << i;
                }
                else
                {
                    maskHi |= 1UL << (i - 64);
                }
                visibleCount++;
            }
        }

        if (visibleCount == 0)
        {
            return Array.Empty<PlayerDrawLayer>();
        }

        if (visibleCount == drawOrder.Length)
        {
            return drawOrder;
        }

        for (int i = 0; i < VisibleCacheSlots; i++)
        {
            ref VisibleCacheEntry entry = ref VisibleCache[i];
            if (entry.Layers is not null && entry.MaskLo == maskLo && entry.MaskHi == maskHi)
            {
                return entry.Layers;
            }
        }

        var compact = new PlayerDrawLayer[visibleCount];
        int dst = 0;
        for (int i = 0; i < drawOrder.Length; i++)
        {
            if (LayerVisibleRef(drawOrder[i]))
            {
                compact[dst++] = drawOrder[i];
            }
        }

        ref VisibleCacheEntry slot = ref VisibleCache[_visibleCacheWriteCursor];
        slot.MaskLo = maskLo;
        slot.MaskHi = maskHi;
        slot.Layers = compact;
        _visibleCacheWriteCursor = (_visibleCacheWriteCursor + 1) & (VisibleCacheSlots - 1);
        return compact;
    }

    private static void ResetVisibilityFast(PlayerDrawLayer layer, bool hasCustomDefault, PlayerDrawSet drawInfo)
    {
        List<PlayerDrawLayer>? before = ChildrenBeforeRef(layer);
        if (before is not null && before.Count > 0)
        {
            for (int i = 0; i < before.Count; i++)
            {
                PlayerDrawLayer child = before[i];
                bool childCustom = CustomVisByLayer.TryGetValue(child, out bool c) ? c : true;
                ResetVisibilityFast(child, childCustom, drawInfo);
            }
        }

        LayerVisibleRef(layer) = hasCustomDefault ? layer.GetDefaultVisibility(drawInfo) : true;

        List<PlayerDrawLayer>? after = ChildrenAfterRef(layer);
        if (after is not null && after.Count > 0)
        {
            for (int i = 0; i < after.Count; i++)
            {
                PlayerDrawLayer child = after[i];
                bool childCustom = CustomVisByLayer.TryGetValue(child, out bool c) ? c : true;
                ResetVisibilityFast(child, childCustom, drawInfo);
            }
        }
    }

    private static void OnDrawWithTransformationAndChildren(DrawWithChildrenOrig orig, PlayerDrawLayer self, ref PlayerDrawSet drawInfo)
    {
        if (!LayerVisibleRef(self))
        {
            return;
        }

        PlayerDrawLayer.Transformation? transform = self.Transform;
        transform?.PreDrawRecursive(ref drawInfo);

        List<PlayerDrawLayer>? before = ChildrenBeforeRef(self);
        if (before is not null && before.Count > 0)
        {
            for (int i = 0; i < before.Count; i++)
            {
                before[i].DrawWithTransformationAndChildren(ref drawInfo);
            }
        }

        CallLayerDraw(self, ref drawInfo);

        List<PlayerDrawLayer>? after = ChildrenAfterRef(self);
        if (after is not null && after.Count > 0)
        {
            for (int i = 0; i < after.Count; i++)
            {
                after[i].DrawWithTransformationAndChildren(ref drawInfo);
            }
        }

        transform?.PostDrawRecursive(ref drawInfo);
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => Reset();
    }
}
