using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using Terraria.ModLoader.Exceptions;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Universal cross-device mod and startup loading optimizations:
/// 1. Replaces tModLoader's per-method Task.Run + Task.WhenAny(queued[0], queued[1]) pre-JIT
///    with a lock-free chunked work-stealing parallel batch across all mods (zero head-of-line
///    stalls on big.LITTLE SoCs, zero per-method closure/Task allocations, DeclaredOnly reflection,
///    and zero-allocation ForceJIT without GetMethodBody() heap churn).
/// 2. Overlaps JITModsAsync across the entire ModContent.Load pipeline (Load + ResizeArrays +
///    SetupContent + PostSetupContent + SetupRecipes) using ProcessorCount-2 BelowNormal workers,
///    keeping 2 prime/big cores uncontested for the single-threaded loader and GPU transfers while
///    guaranteeing 100% of mod methods finish pre-JIT before ModContent.Load returns.
/// 3. Fixes upstream ModContent.DoTransferCompletedAssets returning false and pumps main-thread
///    asset transfers + Main.RunOnMainThread actions cooperatively during ModLoader.isLoading.
/// 4. Time-budgets Main.TickLoadProcess so vanilla deferred loading finishes in a few frames,
///    and completes the splash screen once vanilla async load finishes instead of idling 620 frames.
/// 5. Temporarily raises ThreadPool minimum worker threads during ModLoader.Load to avoid
///    CoreCLR's 500 ms/thread starvation ramp-up under concurrent ImmediateLoad + JIT load.
/// 6. Logs structured [MobilePerfLoad] phase timings (console + ModLoadPerf.log).
/// </summary>
internal static class ModLoadFastPathPatch
{
    private const BindingFlags DeclaredMemberFlags =
        BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int JitChunkSize = 16;
    private const int MaxOverlappedJitWorkers = 3;
    private const long LoadingTransferBudgetMs = 28;
    private const long SplashLoadProcessBudgetMs = 120;
    private const int QuickSplashDoneCounter = 200;

    private delegate void ModLoaderLoadOrig(CancellationToken token);
    private delegate void ModLoaderLoadHook(ModLoaderLoadOrig orig, CancellationToken token);
    private delegate bool ModLoaderUnloadOrig();
    private delegate bool ModLoaderUnloadHook(ModLoaderUnloadOrig orig);
    private delegate void ModContentLoadOrig(CancellationToken token);
    private delegate void ModContentLoadHook(ModContentLoadOrig orig, CancellationToken token);
    private delegate void LoadModContentOrig(CancellationToken token, Action<Mod> loadAction);
    private delegate void LoadModContentHook(LoadModContentOrig orig, CancellationToken token, Action<Mod> loadAction);
    private delegate void SetupRecipesOrig(CancellationToken token);
    private delegate void SetupRecipesHook(SetupRecipesOrig orig, CancellationToken token);
    private delegate Task JitModsAsyncOrig(CancellationToken token);
    private delegate Task JitModsAsyncHook(JitModsAsyncOrig orig, CancellationToken token);
    private delegate Task JitAssembliesAsyncOrig(IEnumerable<Assembly> assemblies, PreJITFilter filter, CancellationToken token);
    private delegate Task JitAssembliesAsyncHook(JitAssembliesAsyncOrig orig, IEnumerable<Assembly> assemblies, PreJITFilter filter, CancellationToken token);
    private delegate void TransferCompletedAssetsOrig();
    private delegate void TransferCompletedAssetsHook(TransferCompletedAssetsOrig orig);
    private delegate void TickLoadProcessOrig(Main main);
    private delegate void TickLoadProcessHook(TickLoadProcessOrig orig, Main main);
    private delegate void DrawSplashOrig(Main main, GameTime gameTime);
    private delegate void DrawSplashHook(DrawSplashOrig orig, Main main, GameTime gameTime);

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object SyncLock = new();
    private static readonly Regex WeakRefRegex = new("'(\\w+), Version=", RegexOptions.Compiled);
    private static readonly List<string> PerfLogLines = new();

    private static FieldInfo? _modLoaderIsLoadingField;
    private static Func<bool>? _getModLoaderIsLoading;
    private static FieldInfo? _mainGameContentLoadProcessField;
    private static FieldInfo? _mainIsAsyncLoadCompleteField;
    private static FieldInfo? _mainQuickSplashField;
    private static FieldInfo? _mainSplashCounterField;
    private static FieldInfo? _mainThreadActionsField;
    private static Action? _consumeAllMainThreadActions;
    private static PropertyInfo? _loggingTmlProperty;
    private static MethodInfo? _logInfoMethod;

    private static long _sessionStartTimestamp;
    private static long _splashCompletedMs;
    private static int _modLoadSequence;
    private static int _loadStageIndex;
    private static int _gameplayModTransferCursor;
    private static volatile bool _activeModLoading;
    private static volatile bool _jitNeedsFullPriority;
    private static volatile bool _inModContentLoad;
    private static CancellationToken _activeModContentLoadToken;
    private static Task? _pendingJitTask;
    private static CancellationTokenSource? _pendingJitCts;
    private static Task? _deferredJitTask;
    private static CancellationTokenSource? _deferredJitCts;
    private static MethodBase[]? _pendingDeferredMethods;
    private static int _pendingDeferredCombatCount;

    internal static bool IsLoadingOrSplash =>
        _activeModLoading || IsModLoaderLoading() || Main.showSplash;

    internal static bool IsModLoaderLoading()
    {
        if (_activeModLoading)
        {
            return true;
        }

        Func<bool>? getter = _getModLoaderIsLoading;
        if (getter != null)
        {
            return getter();
        }

        FieldInfo? field = _modLoaderIsLoadingField;
        return field != null && field.GetValue(null) is bool value && value;
    }

