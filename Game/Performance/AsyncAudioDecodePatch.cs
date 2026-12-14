using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework.Audio;
using MonoMod.RuntimeDetour;
using Terraria.Audio;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Offloads synchronous <c>NVorbis</c> decoding in <see cref="OGGAudioTrack"/> onto a single
/// low-priority background prefetch thread backed by a pre-allocated SPSC ring buffer, while
/// keeping all <see cref="DynamicSoundEffectInstance"/> FNA/FAudio calls strictly on the main thread.
/// </summary>
internal static class AsyncAudioDecodePatch
{
    private const int ChunkSize = 4096;
    private const int RingCapacity = 10;
    private const int LowWaterMark = 6;
    private const int MaxBuffersPerUpdate = 2;
    private const int TargetPendingBuffers = 8;

    private delegate void TrackVoidOrig(ASoundEffectBasedAudioTrack self);
    private delegate void TrackVoidHook(TrackVoidOrig orig, ASoundEffectBasedAudioTrack self);
    private delegate void TrackStopOrig(ASoundEffectBasedAudioTrack self, AudioStopOptions options);
    private delegate void TrackStopHook(TrackStopOrig orig, ASoundEffectBasedAudioTrack self, AudioStopOptions options);
    private delegate void OggVoidOrig(OGGAudioTrack self);
    private delegate void OggVoidHook(OggVoidOrig orig, OGGAudioTrack self);

    private sealed class TrackDecodeState
    {
        public readonly OGGAudioTrack Track;
        public readonly object DecodeLock = new();
        public readonly object RingLock = new();
        public readonly byte[][] Ring;
        public readonly byte[] SubmitScratch = new byte[ChunkSize];
        public int ReadIdx;
        public int WriteIdx;
        public int Count;
        public int Generation;
        public volatile bool Active;
        public volatile bool Disposed;
        public volatile bool Failed;

        public TrackDecodeState(OGGAudioTrack track)
        {
            Track = track;
            Ring = new byte[RingCapacity][];
            for (int i = 0; i < RingCapacity; i++)
            {
                Ring[i] = new byte[ChunkSize];
            }
        }

        public void ClearRing()
        {
            lock (RingLock)
            {
                ReadIdx = 0;
                WriteIdx = 0;
                Count = 0;
                Generation++;
            }
        }
    }

    private static readonly object WorkerLifecycleLock = new();
    private static readonly object ActiveListLock = new();
    private static readonly List<TrackDecodeState> ActiveTracks = new();
    private static ConditionalWeakTable<OGGAudioTrack, TrackDecodeState> _trackStates = new();
    private static TrackDecodeState? _lastTrackState;

    private static Action<OGGAudioTrack>? _prepareBufferToSubmit;
    private static Func<ASoundEffectBasedAudioTrack, byte[]?>? _getBufferToSubmit;
    private static Func<ASoundEffectBasedAudioTrack, DynamicSoundEffectInstance?>? _getSoundEffectInstance;

    private static Thread? _workerThread;
    private static AutoResetEvent? _wakeEvent;
    private static volatile bool _stopping;

    public static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ShutdownWorker();

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo? prepareMethod = typeof(OGGAudioTrack).GetMethod("PrepareBufferToSubmit", flags, null, Type.EmptyTypes, null);
            FieldInfo? bufferField = typeof(ASoundEffectBasedAudioTrack).GetField("_bufferToSubmit", flags);
            FieldInfo? seiField = typeof(ASoundEffectBasedAudioTrack).GetField("_soundEffectInstance", flags);

            if (prepareMethod is null || bufferField is null || seiField is null)
            {
                Console.WriteLine("[MobilePerfAudio] Skipped async OGG prefetch (missing expected fields/methods).");
                return created;
            }

            _prepareBufferToSubmit = (Action<OGGAudioTrack>)Delegate.CreateDelegate(typeof(Action<OGGAudioTrack>), prepareMethod);
            _getBufferToSubmit = EmitFieldGetter<ASoundEffectBasedAudioTrack, byte[]?>(bufferField);
            _getSoundEffectInstance = EmitFieldGetter<ASoundEffectBasedAudioTrack, DynamicSoundEffectInstance?>(seiField);
            _stopping = false;

