using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Content.Sources;
using ReLogic.Threading;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.Graphics.Renderers;
using Terraria.ID;
using Terraria.Initializers;
using Terraria.ModLoader;
using Terraria.Utilities;
using OpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates big.LITTLE parallel barrier stalls, per-frame asset-lookup monitor contention,
/// and unnecessary off-screen purely-visual draw work:
/// <list type="number">
/// <item><see cref="PerfConfig.BigLittleParallelTuning"/>: caps <see cref="FastParallel.For"/>
/// worker slices to prime/performance core counts (with zero-allocation inline execution for
/// small ranges and pooled synchronization state) so the main thread stops stalling on slow
/// efficiency-core ThreadPool wakes in <c>ManualResetEventSlim.Wait</c>.</item>
/// <item><see cref="PerfConfig.AssetLookupCache"/>: replaces newly created
/// <see cref="AssetRepository"/> instances with <see cref="CachedAssetRepository"/>, providing
/// a lock-free read-through fast path for already-<see cref="AssetState.Loaded"/> assets across
/// all generic <c>Request&lt;T&gt;</c> instantiations without unsafe generic detours, cleanly
/// invalidated on <see cref="AssetRepository.SetSources"/>, disposal, and
/// <see cref="ModLoader.Unload"/>.</item>
/// <item><see cref="PerfConfig.OffscreenVisualDrawCulling"/>: strictly draw-only,
/// <see cref="IlConflictGuard"/>-guarded off-screen culling (<c>±400 px</c> padded viewport
/// margin) for dust, gore, world particles, and ordinary non-extended projectiles while
/// protecting boss lasers, beams, trails, and extended visuals.</item>
/// </list>
/// </summary>
public static class ParallelAndLockPatch
{
    // Keep per-frame lighting/metaball/particle loops inline on big.LITTLE SoCs to avoid LITTLE-core barrier stalls;
    // all-big SoCs (Snapdragon 8 Elite, Dimensity 9300/9400) have no slow LITTLE cluster so smaller slices scale cleanly.
    internal const int MinItemsPerWorker = 4096;
    internal const int AllBigMinItemsPerWorker = 48;
    internal const int MaxBigLittleWorkers = 3;
    internal const int MaxAllBigWorkers = 4;
    internal const int AllBigMinPeakFreqKHz = 2_500_000;
    internal const int AllBigMinCoreFreqKHz = 1_800_000;
    private static readonly int ConfiguredBigLittleMinItems = ReadBigLittleMinItemsEnv();
    private static readonly bool IsAllBigSoc = DetectAllBigTopology();
    internal const int DefaultVanillaProjFluff = 480;
    internal const int OffscreenVisualDrawMargin = 400;
    internal const float SpecialDustDrawMargin = 1050f;
    private const int DeadlockTimeoutMs = 10000;
    private const int MaxCachedAssetsPerRepo = 8192;