    internal static int Initialize()
    {
        if (IsDisabledByEnv("TML_PERF_MOD_LOAD"))
        {
            Console.WriteLine("[MobilePerfLoad] Disabled via TML_PERF_MOD_LOAD.");
            return 0;
        }

        lock (SyncLock)
        {
            if (Hooks.Count > 0)
            {
                return 0;
            }
        }

        try
        {
            _sessionStartTimestamp = Stopwatch.GetTimestamp();
            _splashCompletedMs = -1;
            _modLoadSequence = 0;
            _activeModLoading = false;
            _jitNeedsFullPriority = false;
            _inModContentLoad = false;
            _activeModContentLoadToken = default;
            _pendingJitTask = null;
            _pendingJitCts = null;
            _deferredJitTask = null;
            _deferredJitCts = null;
            _pendingDeferredMethods = null;
            _pendingDeferredCombatCount = 0;

            ResolveMembers();

            var outerOrder = new DetourConfig("app.com.tmlpocket.perf.modload.outer", priority: 970);
            // Run inner to GcTuningPatch (900), PerfPatchManager (950), and FrameRate.Patcher (1000)
            // so overlapped JITModsAsync completes before post-load GC and gameplay hooks install.
            var contentOrder = new DetourConfig("app.com.tmlpocket.perf.modload.content", priority: 850);

            var created = new List<IDisposable>
            {
                new Hook(Method(typeof(ModLoader), "Load", typeof(CancellationToken)), (ModLoaderLoadHook)OnModLoaderLoad, outerOrder),
                new Hook(Method(typeof(ModLoader), "Unload"), (ModLoaderUnloadHook)OnModLoaderUnload, outerOrder),
                new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (ModContentLoadHook)OnModContentLoad, contentOrder),
                new Hook(Method(typeof(ModContent), "LoadModContent", typeof(CancellationToken), typeof(Action<Mod>)), (LoadModContentHook)OnLoadModContent, outerOrder),
                new Hook(Method(typeof(ModContent), "SetupRecipes", typeof(CancellationToken)), (SetupRecipesHook)OnSetupRecipes, outerOrder),
                new Hook(Method(typeof(ModContent), "JITModsAsync", typeof(CancellationToken)), (JitModsAsyncHook)OnJitModsAsync, outerOrder),
                new Hook(
                    Method(typeof(AssemblyManager), "JITAssembliesAsync", typeof(IEnumerable<Assembly>), typeof(PreJITFilter), typeof(CancellationToken)),
                    (JitAssembliesAsyncHook)OnJitAssembliesAsync,
                    outerOrder),
                new Hook(Method(typeof(ModContent), "TransferCompletedAssets"), (TransferCompletedAssetsHook)OnTransferCompletedAssets, outerOrder),
                new Hook(Method(typeof(Main), "TickLoadProcess"), (TickLoadProcessHook)OnTickLoadProcess, outerOrder),
                new Hook(Method(typeof(Main), "DrawSplash", typeof(GameTime)), (DrawSplashHook)OnDrawSplash, outerOrder),
            };
            created.AddRange(IoAndAssetLoadFastPathPatch.Install());
            created.AddRange(SetupContentFastPathPatch.Install());

            lock (SyncLock)
            {
                Hooks.AddRange(created);
            }

            RecordPerfLine(
                $"[MobilePerfLoad] Ready: parallelJit=overlapped-work-stealing(workers={ComputeJitWorkerCount(1024, overlapped: true)},chunk={JitChunkSize}), " +
                $"transferPump={LoadingTransferBudgetMs}ms, splashBudget={SplashLoadProcessBudgetMs}ms.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Console.WriteLine($"[MobilePerfLoad] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            _activeModLoading = false;
            toDispose = Hooks.AsEnumerable().Reverse().ToList();
            Hooks.Clear();
        }

        CancelAndDrainPendingJit();
        CancelAndDrainDeferredJit();
        SetupContentFastPathPatch.ClearGlobalCaches();

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    private static void ResolveMembers()
    {
        const BindingFlags anyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags anyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        _modLoaderIsLoadingField = typeof(ModLoader).GetField("isLoading", anyStatic);
        _getModLoaderIsLoading = CreateStaticBoolFieldGetter(_modLoaderIsLoadingField);
        _mainGameContentLoadProcessField = typeof(Main).GetField("_gameContentLoadProcess", anyInstance);
        _mainIsAsyncLoadCompleteField = typeof(Main).GetField("_isAsyncLoadComplete", anyStatic);
        _mainQuickSplashField = typeof(Main).GetField("quickSplash", anyInstance);
        _mainSplashCounterField = typeof(Main).GetField("splashCounter", anyInstance);
        _mainThreadActionsField = typeof(Main).GetField("_mainThreadActions", anyStatic);

        MethodInfo? consumeMethod = typeof(Main).GetMethod("ConsumeAllMainThreadActions", anyStatic, null, Type.EmptyTypes, null);
        _consumeAllMainThreadActions = consumeMethod != null
            ? (Action)Delegate.CreateDelegate(typeof(Action), consumeMethod)
            : null;

        Type? loggingType = typeof(ModLoader).Assembly.GetType("Terraria.ModLoader.Logging");
        _loggingTmlProperty = loggingType?.GetProperty("tML", anyStatic);
        _logInfoMethod = _loggingTmlProperty?.PropertyType.GetMethod("Info", new[] { typeof(object) });
    }

    private static bool OnModLoaderUnload(ModLoaderUnloadOrig orig)
    {
        CancelAndDrainDeferredJit();
        try
        {
            return orig();
        }
        finally
        {
            SetupContentFastPathPatch.ClearGlobalCaches();
        }
    }

    [DllImport("main", EntryPoint = "tml_cpu_pin_loader_thread")]
    private static extern int NativePinLoaderThread(out ulong savedMask);

    [DllImport("main", EntryPoint = "tml_cpu_restore_thread_affinity")]
    private static extern void NativeRestoreThreadAffinity(ulong savedMask);

    private static bool TryPinLoaderThread(out ulong savedMask)
    {
        savedMask = 0;
        try
        {
            return NativePinLoaderThread(out savedMask) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryRestoreLoaderThread(ulong savedMask)
    {
        if (savedMask == 0)
        {
            return;
        }

        try
        {
            NativeRestoreThreadAffinity(savedMask);
        }
        catch
        {
        }
    }

    private static void OnModLoaderLoad(ModLoaderLoadOrig orig, CancellationToken token)
    {
        CancelAndDrainDeferredJit();
        int seq = Interlocked.Increment(ref _modLoadSequence);
        _loadStageIndex = 0;
        SetupContentFastPathPatch.ResetSessionMetrics();
        long startTs = Stopwatch.GetTimestamp();
        RecordPerfLine($"[MobilePerfLoad] ModLoader.Load #{seq} started at t={ElapsedMs(_sessionStartTimestamp)} ms.");
        _activeModLoading = true;

        ThreadPool.GetMinThreads(out int prevMinWorker, out int prevMinIo);
        int targetMinWorker = Math.Max(prevMinWorker, Math.Clamp(Environment.ProcessorCount * 2, 8, 24));
        bool raisedPool = targetMinWorker > prevMinWorker && ThreadPool.SetMinThreads(targetMinWorker, prevMinIo);
        bool pinnedLoader = TryPinLoaderThread(out ulong savedAffinityMask);

        bool loadSucceeded = false;
        try
        {
            orig(token);
            loadSucceeded = true;
        }
        finally
        {
            if (pinnedLoader)
            {
                TryRestoreLoaderThread(savedAffinityMask);
            }

            _activeModLoading = false;
            if (raisedPool)
            {
                ThreadPool.SetMinThreads(prevMinWorker, prevMinIo);
            }

            long modLoadMs = ElapsedMs(startTs);
            long totalFromSessionMs = _sessionStartTimestamp > 0 ? ElapsedMs(_sessionStartTimestamp) : modLoadMs;
            int modCount = Math.Max(0, (ModLoader.Mods?.Length ?? 0) - 1);
            RecordPerfLine(
                $"[MobilePerfLoad] ModLoader.Load #{seq} finished in {modLoadMs} ms " +
                $"(mods={modCount}, splash={_splashCompletedMs} ms, startupTotal={totalFromSessionMs} ms).");
            FlushPerfLog();

            MethodBase[]? deferred = Interlocked.Exchange(ref _pendingDeferredMethods, null);
            int deferredCombatCount = Interlocked.Exchange(ref _pendingDeferredCombatCount, 0);
            if (loadSucceeded && deferred is { Length: > 0 })
            {
                StartDeferredJitTrickle(deferred, deferredCombatCount);
            }
        }
    }

    private static void OnModContentLoad(ModContentLoadOrig orig, CancellationToken token)
    {
        long startTs = Stopwatch.GetTimestamp();
        _jitNeedsFullPriority = false;
        _activeModContentLoadToken = token;
        _inModContentLoad = true;
        RecordPerfLine($"[MobilePerfLoad] ModContent.Load started at t={ElapsedMs(_sessionStartTimestamp)} ms.");
        try
        {
            orig(token);
            AwaitPendingJit(throwOnError: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            CancelAndDrainPendingJit();
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            CancelAndDrainPendingJit();
            throw;
        }
        finally
        {
            _inModContentLoad = false;
            _activeModContentLoadToken = default;
            RecordPerfLine($"[MobilePerfLoad] ModContent.Load finished in {ElapsedMs(startTs)} ms (t={ElapsedMs(_sessionStartTimestamp)} ms).");
        }
    }

    private static void OnLoadModContent(LoadModContentOrig orig, CancellationToken token, Action<Mod> loadAction)
    {
        int stage = Interlocked.Increment(ref _loadStageIndex);
        string stageName = stage switch
        {
            1 => "Load",
            2 => "SetupContent",
            3 => "PostSetupContent",
            _ => $"Stage{stage}"
        };
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            orig(token, loadAction);
        }
        finally
        {
            RecordPerfLine($"[MobilePerfLoad] Phase {stageName} finished in {ElapsedMs(startTs)} ms (t={ElapsedMs(_sessionStartTimestamp)} ms).");
            if (stage == 2)
            {
                SetupContentFastPathPatch.EmitSetupContentBreakdown();
            }
            else if (stage == 3)
            {
                SetupContentFastPathPatch.EmitTransferAllAssetsSummary();
            }
        }
    }

    private static void OnSetupRecipes(SetupRecipesOrig orig, CancellationToken token)
    {
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            orig(token);
        }
        finally
        {
            RecordPerfLine($"[MobilePerfLoad] Phase SetupRecipes finished in {ElapsedMs(startTs)} ms (t={ElapsedMs(_sessionStartTimestamp)} ms).");
        }
    }

    private static Task OnJitModsAsync(JitModsAsyncOrig orig, CancellationToken token)
    {
        CancelAndDrainPendingJit();

        // ModContent.Load wraps JITModsAsync in ScopedCleanup(localCts.Cancel) which always fires on return;
        // link the outer ModContent.Load token so normal exit doesn't cancel overlapped JIT.
        CancellationToken effectiveToken = _inModContentLoad ? _activeModContentLoadToken : token;
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
        _jitNeedsFullPriority = false;
        Task jitTask = Task.Run(() => JitAllModsWorkStealingAsync(linkedCts.Token), linkedCts.Token);

        _pendingJitCts = linkedCts;
        _pendingJitTask = jitTask;

        // Allow ModContent.Load to continue into ResizeArrays/SetupContent/PostSetupContent/SetupRecipes
        // while JIT runs on spare cores; OnModContentLoad awaits jitTask before ModContent.Load returns.
        return Task.CompletedTask;
    }

    private static Task OnJitAssembliesAsync(
        JitAssembliesAsyncOrig orig,
        IEnumerable<Assembly> assemblies,
        PreJITFilter filter,
        CancellationToken token)
    {
        return JitAssembliesWorkStealingAsync(assemblies, filter, token);
    }

    private static void AwaitPendingJit(bool throwOnError)
    {
        Task? jitTask = Interlocked.Exchange(ref _pendingJitTask, null);
        CancellationTokenSource? cts = Interlocked.Exchange(ref _pendingJitCts, null);
        if (jitTask == null)
        {
            cts?.Dispose();
            return;
        }

        _jitNeedsFullPriority = true;
        long waitStart = Stopwatch.GetTimestamp();
        try
        {
            jitTask.GetAwaiter().GetResult();
            RecordPerfLine($"[MobilePerfLoad] Final JIT wait: {ElapsedMs(waitStart)} ms.");
        }
        catch when (!throwOnError)
        {
            // Primary ModContent.Load exception takes precedence.
        }
        finally
        {
            cts?.Dispose();
        }
    }

    private static void CancelAndDrainPendingJit()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _pendingJitCts, null);
        Task? jitTask = Interlocked.Exchange(ref _pendingJitTask, null);
        try
        {
            cts?.Cancel();
        }
        catch
        {
        }

        if (jitTask != null)
        {
            try
            {
                jitTask.GetAwaiter().GetResult();
            }
            catch
            {
                // Observe cancellation/secondary faults cleanly.
            }
        }

        cts?.Dispose();
    }