            var order = new DetourConfig("app.com.tmlpocket.perf.asyncogg", priority: 900);
            created.Add(new Hook(PerfPatchManager.Method(typeof(ASoundEffectBasedAudioTrack), nameof(ASoundEffectBasedAudioTrack.Update)), (TrackVoidHook)OnUpdate, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(ASoundEffectBasedAudioTrack), nameof(ASoundEffectBasedAudioTrack.Play)), (TrackVoidHook)OnPlay, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(ASoundEffectBasedAudioTrack), nameof(ASoundEffectBasedAudioTrack.Stop), typeof(AudioStopOptions)), (TrackStopHook)OnStop, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(ASoundEffectBasedAudioTrack), "PrepareToPlay"), (TrackVoidHook)OnPrepareToPlay, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(OGGAudioTrack), nameof(OGGAudioTrack.Reuse)), (OggVoidHook)OnReuse, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(OGGAudioTrack), nameof(OGGAudioTrack.Dispose)), (OggVoidHook)OnDispose, order));
            created.Insert(0, new ShutdownDisposable());

            Console.WriteLine("[MobilePerfAudio] Async OGG music prefetch enabled (ring=10x4KB, lowWater=6).");
            return created;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ShutdownWorker();
            Console.WriteLine($"[MobilePerfAudio] Skipped async OGG prefetch ({ex.Message}).");
            return Array.Empty<IDisposable>();
        }
    }

    private static Func<TOwner, TField> EmitFieldGetter<TOwner, TField>(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"AsyncAudio_Get_{typeof(TOwner).Name}_{field.Name}",
            typeof(TField),
            new[] { typeof(TOwner) },
            typeof(TOwner),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Ret);
        return (Func<TOwner, TField>)dm.CreateDelegate(typeof(Func<TOwner, TField>));
    }

    private static TrackDecodeState GetOrCreateState(OGGAudioTrack track)
    {
        TrackDecodeState? cached = Volatile.Read(ref _lastTrackState);
        if (cached is not null && ReferenceEquals(cached.Track, track))
        {
            return cached;
        }

        TrackDecodeState state = _trackStates.GetValue(track, static t => new TrackDecodeState(t));
        Volatile.Write(ref _lastTrackState, state);
        return state;
    }

    private static void RegisterActive(TrackDecodeState state)
    {
        state.Active = true;
        lock (ActiveListLock)
        {
            if (!ActiveTracks.Contains(state))
            {
                ActiveTracks.Add(state);
            }
        }

        EnsureWorkerStarted();
        TrySignalWake(_wakeEvent);
    }

    private static void TrySignalWake(AutoResetEvent? wake)
    {
        if (wake is null)
        {
            return;
        }

        try
        {
            wake.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void UnregisterActive(TrackDecodeState state)
    {
        state.Active = false;
        lock (ActiveListLock)
        {
            ActiveTracks.Remove(state);
        }
    }

    private static void EnsureWorkerStarted()
    {
        if (_stopping)
        {
            return;
        }

        lock (WorkerLifecycleLock)
        {
            if (_stopping || _workerThread is not null)
            {
                return;
            }

            _wakeEvent ??= new AutoResetEvent(false);
            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "MobilePerfOggPrefetch",
            };
            _workerThread = thread;
            thread.Start();
        }
    }

    [DllImport("main", EntryPoint = "tml_pin_background_thread_little")]
    private static extern int NativePinBackgroundThreadLittle([MarshalAs(UnmanagedType.LPUTF8Str)] string label, int niceValue);

    private static void TryPinWorkerToLittleCores()
    {
        if (!OperatingSystem.IsAndroid())
        {
            return;
        }
        try
        {
            _ = NativePinBackgroundThreadLittle("tml-ogg-decode", 4);
        }
        catch
        {
            // Non-Android / standalone test host fallback.
        }
    }

    private static void WorkerLoop()
    {
        TryPinWorkerToLittleCores();
        TrackDecodeState[] snapshot = Array.Empty<TrackDecodeState>();
        while (!_stopping)
        {
            AutoResetEvent? wake = _wakeEvent;
            if (wake is null)
            {
                break;
            }

            try
            {
                wake.WaitOne(250);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            if (_stopping)
            {
                break;
            }

            int count;
            lock (ActiveListLock)
            {
                count = ActiveTracks.Count;
                if (count > 0)
                {
                    if (snapshot.Length < count)
                    {
                        snapshot = new TrackDecodeState[count];
                    }

                    ActiveTracks.CopyTo(0, snapshot, 0, count);
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (_stopping)
                {
                    break;
                }

                TrackDecodeState state = snapshot[i];
                snapshot[i] = null!;
                FillTrackRing(state);
            }
        }
    }

    private static void FillTrackRing(TrackDecodeState state)
    {
        Action<OGGAudioTrack>? prepare = _prepareBufferToSubmit;
        Func<ASoundEffectBasedAudioTrack, byte[]?>? getBuf = _getBufferToSubmit;
        if (prepare is null || getBuf is null)
        {
            return;
        }

        while (!_stopping && state.Active && !state.Disposed && !state.Failed)
        {
            if (Volatile.Read(ref state.Count) >= RingCapacity)
            {
                break;
            }

            lock (state.DecodeLock)
            {
                if (_stopping || !state.Active || state.Disposed || state.Failed)
                {
                    break;
                }

                int generation;
                lock (state.RingLock)
                {
                    if (state.Count >= RingCapacity)
                    {
                        break;
                    }

                    generation = state.Generation;
                }

                try
                {
                    prepare(state.Track);
                    byte[]? src = getBuf(state.Track);
                    if (src is null || src.Length < ChunkSize)
                    {
                        state.Failed = true;
                        break;
                    }

                    lock (state.RingLock)
                    {
                        if (!state.Active || state.Disposed || state.Count >= RingCapacity || state.Generation != generation)
                        {
                            break;
                        }

                        Buffer.BlockCopy(src, 0, state.Ring[state.WriteIdx], 0, ChunkSize);
                        state.WriteIdx = (state.WriteIdx + 1) % RingCapacity;
                        state.Count++;
                    }
                }
                catch
                {
                    state.Failed = true;
                    break;
                }
            }
        }
    }

    private static void OnPlay(TrackVoidOrig orig, ASoundEffectBasedAudioTrack self)
    {
        orig(self);
        if (self is OGGAudioTrack ogg)
        {
            TrackDecodeState state = GetOrCreateState(ogg);
            if (!state.Disposed && !state.Failed)
            {
                RegisterActive(state);
            }
        }
    }

    private static void OnUpdate(TrackVoidOrig orig, ASoundEffectBasedAudioTrack self)
    {
        if (self is not OGGAudioTrack ogg)
        {
            orig(self);
            return;
        }

        if (!ogg.IsPlaying)
        {
            if (_trackStates.TryGetValue(ogg, out TrackDecodeState? idleState) && idleState.Active)
            {
                UnregisterActive(idleState);
            }

            return;
        }

        DynamicSoundEffectInstance? sei = _getSoundEffectInstance?.Invoke(ogg);
        if (sei is null || sei.IsDisposed)
        {
            orig(self);
            return;
        }

        TrackDecodeState state = GetOrCreateState(ogg);
        if (state.Disposed || state.Failed)
        {
            orig(self);
            return;
        }

        if (!state.Active)
        {
            RegisterActive(state);
        }

        int submitted = 0;
        while (submitted < MaxBuffersPerUpdate && sei.PendingBufferCount < TargetPendingBuffers)
        {
            bool took = false;
            lock (state.RingLock)
            {
                if (state.Count > 0)
                {
                    Buffer.BlockCopy(state.Ring[state.ReadIdx], 0, state.SubmitScratch, 0, ChunkSize);
                    state.ReadIdx = (state.ReadIdx + 1) % RingCapacity;
                    state.Count--;
                    took = true;
                }
            }

            if (!took)
            {
                break;
            }

            sei.SubmitBuffer(state.SubmitScratch);
            submitted++;
        }

        if (Volatile.Read(ref state.Count) < LowWaterMark)
        {
            TrySignalWake(_wakeEvent);
        }

        if (submitted == 0 && sei.PendingBufferCount == 0)
        {
            // Cold start fallback while the background thread decodes its first chunk.
            lock (state.DecodeLock)
            {
                bool tookFromRing = false;
                if (!state.Disposed)
                {
                    lock (state.RingLock)
                    {
                        if (state.Count > 0)
                        {
                            Buffer.BlockCopy(state.Ring[state.ReadIdx], 0, state.SubmitScratch, 0, ChunkSize);
                            state.ReadIdx = (state.ReadIdx + 1) % RingCapacity;
                            state.Count--;
                            tookFromRing = true;
                        }
                    }
                }

                if (tookFromRing)
                {
                    sei.SubmitBuffer(state.SubmitScratch);
                }
                else if (!state.Disposed)
                {
                    orig(self);
                }
            }
        }
    }

    private static void OnStop(TrackStopOrig orig, ASoundEffectBasedAudioTrack self, AudioStopOptions options)
    {
        if (self is OGGAudioTrack ogg && _trackStates.TryGetValue(ogg, out TrackDecodeState? state))
        {
            UnregisterActive(state);
            lock (state.DecodeLock)
            {
                state.ClearRing();
                orig(self, options);
            }

            return;
        }

        orig(self, options);
    }

    private static void OnPrepareToPlay(TrackVoidOrig orig, ASoundEffectBasedAudioTrack self)
    {
        if (self is OGGAudioTrack ogg && _trackStates.TryGetValue(ogg, out TrackDecodeState? state))
        {
            lock (state.DecodeLock)
            {
                state.ClearRing();
                orig(self);
            }

            return;
        }

        orig(self);
    }

    private static void OnReuse(OggVoidOrig orig, OGGAudioTrack self)
    {
        if (_trackStates.TryGetValue(self, out TrackDecodeState? state))
        {
            lock (state.DecodeLock)
            {
                state.ClearRing();
                orig(self);
            }

            return;
        }

        orig(self);
    }

    private static void OnDispose(OggVoidOrig orig, OGGAudioTrack self)
    {
        TrackDecodeState? cached = Volatile.Read(ref _lastTrackState);
        if (cached is not null && ReferenceEquals(cached.Track, self))
        {
            Interlocked.CompareExchange(ref _lastTrackState, null, cached);
        }

        if (_trackStates.TryGetValue(self, out TrackDecodeState? state))
        {
            state.Disposed = true;
            UnregisterActive(state);
            lock (state.DecodeLock)
            {
                state.ClearRing();
                orig(self);
            }

            return;
        }

        orig(self);
    }

    private static void ShutdownWorker()
    {
        Thread? thread;
        AutoResetEvent? wake;
        lock (WorkerLifecycleLock)
        {
            _stopping = true;
            thread = _workerThread;
            _workerThread = null;
            wake = _wakeEvent;
        }

        TrySignalWake(wake);
        bool joined = true;
        if (thread is not null && thread.IsAlive && !ReferenceEquals(thread, Thread.CurrentThread))
        {
            joined = thread.Join(500);
        }

        lock (WorkerLifecycleLock)
        {
            if (joined)
            {
                _wakeEvent?.Dispose();
            }

            _wakeEvent = null;
        }

        lock (ActiveListLock)
        {
            for (int i = 0; i < ActiveTracks.Count; i++)
            {
                ActiveTracks[i].Active = false;
            }

            ActiveTracks.Clear();
        }

        _trackStates = new ConditionalWeakTable<OGGAudioTrack, TrackDecodeState>();
        Volatile.Write(ref _lastTrackState, null);
        _prepareBufferToSubmit = null;
        _getBufferToSubmit = null;
        _getSoundEffectInstance = null;
    }

    private sealed class ShutdownDisposable : IDisposable
    {
        public void Dispose() => ShutdownWorker();
    }
}
