using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 9 #15: Zero-alloc <see cref="SoundPlayer.Play"/> main-thread fast path and sub-tick
/// duplicate-sound coalescing.
/// <list type="bullet">
/// <item>Vanilla <see cref="SoundPlayer.Play"/> unconditionally allocates a closure display class
/// (<c>&lt;&gt;c__DisplayClass1_0</c>) on every sound call even when already on the main thread
/// (99.99% of calls). Bypassing the closure on <see cref="Program.IsMainThread"/> eliminates
/// thousands of Gen0 allocations per minute in boss fights.</item>
/// <item>Coalesces excessive identical <see cref="SoundStyle"/> bursts firing on the exact same
/// 16 ms game tick within 64 px (allowing the first 2 simultaneous instances for stereo richness
/// and returning the active <see cref="SlotId"/> for redundant 3rd..Nth overlapping hits).</item>
/// </list>
/// </summary>
internal static class AudioFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const float MaxAudibleDistanceSq = 100000000f; // 10,000 px (matches vanilla SoundPlayer.Play)
    private const float CoalesceRadiusSq = 64f * 64f;
    private const int MaxSameTickIdenticalHits = 2;
    private const int RingCapacity = 32;

    private delegate SlotId SoundPlayOrig(SoundPlayer self, ref SoundStyle style, Vector2? position, SoundUpdateCallback? updateCallback);
    private delegate SlotId SoundPlayHook(SoundPlayOrig orig, SoundPlayer self, ref SoundStyle style, Vector2? position, SoundUpdateCallback? updateCallback);
    private delegate SlotId PlayInnerDelegate(SoundPlayer self, ref SoundStyle style, Vector2? position, SoundUpdateCallback? updateCallback);

    private struct TickSoundEntry
    {
        public string? SoundPath;
        public int TypeAndLimit;
        public bool HasPos;
        public float X;
        public float Y;
        public SlotId Slot;
        public int Count;
    }

    private static PlayInnerDelegate? _playInner;
    private static readonly TickSoundEntry[] TickRing = new TickSoundEntry[RingCapacity];
    private static uint _ringTick;
    private static int _ringCount;
    private static bool _coalesceEnabled;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        Reset();

        var created = new List<IDisposable>();
        if (Main.dedServ || !config.HotLoopPooling ||
            string.Equals(Environment.GetEnvironmentVariable("TML_AUDIO_FAST_PATH"), "0", StringComparison.Ordinal))
        {
            return created;
        }

        try
        {
            Type[] playArgs = { typeof(SoundStyle).MakeByRefType(), typeof(Vector2?), typeof(SoundUpdateCallback) };
            MethodInfo? playMethod = typeof(SoundPlayer).GetMethod(nameof(SoundPlayer.Play), AnyFlags, null, playArgs, null);
            MethodInfo? playInnerMethod = typeof(SoundPlayer).GetMethod("Play_Inner", AnyFlags, null, playArgs, null);
            if (playMethod is null || playInnerMethod is null)
            {
                return created;
            }

            IlInspectionResult inspect = IlConflictGuard.Inspect(playMethod);
            if (inspect.HasExternalDetours || inspect.HasExternalILHooks)
            {
                return created;
            }

            _playInner = (PlayInnerDelegate)Delegate.CreateDelegate(typeof(PlayInnerDelegate), playInnerMethod);
            _coalesceEnabled = !string.Equals(Environment.GetEnvironmentVariable("TML_AUDIO_COALESCE"), "0", StringComparison.Ordinal);

            var order = new DetourConfig("app.com.tmlpocket.perf.audiofast", priority: 900);
            created.Add(new Hook(playMethod, (SoundPlayHook)OnSoundPlay, order));
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine($"[MobilePerfAudio] Zero-alloc SoundPlayer.Play active (subTickCoalesce={(_coalesceEnabled ? "on" : "off")}).");
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            Reset();
            Console.WriteLine($"[MobilePerfAudio] SoundPlayer fast path skipped: {ex.Message}");
        }

        return created;
    }

    internal static void OnWorldUnload()
    {
        _ringCount = 0;
        Array.Clear(TickRing);
    }

    private static void Reset()
    {
        _playInner = null;
        _coalesceEnabled = false;
        _ringCount = 0;
        _ringTick = 0;
        Array.Clear(TickRing);
    }

    private static SlotId OnSoundPlay(SoundPlayOrig orig, SoundPlayer self, ref SoundStyle style, Vector2? position, SoundUpdateCallback? updateCallback)
    {
        if (Main.dedServ)
        {
            return SlotId.Invalid;
        }

        if (position.HasValue)
        {
            Vector2 center = new Vector2(
                Main.screenPosition.X + (Main.screenWidth >> 1),
                Main.screenPosition.Y + (Main.screenHeight >> 1));
            if (Vector2.DistanceSquared(center, position.Value) > MaxAudibleDistanceSq)
            {
                return SlotId.Invalid;
            }
        }

        if (style.PlayOnlyIfFocused && !Main.hasFocus)
        {
            return SlotId.Invalid;
        }

        if (!Program.IsMainThread)
        {
            return orig(self, ref style, position, updateCallback);
        }

        PlayInnerDelegate? playInner = _playInner;
        if (playInner is null)
        {
            return orig(self, ref style, position, updateCallback);
        }

        // Sub-tick duplicate burst coalescing (e.g. DoG / Exo Mechs simultaneous laser bursts).
        // Never coalesce sounds with custom update callbacks or music/ambient slots.
        if (_coalesceEnabled && updateCallback is null && style.Type == SoundType.Sound && !string.IsNullOrEmpty(style.SoundPath))
        {
            uint tick = Main.GameUpdateCount;
            if (tick != _ringTick)
            {
                _ringTick = tick;
                _ringCount = 0;
            }

            string path = style.SoundPath;
            int tag = ((int)style.Type << 16) ^ (style.MaxInstances & 0xFFFF);
            bool hasPos = position.HasValue;
            float px = hasPos ? position.GetValueOrDefault().X : 0f;
            float py = hasPos ? position.GetValueOrDefault().Y : 0f;

            for (int i = 0; i < _ringCount; i++)
            {
                ref TickSoundEntry entry = ref TickRing[i];
                if (entry.TypeAndLimit == tag &&
                    entry.HasPos == hasPos &&
                    string.Equals(entry.SoundPath, path, StringComparison.Ordinal))
                {
                    if (hasPos)
                    {
                        float dx = entry.X - px;
                        float dy = entry.Y - py;
                        if (dx * dx + dy * dy > CoalesceRadiusSq)
                        {
                            continue;
                        }
                    }

                    entry.Count++;
                    if (entry.Count > MaxSameTickIdenticalHits && entry.Slot.IsValid)
                    {
                        return entry.Slot;
                    }

                    SlotId slot = playInner(self, ref style, position, null);
                    if (slot.IsValid)
                    {
                        entry.Slot = slot;
                    }
                    return slot;
                }
            }

            SlotId createdSlot = playInner(self, ref style, position, null);
            if (_ringCount < RingCapacity)
            {
                ref TickSoundEntry slotEntry = ref TickRing[_ringCount++];
                slotEntry.SoundPath = path;
                slotEntry.TypeAndLimit = tag;
                slotEntry.HasPos = hasPos;
                slotEntry.X = px;
                slotEntry.Y = py;
                slotEntry.Slot = createdSlot;
                slotEntry.Count = 1;
            }
            return createdSlot;
        }

        return playInner(self, ref style, position, updateCallback);
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => Reset();
    }
}