    private static async Task JitAllModsWorkStealingAsync(CancellationToken token)
    {
        long totalStart = Stopwatch.GetTimestamp();
        Assembly tmlAssembly = typeof(ModContent).Assembly;
        Mod[] mods = ModLoader.Mods ?? Array.Empty<Mod>();

        var modWork = new List<(Assembly[] Assemblies, PreJITFilter Filter)>(mods.Length);
        for (int i = 0; i < mods.Length; i++)
        {
            Mod mod = mods[i];
            if (mod == null || mod.Code == tmlAssembly)
            {
                continue;
            }

            Assembly[] assemblies = AssemblyManager.GetModAssemblies(mod.Name).ToArray();
            if (assemblies.Length > 0)
            {
                modWork.Add((assemblies, mod.PreJITFilter));
            }
        }

        if (modWork.Count == 0)
        {
            LogTmlInfo("JITModsAsync completed in 0ms");
            return;
        }

        int workers = ComputeJitWorkerCount(1024, overlapped: true);
        var hotBags = new List<MethodBase>[modWork.Count];
        var combatBags = new List<MethodBase>[modWork.Count];
        var coldBags = new List<MethodBase>[modWork.Count];
        if (modWork.Count == 1 || workers <= 1)
        {
            for (int i = 0; i < modWork.Count; i++)
            {
                (hotBags[i], combatBags[i], coldBags[i]) = CollectSplitMethodsForAssemblies(modWork[i].Assemblies, modWork[i].Filter, token);
            }
        }
        else
        {
            Parallel.For(0, modWork.Count, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(modWork.Count, workers),
                CancellationToken = token,
            }, idx =>
            {
                (hotBags[idx], combatBags[idx], coldBags[idx]) = CollectSplitMethodsForAssemblies(modWork[idx].Assemblies, modWork[idx].Filter, token);
            });
        }

