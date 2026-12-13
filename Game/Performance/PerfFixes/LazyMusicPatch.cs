using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework.Audio;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Audio;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Wraps modded <see cref="IAudioTrack"/> slots in <see cref="LegacyAudioSystem.AudioTracks"/>
/// so OGG/MP3 streams and decoders only open when playing and close after ~45 seconds of silence,
/// substantially reducing RAM usage in music-heavy modpacks on Android.
/// </summary>
internal static class LazyMusicPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int CheckIntervalTicks = 600;
    private const int IdleChecksBeforeClose = 4; // ~40s of silence to avoid biome-hop decode churn with AsyncAudioDecodePatch

    private delegate void LoadFromSourcesOrig(LegacyAudioSystem self);
    private delegate void LoadFromSourcesHook(LoadFromSourcesOrig orig, LegacyAudioSystem self);

    private sealed class LazyTrack : IAudioTrack, IDisposable
    {
        private readonly string _path;
        private readonly string _extension;
        private readonly Dictionary<string, float> _variables = new();
        private IAudioTrack? _inner;
        private bool _failed;
        private int _idleChecks;

        public bool IsPlaying => _inner is not null && _inner.IsPlaying;
        public bool IsStopped => _inner is null || _inner.IsStopped;
        public bool IsPaused => _inner is not null && _inner.IsPaused;

        public LazyTrack(string path, string extension)
        {
            _path = path;
            _extension = extension;
        }

        public void Adopt(IAudioTrack open) => _inner = open;

        private IAudioTrack? Open()
        {
            if (_inner is not null || _failed)
            {
                return _inner;
            }

            MethodInfo? loader = _loadMusic;
            if (loader is null)
            {
                return null;
            }

            try
            {
                _inner = (IAudioTrack?)loader.Invoke(null, new object[] { _path, _extension });
                if (_inner is not null)
                {
                    foreach (var (name, value) in _variables)
                    {
                        _inner.SetVariable(name, value);
                    }
                }
            }
            catch
            {
                _failed = true;
            }

            return _inner;
        }

        public void CloseIfIdle()
        {
            if (_inner is null || !_inner.IsStopped)
            {
                _idleChecks = 0;
            }
            else if (++_idleChecks >= IdleChecksBeforeClose)
            {
                try
                {
                    _inner.Dispose();
                }
                catch
                {
                }
                _inner = null;
                _idleChecks = 0;
            }
        }

        public void Stop(AudioStopOptions options) => _inner?.Stop(options);
        public void Play() => Open()?.Play();
        public void Pause() => _inner?.Pause();
        public void Resume() => _inner?.Resume();
        public void Reuse() => Open()?.Reuse();
        public void Update() => _inner?.Update();

        public void SetVariable(string variableName, float value)
        {
            _variables[variableName] = value;
            _inner?.SetVariable(variableName, value);
        }

        public void Dispose()
        {
            try
            {
                _inner?.Dispose();
            }
            catch
            {
            }
            _inner = null;
        }
    }

    private static readonly List<LazyTrack> Tracks = new();
    private static MethodInfo? _loadMusic;
    private static int _tick;
    private static bool _enabled;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        if (Main.dedServ || !config.LazyMusic)
        {
            Reset();
            return created;
        }

        _enabled = true;
        _tick = 0;

        try
        {
            MethodInfo? loadFromSources = typeof(LegacyAudioSystem).GetMethod("LoadFromSources", AnyFlags, null, Type.EmptyTypes, null);
            if (loadFromSources is not null)
            {
                created.Add(new Hook(
                    loadFromSources,
                    (LoadFromSourcesHook)OnLoadFromSources,
                    new DetourConfig("app.com.tmlpocket.perf.lazymusic", priority: 840)));
            }

            created.Add(new AssetMemoryPatch.CallbackDisposable(Reset));
            ApplyToAudioSystem();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLazyMusic] Failed to install: {ex.Message}");
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            Reset();
        }

        return created;
    }

    internal static void OnPostUpdateEverything()
    {
        if (!_enabled || Tracks.Count == 0)
        {
            return;
        }

        if (++_tick % CheckIntervalTicks == 0)
        {
            for (int i = 0; i < Tracks.Count; i++)
            {
                Tracks[i].CloseIfIdle();
            }
        }
    }

    private static void OnLoadFromSources(LoadFromSourcesOrig orig, LegacyAudioSystem self)
    {
        orig(self);
        if (_enabled)
        {
            Tracks.Clear();
            ApplyToAudioSystem();
        }
    }

    private static void ApplyToAudioSystem()
    {
        if (Main.dedServ || !_enabled || Main.audioSystem is not LegacyAudioSystem audio)
        {
            return;
        }

        try
        {
            _loadMusic = typeof(MusicLoader).GetMethod("LoadMusic", AnyFlags, null, new[] { typeof(string), typeof(string) }, null);
            var byPath = typeof(MusicLoader).GetField("musicByPath", AnyFlags)?.GetValue(null) as Dictionary<string, int>;
            var extensions = typeof(MusicLoader).GetField("musicExtensions", AnyFlags)?.GetValue(null) as Dictionary<string, string>;
            if (_loadMusic is null || byPath is null || extensions is null)
            {
                return;
            }

            int wrapped = 0;
            foreach (var (path, slot) in byPath)
            {
                if (slot < 0 || slot >= audio.AudioTracks.Length || !extensions.TryGetValue(path, out string? extension))
                {
                    continue;
                }

                IAudioTrack? original = audio.AudioTracks[slot];
                if (original is null || original is LazyTrack)
                {
                    continue;
                }

                var track = new LazyTrack(path, extension);
                if (original.IsPlaying || original.IsPaused)
                {
                    track.Adopt(original);
                }
                else
                {
                    try
                    {
                        original.Dispose();
                    }
                    catch
                    {
                    }
                }

                audio.AudioTracks[slot] = track;
                Tracks.Add(track);
                wrapped++;
            }

            if (wrapped > 0)
            {
                Console.WriteLine($"[MobilePerfLazyMusic] Wrapped {wrapped} modded music track(s).");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLazyMusic] Wrap skipped: {ex.Message}");
        }
    }

    private static void Reset()
    {
        _enabled = false;
        _tick = 0;
        Tracks.Clear();
        _loadMusic = null;
    }
}
