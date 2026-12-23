using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Threading;
using Microsoft.Xna.Framework;
using MobileLauncher.Bootstrap.Platform;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static class GcTuningPatch
{
    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);
    private delegate void FinishPlayWorldOrig();
    private delegate void SaveAndQuitOrig(object threadContext);
    private delegate void CheckDeadOrig(NPC npc);
    private delegate void CheckDeadHook(CheckDeadOrig orig, NPC npc);

    private const long MinForcedBoundaryIntervalMs = 1000;
    private const long MinSoftBoundaryIntervalMs = 5000;
    private const long MinPauseCollectIntervalMs = 30000;
    private const long MinPauseHeapGrowthBytes = 64L * 1024L * 1024L;
    private const long MemoryPressureCheckIntervalMs = 30000;
    private const uint MemoryPressureCheckIntervalTicks = 1800u;
    private const long TrimMemoryCooldownMs = 10000;
    private const int AndroidTrimMemoryRunningLow = 10;
    private const int AndroidTrimMemoryRunningCritical = 15;
    private const int AndroidTrimMemoryUiHidden = 20;
    private const int AndroidTrimMemoryBackground = 40;
    private const int AndroidTrimMemoryModerate = 60;
    private const int AndroidTrimMemoryComplete = 80;

    internal enum MemoryTrimAction
    {
        Ignore,
        TrimNonCritical,
        TrimCritical,
    }
    private static readonly Func<IAndroidBridge, int>? ConsumeMemoryTrimDelegate = ResolveConsumeMemoryTrim();

    private static Func<IAndroidBridge, int>? ResolveConsumeMemoryTrim()
    {
        try
        {
            MethodInfo? m = typeof(IAndroidBridge).GetMethod(
                "ConsumeMemoryTrimLevel",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                Type.EmptyTypes,
                null);
            return m is not null ? (Func<IAndroidBridge, int>)Delegate.CreateDelegate(typeof(Func<IAndroidBridge, int>), m) : null;
        }
        catch
        {
            return null;
        }
    }
    private const long MinEmergencyHeapFloorBytes = 384L * 1024L * 1024L;
    private const long MaxEmergencyHeapFloorBytes = 6144L * 1024L * 1024L;

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object SyncLock = new();
    private static IAndroidBridge? _bridge;
    private static volatile bool _inActiveGameplay;
    private static bool _wasInMenu = true;
    private static bool _latencyModeSupported = true;
    private static long _lastCollectTickMs;
    private static long _lastCompactCollectTickMs;
    private static long _lastCollectHeapBytes;
    private static long _lastPressureCheckTickMs;
    private static uint _lastPressureCheckGameTick;
    private static bool _hasPressureCheckGameTick;
    private static long _lastTrimCollectTickMs;
    private static uint _pressureCheckTicks;

    internal static bool IsInitialized
    {
        get
        {
            lock (SyncLock)
            {
                return Hooks.Count > 0;
            }
        }
    }

    public static int Initialize(IAndroidBridge? bridge = null)
    {
        lock (SyncLock)
        {
            if (bridge is not null)
            {
                _bridge = bridge;
            }
            if (Hooks.Count > 0)
            {
                return 0;
            }
        }

        var createdHooks = new List<IDisposable>();
        try
        {
            var lifecycleOrder = new DetourConfig("app.com.tmlpocket.perf.gc.lifecycle", priority: 900);
            createdHooks.Add(new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)OnModContentLoad, lifecycleOrder));
            createdHooks.Add(new Hook(Method(typeof(ModLoader), "Unload"), (UnloadHook)OnModLoaderUnload, lifecycleOrder));
            createdHooks.Add(new Hook(Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType()), (DoUpdateHook)OnMainDoUpdate));
            createdHooks.Add(new Hook(Method(typeof(WorldGen), "FinishPlayWorld"), (Action<FinishPlayWorldOrig>)OnFinishPlayWorld));
            createdHooks.Add(new Hook(Method(typeof(WorldGen), "SaveAndQuitCallBack", typeof(object)), (Action<SaveAndQuitOrig, object>)OnSaveAndQuit));
            createdHooks.Add(new Hook(Method(typeof(NPC), "checkDead"), (CheckDeadHook)OnNpcCheckDead));

            bool allowSustainedLowLatency = !GCSettings.IsServerGC && ShouldUseSustainedLowLatency(
                Environment.GetEnvironmentVariable("TML_PERFORMANCE_PROFILE"),
                Environment.GetEnvironmentVariable("DOTNET_GCConserveMemory"));

            lock (SyncLock)
            {
                Hooks.AddRange(createdHooks);
                createdHooks.Clear();
                _inActiveGameplay = false;
                _wasInMenu = true;
                _latencyModeSupported = allowSustainedLowLatency;
                _lastCollectTickMs = 0;
                _lastCompactCollectTickMs = 0;
                _lastCollectHeapBytes = 0;
                _lastPressureCheckTickMs = 0;
                _lastPressureCheckGameTick = 0;
                _hasPressureCheckGameTick = false;
            }

            Console.WriteLine(
                $"[MobilePerfGC] Ready: serverGC={GCSettings.IsServerGC}, initialLatency={GCSettings.LatencyMode}, sustainedLowLatencySupported={_latencyModeSupported}.");
            return 0;
        }
        catch (Exception ex)
        {
            for (int i = createdHooks.Count - 1; i >= 0; i--)
            {
                createdHooks[i].Dispose();
            }

            Shutdown();
            Console.WriteLine($"[MobilePerfGC] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            RestoreInteractiveLocked("shutdown");
            toDispose = Hooks.AsEnumerable().Reverse().ToList();
            Hooks.Clear();
            _inActiveGameplay = false;
            _wasInMenu = true;
            _lastPressureCheckTickMs = 0;
            _lastPressureCheckGameTick = 0;
            _hasPressureCheckGameTick = false;
        }

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    private static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            args,
            null)
        ?? throw new MissingMethodException(type.FullName, name);

    private static void OnModContentLoad(LoadOrig orig, CancellationToken token)
    {
        EnterBatchLatency("mod-load");
        try
        {
            orig(token);
        }
        finally
        {
            RestoreInteractive("mod-load");
        }

        if (!Main.dedServ)
        {
            bool needCompact = ShouldCompactAfterModLoad();
            RequestSafeBoundaryCollect("mod-load", force: true, compact: needCompact);
        }
    }

    private static bool OnModLoaderUnload(UnloadOrig orig)
    {
        bool hadLoadedMods = (ModLoader.Mods?.Length ?? 0) > 1;
        RestoreInteractive("mod-unload");
        bool result = orig();
        if (!Main.dedServ && hadLoadedMods)
        {
            RequestSafeBoundaryCollect("mod-unload", force: true, compact: true);
        }
        return result;
    }

    private static void OnMainDoUpdate(DoUpdateOrig orig, Main main, ref GameTime gameTime)
    {
        orig(main, ref gameTime);
        if (Main.dedServ)
        {
            return;
        }

        bool inMenu = Main.gameMenu;
        bool activeGameplay = !inMenu && !Main.gamePaused;
        if (activeGameplay == _inActiveGameplay)
        {
            if (inMenu != _wasInMenu)
            {
                lock (SyncLock)
                {
                    _wasInMenu = inMenu;
                }
            }

            if ((++_pressureCheckTicks & 0x3F) == 0)
            {
                PollAndroidMemoryTrim();
                if (activeGameplay && ((_pressureCheckTicks & 0xFF) == 0))
                {
                    CheckActiveGameplayMemoryPressure();
                }
            }
            return;
        }

        bool shouldCollect = false;
        bool forceCollect = false;
        string? collectReason = null;

        lock (SyncLock)
        {
            bool enteredFromMenu = _wasInMenu;
            _wasInMenu = inMenu;
            if (activeGameplay != _inActiveGameplay)
            {
                _inActiveGameplay = activeGameplay;
                if (activeGameplay)
                {
                    if (enteredFromMenu && Main.netMode == 1)
                    {
                        // Multiplayer client joins skip WorldGen.FinishPlayWorld; sweep load garbage before locking latency.
                        shouldCollect = true;
                        forceCollect = true;
                        collectReason = "world-load";
                    }

                    EnterSustainedLowLatencyLocked();
                }
                else
                {
                    RestoreInteractiveLocked(inMenu ? "menu-transition" : "pause-transition");
                    if (inMenu)
                    {
                        shouldCollect = true;
                        forceCollect = true;
                        collectReason = "menu-transition";
                    }
                    else
                    {
                        GCMemoryInfo info = GC.GetGCMemoryInfo();
                        if (ShouldCollectOnPause(
                                Environment.TickCount64,
                                _lastCollectTickMs,
                                info.HeapSizeBytes,
                                _lastCollectHeapBytes,
                                info.TotalAvailableMemoryBytes))
                        {
                            shouldCollect = true;
                            forceCollect = false;
                            collectReason = "pause-transition";
                        }
                    }
                }
            }
        }

        if (shouldCollect && collectReason is not null)
        {
            RequestSafeBoundaryCollect(collectReason, forceCollect);
        }
    }

    private static void OnFinishPlayWorld(FinishPlayWorldOrig orig)
    {
        orig();
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("world-load", force: true);
        }
    }

    private static void OnSaveAndQuit(SaveAndQuitOrig orig, object threadContext)
    {
        RestoreInteractive("world-exit");
        orig(threadContext);
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("world-exit", force: true, compact: true);
        }
    }

    private static void OnNpcCheckDead(CheckDeadOrig orig, NPC npc)
    {
        bool wasActiveBoss = !Main.dedServ && npc.boss && npc.active;
        orig(npc);
        if (wasActiveBoss && !npc.active && !HasAnyOtherActiveBoss(npc))
        {
            RequestSafeBoundaryCollect("boss-death", force: false);
        }
    }

    private static bool HasAnyOtherActiveBoss(NPC diedNpc)
    {
        NPC[]? npcs = Main.npc;
        if (npcs is null)
        {
            return false;
        }

        int limit = Math.Min(Main.maxNPCs, npcs.Length);
        for (int i = 0; i < limit; i++)
        {
            NPC? other = npcs[i];
            if (other is not null && other.active && other.boss && !ReferenceEquals(other, diedNpc))
            {
                return true;
            }
        }

        return false;
    }

    private static void EnterSustainedLowLatencyLocked()
    {
        if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.SustainedLowLatency)
        {
            return;
        }

        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        }
        catch (InvalidOperationException ex)
        {
            _latencyModeSupported = false;
            Console.WriteLine($"[MobilePerfGC] SustainedLowLatency unsupported in current GC mode; disabled: {ex.Message}");
        }
    }

    private static void EnterBatchLatency(string reason)
    {
        lock (SyncLock)
        {
            _inActiveGameplay = false;
            if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.Batch)
            {
                return;
            }

            try
            {
                GCSettings.LatencyMode = GCLatencyMode.Batch;
            }
            catch (InvalidOperationException ex)
            {
                _latencyModeSupported = false;
                Console.WriteLine($"[MobilePerfGC] Batch latency mode unsupported ({reason}): {ex.Message}");
            }
        }
    }

    private static bool ShouldCompactAfterModLoad()
    {
        string? conserve = Environment.GetEnvironmentVariable("DOTNET_GCConserveMemory");
        if (!string.IsNullOrEmpty(conserve) && !string.Equals(conserve, "0", StringComparison.Ordinal))
        {
            return true;
        }

        GCMemoryInfo info = GC.GetGCMemoryInfo();
        if (info.HeapSizeBytes >= ComputeEmergencyHeapFloorBytes(info.TotalAvailableMemoryBytes))
        {
            return true;
        }

        return info.TotalAvailableMemoryBytes > 0 &&
            info.HeapSizeBytes >= (info.TotalAvailableMemoryBytes / 100L) * 70L;
    }

    private static void RestoreInteractive(string reason)
    {
        lock (SyncLock)
        {
            _inActiveGameplay = false;
            RestoreInteractiveLocked(reason);
        }
    }

    private static void RestoreInteractiveLocked(string reason)
    {
        if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.Interactive)
        {
            return;
        }

        try
        {
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
        }
        catch (InvalidOperationException ex)
        {
            _latencyModeSupported = false;
            Console.WriteLine($"[MobilePerfGC] Failed to restore Interactive latency mode ({reason}): {ex.Message}");
        }
    }

    internal static bool ShouldUseSustainedLowLatency(string? performanceProfile, string? conserveMemoryEnv)
    {
        if (string.Equals(performanceProfile, "power-saving", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (int.TryParse(conserveMemoryEnv, out int conserve) && conserve >= 7)
        {
            return false;
        }
        return true;
    }

    internal static bool ShouldCollectOnPause(
        long nowMs,
        long lastCollectMs,
        long currentHeapBytes,
        long lastBaselineHeapBytes,
        long totalAvailableMemoryBytes)
    {
        if (lastCollectMs != 0 && nowMs - lastCollectMs < MinPauseCollectIntervalMs)
        {
            return false;
        }

        if (currentHeapBytes >= ComputeEmergencyHeapFloorBytes(totalAvailableMemoryBytes))
        {
            return true;
        }

        if (totalAvailableMemoryBytes > 0 && currentHeapBytes >= (totalAvailableMemoryBytes / 100L) * 50L)
        {
            return true;
        }

        return lastBaselineHeapBytes <= 0 || currentHeapBytes - lastBaselineHeapBytes >= MinPauseHeapGrowthBytes;
    }

    internal static long ComputeEmergencyHeapFloorBytes(long totalAvailableMemoryBytes)
    {
        if (totalAvailableMemoryBytes <= 0)
        {
            return MaxEmergencyHeapFloorBytes;
        }
        long scaled = (totalAvailableMemoryBytes / 100L) * 60L;
        return Math.Clamp(scaled, MinEmergencyHeapFloorBytes, MaxEmergencyHeapFloorBytes);
    }

    internal static MemoryTrimAction ClassifyAndroidMemoryTrim(int trimLevel, bool inActiveGameplay)
    {
        if (trimLevel >= AndroidTrimMemoryModerate || trimLevel == AndroidTrimMemoryRunningCritical)
        {
            return MemoryTrimAction.TrimCritical;
        }

        if (trimLevel == AndroidTrimMemoryRunningLow)
        {
            return MemoryTrimAction.TrimNonCritical;
        }

        if (trimLevel == AndroidTrimMemoryBackground)
        {
            return inActiveGameplay ? MemoryTrimAction.Ignore : MemoryTrimAction.TrimNonCritical;
        }

        return MemoryTrimAction.Ignore;
    }

    internal static bool ShouldTrimPoolsForAndroidMemoryTrim(int trimLevel) =>
        trimLevel == AndroidTrimMemoryRunningLow ||
        trimLevel == AndroidTrimMemoryRunningCritical ||
        trimLevel >= AndroidTrimMemoryModerate;

    internal static bool ShouldRunGameplayMemoryPressureCheck(
        uint currentGameTick,
        ref uint lastCheckGameTick,
        ref bool hasLastCheckGameTick,
        long nowMs,
        ref long lastCheckTickMs)
    {
        if (!hasLastCheckGameTick)
        {
            lastCheckGameTick = currentGameTick;
            hasLastCheckGameTick = true;
            lastCheckTickMs = nowMs;
            return false;
        }

        if (unchecked(currentGameTick - lastCheckGameTick) < MemoryPressureCheckIntervalTicks)
        {
            return false;
        }

        if (lastCheckTickMs != 0 && nowMs - lastCheckTickMs < MemoryPressureCheckIntervalMs)
        {
            return false;
        }

        lastCheckGameTick = currentGameTick;
        lastCheckTickMs = nowMs;
        return true;
    }

    internal static bool ShouldCompactOnAndroidMemoryTrim(MemoryTrimAction action, bool safeToCompact) =>
        action == MemoryTrimAction.TrimCritical || safeToCompact;

    internal static void PollAndroidMemoryTrim()
    {
        IAndroidBridge? bridge = _bridge;
        Func<IAndroidBridge, int>? consumeTrim = ConsumeMemoryTrimDelegate;
        if (bridge is null || consumeTrim is null)
        {
            return;
        }

        int trimLevel = consumeTrim(bridge);
        bool safeToCompact = Main.gameMenu || Main.gamePaused;
        MemoryTrimAction action = ClassifyAndroidMemoryTrim(trimLevel, inActiveGameplay: !safeToCompact);
        if (action == MemoryTrimAction.Ignore)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_lastTrimCollectTickMs != 0 && now - _lastTrimCollectTickMs < TrimMemoryCooldownMs)
        {
            return;
        }
        _lastTrimCollectTickMs = now;

        long beforeMiB = GC.GetTotalMemory(false) / (1024L * 1024L);
        bool trimmedPools = ShouldTrimPoolsForAndroidMemoryTrim(trimLevel);
        if (trimmedPools)
        {
            TrimManagedPools();
        }

        if (action == MemoryTrimAction.TrimCritical)
        {
            RenderTargetCachePatch.ReleaseIdleCachedTargetsHint();
            bool compact = ShouldCompactOnAndroidMemoryTrim(action, safeToCompact);
            // Final LMKD warning: briefly drop SustainedLowLatency so Gen2+LOH compaction actually frees memory.
            bool restoreLowLatency = compact && !safeToCompact && _latencyModeSupported &&
                GCSettings.LatencyMode == GCLatencyMode.SustainedLowLatency;
            if (restoreLowLatency)
            {
                RestoreInteractive($"android-trim-{trimLevel}");
            }

            try
            {
                RequestSafeBoundaryCollect($"android-trim-{trimLevel}", force: true, compact: compact, trimPools: !trimmedPools);
            }
            finally
            {
                if (restoreLowLatency)
                {
                    lock (SyncLock)
                    {
                        if (!Main.gameMenu && !Main.gamePaused)
                        {
                            _inActiveGameplay = true;
                            EnterSustainedLowLatencyLocked();
                        }
                    }
                }
            }
        }
        else
        {
            RequestSafeBoundaryCollect($"android-trim-{trimLevel}", force: true, compact: false, trimPools: false);
        }

        long afterMiB = GC.GetTotalMemory(false) / (1024L * 1024L);
        Console.WriteLine($"[MobilePerfGC] Android onTrimMemory(level={trimLevel}): heap {beforeMiB}->{afterMiB} MiB.");
    }

    private static void CheckActiveGameplayMemoryPressure()
    {
        if (!ShouldRunGameplayMemoryPressureCheck(
                Main.GameUpdateCount,
                ref _lastPressureCheckGameTick,
                ref _hasPressureCheckGameTick,
                Environment.TickCount64,
                ref _lastPressureCheckTickMs))
        {
            return;
        }

        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long highThreshold = info.HighMemoryLoadThresholdBytes;
        long emergencyHeapFloor = ComputeEmergencyHeapFloorBytes(info.TotalAvailableMemoryBytes);
        // Android keeps system MemoryLoadBytes >=80% via Linux page cache; only intervene
        // when managed heap itself is genuinely large and system memory pressure is critical.
        if (highThreshold > 0 &&
            info.HeapSizeBytes >= emergencyHeapFloor &&
            info.MemoryLoadBytes >= (highThreshold / 100L) * 93L)
        {
            RequestSafeBoundaryCollect("high-memory-pressure", force: false);
        }
    }

    private static void TrimManagedPools()
    {
        PerfConfig cfg = PerfPatchManager.CurrentConfig;
        if (cfg.CompactMemory)
        {
            PerfFixes.AssetMemoryPatch.TrimSharedPools();
        }

        if (cfg.PoolAssetBuffers)
        {
            PerfFixes.AssetMemoryPatch.TrimXnbPool();
        }

        if (cfg.BackgroundXnbPreload)
        {
            PerfFixes.TextureAheadPatch.Trim();
        }
    }

    private static void RequestSafeBoundaryCollect(string reason, bool force, bool compact = false, bool trimPools = true)
    {
        long now = Environment.TickCount64;
        long minInterval = force ? MinForcedBoundaryIntervalMs : MinSoftBoundaryIntervalMs;

        lock (SyncLock)
        {
            // Keep compacting boundary collects (world-exit/mod-load) independent from prior non-compacting collects.
            long lastTick = compact ? _lastCompactCollectTickMs : _lastCollectTickMs;
            if (lastTick != 0 && now - lastTick < minInterval)
            {
                return;
            }

            _lastCollectTickMs = now;
            if (compact)
            {
                _lastCompactCollectTickMs = now;
            }
        }

        if (compact)
        {
            if (trimPools)
            {
                TrimManagedPools();
            }

            // Single compacting Gen2+LOH pass at loading boundaries; avoids double stop-the-world stalls.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Volatile.Write(ref _lastCollectHeapBytes, GC.GetTotalMemory(false));
            Console.WriteLine($"[MobilePerfGC] Triggered blocking compacting Gen2+LOH collect ({reason}); latency={GCSettings.LatencyMode}.");
            return;
        }

        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        Volatile.Write(ref _lastCollectHeapBytes, GC.GetTotalMemory(false));
        Console.WriteLine($"[MobilePerfGC] Triggered non-blocking Gen2 optimized collect ({reason}); latency={GCSettings.LatencyMode}.");
    }
}