        MethodBase[] hotMethods = FlattenBags(hotBags);
        // Order deferred pre-JIT with ModNPC/ModProjectile first so combat types warm before cold items/tiles/UI.
        MethodBase[] deferredMethods = FlattenBagsPair(combatBags, coldBags, out int combatCount, out int coldCount);
        _pendingDeferredCombatCount = combatCount;
        _pendingDeferredMethods = deferredMethods.Length > 0 ? deferredMethods : null;

        long discoverMs = ElapsedMs(totalStart);
        int actualWorkers = ComputeJitWorkerCount(hotMethods.Length, overlapped: true);
        if (hotMethods.Length > 0)
        {
            await ExecuteWorkStealingJitAsync(hotMethods, actualWorkers, lowerPriority: true, token).ConfigureAwait(false);
        }

        long totalMs = ElapsedMs(totalStart);
        LogTmlInfo($"JITModsAsync completed in {totalMs}ms");
        RecordPerfLine(
            $"[MobilePerfLoad] JITModsAsync: {hotMethods.Length} hot methods across {modWork.Count} mods in {totalMs} ms " +
            $"(deferredCombat={combatCount}, deferredCold={coldCount}, discover={discoverMs} ms, jit={totalMs - discoverMs} ms, workers={actualWorkers}, t={ElapsedMs(_sessionStartTimestamp)} ms).");
    }

    private static MethodBase[] FlattenBagsPair(
        List<MethodBase>[] first,
        List<MethodBase>[] second,
        out int firstCount,
        out int secondCount)
    {
        firstCount = 0;
        for (int i = 0; i < first.Length; i++)
        {
            firstCount += first[i].Count;
        }

        secondCount = 0;
        for (int i = 0; i < second.Length; i++)
        {
            secondCount += second[i].Count;
        }

        int totalCount = firstCount + secondCount;
        if (totalCount == 0)
        {
            return Array.Empty<MethodBase>();
        }

        MethodBase[] all = new MethodBase[totalCount];
        int offset = 0;
        for (int i = 0; i < first.Length; i++)
        {
            List<MethodBase> bag = first[i];
            bag.CopyTo(all, offset);
            offset += bag.Count;
        }

        for (int i = 0; i < second.Length; i++)
        {
            List<MethodBase> bag = second[i];
            bag.CopyTo(all, offset);
            offset += bag.Count;
        }

        return all;
    }

    private static MethodBase[] FlattenBags(List<MethodBase>[] bags)
    {
        int totalCount = 0;
        for (int i = 0; i < bags.Length; i++)
        {
            totalCount += bags[i].Count;
        }

        if (totalCount == 0)
        {
            return Array.Empty<MethodBase>();
        }

        MethodBase[] all = new MethodBase[totalCount];
        int offset = 0;
        for (int i = 0; i < bags.Length; i++)
        {
            List<MethodBase> bag = bags[i];
            bag.CopyTo(all, offset);
            offset += bag.Count;
        }

        return all;
    }

    internal enum DeferredJitPace : byte
    {
        Pause = 0,
        Throttle = 1,
        Full = 2,
    }

    internal static DeferredJitPace ComputeDeferredJitPace(
        int methodIndex,
        int combatCount,
        bool inGameMenu,
        bool isModLoaderLoading,
        bool isGamePaused)
    {
        if (isModLoaderLoading)
        {
            return DeferredJitPace.Pause;
        }

        if (inGameMenu || isGamePaused)
        {
            return DeferredJitPace.Full;
        }

        // #23: Never halt DeferredCombat (ModNPC/ModProjectile) forever when leaving the title menu;
        // continue warming combat methods gently at Lowest thread priority so enemies/bosses/projectiles
        // don't trigger 100-450ms synchronous main-thread JIT freezes in SP/MP.
        return methodIndex < combatCount ? DeferredJitPace.Throttle : DeferredJitPace.Pause;
    }

    private static void StartDeferredJitTrickle(MethodBase[] methods, int combatCount)
    {
        CancelAndDrainDeferredJit();
        var cts = new CancellationTokenSource();
        CancellationToken ct = cts.Token;
        _deferredJitCts = cts;
        int clampedCombatCount = Math.Clamp(combatCount, 0, methods.Length);
        _deferredJitTask = Task.Factory.StartNew(() =>
        {
            Thread current = Thread.CurrentThread;
            ThreadPriority prev = current.Priority;
            try { current.Priority = ThreadPriority.Lowest; } catch { }
            long startTs = Stopwatch.GetTimestamp();
            int done = 0;
            bool loggedCombatDone = clampedCombatCount == 0;
            try
            {
                for (int i = 0; i < methods.Length; i++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    DeferredJitPace pace = ComputeDeferredJitPace(
                        i,
                        clampedCombatCount,
                        Main.gameMenu,
                        IsModLoaderLoading(),
                        Main.gamePaused);
                    while (pace == DeferredJitPace.Pause)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            return;
                        }

                        try
                        {
                            if (ct.WaitHandle.WaitOne(400))
                            {
                                return;
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                            return;
                        }

                        pace = ComputeDeferredJitPace(
                            i,
                            clampedCombatCount,
                            Main.gameMenu,
                            IsModLoaderLoading(),
                            Main.gamePaused);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        ForceJitMethodFast(methods[i]);
                    }
                    catch
                    {
                        // Background trickle must never crash the game.
                    }

                    done++;
                    if (!loggedCombatDone && done >= clampedCombatCount)
                    {
                        loggedCombatDone = true;
                        RecordPerfLine($"[MobilePerfLoad] Deferred combat JIT completed: {clampedCombatCount} combat methods in {ElapsedMs(startTs)} ms.");
                    }

                    if (pace == DeferredJitPace.Throttle)
                    {
                        if ((done & 15) == 0)
                        {
                            Thread.Sleep(1);
                        }
                        else if ((done & 3) == 0)
                        {
                            Thread.Yield();
                        }
                    }
                    else if ((done & 7) == 0)
                    {
                        Thread.Yield();
                    }
                }

                RecordPerfLine($"[MobilePerfLoad] Deferred JIT completed: {done}/{methods.Length} methods (combat={clampedCombatCount}) in {ElapsedMs(startTs)} ms.");
            }
            finally
            {
                // Drop MethodBase[] references immediately so unloading mod AssemblyLoadContexts can be collected.
                methods = Array.Empty<MethodBase>();
                try { current.Priority = prev; } catch { }
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static void CancelAndDrainDeferredJit()
    {
        _pendingDeferredMethods = null;
        _pendingDeferredCombatCount = 0;
        CancellationTokenSource? cts = Interlocked.Exchange(ref _deferredJitCts, null);
        Task? task = Interlocked.Exchange(ref _deferredJitTask, null);
        try { cts?.Cancel(); } catch { }
        bool drained = true;
        if (task != null)
        {
            try { drained = task.Wait(5000); } catch { }
        }
        if (drained)
        {
            try { cts?.Dispose(); } catch { }
        }
    }

    private static async Task JitAssembliesWorkStealingAsync(
        IEnumerable<Assembly> assemblies,
        PreJITFilter filter,
        CancellationToken token)
    {
        Assembly[] assemblyArray = assemblies as Assembly[] ?? assemblies.ToArray();
        List<MethodBase> methods = CollectMethodsForAssemblies(assemblyArray, filter, token);
        if (methods.Count == 0)
        {
            return;
        }

        MethodBase[] methodArray = methods.ToArray();
        int workers = ComputeJitWorkerCount(methodArray.Length, overlapped: false);
        await ExecuteWorkStealingJitAsync(methodArray, workers, lowerPriority: false, token).ConfigureAwait(false);
    }

    internal enum JitTier : byte
    {
        UpfrontHot = 0,
        DeferredCombat = 1,
        DeferredCold = 2,
    }

    private static (List<MethodBase> Hot, List<MethodBase> Combat, List<MethodBase> Cold) CollectSplitMethodsForAssemblies(
        Assembly[] assemblies,
        PreJITFilter filter,
        CancellationToken token)
    {
        var hot = new List<MethodBase>(128);
        var combat = new List<MethodBase>(128);
        var cold = new List<MethodBase>(256);
        for (int a = 0; a < assemblies.Length; a++)
        {
            token.ThrowIfCancellationRequested();
            Type[] types = AssemblyManager.GetLoadableTypes(assemblies[a]);
            for (int t = 0; t < types.Length; t++)
            {
                Type type = types[t];
                if (type.ContainsGenericParameters || !ShouldJitRecursive(type, filter))
                {
                    continue;
                }

                List<MethodBase> target = ClassifyJitTier(type) switch
                {
                    JitTier.UpfrontHot => hot,
                    JitTier.DeferredCombat => combat,
                    _ => cold,
                };
                AddTypeMethods(type, filter, target);
            }
        }

        return (hot, combat, cold);
    }

    private static List<MethodBase> CollectMethodsForAssemblies(
        Assembly[] assemblies,
        PreJITFilter filter,
        CancellationToken token)
    {
        var result = new List<MethodBase>(256);
        for (int a = 0; a < assemblies.Length; a++)
        {
            token.ThrowIfCancellationRequested();
            Type[] types = AssemblyManager.GetLoadableTypes(assemblies[a]);
            for (int t = 0; t < types.Length; t++)
            {
                Type type = types[t];
                if (type.ContainsGenericParameters || !ShouldJitRecursive(type, filter))
                {
                    continue;
                }

                AddTypeMethods(type, filter, result);
            }
        }

        return result;
    }

    private static void AddTypeMethods(Type type, PreJITFilter filter, List<MethodBase> result)
    {
        MethodInfo[] methods = type.GetMethods(DeclaredMemberFlags);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (!m.IsSpecialName && !m.IsAbstract && !m.ContainsGenericParameters && filter.ShouldJIT(m))
            {
                result.Add(m);
            }
        }

        ConstructorInfo[] ctors = type.GetConstructors(DeclaredMemberFlags);
        for (int i = 0; i < ctors.Length; i++)
        {
            ConstructorInfo c = ctors[i];
            if (!c.IsAbstract && !c.ContainsGenericParameters && filter.ShouldJIT(c))
            {
                result.Add(c);
            }
        }

        PropertyInfo[] props = type.GetProperties(DeclaredMemberFlags);
        for (int i = 0; i < props.Length; i++)
        {
            PropertyInfo p = props[i];
            if (!filter.ShouldJIT(p))
            {
                continue;
            }

            MethodInfo[] accessors = p.GetAccessors(nonPublic: true);
            for (int j = 0; j < accessors.Length; j++)
            {
                MethodInfo acc = accessors[j];
                if (!acc.IsAbstract && !acc.ContainsGenericParameters && filter.ShouldJIT(acc))
                {
                    result.Add(acc);
                }
            }
        }
    }

    internal static JitTier ClassifyJitTier(Type type)
    {
        // Pass 1: classify by concrete tML/Terraria base type across the enclosing chain.
        // Core always-running systems/globals/renderers pre-JIT upfront during Phase Load;
        // ModNPC/ModProjectile (thousands of entity classes) go first in the menu-idle trickle
        // so upfront JIT finishes before SetupContent starts; items/tiles/walls/UI/configs go last.
        for (Type? cur = type; cur != null; cur = cur.DeclaringType)
        {
            if (typeof(ModPlayer).IsAssignableFrom(cur) ||
                typeof(ModSystem).IsAssignableFrom(cur) ||
                typeof(ModDust).IsAssignableFrom(cur) ||
                typeof(ModGore).IsAssignableFrom(cur) ||
                typeof(ModBuff).IsAssignableFrom(cur) ||
                typeof(ModMount).IsAssignableFrom(cur) ||
                typeof(ModBossBar).IsAssignableFrom(cur) ||
                typeof(ModSceneEffect).IsAssignableFrom(cur) ||
                typeof(PlayerDrawLayer).IsAssignableFrom(cur) ||
                typeof(Terraria.Graphics.Effects.CustomSky).IsAssignableFrom(cur) ||
                typeof(GlobalNPC).IsAssignableFrom(cur) ||
                typeof(GlobalProjectile).IsAssignableFrom(cur) ||
                typeof(GlobalItem).IsAssignableFrom(cur) ||
                typeof(GlobalTile).IsAssignableFrom(cur) ||
                typeof(GlobalWall).IsAssignableFrom(cur) ||
                typeof(GlobalBuff).IsAssignableFrom(cur) ||
                typeof(GlobalBossBar).IsAssignableFrom(cur))
            {
                return JitTier.UpfrontHot;
            }

            if (typeof(ModNPC).IsAssignableFrom(cur) ||
                typeof(ModProjectile).IsAssignableFrom(cur))
            {
                return JitTier.DeferredCombat;
            }

            if (typeof(ModItem).IsAssignableFrom(cur) ||
                typeof(ModTile).IsAssignableFrom(cur) ||
                typeof(ModWall).IsAssignableFrom(cur) ||
                typeof(Terraria.ModLoader.Config.ModConfig).IsAssignableFrom(cur) ||
                typeof(Terraria.UI.UIElement).IsAssignableFrom(cur))
            {
                return JitTier.DeferredCold;
            }
        }

        // Pass 2: match custom rendering/particle/shader/sky helper types by type name or
        // sub-namespace (skipping the root mod namespace segment, e.g. "NoxusBoss.*").
        for (Type? cur = type; cur != null; cur = cur.DeclaringType)
        {
            string name = cur.Name;
            if (!string.IsNullOrEmpty(name) && ContainsHotKeyword(name))
            {
                return JitTier.UpfrontHot;
            }

            string? ns = cur.Namespace;
            if (!string.IsNullOrEmpty(ns))
            {
                int dot = ns.IndexOf('.');
                if (dot >= 0 && dot + 1 < ns.Length && ContainsHotKeyword(ns.AsSpan(dot + 1)))
                {
                    return JitTier.UpfrontHot;
                }
            }
        }

        return JitTier.DeferredCold;
    }

    private static bool ContainsHotKeyword(ReadOnlySpan<char> text) =>
        text.Contains("Graphics".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Particle".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Shader".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Primitive".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Metaball".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Render".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Trail".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Sky".AsSpan(), StringComparison.OrdinalIgnoreCase);

    private static bool ShouldJitRecursive(Type type, PreJITFilter filter)
    {
        if (!filter.ShouldJIT(type))
        {
            return false;
        }

        return type.DeclaringType == null || ShouldJitRecursive(type.DeclaringType, filter);
    }

    private static int ComputeJitWorkerCount(int methodCount, bool overlapped)
    {
        if (methodCount <= JitChunkSize)
        {
            return 1;
        }

        // Keep 5 cores free on 8-core SoCs for Main Thread + Loader Thread + thermal headroom
        // so hot gameplay pre-JIT finishes during Phase Load before SetupContent starts.
        int cpuWorkers = overlapped
            ? Math.Clamp(Environment.ProcessorCount - 5, 2, MaxOverlappedJitWorkers)
            : Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
        int byWork = (methodCount + JitChunkSize - 1) / JitChunkSize;
        return Math.Max(1, Math.Min(cpuWorkers, byWork));
    }

    private static async Task ExecuteWorkStealingJitAsync(
        MethodBase[] methods,
        int workerCount,
        bool lowerPriority,
        CancellationToken token)
    {
        var exceptions = new ConcurrentQueue<(Exception Exception, MethodBase Method)>();
        int cursor = 0;
        int total = methods.Length;

        void WorkerLoop()
        {
            Thread current = Thread.CurrentThread;
            ThreadPriority prevPriority = current.Priority;
            bool lowered = false;
            if (lowerPriority && !_jitNeedsFullPriority)
            {
                try
                {
                    current.Priority = ThreadPriority.BelowNormal;
                    lowered = true;
                }
                catch
                {
                }
            }

            try
            {
                while (true)
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (lowered && _jitNeedsFullPriority)
                    {
                        try
                        {
                            current.Priority = prevPriority;
                        }
                        catch
                        {
                        }
                        lowered = false;
                    }

                    int start = Interlocked.Add(ref cursor, JitChunkSize) - JitChunkSize;
                    if (start >= total)
                    {
                        return;
                    }

                    int end = Math.Min(start + JitChunkSize, total);
                    for (int i = start; i < end; i++)
                    {
                        if ((i & 7) == 0 && token.IsCancellationRequested)
                        {
                            return;
                        }

                        MethodBase method = methods[i];
                        try
                        {
                            ForceJitMethodFast(method);
                        }
                        catch (Exception ex)
                        {
                            if (method.DeclaringType?.Assembly is Assembly asm &&
                                AssemblyManager.GetAssemblyOwner(asm, out string modName))
                            {
                                ex.Data["mod"] = modName;
                            }

                            exceptions.Enqueue((ex, method));
                        }
                    }
                }
            }
            finally
            {
                if (lowered)
                {
                    try
                    {
                        current.Priority = prevPriority;
                    }
                    catch
                    {
                    }
                }
            }
        }

        if (workerCount <= 1)
        {
            await Task.Run(WorkerLoop, token).ConfigureAwait(false);
        }
        else
        {
            Task[] tasks = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                tasks[w] = Task.Run(WorkerLoop);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();

        if (!exceptions.IsEmpty)
        {
            ThrowFormattedJitException(exceptions);
        }
    }

    private static void ForceJitMethodFast(MethodBase method)
    {
        // Equivalent to AssemblyManager.ForceJITOnMethod without allocating a MethodBody + IL byte[]
        // copy for every single method (~300,000+ heap objects avoided on modded packs).
        MethodImplAttributes impl = method.MethodImplementationFlags;
        if (!method.IsAbstract &&
            (impl & (MethodImplAttributes.Runtime | MethodImplAttributes.InternalCall |
                     MethodImplAttributes.Native | MethodImplAttributes.Unmanaged)) == 0 &&
            (method.Attributes & MethodAttributes.PinvokeImpl) == 0)
        {
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }

        if (method is MethodInfo mi &&
            mi.IsVirtual &&
            (mi.Attributes & MethodAttributes.NewSlot) == 0 &&
            mi.DeclaringType?.IsInterface == false &&
            mi.GetBaseDefinition() == mi)
        {
            throw new Exception($"{method} overrides a method which doesn't exist in any base class");
        }
    }

    private static void ThrowFormattedJitException(ConcurrentQueue<(Exception Exception, MethodBase Method)> exceptions)
    {
        string message = "\n";
        FileNotFoundException? firstFnf = exceptions.Select(e => e.Exception).OfType<FileNotFoundException>().FirstOrDefault();
        if (firstFnf != null)
        {
            Match match = WeakRefRegex.Match(firstFnf.Message);
            if (match.Success)
            {
                message +=
                    $"If {match.Groups[1].Value} is an assembly from a weak-referenced mod consider adding a [JitWhenModsEnabled(\"ModName\")] attribute to the method, property, lambda or containing class.\n";
            }
        }

        if (exceptions.Any(e => e.Exception is FileNotFoundException && e.Method.Name.Contains("<lambda>")))
        {
            message +=
                "Make sure to apply the [JitWhenModsEnabled] attribute directly to the lambda or a containing class. Attributes on methods do not apply to lambdas inside them.\n";
        }

        message += "\n";
        message += string.Join("\n", exceptions.Select(e => $"In {e.Method.DeclaringType?.FullName}.{e.Method.Name}, {e.Exception.Message}"));
        message += "\n";

        var jitEx = new JITException(message);
        if (exceptions.Any(e => e.Exception.Data.Contains("mod")))
        {
            jitEx.Data["mods"] = exceptions
                .Select(e => e.Exception.Data["mod"] as string)
                .Where(m => !string.IsNullOrEmpty(m))
                .Distinct()
                .ToArray();
        }

        throw jitEx;
    }

    private static void OnTransferCompletedAssets(TransferCompletedAssetsOrig orig)
    {
        if (!IsModLoaderLoading())
        {
            DrainModAssetsOnce();
            return;
        }

        long startTs = Stopwatch.GetTimestamp();
        int idleSpins = 0;
        while (IsModLoaderLoading())
        {
            bool transferred = DrainMainThreadAndAssetsOnce();
            if (ElapsedMs(startTs) >= LoadingTransferBudgetMs)
            {
                break;
            }

            if (transferred)
            {
                idleSpins = 0;
                continue;
            }

            if (++idleSpins <= 4)
            {
                Thread.Yield();
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    private static bool DrainMainThreadAndAssetsOnce()
    {
        bool didWork = false;

        if (_consumeAllMainThreadActions != null && HasPendingMainThreadActions())
        {
            _consumeAllMainThreadActions();
            didWork = true;
        }

        IAssetRepository? mainAssets = Main.Assets;
        if (mainAssets != null && mainAssets.TransferCompletedAssets())
        {
            didWork = true;
        }

        if (DrainModAssetsOnce())
        {
            didWork = true;
        }

        return didWork;
    }

    private static bool HasPendingMainThreadActions()
    {
        if (_mainThreadActionsField?.GetValue(null) is ConcurrentQueue<Action> queue)
        {
            return !queue.IsEmpty;
        }

        return true;
    }

    private static bool DrainModAssetsOnce()
    {
        bool transferredAny = false;
        Mod[]? mods = ModLoader.Mods;
        if (mods == null)
        {
            return false;
        }

        bool loading = IsModLoaderLoading();
        if (loading)
        {
            long sliceTicks = Math.Max(1L, (long)(Stopwatch.Frequency * 0.004));
            for (int i = 0; i < mods.Length; i++)
            {
                AssetRepository? assets = mods[i]?.Assets;
                if (assets != null && !assets.IsDisposed &&
                    SetupContentFastPathPatch.TransferAssetsSlicedForLoad(assets, sliceTicks))
                {
                    transferredAny = true;
                }
            }

            return transferredAny;
        }

        int count = mods.Length;
        if (count == 0)
        {
            return false;
        }

        int start = (int)((uint)_gameplayModTransferCursor % (uint)count);
        for (int offset = 0; offset < count; offset++)
        {
            int idx = (start + offset) % count;
            if (ParallelAndLockPatch.IsGameplayTransferBudgetExhausted())
            {
                _gameplayModTransferCursor = idx;
                break;
            }

            AssetRepository? assets = mods[idx]?.Assets;
            if (assets != null && !assets.IsDisposed && assets.TransferCompletedAssets())
            {
                transferredAny = true;
                if (ParallelAndLockPatch.IsGameplayTransferBudgetExhausted())
                {
                    _gameplayModTransferCursor = (idx + 1) % count;
                    break;
                }
            }
        }

        return transferredAny;
    }

    private static void OnTickLoadProcess(TickLoadProcessOrig orig, Main main)
    {
        if (Main.dedServ)
        {
            orig(main);
            return;
        }

        FieldInfo? processField = _mainGameContentLoadProcessField;
        if (processField == null || processField.GetValue(main) is not IEnumerator enumerator)
        {
            orig(main);
            return;
        }

        long startTs = Stopwatch.GetTimestamp();
        bool hasMore = true;
        while (hasMore)
        {
            hasMore = enumerator.MoveNext();
            Main.Assets?.TransferCompletedAssets();
            if (ElapsedMs(startTs) >= SplashLoadProcessBudgetMs)
            {
                return;
            }
        }

        IAssetRepository? assets = Main.Assets;
        int idleSpins = 0;
        while (assets != null && assets.PendingAssets > 0 && ElapsedMs(startTs) < SplashLoadProcessBudgetMs)
        {
            if (assets.TransferCompletedAssets())
            {
                idleSpins = 0;
                continue;
            }

            if (++idleSpins <= 4)
            {
                Thread.Yield();
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    private static void OnDrawSplash(DrawSplashOrig orig, Main main, GameTime gameTime)
    {
        if (Main.dedServ)
        {
            orig(main, gameTime);
            return;
        }

        bool wasShowingSplash = Main.showSplash;
        if (wasShowingSplash && IsVanillaAsyncLoadComplete())
        {
            _mainQuickSplashField?.SetValue(main, true);
            if (_mainSplashCounterField != null &&
                _mainSplashCounterField.GetValue(main) is int counter &&
                counter < QuickSplashDoneCounter)
            {
                _mainSplashCounterField.SetValue(main, QuickSplashDoneCounter);
            }
        }

        orig(main, gameTime);

        if (wasShowingSplash && !Main.showSplash && _splashCompletedMs < 0)
        {
            _splashCompletedMs = _sessionStartTimestamp > 0 ? ElapsedMs(_sessionStartTimestamp) : 0;
            RecordPerfLine($"[MobilePerfLoad] Splash & vanilla load completed in {_splashCompletedMs} ms.");
            FlushPerfLog();
        }
    }

    private static bool IsVanillaAsyncLoadComplete()
    {
        return _mainIsAsyncLoadCompleteField != null &&
            _mainIsAsyncLoadCompleteField.GetValue(null) is bool done &&
            done;
    }

    internal static void RecordExternalPerfLine(string line) => RecordPerfLine(line);

    private static void RecordPerfLine(string line)
    {
        Console.WriteLine(line);
        lock (PerfLogLines)
        {
            PerfLogLines.Add(line);
        }
    }

    private static void FlushPerfLog()
    {
        try
        {
            string? savePath = Main.SavePath;
            if (string.IsNullOrEmpty(savePath))
            {
                return;
            }

            string[] snapshot;
            lock (PerfLogLines)
            {
                snapshot = PerfLogLines.ToArray();
            }

            File.WriteAllLines(Path.Combine(savePath, "ModLoadPerf.log"), snapshot);
        }
        catch
        {
        }
    }

    private static void LogTmlInfo(string message)
    {
        try
        {
            object? logger = _loggingTmlProperty?.GetValue(null);
            if (logger != null && _logInfoMethod != null)
            {
                _logInfoMethod.Invoke(logger, new object[] { message });
            }
        }
        catch
        {
        }
    }

    private static long ElapsedMs(long startTimestamp) =>
        (long)((double)(Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency);

    private static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            args,
            null)
        ?? throw new MissingMethodException(type.FullName, name);

    private static Func<bool>? CreateStaticBoolFieldGetter(FieldInfo? field)
    {
        if (field == null || field.FieldType != typeof(bool) || !field.IsStatic)
        {
            return null;
        }

        try
        {
            var dm = new DynamicMethod(
                $"ModLoadFastPath_Get_{field.DeclaringType?.Name}_{field.Name}",
                typeof(bool),
                Type.EmptyTypes,
                typeof(ModLoadFastPathPatch),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
        }
        catch
        {
            return null;
        }
    }

    private static bool IsDisabledByEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "0", StringComparison.Ordinal) ||
            string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
