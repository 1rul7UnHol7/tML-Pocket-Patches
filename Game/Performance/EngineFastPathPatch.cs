using System;
using System.Collections.Generic;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Audio;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Profile-guided engine-wide fast paths gated on <see cref="PerfConfig.HotLoopPooling"/>:
/// a validated positive lookup for <c>NPC.AnyNPCs</c> and an idle-track skip for
/// <c>LegacyAudioSystem.UpdateCommonTrackTowardStopping</c> (vanilla polls every modded track).
/// </summary>
internal static partial class EngineFastPathPatch
{
    private delegate bool AnyNpcsOrig(int type);

    private delegate bool AnyNpcsHook(AnyNpcsOrig orig, int type);

    private delegate void UpdateCommonTrackOrig(LegacyAudioSystem self, bool active, int i, float totalVolume, ref float tempFade);

    private delegate void UpdateCommonTrackHook(UpdateCommonTrackOrig orig, LegacyAudioSystem self, bool active, int i, float totalVolume, ref float tempFade);

    private delegate void UpdateCommonTrackStoppingOrig(LegacyAudioSystem self, int i, float totalVolume, ref float tempFade, bool isMainTrackAudible);

    private delegate void UpdateCommonTrackStoppingHook(UpdateCommonTrackStoppingOrig orig, LegacyAudioSystem self, int i, float totalVolume, ref float tempFade, bool isMainTrackAudible);

    private delegate void LoadFromSourcesOrig(LegacyAudioSystem self);

    private delegate void LoadFromSourcesHook(LoadFromSourcesOrig orig, LegacyAudioSystem self);

    private static volatile int[] _npcHints = Array.Empty<int>();

    private static LegacyAudioSystem? _trackedAudioSystem;
    private static IAudioTrack[]? _trackedAudioTracks;
    private static bool[] _trackEverStarted = Array.Empty<bool>();

