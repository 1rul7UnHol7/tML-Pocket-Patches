using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Phase 1 universal mod-load SetupContent fast path:
/// 1. Eliminates O(entities * allGlobals * 4) redundant virtual calls during
///    <see cref="Mod.SetupContent"/> (before <see cref="GlobalTypeLookups{TGlobal}"/> is built)
///    by caching flat filtered metadata structs per <see cref="GlobalList{TGlobal}.Globals"/>
///    and skipping globals with neither per-entity storage nor a <c>SetDefaults</c> override.
/// 2. Avoids redundant <c>Texture</c> string allocations, <c>SplitName</c>, and double
///    <c>TryGetMod</c>/<c>CleanPath</c> lookups in <see cref="ModItem.AutoStaticDefaults"/>,
///    <see cref="ModProjectile.AutoStaticDefaults"/>, and <see cref="ModNPC.AutoStaticDefaults"/>.
/// 3. Releases <see cref="AssetRepository"/>'s <c>_requestLock</c> between queued uploads during
///    <see cref="ModLoader.isLoading"/> so <c>SetupContent</c>'s <c>Request&lt;Texture2D&gt;</c>
///    calls never stall behind multi-texture GPU/ASTC upload bursts on the main thread.
/// 4. Records granular <c>[MobilePerfLoad]</c> sub-phase timings (<c>ResizeArrays</c>,
///    <c>SetupContent</c> top mods, <c>ContentSamples.Initialize</c>, <c>TransferAllAssets</c>).
/// </summary>
internal static class SetupContentFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void ModSetupContentOrig(Mod self);
    private delegate void ModSetupContentHook(ModSetupContentOrig orig, Mod self);
    private delegate void ResizeArraysOrig(bool unloading);
    private delegate void ResizeArraysHook(ResizeArraysOrig orig, bool unloading);
    private delegate void ContentSamplesInitOrig();
    private delegate void ContentSamplesInitHook(ContentSamplesInitOrig orig);
    private delegate void TransferAllAssetsOrig(Mod self);
    private delegate void TransferAllAssetsHook(TransferAllAssetsOrig orig, Mod self);

    private delegate void ItemSetDefaultsOrig(Item item, bool createModItem);
    private delegate void ItemSetDefaultsHook(ItemSetDefaultsOrig orig, Item item, bool createModItem);
    private delegate void NpcSetDefaultsOrig(NPC npc, bool createModNpc);
    private delegate void NpcSetDefaultsHook(NpcSetDefaultsOrig orig, NPC npc, bool createModNpc);
    private delegate void ProjSetDefaultsOrig(Projectile projectile, bool createModProjectile);
    private delegate void ProjSetDefaultsHook(ProjSetDefaultsOrig orig, Projectile projectile, bool createModProjectile);

    private delegate void ModItemAutoStaticOrig(ModItem self);
    private delegate void ModItemAutoStaticHook(ModItemAutoStaticOrig orig, ModItem self);
    private delegate void ModProjAutoStaticOrig(ModProjectile self);
    private delegate void ModProjAutoStaticHook(ModProjAutoStaticOrig orig, ModProjectile self);
    private delegate void ModNpcAutoStaticOrig(ModNPC self);
    private delegate void ModNpcAutoStaticHook(ModNpcAutoStaticOrig orig, ModNPC self);

    private readonly struct FilteredGlobal<TGlobal> where TGlobal : class
    {
        public readonly TGlobal Global;
        public readonly short StaticIndex;
        public readonly short PerEntityIndex;
        public readonly bool ConditionallyApplies;
        public readonly bool InstancePerEntity;

        public FilteredGlobal(
            TGlobal global,
            short staticIndex,
            short perEntityIndex,
            bool conditionallyApplies,
            bool instancePerEntity)
        {
            Global = global;
            StaticIndex = staticIndex;
            PerEntityIndex = perEntityIndex;
            ConditionallyApplies = conditionallyApplies;
            InstancePerEntity = instancePerEntity;
        }
    }

    private sealed class FilteredGlobalCache<TGlobal, TEntity>
        where TGlobal : GlobalType<TEntity, TGlobal>
        where TEntity : IEntityWithGlobals<TGlobal>
    {
        private TGlobal[]? _sourceArray;
        public FilteredGlobal<TGlobal>[] Relevant = Array.Empty<FilteredGlobal<TGlobal>>();
        public FilteredGlobal<TGlobal>[] WithSetDefaults = Array.Empty<FilteredGlobal<TGlobal>>();
        public int TotalCount;

        public void EnsureBuilt(TGlobal[] globals)
        {
            if (ReferenceEquals(_sourceArray, globals))
            {
                return;
            }

            PropertyInfo? condProp = typeof(GlobalType<TEntity, TGlobal>).GetProperty("ConditionallyAppliesToEntities", AnyFlags);
            MethodInfo? baseSetDefaults = typeof(GlobalType<TEntity, TGlobal>).GetMethod(
                "SetDefaults",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                new[] { typeof(TEntity) },
                null)?.GetBaseDefinition();

            var relevant = new List<FilteredGlobal<TGlobal>>(globals.Length);
            var withSetDefaults = new List<FilteredGlobal<TGlobal>>(Math.Min(globals.Length, 32));

            for (int i = 0; i < globals.Length; i++)
            {
                TGlobal g = globals[i];
                if (g is null)
                {
                    continue;
                }

                bool overridesSetDefaults = true;
                if (baseSetDefaults is not null)
                {
                    MethodInfo? impl = g.GetType().GetMethod(
                        "SetDefaults",
                        BindingFlags.Instance | BindingFlags.Public,
                        null,
                        new[] { typeof(TEntity) },
                        null);
                    overridesSetDefaults = impl is not null && impl.DeclaringType != baseSetDefaults.DeclaringType;
                }

                short perEntityIndex = g.PerEntityIndex;
                if (perEntityIndex < 0 && !overridesSetDefaults)
                {
                    continue;
                }

                bool condApplies = condProp is null || (condProp.GetValue(g) is bool b && b);
                var entry = new FilteredGlobal<TGlobal>(
                    g,
                    g.StaticIndex,
                    perEntityIndex,
                    condApplies,
                    g.InstancePerEntity);
                relevant.Add(entry);
                if (overridesSetDefaults)
                {
                    withSetDefaults.Add(entry);
                }
            }

            Relevant = relevant.ToArray();
            WithSetDefaults = withSetDefaults.ToArray();
            TotalCount = globals.Length;
            _sourceArray = globals;
        }

        public void Clear()
        {
            _sourceArray = null;
            Relevant = Array.Empty<FilteredGlobal<TGlobal>>();
            WithSetDefaults = Array.Empty<FilteredGlobal<TGlobal>>();
            TotalCount = 0;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalItem[] ItemGlobalsRef(Item item);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalNPC[] NpcGlobalsRef(NPC npc);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalProjectile[] ProjGlobalsRef(Projectile projectile);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ModItem")]
    private static extern void SetItemModItem(Item item, ModItem modItem);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ModNPC")]
    private static extern void SetNpcModNpc(NPC npc, ModNPC modNpc);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ModProjectile")]
    private static extern void SetProjModProjectile(Projectile projectile, ModProjectile modProj);

    private static IDictionary<int, int>? _npcBannerToItem;
    private static IDictionary<int, int>? _npcItemToBanner;

    private static readonly FilteredGlobalCache<GlobalItem, Item> ItemCache = new();
    private static readonly FilteredGlobalCache<GlobalNPC, NPC> NpcCache = new();
    private static readonly FilteredGlobalCache<GlobalProjectile, Projectile> ProjCache = new();

    [ThreadStatic]
    private static int _setupContentDepth;

    private static readonly List<(string ModName, long Ms)> SetupContentModTimings = new();
    private static readonly object TimingLock = new();
    private static long _transferAllAssetsTotalMs;
    private static long _setDefaultsFastCalls;
    private static long _autoStaticFastCalls;
    private static long _autoStaticDeferredTextures;

    private static Func<AssetRepository, ConcurrentQueue<Action>?>? _getAssetQueue;
    private static Func<AssetRepository, object?>? _getAssetLock;
    private static Func<bool>? _assetIsMainThread;

    internal static IReadOnlyList<IDisposable> Install()
    {
        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.setupcontent", priority: 905);

        ResolveAssetTransferAccessors();
        _npcBannerToItem = typeof(NPCLoader).GetField("bannerToItem", AnyFlags)?.GetValue(null) as IDictionary<int, int>;
        _npcItemToBanner = typeof(NPCLoader).GetField("itemToBanner", AnyFlags)?.GetValue(null) as IDictionary<int, int>;

        bool setupHookOk = TryAddHook(
            created,
            typeof(Mod).GetMethod("SetupContent", AnyFlags, null, Type.EmptyTypes, null),
            (ModSetupContentHook)OnModSetupContent,
            order);

        bool resizeTimingOk = TryAddHook(
            created,
            typeof(ModContent).GetMethod("ResizeArrays", AnyFlags, null, new[] { typeof(bool) }, null),
            (ResizeArraysHook)OnResizeArrays,
            order);

        bool samplesTimingOk = TryAddHook(
            created,
            typeof(ContentSamples).GetMethod("Initialize", AnyFlags, null, Type.EmptyTypes, null),
            (ContentSamplesInitHook)OnContentSamplesInitialize,
            order);

        bool transferTimingOk = TryAddHook(
            created,
            typeof(Mod).GetMethod("TransferAllAssets", AnyFlags, null, Type.EmptyTypes, null),
            (TransferAllAssetsHook)OnModTransferAllAssets,
            order);

        bool itemSetDefaultsOk = setupHookOk && TryAddHook(
            created,
            typeof(ItemLoader).GetMethod("SetDefaults", AnyFlags, null, new[] { typeof(Item), typeof(bool) }, null),
            (ItemSetDefaultsHook)OnItemLoaderSetDefaults,
            order);

        bool npcSetDefaultsOk = setupHookOk && TryAddHook(
            created,
            typeof(NPCLoader).GetMethod("SetDefaults", AnyFlags, null, new[] { typeof(NPC), typeof(bool) }, null),
            (NpcSetDefaultsHook)OnNpcLoaderSetDefaults,
            order);

        bool projSetDefaultsOk = setupHookOk && TryAddHook(
            created,
            typeof(ProjectileLoader).GetMethod("SetDefaults", AnyFlags, null, new[] { typeof(Projectile), typeof(bool) }, null),
            (ProjSetDefaultsHook)OnProjectileLoaderSetDefaults,
            order);

        bool itemAutoOk = TryAddHook(
            created,
            typeof(ModItem).GetMethod(nameof(ModItem.AutoStaticDefaults), AnyFlags, null, Type.EmptyTypes, null),
            (ModItemAutoStaticHook)OnModItemAutoStaticDefaults,
            order);

        bool projAutoOk = TryAddHook(
            created,
            typeof(ModProjectile).GetMethod(nameof(ModProjectile.AutoStaticDefaults), AnyFlags, null, Type.EmptyTypes, null),
            (ModProjAutoStaticHook)OnModProjectileAutoStaticDefaults,
            order);

        bool npcAutoOk = TryAddHook(
            created,
            typeof(ModNPC).GetMethod(nameof(ModNPC.AutoStaticDefaults), AnyFlags, null, Type.EmptyTypes, null),
            (ModNpcAutoStaticHook)OnModNpcAutoStaticDefaults,
            order);

        if (created.Count > 0)
        {
            ModLoadFastPathPatch.RecordExternalPerfLine(
                $"[MobilePerfLoad] SetupContentFastPath active: setDefaults(item={OnOff(itemSetDefaultsOk)},npc={OnOff(npcSetDefaultsOk)},proj={OnOff(projSetDefaultsOk)}), " +
                $"autoStatic(item={OnOff(itemAutoOk)},proj={OnOff(projAutoOk)},npc={OnOff(npcAutoOk)}), " +
                $"slicedTransfer={OnOff(_getAssetQueue is not null && _getAssetLock is not null)}, " +
                $"timings(resize={OnOff(resizeTimingOk)},samples={OnOff(samplesTimingOk)},transfer={OnOff(transferTimingOk)}).");
        }

        return created;
    }

    internal static void ClearGlobalCaches()
    {
        ItemCache.Clear();
        NpcCache.Clear();
        ProjCache.Clear();
    }

    internal static void ResetSessionMetrics()
    {
        ClearGlobalCaches();
        lock (TimingLock)
        {
            SetupContentModTimings.Clear();
        }

        Interlocked.Exchange(ref _transferAllAssetsTotalMs, 0);
        Interlocked.Exchange(ref _setDefaultsFastCalls, 0);
        Interlocked.Exchange(ref _autoStaticFastCalls, 0);
        Interlocked.Exchange(ref _autoStaticDeferredTextures, 0);
    }

    internal static void EmitSetupContentBreakdown()
    {
        List<(string ModName, long Ms)> snapshot;
        lock (TimingLock)
        {
            if (SetupContentModTimings.Count == 0)
            {
                return;
            }

            snapshot = new List<(string ModName, long Ms)>(SetupContentModTimings);
            SetupContentModTimings.Clear();
        }

        snapshot.Sort((a, b) => b.Ms.CompareTo(a.Ms));
        int topCount = Math.Min(4, snapshot.Count);
        string[] topParts = new string[topCount];
        for (int i = 0; i < topCount; i++)
        {
            topParts[i] = $"{snapshot[i].ModName}={snapshot[i].Ms}ms";
        }

        ModLoadFastPathPatch.RecordExternalPerfLine(
            $"[MobilePerfLoad] SetupContent breakdown: top=[{string.Join(", ", topParts)}], " +
            $"fastSetDefaults={Interlocked.Read(ref _setDefaultsFastCalls)} " +
            $"(items:{ItemCache.Relevant.Length}/{ItemCache.TotalCount} rel, {ItemCache.WithSetDefaults.Length} sd; " +
            $"projs:{ProjCache.Relevant.Length}/{ProjCache.TotalCount} rel, {ProjCache.WithSetDefaults.Length} sd; " +
            $"npcs:{NpcCache.Relevant.Length}/{NpcCache.TotalCount} rel, {NpcCache.WithSetDefaults.Length} sd), " +
            $"fastAutoStatic={Interlocked.Read(ref _autoStaticFastCalls)} (lazyTex={Interlocked.Read(ref _autoStaticDeferredTextures)}).");
    }

    internal static void EmitTransferAllAssetsSummary()
    {
        long totalMs = Interlocked.Exchange(ref _transferAllAssetsTotalMs, 0);
        if (totalMs > 0)
        {
            ModLoadFastPathPatch.RecordExternalPerfLine(
                $"[MobilePerfLoad] PostSetupContent TransferAllAssets wait={totalMs} ms.");
        }
    }

    /// <summary>
    /// Drains queued main-thread asset continuations while releasing <c>_requestLock</c>
    /// between items so <c>Mod.SetupContent()</c> calling <c>AssetRepository.Request&lt;T&gt;</c>
    /// on the loader thread never starves behind multi-texture ASTC/GPU upload bursts.
    /// </summary>
    internal static bool TransferAssetsSlicedForLoad(AssetRepository repo, long maxSliceTicks)
    {
        if (repo is null || repo.IsDisposed)
        {
            return false;
        }

        ConcurrentQueue<Action>? queue = _getAssetQueue?.Invoke(repo);
        object? reqLock = _getAssetLock?.Invoke(repo);
        if (queue is null || reqLock is null || _assetIsMainThread is null || !_assetIsMainThread())
        {
            return repo.TransferCompletedAssets();
        }

        if (queue.IsEmpty)
        {
            return false;
        }

        bool transferred = false;
        long start = Stopwatch.GetTimestamp();
        while (queue.TryDequeue(out Action? continuation))
        {
            // AssetRepository.LoadAssetWithPotentialAsync asserts Monitor.IsEntered(_requestLock)
            // when the continuation runs, so lock per item and immediately release between items.
            lock (reqLock)
            {
                continuation();
            }

            transferred = true;
            if (maxSliceTicks > 0 && Stopwatch.GetTimestamp() - start >= maxSliceTicks)
            {
                break;
            }
        }

        return transferred;
    }

    private static void OnModSetupContent(ModSetupContentOrig orig, Mod self)
    {
        long startTs = Stopwatch.GetTimestamp();
        _setupContentDepth++;
        try
        {
            orig(self);
        }
        finally
        {
            _setupContentDepth--;
            long elapsedMs = ElapsedMs(startTs);
            if (self is not null && elapsedMs >= 15)
            {
                lock (TimingLock)
                {
                    SetupContentModTimings.Add((self.Name ?? "Unknown", elapsedMs));
                }
            }
        }
    }

    private static void OnResizeArrays(ResizeArraysOrig orig, bool unloading)
    {
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            orig(unloading);
        }
        finally
        {
            if (!unloading)
            {
                ModLoadFastPathPatch.RecordExternalPerfLine(
                    $"[MobilePerfLoad] Phase ResizeArrays finished in {ElapsedMs(startTs)} ms.");
            }
        }
    }

    private static void OnContentSamplesInitialize(ContentSamplesInitOrig orig)
    {
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            orig();
        }
        finally
        {
            if (ModLoadFastPathPatch.IsModLoaderLoading())
            {
                ModLoadFastPathPatch.RecordExternalPerfLine(
                    $"[MobilePerfLoad] Phase ContentSamples.Initialize finished in {ElapsedMs(startTs)} ms.");
            }
        }
    }

    private static void OnModTransferAllAssets(TransferAllAssetsOrig orig, Mod self)
    {
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            orig(self);
        }
        finally
        {
            Interlocked.Add(ref _transferAllAssetsTotalMs, ElapsedMs(startTs));
        }
    }

    private static void OnItemLoaderSetDefaults(ItemSetDefaultsOrig orig, Item item, bool createModItem)
    {
        if (_setupContentDepth <= 0 || item is null || GlobalTypeLookups<GlobalItem>.Initialized)
        {
            orig(item!, createModItem);
            return;
        }

        if (item.type >= ItemID.Count && createModItem)
        {
            SetItemModItem(item, ItemLoader.GetItem(item.type).NewInstance(item));
        }

        if (item.type == 0)
        {
            return;
        }

        RunFilteredSetDefaults(
            item,
            ref ItemGlobalsRef(item),
            ItemCache,
            static i =>
            {
                i.ModItem?.AutoDefaults();
                i.ModItem?.SetDefaults();
            });
    }

    private static void OnNpcLoaderSetDefaults(NpcSetDefaultsOrig orig, NPC npc, bool createModNpc)
    {
        if (_setupContentDepth <= 0 || npc is null || GlobalTypeLookups<GlobalNPC>.Initialized)
        {
            orig(npc!, createModNpc);
            return;
        }

        if (npc.type >= NPCID.Count)
        {
            if (createModNpc)
            {
                SetNpcModNpc(npc, NPCLoader.GetNPC(npc.type).NewInstance(npc));
            }
            else if (npc.buffImmune is null || npc.buffImmune.Length < BuffLoader.BuffCount)
            {
                Array.Resize(ref npc.buffImmune, BuffLoader.BuffCount);
            }
        }

        if (npc.type == 0)
        {
            return;
        }

        RunFilteredSetDefaults(
            npc,
            ref NpcGlobalsRef(npc),
            NpcCache,
            static n => n.ModNPC?.SetDefaults());
    }

    private static void OnProjectileLoaderSetDefaults(ProjSetDefaultsOrig orig, Projectile projectile, bool createModProjectile)
    {
        if (_setupContentDepth <= 0 || projectile is null || GlobalTypeLookups<GlobalProjectile>.Initialized)
        {
            orig(projectile!, createModProjectile);
            return;
        }

        if (projectile.type >= ProjectileID.Count && createModProjectile)
        {
            SetProjModProjectile(projectile, ProjectileLoader.GetProjectile(projectile.type).NewInstance(projectile));
        }

        if (projectile.type == 0)
        {
            return;
        }

        RunFilteredSetDefaults(
            projectile,
            ref ProjGlobalsRef(projectile),
            ProjCache,
            static p => p.ModProjectile?.SetDefaults());
    }

    private static void RunFilteredSetDefaults<TGlobal, TEntity>(
        TEntity entity,
        ref TGlobal[] entityGlobals,
        FilteredGlobalCache<TGlobal, TEntity> cache,
        Action<TEntity> setModEntityDefaults)
        where TGlobal : GlobalType<TEntity, TGlobal>
        where TEntity : IEntityWithGlobals<TGlobal>
    {
        int slots = GlobalList<TGlobal>.SlotsPerEntity;
        entityGlobals = slots > 0 ? new TGlobal[slots] : Array.Empty<TGlobal>();

        TGlobal[] globals = GlobalList<TGlobal>.Globals;
        if (globals.Length == 0)
        {
            setModEntityDefaults(entity);
            return;
        }

        cache.EnsureBuilt(globals);
        FilteredGlobal<TGlobal>[] relevant = cache.Relevant;
        FilteredGlobal<TGlobal>[] withSetDefaults = cache.WithSetDefaults;
        Interlocked.Increment(ref _setDefaultsFastCalls);

        if (relevant.Length == 0)
        {
            setModEntityDefaults(entity);
            return;
        }

        byte[] instTimes = ArrayPool<byte>.Shared.Rent(globals.Length);
        try
        {
            Array.Clear(instTimes, 0, globals.Length);

            for (int i = 0; i < relevant.Length; i++)
            {
                ref readonly FilteredGlobal<TGlobal> entry = ref relevant[i];
                if (!entry.ConditionallyApplies || entry.Global.AppliesToEntity(entity, lateInstantiation: false))
                {
                    if (entry.PerEntityIndex >= 0)
                    {
                        entityGlobals[entry.PerEntityIndex] = entry.InstancePerEntity
                            ? entry.Global.NewInstance(entity)
                            : entry.Global;
                    }

                    instTimes[entry.StaticIndex] = 1;
                }
            }

            setModEntityDefaults(entity);

            for (int i = 0; i < withSetDefaults.Length; i++)
            {
                ref readonly FilteredGlobal<TGlobal> entry = ref withSetDefaults[i];
                if (instTimes[entry.StaticIndex] == 1)
                {
                    TGlobal? target = entry.PerEntityIndex >= 0 ? entityGlobals[entry.PerEntityIndex] : entry.Global;
                    target?.SetDefaults(entity);
                }
            }

            for (int i = 0; i < relevant.Length; i++)
            {
                ref readonly FilteredGlobal<TGlobal> entry = ref relevant[i];
                if (instTimes[entry.StaticIndex] != 1 &&
                    (!entry.ConditionallyApplies || entry.Global.AppliesToEntity(entity, lateInstantiation: true)))
                {
                    if (entry.PerEntityIndex >= 0)
                    {
                        entityGlobals[entry.PerEntityIndex] = entry.InstancePerEntity
                            ? entry.Global.NewInstance(entity)
                            : entry.Global;
                    }

                    instTimes[entry.StaticIndex] = 2;
                }
            }

            for (int i = 0; i < withSetDefaults.Length; i++)
            {
                ref readonly FilteredGlobal<TGlobal> entry = ref withSetDefaults[i];
                if (instTimes[entry.StaticIndex] == 2)
                {
                    TGlobal? target = entry.PerEntityIndex >= 0 ? entityGlobals[entry.PerEntityIndex] : entry.Global;
                    target?.SetDefaults(entity);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(instTimes, clearArray: false);
        }
    }

    private static void OnModItemAutoStaticDefaults(ModItemAutoStaticOrig orig, ModItem self)
    {
        if (self is null || Main.dedServ)
        {
            orig(self!);
            return;
        }

        string texture = self.Texture;
        if (TryGetOwnedModSubPath(self.Mod, texture, out string subPath))
        {
            TextureAssets.Item[self.Item.type] = RequestTextureForAutoStatic(self.Mod, subPath);

            string flameSubPath = subPath + "_Flame";
            if (self.Mod.RootContentSource.HasAsset(flameSubPath))
            {
                TextureAssets.ItemFlame[self.Item.type] = RequestTextureForAutoStatic(self.Mod, flameSubPath);
            }

            self.Item.ResearchUnlockCount = 1;
            Interlocked.Increment(ref _autoStaticFastCalls);
            return;
        }

        orig(self);
    }

    private static void OnModProjectileAutoStaticDefaults(ModProjAutoStaticOrig orig, ModProjectile self)
    {
        if (self is null || Main.dedServ)
        {
            orig(self!);
            return;
        }

        string texture = self.Texture;
        if (TryGetOwnedModSubPath(self.Mod, texture, out string subPath))
        {
            int type = self.Projectile.type;
            TextureAssets.Projectile[type] = RequestTextureForAutoStatic(self.Mod, subPath);
            Main.projFrames[type] = 1;
            if (self.Projectile.hostile)
            {
                Main.projHostile[type] = true;
            }

            if (self.Projectile.aiStyle == 7)
            {
                Main.projHook[type] = true;
            }

            Interlocked.Increment(ref _autoStaticFastCalls);
            return;
        }

        orig(self);
    }

    private static void OnModNpcAutoStaticDefaults(ModNpcAutoStaticOrig orig, ModNPC self)
    {
        if (self is null || Main.dedServ)
        {
            orig(self!);
            return;
        }

        string texture = self.Texture;
        if (TryGetOwnedModSubPath(self.Mod, texture, out string subPath))
        {
            int type = self.NPC.type;
            TextureAssets.Npc[type] = RequestTextureForAutoStatic(self.Mod, subPath);
            if (self.Banner != 0 && self.BannerItem != 0)
            {
                if (_npcBannerToItem is null || _npcItemToBanner is null)
                {
                    orig(self);
                    return;
                }

                _npcBannerToItem[self.Banner] = self.BannerItem;
                _npcItemToBanner[self.BannerItem] = self.Banner;
            }

            if (self.NPC.lifeMax > 32767 || self.NPC.boss)
            {
                Main.npcLifeBytes[type] = 4;
            }
            else if (self.NPC.lifeMax > 127)
            {
                Main.npcLifeBytes[type] = 2;
            }
            else
            {
                Main.npcLifeBytes[type] = 1;
            }

            Interlocked.Increment(ref _autoStaticFastCalls);
            return;
        }

        orig(self);
    }

    private static Asset<Texture2D> RequestTextureForAutoStatic(Mod mod, string subPath)
    {
        Asset<Texture2D> asset = PerfFixes.LazyTexturesPatch.RequestDeferredOrAsync(mod, subPath, out bool deferred);
        if (deferred)
        {
            Interlocked.Increment(ref _autoStaticDeferredTextures);
        }

        return asset;
    }

    private static bool TryGetOwnedModSubPath(Mod? mod, string? fullTexturePath, out string subPath)
    {
        if (mod is not null &&
            mod.Assets is not null &&
            !string.IsNullOrEmpty(fullTexturePath))
        {
            string modName = mod.Name;
            if (fullTexturePath.Length > modName.Length + 1 &&
                fullTexturePath[modName.Length] == '/' &&
                fullTexturePath.StartsWith(modName, StringComparison.Ordinal))
            {
                subPath = fullTexturePath.Substring(modName.Length + 1);
                return true;
            }
        }

        subPath = string.Empty;
        return false;
    }

    private static void ResolveAssetTransferAccessors()
    {
        try
        {
            FieldInfo? queueField = typeof(AssetRepository).GetField("_assetTransferQueue", AnyFlags);
            FieldInfo? lockField = typeof(AssetRepository).GetField("_requestLock", AnyFlags);
            MethodInfo? isMainGetter = typeof(AssetRepository).GetMethod("get_IsMainThread", AnyFlags, null, Type.EmptyTypes, null);

            if (queueField is null || lockField is null || isMainGetter is null)
            {
                return;
            }

            _getAssetQueue = EmitFieldGetter<AssetRepository, ConcurrentQueue<Action>?>(queueField);
            _getAssetLock = EmitFieldGetter<AssetRepository, object?>(lockField);
            _assetIsMainThread = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), isMainGetter);
        }
        catch
        {
            _getAssetQueue = null;
            _getAssetLock = null;
            _assetIsMainThread = null;
        }
    }

    private static Func<TTarget, TField> EmitFieldGetter<TTarget, TField>(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"SetupContentFast_Get_{field.DeclaringType?.Name}_{field.Name}",
            typeof(TField),
            new[] { typeof(TTarget) },
            typeof(SetupContentFastPathPatch),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Ret);
        return (Func<TTarget, TField>)dm.CreateDelegate(typeof(Func<TTarget, TField>));
    }

    private static bool TryAddHook(List<IDisposable> created, MethodInfo? target, Delegate hook, DetourConfig order)
    {
        if (target is null)
        {
            return false;
        }

        try
        {
            created.Add(new Hook(target, hook, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLoad] SetupContentFastPath skipped {target.DeclaringType?.Name}.{target.Name}: {ex.Message}");
            return false;
        }
    }

    private static long ElapsedMs(long startTimestamp) =>
        (long)((double)(Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency);

    private static string OnOff(bool value) => value ? "on" : "off";
}
