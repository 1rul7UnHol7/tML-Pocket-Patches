using System;
using System.Collections.Generic;
using System.Linq.Expressions;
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

    private const int VisibleCacheSlots = 64;

    private delegate PlayerDrawLayer[] GetDrawLayersOrig(PlayerDrawSet drawInfo);
    private delegate PlayerDrawLayer[] GetDrawLayersHook(GetDrawLayersOrig orig, PlayerDrawSet drawInfo);
    private delegate void DrawWithChildrenOrig(PlayerDrawLayer self, ref PlayerDrawSet drawInfo);
    private delegate void DrawWithChildrenHook(DrawWithChildrenOrig orig, PlayerDrawLayer self, ref PlayerDrawSet drawInfo);

    private readonly struct FlatVisNode
    {
        public readonly PlayerDrawLayer Layer;
        public readonly bool HasCustomDefault;

        public FlatVisNode(PlayerDrawLayer layer, bool hasCustomDefault)
        {
            Layer = layer;
            HasCustomDefault = hasCustomDefault;
        }
    }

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
    private static Func<PlayerDrawLayer[]?>? _getDrawOrder;
    private static PlayerDrawLayer[]? _cachedOrderRef;
    private static FlatVisNode[]? _flatVisOrder;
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

            try
            {
                _getDrawOrder = Expression.Lambda<Func<PlayerDrawLayer[]?>>(Expression.Field(null, _drawOrderField)).Compile();
            }
            catch
            {
                _getDrawOrder = null;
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
        _getDrawOrder = null;
        _cachedOrderRef = null;
        _flatVisOrder = null;
        Array.Clear(VisibleCache);
        _visibleCacheWriteCursor = 0;
    }

    private static void EnsureOrderMetadata(PlayerDrawLayer[] drawOrder)
    {
        if (ReferenceEquals(_cachedOrderRef, drawOrder) && _flatVisOrder is not null)
        {
            return;
        }

        Array.Clear(VisibleCache);
        _visibleCacheWriteCursor = 0;

        var flat = new List<FlatVisNode>(drawOrder.Length * 2);
        var customCache = new Dictionary<Type, bool>();
        for (int i = 0; i < drawOrder.Length; i++)
        {
            CollectFlatVisOrder(drawOrder[i], flat, customCache);
        }

        _flatVisOrder = flat.ToArray();
        _cachedOrderRef = drawOrder;
    }

    private static void CollectFlatVisOrder(PlayerDrawLayer layer, List<FlatVisNode> dest, Dictionary<Type, bool> customCache)
    {
        List<PlayerDrawLayer>? before = ChildrenBeforeRef(layer);
        if (before is not null)
        {
            for (int i = 0; i < before.Count; i++)
            {
                CollectFlatVisOrder(before[i], dest, customCache);
            }
        }

        Type layerType = layer.GetType();
        if (!customCache.TryGetValue(layerType, out bool custom))
        {
            MethodInfo? m = layerType.GetMethod(
                nameof(PlayerDrawLayer.GetDefaultVisibility),
                AnyFlags,
                null,
                new[] { typeof(PlayerDrawSet) },
                null);
            custom = m is not null && m.DeclaringType != typeof(PlayerDrawLayer);
            customCache[layerType] = custom;
        }

        dest.Add(new FlatVisNode(layer, custom));

        List<PlayerDrawLayer>? after = ChildrenAfterRef(layer);
        if (after is not null)
        {
            for (int i = 0; i < after.Count; i++)
            {
                CollectFlatVisOrder(after[i], dest, customCache);
            }
        }
    }

    private static PlayerDrawLayer[] OnGetDrawLayers(GetDrawLayersOrig orig, PlayerDrawSet drawInfo)
    {
        PlayerDrawLayer[]? drawOrder = _getDrawOrder is not null
            ? _getDrawOrder()
            : _drawOrderField?.GetValue(null) as PlayerDrawLayer[];
        if (drawOrder is null || drawOrder.Length == 0)
        {
            return orig(drawInfo);
        }

        EnsureOrderMetadata(drawOrder);
        FlatVisNode[] flat = _flatVisOrder!;

        // 1. Flat zero-alloc, zero-dictionary visibility reset in exact pre-order traversal.
        for (int i = 0; i < flat.Length; i++)
        {
            ref readonly FlatVisNode node = ref flat[i];
            LayerVisibleRef(node.Layer) = node.HasCustomDefault ? node.Layer.GetDefaultVisibility(drawInfo) : true;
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