    public static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.enginefast", priority: 900);
        bool npcLookup = TryInstallGroup("npcLookupCache", created, group => InstallNpcLookup(group, order), ResetNpcState);
        bool audioSkip = TryInstallGroup("audioIdleTrackSkip", created, group => InstallAudioIdleSkip(group, order), ResetAudioState);
        InstallV4Wave2FastPaths(created, order, out bool mapHeadOk, out bool waterSkipOk);
        InstallV4Wave3FastPaths(created, order, out bool locksOk, out bool pylonOk, out bool chromaOk, out bool adjOk, out bool sceneOk);
        bool cloudSwapOk = TryInstallGroup("cloudSwapNoClone", created, group => InstallCloudSwapFastPath(group, order), static () => { });
        InstallV6StabilityFastPaths(created, order, out bool worldBossOk, out bool liquidDryOk);
        bool timeLoggerOk = TryInstallGroup("timeLoggerIdleSkip", created, group => InstallTimeLoggerIdleSkip(group, order), ResetTimeLoggerState);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfEngineFast] Active: npcLookupCache={(npcLookup ? "on" : "off")}, " +
                $"audioIdleTrackSkip={(audioSkip ? "on" : "off")}, " +
                $"mapHeadCache={(mapHeadOk ? "on" : "off")}, " +
                $"waterShaderIdleSkip={(waterSkipOk ? "on" : "off")}, " +
                $"emptyLockGuards={(locksOk ? "on" : "off")}, " +
                $"pylonRangeO1={(pylonOk ? "on" : "off")}, " +
                $"chromaDisable={(chromaOk ? "on" : "off")}, " +
                $"adjTilesThrottle={(adjOk ? "on" : "off")}, " +
                $"sceneEffectCadence={(sceneOk ? "on" : "off")}, " +
                $"cloudSwap={(cloudSwapOk ? "on" : "off")}, " +
                $"worldBossThrottle={(worldBossOk ? "on" : "off")}, " +
                $"liquidDrySkip={(liquidDryOk ? "on" : "off")}, " +
                $"timeLoggerIdleSkip={(timeLoggerOk ? "on" : "off")}.");
        }

        return created;
    }

    private static bool TryInstallGroup(string name, List<IDisposable> created, Action<List<IDisposable>> install, Action onFailure)
    {
        var group = new List<IDisposable>();
        try
        {
            install(group);
            created.AddRange(group);
            return true;
        }
        catch (Exception ex)
        {
            for (int i = group.Count - 1; i >= 0; i--)
            {
                group[i].Dispose();
            }

            onFailure();
            Console.WriteLine($"[MobilePerfEngineFast] skipped {name} ({ex.Message}).");
            return false;
        }
    }

    private static void InstallNpcLookup(List<IDisposable> group, DetourConfig order)
    {
        // FindFirstNPC must observe even an earlier slot assigned directly this
        // tick. Leave its ordered scan intact. AnyNPCs can reuse a live match.
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(NPC), nameof(NPC.AnyNPCs), typeof(int)),
            (AnyNpcsHook)OnAnyNpcs,
            order));
    }

    private static void InstallAudioIdleSkip(List<IDisposable> group, DetourConfig order)
    {
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(LegacyAudioSystem), nameof(LegacyAudioSystem.UpdateCommonTrack), typeof(bool), typeof(int), typeof(float), typeof(float).MakeByRefType()),
            (UpdateCommonTrackHook)OnUpdateCommonTrack,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(LegacyAudioSystem), nameof(LegacyAudioSystem.UpdateCommonTrackTowardStopping), typeof(int), typeof(float), typeof(float).MakeByRefType(), typeof(bool)),
            (UpdateCommonTrackStoppingHook)OnUpdateCommonTrackTowardStopping,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(LegacyAudioSystem), nameof(LegacyAudioSystem.LoadFromSources)),
            (LoadFromSourcesHook)OnLoadFromSources,
            order));
    }

    // ---- NPC lookup cache -------------------------------------------------------------------

    private static bool OnAnyNpcs(AnyNpcsOrig orig, int type)
    {
        NPC[]? npcs = Main.npc;
        if (Main.netMode == 1 || npcs is null || !Program.IsMainThread)
            return orig(type);

        int[] hints = _npcHints;
        if ((uint)type >= (uint)hints.Length)
        {
            int count = NPCLoader.NPCCount;
            if ((uint)type >= (uint)count) return orig(type);
            _npcHints = hints = new int[count];
        }
        return HasActiveNpc(npcs.AsSpan(0, Math.Min(Main.maxNPCs, npcs.Length)), type, ref hints[type]);
    }

    internal static bool HasActiveNpc(ReadOnlySpan<NPC> npcs, int type, ref int hint)
    {
        if ((uint)hint < (uint)npcs.Length && npcs[hint] is { active: true } cached && cached.type == type)
            return true;

        // Direct array or field writes bypass spawn hooks. Never cache a miss.
        for (int i = 0; i < npcs.Length; i++)
        {
            if (npcs[i] is { active: true } npc && npc.type == type)
            {
                hint = i;
                return true;
            }
        }
        return false;
    }

    // ---- Idle music-track skip --------------------------------------------------------------

    /// <summary>
    /// Builds the "has this track ever played" table the first time a system instance is seen.
    /// Returns false while the wave bank is not prepared so callers fall back to vanilla.
    /// </summary>
    private static bool SyncAudioTracking(LegacyAudioSystem system)
    {
        IAudioTrack[]? tracks = system.AudioTracks;
        int length = tracks?.Length ?? 0;
        if (ReferenceEquals(_trackedAudioSystem, system) && ReferenceEquals(_trackedAudioTracks, tracks))
        {
            return true;
        }

        if (tracks is null || system.WaveBank is null || !system.WaveBank.IsPrepared)
        {
            return false;
        }

        // Tracks already playing (e.g. title music) must never be treated as idle.
        var started = new bool[length];
        for (int i = 0; i < length; i++)
        {
            IAudioTrack? track = tracks[i];
            started[i] = track is not null && (track.IsPlaying || !track.IsStopped);
        }

        _trackEverStarted = started;
        _trackedAudioTracks = tracks;
        _trackedAudioSystem = system;
        return true;
    }

    private static void OnUpdateCommonTrack(UpdateCommonTrackOrig orig, LegacyAudioSystem self, bool active, int i, float totalVolume, ref float tempFade)
    {
        if (active && SyncAudioTracking(self) && (uint)i < (uint)_trackEverStarted.Length)
        {
            _trackEverStarted[i] = true;
        }

        orig(self, active, i, totalVolume, ref tempFade);
    }

    private static void OnUpdateCommonTrackTowardStopping(UpdateCommonTrackStoppingOrig orig, LegacyAudioSystem self, int i, float totalVolume, ref float tempFade, bool isMainTrackAudible)
    {
        if (!SyncAudioTracking(self) || (uint)i >= (uint)_trackEverStarted.Length)
        {
            orig(self, i, totalVolume, ref tempFade, isMainTrackAudible);
            return;
        }

        if (!_trackEverStarted[i] && tempFade <= 0f)
        {
            tempFade = 0f;
            return;
        }

        orig(self, i, totalVolume, ref tempFade, isMainTrackAudible);
        if (tempFade <= 0f)
        {
            IAudioTrack? track = (uint)i < (uint)self.AudioTracks.Length ? self.AudioTracks[i] : null;
            if (track is null || (!track.IsPlaying && track.IsStopped))
            {
                _trackEverStarted[i] = false;
            }
        }
    }

    private static void OnLoadFromSources(LoadFromSourcesOrig orig, LegacyAudioSystem self)
    {
        orig(self);
        _trackedAudioSystem = null;
        _trackedAudioTracks = null;
    }

    private static void ResetNpcState() => _npcHints = Array.Empty<int>();

    private static void ResetAudioState()
    {
        _trackedAudioSystem = null;
        _trackedAudioTracks = null;
        _trackEverStarted = Array.Empty<bool>();
    }

    private static void ResetState()
    {
        ResetNpcState();
        ResetAudioState();
        ResetV4State();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
