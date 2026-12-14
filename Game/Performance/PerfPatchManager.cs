using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MobileLauncher.Bootstrap.Platform;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Coordinates modular Layer 2 performance patches configured via <c>userdata/PerfConfig.json</c>,
/// following tModLoader's <see cref="ModContent.Load"/> and <see cref="ModLoader.Unload"/> lifecycle.
/// </summary>
public static class PerfPatchManager
{
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);
    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);

    private static readonly List<IDisposable> LifecycleHooks = new();
    private static readonly List<IDisposable> PreLoadHooks = new();
    private static readonly List<IDisposable> ModHooks = new();
    private static readonly object SyncLock = new();

    private static IAndroidBridge? _bridge;
    private static string? _configPathOverride;
    private static bool _suiteEnabled;
    private static bool _gcTuningOwnedBySuite;
    private static PerfConfig _currentConfig = PerfConfig.CreateDefault();

    [DllImport("main", EntryPoint = "tml_monomod_jit_set_fast_path")]
    private static extern void NativeSetMonoModJitFastPath(int enabled);

    private static void TrySetMonoModJitFastPath(bool enabled)
    {
        if (!OperatingSystem.IsAndroid() ||
            string.Equals(Environment.GetEnvironmentVariable("TML_MONOMOD_JIT_FASTPATH"), "0", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            NativeSetMonoModJitFastPath(enabled ? 1 : 0);
        }
        catch
        {
        }
    }

    private static void ConfigureLowRamThreadPool()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("TML_LOW_RAM_THREADPOOL"), "0", StringComparison.Ordinal))
        {
            return;
        }

        long totalRam = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        bool lowRam = string.Equals(Environment.GetEnvironmentVariable("TML_LOW_RAM_THREADPOOL"), "1", StringComparison.Ordinal) ||
                      (totalRam > 0 && totalRam <= 5120L * 1024L * 1024L) ||
                      IntPtr.Size < 8;
        if (!lowRam)
        {
            return;
        }

        try
        {
            int maxWorkers = Math.Clamp(Environment.ProcessorCount, 4, 8);
            const int maxIo = 8;
            ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
            if (minWorkers > maxWorkers || minIo > maxIo)
            {
                ThreadPool.SetMinThreads(Math.Min(minWorkers, maxWorkers), Math.Min(minIo, maxIo));
            }
            if (ThreadPool.SetMaxThreads(maxWorkers, maxIo))
            {
                Console.WriteLine($"[MobilePerfSuite] Low-RAM ThreadPool capped (workers={maxWorkers}, io={maxIo}).");
            }
        }
        catch
        {
        }
    }

    public static PerfConfig CurrentConfig
    {
        get
        {
            lock (SyncLock)
            {
                return _currentConfig;
            }
        }
    }

    public static bool IsSuiteActive
    {
        get
        {
            lock (SyncLock)
            {
                return _suiteEnabled;
            }
        }
    }

    public static int Initialize(IAndroidBridge bridge, bool suiteEnabled, string? configPathOverride = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);

        lock (SyncLock)
        {
            if (LifecycleHooks.Count > 0)
            {
                return 0;
            }
        }

        string configPath = configPathOverride ?? PerfConfig.ResolveConfigPath(bridge);

        if (!suiteEnabled)
        {
            lock (SyncLock)
            {
                _bridge = bridge;
                _configPathOverride = configPathOverride;
                _suiteEnabled = false;
                _currentConfig = PerfConfig.CreateDefault();
            }

            Console.WriteLine($"[MobilePerfSuite] Disabled (enable 'mobile-perf' or TML_PERF_SUITE=1); config={configPath}.");
            return 0;
        }

        PerfConfig config = PerfConfig.LoadOrCreate(configPath, useRecommendedPreset: true);

        var created = new List<IDisposable>();
        try
        {
            var lifecycleOrder = new DetourConfig("app.com.tmlpocket.perf.suite.lifecycle", priority: 950);
            created.Add(new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)OnModContentLoad, lifecycleOrder));
            created.Add(new Hook(Method(typeof(ModLoader), "Unload"), (UnloadHook)OnModLoaderUnload, lifecycleOrder));
            created.Add(new Hook(Method(typeof(SystemLoader), nameof(SystemLoader.OnWorldLoad)), (VoidHook)OnSystemWorldLoad, lifecycleOrder));
            created.Add(new Hook(Method(typeof(SystemLoader), nameof(SystemLoader.OnWorldUnload)), (VoidHook)OnSystemWorldUnload, lifecycleOrder));
            created.Add(new Hook(Method(typeof(SystemLoader), nameof(SystemLoader.PostUpdateEverything)), (VoidHook)OnSystemPostUpdateEverything, lifecycleOrder));

            lock (SyncLock)
            {
                _bridge = bridge;
                _configPathOverride = configPathOverride;
                _suiteEnabled = true;
                _currentConfig = config;
                LifecycleHooks.AddRange(created);
                created.Clear();
            }

            SyncGcTuning(config);
            ConfigureLowRamThreadPool();
            ParallelAndLockPatch.SyncAssetRepositoryHooks(config);
            Console.WriteLine($"[MobilePerfSuite] Ready: config={configPath}; {config.ToSummary()}.");
            return 0;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            Shutdown();
            Console.WriteLine($"[MobilePerfSuite] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    public static void Shutdown()
    {
        PerfFixes.AssetMemoryPatch.BeforeModUnload();
        ClearModHooks();
        ClearPreLoadHooks();
        PerfFixes.AssetMemoryPatch.Shutdown();

        bool shutdownGc;
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            shutdownGc = _gcTuningOwnedBySuite;
            _gcTuningOwnedBySuite = false;
            _suiteEnabled = false;
            _bridge = null;
            _configPathOverride = null;
            _currentConfig = PerfConfig.CreateDefault();
            toDispose = LifecycleHooks.AsEnumerable().Reverse().ToList();
            LifecycleHooks.Clear();
        }

        if (shutdownGc)
        {
            GcTuningPatch.Shutdown();
        }

        ParallelAndLockPatch.ShutdownAssetRepositoryHooks();

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    private static void OnModContentLoad(LoadOrig orig, CancellationToken token)
    {
        TrySetMonoModJitFastPath(false);
        OnGameThread(() =>
        {
            PerfFixes.AssetMemoryPatch.BeforeModUnload();
            SetupContentFastPathPatch.ClearGlobalCaches();
            ClearModHooks();
            ClearPreLoadHooks();
        });

        if (!Main.dedServ)
        {
            IAndroidBridge? preBridge = null;
            string? preOverridePath = null;
            bool preEnabled;
            lock (SyncLock)
            {
                preEnabled = _suiteEnabled;
                preBridge = _bridge;
                preOverridePath = _configPathOverride;
            }

            if (preEnabled)
            {
                string preConfigPath = preOverridePath ?? PerfConfig.ResolveConfigPath(preBridge, Main.SavePath);
                PerfConfig preConfig = PerfConfig.LoadOrCreate(preConfigPath, useRecommendedPreset: true);
                ParallelAndLockPatch.SyncAssetRepositoryHooks(preConfig);
                if (!HasStandalonePerformanceFixesMod())
                {
                    // Run IL metadata scanning on worker threads before marshaling hook installation to the game thread.
                    PerfFixes.LazyTexturesPatch.PrefetchModCode(preConfig);
                }
                OnGameThread(() => InstallPreLoadPatches(preConfig));
            }
        }

        orig(token);

        if (Main.dedServ)
        {
            return;
        }

        IAndroidBridge? bridge;
        string? overridePath;
        lock (SyncLock)
        {
            if (!_suiteEnabled)
            {
                return;
            }

            bridge = _bridge;
            overridePath = _configPathOverride;
        }

        string configPath = overridePath ?? PerfConfig.ResolveConfigPath(bridge, Main.SavePath);
        PerfConfig config = PerfConfig.LoadOrCreate(configPath, useRecommendedPreset: true);
        lock (SyncLock)
        {
            _currentConfig = config;
        }

        SyncGcTuning(config);
        OnGameThread(() =>
        {
            InstallModLifecyclePatches(config, bridge);
            if (!HasStandalonePerformanceFixesMod())
            {
                PerfFixes.AssetMemoryPatch.ApplyPostLoad(config);
            }
            if (!ShaderWarmupPatch.IsOrbitStageActive)
            {
                if (IoAndAssetLoadFastPathPatch.IsLowRamMmapMode)
                {
                    IoAndAssetLoadFastPathPatch.AdviseTmodMmapsDontNeed();
                }
                bridge?.PurgeNativeMemory(aggressive: false);
            }
            TrySetMonoModJitFastPath(true);
        });
        Console.WriteLine($"[MobilePerfSuite] ModContent.Load synced: {config.ToSummary()}.");
    }

    internal static bool HasStandalonePerformanceFixesMod()
    {
        try
        {
            Mod[]? mods = ModLoader.Mods;
            if (mods is null)
            {
                return false;
            }

            for (int i = 0; i < mods.Length; i++)
            {
                if (string.Equals(mods[i]?.Name, "PerformanceFixes", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool OnModLoaderUnload(UnloadOrig orig)
    {
        TrySetMonoModJitFastPath(false);
        OnGameThread(() =>
        {
            PerfFixes.AssetMemoryPatch.BeforeModUnload();
            SetupContentFastPathPatch.ClearGlobalCaches();
            ClearModHooks();
            ClearPreLoadHooks();
        });
        bool result = orig();
        PerfFixes.AssetMemoryPatch.AfterModUnload(CurrentConfig);
        return result;
    }

    private static void OnSystemWorldLoad(VoidOrig orig)
    {
        orig();
        if (!Main.dedServ)
        {
            PerfFixes.ModPackFixesCoordinator.OnWorldLoad();
            SimdDustAndLiquidPatch.OnWorldLoad();
        }
    }

    private static void OnSystemWorldUnload(VoidOrig orig)
    {
        orig();
        if (!Main.dedServ)
        {
            PerfFixes.TextureAheadPatch.OnWorldUnload();
            PerfFixes.SectionsAheadPatch.OnWorldUnload();
            PerfFixes.HighFpsFramePatch.OnWorldUnload();
            PerfFixes.EntityReplayPatch.OnWorldUnload();
            PerfFixes.MultiplayerPerfPatch.OnWorldUnload();
            PerfFixes.ModPackFixesCoordinator.OnWorldUnload();
            PerfFixes.LazyTexturesPatch.OnWorldUnload();
            IoAndAssetLoadFastPathPatch.AdviseTmodMmapsDontNeed();
            ActiveEntityIndexPatch.OnWorldUnload();
            HudStringCachePatch.OnWorldUnload();
            AudioFastPathPatch.OnWorldUnload();
            SpatialGridAndRecipePatch.OnWorldUnload();
            SimdDustAndLiquidPatch.OnWorldUnload();
            PipelinedLightingAndTrailPatch.OnWorldUnload();
            PersistentJitWarmupPatch.OnWorldUnload();

            PerfConfig cfg = CurrentConfig;
            if (!GcTuningPatch.IsInitialized)
            {
                if (cfg.CompactMemory)
                {
                    PerfFixes.AssetMemoryPatch.TrimSharedPools();
                }

                if (cfg.PoolAssetBuffers)
                {
                    PerfFixes.AssetMemoryPatch.TrimXnbPool();
                }

                IAndroidBridge? bridge;
                lock (SyncLock)
                {
                    bridge = _bridge;
                }
                bridge?.PurgeNativeMemory(aggressive: false);
            }
        }
    }

    private static void OnSystemPostUpdateEverything(VoidOrig orig)
    {
        orig();
        if (!Main.dedServ)
        {
            PerfFixes.LazyMusicPatch.OnPostUpdateEverything();
            PerfFixes.LazyTexturesPatch.OnPostUpdateEverything();
            PerfFixes.TextureAheadPatch.OnPostUpdateEverything();
            PerfFixes.SectionsAheadPatch.OnPostUpdateEverything();
            PerfFixes.MultiplayerPerfPatch.OnPostUpdateEverything();
        }
    }

    private static void InstallPreLoadPatches(PerfConfig config)
    {
        if (HasStandalonePerformanceFixesMod())
        {
            Console.WriteLine("[MobilePerfSuite] Standalone PerformanceFixes mod detected; skipping duplicate built-in PerfFixes hooks.");
            return;
        }

        foreach (IDisposable hook in PerfFixes.AssetMemoryPatch.InstallPreLoad(config))
        {
            RegisterPreLoadHook(hook);
        }

        foreach (IDisposable hook in PerfFixes.LazyTexturesPatch.InstallPreLoad(config))
        {
            RegisterPreLoadHook(hook);
        }

        if (PerfFixes.LazyTexturesPatch.Active)
        {
            var pixelHooks = new List<IDisposable>();
            PerfFixes.LazyTexturesPatch.HookLoadedModPixelAccess(pixelHooks);
            for (int i = 0; i < pixelHooks.Count; i++)
            {
                RegisterPreLoadHook(pixelHooks[i]);
            }
        }
    }

    // ModContent.Load and ModLoader.Unload run on a worker thread while the main thread still
    // calls Main.DoDraw/DoUpdate/NPC methods; marshal detour installs/disposals onto the main
    // thread so MonoMod trampolines cannot race with active calls.
    private static void OnGameThread(Action action)
    {
        if (Main.dedServ || Program.IsMainThread || Main.instance == null)
        {
            action();
            return;
        }

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Main.QueueMainThreadAction(() =>
        {
            try
            {
                action();
                completed.SetResult();
            }
            catch (Exception error)
            {
                completed.SetException(error);
            }
        });
        completed.Task.GetAwaiter().GetResult();
    }

    private static void SyncGcTuning(PerfConfig config)
    {
        if (config.GcSustainedLowLatency)
        {
            IAndroidBridge? bridge;
            lock (SyncLock)
            {
                bridge = _bridge;
            }
            if (!GcTuningPatch.IsInitialized && GcTuningPatch.Initialize(bridge) == 0)
            {
                lock (SyncLock)
                {
                    _gcTuningOwnedBySuite = true;
                }
            }
            else if (bridge is not null)
            {
                GcTuningPatch.Initialize(bridge);
            }
        }
        else
        {
            bool shouldShutdown;
            lock (SyncLock)
            {
                shouldShutdown = _gcTuningOwnedBySuite;
                _gcTuningOwnedBySuite = false;
            }

            if (shouldShutdown)
            {
                GcTuningPatch.Shutdown();
            }
        }
    }

    private static void InstallModLifecyclePatches(PerfConfig config, IAndroidBridge? bridge)
    {
        foreach (IDisposable hook in ParticleBudgetPatch.Install(config, () => AdpfPatch.EffectiveThermalPressure))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in LightingBudgetPatch.Install(config, () => AdpfPatch.EffectiveThermalPressure))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in RenderTargetCachePatch.Install(config, () => AdpfPatch.GovernorState))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in HotLoopPoolingPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in LightingFastColorPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in MinimapExportFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in TilePaintFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in CollisionFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        // Keep native FNA3D TileBatch.Begin and SpriteBatch state setup on both GLES and Vulkan:
        // managed effect/empty-flush elision can leave stale GPU state across render targets,
        // device resets, and custom mod shaders, while FNA3D already deduplicates state natively.
        foreach (IDisposable hook in TileDrawBatchPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in ParallelAndLockPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in EngineFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in RenderHotPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in LuminancePerfPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in CalamityPerfPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in NoxusBossPerfPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in InfernumPerfPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in GpuBandwidthFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in WorldRenderFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in EntityAndLightingFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in EntityHookDispatchPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in UiAndInventoryFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in SimulationAndWorldFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in SpatialGridAndRecipePatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in ActiveEntityIndexPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in PlayerDrawLayerCachePatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in HudStringCachePatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in AsyncAudioDecodePatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in AudioFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in SimdDustAndLiquidPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in PipelinedLightingAndTrailPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in Fna3dNativeBridgePatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in InstancedSpriteBatchPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in DirtyStripTileTargetPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in DynamicResolutionPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in ShaderWarmupPatch.Install(config, bridge))
        {
            RegisterModHook(hook);
        }

        if (!HasStandalonePerformanceFixesMod())
        {
            foreach (IDisposable hook in PerfFixes.LazyMusicPatch.Install(config))
            {
                RegisterModHook(hook);
            }

            foreach (IDisposable hook in PerfFixes.TextureAheadPatch.Install(config))
            {
                RegisterModHook(hook);
            }

            foreach (IDisposable hook in PerfFixes.TextAndUiFastPathPatch.Install(config))
            {
                RegisterModHook(hook);
            }

            foreach (IDisposable hook in PerfFixes.SectionsAheadPatch.Install(config))
            {
                RegisterModHook(hook);
            }

            foreach (IDisposable hook in PerfFixes.HighFpsFramePatch.Install(config))
            {
                RegisterModHook(hook);
            }

            foreach (IDisposable hook in PerfFixes.EntityReplayPatch.Install(config))
            {
                RegisterModHook(hook);
            }

            foreach (IDisposable hook in PerfFixes.MultiplayerPerfPatch.Install(config))
            {
                RegisterModHook(hook);
            }

            foreach (IDisposable hook in PerfFixes.ModPackFixesCoordinator.Install(config))
            {
                RegisterModHook(hook);
            }
        }

        // Install last so background PrepareMethod never races MonoMod detour installation.
        foreach (IDisposable hook in PersistentJitWarmupPatch.Install(config))
        {
            RegisterModHook(hook);
        }
    }

    internal static void RegisterPreLoadHook(IDisposable hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        lock (SyncLock)
        {
            PreLoadHooks.Add(hook);
        }
    }

    internal static void RegisterModHook(IDisposable hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        lock (SyncLock)
        {
            ModHooks.Add(hook);
        }
    }

    private static void ClearPreLoadHooks()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            if (PreLoadHooks.Count == 0)
            {
                return;
            }

            toDispose = PreLoadHooks.AsEnumerable().Reverse().ToList();
            PreLoadHooks.Clear();
        }

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    private static void ClearModHooks()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            if (ModHooks.Count == 0)
            {
                return;
            }

            toDispose = ModHooks.AsEnumerable().Reverse().ToList();
            ModHooks.Clear();
        }

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    internal static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            args,
            null)
        ?? throw new MissingMethodException(type.FullName, name);
}
