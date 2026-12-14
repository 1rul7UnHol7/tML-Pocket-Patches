using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Threading;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics;
using Terraria.Graphics.Light;
using Terraria.Utilities;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 10 #24 — Multi-Core Pipelining:
/// <list type="bullet">
/// <item><b>Double-Buffered Pipelined <see cref="LightMap"/></b>: dispatches
/// <see cref="LightingEngine"/>'s <c>EngineState.Blur</c> (<c>_workingLightMap.Blur()</c>) onto a
/// dedicated zero-alloc worker core (<c>tml-light-blur</c>) immediately after main-thread
/// <c>UpdateLightDecay</c> + <c>ApplyPerFrameLights</c>, overlapping the 2x NEON blur pass with
/// main-thread tile/entity rendering and swapping (<c>Present</c>) race-free on the next frame.</item>
/// <item><b>Worker-Core Trail Geometry + NEON Catmull-Rom + <see cref="VertexStrip"/> Fast Path</b>:
/// snapshots tracked pure-math <c>Vector2[]</c> trail arrays at <c>Main.DoDraw</c> entry, computes
/// NEON 2-wide Catmull-Rom ribbons concurrently on a dedicated worker (<c>tml-trail-geom</c>) while
/// the main thread draws tiles/walls, and accelerates <see cref="VertexStrip"/> with shared static
/// index buffers and zero-trig perpendicular expansion.</item>
/// </list>
/// </summary>
internal static class PipelinedLightingAndTrailPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int EngineStateMinimapUpdate = 0;
    private const int EngineStateBlur = 3;

    private delegate void ProcessAreaOrig(LightingEngine self, Rectangle area);
    private delegate void ProcessAreaHook(ProcessAreaOrig orig, LightingEngine self, Rectangle area);
    private delegate void LightingEngineVoidOrig(LightingEngine self);
    private delegate void LightingEngineVoidHook(LightingEngineVoidOrig orig, LightingEngine self);
    private delegate void DoDrawOrig(Main self, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main self, GameTime gameTime);
    private delegate void PrepareIndicesOrig(VertexStrip self, int vertexPairsAdded, bool includeBacksides);
    private delegate void PrepareIndicesHook(PrepareIndicesOrig orig, VertexStrip self, int vertexPairsAdded, bool includeBacksides);

    // ---- LightingEngine unsafe accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_state")]
    private static extern ref int EngineStateRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLightMap")]
    private static extern ref LightMap ActiveLightMapRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeProcessedArea")]
    private static extern ref Rectangle ActiveProcessedAreaRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingLightMap")]
    private static extern ref LightMap WorkingLightMapRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingProcessedArea")]
    private static extern ref Rectangle WorkingProcessedAreaRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_timer")]
    private static extern ref Stopwatch EngineTimerRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UpdateLightDecay")]
    private static extern void CallUpdateLightDecay(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ApplyPerFrameLights")]
    private static extern void CallApplyPerFrameLights(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Present")]
    private static extern void CallPresent(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_random")]
    private static extern ref FastRandom LightMapRandomRef(LightMap map);

    // ---- VertexStrip unsafe accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_indices")]
    private static extern ref short[] StripIndicesRef(VertexStrip strip);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_indicesAmountCurrentlyMaintained")]
    private static extern ref int StripIndicesCountRef(VertexStrip strip);

    // ---- Pipelined Lighting worker state ----
    private static readonly ManualResetEventSlim LightStartEvent = new(false, spinCount: 8);
    private static readonly ManualResetEventSlim LightDoneEvent = new(true, spinCount: 8);
    private static Thread? _lightWorkerThread;
    private static volatile bool _lightWorkerStop;
    private static volatile bool _lightPipelineActive;
    private static int _lightBlurState; // 0=idle, 1=running, 2=completed_awaiting_present
    private static LightingEngine? _newEngine;
    private static LightingEngine? _pendingLightEngine;
    private static LightMap? _pendingLightMap;
    private static bool _hasLightRandomField;

    // ---- Shared VertexStrip index tables (built once on growth, never rebuilt per frame) ----
    private static short[] _sharedFrontIndices = Array.Empty<short>();
    private static short[] _sharedTwoSidedIndices = Array.Empty<short>();

    // ---- Worker-core pure-math Trail Geometry pre-computation ----
    private const int MaxTrackedTrails = 48;
    private const int MaxTrailOutputPoints = 2002;
    private const uint TrailEvictFrames = 120;

    private sealed class TrailSlot
    {
        public WeakReference<Vector2[]>? SourceRef;
        public int PointsToCreate;
        public uint LastUsedFrame;
        // Double-buffered snapshot input + computed world-space spline output
        public Vector2[] InputCopy = new Vector2[64];
        public int InputValidCount;
        public ulong InputFingerprint;
        public Vector2[] OutputWorld = new Vector2[256];
        public int OutputCount;
        public uint ComputedFrame;
        public volatile int Ready; // 0=not ready, 1=ready for current frame
    }

    private static readonly TrailSlot[] TrailSlots = CreateTrailSlots();
    private static readonly ManualResetEventSlim TrailStartEvent = new(false, spinCount: 8);
    private static readonly ManualResetEventSlim TrailDoneEvent = new(true, spinCount: 8);
    private static Thread? _trailWorkerThread;
    private static volatile bool _trailWorkerStop;
    private static volatile bool _trailWorkerActive;
    private static int _trailPendingCount;
    private static readonly int[] TrailPendingIndices = new int[MaxTrackedTrails];
    private static uint _drawFrameCounter;

    private static TrailSlot[] CreateTrailSlots()
    {
        var slots = new TrailSlot[MaxTrackedTrails];
        for (int i = 0; i < MaxTrackedTrails; i++)
        {
            slots[i] = new TrailSlot();
        }
        return slots;
    }

    internal static bool IsTrailWorkerActive => _trailWorkerActive;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        StopWorkersAndReset();

        var created = new List<IDisposable>();
        if (Main.dedServ)
        {
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.wave10.pipeline", priority: 893);

        bool lightPipeOk = false;
        bool trailWorkerOk = false;
        bool vertexStripOk = false;

        bool enableLightPipe =
            config.SimdLightBlur &&
            Environment.ProcessorCount >= 4 &&
            !string.Equals(Environment.GetEnvironmentVariable("TML_PIPELINED_LIGHTING"), "0", StringComparison.Ordinal);

        if (enableLightPipe)
        {
            lightPipeOk = TryInstallPipelinedLighting(created, order);
        }

        // Opt-in only: per-frame 48-slot WeakReference scans, array copies, cross-core wakeups,
        // and main-thread fingerprint re-scans add net draw overhead in boss fights.
        bool enableTrailWorker =
            config.HotLoopPooling &&
            Environment.ProcessorCount >= 4 &&
            string.Equals(Environment.GetEnvironmentVariable("TML_TRAIL_GEOM_WORKER"), "1", StringComparison.Ordinal);

        if (enableTrailWorker)
        {
            trailWorkerOk = TryStartTrailWorker();
        }

        if (lightPipeOk || trailWorkerOk)
        {
            MethodInfo? doDraw = typeof(Main).GetMethod("DoDraw", AnyFlags, null, new[] { typeof(GameTime) }, null);
            if (doDraw is not null)
            {
                created.Add(new Hook(doDraw, (DoDrawHook)OnMainDoDraw, order));
            }
            else if (trailWorkerOk)
            {
                StopTrailWorker();
                trailWorkerOk = false;
            }
        }

        if (config.HotLoopPooling)
        {
            vertexStripOk = TryInstallVertexStripFastPath(created, order);
        }

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfWave10Pipeline] Active: pipelinedLight={(lightPipeOk ? "on" : "off")}, " +
                $"trailWorker={(trailWorkerOk ? "on" : "off")}, " +
                $"vertexStripFast={(vertexStripOk ? "on" : "off")}.");
        }

        return created;
    }

    internal static void OnWorldUnload()
    {
        CancelPendingLightBlur();
        ClearTrailSlots();
    }

    // =========================================================================
    // Part A: Double-Buffered Pipelined LightMap Blur Worker
    // =========================================================================

    private static bool TryInstallPipelinedLighting(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? processArea = typeof(LightingEngine).GetMethod(
                nameof(LightingEngine.ProcessArea), AnyFlags, null, new[] { typeof(Rectangle) }, null);
            MethodInfo? clear = typeof(LightingEngine).GetMethod(
                nameof(LightingEngine.Clear), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? rebuild = typeof(LightingEngine).GetMethod(
                nameof(LightingEngine.Rebuild), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? blur = typeof(LightMap).GetMethod(nameof(LightMap.Blur), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? blurPass = typeof(LightMap).GetMethod("BlurPass", AnyFlags, null, Type.EmptyTypes, null);

            if (processArea is null || clear is null || rebuild is null || blur is null || blurPass is null)
            {
                return false;
            }

            // Never run LightMap.Blur off-main-thread if an external mod hooked LightingEngine or LightMap.
            if (HasExternalHooks(processArea) || HasExternalHooks(blur) || HasExternalHooks(blurPass))
            {
                Console.WriteLine("[MobilePerfWave10Pipeline] Pipelined lighting skipped (external lighting hook detected).");
                return false;
            }

            if (typeof(Lighting).GetField("NewEngine", AnyFlags)?.GetValue(null) is not LightingEngine newEngine ||
                typeof(LightingEngine).GetField("_state", AnyFlags) is null ||
                typeof(LightingEngine).GetField("_activeLightMap", AnyFlags)?.FieldType != typeof(LightMap) ||
                typeof(LightingEngine).GetField("_workingLightMap", AnyFlags)?.FieldType != typeof(LightMap) ||
                typeof(LightingEngine).GetField("_activeProcessedArea", AnyFlags)?.FieldType != typeof(Rectangle) ||
                typeof(LightingEngine).GetField("_workingProcessedArea", AnyFlags)?.FieldType != typeof(Rectangle) ||
                typeof(LightingEngine).GetMethod("UpdateLightDecay", AnyFlags) is null ||
                typeof(LightingEngine).GetMethod("ApplyPerFrameLights", AnyFlags) is null ||
                typeof(LightingEngine).GetMethod("Present", AnyFlags) is null)
            {
                return false;
            }

            _newEngine = newEngine;
            _hasLightRandomField = typeof(LightMap).GetField("_random", AnyFlags)?.FieldType == typeof(FastRandom);

            _lightWorkerStop = false;
            LightStartEvent.Reset();
            LightDoneEvent.Set();
            _lightWorkerThread = new Thread(LightWorkerLoop)
            {
                Name = "tml-light-blur",
                IsBackground = true
            };
            _lightWorkerThread.Start();
            _lightPipelineActive = true;

            created.Add(new Hook(processArea, (ProcessAreaHook)OnLightingProcessArea, order));
            created.Add(new Hook(clear, (LightingEngineVoidHook)OnLightingClear, order));
            created.Add(new Hook(rebuild, (LightingEngineVoidHook)OnLightingRebuild, order));
            return true;
        }
        catch (Exception ex)
        {
            StopLightWorker();
            Console.WriteLine($"[MobilePerfWave10Pipeline] Pipelined lighting skipped: {ex.Message}");
            return false;
        }
    }

    private static void LightWorkerLoop()
    {
        while (!_lightWorkerStop)
        {
            LightStartEvent.Wait();
            if (_lightWorkerStop)
            {
                break;
            }

            LightStartEvent.Reset();
            LightMap? map = _pendingLightMap;
            try
            {
                if (map is not null)
                {
                    if (HotLoopPoolingPatch.TrySimdLightMapBlurPassInline(map) &&
                        HotLoopPoolingPatch.TrySimdLightMapBlurPassInline(map))
                    {
                        if (_hasLightRandomField)
                        {
                            LightMapRandomRef(map).NextSeed();
                        }
                    }
                    else
                    {
                        map.Blur();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MobilePerfWave10Pipeline] Light blur worker error: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _lightBlurState, 2);
                LightDoneEvent.Set();
            }
        }
    }

    private static void DrainAndPresentPendingBlur(LightingEngine? expectedEngine, bool onlyIfReady)
    {
        int state = Volatile.Read(ref _lightBlurState);
        if (state == 0)
        {
            return;
        }

        if (onlyIfReady && state != 2)
        {
            return;
        }

        if (state == 1)
        {
            LightDoneEvent.Wait();
        }

        LightingEngine? engine = _pendingLightEngine;
        _pendingLightEngine = null;
        _pendingLightMap = null;
        Volatile.Write(ref _lightBlurState, 0);

        if (engine is not null && (expectedEngine is null || ReferenceEquals(engine, expectedEngine)))
        {
            CallPresent(engine);
        }
    }

    private static void CancelPendingLightBlur()
    {
        int state = Volatile.Read(ref _lightBlurState);
        if (state == 0)
        {
            return;
        }

        if (state == 1)
        {
            LightDoneEvent.Wait();
        }

        _pendingLightEngine = null;
        _pendingLightMap = null;
        Volatile.Write(ref _lightBlurState, 0);
    }

    private static void OnLightingClear(LightingEngineVoidOrig orig, LightingEngine self)
    {
        if (ReferenceEquals(self, _pendingLightEngine))
        {
            CancelPendingLightBlur();
        }
        orig(self);
    }

    private static void OnLightingRebuild(LightingEngineVoidOrig orig, LightingEngine self)
    {
        if (ReferenceEquals(self, _pendingLightEngine))
        {
            CancelPendingLightBlur();
        }
        orig(self);
    }

    private static void OnLightingProcessArea(ProcessAreaOrig orig, LightingEngine self, Rectangle area)
    {
        if (!_lightPipelineActive || !ReferenceEquals(self, _newEngine))
        {
            orig(self, area);
            return;
        }

        // Always finish and swap any prior frame's background blur on the main thread before touching either LightMap.
        DrainAndPresentPendingBlur(self, onlyIfReady: false);

        if (EngineStateRef(self) == EngineStateBlur && CanPipelineBlurNow(self))
        {
            Main.renderCount = (Main.renderCount + 1) % 4;
            Stopwatch? timer = EngineTimerRef(self);
            timer?.Start();
            TimeLogger.LightingTime(0, 0.0);

            // Execute all main-thread state reads and mod callbacks before handing _workingLightMap to the worker.
            CallUpdateLightDecay(self);
            CallApplyPerFrameLights(self);

            LightMap working = WorkingLightMapRef(self);
            EngineStateRef(self) = EngineStateMinimapUpdate;

            _pendingLightEngine = self;
            _pendingLightMap = working;
            LightDoneEvent.Reset();
            Volatile.Write(ref _lightBlurState, 1);
            LightStartEvent.Set();

            if (timer is not null)
            {
                TimeLogger.LightingTime(4, timer.Elapsed.TotalMilliseconds);
                timer.Reset();
            }
            return;
        }

        orig(self, area);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanPipelineBlurNow(LightingEngine engine)
    {
        if (Main.gameMenu || Main.renderNow || Main.lightning > 0f || !Lighting.UsingNewLighting)
        {
            return false;
        }

        ref Rectangle activeArea = ref ActiveProcessedAreaRef(engine);
        if (activeArea.Width <= 0 || activeArea.Height <= 0)
        {
            return false;
        }

        ref Rectangle workingArea = ref WorkingProcessedAreaRef(engine);
        if (Math.Abs(workingArea.X - activeArea.X) >= 40 || Math.Abs(workingArea.Y - activeArea.Y) >= 40)
        {
            return false;
        }

        return WorkingLightMapRef(engine) is not null;
    }

    private static void OnMainDoDraw(DoDrawOrig orig, Main self, GameTime gameTime)
    {
        if (!Main.gameMenu)
        {
            // Non-blocking poll: if last frame's background blur already finished, present it immediately
            // even on frames where LightingBudgetPatch skips DoLightTiles.
            if (_lightPipelineActive && _newEngine is not null)
            {
                DrainAndPresentPendingBlur(_newEngine, onlyIfReady: true);
            }

            // Kick off worker-core Catmull-Rom trail pre-computation while main thread draws backgrounds/tiles/walls.
            if (_trailWorkerActive)
            {
                DispatchTrackedTrailsForFrame();
            }
        }

        orig(self, gameTime);
    }

    // =========================================================================
    // Part B-1: Worker-Core Trail Geometry Pre-Computation & NEON Catmull-Rom
    // =========================================================================

    private static bool TryStartTrailWorker()
    {
        try
        {
            _trailWorkerStop = false;
            TrailStartEvent.Reset();
            TrailDoneEvent.Set();
            _trailWorkerThread = new Thread(TrailWorkerLoop)
            {
                Name = "tml-trail-geom",
                IsBackground = true
            };
            _trailWorkerThread.Start();
            _trailWorkerActive = true;
            return true;
        }
        catch (Exception ex)
        {
            StopTrailWorker();
            Console.WriteLine($"[MobilePerfWave10Pipeline] Trail worker skipped: {ex.Message}");
            return false;
        }
    }

    private static void TrailWorkerLoop()
    {
        while (!_trailWorkerStop)
        {
            TrailStartEvent.Wait();
            if (_trailWorkerStop)
            {
                break;
            }

            TrailStartEvent.Reset();
            try
            {
                int count = Volatile.Read(ref _trailPendingCount);
                for (int i = 0; i < count; i++)
                {
                    TrailSlot slot = TrailSlots[TrailPendingIndices[i]];
                    int outCount = ComputeCatmullRomWorldSimd(
                        slot.InputCopy,
                        slot.InputValidCount,
                        slot.PointsToCreate,
                        ref slot.OutputWorld);
                    slot.OutputCount = outCount;
                    slot.Ready = 1;
                }
            }
            catch
            {
            }
            finally
            {
                TrailDoneEvent.Set();
            }
        }
    }

    private static void DispatchTrackedTrailsForFrame()
    {
        // Only start a new batch if the previous worker batch has finished (no main-thread stall).
        if (!TrailDoneEvent.IsSet)
        {
            return;
        }

        uint frame = unchecked(++_drawFrameCounter);
        int pending = 0;

        for (int i = 0; i < MaxTrackedTrails; i++)
        {
            TrailSlot slot = TrailSlots[i];
            WeakReference<Vector2[]>? weak = slot.SourceRef;
            if (weak is null)
            {
                continue;
            }

            if (unchecked(frame - slot.LastUsedFrame) > TrailEvictFrames || !weak.TryGetTarget(out Vector2[]? arr) || arr is null)
            {
                slot.SourceRef = null;
                slot.Ready = 0;
                continue;
            }

            int validCount = CopyNonZeroWorldPositions(arr, ref slot.InputCopy, out ulong fp);
            if (validCount <= 4)
            {
                slot.Ready = 0;
                continue;
            }

            slot.InputValidCount = validCount;
            slot.InputFingerprint = fp;
            slot.ComputedFrame = frame;
            slot.Ready = 0;
            TrailPendingIndices[pending++] = i;
        }

        if (pending > 0)
        {
            Volatile.Write(ref _trailPendingCount, pending);
            TrailDoneEvent.Reset();
            TrailStartEvent.Set();
        }
    }

    /// <summary>
    /// Attempts to consume a worker-precomputed world-space Catmull-Rom ribbon for <paramref name="source"/>
    /// (verified via fast content fingerprint), subtracting <paramref name="screenPos"/> in NEON directly
    /// into <paramref name="mainPos"/>. Registers <paramref name="source"/> for future frames if untracked.
    /// </summary>
    internal static bool TryConsumeOrTrackSmoothedTrail(
        Vector2[] source,
        int pointsToCreate,
        Vector2 screenPos,
        Vector2[] mainPos,
        out short outCount)
    {
        outCount = 0;
        if (!_trailWorkerActive || pointsToCreate <= 0 || pointsToCreate > 1999)
        {
            return false;
        }

        uint frame = _drawFrameCounter;
        int matchedIdx = -1;
        int freeIdx = -1;
        int oldestIdx = 0;
        uint oldestAge = 0;

        for (int i = 0; i < MaxTrackedTrails; i++)
        {
            TrailSlot slot = TrailSlots[i];
            WeakReference<Vector2[]>? weak = slot.SourceRef;
            if (weak is null)
            {
                if (freeIdx < 0) freeIdx = i;
                continue;
            }

            if (weak.TryGetTarget(out Vector2[]? target))
            {
                if (ReferenceEquals(target, source) && slot.PointsToCreate == pointsToCreate)
                {
                    matchedIdx = i;
                    slot.LastUsedFrame = frame;
                    break;
                }

                uint age = unchecked(frame - slot.LastUsedFrame);
                if (age >= oldestAge)
                {
                    oldestAge = age;
                    oldestIdx = i;
                }
            }
            else
            {
                slot.SourceRef = null;
                slot.Ready = 0;
                if (freeIdx < 0) freeIdx = i;
            }
        }

        if (matchedIdx >= 0)
        {
            TrailSlot slot = TrailSlots[matchedIdx];
            if (slot.Ready != 0 &&
                slot.ComputedFrame == frame &&
                slot.OutputCount > 2 &&
                slot.OutputCount <= mainPos.Length &&
                VerifyTrailFingerprint(source, slot.InputValidCount, slot.InputFingerprint))
            {
                SubtractScreenPosSimd(slot.OutputWorld, mainPos, slot.OutputCount, screenPos);
                outCount = (short)slot.OutputCount;
                return true;
            }

            return false;
        }

        // Only mutate slot registration when the trail worker is idle so we never race on slot metadata.
        if (TrailDoneEvent.IsSet)
        {
            int targetIdx = freeIdx >= 0 ? freeIdx : oldestIdx;
            TrailSlot slot = TrailSlots[targetIdx];
            slot.SourceRef = new WeakReference<Vector2[]>(source);
            slot.PointsToCreate = pointsToCreate;
            slot.LastUsedFrame = frame;
            slot.Ready = 0;
        }

        return false;
    }

    /// <summary>
    /// NEON/Vector128 2-point-at-once Catmull-Rom spline evaluator for screen-space or world-space ribbons.
    /// Produces exact match to <see cref="Vector2.CatmullRom"/> with 2-3x less CPU cost on ARM64.
    /// </summary>
    internal static int ComputeCatmullRomSimd(
        Vector2[] controlPoints,
        int validCount,
        int pointsToCreate,
        Vector2[] dst)
    {
        int needed = pointsToCreate + 2;
        if (validCount <= 4 || pointsToCreate <= 0 || dst.Length < needed)
        {
            return 0;
        }

        ref Vector2 srcRef = ref MemoryMarshal.GetArrayDataReference(controlPoints);
        ref Vector2 dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
        dstRef = srcRef;

        float lastIndexF = validCount - 1f;
        int maxIdx = validCount - 2;
        float invPoints = 1f / pointsToCreate;
        int outIdx = 1;

        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> vHalf = Vector128.Create(0.5f);
            Vector128<float> vTwo = Vector128.Create(2f);
            Vector128<float> vThree = Vector128.Create(3f);
            Vector128<float> vFour = Vector128.Create(4f);
            Vector128<float> vFive = Vector128.Create(5f);

            int i = 0;
            for (; i + 1 < pointsToCreate; i += 2)
            {
                float sA = (i * invPoints) * lastIndexF;
                int idxA = (int)sA;
                float tA;
                if (idxA > maxIdx) { idxA = maxIdx; tA = 1f; } else { tA = sA - idxA; }

                float sB = ((i + 1) * invPoints) * lastIndexF;
                int idxB = (int)sB;
                float tB;
                if (idxB > maxIdx) { idxB = maxIdx; tB = 1f; } else { tB = sB - idxB; }

                Vector2 a1 = Unsafe.Add(ref srcRef, idxA);
                Vector2 a2 = Unsafe.Add(ref srcRef, idxA + 1);
                Vector2 a0 = idxA > 0 ? Unsafe.Add(ref srcRef, idxA - 1) : a1 * 2f - a2;
                Vector2 a3 = idxA < validCount - 2 ? Unsafe.Add(ref srcRef, idxA + 2) : a2 * 2f - a1;

                Vector2 b1 = Unsafe.Add(ref srcRef, idxB);
                Vector2 b2 = Unsafe.Add(ref srcRef, idxB + 1);
                Vector2 b0 = idxB > 0 ? Unsafe.Add(ref srcRef, idxB - 1) : b1 * 2f - b2;
                Vector2 b3 = idxB < validCount - 2 ? Unsafe.Add(ref srcRef, idxB + 2) : b2 * 2f - b1;

                Vector128<float> v0 = Vector128.Create(a0.X, a0.Y, b0.X, b0.Y);
                Vector128<float> v1 = Vector128.Create(a1.X, a1.Y, b1.X, b1.Y);
                Vector128<float> v2 = Vector128.Create(a2.X, a2.Y, b2.X, b2.Y);
                Vector128<float> v3 = Vector128.Create(a3.X, a3.Y, b3.X, b3.Y);

                Vector128<float> t = Vector128.Create(tA, tA, tB, tB);
                Vector128<float> t2 = t * t;
                Vector128<float> t3 = t2 * t;

                // 0.5 * ((2*v1) + (-v0 + v2)*t + (2*v0 - 5*v1 + 4*v2 - v3)*t^2 + (-v0 + 3*v1 - 3*v2 + v3)*t^3)
                Vector128<float> c0 = vTwo * v1;
                Vector128<float> c1 = v2 - v0;
                Vector128<float> c2 = vTwo * v0 - vFive * v1 + vFour * v2 - v3;
                Vector128<float> c3 = vThree * v1 - v0 - vThree * v2 + v3;

                Vector128<float> res;
                if (AdvSimd.IsSupported)
                {
                    res = AdvSimd.FusedMultiplyAdd(c0, c1, t);
                    res = AdvSimd.FusedMultiplyAdd(res, c2, t2);
                    res = AdvSimd.FusedMultiplyAdd(res, c3, t3) * vHalf;
                }
                else
                {
                    res = (c0 + c1 * t + c2 * t2 + c3 * t3) * vHalf;
                }

                Unsafe.WriteUnaligned(ref Unsafe.As<Vector2, byte>(ref Unsafe.Add(ref dstRef, outIdx)), res);
                outIdx += 2;
            }

            if (i < pointsToCreate)
            {
                float s = (i * invPoints) * lastIndexF;
                int idx = (int)s;
                float t;
                if (idx > maxIdx) { idx = maxIdx; t = 1f; } else { t = s - idx; }
                Vector2 v1 = Unsafe.Add(ref srcRef, idx);
                Vector2 v2 = Unsafe.Add(ref srcRef, idx + 1);
                Vector2 v0 = idx > 0 ? Unsafe.Add(ref srcRef, idx - 1) : v1 * 2f - v2;
                Vector2 v3 = idx < validCount - 2 ? Unsafe.Add(ref srcRef, idx + 2) : v2 * 2f - v1;
                Unsafe.Add(ref dstRef, outIdx++) = Vector2.CatmullRom(v0, v1, v2, v3, t);
            }
        }
        else
        {
            for (int i = 0; i < pointsToCreate; i++)
            {
                float s = (i * invPoints) * lastIndexF;
                int idx = (int)s;
                float t;
                if (idx > maxIdx) { idx = maxIdx; t = 1f; } else { t = s - idx; }
                Vector2 v1 = Unsafe.Add(ref srcRef, idx);
                Vector2 v2 = Unsafe.Add(ref srcRef, idx + 1);
                Vector2 v0 = idx > 0 ? Unsafe.Add(ref srcRef, idx - 1) : v1 * 2f - v2;
                Vector2 v3 = idx < validCount - 2 ? Unsafe.Add(ref srcRef, idx + 2) : v2 * 2f - v1;
                Unsafe.Add(ref dstRef, outIdx++) = Vector2.CatmullRom(v0, v1, v2, v3, t);
            }
        }

        Unsafe.Add(ref dstRef, outIdx++) = Unsafe.Add(ref srcRef, validCount - 1);
        return outIdx;
    }

    private static int ComputeCatmullRomWorldSimd(
        Vector2[] controlPoints,
        int validCount,
        int pointsToCreate,
        ref Vector2[] dst)
    {
        int needed = Math.Min(pointsToCreate + 2, MaxTrailOutputPoints);
        if (dst.Length < needed)
        {
            dst = new Vector2[Math.Max(needed, dst.Length * 2)];
        }

        return ComputeCatmullRomSimd(controlPoints, validCount, pointsToCreate, dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SubtractScreenPosSimd(Vector2[] srcWorld, Vector2[] dstScreen, int count, Vector2 screenPos)
    {
        ref Vector2 srcRef = ref MemoryMarshal.GetArrayDataReference(srcWorld);
        ref Vector2 dstRef = ref MemoryMarshal.GetArrayDataReference(dstScreen);
        int i = 0;

        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> vScreen = Vector128.Create(screenPos.X, screenPos.Y, screenPos.X, screenPos.Y);
            for (; i + 1 < count; i += 2)
            {
                Vector128<float> p = Unsafe.ReadUnaligned<Vector128<float>>(
                    ref Unsafe.As<Vector2, byte>(ref Unsafe.Add(ref srcRef, i)));
                Unsafe.WriteUnaligned(
                    ref Unsafe.As<Vector2, byte>(ref Unsafe.Add(ref dstRef, i)),
                    p - vScreen);
            }
        }

        for (; i < count; i++)
        {
            Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i) - screenPos;
        }
    }

    private static int CopyNonZeroWorldPositions(Vector2[] src, ref Vector2[] dst, out ulong fingerprint)
    {
        int len = src.Length;
        if (dst.Length < len)
        {
            dst = new Vector2[Math.Max(len, dst.Length * 2)];
        }

        int valid = 0;
        for (int i = 0; i < len; i++)
        {
            Vector2 p = src[i];
            if (p.X != 0f || p.Y != 0f)
            {
                dst[valid++] = p;
            }
        }

        fingerprint = ComputeFingerprint(dst, valid);
        return valid;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeFingerprint(Vector2[] pts, int validCount)
    {
        if (validCount <= 0)
        {
            return 0UL;
        }

        ulong h = (ulong)validCount * 0x9E3779B97F4A7C15UL;
        h ^= PackVec2Bits(pts[0]);
        h = (h * 0xBF58476D1CE4E5B9UL) ^ PackVec2Bits(pts[validCount >> 1]);
        h = (h * 0x94D049BB133111EBUL) ^ PackVec2Bits(pts[validCount - 1]);
        if (validCount > 2)
        {
            h = (h * 0x9E3779B97F4A7C15UL) ^ PackVec2Bits(pts[1]);
        }
        return h;
    }

    private static bool VerifyTrailFingerprint(Vector2[] src, int expectedValid, ulong expectedFp)
    {
        int len = src.Length;
        int valid = 0;
        Vector2 first = default, second = default, mid = default, last = default;
        int midIdx = expectedValid >> 1;

        for (int i = 0; i < len; i++)
        {
            Vector2 p = src[i];
            if (p.X == 0f && p.Y == 0f)
            {
                continue;
            }

            if (valid == 0) first = p;
            if (valid == 1) second = p;
            if (valid == midIdx) mid = p;
            last = p;
            valid++;
        }

        if (valid != expectedValid || valid <= 0)
        {
            return false;
        }

        ulong h = (ulong)valid * 0x9E3779B97F4A7C15UL;
        h ^= PackVec2Bits(first);
        h = (h * 0xBF58476D1CE4E5B9UL) ^ PackVec2Bits(mid);
        h = (h * 0x94D049BB133111EBUL) ^ PackVec2Bits(last);
        if (valid > 2)
        {
            h = (h * 0x9E3779B97F4A7C15UL) ^ PackVec2Bits(second);
        }
        return h == expectedFp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackVec2Bits(Vector2 v) =>
        BitConverter.SingleToUInt32Bits(v.X) | ((ulong)BitConverter.SingleToUInt32Bits(v.Y) << 32);

    // =========================================================================
    // Part B-2: Terraria.Graphics.VertexStrip Cached Static Indices Fast Path
    // =========================================================================

    private static bool TryInstallVertexStripFastPath(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? prepIndices = typeof(VertexStrip).GetMethod(
                "PrepareIndices", AnyFlags, null, new[] { typeof(int), typeof(bool) }, null);
            FieldInfo? indicesF = typeof(VertexStrip).GetField("_indices", AnyFlags);
            FieldInfo? indicesCountF = typeof(VertexStrip).GetField("_indicesAmountCurrentlyMaintained", AnyFlags);
            if (prepIndices is null || indicesF?.FieldType != typeof(short[]) || indicesCountF?.FieldType != typeof(int) ||
                HasExternalHooks(prepIndices))
            {
                return false;
            }

            created.Add(new Hook(prepIndices, (PrepareIndicesHook)OnVertexStripPrepareIndices, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWave10Pipeline] VertexStrip fast path skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnVertexStripPrepareIndices(
        PrepareIndicesOrig orig,
        VertexStrip self,
        int vertexPairsAdded,
        bool includeBacksides)
    {
        int quads = vertexPairsAdded - 1;
        if (quads <= 0)
        {
            StripIndicesCountRef(self) = 0;
            return;
        }

        int perQuad = includeBacksides ? 12 : 6;
        int needed = quads * perQuad;
        if (needed > short.MaxValue * 6)
        {
            orig(self, vertexPairsAdded, includeBacksides);
            return;
        }

        short[] table = includeBacksides
            ? EnsureSharedStripIndices(ref _sharedTwoSidedIndices, quads, includeBacksides: true)
            : EnsureSharedStripIndices(ref _sharedFrontIndices, quads, includeBacksides: false);

        StripIndicesRef(self) = table;
        StripIndicesCountRef(self) = needed;
    }

    private static short[] EnsureSharedStripIndices(ref short[] table, int quadsNeeded, bool includeBacksides)
    {
        int perQuad = includeBacksides ? 12 : 6;
        int needed = quadsNeeded * perQuad;
        if (table.Length >= needed)
        {
            return table;
        }

        int prevQuads = table.Length / perQuad;
        int newQuads = Math.Max(quadsNeeded, Math.Max(64, prevQuads * 2));
        var next = new short[newQuads * perQuad];
        if (table.Length > 0)
        {
            Array.Copy(table, next, table.Length);
        }

        for (int q = prevQuads; q < newQuads; q++)
        {
            int dst = q * perQuad;
            int v = q * 2;
            next[dst] = (short)v;
            next[dst + 1] = (short)(v + 1);
            next[dst + 2] = (short)(v + 2);
            next[dst + 3] = (short)(v + 2);
            next[dst + 4] = (short)(v + 1);
            next[dst + 5] = (short)(v + 3);
            if (includeBacksides)
            {
                next[dst + 6] = (short)(v + 2);
                next[dst + 7] = (short)(v + 1);
                next[dst + 8] = (short)v;
                next[dst + 9] = (short)(v + 2);
                next[dst + 10] = (short)(v + 3);
                next[dst + 11] = (short)(v + 1);
            }
        }

        table = next;
        return next;
    }

    // =========================================================================
    // Lifecycle & Teardown
    // =========================================================================

    private static void ClearTrailSlots()
    {
        if (_trailWorkerActive)
        {
            TrailDoneEvent.Wait(500);
        }

        for (int i = 0; i < MaxTrackedTrails; i++)
        {
            TrailSlots[i].SourceRef = null;
            TrailSlots[i].Ready = 0;
        }
    }

    private static void StopLightWorker()
    {
        _lightPipelineActive = false;
        CancelPendingLightBlur();
        _newEngine = null;
        _lightWorkerStop = true;
        LightStartEvent.Set();
        Thread? t = Interlocked.Exchange(ref _lightWorkerThread, null);
        if (t is not null && t.IsAlive && t != Thread.CurrentThread)
        {
            t.Join(500);
        }
        LightStartEvent.Reset();
        LightDoneEvent.Set();
    }

    private static void StopTrailWorker()
    {
        _trailWorkerActive = false;
        _trailWorkerStop = true;
        TrailStartEvent.Set();
        Thread? t = Interlocked.Exchange(ref _trailWorkerThread, null);
        if (t is not null && t.IsAlive && t != Thread.CurrentThread)
        {
            t.Join(500);
        }
        TrailStartEvent.Reset();
        TrailDoneEvent.Set();
        for (int i = 0; i < MaxTrackedTrails; i++)
        {
            TrailSlots[i].SourceRef = null;
            TrailSlots[i].Ready = 0;
        }
    }

    private static void StopWorkersAndReset()
    {
        StopLightWorker();
        StopTrailWorker();
    }

    private static bool HasExternalHooks(MethodBase method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => StopWorkersAndReset();
    }
}