    private delegate void FastParallelForOrig(int fromInclusive, int toExclusive, ParallelForAction callback, object? context);
    private delegate void FastParallelForHook(FastParallelForOrig orig, int fromInclusive, int toExclusive, ParallelForAction callback, object? context);
    private delegate void TileLightExportOrig(TileLightScanner self, Rectangle area, LightMap outputMap, TileLightScannerOptions options);
    private delegate void TileLightExportHook(TileLightExportOrig orig, TileLightScanner self, Rectangle area, LightMap outputMap, TileLightScannerOptions options);
    private delegate LightMaskMode GetTileMaskDelegate(TileLightScanner self, Tile tile);
    private delegate void GetTileLightDelegate(TileLightScanner self, int x, int y, out Vector3 outputColor);
    private delegate void ApplySurfaceLightDelegate(TileLightScanner self, Tile tile, int x, int y, ref Vector3 lightColor);
    private delegate void ApplyHellLightDelegate(TileLightScanner self, Tile tile, int x, int y, ref Vector3 lightColor);
    private delegate void ApplyWallLightDelegate(TileLightScanner self, Tile tile, int x, int y, ref FastRandom localRandom, ref Vector3 lightColor);
    private delegate void ApplyTileLightDelegate(TileLightScanner self, Tile tile, int x, int y, ref FastRandom localRandom, ref Vector3 lightColor);
    private delegate void ApplyLiquidLightDelegate(TileLightScanner self, Tile tile, ref Vector3 lightColor);
    private delegate void ParticleDrawOrig(ParticleRenderer self, SpriteBatch spriteBatch);
    private delegate void ParticleDrawHook(ParticleDrawOrig orig, ParticleRenderer self, SpriteBatch spriteBatch);
    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);
    private delegate bool TransferAssetsOrig(AssetRepository self);
    private delegate bool TransferAssetsHook(TransferAssetsOrig orig, AssetRepository self);

    private sealed class TileLightExportContext
    {
        public TileLightScanner? Scanner;
        public Rectangle Area;
        public Vector3[]? Colors;
        public LightMaskMode[]? Masks;
        public int Height;
        public FastRandom SeedRandom;
        public int WorldSurface;
        public int UnderworldLayer;
        public bool DrawInvisibleWalls;
        public float SurfR;
        public float SurfG;
        public float SurfB;
        public float SurfAvg;
        public float ShimmerMul;
        public float SkyR;
        public float SkyG;
        public float SkyB;
        public float LiquidAlpha13;
        public float DiscoR;
        public float DiscoG;
        public float DiscoB;
        public float HellR;
        public float HellG;
        public float HellB;
        public float LavaLight;
        public float LavaG;
        public float LavaB;
        public float Shimmer1;
        public float Shimmer2;
        public float ShimmerR;
        public float ShimmerG;
        public float ShimmerB;
        public bool UseDelegateAllTiles;
        public bool UseDelegateLiquidTiles;
    }

    private static readonly object RepoRegistryLock = new();
    private static readonly List<WeakReference<CachedAssetRepository>> LiveRepositories = new();
    private static readonly List<IDisposable> AssetFactoryHooks = new();

    private static volatile bool _parallelTuningActive;
    private static volatile bool _tileLightExportActive;
    private static volatile bool _assetCacheActive;
    private static ParallelBatch? _pooledBatch;
    private static Func<AssetRepository, ConcurrentQueue<Action>?>? _getAssetTransferQueue;
    private static Func<AssetRepository, object?>? _getAssetRequestLock;
    private static Func<bool>? _assetIsMainThread;
    private static Func<bool>? _getModLoaderIsLoading;
    private static readonly long AssetTransferBudgetTicks = Math.Max(1L, (long)(Stopwatch.Frequency * 0.0020));
    private static uint _assetTransferFrameSeq;
    private static long _assetTransferFrameStart;
    private static int _assetTransferFrameItems;

    private static Action<TileLightScanner, bool>? _setDrawInvisibleWalls;
    private static Func<TileLightScanner, FastRandom>? _getTileLightRandom;
    private static Func<LightMap, Vector3[]?>? _getLightMapColors;
    private static Func<LightMap, LightMaskMode[]?>? _getLightMapMasks;
    private static GetTileMaskDelegate? _getTileMask;
    private static GetTileLightDelegate? _getTileLight;
    private static ApplySurfaceLightDelegate? _applySurfaceLight;
    private static ApplyHellLightDelegate? _applyHellLight;
    private static ApplyWallLightDelegate? _applyWallLight;
    private static ApplyTileLightDelegate? _applyTileLight;
    private static ApplyLiquidLightDelegate? _applyLiquidLight;
    private static bool _useGetTileLightDelegate;
    private static bool _getTileLightOnlyInSubworld;
    private static bool _getTileLightOnlyOnLiquids;
    private static PropertyInfo? _tileLightSubworldCurrentProp;
    private static bool _canInlineGetTileMask;
    private static bool _canFastSkipSurfaceLight;
    private static bool _canFastSkipHellLight;
    private static bool _canFastSkipWallLight;
    private static bool _canFastSkipTileLight;
    private static bool _canFastSkipLiquidLight;
    private static bool[] _wallEmitsLightMask = Array.Empty<bool>();
    private static readonly TileLightExportContext ReusableTileLightContext = new();
    private static readonly ParallelForAction ExportTileLightSliceDelegate = ExportTileLightSlice;

    private static bool _inDrawFrame;
    private static uint _drawFrameSeq;
    private static uint _viewportCachedSeq;
    private static bool _cachedViewportValid;
    private static float _cachedScreenX;
    private static float _cachedScreenY;
    private static int _cachedScreenWidth;
    private static int _cachedScreenHeight;
    private static float _cachedZoomX;
    private static float _cachedZoomY;
    private static float _cachedVLeft;
    private static float _cachedVTop;
    private static float _cachedVWidth;
    private static float _cachedVHeight;

    /// <summary>
    /// Drop-in <see cref="AssetRepository"/> subclass with a lock-free read-through cache
    /// for already-<see cref="AssetState.Loaded"/> assets. Uses standard virtual generic dispatch
    /// so every <c>Request&lt;T&gt;</c> instantiation (<c>Texture2D</c>, <c>Effect</c>,
    /// <c>SoundEffect</c>, fonts, custom mod assets) works safely on CoreCLR shared generics.
    /// </summary>
    internal sealed class CachedAssetRepository : AssetRepository
    {
        private readonly ConcurrentDictionary<string, IAsset> _loadedCache = new(StringComparer.Ordinal);
        private volatile bool _cacheEnabled;
        private int _reloading;
        private int _cachedCount;

        public CachedAssetRepository(AssetReaderCollection? readers, IEnumerable<IContentSource>? sources = null)
            : base(readers, sources)
        {
        }

        internal bool CacheEnabled
        {
            get => _cacheEnabled;
            set
            {
                if (!value)
                {
                    _cacheEnabled = false;
                    _loadedCache.Clear();
                    Interlocked.Exchange(ref _cachedCount, 0);
                }
                else
                {
                    _cacheEnabled = true;
                }
            }
        }

        internal int CachedEntryCount => Volatile.Read(ref _cachedCount);

        internal void ClearCache()
        {
            _loadedCache.Clear();
            Interlocked.Exchange(ref _cachedCount, 0);
        }

        public override Asset<T> Request<T>(string assetName, AssetRequestMode mode = AssetRequestMode.AsyncLoad)
        {
            if (_cacheEnabled &&
                Volatile.Read(ref _reloading) == 0 &&
                !IsDisposed &&
                !string.IsNullOrEmpty(assetName))
            {
                if (_loadedCache.TryGetValue(assetName, out IAsset? directCached) &&
                    directCached is Asset<T> directTyped &&
                    directTyped.State == AssetState.Loaded &&
                    !directTyped.IsDisposed)
                {
                    return directTyped;
                }

                string cleanName = AssetPathHelper.CleanPath(assetName);
                if (!ReferenceEquals(cleanName, assetName) &&
                    !string.IsNullOrEmpty(cleanName) &&
                    _loadedCache.TryGetValue(cleanName, out IAsset? cached) &&
                    cached is Asset<T> typed &&
                    typed.State == AssetState.Loaded &&
                    !typed.IsDisposed)
                {
                    if (Volatile.Read(ref _cachedCount) < MaxCachedAssetsPerRepo && _loadedCache.TryAdd(assetName, typed))
                    {
                        Interlocked.Increment(ref _cachedCount);
                    }
                    return typed;
                }

                Asset<T> asset = base.Request<T>(assetName, mode);
                if (_cacheEnabled &&
                    Volatile.Read(ref _reloading) == 0 &&
                    !IsDisposed &&
                    !string.IsNullOrEmpty(cleanName) &&
                    asset.State == AssetState.Loaded &&
                    !asset.IsDisposed &&
                    (Volatile.Read(ref _cachedCount) < MaxCachedAssetsPerRepo || _loadedCache.ContainsKey(cleanName)))
                {
                    if (_loadedCache.TryAdd(cleanName, asset))
                    {
                        Interlocked.Increment(ref _cachedCount);
                    }
                    else
                    {
                        _loadedCache[cleanName] = asset;
                    }
                    if (!ReferenceEquals(cleanName, assetName) &&
                        Volatile.Read(ref _cachedCount) < MaxCachedAssetsPerRepo &&
                        _loadedCache.TryAdd(assetName, asset))
                    {
                        Interlocked.Increment(ref _cachedCount);
                    }
                }

                return asset;
            }

            return base.Request<T>(assetName, mode);
        }

        public override void SetSources(IEnumerable<IContentSource> sources, AssetRequestMode mode = AssetRequestMode.ImmediateLoad)
        {
            Interlocked.Increment(ref _reloading);
            _loadedCache.Clear();
            Interlocked.Exchange(ref _cachedCount, 0);
            try
            {
                base.SetSources(sources, mode);
            }
            finally
            {
                _loadedCache.Clear();
                Interlocked.Exchange(ref _cachedCount, 0);
                Interlocked.Decrement(ref _reloading);
            }
        }

        protected override void Dispose(bool disposing)
        {
            _cacheEnabled = false;
            _loadedCache.Clear();
            Interlocked.Exchange(ref _cachedCount, 0);
            base.Dispose(disposing);
        }
    }

    private sealed class ParallelBatch
    {
        private readonly SliceWorkItem[] _slices;
        private readonly ManualResetEventSlim _waitHandle = new(initialState: false, spinCount: 20);
        private int _remaining;
        private int _done;
        private ExceptionDispatchInfo? _workerException;

        public ParallelBatch(int maxWorkerSlices)
        {
            _slices = new SliceWorkItem[maxWorkerSlices];
            for (int i = 0; i < maxWorkerSlices; i++)
            {
                _slices[i] = new SliceWorkItem(this);
            }
        }

        public void Reset(int queuedCount)
        {
            _workerException = null;
            _remaining = queuedCount;
            Volatile.Write(ref _done, 0);
            _waitHandle.Reset();
        }

        public void QueueSlice(int slot, ParallelForAction callback, int start, int end, object? context)
        {
            SliceWorkItem slice = _slices[slot];
            slice.Prepare(callback, start, end, context);
            ThreadPool.UnsafeQueueUserWorkItem(slice, preferLocal: false);
        }

        public bool WaitForWorkers(int timeoutMs)
        {
            if (Volatile.Read(ref _done) != 0)
            {
                return true;
            }

            if (!_waitHandle.Wait(timeoutMs))
            {
                return false;
            }

            // Ensure the final worker has completed Set() and written _done before reuse.
            var spin = new SpinWait();
            while (Volatile.Read(ref _done) == 0)
            {
                spin.SpinOnce();
            }

            return true;
        }

        public int RemainingCount => Volatile.Read(ref _remaining);

        public ExceptionDispatchInfo? TakeWorkerException()
        {
            ExceptionDispatchInfo? captured = _workerException;
            _workerException = null;
            return captured;
        }

        public void ClearSliceReferences(int queuedCount)
        {
            for (int i = 0; i < queuedCount; i++)
            {
                _slices[i].Clear();
            }
        }

        private void OnSliceCompleted(ExceptionDispatchInfo? exception)
        {
            if (exception is not null)
            {
                Interlocked.CompareExchange(ref _workerException, exception, null);
            }

            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                _waitHandle.Set();
                Volatile.Write(ref _done, 1);
            }
        }

        private sealed class SliceWorkItem : IThreadPoolWorkItem
        {
            private readonly ParallelBatch _owner;
            private ParallelForAction? _callback;
            private int _start;
            private int _end;
            private object? _context;

            public SliceWorkItem(ParallelBatch owner)
            {
                _owner = owner;
            }

            public void Prepare(ParallelForAction callback, int start, int end, object? context)
            {
                _callback = callback;
                _start = start;
                _end = end;
                _context = context;
            }

            public void Clear()
            {
                _callback = null;
                _context = null;
            }

            public void Execute()
            {
                ExceptionDispatchInfo? caught = null;
                try
                {
                    if (_start != _end)
                    {
                        _callback!(_start, _end, _context!);
                    }
                }
                catch (Exception ex)
                {
                    caught = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    _owner.OnSliceCompleted(caught);
                }
            }
        }
    }

    /// <summary>
    /// Installs or removes the <see cref="CachedAssetRepository"/> factory ILHooks ahead of
    /// <see cref="AssetInitializer.CreateAssetServices"/> and <see cref="Mod.PrepareAssets"/>.
    /// Does nothing when <see cref="PerfConfig.AssetLookupCache"/> is disabled.
    /// </summary>
    internal static void SyncAssetRepositoryHooks(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!config.AssetLookupCache)
        {
            ShutdownAssetRepositoryHooks();
            return;
        }

        lock (RepoRegistryLock)
        {
            _assetCacheActive = true;
            SetLiveRepositoriesCacheEnabledLocked(true);

            if (AssetFactoryHooks.Count > 0)
            {
                return;
            }

            var factoryOrder = new DetourConfig("app.com.tmlpocket.perf.assetcache.factory", priority: 920);
            int installed = 0;

            TryAddAssetFactoryHook(
                "AssetLookupCache.CreateAssetServices",
                PerfPatchManager.Method(typeof(AssetInitializer), nameof(AssetInitializer.CreateAssetServices), typeof(GameServiceContainer)),
                factoryOrder,
                ref installed);

            TryAddAssetFactoryHook(
                "AssetLookupCache.ModPrepareAssets",
                PerfPatchManager.Method(typeof(Mod), "PrepareAssets"),
                factoryOrder,
                ref installed);

            // Do not ILHook ModLoader.PrepareAssets: it calls Assembly.GetExecutingAssembly(), which
            // resolves to the anonymous DynamicMethod assembly inside MonoMod and breaks embedded UI assets.
            Console.WriteLine($"[MobilePerfAssetCache] Factory hooks ready (installed={installed}/2).");
        }
    }

    internal static void ShutdownAssetRepositoryHooks()
    {
        List<IDisposable> toDispose;
        lock (RepoRegistryLock)
        {
            _assetCacheActive = false;
            SetLiveRepositoriesCacheEnabledLocked(false);

            if (AssetFactoryHooks.Count == 0)
            {
                return;
            }

            toDispose = new List<IDisposable>(AssetFactoryHooks);
            AssetFactoryHooks.Clear();
        }

        for (int i = toDispose.Count - 1; i >= 0; i--)
        {
            toDispose[i].Dispose();
        }
    }

    internal static void InvalidateAllAssetCaches(bool keepEnabled = false)
    {
        lock (RepoRegistryLock)
        {
            _assetCacheActive = keepEnabled;
            for (int i = LiveRepositories.Count - 1; i >= 0; i--)
            {
                if (!LiveRepositories[i].TryGetTarget(out CachedAssetRepository? repo))
                {
                    LiveRepositories.RemoveAt(i);
                    continue;
                }

                if (keepEnabled)
                {
                    repo.ClearCache();
                    repo.CacheEnabled = true;
                }
                else
                {
                    repo.CacheEnabled = false;
                }
            }
        }
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        bool needParallel = config.BigLittleParallelTuning;
        bool needTileLightExport = needParallel || config.SimdLightBlur || config.HotLoopPooling;
        bool needAssetCache = config.AssetLookupCache;
        bool needVisualCull = config.OffscreenVisualDrawCulling;

        if (!needParallel && !needTileLightExport && !needAssetCache && !needVisualCull)
        {
            _parallelTuningActive = false;
            _tileLightExportActive = false;
            InvalidateAllAssetCaches(keepEnabled: false);
            return created;
        }

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.parallellock", priority: 900);
            int visualHooks = 0;

            if (needParallel)
            {
                _parallelTuningActive = true;
                created.Add(new Hook(
                    PerfPatchManager.Method(
                        typeof(FastParallel),
                        nameof(FastParallel.For),
                        typeof(int), typeof(int), typeof(ParallelForAction), typeof(object)),
                    (FastParallelForHook)OnFastParallelFor,
                    hookOrder));
            }
            else
            {
                _parallelTuningActive = false;
            }

            if (needTileLightExport)
            {
                TryInstallTileLightExportFastPath(created);
            }
            else
            {
                _tileLightExportActive = false;
            }

            if (needAssetCache)
            {
                SyncAssetRepositoryHooks(config);
                TryInstallAssetTransferFastPath(created, hookOrder);
            }
            else
            {
                InvalidateAllAssetCaches(keepEnabled: false);
            }

            if (needVisualCull)
            {
                created.Add(new Hook(
                    PerfPatchManager.Method(typeof(Main), "DoDraw", typeof(GameTime)),
                    (DoDrawHook)OnMainDoDrawViewportCache,
                    new DetourConfig("app.com.tmlpocket.perf.parallellock.viewport", priority: 950)));

                GuardedHookResult drawProjResult = IlConflictGuard.TryInstallILHook(
                    "VisualDrawCull.DrawProj",
                    PerfPatchManager.Method(typeof(Main), nameof(Main.DrawProj), typeof(int)),
                    TryApplyDrawProjCull,
                    config: hookOrder);
                if (drawProjResult.Hook is not null)
                {
                    created.Add(drawProjResult.Hook);
                    visualHooks++;
                }

                GuardedHookResult drawDustResult = IlConflictGuard.TryInstallILHook(
                    "VisualDrawCull.DrawDust",
                    PerfPatchManager.Method(typeof(Main), "DrawDust"),
                    TryApplyDrawDustCull,
                    config: hookOrder);
                if (drawDustResult.Hook is not null)
                {
                    created.Add(drawDustResult.Hook);
                    visualHooks++;
                }

                if (!config.OffscreenGoreCulling)
                {
                    GuardedHookResult drawGoreResult = IlConflictGuard.TryInstallILHook(
                        "VisualDrawCull.DrawGore",
                        PerfPatchManager.Method(typeof(Main), "DrawGore"),
                        TryApplyDrawGoreVisualCull,
                        config: hookOrder);
                    if (drawGoreResult.Hook is not null)
                    {
                        created.Add(drawGoreResult.Hook);
                        visualHooks++;
                    }

                    GuardedHookResult drawGoreBehindResult = IlConflictGuard.TryInstallILHook(
                        "VisualDrawCull.DrawGoreBehind",
                        PerfPatchManager.Method(typeof(Main), "DrawGoreBehind"),
                        TryApplyDrawGoreVisualCull,
                        config: hookOrder);
                    if (drawGoreBehindResult.Hook is not null)
                    {
                        created.Add(drawGoreBehindResult.Hook);
                        visualHooks++;
                    }
                }

                if (!config.OffscreenDustCulling)
                {
                    created.Add(new Hook(
                        PerfPatchManager.Method(typeof(ParticleRenderer), nameof(ParticleRenderer.Draw), typeof(SpriteBatch)),
                        (ParticleDrawHook)OnParticleRendererDrawVisualCull,
                        hookOrder));
                    visualHooks++;
                }
            }

            created.Insert(0, new StateResetDisposable());
            int effectiveMinItems = IsAllBigSoc ? AllBigMinItemsPerWorker : ConfiguredBigLittleMinItems;
            int effectiveMaxWorkers = IsAllBigSoc ? MaxAllBigWorkers : MaxBigLittleWorkers;
            Console.WriteLine(
                $"[MobilePerfParallelLock] Active: parallelTune={(needParallel ? "on" : "off")} " +
                $"(topology={(IsAllBigSoc ? "all-big" : "big.LITTLE")}, maxWorkers={ComputeTunedWorkerCount(effectiveMinItems * effectiveMaxWorkers, Environment.ProcessorCount, false)}, minItems={effectiveMinItems}), " +
                $"assetCache={(needAssetCache ? "on" : "off")}, " +
                $"visualDrawCull={(needVisualCull ? $"on(hooks={visualHooks},margin={OffscreenVisualDrawMargin}px)" : "off")}.");
            return created;
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetModLifecycleState();
            throw;
        }
    }

    internal static void For(int fromInclusive, int toExclusive, ParallelForAction callback, object? context = null)
    {
        if (_parallelTuningActive)
        {
            ExecuteTunedParallelFor(fromInclusive, toExclusive, callback, context);
            return;
        }

        FastParallel.For(fromInclusive, toExclusive, callback, context);
    }

    internal static int ParseBigLittleMinItems(string? rawValue)
    {
        if (!string.IsNullOrWhiteSpace(rawValue) &&
            int.TryParse(rawValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
            parsed > 0)
        {
            return Math.Clamp(parsed, 16, 65536);
        }

        return MinItemsPerWorker;
    }

    private static int ReadBigLittleMinItemsEnv() =>
        ParseBigLittleMinItems(Environment.GetEnvironmentVariable("TML_PERF_PARALLEL_MIN_ITEMS"));

    internal static int ComputeTunedWorkerCount(
        int range,
        int processorCount,
        bool forceOnCallingThread,
        bool? isAllBigOverride = null,
        int? bigLittleMinItemsOverride = null)
    {
        if (forceOnCallingThread || range <= 0 || processorCount <= 2)
        {
            return 1;
        }

        bool allBig = isAllBigOverride ?? IsAllBigSoc;
        int maxCoreWorkers = allBig ? MaxAllBigWorkers : MaxBigLittleWorkers;
        int minItems = allBig ? AllBigMinItemsPerWorker : (bigLittleMinItemsOverride ?? ConfiguredBigLittleMinItems);
        int maxByCores = processorCount >= 6
            ? maxCoreWorkers
            : processorCount >= 4 ? 2 : 1;

        int maxByWork = range / Math.Max(1, minItems);
        if (maxByWork <= 1)
        {
            return 1;
        }

        return Math.Min(maxByCores, Math.Min(maxByWork, range));
    }

    internal static bool ClassifyAllBigTopology(ReadOnlySpan<int> capacities, ReadOnlySpan<int> maxFreqsKHz)
    {
        if (maxFreqsKHz.Length < 4)
        {
            return false;
        }

        int minFreq = int.MaxValue;
        int maxFreq = 0;
        for (int i = 0; i < maxFreqsKHz.Length; i++)
        {
            int freq = maxFreqsKHz[i];
            if (freq <= 0)
            {
                return false;
            }
            if (freq < minFreq) minFreq = freq;
            if (freq > maxFreq) maxFreq = freq;
        }

        // Guard against homogeneous all-LITTLE 8-core SoCs (e.g. Helio G25/G35/G37, Unisoc SC9863A, SD 439)
        // whose cores have identical capacity/clock (100% >= 55%) but low peak frequency.
        if (maxFreq < AllBigMinPeakFreqKHz || minFreq < AllBigMinCoreFreqKHz)
        {
            return false;
        }

        if (capacities.Length == maxFreqsKHz.Length)
        {
            int minCap = int.MaxValue;
            int maxCap = 0;
            bool validCaps = true;
            for (int i = 0; i < capacities.Length; i++)
            {
                int cap = capacities[i];
                if (cap <= 0)
                {
                    validCaps = false;
                    break;
                }
                if (cap < minCap) minCap = cap;
                if (cap > maxCap) maxCap = cap;
            }

            if (validCaps && maxCap > 0)
            {
                return (long)minCap * 100L >= (long)maxCap * 55L;
            }
        }

        return (long)minFreq * 100L >= (long)maxFreq * 55L;
    }

    private static bool DetectAllBigTopology()
    {
        try
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            {
                return false;
            }

            int limit = Math.Clamp(Environment.ProcessorCount, 0, 32);
            if (limit < 4)
            {
                return false;
            }

            Span<int> freqs = stackalloc int[limit];
            if (!TryReadCpuAttributes("cpufreq/cpuinfo_max_freq", freqs))
            {
                return false;
            }

            Span<int> caps = stackalloc int[limit];
            bool hasCaps = TryReadCpuAttributes("cpu_capacity", caps);
            return ClassifyAllBigTopology(hasCaps ? caps : ReadOnlySpan<int>.Empty, freqs);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadCpuAttributes(string attribute, Span<int> dest)
    {
        for (int cpu = 0; cpu < dest.Length; cpu++)
        {
            string path = $"/sys/devices/system/cpu/cpu{cpu}/{attribute}";
            if (!File.Exists(path))
            {
                return false;
            }

            if (!int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value <= 0)
            {
                return false;
            }

            dest[cpu] = value;
        }

        return true;
    }

    internal static void ExecuteTunedParallelFor(
        int fromInclusive,
        int toExclusive,
        ParallelForAction callback,
        object? context = null,
        int? processorCountOverride = null)
    {
        int range = toExclusive - fromInclusive;
        if (range <= 0)
        {
            return;
        }

        int processorCount = processorCountOverride ?? Environment.ProcessorCount;
        int workerCount = ComputeTunedWorkerCount(range, processorCount, FastParallel.ForceTasksOnCallingThread);
        if (workerCount <= 1)
        {
            callback(fromInclusive, toExclusive, context!);
            return;
        }

        (long completedBefore, long pendingBefore) = (ThreadPool.CompletedWorkItemCount, ThreadPool.PendingWorkItemCount);
        int baseSize = range / workerCount;
        int remainder = range % workerCount;
        int queuedCount = workerCount - 1;

        ParallelBatch batch = Interlocked.Exchange(ref _pooledBatch, null) ?? new ParallelBatch(Math.Max(MaxBigLittleWorkers, MaxAllBigWorkers) - 1);
        batch.Reset(queuedCount);

        int cursor = toExclusive;
        for (int s = workerCount - 1; s >= 1; s--)
        {
            int size = baseSize + (s < remainder ? 1 : 0);
            int start = cursor - size;
            int end = cursor;
            cursor = start;
            batch.QueueSlice(s - 1, callback, start, end, context);
        }

        ExceptionDispatchInfo? callerException = null;
        try
        {
            if (fromInclusive < cursor)
            {
                callback(fromInclusive, cursor, context!);
            }
        }
        catch (Exception ex)
        {
            callerException = ExceptionDispatchInfo.Capture(ex);
        }

        if (!batch.WaitForWorkers(DeadlockTimeoutMs))
        {
            // Abandon timed-out batch instead of pooling so late workers never corrupt future runs.
            (long completedAfter, long pendingAfter) = (ThreadPool.CompletedWorkItemCount, ThreadPool.PendingWorkItemCount);
            var deadlock = new Exception(
                $"Fatal Deadlock in FastParallelFor. Tasks Queued: {queuedCount}, Unfinished: {batch.RemainingCount}, Proc Count: {processorCount}\n\t" +
                $"ThreadPool Completed: {completedAfter} (+{completedAfter - completedBefore}), Pending: {pendingAfter} ({pendingAfter - pendingBefore:+0;-#})");
            deadlock.Data["dump"] = "normal";
            throw deadlock;
        }

        ExceptionDispatchInfo? workerException = batch.TakeWorkerException();
        batch.ClearSliceReferences(queuedCount);
        Interlocked.CompareExchange(ref _pooledBatch, batch, null);

        callerException?.Throw();
        workerException?.Throw();
    }

    internal static AssetRepository CreateCachedAssetRepository(
        AssetReaderCollection? readers,
        IEnumerable<IContentSource>? sources)
    {
        var repo = new CachedAssetRepository(readers, sources)
        {
            CacheEnabled = _assetCacheActive,
        };

        lock (RepoRegistryLock)
        {
            for (int i = LiveRepositories.Count - 1; i >= 0; i--)
            {
                if (!LiveRepositories[i].TryGetTarget(out _))
                {
                    LiveRepositories.RemoveAt(i);
                }
            }

            LiveRepositories.Add(new WeakReference<CachedAssetRepository>(repo));
        }

        return repo;
    }

    internal static bool TryApplyAssetRepositoryFactory(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.OpCode == OpCodes.Newobj &&
                     i.Operand is MethodReference mr &&
                     mr.DeclaringType.FullName == typeof(AssetRepository).FullName &&
                     mr.Name == ".ctor" &&
                     mr.Parameters.Count == 2))
        {
            return false;
        }

        MethodInfo factory = PerfPatchManager.Method(
            typeof(ParallelAndLockPatch),
            nameof(CreateCachedAssetRepository),
            typeof(AssetReaderCollection),
            typeof(IEnumerable<IContentSource>));

        cursor.Next!.OpCode = OpCodes.Call;
        cursor.Next.Operand = il.Import(factory);
        return true;
    }

    internal static bool TryApplyDrawProjCull(ILContext il)
    {
        bool matched = IlConflictGuard.HasExpectedPattern(
            il,
            i => i.MatchLdsfld(typeof(ProjectileID.Sets), nameof(ProjectileID.Sets.DrawScreenCheckFluff)),
            i => i.MatchCall(typeof(Rectangle), nameof(Rectangle.Intersects)),
            i => i.MatchCall(typeof(Main), nameof(Main.DrawProjDirect)));
        if (!matched)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchCall(typeof(Rectangle), nameof(Rectangle.Intersects)),
                i => i.MatchBrfalse(out _)))
        {
            return false;
        }

        ILLabel drawDirectLabel = cursor.DefineLabel();
        cursor.MarkLabel(drawDirectLabel);

        cursor.Index = 0;
        cursor.MoveAfterLabels();
        // Replaces vanilla's per-projectile Camera.ScaledPosition/ScaledSize + Rectangle.Intersects check
        // with our cached-viewport bounds check, jumping straight to DrawProjDirect on hit.
        cursor.Emit(OpCodes.Ldarg_1);
        cursor.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParallelAndLockPatch), nameof(ShouldDrawProjectile), typeof(int))));
        cursor.Emit(OpCodes.Brtrue, drawDirectLabel);
        cursor.Emit(OpCodes.Ret);
        return true;
    }

    internal static bool TryApplyDrawDustCull(ILContext il)
    {
        int dustLocal = -1;
        ILLabel? continueLabel = null;

        bool matched = IlConflictGuard.HasExpectedPattern(
            il,
            i => i.MatchLdsfld(typeof(Main), nameof(Main.dust)),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchStloc(out dustLocal),
            i => i.MatchLdloc(dustLocal),
            i => i.MatchLdfld(typeof(Dust), nameof(Dust.active)),
            i => i.MatchBrfalse(out continueLabel));

        if (!matched || dustLocal < 0 || continueLabel is null)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdloc(dustLocal),
                i => i.MatchLdfld(typeof(Dust), nameof(Dust.active)),
                i => i.MatchBrfalse(out _)))
        {
            return false;
        }

        cursor.MoveAfterLabels();
        cursor.Emit(OpCodes.Ldloc, dustLocal);
        cursor.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParallelAndLockPatch), nameof(ShouldDrawDust), typeof(Dust))));
        cursor.Emit(OpCodes.Brfalse, continueLabel);
        return true;
    }

    internal static bool TryApplyDrawGoreVisualCull(ILContext il)
    {
        int indexLocal = -1;
        ILLabel? continueLabel = null;

        bool matched = IlConflictGuard.HasExpectedPattern(
            il,
            i => i.MatchLdsfld(typeof(Main), nameof(Main.gore)),
            i => i.MatchLdloc(out indexLocal),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchLdfld(typeof(Gore), nameof(Gore.active)),
            i => i.MatchBrfalse(out continueLabel),
            i => i.MatchLdsfld(typeof(Main), nameof(Main.gore)),
            i => i.MatchLdloc(indexLocal),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchLdfld(typeof(Gore), nameof(Gore.type)),
            i => i.MatchLdcI4(0),
            i => i.MatchBle(out _));

        if (!matched || indexLocal < 0 || continueLabel is null)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdfld(typeof(Gore), nameof(Gore.type)),
                i => i.MatchLdcI4(0),
                i => i.MatchBle(out _)))
        {
            return false;
        }

        cursor.MoveAfterLabels();
        cursor.Emit(OpCodes.Ldloc, indexLocal);
        cursor.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParallelAndLockPatch), nameof(ShouldDrawGoreVisual), typeof(int))));
        cursor.Emit(OpCodes.Brfalse, continueLabel);
        return true;
    }

    internal static bool IsProtectedExtendedVisualProjectile(
        Projectile proj,
        int vanillaFluff,
        int trailCacheLength,
        bool isOwnerHeldProj)
    {
        if (vanillaFluff > DefaultVanillaProjFluff || trailCacheLength > 0 || isOwnerHeldProj)
        {
            return true;
        }

        if (proj.minion || proj.sentry || proj.bobber || proj.hide)
        {
            return true;
        }

        if (proj.scale >= 2f || proj.width >= 96 || proj.height >= 96)
        {
            return true;
        }

        if (proj.type >= ProjectileID.Count && proj.ModProjectile is not null)
        {
            MethodInfo? preDraw = proj.ModProjectile.GetType().GetMethod(
                "PreDraw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (preDraw?.DeclaringType != typeof(ModProjectile))
            {
                return true;
            }
        }

        // Protect grapples, harpoons, flails, spears, drills, bobbers, held projectiles, prism beams, and yoyos.
        if (proj.aiStyle is 7 or 13 or 15 or 19 or 20 or 61 or 75 or 84 or 99)
        {
            return true;
        }

        Vector2[]? oldPos = proj.oldPos;
        if (oldPos is { Length: > 0 } && oldPos[0] != Vector2.Zero)
        {
            return true;
        }

        return false;
    }

    internal static int ComputeEffectiveProjectileDrawMargin(
        Projectile proj,
        int vanillaFluff,
        int trailCacheLength,
        bool isOwnerHeldProj)
    {
        if (IsProtectedExtendedVisualProjectile(proj, vanillaFluff, trailCacheLength, isOwnerHeldProj))
        {
            return Math.Max(vanillaFluff, DefaultVanillaProjFluff);
        }

        int scaledFluff = (int)MathF.Ceiling(Math.Max(1f, proj.scale) * Math.Max(vanillaFluff, DefaultVanillaProjFluff));
        return Math.Max(scaledFluff, DefaultVanillaProjFluff);
    }

    private static void OnMainDoDrawViewportCache(DoDrawOrig orig, Main main, GameTime gameTime)
    {
        _drawFrameSeq++;
        _inDrawFrame = true;
        try
        {
            orig(main, gameTime);
        }
        finally
        {
            _inDrawFrame = false;
        }
    }

    private static bool TryGetCachedViewport(out float left, out float top, out float width, out float height)
    {
        if (_inDrawFrame)
        {
            float sx = Main.screenPosition.X;
            float sy = Main.screenPosition.Y;
            int sw = Main.screenWidth;
            int sh = Main.screenHeight;
            Vector2 zoom = Main.GameViewMatrix is not null ? Main.GameViewMatrix.Zoom : Vector2.One;
            if (_viewportCachedSeq == _drawFrameSeq &&
                sx == _cachedScreenX &&
                sy == _cachedScreenY &&
                sw == _cachedScreenWidth &&
                sh == _cachedScreenHeight &&
                zoom.X == _cachedZoomX &&
                zoom.Y == _cachedZoomY)
            {
                left = _cachedVLeft;
                top = _cachedVTop;
                width = _cachedVWidth;
                height = _cachedVHeight;
                return _cachedViewportValid;
            }

            bool valid = ParticleBudgetPatch.TryGetViewport(out left, out top, out width, out height);
            _cachedScreenX = sx;
            _cachedScreenY = sy;
            _cachedScreenWidth = sw;
            _cachedScreenHeight = sh;
            _cachedZoomX = zoom.X;
            _cachedZoomY = zoom.Y;
            _cachedVLeft = left;
            _cachedVTop = top;
            _cachedVWidth = width;
            _cachedVHeight = height;
            _cachedViewportValid = valid;
            _viewportCachedSeq = _drawFrameSeq;
            return valid;
        }

        return ParticleBudgetPatch.TryGetViewport(out left, out top, out width, out height);
    }

    internal static bool ShouldDrawProjectile(int index)
    {
        Projectile[]? projectiles = Main.projectile;
        if (projectiles is null || (uint)index >= (uint)projectiles.Length)
        {
            return true;
        }

        Projectile? proj = projectiles[index];
        if (proj is null || !proj.active)
        {
            return false;
        }

        if (!TryGetCachedViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            return true;
        }

        int type = proj.type;
        int[]? fluffSet = ProjectileID.Sets.DrawScreenCheckFluff;
        int vanillaFluff = fluffSet is not null && (uint)type < (uint)fluffSet.Length
            ? fluffSet[type]
            : DefaultVanillaProjFluff;

        int[]? trailSet = ProjectileID.Sets.TrailCacheLength;
        int trailCacheLength = trailSet is not null && (uint)type < (uint)trailSet.Length
            ? trailSet[type]
            : 0;

        bool isOwnerHeld = false;
        Player[]? players = Main.player;
        if (players is not null && (uint)proj.owner < (uint)players.Length)
        {
            Player? owner = players[proj.owner];
            isOwnerHeld = owner is not null && owner.heldProj == proj.whoAmI;
        }

        int margin = ComputeEffectiveProjectileDrawMargin(proj, vanillaFluff, trailCacheLength, isOwnerHeld);
        return ParticleBudgetPatch.IsRectWithinPaddedBounds(
            proj.position.X,
            proj.position.Y,
            proj.width,
            proj.height,
            vLeft,
            vTop,
            vWidth,
            vHeight,
            margin);
    }

    internal static bool ShouldDrawDust(Dust? dust)
    {
        if (dust is null || !dust.active)
        {
            return false;
        }

        if (!TryGetCachedViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            return true;
        }

        int type = dust.type;
        float margin = (type >= 130 && type <= 134) ||
            (type >= 219 && type <= 223) ||
            type == 226 ||
            type == 278
            ? SpecialDustDrawMargin
            : OffscreenVisualDrawMargin;

        return ParticleBudgetPatch.IsPointWithinPaddedBounds(dust.position, vLeft, vTop, vWidth, vHeight, margin);
    }

    private static bool ShouldDrawGoreVisual(int index)
    {
        Gore[]? gores = Main.gore;
        if (gores is null || (uint)index >= (uint)gores.Length)
        {
            return true;
        }

        Gore? gore = gores[index];
        if (gore is null || !gore.active)
        {
            return false;
        }

        if (!TryGetCachedViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            return true;
        }

        return ParticleBudgetPatch.IsRectWithinPaddedBounds(
            gore.position.X,
            gore.position.Y,
            Math.Max(1, (int)(128f * Math.Max(1f, gore.scale))),
            Math.Max(1, (int)(128f * Math.Max(1f, gore.scale))),
            vLeft,
            vTop,
            vWidth,
            vHeight,
            OffscreenVisualDrawMargin);
    }

    private static void OnParticleRendererDrawVisualCull(ParticleDrawOrig orig, ParticleRenderer self, SpriteBatch spriteBatch)
    {
        if ((!ReferenceEquals(self, Main.ParticleSystem_World_BehindPlayers) &&
             !ReferenceEquals(self, Main.ParticleSystem_World_OverPlayers)) ||
            Main.gameMenu ||
            !TryGetCachedViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            orig(self, spriteBatch);
            return;
        }

        List<IParticle> particles = self.Particles;
        for (int i = 0; i < particles.Count; i++)
        {
            IParticle particle = particles[i];
            if (particle.ShouldBeRemovedFromRenderer)
            {
                continue;
            }

            if (particle is ABasicParticle basic &&
                basic.GetType() == typeof(ABasicParticle) &&
                !ParticleBudgetPatch.IsPointWithinPaddedBounds(
                    basic.LocalPosition + self.Settings.AnchorPosition,
                    vLeft,
                    vTop,
                    vWidth,
                    vHeight,
                    OffscreenVisualDrawMargin * Math.Max(1f, Math.Max(Math.Abs(basic.Scale.X), Math.Abs(basic.Scale.Y)))))
            {
                continue;
            }

            particle.Draw(ref self.Settings, spriteBatch);
        }
    }

    private static void OnFastParallelFor(
        FastParallelForOrig orig,
        int fromInclusive,
        int toExclusive,
        ParallelForAction callback,
        object? context)
    {
        if (!_parallelTuningActive)
        {
            orig(fromInclusive, toExclusive, callback, context);
            return;
        }

        ExecuteTunedParallelFor(fromInclusive, toExclusive, callback, context);
    }

    private static void TryAddAssetFactoryHook(
        string patchName,
        MethodInfo target,
        DetourConfig config,
        ref int installed)
    {
        GuardedHookResult result = IlConflictGuard.TryInstallILHook(
            patchName,
            target,
            TryApplyAssetRepositoryFactory,
            config: config);
        if (result.Hook is not null)
        {
            AssetFactoryHooks.Add(result.Hook);
            installed++;
        }
    }

    private static void SetLiveRepositoriesCacheEnabledLocked(bool enabled)
    {
        for (int i = LiveRepositories.Count - 1; i >= 0; i--)
        {
            if (!LiveRepositories[i].TryGetTarget(out CachedAssetRepository? repo))
            {
                LiveRepositories.RemoveAt(i);
                continue;
            }

            repo.CacheEnabled = enabled;
        }
    }

    private static void ResetModLifecycleState()
    {
        _parallelTuningActive = false;
        _tileLightExportActive = false;
        ReusableTileLightContext.Scanner = null;
        ReusableTileLightContext.Colors = null;
        ReusableTileLightContext.Masks = null;
        _setDrawInvisibleWalls = null;
        _getTileLightRandom = null;
        _getLightMapColors = null;
        _getLightMapMasks = null;
        _getTileLight = null;
        _useGetTileLightDelegate = false;
        _getTileLightOnlyInSubworld = false;
        _getTileLightOnlyOnLiquids = false;
        _tileLightSubworldCurrentProp = null;
        _getTileMask = null;
        _getTileLight = null;
        _useGetTileLightDelegate = false;
        _applySurfaceLight = null;
        _applyHellLight = null;
        _applyWallLight = null;
        _applyTileLight = null;
        _applyLiquidLight = null;
        _canInlineGetTileMask = false;
        _canFastSkipSurfaceLight = false;
        _canFastSkipHellLight = false;
        _canFastSkipWallLight = false;
        _canFastSkipTileLight = false;
        _canFastSkipLiquidLight = false;
        _wallEmitsLightMask = Array.Empty<bool>();
        _inDrawFrame = false;
        _drawFrameSeq = 0;
        _viewportCachedSeq = 0;
        _cachedViewportValid = false;
        _getAssetTransferQueue = null;
        _getAssetRequestLock = null;
        _assetIsMainThread = null;
        _getModLoaderIsLoading = null;
        _assetTransferFrameSeq = 0;
        _assetTransferFrameStart = 0;
        _assetTransferFrameItems = 0;
        InvalidateAllAssetCaches(keepEnabled: false);
    }

    private static void TryInstallAssetTransferFastPath(List<IDisposable> created, DetourConfig hookOrder)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo? queueField = typeof(AssetRepository).GetField("_assetTransferQueue", flags);
            FieldInfo? lockField = typeof(AssetRepository).GetField("_requestLock", flags);
            MethodInfo? isMainThreadGetter = typeof(AssetRepository).GetMethod("get_IsMainThread", flags, null, Type.EmptyTypes, null);
            MethodInfo? transferMethod = typeof(AssetRepository).GetMethod(nameof(AssetRepository.TransferCompletedAssets), flags, null, Type.EmptyTypes, null);
            FieldInfo? isLoadingField = typeof(ModLoader).GetField("isLoading", flags);

            if (queueField is null || lockField is null || isMainThreadGetter is null || transferMethod is null)
            {
                return;
            }

            _getAssetTransferQueue = EmitFieldGetter<AssetRepository, ConcurrentQueue<Action>?>(queueField);
            _getAssetRequestLock = EmitFieldGetter<AssetRepository, object?>(lockField);
            _assetIsMainThread = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), isMainThreadGetter);
            if (isLoadingField is not null && isLoadingField.IsStatic && isLoadingField.FieldType == typeof(bool))
            {
                var dm = new DynamicMethod(
                    "ParallelPatch_Get_ModLoader_isLoading",
                    typeof(bool),
                    Type.EmptyTypes,
                    typeof(ModLoader),
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(EmitOpCodes.Ldsfld, isLoadingField);
                il.Emit(EmitOpCodes.Ret);
                _getModLoaderIsLoading = (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
            }

            created.Add(new Hook(transferMethod, (TransferAssetsHook)OnAssetRepositoryTransferCompletedAssets, hookOrder));
        }
        catch (Exception ex)
        {
            _getAssetTransferQueue = null;
            _getAssetRequestLock = null;
            _assetIsMainThread = null;
            _getModLoaderIsLoading = null;
            Console.WriteLine($"[MobilePerfParallelLock] Skipped AssetRepository.TransferCompletedAssets fast path ({ex.Message}).");
        }
    }

    internal static bool IsGameplayTransferBudgetExhausted()
    {
        return _assetTransferFrameItems > 0 &&
            _assetTransferFrameStart != 0 &&
            Stopwatch.GetTimestamp() - _assetTransferFrameStart >= AssetTransferBudgetTicks;
    }

    private static bool OnAssetRepositoryTransferCompletedAssets(TransferAssetsOrig orig, AssetRepository self)
    {
        if (self is null || self.IsDisposed || _assetIsMainThread is null || !_assetIsMainThread())
        {
            return orig(self!);
        }

        bool isLoading = _getModLoaderIsLoading is not null && _getModLoaderIsLoading();
        bool isGameplay = !Main.dedServ && !Main.gameMenu && !Main.gamePaused && !isLoading;
        if (isGameplay && (ReferenceEquals(self, Main.Assets) || (_drawFrameSeq != 0 && _assetTransferFrameSeq != _drawFrameSeq)))
        {
            _assetTransferFrameSeq = _drawFrameSeq;
            _assetTransferFrameStart = Stopwatch.GetTimestamp();
            _assetTransferFrameItems = 0;
        }

        ConcurrentQueue<Action>? queue = _getAssetTransferQueue?.Invoke(self);
        if (queue is null)
        {
            return orig(self);
        }

        // Lock-free empty fast path avoids Monitor.Enter(_requestLock) across every loaded mod every frame.
        if (queue.IsEmpty)
        {
            return false;
        }

        // During mod loading, release _requestLock between queued asset transfers so loader-thread
        // AssetRepository.Request<T> calls (thousands during SetupContent) never starve behind
        // multi-texture ASTC/GPU uploads.
        if (isLoading)
        {
            object? reqLock = _getAssetRequestLock?.Invoke(self);
            if (reqLock is not null)
            {
                bool transferred = false;
                long start = Stopwatch.GetTimestamp();
                long loadSliceTicks = AssetTransferBudgetTicks * 3;
                while (queue.TryDequeue(out Action? action))
                {
                    lock (reqLock)
                    {
                        action();
                    }

                    transferred = true;
                    if (!queue.IsEmpty && Stopwatch.GetTimestamp() - start >= loadSliceTicks)
                    {
                        break;
                    }
                }

                return transferred;
            }
        }

        // During active gameplay, enforce a shared 2.0ms per-frame transfer budget across Main.Assets and
        // all mods (always guaranteeing >= 1 item/frame) and never block on a contended _requestLock.
        if (isGameplay)
        {
            if (IsGameplayTransferBudgetExhausted())
            {
                return false;
            }

            object? reqLock = _getAssetRequestLock?.Invoke(self);
            if (reqLock is not null)
            {
                if (!Monitor.TryEnter(reqLock))
                {
                    return false;
                }

                bool transferred = false;
                try
                {
                    if (_assetTransferFrameStart == 0)
                    {
                        _assetTransferFrameStart = Stopwatch.GetTimestamp();
                    }

                    while (queue.TryDequeue(out Action? action))
                    {
                        action();
                        transferred = true;
                        _assetTransferFrameItems++;
                        if (!queue.IsEmpty && Stopwatch.GetTimestamp() - _assetTransferFrameStart >= AssetTransferBudgetTicks)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    Monitor.Exit(reqLock);
                }

                return transferred;
            }
        }

        return orig(self);
    }

    private static bool IsMethodUnhooked(MethodInfo? method)
    {
        if (method is null)
        {
            return false;
        }

        IlInspectionResult result = IlConflictGuard.Inspect(method);
        return !result.HasExternalILHooks && !result.HasExternalDetours;
    }

    private static bool TryBuildWallEmitsLightMask(out bool[] mask)
    {
        mask = Array.Empty<bool>();
        try
        {
            FieldInfo? hookField = typeof(WallLoader).GetField("HookModifyLight", BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is not Delegate[] globalHooks || globalHooks.Length > 0)
            {
                return false;
            }

            int wallCount = WallLoader.WallCount;
            if (wallCount <= 0)
            {
                return false;
            }

            var result = new bool[wallCount];
            ReadOnlySpan<int> vanillaEmissiveWalls = stackalloc int[]
            {
                33, 44, 137,
                153, 154, 155, 156, 164, 165, 166,
                174, 175, 176, 182,
                341, 342, 343, 344, 345, 346,
            };
            foreach (int wallId in vanillaEmissiveWalls)
            {
                if ((uint)wallId < (uint)result.Length)
                {
                    result[wallId] = true;
                }
            }

            const BindingFlags anyFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type[] modifyLightArgs = { typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() };
            for (int w = WallID.Count; w < wallCount; w++)
            {
                ModWall? modWall = WallLoader.GetWall(w);
                if (modWall is null)
                {
                    continue;
                }

                MethodInfo? impl = modWall.GetType().GetMethod(nameof(ModBlockType.ModifyLight), anyFlags, null, modifyLightArgs, null);
                if (impl is not null && impl.DeclaringType != impl.GetBaseDefinition().DeclaringType)
                {
                    result[w] = true;
                }
            }

            mask = result;
            return true;
        }
        catch
        {
            mask = Array.Empty<bool>();
            return false;
        }
    }

    private static void TryInstallTileLightExportFastPath(List<IDisposable> created)
    {
        try
        {
            MethodInfo exportTo = PerfPatchManager.Method(
                typeof(TileLightScanner),
                nameof(TileLightScanner.ExportTo),
                typeof(Rectangle),
                typeof(LightMap),
                typeof(TileLightScannerOptions));

            MethodInfo? getTileLight = typeof(TileLightScanner).GetMethod(
                "GetTileLight",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(int), typeof(int), typeof(Vector3).MakeByRefType() },
                null);
            bool externalGetTileLightHook = false;
            bool onlyInSubworld = false;
            bool onlyOnLiquids = false;
            PropertyInfo? subworldCurrentProp = null;
            if (getTileLight is not null)
            {
                IlInspectionResult getLightInspection = IlConflictGuard.Inspect(getTileLight);
                bool hasUnhandled = false;
                bool hasSubworldHook = false;
                bool hasCalamityLiquidHook = false;

                foreach (string src in getLightInspection.ExternalILHookSources)
                {
                    if (src.StartsWith("SubworldLibrary:", StringComparison.Ordinal))
                    {
                        hasSubworldHook = true;
                    }
                    else
                    {
                        hasUnhandled = true;
                    }
                }

                foreach (string src in getLightInspection.ExternalDetourSources)
                {
                    if (src.StartsWith("CalamityMod:CalamityMod.Systems.Graphic.LiquidSystem.SpecialLiquidDrawingSystem.ApplyLiquidEmit", StringComparison.Ordinal))
                    {
                        hasCalamityLiquidHook = true;
                    }
                    else
                    {
                        hasUnhandled = true;
                    }
                }

                if (hasSubworldHook && !hasUnhandled)
                {
                    if (ModLoader.TryGetMod("SubworldLibrary", out Mod? subworldMod))
                    {
                        subworldCurrentProp = subworldMod.Code.GetType("SubworldLibrary.SubworldSystem", false)
                            ?.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    }
                    if (subworldCurrentProp is null)
                    {
                        hasUnhandled = true;
                    }
                }

                if (hasUnhandled)
                {
                    externalGetTileLightHook = true;
                }
                else
                {
                    onlyInSubworld = hasSubworldHook;
                    onlyOnLiquids = hasCalamityLiquidHook;
                }
            }

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo? drawInvField = typeof(TileLightScanner).GetField("_drawInvisibleWalls", flags);
            FieldInfo? randomField = typeof(TileLightScanner).GetField("_random", flags);
            FieldInfo? colorsField = typeof(LightMap).GetField("_colors", flags);
            FieldInfo? maskField = typeof(LightMap).GetField("_mask", flags);
            MethodInfo? getTileMask = typeof(TileLightScanner).GetMethod("GetTileMask", flags, null, new[] { typeof(Tile) }, null);
            MethodInfo? lightIsBlocked = typeof(TileLightScanner).GetMethod("LightIsBlocked", flags, null, new[] { typeof(Tile) }, null);
            MethodInfo? applySurface = typeof(TileLightScanner).GetMethod("ApplySurfaceLight", flags, null, new[] { typeof(Tile), typeof(int), typeof(int), typeof(Vector3).MakeByRefType() }, null);
            MethodInfo? applyHell = typeof(TileLightScanner).GetMethod("ApplyHellLight", flags, null, new[] { typeof(Tile), typeof(int), typeof(int), typeof(Vector3).MakeByRefType() }, null);
            MethodInfo? applyWall = typeof(TileLightScanner).GetMethod("ApplyWallLight", flags, null, new[] { typeof(Tile), typeof(int), typeof(int), typeof(FastRandom).MakeByRefType(), typeof(Vector3).MakeByRefType() }, null);
            MethodInfo? applyTile = typeof(TileLightScanner).GetMethod("ApplyTileLight", flags, null, new[] { typeof(Tile), typeof(int), typeof(int), typeof(FastRandom).MakeByRefType(), typeof(Vector3).MakeByRefType() }, null);
            MethodInfo? applyLiquid = typeof(TileLightScanner).GetMethod("ApplyLiquidLight", flags, null, new[] { typeof(Tile), typeof(Vector3).MakeByRefType() }, null);
            MethodInfo? fastExport = typeof(ParallelAndLockPatch).GetMethod(
                nameof(TryFastTileLightScannerExportTo),
                BindingFlags.Static | BindingFlags.NonPublic,
                null,
                new[] { typeof(TileLightScanner), typeof(Rectangle), typeof(LightMap), typeof(TileLightScannerOptions) },
                null);

            if (drawInvField is null || randomField is null || colorsField is null || maskField is null ||
                getTileMask is null || applySurface is null || applyHell is null ||
                applyWall is null || applyTile is null || applyLiquid is null || fastExport is null)
            {
                return;
            }

            if ((externalGetTileLightHook || onlyInSubworld || onlyOnLiquids) && getTileLight is null)
            {
                return;
            }

            if ((externalGetTileLightHook || onlyInSubworld || onlyOnLiquids) && getTileLight is null)
            {
                return;
            }

            _setDrawInvisibleWalls = EmitFieldSetter<TileLightScanner, bool>(drawInvField);
            _getTileLightRandom = EmitFieldGetter<TileLightScanner, FastRandom>(randomField);
            _getLightMapColors = EmitFieldGetter<LightMap, Vector3[]?>(colorsField);
            _getLightMapMasks = EmitFieldGetter<LightMap, LightMaskMode[]?>(maskField);
            _getTileMask = (GetTileMaskDelegate)Delegate.CreateDelegate(typeof(GetTileMaskDelegate), getTileMask);
            _getTileLight = getTileLight is not null
                ? (GetTileLightDelegate)Delegate.CreateDelegate(typeof(GetTileLightDelegate), getTileLight)
                : null;
            _useGetTileLightDelegate = externalGetTileLightHook;
            _getTileLightOnlyInSubworld = onlyInSubworld;
            _getTileLightOnlyOnLiquids = onlyOnLiquids;
            _tileLightSubworldCurrentProp = subworldCurrentProp;
            _applySurfaceLight = (ApplySurfaceLightDelegate)Delegate.CreateDelegate(typeof(ApplySurfaceLightDelegate), applySurface);
            _applyHellLight = (ApplyHellLightDelegate)Delegate.CreateDelegate(typeof(ApplyHellLightDelegate), applyHell);
            _applyWallLight = (ApplyWallLightDelegate)Delegate.CreateDelegate(typeof(ApplyWallLightDelegate), applyWall);
            _applyTileLight = (ApplyTileLightDelegate)Delegate.CreateDelegate(typeof(ApplyTileLightDelegate), applyTile);
            _applyLiquidLight = (ApplyLiquidLightDelegate)Delegate.CreateDelegate(typeof(ApplyLiquidLightDelegate), applyLiquid);

            _canInlineGetTileMask = IsMethodUnhooked(getTileMask) && (lightIsBlocked is null || IsMethodUnhooked(lightIsBlocked));
            _canFastSkipSurfaceLight = !externalGetTileLightHook && IsMethodUnhooked(applySurface);
            _canFastSkipHellLight = !externalGetTileLightHook && IsMethodUnhooked(applyHell);
            _canFastSkipWallLight = !externalGetTileLightHook && IsMethodUnhooked(applyWall) && TryBuildWallEmitsLightMask(out _wallEmitsLightMask);
            _canFastSkipTileLight = !externalGetTileLightHook && IsMethodUnhooked(applyTile);
            _canFastSkipLiquidLight = !externalGetTileLightHook && IsMethodUnhooked(applyLiquid);
            _tileLightExportActive = true;

            // Install as EndOfChain ILHook so every mod On_TileLightScanner.ExportTo detour
            // (including NoxusBoss.TileDisablingSystem FullbrightLightMap) stays outermost.
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.tilelightexport", priority: 900);
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "ParallelLock.TileLightExportFast", exportTo, fastExport, config: hookOrder);
            if (res.Hook is null)
            {
                _tileLightExportActive = false;
                return;
            }

            created.Add(res.Hook);
            Console.WriteLine(
                $"[MobilePerfParallelLock] TileLightScanner.ExportTo tuned fast path enabled " +
                $"(getTileLightDelegate={_useGetTileLightDelegate}, subworldGuard={_getTileLightOnlyInSubworld}, " +
                $"liquidGuard={_getTileLightOnlyOnLiquids}, inlineMask={_canInlineGetTileMask}, " +
                $"skipSurface={_canFastSkipSurfaceLight}, skipHell={_canFastSkipHellLight}, " +
                $"skipWall={_canFastSkipWallLight}, skipTile={_canFastSkipTileLight}, skipLiquid={_canFastSkipLiquidLight}).");
        }
        catch (Exception ex)
        {
            _tileLightExportActive = false;
            Console.WriteLine($"[MobilePerfParallelLock] Skipped TileLightScanner.ExportTo fast path ({ex.Message}).");
        }
    }

    private static Func<TOwner, TField> EmitFieldGetter<TOwner, TField>(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"ParallelPatch_Get_{typeof(TOwner).Name}_{field.Name}",
            typeof(TField),
            new[] { typeof(TOwner) },
            typeof(TOwner),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<TOwner, TField>)dm.CreateDelegate(typeof(Func<TOwner, TField>));
    }

    private static Action<TOwner, TField> EmitFieldSetter<TOwner, TField>(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"ParallelPatch_Set_{typeof(TOwner).Name}_{field.Name}",
            typeof(void),
            new[] { typeof(TOwner), typeof(TField) },
            typeof(TOwner),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Stfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Action<TOwner, TField>)dm.CreateDelegate(typeof(Action<TOwner, TField>));
    }

    private static bool TryFastTileLightScannerExportTo(
        TileLightScanner self,
        Rectangle area,
        LightMap outputMap,
        TileLightScannerOptions options)
    {
        if (!_tileLightExportActive ||
            !Lighting.UsingNewLighting ||
            self is null ||
            outputMap is null ||
            area.Width <= 0 ||
            area.Height < 0 ||
            _setDrawInvisibleWalls is null ||
            _getTileLightRandom is null ||
            _getLightMapColors is null ||
            _getLightMapMasks is null)
        {
            return false;
        }

        Vector3[]? colors = _getLightMapColors(outputMap);
        LightMaskMode[]? masks = _getLightMapMasks(outputMap);
        int height = outputMap.Height;
        int maxIdx = (area.Right - 1 - area.X) * height + (area.Bottom - area.Y);
        if (colors is null || masks is null || height <= 0 || maxIdx < 0 || maxIdx >= colors.Length || maxIdx >= masks.Length)
        {
            return false;
        }

        _setDrawInvisibleWalls(self, options.DrawInvisibleWalls);

        TileLightExportContext ctx = ReusableTileLightContext;
        ctx.Scanner = self;
        ctx.Area = area;
        ctx.Colors = colors;
        ctx.Masks = masks;
        ctx.Height = height;
        ctx.SeedRandom = _getTileLightRandom(self);
        ctx.WorldSurface = (int)Main.worldSurface;
        ctx.UnderworldLayer = Main.UnderworldLayer;
        ctx.DrawInvisibleWalls = options.DrawInvisibleWalls;

        // Hoist per-frame lighting invariants once per ExportTo instead of recomputing divisions/Math.Sin per tile.
        Color tileColor = Main.tileColor;
        float surfR = (float)tileColor.R / 255f;
        float surfG = (float)tileColor.G / 255f;
        float surfB = (float)tileColor.B / 255f;
        float shimmerMul = 1f - Main.shimmerDarken;
        const float discoWeight = 0.2f;
        const float discoBase = 0.7f - discoWeight;
        ctx.SurfR = surfR;
        ctx.SurfG = surfG;
        ctx.SurfB = surfB;
        ctx.SurfAvg = (surfR + surfG + surfB) / 3f;
        ctx.ShimmerMul = shimmerMul;
        ctx.SkyR = surfR * shimmerMul;
        ctx.SkyG = surfG * shimmerMul;
        ctx.SkyB = surfB * shimmerMul;
        float[]? liquidAlpha = Main.liquidAlpha;
        ctx.LiquidAlpha13 = liquidAlpha is not null && liquidAlpha.Length > 13 ? liquidAlpha[13] : 0f;
        ctx.DiscoR = discoBase + (float)Main.DiscoR / 255f * discoWeight;
        ctx.DiscoG = discoBase + (float)Main.DiscoG / 255f * discoWeight;
        ctx.DiscoB = discoBase + (float)Main.DiscoB / 255f * discoWeight;

        float hellR = 0.55f + (float)Math.Sin((double)(Main.GlobalTimeWrappedHourly * 2f)) * 0.08f;
        ctx.HellR = hellR;
        ctx.HellG = hellR * 0.6f;
        ctx.HellB = hellR * 0.2f;

        int mouseDelta = 270 - Main.mouseTextColor;
        float lavaLight = 0.55f + (float)mouseDelta / 900f;
        float shimmer1 = 0.7f + (float)mouseDelta / 900f;
        float shimmer2 = 0.7f + (float)mouseDelta / 125f;
        ctx.LavaLight = lavaLight;
        ctx.LavaG = lavaLight * 0.6f;
        ctx.LavaB = lavaLight * 0.2f;
        ctx.Shimmer1 = shimmer1;
        ctx.Shimmer2 = shimmer2;
        ctx.ShimmerR = shimmer1 * 0.6f;
        ctx.ShimmerG = shimmer2 * 0.25f;
        ctx.ShimmerB = shimmer1 * 0.9f;
        bool inSubworld = false;
        if (_getTileLightOnlyInSubworld)
        {
            try { inSubworld = _tileLightSubworldCurrentProp?.GetValue(null) is not null; }
            catch { inSubworld = true; }
        }
        ctx.UseDelegateAllTiles = _useGetTileLightDelegate || inSubworld;
        ctx.UseDelegateLiquidTiles = !ctx.UseDelegateAllTiles && _getTileLightOnlyOnLiquids;

        try
        {
            For(area.Left, area.Right, ExportTileLightSliceDelegate, ctx);
        }
        finally
        {
            ctx.Scanner = null;
            ctx.Colors = null;
            ctx.Masks = null;
        }

        return true;
    }

    private static void ExportTileLightSlice(int start, int end, object context)
    {
        var ctx = (TileLightExportContext)context;
        TileLightScanner scanner = ctx.Scanner!;
        Rectangle area = ctx.Area;
        Vector3[] colors = ctx.Colors!;
        LightMaskMode[] masks = ctx.Masks!;
        int height = ctx.Height;
        FastRandom seedRandom = ctx.SeedRandom;
        int worldSurface = ctx.WorldSurface;
        int underworldLayer = ctx.UnderworldLayer;
        bool drawInvisibleWalls = ctx.DrawInvisibleWalls;

        GetTileMaskDelegate getTileMask = _getTileMask!;
        ApplySurfaceLightDelegate applySurface = _applySurfaceLight!;
        ApplyHellLightDelegate applyHell = _applyHellLight!;
        ApplyWallLightDelegate applyWall = _applyWallLight!;
        ApplyTileLightDelegate applyTile = _applyTileLight!;
        ApplyLiquidLightDelegate applyLiquid = _applyLiquidLight!;

        bool inlineMask = _canInlineGetTileMask;
        bool skipSurface = _canFastSkipSurfaceLight;
        bool skipHell = _canFastSkipHellLight;
        bool skipWall = _canFastSkipWallLight;
        bool skipTile = _canFastSkipTileLight;
        bool skipLiquid = _canFastSkipLiquidLight;
        bool[] wallEmitsLight = _wallEmitsLightMask;

        Tilemap tilemap = Main.tile;
        bool[] tileBlockLight = Main.tileBlockLight;
        bool[] tileLighted = Main.tileLighted;
        bool[] tileNoSunLight = Main.tileNoSunLight;
        bool[] wallLight = Main.wallLight;
        bool[]? allowLightInWater = TileID.Sets.AllowLightInWater;
        bool wall0AllowsLight = wallLight.Length > 0 && wallLight[0];

        float surfR = ctx.SurfR;
        float surfG = ctx.SurfG;
        float surfB = ctx.SurfB;
        float surfAvg = ctx.SurfAvg;
        float shimmerMul = ctx.ShimmerMul;
        float skyR = ctx.SkyR;
        float skyG = ctx.SkyG;
        float skyB = ctx.SkyB;
        float liquidAlpha13 = ctx.LiquidAlpha13;
        float discoR = ctx.DiscoR;
        float discoG = ctx.DiscoG;
        float discoB = ctx.DiscoB;
        float hellR = ctx.HellR;
        float hellG = ctx.HellG;
        float hellB = ctx.HellB;
        float lavaLight = ctx.LavaLight;
        float lavaG = ctx.LavaG;
        float lavaB = ctx.LavaB;
        float shimmer1 = ctx.Shimmer1;
        float shimmer2 = ctx.Shimmer2;
        float shimmerR = ctx.ShimmerR;
        float shimmerG = ctx.ShimmerG;
        float shimmerB = ctx.ShimmerB;

        ref Vector3 colorsRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref LightMaskMode masksRef = ref MemoryMarshal.GetArrayDataReference(masks);

        int maxTilesXMinus1 = Math.Min(Main.maxTilesX, tilemap.Width) - 1;
        int maxTilesYMinus1 = Math.Min(Main.maxTilesY, tilemap.Height) - 1;
        int areaTop = area.Top;
        int areaBottom = area.Bottom;
        int areaX = area.X;
        int areaY = area.Y;

        bool useDelegateAll = ctx.UseDelegateAllTiles && _getTileLight is not null;
        bool useDelegateLiquids = ctx.UseDelegateLiquidTiles && _getTileLight is not null;
        GetTileLightDelegate? getTileLight = _getTileLight;

        for (int i = start; i < end; i++)
        {
            int colBase = (i - areaX) * height;
            bool xInBounds = i >= 1 && i < maxTilesXMinus1;

            for (int j = areaTop; j <= areaBottom; j++)
            {
                int idx = colBase + (j - areaY);
                if (!xInBounds || j < 1 || j >= maxTilesYMinus1)
                {
                    Unsafe.Add(ref masksRef, idx) = LightMaskMode.None;
                    Unsafe.Add(ref colorsRef, idx) = Vector3.Zero;
                    continue;
                }

                // Interior coordinates inside tML's flat Tilemap storage always have valid neighbor tiles.
                Tile tile = tilemap[i, j];
                bool hasTile = tile.HasTile;
                bool hasActiveTile = hasTile && !tile.IsActuated;
                ushort tileType = hasTile ? tile.TileType : (ushort)0;
                ushort wallType = tile.WallType;
                byte liquidAmount = tile.LiquidAmount;

                if (inlineMask)
                {
                    bool blocked = hasTile &&
                        (uint)tileType < (uint)tileBlockLight.Length &&
                        tileBlockLight[tileType] &&
                        (!tile.IsTileInvisible || drawInvisibleWalls);
                    if (blocked && tileType != 131 && !tile.IsActuated && tile.Slope == SlopeType.Solid)
                    {
                        Unsafe.Add(ref masksRef, idx) = LightMaskMode.Solid;
                    }
                    else if (liquidAmount > 128 && tile.LiquidType != LiquidID.Lava)
                    {
                        Unsafe.Add(ref masksRef, idx) = tile.LiquidType == LiquidID.Honey ? LightMaskMode.Honey : LightMaskMode.Water;
                    }
                    else
                    {
                        Unsafe.Add(ref masksRef, idx) = LightMaskMode.None;
                    }
                }
                else
                {
                    Unsafe.Add(ref masksRef, idx) = getTileMask(scanner, tile);
                }

                if (useDelegateAll || (useDelegateLiquids && liquidAmount > 0))
                {
                    getTileLight!(scanner, i, j, out Vector3 hookedColor);
                    Unsafe.Add(ref colorsRef, idx) = hookedColor;
                    continue;
                }

                Vector3 outputColor = Vector3.Zero;

                if (j <= worldSurface)
                {
                    if (!skipSurface)
                    {
                        applySurface(scanner, tile, i, j, ref outputColor);
                    }
                    else if (!hasActiveTile && wallType == 0 && liquidAmount < 200 && wall0AllowsLight)
                    {
                        if (0f < surfAvg)
                        {
                            if (0f < skyR) outputColor.X = skyR;
                            if (0f < skyG) outputColor.Y = skyG;
                            if (0f < skyB) outputColor.Z = skyB;
                        }
                    }
                    else
                    {
                        float r = 0f;
                        float g = 0f;
                        float b = 0f;
                        bool allowWater = hasActiveTile && allowLightInWater is not null &&
                            (uint)tileType < (uint)allowLightInWater.Length && allowLightInWater[tileType];
                        if (allowWater)
                        {
                            if (0f < surfAvg &&
                                (((uint)wallType < (uint)wallLight.Length && wallLight[wallType]) ||
                                 wallType == 73 || wallType == 227 ||
                                 (tile.IsWallInvisible && !drawInvisibleWalls)))
                            {
                                r = surfR;
                                g = surfG;
                                b = surfB;
                            }
                        }
                        else
                        {
                            bool blocked = false;
                            if (hasActiveTile && (uint)tileType < (uint)tileNoSunLight.Length && tileNoSunLight[tileType])
                            {
                                if (tile.Slope != SlopeType.Solid || tile.IsHalfBlock || (tile.IsTileInvisible && !drawInvisibleWalls))
                                {
                                    if (tilemap[i, j - 1].LiquidAmount != 0 ||
                                        tilemap[i, j + 1].LiquidAmount != 0 ||
                                        tilemap[i - 1, j].LiquidAmount != 0 ||
                                        tilemap[i + 1, j].LiquidAmount != 0)
                                    {
                                        blocked = true;
                                    }
                                }
                                else
                                {
                                    blocked = true;
                                }
                            }

                            if (!blocked && 0f < surfAvg &&
                                (((uint)wallType < (uint)wallLight.Length && wallLight[wallType]) ||
                                 wallType == 73 || wallType == 227 ||
                                 (tile.IsWallInvisible && !drawInvisibleWalls)))
                            {
                                if (liquidAmount < 200)
                                {
                                    if (!tile.IsHalfBlock || tilemap[i, j - 1].LiquidAmount < 200)
                                    {
                                        r = surfR;
                                        g = surfG;
                                        b = surfB;
                                    }
                                }
                                else if (liquidAlpha13 > 0f)
                                {
                                    // Random.Shared is lock-free and thread-safe across ExportTileLightSlice workers.
                                    b = surfB * 0.175f * (1f + Random.Shared.NextSingle() * 0.13f) * liquidAlpha13;
                                }
                            }
                        }

                        if ((!hasActiveTile || tile.IsHalfBlock || (uint)tileType >= (uint)tileNoSunLight.Length || !tileNoSunLight[tileType]) &&
                            ((wallType >= 88 && wallType <= 93) || wallType == 241) &&
                            liquidAmount < byte.MaxValue)
                        {
                            r = surfR;
                            g = surfG;
                            b = surfB;
                            int glassIdx = wallType == 241 ? 6 : wallType - 88;
                            switch (glassIdx)
                            {
                                case 0: r *= 0.9f; g *= 0.15f; b *= 0.9f; break;
                                case 1: r *= 0.9f; g *= 0.9f; b *= 0.15f; break;
                                case 2: r *= 0.15f; g *= 0.15f; b *= 0.9f; break;
                                case 3: r *= 0.15f; g *= 0.9f; b *= 0.15f; break;
                                case 4: r *= 0.9f; g *= 0.15f; b *= 0.15f; break;
                                case 5: r *= discoR; g *= discoG; b *= discoB; break;
                                case 6: r *= 0.9f; g *= 0.5f; b *= 0f; break;
                            }
                        }

                        r *= shimmerMul;
                        g *= shimmerMul;
                        b *= shimmerMul;
                        if (0f < r) outputColor.X = r;
                        if (0f < g) outputColor.Y = g;
                        if (0f < b) outputColor.Z = b;
                    }
                }
                else if (j > underworldLayer)
                {
                    if (!skipHell)
                    {
                        applyHell(scanner, tile, i, j, ref outputColor);
                    }
                    else if (!hasActiveTile && wallType == 0 && liquidAmount < 200 && wall0AllowsLight)
                    {
                        if (0f < hellR)
                        {
                            outputColor.X = hellR;
                            outputColor.Y = hellG;
                            outputColor.Z = hellB;
                        }
                    }
                    else if (liquidAmount < byte.MaxValue)
                    {
                        float r = 0f;
                        float g = 0f;
                        float b = 0f;
                        bool blocked = false;
                        if (hasActiveTile && (uint)tileType < (uint)tileNoSunLight.Length && tileNoSunLight[tileType])
                        {
                            if (tile.Slope != SlopeType.Solid || tile.IsHalfBlock)
                            {
                                if (tilemap[i, j - 1].LiquidAmount != 0 ||
                                    tilemap[i, j + 1].LiquidAmount != 0 ||
                                    tilemap[i - 1, j].LiquidAmount != 0 ||
                                    tilemap[i + 1, j].LiquidAmount != 0)
                                {
                                    blocked = true;
                                }
                            }
                            else
                            {
                                blocked = true;
                            }
                        }

                        if (!blocked && 0f < hellR &&
                            (((uint)wallType < (uint)wallLight.Length && wallLight[wallType]) ||
                             wallType == 73 || wallType == 227 ||
                             (tile.IsWallInvisible && !drawInvisibleWalls)) &&
                            liquidAmount < 200 &&
                            (!tile.IsHalfBlock || tilemap[i, j - 1].LiquidAmount < 200))
                        {
                            r = hellR;
                            g = hellG;
                            b = hellB;
                        }

                        if ((!hasActiveTile || tile.IsHalfBlock || (uint)tileType >= (uint)tileNoSunLight.Length || !tileNoSunLight[tileType]) &&
                            wallType >= 88 && wallType <= 93)
                        {
                            r = hellR;
                            g = hellG;
                            b = hellB;
                            switch (wallType - 88)
                            {
                                case 0: r *= 0.9f; g *= 0.15f; b *= 0.9f; break;
                                case 1: r *= 0.9f; g *= 0.9f; b *= 0.15f; break;
                                case 2: r *= 0.15f; g *= 0.15f; b *= 0.9f; break;
                                case 3: r *= 0.15f; g *= 0.9f; b *= 0.15f; break;
                                case 4: r *= 0.9f; g *= 0.15f; b *= 0.15f; break;
                                case 5: r *= discoR; g *= discoG; b *= discoB; break;
                            }
                        }

                        if (0f < r) outputColor.X = r;
                        if (0f < g) outputColor.Y = g;
                        if (0f < b) outputColor.Z = b;
                    }
                }

                bool needWall = !skipWall || (wallType != 0 && ((uint)wallType >= (uint)wallEmitsLight.Length || wallEmitsLight[wallType]));
                bool needTile = hasTile && (!skipTile || (uint)tileType >= (uint)tileLighted.Length || tileLighted[tileType]);

                if (needWall || needTile)
                {
                    FastRandom localRandom = seedRandom.WithModifier(i, j);
                    if (needWall)
                    {
                        applyWall(scanner, tile, i, j, ref localRandom, ref outputColor);
                    }

                    if (needTile)
                    {
                        applyTile(scanner, tile, i, j, ref localRandom, ref outputColor);
                    }
                }

                if (!skipLiquid)
                {
                    applyLiquid(scanner, tile, ref outputColor);
                }
                else if (liquidAmount > 0)
                {
                    int liquidType = tile.LiquidType;
                    if (liquidType == LiquidID.Lava)
                    {
                        if (outputColor.X < lavaLight) outputColor.X = lavaLight;
                        if (outputColor.Y < lavaLight) outputColor.Y = lavaG;
                        if (outputColor.Z < lavaLight) outputColor.Z = lavaB;
                    }
                    else if (liquidType == LiquidID.Shimmer)
                    {
                        if (outputColor.X < shimmer1) outputColor.X = shimmerR;
                        if (outputColor.Y < shimmer2) outputColor.Y = shimmerG;
                        if (outputColor.Z < shimmer1) outputColor.Z = shimmerB;
                    }
                }

                Unsafe.Add(ref colorsRef, idx) = outputColor;
            }
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetModLifecycleState();
    }
}
