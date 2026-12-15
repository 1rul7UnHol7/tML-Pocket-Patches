using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Profile-guided engine-wide fast paths gated on <see cref="PerfConfig.HotLoopPooling"/>:
/// an O(1) per-tick <c>NPC.FindFirstNPC</c>/<c>NPC.AnyNPCs</c> lookup (heavy mods call these
/// hundreds of times per tick) and an idle-track skip for
/// <c>LegacyAudioSystem.UpdateCommonTrackTowardStopping</c> (vanilla polls every modded track).
/// </summary>
internal static partial class EngineFastPathPatch
{
    private delegate int FindFirstNpcOrig(int type);

    private delegate int FindFirstNpcHook(FindFirstNpcOrig orig, int type);

    private delegate bool AnyNpcsOrig(int type);

    private delegate bool AnyNpcsHook(AnyNpcsOrig orig, int type);

    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);

    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);

    private delegate void UpdateNpcOrig(NPC npc, int i);

    private delegate void UpdateNpcHook(UpdateNpcOrig orig, NPC npc, int i);

    private delegate int NewNpcOrig(IEntitySource source, int x, int y, int type, int start, float ai0, float ai1, float ai2, float ai3, int target);

    private delegate int NewNpcHook(NewNpcOrig orig, IEntitySource source, int x, int y, int type, int start, float ai0, float ai1, float ai2, float ai3, int target);

    private delegate void SetDefaultsOrig(NPC npc, int type, NPCSpawnParams spawnParams);

    private delegate void SetDefaultsHook(SetDefaultsOrig orig, NPC npc, int type, NPCSpawnParams spawnParams);

    private delegate void TransformOrig(NPC npc, int newType);

    private delegate void TransformHook(TransformOrig orig, NPC npc, int newType);

    private delegate void UpdateCommonTrackOrig(LegacyAudioSystem self, bool active, int i, float totalVolume, ref float tempFade);

    private delegate void UpdateCommonTrackHook(UpdateCommonTrackOrig orig, LegacyAudioSystem self, bool active, int i, float totalVolume, ref float tempFade);

    private delegate void UpdateCommonTrackStoppingOrig(LegacyAudioSystem self, int i, float totalVolume, ref float tempFade, bool isMainTrackAudible);

    private delegate void UpdateCommonTrackStoppingHook(UpdateCommonTrackStoppingOrig orig, LegacyAudioSystem self, int i, float totalVolume, ref float tempFade, bool isMainTrackAudible);

    private delegate void LoadFromSourcesOrig(LegacyAudioSystem self);

    private delegate void LoadFromSourcesHook(LoadFromSourcesOrig orig, LegacyAudioSystem self);

    private static int[] _firstNpcByType = Array.Empty<int>();
    private static uint[] _typeStamp = Array.Empty<uint>();
    private static uint _generation;
    private static bool _cacheValid;
    private static int _updateThreadId;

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
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(NPC), nameof(NPC.FindFirstNPC), typeof(int)),
            (FindFirstNpcHook)OnFindFirstNpc,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(NPC), nameof(NPC.AnyNPCs), typeof(int)),
            (AnyNpcsHook)OnAnyNpcs,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType()),
            (DoUpdateHook)OnMainDoUpdate,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(NPC), nameof(NPC.UpdateNPC), typeof(int)),
            (UpdateNpcHook)OnUpdateNpc,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(
                typeof(NPC),
                nameof(NPC.NewNPC),
                typeof(IEntitySource),
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(float),
                typeof(float),
                typeof(float),
                typeof(float),
                typeof(int)),
            (NewNpcHook)OnNewNpc,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(NPC), nameof(NPC.SetDefaults), typeof(int), typeof(NPCSpawnParams)),
            (SetDefaultsHook)OnSetDefaults,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(NPC), nameof(NPC.Transform), typeof(int)),
            (TransformHook)OnTransform,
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

    private static void EnsureNpcCache()
    {
        NPC[] npcs = Main.npc;
        int typeCount = NPCLoader.NPCCount;
        if (_typeStamp.Length != typeCount)
        {
            _typeStamp = new uint[typeCount];
            _firstNpcByType = new int[typeCount];
            _generation = 0;
        }

        if (++_generation == 0)
        {
            Array.Clear(_typeStamp, 0, _typeStamp.Length);
            _generation = 1;
        }

        // Descending scan so the lowest active index of each type wins, like the vanilla loop.
        for (int i = Math.Min(Main.maxNPCs, npcs.Length) - 1; i >= 0; i--)
        {
            NPC npc = npcs[i];
            if (npc is not null && npc.active && (uint)npc.type < (uint)typeCount)
            {
                _firstNpcByType[npc.type] = i;
                _typeStamp[npc.type] = _generation;
            }
        }

        _cacheValid = true;
    }

    private static int FindFirstNpcCore(NPC[] npcs, int type)
    {
        if (!_cacheValid)
        {
            EnsureNpcCache();
        }

        if ((uint)type >= (uint)_typeStamp.Length || _typeStamp[type] != _generation)
        {
            return -1;
        }

        int limit = Math.Min(Main.maxNPCs, npcs.Length);
        int index = _firstNpcByType[type];
        NPC? cached = (uint)index < (uint)limit ? npcs[index] : null;
        if (cached is not null && cached.active && cached.type == type)
        {
            return index;
        }

        // A direct field write made the entry stale; continue the scan after it.
        for (int i = index + 1; i < limit; i++)
        {
            NPC npc = npcs[i];
            if (npc is not null && npc.active && npc.type == type)
            {
                _firstNpcByType[type] = i;
                return i;
            }
        }

        _typeStamp[type] = 0;
        return -1;
    }

    private static bool UseNpcCache(out NPC[] npcs)
    {
        npcs = Main.npc;
        // On multiplayer clients, SyncNPC or mod packets populate Main.npc[] directly without NewNPC/SetDefaults.
        return Main.netMode != 1 && npcs is not null && Environment.CurrentManagedThreadId == _updateThreadId;
    }

    private static int OnFindFirstNpc(FindFirstNpcOrig orig, int type)
    {
        if (!UseNpcCache(out NPC[] npcs))
        {
            return orig(type);
        }

        return FindFirstNpcCore(npcs, type);
    }

    private static bool OnAnyNpcs(AnyNpcsOrig orig, int type)
    {
        if (!UseNpcCache(out NPC[] npcs))
        {
            return orig(type);
        }

        return FindFirstNpcCore(npcs, type) >= 0;
    }

    private static void OnMainDoUpdate(DoUpdateOrig orig, Main main, ref GameTime gameTime)
    {
        _updateThreadId = Environment.CurrentManagedThreadId;
        _cacheValid = false;
        orig(main, ref gameTime);
    }

    private static void OnUpdateNpc(UpdateNpcOrig orig, NPC npc, int i)
    {
        if (Main.netMode == 1)
        {
            orig(npc, i);
            return;
        }

        bool wasActive = npc.active;
        int wasType = npc.type;
        orig(npc, i);
        if (npc.active != wasActive || npc.type != wasType)
        {
            _cacheValid = false;
        }
    }

    private static int OnNewNpc(NewNpcOrig orig, IEntitySource source, int x, int y, int type, int start, float ai0, float ai1, float ai2, float ai3, int target)
    {
        if (Main.netMode == 1)
        {
            return orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);
        }

        _cacheValid = false;
        int result = orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);
        _cacheValid = false;
        return result;
    }

    private static bool IsWorldNpc(NPC? npc)
    {
        NPC[]? npcs = Main.npc;
        return npc is not null && npcs is not null &&
            (uint)npc.whoAmI < (uint)npcs.Length &&
            ReferenceEquals(npcs[npc.whoAmI], npc);
    }

    private static void OnSetDefaults(SetDefaultsOrig orig, NPC npc, int type, NPCSpawnParams spawnParams)
    {
        if (Main.netMode == 1 || !IsWorldNpc(npc))
        {
            orig(npc, type, spawnParams);
            return;
        }

        _cacheValid = false;
        orig(npc, type, spawnParams);
        _cacheValid = false;
    }

    private static void OnTransform(TransformOrig orig, NPC npc, int newType)
    {
        if (Main.netMode == 1)
        {
            orig(npc, newType);
            return;
        }

        _cacheValid = false;
        orig(npc, newType);
        _cacheValid = false;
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

    private static void ResetNpcState()
    {
        _firstNpcByType = Array.Empty<int>();
        _typeStamp = Array.Empty<uint>();
        _generation = 0;
        _cacheValid = false;
        _updateThreadId = 0;
    }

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
