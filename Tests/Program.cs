using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Patches.Compatibility;
using MobileLauncher.Patches.FrameRate;
using MobileLauncher.Patches.Hosting;
using MobileLauncher.Patches.Performance;
using MobileLauncher.Patches.Performance.PerfFixes;
using MobileLauncher.Patches.Rendering;
using MobileLauncher.Patches.Touch;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.ID;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Light;
using Terraria.Localization;
using Terraria.GameContent.Liquid;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Tests;

internal static class Program
{
    private static int _passed;

    public static int Main()
    {
        TestParticleUpdateHook();
        TestShrapnelDrawTarget();
        TestLazyTexturesScanner();
        TestLightingBudgetRestore();
        TestJitTierClassification();
        TestGcTuningTrimClassificationAndPoolTrim();
        TestGcTuningGameplayPressureCadence();
        TestTcpSocketTeardownFilter();
        TestTextureAheadConcurrentForgetAccounting();
        TestHostSessionLazyReadBuffers();
        TestThirtyFpsSpiralBreakerAndUnlimitedTargetFps();
        TestFullscreenPortraitNormalization();
        TestRenderTargetAllSceneEdges();
        TestLiquidPrepareSameTickReuse();
        TestTopologyClassifierAndFlagshipPreset();
        TestDeferredCombatJitPacing();
        TestShaderWarmupBudgetAndVulkanCacheThreshold();
        TestBackgroundDimensionGuard();
        TestDrawMurderAuroraScratch();
        TestRenderTargetPerPhaseDirtyAndMpCache();
        TestMpLiquidScanAndAdjTilesCache();
        TestZoomedItemCullBounds();
        TestTileStreamingVelocityRestoreGuard();
        TestTouchInputFallbackHardwareMouseGuard();
        TestWaveDParticleTelemetryCleanupsAndPresets();
        TestReentrantTextureDisposeGuard();
        TestPresentBackendLabel();
        TestLightweightHostingLootAndSpawnGuards();
        TestZoomOutRenderTargetAndDrawGuards();
        TestDoDrawBackBufferRestoreBeforeClear();
        TestCalamityParticleSnapshotConcurrentClear();
        TestParticleAndDrawGuards();
        TestPatchCallSites();
        TestVisualStateAndReplay();
        TestModEffectLifetimes();
        TestSurfaceRecovery();
        TestWorldCaptureSafety();
        TestFrameStatisticsHistory();
        TestTechniqueSwitch();
        TestMultiplayerGuards();
        TestModCacheIsolation();
        TestOverrideDispatch();
        TestFrameState();
        TestFancyLightingAndWarmupFixes();
        TestPatchTextLocalization();
        Console.WriteLine($"[Patches.Tests] ALL {_passed} CHECKS PASSED.");
        return 0;
    }

    private static void TestParticleUpdateHook()
    {
        Assert(ParticleUpdateCompatibility.Prepare(), "MonoMod must preserve the particle call before mod loading.");
        var update = typeof(Terraria.Main).GetMethod(nameof(Terraria.Main.UpdateParticleSystems))!;
        // Compile a caller before the listener is loaded, like an early IL edit by a dependency.
        // End with a non-void result to avoid turning the call into a tail jump.
        var caller = new System.Reflection.Emit.DynamicMethod("ParticleTick", typeof(int), [typeof(Terraria.Main)]);
        var il = caller.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Call, update);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var tick = caller.CreateDelegate<Func<Terraria.Main, int>>();
        System.Runtime.CompilerServices.RuntimeHelpers.PrepareDelegate(tick);
        int calls = 0;
        for (int pass = 1; pass <= 2; pass++) {
            // Stop before the vanilla body so this needs no world or graphics device.
            using var hook = new Hook(update, (Action<Terraria.Main>)(_ => calls++));
            for (int i = 0; i < 60; i++) tick(null!);
            Assert(calls == pass * 60, "Late particle hook should run exactly once per tick, including after reload.");
        }
    }

    private sealed class InheritedDraw : GlobalNPC { }

    private sealed class OwnDraw : GlobalNPC
    {
        public override void PostDraw(NPC npc, SpriteBatch batch, Vector2 screenPos, Color drawColor) { }
    }

    private static void TestShrapnelDrawTarget()
    {
        var legacy = new Version(1, 7, 3, 9);
        Assert(ModPackFixesOtherMods.ShrapnelDrawTarget(typeof(OwnDraw), legacy)?.DeclaringType == typeof(OwnDraw),
            "Keep the known legacy shrapnel optimization.");
        Assert(ModPackFixesOtherMods.ShrapnelDrawTarget(typeof(InheritedDraw), legacy) == null,
            "A removed override must never detour the shared GlobalNPC base method.");
        Assert(ModPackFixesOtherMods.ShrapnelDrawTarget(typeof(OwnDraw), new Version(2, 0, 0, 3)) == null,
            "Unknown draw bodies can have other effects and must not be skipped.");
    }

    private static void TestLazyTexturesScanner()
    {
        byte[] image = File.ReadAllBytes(typeof(Program).Assembly.Location);
        (List<int> pixelTokens, List<int> requestTokens) = LazyTexturesPatch.ScanAssemblyBytesForTest(image);

        int texLoadToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.LoadTextureProbe))!.MetadataToken;
        int fxLoadToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.LoadEffectProbe))!.MetadataToken;
        int pixelSwitchToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.PixelAccessAfterSwitchProbe))!.MetadataToken;
        int plainToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.PlainLoadProbe))!.MetadataToken;

        Assert(requestTokens.Contains(texLoadToken), "LoadTextureProbe should be detected as a Texture2D Request method.");
        Assert(!requestTokens.Contains(fxLoadToken), "LoadEffectProbe (Effect, not Texture2D) must be filtered out by MightBeTexture2DMethodSpec.");
        Assert(!requestTokens.Contains(plainToken), "PlainLoadProbe must not match RequestMethodTokens.");
        Assert(pixelTokens.Contains(pixelSwitchToken), "PixelAccessAfterSwitchProbe should be detected across InlineSwitch + 2-byte opcodes.");
        Assert(pixelTokens.Contains(typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.GenericRead))!.MetadataToken) &&
            pixelTokens.Contains(typeof(GenericPixels<>).GetMethod("Write")!.MetadataToken),
            "Scan pixel MethodSpecs in both generic methods and generic declaring types.");
        Assert(pixelTokens.Contains(typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.ReadDelegate))!.MetadataToken) &&
            LazyTexturesPatch.RequiresRealPixelsForTest(image), "Indirect pixel access requires real textures.");
        Assert(!pixelTokens.Contains(texLoadToken), "LoadTextureProbe must not match PixelMethodTokens.");
    }

    private static void TestLightingBudgetRestore()
    {
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(-1, 2) == 2, "Parked -1 must restore saved phase 2.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(0, 2) == 2, "End-of-frame incremented 0 must restore saved phase 2.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(0, 3) == 3, "End-of-frame incremented 0 must restore saved phase 3.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(1, 2) == 1, "Positive renderCount must not be overwritten.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(0, -1) == 0, "Unsaved (-1) must leave renderCount untouched.");
    }

    private static void TestJitTierClassification()
    {
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummySystem)) == ModLoadFastPathPatch.JitTier.UpfrontHot, "ModSystem must be UpfrontHot.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummyNpc)) == ModLoadFastPathPatch.JitTier.DeferredCombat, "ModNPC must be DeferredCombat.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummyProjectile)) == ModLoadFastPathPatch.JitTier.DeferredCombat, "ModProjectile must be DeferredCombat.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummyItem)) == ModLoadFastPathPatch.JitTier.DeferredCold, "ModItem must be DeferredCold.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(FakeParticleRenderer)) == ModLoadFastPathPatch.JitTier.UpfrontHot, "Particle helper must be UpfrontHot.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(PlainColdHelper)) == ModLoadFastPathPatch.JitTier.DeferredCold, "Plain helper must be DeferredCold.");
    }

    private static void TestGcTuningTrimClassificationAndPoolTrim()
    {
        // #35: TRIM_MEMORY_BACKGROUND (40) must be ignored during active gameplay and never critical.
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(40, inActiveGameplay: true) == GcTuningPatch.MemoryTrimAction.Ignore,
            "BACKGROUND (40) during active gameplay must be ignored.");
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(40, inActiveGameplay: false) == GcTuningPatch.MemoryTrimAction.TrimNonCritical,
            "BACKGROUND (40) when paused/menu must never be critical.");
        Assert(!GcTuningPatch.ShouldTrimPoolsForAndroidMemoryTrim(40),
            "BACKGROUND (40) should not trigger pool trim.");

        // UI_HIDDEN (20) and RUNNING_MODERATE (5) ignored.
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(20, inActiveGameplay: true) == GcTuningPatch.MemoryTrimAction.Ignore,
            "UI_HIDDEN (20) must be ignored.");
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(5, inActiveGameplay: true) == GcTuningPatch.MemoryTrimAction.Ignore,
            "RUNNING_MODERATE (5) must be ignored.");

        // #45: RUNNING_LOW (10), RUNNING_CRITICAL (15), MODERATE (60), COMPLETE (80) always trim pools.
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(10, inActiveGameplay: true) == GcTuningPatch.MemoryTrimAction.TrimNonCritical,
            "RUNNING_LOW (10) must be TrimNonCritical.");
        Assert(GcTuningPatch.ShouldTrimPoolsForAndroidMemoryTrim(10),
            "RUNNING_LOW (10) must trim pools.");
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(15, inActiveGameplay: true) == GcTuningPatch.MemoryTrimAction.TrimCritical,
            "RUNNING_CRITICAL (15) must be TrimCritical.");
        Assert(GcTuningPatch.ShouldTrimPoolsForAndroidMemoryTrim(15),
            "RUNNING_CRITICAL (15) must trim pools even during active gameplay.");
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(60, inActiveGameplay: true) == GcTuningPatch.MemoryTrimAction.TrimCritical,
            "MODERATE (60) must be TrimCritical.");
        Assert(GcTuningPatch.ClassifyAndroidMemoryTrim(80, inActiveGameplay: true) == GcTuningPatch.MemoryTrimAction.TrimCritical,
            "COMPLETE (80) must be TrimCritical.");
        Assert(GcTuningPatch.ShouldTrimPoolsForAndroidMemoryTrim(80),
            "COMPLETE (80) must trim pools.");
    }

    private static void TestGcTuningGameplayPressureCadence()
    {
        // #45: Verify elapsed-tick cadence triggers across ALL 8 initial mod-8 offsets and uint wraparound.
        uint[] initialTicks = { 0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u, uint.MaxValue - 500u };
        foreach (uint startTick in initialTicks)
        {
            uint lastGameTick = 0;
            bool hasLast = false;
            long lastMs = 0;
            long nowMs = 100_000;
            int fired = 0;

            for (int step = 0; step < 16; step++)
            {
                uint currentTick = unchecked(startTick + (uint)(step * 256));
                if (GcTuningPatch.ShouldRunGameplayMemoryPressureCheck(currentTick, ref lastGameTick, ref hasLast, nowMs, ref lastMs))
                {
                    fired++;
                }
                nowMs += 4_267; // ~256 ticks at 60 FPS
            }

            Assert(fired >= 1, $"Memory pressure guard must fire for initial GameUpdateCount offset {startTick}.");
        }
    }

    private static void TestTcpSocketTeardownFilter()
    {
        var sockEx = new SocketException(103);
        var disposedEx = new ObjectDisposedException("TcpClient");
        var wrappedIo = new IOException("aborted", sockEx);
        var plainIo = new IOException("disk full");
        var unrelated = new InvalidOperationException("bug");

        Assert(TcpSocketTeardownGuard.IsExpectedSocketTeardownException(sockEx), "SocketException is expected teardown.");
        Assert(TcpSocketTeardownGuard.IsExpectedSocketTeardownException(disposedEx), "ObjectDisposedException is expected teardown.");
        Assert(TcpSocketTeardownGuard.IsExpectedSocketTeardownException(wrappedIo), "IOException(SocketException) is expected teardown.");
        Assert(TcpSocketTeardownGuard.IsExpectedSocketTeardownException(new AggregateException(sockEx, disposedEx, wrappedIo)),
            "AggregateException of socket teardown faults must be matched.");
        Assert(!TcpSocketTeardownGuard.IsExpectedSocketTeardownException(plainIo), "Plain IOException must not be suppressed.");
        Assert(!TcpSocketTeardownGuard.IsExpectedSocketTeardownException(unrelated), "Unrelated exception must not be suppressed.");
        Assert(!TcpSocketTeardownGuard.IsExpectedSocketTeardownException(new AggregateException(sockEx, unrelated)),
            "Mixed AggregateException must not be suppressed.");
        Assert(!TcpSocketTeardownGuard.IsExpectedSocketTeardownException(null), "Null must return false.");

        Task faulted = Task.FromException(sockEx);
        TcpSocketTeardownGuard.ObserveAsyncResult(faulted);
        Assert(faulted.IsFaulted, "Faulted task observed cleanly without throwing.");
    }

    private static void TestTextureAheadConcurrentForgetAccounting()
    {
        TextureAheadPatch.ForgetForTest();
        int gen0 = TextureAheadPatch.CurrentGenerationForTest;

        // Stale generation insert must be rejected without mutating _heldBytes.
        Assert(TextureAheadPatch.TryStoreReadyForTest("a.xnb", 4096, gen0), "Current-gen insert should succeed.");
        Assert(TextureAheadPatch.HeldBytesForTest == 4096, "HeldBytes must equal 4096 after insert.");
        TextureAheadPatch.ForgetForTest();
        Assert(TextureAheadPatch.HeldBytesForTest == 0, "HeldBytes must return to 0 after Forget.");
        Assert(!TextureAheadPatch.TryStoreReadyForTest("stale.xnb", 4096, gen0), "Stale-gen insert must be rejected.");
        Assert(TextureAheadPatch.HeldBytesForTest == 0, "HeldBytes must stay 0 after stale-gen reject.");

        // Concurrent insert + consume + Forget stress test must never underflow or exceed 24 MiB.
        const long budget = 24L * 1024L * 1024L;
        int violations = 0;
        using var cts = new CancellationTokenSource();
        var tasks = new List<Task>();
        for (int w = 0; w < 4; w++)
        {
            int workerId = w;
            tasks.Add(Task.Run(() =>
            {
                for (int i = 0; i < 600 && !cts.IsCancellationRequested; i++)
                {
                    int gen = TextureAheadPatch.CurrentGenerationForTest;
                    string key = $"tex_{workerId}_{i & 31}.xnb";
                    TextureAheadPatch.TryStoreReadyForTest(key, 65536, gen);
                    long held = TextureAheadPatch.HeldBytesForTest;
                    if (held < 0 || held > budget)
                    {
                        Interlocked.Increment(ref violations);
                    }
                    if ((i & 3) == 0)
                    {
                        TextureAheadPatch.TryConsumeForTest(key);
                    }
                }
            }));
        }

        tasks.Add(Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                TextureAheadPatch.ForgetForTest();
                long held = TextureAheadPatch.HeldBytesForTest;
                if (held < 0 || held > budget)
                {
                    Interlocked.Increment(ref violations);
                }
                Thread.Yield();
            }
        }));

        Task.WaitAll(tasks.ToArray());
        TextureAheadPatch.ForgetForTest();
        Assert(violations == 0, $"TextureAhead HeldBytes violated [0..24MiB] {violations} time(s).");
        Assert(TextureAheadPatch.HeldBytesForTest == 0, $"HeldBytes must be 0 after final Forget, got {TextureAheadPatch.HeldBytesForTest}.");
        Assert(TextureAheadPatch.ReadyCountForTest == 0, "Ready dictionary must be empty after final Forget.");
    }

    private static void TestHostSessionLazyReadBuffers()
    {
        var buffers = new MessageBuffer[257];
        var clients = new RemoteClient[256];
        for (int i = 0; i < clients.Length; i++)
        {
            // Avoid Terraria.Main..cctor() inside RemoteClient..ctor() in headless unit tests.
            clients[i] = (RemoteClient)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RemoteClient));
        }
        Action<RemoteClient> headlessReset = c =>
        {
            c.IsActive = false;
            c.State = 0;
            buffers[c.Id]?.Reset();
        };

        HostSession.PrepareHostSlots(ref buffers, ref clients, hostSlotIndex: 0, maxPlayerSlots: 4, resetClient: headlessReset);

        // Only active slots [0..3] + broadcast slot 256 should be allocated when buffers start null.
        for (int i = 0; i < 4; i++)
        {
            Assert(buffers[i] is not null, $"Active slot buffer {i} must be allocated.");
        }
        Assert(buffers[256] is not null, "Broadcast slot buffer 256 must be allocated.");
        Assert(buffers[100] is null, "Unused slot buffer 100 must stay null until needed.");

        // Zero upfront ReadBuffer allocations across all 256 clients.
        for (int i = 0; i < 256; i++)
        {
            Assert(clients[i] is not null, $"Client {i} must exist.");
            Assert(clients[i].ReadBuffer is null, $"Client {i} ReadBuffer must start null.");
        }

        // Re-running PrepareHostSlots reuses existing MessageBuffer instances in place.
        MessageBuffer slot0Before = buffers[0];
        HostSession.PrepareHostSlots(ref buffers, ref clients, hostSlotIndex: 0, maxPlayerSlots: 4, resetClient: headlessReset);
        Assert(ReferenceEquals(slot0Before, buffers[0]), "Existing MessageBuffer must be reused in place.");

        // Accepting a peer lazily allocates ReadBuffer; releasing nulls it.
        HostSession.AttachAcceptedPeer(buffers, clients, slot: 1, socket: null!, resetClient: headlessReset);
        Assert(clients[1].ReadBuffer is { Length: ushort.MaxValue }, "Accepted peer must lazily allocate 64 KiB ReadBuffer.");
        Assert(clients[2].ReadBuffer is null, "Other idle slots must keep null ReadBuffer.");

        HostSession.ReleasePeerReadBuffer(clients[1]);
        Assert(clients[1].ReadBuffer is null, "Released peer ReadBuffer must be nulled.");
    }

    private static void TestThirtyFpsSpiralBreakerAndUnlimitedTargetFps()
    {
        // #48: Unlimited (0) maps to native panel ceiling (240), never stays at 60.
        Assert(FrameRate.Patcher.ResolveNativeTargetFps(0) == 240, "Unlimited cap must map to 240 Hz ceiling.");
        Assert(FrameRate.Patcher.ResolveNativeTargetFps(60) == 60, "60 FPS cap must map to 60.");
        Assert(FrameRate.Patcher.ResolveNativeTargetFps(120) == 120, "120 FPS cap must map to 120.");

        // #32: Six consecutive ~33ms frames (30-38ms) with >=2 updates and >=4ms FIFO present block must trigger breaker;
        // short 2-frame modded combat dips must NOT false-trigger Swappy resets.
        var breaker = new FrameRate.Patcher.ThirtyFpsSpiralBreaker();
        Assert(!breaker.ObservePresent(1, 16.6, 2.0), "Normal 60 FPS frame must not trigger.");
        for (int i = 0; i < 5; i++)
        {
            Assert(!breaker.ObservePresent(2, 33.3, 10.0), $"Frame {i + 1}/6 must arm counter without triggering yet.");
        }
        Assert(breaker.ObservePresent(2, 33.3, 9.8), "Sixth consecutive 30 FPS VSync-locked frame must trigger breaker.");
        // Cooldown prevents spamming resets on truly slow hardware.
        Assert(!breaker.ObservePresent(2, 33.3, 10.0), "Cooldown must suppress immediate re-trigger.");

        // Modded boss 2-frame spike (28-42ms) outside tight 30 FPS lock must not trigger.
        breaker.Reset();
        Assert(!breaker.ObservePresent(2, 29.0, 6.0), "29ms combat frame must not arm 30 FPS lock breaker.");
        Assert(!breaker.ObservePresent(2, 41.0, 6.0), "41ms combat frame must not arm 30 FPS lock breaker.");

        // TextureAhead budget must step down to 8 MiB under power-saving / aggressive GC.
        Assert(TextureAheadPatch.ResolveBudgetBytes("power-saving", "0") == 8L * 1024L * 1024L, "power-saving must cap TextureAhead at 8 MiB.");
        Assert(TextureAheadPatch.ResolveBudgetBytes("balanced", "7") == 8L * 1024L * 1024L, "aggressive GC (conserve=7) must cap TextureAhead at 8 MiB.");
        Assert(TextureAheadPatch.ResolveBudgetBytes("high", "0") == 24L * 1024L * 1024L, "high profile must keep 24 MiB TextureAhead budget.");

        // Truly CPU/GPU bound frame (presentMs < 4.0) must not false-trigger.
        breaker.Reset();
        Assert(!breaker.ObservePresent(2, 35.0, 0.8), "CPU-bound frame must not trigger breaker.");
        Assert(!breaker.ObservePresent(2, 35.0, 0.8), "Consecutive CPU-bound frames must not trigger breaker.");

        // #32 (FrameSkipMode.On): Fixed-timestep catch-up debt lives in FNA Game.accumulatedElapsedTime.
        var fakeGame = (Microsoft.Xna.Framework.Game)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(Microsoft.Xna.Framework.Game));
        var accumField = typeof(Microsoft.Xna.Framework.Game).GetField(
            "accumulatedElapsedTime",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        fakeGame.IsFixedTimeStep = true;
        accumField.SetValue(fakeGame, TimeSpan.FromMilliseconds(33.3));
        FrameRate.Patcher.ClearFixedStepCatchUpDebt(fakeGame);
        Assert((TimeSpan)accumField.GetValue(fakeGame)! == TimeSpan.Zero, "Fixed-timestep catch-up debt must be cleared.");

        fakeGame.IsFixedTimeStep = false;
        accumField.SetValue(fakeGame, TimeSpan.FromMilliseconds(33.3));
        FrameRate.Patcher.ClearFixedStepCatchUpDebt(fakeGame);
        Assert((TimeSpan)accumField.GetValue(fakeGame)! == TimeSpan.FromMilliseconds(33.3), "Non-fixed-timestep Game must leave accumulatedElapsedTime untouched.");
    }

    private static void TestFullscreenPortraitNormalization()
    {
        // #34: Inverted portrait backbuffer on landscape surface must be normalized back to landscape.
        Assert(FullscreenPresentPatch.TryNormalizePortraitBackBufferSize(722, 1567, 2848, 1312, out int w, out int h) &&
               w == 1567 && h == 722,
            "Portrait 722x1567 on landscape 2848x1312 must swap to 1567x722.");
        Assert(!FullscreenPresentPatch.TryNormalizePortraitBackBufferSize(1567, 722, 2848, 1312, out w, out h) &&
               w == 1567 && h == 722,
            "Landscape backbuffer on landscape surface must stay untouched.");
        Assert(!FullscreenPresentPatch.TryNormalizePortraitBackBufferSize(722, 1567, 1312, 2848, out w, out h) &&
               w == 722 && h == 1567,
            "Portrait backbuffer on genuine portrait surface must stay untouched.");
    }

    private static void TestRenderTargetAllSceneEdges()
    {
        // #24: sceneTile2Pos, sceneBackgroundPos, and sceneWaterPos must trigger approaching-edge when non-empty.
        var screen = new Vector2(1000f, 1000f);
        var centered = new Vector2(808f, 808f); // center = 808 + 192 = 1000
        var drifted = new Vector2(700f, 808f);  // center = 892, delta = 108 >= 192 * 0.45 (86.4)

        Assert(!RenderTargetCachePatch.IsAnyTargetApproachingEdge(
            screen, 192, centered, centered, centered, false, centered, false, centered, false),
            "All centered targets must not report approaching edge.");

        Assert(RenderTargetCachePatch.IsAnyTargetApproachingEdge(
            screen, 192, centered, drifted, centered, false, centered, false, centered, false),
            "Drifted tile2 target must report approaching edge.");

        Assert(RenderTargetCachePatch.IsAnyTargetApproachingEdge(
            screen, 192, centered, centered, centered, false, drifted, false, centered, false),
            "Non-empty drifted background target must report approaching edge.");
        Assert(!RenderTargetCachePatch.IsAnyTargetApproachingEdge(
            screen, 192, centered, centered, centered, false, drifted, true, centered, false),
            "Clean-empty background target must not force unpark.");

        Assert(RenderTargetCachePatch.IsAnyTargetApproachingEdge(
            screen, 192, centered, centered, centered, false, centered, false, drifted, false),
            "Non-empty drifted water target must report approaching edge.");
        Assert(!RenderTargetCachePatch.IsAnyTargetApproachingEdge(
            screen, 192, centered, centered, centered, false, centered, false, drifted, true),
            "Clean-empty water target must not force unpark.");
    }

    private static void TestLiquidPrepareSameTickReuse()
    {
        // #44: Same-tick/same-area/same-epoch PrepareDraw reuses prepared cache.
        var area = new Rectangle(100, 200, 120, 80);
        Assert(EngineFastPathPatch.CanReusePreparedLiquid(true, true, area, area, 500u, 500u, 7, 7, area),
            "Identical tick/area/epoch must reuse prepared liquid cache.");
        Assert(!EngineFastPathPatch.CanReusePreparedLiquid(true, true, area, area, 500u, 501u, 7, 7, area),
            "New game tick must re-prepare liquid.");
        Assert(!EngineFastPathPatch.CanReusePreparedLiquid(true, true, area, area, 500u, 500u, 7, 8, area),
            "Tile mutation epoch change must re-prepare liquid.");
        Assert(!EngineFastPathPatch.CanReusePreparedLiquid(true, true, area, new Rectangle(101, 200, 120, 80), 500u, 500u, 7, 7, area),
            "Moved drawArea must re-prepare liquid.");
    }

    private static void TestTopologyClassifierAndFlagshipPreset()
    {
        // #47: Homogeneous 8x 2.0-2.3 GHz LITTLE SoCs must NOT be classified as all-big.
        int[] littleCaps = { 1024, 1024, 1024, 1024, 1024, 1024, 1024, 1024 };
        int[] littleFreqs = { 2_300_000, 2_300_000, 2_300_000, 2_300_000, 1_800_000, 1_800_000, 1_800_000, 1_800_000 };
        Assert(!ParallelAndLockPatch.ClassifyAllBigTopology(littleCaps, littleFreqs),
            "Homogeneous all-LITTLE 2.3 GHz SoC must not be classified as all-big.");

        // Big.LITTLE flagship (SD 8 Gen 2/3) with LITTLE cluster capacity < 55% must stay big.LITTLE.
        int[] bigLittleCaps = { 380, 380, 380, 750, 750, 750, 750, 1024 };
        int[] bigLittleFreqs = { 2_016_000, 2_016_000, 2_016_000, 2_803_200, 2_803_200, 2_803_200, 2_803_200, 3_187_200 };
        Assert(!ParallelAndLockPatch.ClassifyAllBigTopology(bigLittleCaps, bigLittleFreqs),
            "big.LITTLE SD 8 Gen 2/3 with A510/A520 LITTLE cluster must stay big.LITTLE.");

        // True all-big flagship (Dimensity 9300 / SD 8 Elite) must be classified all-big.
        int[] allBigCaps = { 620, 620, 620, 620, 920, 920, 920, 1024 };
        int[] allBigFreqs = { 2_000_000, 2_000_000, 2_000_000, 2_000_000, 2_850_000, 2_850_000, 2_850_000, 3_250_000 };
        Assert(ParallelAndLockPatch.ClassifyAllBigTopology(allBigCaps, allBigFreqs),
            "All-big 3.25 GHz Dimensity 9300/SD 8 Elite must be classified all-big.");

        // #47: Flagship preset must enable BigLittleParallelTuning (zero-alloc pooled ParallelBatch).
        Assert(PerfConfig.CreateFlagshipPreset().BigLittleParallelTuning,
            "Flagship preset must enable BigLittleParallelTuning.");

        // #14: BigLittle min items parser clamps and falls back cleanly.
        Assert(ParallelAndLockPatch.ParseBigLittleMinItems(null) == ParallelAndLockPatch.MinItemsPerWorker, "Null env keeps default.");
        Assert(ParallelAndLockPatch.ParseBigLittleMinItems("64") == 64, "Explicit A/B override 64 parses cleanly.");
        Assert(ParallelAndLockPatch.ComputeTunedWorkerCount(160, 8, false, isAllBigOverride: true) == 3, "All-big fans out 160 items across 3 workers.");
        Assert(ParallelAndLockPatch.ComputeTunedWorkerCount(160, 8, false, isAllBigOverride: false, bigLittleMinItemsOverride: 4096) == 1, "big.LITTLE default keeps 160 items inline.");
    }

    private static void TestDeferredCombatJitPacing()
    {
        // #23: DeferredCombat keeps warming gently during gameplay instead of pausing forever.
        Assert(ModLoadFastPathPatch.ComputeDeferredJitPace(0, 100, inGameMenu: false, isModLoaderLoading: false, isGamePaused: false)
               == ModLoadFastPathPatch.DeferredJitPace.Throttle,
            "Combat methods must continue in Throttle pace during gameplay.");
        Assert(ModLoadFastPathPatch.ComputeDeferredJitPace(100, 100, inGameMenu: false, isModLoaderLoading: false, isGamePaused: false)
               == ModLoadFastPathPatch.DeferredJitPace.Pause,
            "Cold methods past combatCount must pause during active gameplay.");
        Assert(ModLoadFastPathPatch.ComputeDeferredJitPace(100, 100, inGameMenu: true, isModLoaderLoading: false, isGamePaused: false)
               == ModLoadFastPathPatch.DeferredJitPace.Full,
            "Menu runs at Full background pace.");
        Assert(ModLoadFastPathPatch.ComputeDeferredJitPace(0, 100, inGameMenu: true, isModLoaderLoading: true, isGamePaused: false)
               == ModLoadFastPathPatch.DeferredJitPace.Pause,
            "ModLoader loading must pause deferred trickle.");
    }

    private static void TestShaderWarmupBudgetAndVulkanCacheThreshold()
    {
        // #37: Budget helper stops immediately at frameBudgetMs, skipRequested, or cap.
        Assert(ShaderWarmupPatch.HasWarmupBudgetRemaining(10, 45, 0, 10, true, false), "Within budget must continue.");
        Assert(!ShaderWarmupPatch.HasWarmupBudgetRemaining(45, 45, 0, 10, true, false), "Elapsed >= frameBudgetMs must yield.");
        Assert(!ShaderWarmupPatch.HasWarmupBudgetRemaining(5, 45, 0, 10, true, true), "Orbit skip request must yield.");

        // #54: Vulkan warm-cache threshold matches SDL3 256 KiB ceiling and scales down for small packs.
        Assert(ShaderWarmupPatch.ComputeMinWarmVulkanCacheBytes(0) == 16L * 1024L, "Vanilla floor must be 16 KiB.");
        TestShaderWarmupVertexInputInspection();
        Assert(ShaderWarmupPatch.ComputeMinWarmVulkanCacheBytes(5) == 64L * 1024L, "Small pack floor must be 64 KiB.");
        Assert(ShaderWarmupPatch.ComputeMinWarmVulkanCacheBytes(40) == 256L * 1024L, "Large pack ceiling must match SDL3 256 KiB.");

        string tmpPath = Path.Combine(Path.GetTempPath(), $"vk_cache_test_{Guid.NewGuid():N}.bin");
        try
        {
            byte[] valid = new byte[32 * 1024];
            BitConverter.TryWriteBytes(valid.AsSpan(0, 4), ShaderWarmupPatch.ExpectedVulkanCacheMagic);
            BitConverter.TryWriteBytes(valid.AsSpan(4, 4), 2u);
            File.WriteAllBytes(tmpPath, valid);
            Assert(ShaderWarmupPatch.IsWarmVulkanCacheFile(tmpPath, 16 * 1024, ShaderWarmupPatch.ExpectedVulkanCacheMagic, 2u),
                "Valid 32 KiB VKPC v2 cache must pass vanilla threshold.");
            Assert(!ShaderWarmupPatch.IsWarmVulkanCacheFile(tmpPath, 64 * 1024, ShaderWarmupPatch.ExpectedVulkanCacheMagic, 2u),
                "32 KiB cache below 64 KiB threshold must fail.");

            BitConverter.TryWriteBytes(valid.AsSpan(4, 4), 1u);
            File.WriteAllBytes(tmpPath, valid);
            Assert(!ShaderWarmupPatch.IsWarmVulkanCacheFile(tmpPath, 16 * 1024, ShaderWarmupPatch.ExpectedVulkanCacheMagic, 2u),
                "VKPC v1 cache must fail minVersion=2 check.");
        }
        finally
        {
            try { File.Delete(tmpPath); } catch { }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static IntPtr IdentityParseData(IntPtr shader) => shader;

    private static unsafe void TestShaderWarmupVertexInputInspection()
    {
        Assert(ShaderWarmupPatch.InspectMojoEffectPointer(IntPtr.Zero) == ShaderWarmupPatch.VertexInputCompat.Incompatible,
            "Null effectData must be treated as incompatible on Vulkan.");

        static ShaderWarmupPatch.VertexInputCompat InspectWithAttrs(int symType, (int Usage, int Index)[] attrs)
        {
            ShaderWarmupPatch.NativeMojoAttribute* nativeAttrs = stackalloc ShaderWarmupPatch.NativeMojoAttribute[Math.Max(1, attrs.Length)];
            for (int i = 0; i < attrs.Length; i++)
            {
                nativeAttrs[i] = new ShaderWarmupPatch.NativeMojoAttribute { usage = attrs[i].Usage, index = attrs[i].Index };
            }

            var pd = new ShaderWarmupPatch.NativeMojoParseData
            {
                attribute_count = attrs.Length,
                attributes = attrs.Length > 0 ? (IntPtr)nativeAttrs : IntPtr.Zero,
            };
            var obj = new ShaderWarmupPatch.NativeMojoEffectShader
            {
                type = symType,
                is_preshader = 0,
                shader = (IntPtr)(&pd),
            };
            var fx = new ShaderWarmupPatch.NativeMojoEffect
            {
                object_count = 1,
                objects = (IntPtr)(&obj),
                ctx = new ShaderWarmupPatch.NativeMojoEffectShaderContext
                {
                    getParseData = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)(&IdentityParseData),
                },
            };
            return ShaderWarmupPatch.InspectMojoEffectPointer((IntPtr)(&fx));
        }

        // Pixel-only shader (like ParticleLibrary/Shape or SpriteBatch shaders): safe with default VS + WarmupTriangle.
        Assert(InspectWithAttrs(15, new[] { (5, 0), (10, 0) }) == ShaderWarmupPatch.VertexInputCompat.StandardWithTexCoord,
            "Pixel-only effect must classify as StandardWithTexCoord.");
        // Standard custom VS (POSITION0, COLOR0, TEXCOORD0): safe with WarmupTriangle, not WarmupColorTriangle.
        Assert(InspectWithAttrs(16, new[] { (0, 0), (10, 0), (5, 0) }) == ShaderWarmupPatch.VertexInputCompat.StandardWithTexCoord,
            "Standard VS with TEXCOORD0 must classify as StandardWithTexCoord.");
        // Position+Color-only trail VS: safe with both WarmupTriangle and WarmupColorTriangle.
        Assert(InspectWithAttrs(16, new[] { (0, 0), (10, 0) }) == ShaderWarmupPatch.VertexInputCompat.PositionColorOnly,
            "Position+Color VS must classify as PositionColorOnly.");
        // ParticleLibrary InstancedParticle (NORMAL0, NORMAL1, COLOR0, POSITION0, TEXCOORD0): must skip on Vulkan!
        Assert(InspectWithAttrs(16, new[] { (3, 0), (3, 1), (10, 0), (0, 0), (5, 0) }) == ShaderWarmupPatch.VertexInputCompat.Incompatible,
            "InstancedParticle custom NORMAL attributes must classify as Incompatible.");
        // ParticleLibrary Particle (COLOR1, NORMAL0..2): must skip on Vulkan!
        Assert(InspectWithAttrs(16, new[] { (0, 0), (10, 0), (10, 1), (3, 0) }) == ShaderWarmupPatch.VertexInputCompat.Incompatible,
            "Custom COLOR1/NORMAL attributes must classify as Incompatible.");
    }

    private static void TestBackgroundDimensionGuard()
    {
        // #20: Ensure backgroundHeight[2] and half-size background slots are populated cleanly.
        int[] widths = new int[300];
        int[] heights = new int[300];
        WorldRenderFastPathPatch.ApplyLoadedBackgroundDimensions(2, 160, 96, widths, heights);
        Assert(widths[2] == 160 && heights[2] == 96, "Slot 2 dimensions must be populated from loaded texture.");

        // Existing positive values must not be overwritten.
        WorldRenderFastPathPatch.ApplyLoadedBackgroundDimensions(2, 320, 192, widths, heights);
        Assert(widths[2] == 160 && heights[2] == 96, "Positive slot 2 dimensions must stay unchanged.");

        // Half-size background IDs (e.g. 219) follow vanilla /2 rule.
        WorldRenderFastPathPatch.ApplyLoadedBackgroundDimensions(219, 320, 192, widths, heights);
        Assert(widths[219] == 160 && heights[219] == 96, "Slot 219 dimensions must be halved.");
    }

    private static void TestDrawMurderAuroraScratch()
    {
        Assert(DrawMurderAuroraScratchPatch.Install(PerfConfig.CreateDefault()).Count == 0,
            "Aurora must respect the disabled pooling flag.");

        var method = typeof(Terraria.Main).GetMethod("DrawMurderAurora",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Projectile) }, null)!;

        void CheckCopy(Action<ILContext>? change = null)
        {
            using var copy = new MonoMod.Utils.DynamicMethodDefinition(method);
            using var context = new ILContext(copy.Definition);
            context.Invoke(il =>
            {
                var ops = il.Instrs;
                var locals = il.Body.Variables;
                if (change is not null)
                {
                    change(il);
                    var before = ops.Select(i => (i.OpCode, i.Operand)).ToArray();
                    var types = locals.Select(v => v.VariableType).ToArray();
                    Assert(!DrawMurderAuroraScratchPatch.TryApply(il), "Unexpected Aurora IL must be rejected.");
                    Assert(before.SequenceEqual(ops.Select(i => (i.OpCode, i.Operand))) &&
                        types.SequenceEqual(locals.Select(v => v.VariableType)), "Rejected IL must remain untouched.");
                    return;
                }

                Assert(ops.Count(i => i.OpCode == OpCodes.Newarr) == 5, "Expected five Aurora scratch arrays.");
                Assert(DrawMurderAuroraScratchPatch.TryApply(il), "Supported Aurora IL should match.");
                Assert(!locals.Any(v => v.VariableType.FullName == "System.Single[]") &&
                    !ops.Any(i => i.OpCode.Code is Code.Newarr or Code.Ldelem_R4 or Code.Stelem_R4 or Code.Ldelema),
                    "Scratch arrays and their accesses should be gone.");
                Assert(!ops.Any(i => i.MatchCall(typeof(Math), nameof(Math.Pow))) &&
                    ops.Count(i => i.MatchCall(typeof(Math), nameof(Math.Sin))) == 2 &&
                    ops.Count(i => i.MatchCall(typeof(Terraria.Main), "EntitySpriteDraw")) == 1,
                    "Only the unused fade calculation should be removed.");
            });
        }

        CheckCopy();
        CheckCopy(il => il.Instrs.Last(i => i.OpCode == OpCodes.Newarr).Previous.Operand = (sbyte)14);
        CheckCopy(il => il.Instrs.First(i => i.OpCode == OpCodes.Ldelem_R4).Previous.Operand = il.Body.Variables[9]);
        CheckCopy(il => il.Instrs.Single(i => i.MatchLdcR8(2)).Operand = 3d);
        CheckCopy(il => il.Instrs.Last(i => i.MatchLdcI4(15)).Operand = (sbyte)14);
        CheckCopy(il =>
        {
            // An extra use could make the previously unused fade observable.
            var fade = il.Instrs.Where(i => i.OpCode == OpCodes.Newarr).ElementAt(3).Next.Operand;
            var cursor = new ILCursor(il) { Index = il.Instrs.Count - 1 };
            cursor.Emit(OpCodes.Ldloc, (VariableDefinition)fade);
            cursor.Emit(OpCodes.Pop);
        });
    }

    private static void TestRenderTargetPerPhaseDirtyAndMpCache()
    {
        // #21: Clearing dirty mask on renderCount=0 must NOT clear pending PhaseWallsMask (phase 1).
        int mask = RenderTargetCachePatch.ComputeEmptyTransitionDirtyMask(
            waterCleanEmpty: false,
            bgCleanEmpty: false,
            wallCleanEmpty: true,
            blackCleanEmpty: false,
            hasTiles: false,
            hasWalls: true,
            hasLiquid: false,
            isAboveSurface: true);
        Assert(mask == RenderTargetCachePatch.PhaseWallsMask, "Wall transition must set PhaseWallsMask.");

        mask = RenderTargetCachePatch.ClearRenderedPhase(mask, renderCount: 0);
        Assert(mask == RenderTargetCachePatch.PhaseWallsMask, "Rendering phase 0 (Tiles) must not clear PhaseWallsMask.");
        mask = RenderTargetCachePatch.ClearRenderedPhase(mask, renderCount: 2);
        Assert(mask == RenderTargetCachePatch.PhaseWallsMask, "Rendering phase 2 (Bg/Water) must not clear PhaseWallsMask.");
        mask = RenderTargetCachePatch.ClearRenderedPhase(mask, renderCount: 1);
        Assert(mask == 0, "Rendering phase 1 (Walls) must clear PhaseWallsMask.");

        // #22: MP client tile scan cache must respect mutation epoch and bounded TTL despite Liquid.numLiquid == 0.
        Assert(RenderTargetCachePatch.CanReuseViewportTileScanCache(true, 0, 5, 5, netMode: 1, numLiquid: 0, 100u, 110u),
            "MP client within TTL and matching epoch can reuse scan cache.");
        Assert(!RenderTargetCachePatch.CanReuseViewportTileScanCache(true, 0, 5, 6, netMode: 1, numLiquid: 0, 100u, 101u),
            "MP client epoch bump must invalidate scan cache immediately.");
        Assert(!RenderTargetCachePatch.CanReuseViewportTileScanCache(true, 0, 5, 5, netMode: 1, numLiquid: 0, 100u, 120u),
            "MP client scan cache must expire after TTL even when Liquid.numLiquid == 0.");
        Assert(RenderTargetCachePatch.CanReuseViewportTileScanCache(true, 0, 5, 5, netMode: 0, numLiquid: 0, 100u, 110u),
            "SP dry scan cache stays valid inside the bounded TTL.");
        Assert(!RenderTargetCachePatch.CanReuseViewportTileScanCache(true, 0, 5, 5, netMode: 0, numLiquid: 0, 100u, 120u),
            "SP dry scan cache expires so direct tile edits become visible.");
        Assert(!RenderTargetCachePatch.CanReuseViewportTileScanCache(true, 0, 5, 5, netMode: 0, numLiquid: 3, 100u, 101u),
            "SP active liquids must invalidate dry scan cache.");
    }

    private static void TestMpLiquidScanAndAdjTilesCache()
    {
        // #22: MP message classification & liquid scan cache rules.
        Assert(EngineFastPathPatch.IsMpTileOrLiquidMutationMessage(MessageID.LiquidUpdate, out bool liq) && liq,
            "LiquidUpdate (48) must trigger liquid mutation.");
        Assert(EngineFastPathPatch.IsMpTileOrLiquidMutationMessage(MessageID.TileSection, out liq) && liq,
            "TileSection (10) must trigger liquid+tile mutation.");
        Assert(EngineFastPathPatch.IsMpTileOrLiquidMutationMessage(MessageID.PaintWall, out liq) && !liq,
            "PaintWall (64) must trigger non-liquid tile mutation.");
        Assert(!EngineFastPathPatch.IsMpTileOrLiquidMutationMessage(MessageID.SyncPlayer, out _),
            "Unrelated SyncPlayer message must not trigger tile mutation.");

        var area = new Rectangle(10, 20, 80, 50);
        Assert(EngineFastPathPatch.CanReuseLiquidScanCache(true, area, area, 500u, 500u, 3, 3, true, netMode: 1, numLiquid: 0),
            "Same-tick MP reuse keeps Sunken Sea dedup active when epoch matches.");
        Assert(!EngineFastPathPatch.CanReuseLiquidScanCache(true, area, area, 500u, 500u, 3, 4, true, netMode: 1, numLiquid: 0),
            "Mid-tick liquid epoch bump must invalidate same-tick scan cache.");
        Assert(!EngineFastPathPatch.CanReuseLiquidScanCache(true, area, area, 500u, 501u, 3, 3, false, netMode: 1, numLiquid: 0),
            "MP client must not reuse cross-tick dry scan cache based on Liquid.numLiquid == 0.");
        Assert(EngineFastPathPatch.CanReuseLiquidScanCache(true, area, area, 500u, 505u, 3, 3, false, netMode: 0, numLiquid: 0),
            "SP dry scan cache can reuse across ticks when Liquid.numLiquid == 0.");

        // #26: Player.AdjTiles cache invalidates on biome flags, liquid epoch, active liquid, or inventory open.
        Assert(EngineFastPathPatch.CanReuseAdjTilesCache(true, false, 1, 1, 2, 2, 50, 50, 60, 60, false, false, 0, 0, 0, 100u, 110u),
            "Matching AdjTiles key must reuse cache.");
        Assert(!EngineFastPathPatch.CanReuseAdjTilesCache(true, false, 1, 1, 2, 3, 50, 50, 60, 60, false, false, 0, 0, 0, 100u, 101u),
            "Liquid epoch bump must invalidate AdjTiles cache.");
        Assert(!EngineFastPathPatch.CanReuseAdjTilesCache(true, false, 1, 1, 2, 2, 50, 50, 60, 60, false, false, 0, 2, 0, 100u, 101u),
            "ZoneGraveyard/ZoneSnow change must invalidate AdjTiles cache.");
        Assert(!EngineFastPathPatch.CanReuseAdjTilesCache(true, false, 1, 1, 2, 2, 50, 50, 60, 60, false, false, 0, 0, 1, 100u, 101u),
            "Active Liquid.numLiquid > 0 must invalidate AdjTiles cache.");
    }

    private static void TestZoomedItemCullBounds()
    {
        // #30: Zoomed-out view (zoom=0.5) must expand item cull bounds beyond unzoomed screenWidth/screenHeight.
        EntityAndLightingFastPathPatch.ComputeZoomedItemCullBounds(
            new Vector2(1000f, 500f), 800, 400, null, null, new Vector2(0.5f, 0.5f), 256f,
            out float minX, out float minY, out float maxX, out float maxY);
        // extraX = 800 * (2 - 1) * 0.5 = 400 -> minX = 1000 - 400 - 256 = 344, maxX = 1800 + 400 + 256 = 2456
        Assert(MathF.Abs(minX - 344f) < 0.01f && MathF.Abs(maxX - 2456f) < 0.01f,
            $"Zoom 0.5 X bounds must expand to [344, 2456], got [{minX}, {maxX}].");
        Assert(MathF.Abs(minY - 44f) < 0.01f && MathF.Abs(maxY - 1356f) < 0.01f,
            $"Zoom 0.5 Y bounds must expand to [44, 1356], got [{minY}, {maxY}].");
    }

    private static void TestTileStreamingVelocityRestoreGuard()
    {
        // #28: Do not overwrite knockback, grapple, death, or teleport velocity on PostUpdate.
        var pos = new Vector2(100f, 200f);
        Assert(MultiplayerPerfPatch.ShouldRestoreHeldVelocity(true, false, false, true, Vector2.Zero, pos, pos),
            "Normal held stationary player should restore velocity.");
        Assert(!MultiplayerPerfPatch.ShouldRestoreHeldVelocity(true, false, false, true, new Vector2(8f, -4f), pos, pos),
            "Knockback/grapple velocity change must not be overwritten.");
        Assert(!MultiplayerPerfPatch.ShouldRestoreHeldVelocity(true, false, false, true, Vector2.Zero, new Vector2(400f, 200f), pos),
            "Teleported player must not have pre-freeze velocity restored.");
        Assert(!MultiplayerPerfPatch.ShouldRestoreHeldVelocity(true, true, false, true, Vector2.Zero, pos, pos),
            "Dead player must not have pre-freeze velocity restored.");
    }

    private static void TestTouchInputFallbackHardwareMouseGuard()
    {
        // #38: Android must not latch hardware mouse from raw FNA Mouse.GetState() drift/scroll when nativeHardwareInputActive == false.
        Assert(!TouchInputPatch.ShouldAcceptFallbackHardwareMouse(isAndroid: true, nativeHardwareInputActive: false, hwAnyButton: false, hwMoved: true, hwScrolled: true),
            "Android without native hardware device must reject fallback mouse move/scroll.");
        Assert(TouchInputPatch.ShouldAcceptFallbackHardwareMouse(isAndroid: true, nativeHardwareInputActive: true, hwAnyButton: false, hwMoved: false, hwScrolled: true),
            "Android with active native hardware device accepts mouse scroll.");
        Assert(TouchInputPatch.ShouldAcceptFallbackHardwareMouse(isAndroid: false, nativeHardwareInputActive: false, hwAnyButton: false, hwMoved: true, hwScrolled: false),
            "Non-Android desktop preserves fallback mouse detection.");
    }

    private static void TestWaveDParticleTelemetryCleanupsAndPresets()
    {
        // #15: Pre-update dust cull skips zero dust, throttles low dust to every 4th tick, runs every tick under load.
        Assert(!ParticleBudgetPatch.ShouldRunPreUpdateDustCull(prevActiveDust: 0, limit: 2000, gameUpdateCount: 0u),
            "Zero previous active dust should skip pre-update cull scan.");
        Assert(ParticleBudgetPatch.ShouldRunPreUpdateDustCull(prevActiveDust: 20, limit: 2000, gameUpdateCount: 4u),
            "Low active dust runs pre-update cull on mod-4 ticks.");
        Assert(!ParticleBudgetPatch.ShouldRunPreUpdateDustCull(prevActiveDust: 20, limit: 2000, gameUpdateCount: 5u),
            "Low active dust skips pre-update cull on non-mod-4 ticks.");
        Assert(ParticleBudgetPatch.ShouldRunPreUpdateDustCull(prevActiveDust: 1000, limit: 2000, gameUpdateCount: 5u),
            "High active dust (>= limit/2) must cull every tick.");

        // #31: Clean-empty mask formatting for [MobilePerfStats].
        Assert(RenderTargetCachePatch.FormatCleanEmptyMask(0) == "0", "Empty mask 0 formats as '0'.");
        Assert(RenderTargetCachePatch.FormatCleanEmptyMask(1) == "w", "Wall-only mask formats as 'w'.");
        Assert(RenderTargetCachePatch.FormatCleanEmptyMask(5) == "wl", "Wall+liquid mask formats as 'wl'.");
        Assert(RenderTargetCachePatch.FormatCleanEmptyMask(15) == "wblk", "All-empty mask formats as 'wblk'.");

        // #61.4: ModLoader.Load exit restores GameplayInterruptible instead of leaving MODE_CONTENT.
        var (loadingDone, modeDone) = AdpfPatch.ResolveGameStateAfterModLoadExit(remainingLoadingDepth: 0);
        Assert(!loadingDone && modeDone == AndroidGameStateMode.GameplayInterruptible,
            "ModLoader.Load exit with depth 0 must restore non-loading GameplayInterruptible.");
        var (stillLoading, modeLoading) = AdpfPatch.ResolveGameStateAfterModLoadExit(remainingLoadingDepth: 1);
        Assert(stillLoading && modeLoading == AndroidGameStateMode.GameplayInterruptible,
            "ModLoader.Load exit with active world load must keep loading=true in GameplayInterruptible.");

        // #61.5: SmartCursor exclusion includes Gravedigger's Shovel (4711).
        var shovel = new Item { type = 4711, damage = 12, stack = 1, createTile = -1, tileWand = -1 };
        Assert(!UiAndInventoryFastPathPatch.IsPureCombatWeaponForSmartCursor(shovel),
            "Gravedigger's Shovel (4711) must not be treated as a pure combat weapon.");

        // #61.7: FrameStatistics phase hooks only install when diagnostics are explicitly enabled.
        Assert(!FrameStatistics.ShouldInstallPhaseHooks(_ => null),
            "Phase hooks must stay off when no diagnostics env var is set.");
        Assert(FrameStatistics.ShouldInstallPhaseHooks(k => k == "TML_RENDER_DIAGNOSTICS" ? "1" : null),
            "TML_RENDER_DIAGNOSTICS=1 must enable phase hooks.");
        Assert(FrameStatistics.ShouldInstallPhaseHooks(k => k == "TML_VULKAN_DIAGNOSTICS" ? "1" : null),
            "TML_VULKAN_DIAGNOSTICS=1 must enable phase hooks.");
        Assert(FrameStatistics.ShouldInstallPhaseHooks(k => k == "TML_PERF_PHASE_STATS" ? "true" : null),
            "TML_PERF_PHASE_STATS=true must enable phase hooks.");

        // #63: Rebalanced Low / Mid / Flagship PerfConfig presets.
        PerfConfig low = PerfConfig.CreateLowPreset();
        Assert(!low.BackgroundXnbPreload && !low.ReplayEntityDraws && !low.SplitTicks && !low.BlurLightInBackground && low.WeakPcMode,
            "Low preset must disable background XNB preload / high-FPS-only features and enable WeakPcMode.");
        Assert(low.RenderTargetCadence == 3 && low.LightingUpdateBudget == 2,
            "Low preset must retain RenderTargetCadence=3 and LightingUpdateBudget=2.");

        PerfConfig mid = PerfConfig.CreateRecommendedPreset();
        Assert(mid.RenderTargetCadence == 2 && mid.BigLittleParallelTuning,
            "Mid (recommended) preset must use RenderTargetCadence=2 and BigLittleParallelTuning=true.");

        PerfConfig flagship = PerfConfig.CreateFlagshipPreset();
        Assert(flagship.BigLittleParallelTuning && flagship.OffscreenDustCulling && flagship.OffscreenGoreCulling &&
               flagship.ThermalAutoStepDown && flagship.EffectiveThermalStepDownMode == PerfConfig.ThermalModeLight,
            "Flagship preset must enable offscreen dust/gore culling, light thermal step-down, and BigLittleParallelTuning.");
    }

    private static void TestReentrantTextureDisposeGuard()
    {
        var first = new object();
        var second = new object();
        Assert(LazyTexturesPatch.TryEnterTextureDispose(first),
            "Initial Texture.Dispose entry must be allowed.");
        try
        {
            Assert(!LazyTexturesPatch.TryEnterTextureDispose(first),
                "Re-entrant Texture.Dispose on the same texture must be blocked.");
            Assert(LazyTexturesPatch.TryEnterTextureDispose(second),
                "Nested Texture.Dispose on a different texture must remain allowed.");
            LazyTexturesPatch.ExitTextureDispose(second);
        }
        finally
        {
            LazyTexturesPatch.ExitTextureDispose(first);
        }

        Assert(LazyTexturesPatch.TryEnterTextureDispose(first),
            "Texture.Dispose entry must reset after outer disposal exits.");
        LazyTexturesPatch.ExitTextureDispose(first);
    }

    private static void TestPresentBackendLabel()
    {
        Assert(FullscreenPresentPatch.ResolvePresentBackendLabel(isEgl: true, openGlDriverEnv: null) == "EGL",
            "Native EGL surface must report EGL.");
        Assert(FullscreenPresentPatch.ResolvePresentBackendLabel(isEgl: false, openGlDriverEnv: "angle") == "ANGLE",
            "Plugin ANGLE without libEGL.so surface must report ANGLE, not SDL_GPU.");
        Assert(FullscreenPresentPatch.ResolvePresentBackendLabel(isEgl: false, openGlDriverEnv: null) == "SDL_GPU",
            "Vulkan SDL_GPU without FNA3D_OPENGL_DRIVER must report SDL_GPU.");
    }

    private static void TestLightweightHostingLootAndSpawnGuards()
    {
        const int maxItems = 400;
        const int maxPlayers = 255;

        // H1: Instanced personal loot bags must never broadcast world-item updates/ownership to guests.
        Assert(HostInteractionPatches.ShouldSuppressInstancedItemBroadcast(MessageID.SyncItem, 0, maxItems, isInstanced: true),
            "SyncItem must be suppressed for host instanced loot bags.");
        Assert(HostInteractionPatches.ShouldSuppressInstancedItemBroadcast(MessageID.ItemOwner, 0, maxItems, isInstanced: true),
            "ItemOwner must be suppressed for host instanced loot bags.");
        Assert(HostInteractionPatches.ShouldSuppressInstancedItemBroadcast(MessageID.SyncItemsWithShimmer, 0, maxItems, isInstanced: true),
            "SyncItemsWithShimmer must be suppressed for host instanced loot bags.");
        Assert(!HostInteractionPatches.ShouldSuppressInstancedItemBroadcast(MessageID.InstancedItem, 0, maxItems, isInstanced: true),
            "InstancedItem itself must NOT be suppressed so guests still receive their own bags.");
        Assert(!HostInteractionPatches.ShouldSuppressInstancedItemBroadcast(MessageID.SyncItem, 0, maxItems, isInstanced: false),
            "Regular non-instanced world items must still broadcast SyncItem.");
        Assert(!HostInteractionPatches.ShouldSuppressInstancedItemBroadcast(MessageID.SyncItem, -1, maxItems, isInstanced: true),
            "Negative item index must not be treated as a valid instanced item.");

        // H5: Boss summon playerIndex bounds validation.
        Assert(HostInteractionPatches.IsValidSpawnPlayerIndex(0, maxPlayers),
            "Player index 0 must be valid.");
        Assert(!HostInteractionPatches.IsValidSpawnPlayerIndex(-1, maxPlayers),
            "Negative player index must be rejected.");
        Assert(!HostInteractionPatches.IsValidSpawnPlayerIndex(maxPlayers, maxPlayers),
            "Out-of-range player index must be rejected.");

        // H4: Pending accept queue cap must stay bounded.
        int maxAccepts = HostTransport.MaxPendingAccepts;
        Assert(maxAccepts > 0 && maxAccepts <= 64,
            "HostTransport.MaxPendingAccepts must be a sane positive cap.");
    }

    private static void TestZoomOutRenderTargetAndDrawGuards()
    {
        Assert(!RenderTargetCachePatch.HasZoomOrRangeChanged(Vector2.One, Vector2.One, 192, 192),
            "Unchanged zoom and offScreenRange must not trigger RT invalidation.");
        Assert(RenderTargetCachePatch.HasZoomOrRangeChanged(new Vector2(0.5f, 0.5f), Vector2.One, 192, 192),
            "Zooming out must trigger RT cache invalidation.");
        Assert(RenderTargetCachePatch.HasZoomOrRangeChanged(Vector2.One, Vector2.One, 405, 192),
            "Changing offScreenRange (BetterZoom InitTargets) must trigger RT cache invalidation.");

        // Z5: Zooming out shrinks the remaining RT buffer margin, waking round-robin earlier without firing while stationary.
        var zoomScreen = new Vector2(1000f, 1000f);
        var zoomOrigin = new Vector2(550f, 550f); // center = 1000 for offScreenRange=450
        var slightDrift = new Vector2(1070f, 1000f); // dx=70: safe at 1.0x (limit 202.5), exceeds 0.75x zoomed margin (130*0.45=58.5)
        Assert(!RenderTargetCachePatch.IsApproachingEdge(slightDrift, zoomOrigin, 450, 0.45f, 1f, 1f, 1920, 1080),
            "70px drift at 1.0x zoom must remain inside 450px offScreenRange.");
        Assert(RenderTargetCachePatch.IsApproachingEdge(slightDrift, zoomOrigin, 450, 0.45f, 0.75f, 0.75f, 1920, 1080),
            "70px drift at 0.75x zoom must trigger approaching-edge due to zoomed-out viewport half-extent.");
        var zoomOrigin192 = new Vector2(808f, 808f); // center = 1000 for offScreenRange=192
        Assert(!RenderTargetCachePatch.IsApproachingEdge(zoomScreen, zoomOrigin192, 192, 0.45f, 0.5f, 0.5f, 1920, 1080),
            "Stationary camera under extreme zoom-out must not trigger constant rebuilds.");
        Assert(RenderTargetCachePatch.IsApproachingEdge(new Vector2(1003f, 1000f), zoomOrigin192, 192, 0.45f, 0.5f, 0.5f, 1920, 1080),
            "Moving camera when zoomed-out extent exceeds offScreenRange must wake round-robin immediately.");

        int xStart = -25, xEnd = 6420, yStart = -10, yEnd = 1850;
        WorldRenderFastPathPatch.ClampTileDrawRange(ref xStart, ref xEnd, ref yStart, ref yEnd, 6400, 1800, border: 1);
        Assert(xStart == 1 && xEnd == 6399 && yStart == 1 && yEnd == 1799,
            "Negative BetterZoom overdraw near world borders must clamp inside [1, maxTiles-1].");

        // C1: Critical Android memory trim (TRIM_MEMORY_RUNNING_CRITICAL / >=MODERATE) must compact even during active gameplay.
        Assert(GcTuningPatch.ShouldCompactOnAndroidMemoryTrim(GcTuningPatch.MemoryTrimAction.TrimCritical, safeToCompact: false),
            "TrimCritical must run compacting Gen2+LOH collect even in active gameplay to avert LMKD OOM.");
        Assert(!GcTuningPatch.ShouldCompactOnAndroidMemoryTrim(GcTuningPatch.MemoryTrimAction.TrimNonCritical, safeToCompact: false),
            "Non-critical trim during gameplay must remain non-compacting.");
    }

    private static void TestDoDrawBackBufferRestoreBeforeClear()
    {
        MethodInfo? doDraw = typeof(Terraria.Main).GetMethod(
            "DoDraw", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, [typeof(GameTime)], null);
        Assert(doDraw is not null, "Terraria.Main.DoDraw(GameTime) must exist.");

        int matchedSites = -1;
        using (new ILHook(doDraw!, il =>
        {
            matchedSites = RenderTargetCachePatch.TryPatchDoDrawBackBufferRestore(il);
        }))
        {
            Assert(matchedSites == 1, $"Expected exactly 1 GraphicsDevice.Clear(Color.Black) restore site in Main.DoDraw, got {matchedSites}.");
        }

        Assert(LightingBudgetPatch.NeedsBackBufferRestore(0) && !LightingBudgetPatch.NeedsBackBufferRestore(2),
            "Only lighting without cadence must own a second-path backbuffer hook.");
        using var copy = new MonoMod.Utils.DynamicMethodDefinition(doDraw!);
        using var context = new ILContext(copy.Definition);
        context.Invoke(il =>
        {
            Assert(RenderTargetCachePatch.TryPatchDoDrawBackBufferRestore(il) == 1 &&
                RenderTargetCachePatch.BackBufferRestoreStatus == "on", "Restore match should be logged separately.");
            Assert(RenderTargetCachePatch.TryPatchDoDrawBackBufferRestore(il) == 0 &&
                RenderTargetCachePatch.BackBufferRestoreStatus == "off", "An unmatched restore must clear the previous diagnostic.");
        });
        RenderTargetCachePatch.EnsureBackBufferBound(null);
    }

    private static void TestCalamityParticleSnapshotConcurrentClear()
    {
        var blendDict = new Dictionary<BlendState, List<object>>
        {
            [BlendState.Additive] = new() { new object(), new object() },
            [BlendState.AlphaBlend] = new() { new object() },
            [BlendState.NonPremultiplied] = new()
        };
        var snapshot = new List<(BlendState Blend, System.Collections.IList List)>(4);
        Assert(CalamityPerfPatch.TrySnapshotBlendLists(blendDict, snapshot), "Non-empty blend dictionary must snapshot.");
        Assert(snapshot.Count == 2, $"Expected 2 non-empty blend entries in snapshot, got {snapshot.Count}.");

        var shaderDict = new Dictionary<Effect, Dictionary<BlendState, List<object>>>
        {
            [(Effect)RuntimeHelpers.GetUninitializedObject(typeof(Effect))] = new()
            {
                [BlendState.Additive] = new() { new object() },
                [BlendState.AlphaBlend] = new()
            }
        };
        var shaderSnapshot = new List<(Effect Effect, BlendState Blend, System.Collections.IList List)>(4);
        Assert(CalamityPerfPatch.TrySnapshotShaderLists(shaderDict, shaderSnapshot), "Nested shader dictionary must snapshot.");
        Assert(shaderSnapshot.Count == 1, $"Expected 1 non-empty shader blend entry, got {shaderSnapshot.Count}.");

        var effect = shaderSnapshot[0].Effect;
        var invalidInner = new System.Collections.Hashtable { [effect] = new InvalidatedBucket { [BlendState.Additive] = new object() } };
        Assert(!CalamityPerfPatch.TrySnapshotShaderLists(invalidInner, shaderSnapshot) && shaderSnapshot.Count == 0,
            "A nested dictionary invalidation must discard the partial shader snapshot.");
        var inner = shaderDict[effect];
        using var started = new ManualResetEventSlim();

        // Race TrySnapshotBlendLists against concurrent Clear/Add both synchronized and unsynchronized.
        using var cts = new CancellationTokenSource();
        Exception? readerError = null;
        Task writer = Task.Run(() =>
        {
            var listA = new List<object> { new object() };
            var listB = new List<object> { new object() };
            int iter = 0;
            while (!cts.IsCancellationRequested)
            {
                started.Set();
                if ((iter++ & 1) == 0)
                {
                    CalamityPerfPatch.RunWithParticleSyncLock(() =>
                    {
                        shaderDict.Clear();
                        inner.Clear();
                        inner[BlendState.Additive] = listA;
                        shaderDict[effect] = inner;
                        blendDict.Clear();
                        blendDict[BlendState.Additive] = listA;
                        blendDict[BlendState.AlphaBlend] = listB;
                    });
                }
                else
                {
                    // Simulate an external unsynchronized Clear() as well to exercise InvalidOperationException fallback.
                    inner.Clear();
                    shaderDict.Clear();
                    inner[BlendState.AlphaBlend] = listB;
                    shaderDict[effect] = inner;
                    blendDict.Clear();
                    blendDict[BlendState.Additive] = listA;
                }
            }
        });

        try
        {
            started.Wait();
            for (int i = 0; i < 4000; i++)
            {
                CalamityPerfPatch.TrySnapshotShaderLists(shaderDict, shaderSnapshot);
                CalamityPerfPatch.TrySnapshotBlendLists(blendDict, snapshot);
            }
        }
        catch (Exception ex)
        {
            readerError = ex;
        }
        finally
        {
            cts.Cancel();
            writer.Wait();
        }

        Assert(readerError is null, $"Blend and nested shader snapshots must survive concurrent Clear(): {readerError?.Message}");
    }

    private static void TestParticleAndDrawGuards()
    {
        using var copy = new MonoMod.Utils.DynamicMethodDefinition(typeof(Dust).GetMethod(nameof(Dust.NewDust))!);
        using var context = new ILContext(copy.Definition);
        context.Invoke(il => Assert(ParticleBudgetPatch.TryPatchDustViewport(il), "Match the vanilla NewDust rectangle check."));
        Assert(ParticleBudgetPatch.AcceptDustViewport(false, Vector2.Zero, 1) &&
            !ParticleBudgetPatch.AcceptDustViewport(false, Vector2.One, 1), "Dummy dust must bypass both viewport checks.");
        Assert(ParticleBudgetPatch.AcceptDustViewport(false, Vector2.One, DustID.Count) &&
            ParticleBudgetPatch.GetDustCullMargin(DustID.Count) == ParticleBudgetPatch.SpecialDustCullMargin,
            "Modded dust uses the extended viewport.");
        var dusts = new Dust[6001];
        dusts[5999] = new Dust { active = true };
        dusts[6000] = new Dust { active = true };
        foreach (int cap in new[] { 600, 2000, 3500 })
        {
            int observed = -1, spawned = 0;
            bool counted = false;
            Assert(!ParticleBudgetPatch.IsDustBudgetFull(dusts, cap, ref observed, ref spawned, ref counted) &&
                observed == 1, "Count the last real dust slot and skip the dummy.");
            spawned = cap - 1;
            Assert(ParticleBudgetPatch.IsDustBudgetFull(dusts, cap, ref observed, ref spawned, ref counted),
                $"Burst must stop at {cap} active particles.");
            counted = false;
            Assert(!ParticleBudgetPatch.IsDustBudgetFull(dusts, cap, ref observed, ref spawned, ref counted),
                "Reclaim inactive slots on the next tick.");
        }
        Assert(ParallelAndLockPatch.ComputeEffectiveProjectileDrawMargin(1f, 0) == 480 &&
            ParallelAndLockPatch.ComputeEffectiveProjectileDrawMargin(1.5f, 480) == 720 &&
            ParallelAndLockPatch.ComputeEffectiveProjectileDrawMargin(1f, 900) == 900, "Respect fluff, floor and scale.");
        Assert(!ParallelAndLockPatch.OverridesProjectileDraw(typeof(DummyProjectile)) &&
            ParallelAndLockPatch.OverridesProjectileDraw(typeof(BeamProjectile)), "Only real PreDraw overrides bypass culling.");
        Assert(!EntityReplayPatch.CanReplaySpriteCount(0) && EntityReplayPatch.CanReplaySpriteCount(2),
            "Empty draws retry, ordinary sprite draws replay.");
        Assert(EntityReplayPatch.HasTrail([Vector2.One]) && !EntityReplayPatch.HasTrail([Vector2.Zero]),
            "Manually populated trails do not depend on a trailing mode.");
        var particles = new System.Collections.ArrayList { new object(), new object() };
        var snapshot = new System.Collections.ArrayList();
        LuminancePerfPatch.CopyParticleBucket(particles, snapshot);
        particles.Clear();
        Assert(snapshot.Count == 2, "World unload cannot invalidate the copied particle entries.");
        LuminancePerfPatch.CopyParticleBucket(particles, snapshot);
        Assert(snapshot.Count == 0, "Reused particle buckets must discard the previous frame.");
        Assert(ParallelAndLockPatch.ShouldDelegateLight(false, true, 1) &&
            !ParallelAndLockPatch.ShouldDelegateLight(false, true, 0), "Liquid light depends only on liquid amount.");
    }

    private static void TestPatchCallSites()
    {
        // Inspect the compiled hooks without creating a GPU context on the test host.
        static string[] Calls(Type owner, string name, Type? receiver = null)
        {
            var method = owner.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            using var body = new MonoMod.Utils.DynamicMethodDefinition(method);
            return body.Definition.Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.MethodReference>()
                .Where(m => receiver is null || m.DeclaringType.FullName == receiver.FullName).Select(m => m.Name).ToArray();
        }

        var capture = typeof(DecoupledWorldScalePatch);
        var end = Calls(capture, "OnEndCapture");
        Assert(Calls(capture, "OnBeginCapture").Contains("IsSceneCapture") &&
            Array.IndexOf(end, "ResolveWorld") >= 0 && Array.IndexOf(end, "ResolveWorld") < Array.LastIndexOf(end, "Invoke"),
            "Always populate the scene target before downstream EndCapture hooks.");
        var promote = Calls(capture, "PromoteForMrt");
        Assert(promote.Contains("get_VertexTextures") && promote.Contains("get_VertexSamplerStates") &&
            promote.Contains("SetVertexBuffers") && promote.Contains("set_Indices"), "Restore the MRT caller's vertex and texture bindings.");
        Assert(Calls(capture, "OnSetRenderTargets").Contains("PromoteForMrt") &&
            promote.Contains("ResolveWorld") &&
            Calls(capture, "OnApplyPass").Count(s => s == "SetValue") == 2,
            "Promote a mixed MRT to native and restore the original screen-size uniform after upload.");
        using var filters = new MonoMod.Utils.DynamicMethodDefinition(typeof(LuminancePerfPatch).GetMethod("OnApplyScreenFilters", PrivateStatic)!);
        Assert(filters.Definition.Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.FieldReference>()
                .Last(f => f.DeclaringType.FullName == typeof(BlendState).FullName).Name == "Opaque",
            "Luminance must replace, not double-blend, the final filter output.");
        Assert(Calls(typeof(AssetMemoryPatch), "EnsureHookClone").Contains("WriteLine"),
            "IL clone reconstruction failures must be diagnosable.");
        Assert(Calls(typeof(MultiplayerPerfPatch), "OnWeakPcProjectile").Contains("IsOrdinaryRemoteAttack") &&
            Calls(typeof(MultiplayerPerfPatch), "OnHideOtherProjDraw").Contains("IsOrdinaryRemoteAttack") &&
            !Calls(typeof(MultiplayerPerfPatch), "InstallWeakPcMode").Contains("OnWeakPcPlayer"),
            "Weak PC and hide share projectile exclusions and never skip a remote player update.");
        Assert(Calls(typeof(TextAndUiFastPathPatch), "GetUiTextSnippets").Contains("get_ActiveCulture") &&
            Calls(typeof(TextAndUiFastPathPatch), "OnGetStringSize").Contains("get_ActiveCulture"),
            "The outer text caches must also invalidate item snippets after a language change.");
        var water = Calls(typeof(EngineFastPathPatch), "OnWaterShaderPreDraw", typeof(GraphicsDevice));
        Assert(water.Count(n => n == "Clear") == 2 && water.Contains("GetRenderTargets") && water.Contains("SetRenderTargets"),
            "A dry frame must clear both distortion targets and restore the previous bindings.");
        var warmup = Calls(typeof(ShaderWarmupPatch), "StepWarmup");
        Assert(warmup.Contains("get_VertexTextures") && warmup.Contains("get_VertexSamplerStates") &&
            warmup.Contains("get_LastAppliedPass"), "Warmup must restore vertex state and the caller's pass.");
        var raster = Calls(typeof(GpuBandwidthFastPathPatch), "TryFastSkipApplyState");
        Assert(raster.Contains("get_ScissorRectangle") && raster.Contains("DeviceRenderTargetBindingsRef") &&
            raster.Contains("get_Viewport"), "Raster reuse must check scissor, target identity and viewport.");
        var pixel = Calls(typeof(LuminancePerfPatch), "DrawPixelLayerIfNonEmpty");
        Assert(pixel.Contains("get_IsDisposed") && pixel.Contains("get_IsContentLost") && pixel.Contains("End"),
            "Validate pixel targets and close the batch.");
        var samplers = Calls(typeof(LazyTexturesPatch), "PreResolveSamplers");
        Assert(samplers.Contains("get_VertexTextures") && samplers.Contains("ModifiedVertexSamplersRef") &&
            samplers.Count(s => s == "Bind") == 2, "Resolve both vertex and pixel samplers before native binding.");
        var publish = typeof(LazyTexturesPatch).GetMethod("TryDefer", BindingFlags.NonPublic | BindingFlags.Static,
            null, [typeof(Mod), typeof(string)], null)!;
        using var body = new MonoMod.Utils.DynamicMethodDefinition(publish);
        var calls = body.Definition.Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.MethodReference>()
            .Select(m => m.Name).ToList();
        Assert(calls.IndexOf("set_Item") >= 0 && calls.IndexOf("set_Item") < calls.IndexOf("SetAssetWaitFast") &&
            calls.IndexOf("SetAssetWaitFast") < calls.IndexOf("SubmitLoadedContentFast"),
            "Register a stand-in and its wait callback before publication.");
        Assert(Calls(typeof(ParticleBudgetPatch), "IsGoreVisible").Contains("get_AABBRectangle"),
            "Gore culling must use tML texture frame and scale bounds.");
        Assert(Calls(typeof(EntityAndLightingFastPathPatch), "TryFastDrawProjectiles").Count(n => n == "DrawOneProjectile") == 1,
            "Dyed and undyed projectiles share a single draw loop.");
    }

    private static void TestVisualStateAndReplay()
    {
        var a = (LiquidRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LiquidRenderer));
        var b = (LiquidRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LiquidRenderer));
        EngineFastPathPatch.VisibilityFor(a).Normal = false;
        EngineFastPathPatch.VisibilityFor(a).Shimmer = false;
        Assert(!EngineFastPathPatch.VisibilityFor(a).Shimmer && EngineFastPathPatch.VisibilityFor(b).Normal &&
            EngineFastPathPatch.VisibilityFor(b).Shimmer, "Dry skips must not leak across liquid renderers.");
        Assert(WorldRenderFastPathPatch.BlocksLiquidBehind(false, true, SlopeType.Solid, false) &&
            !WorldRenderFastPathPatch.BlocksLiquidBehind(false, true, SlopeType.Solid, true),
            "Only a full water-blocking tile can hide liquid.");
        var pass = (EffectPass)RuntimeHelpers.GetUninitializedObject(typeof(EffectPass));
        GpuBandwidthFastPathPatch.RecordEffectPass(pass);
        Assert(ReferenceEquals(pass, GpuBandwidthFastPathPatch.LastAppliedPass), "Track the actual FNA pass for warmup restore.");
        GpuBandwidthFastPathPatch.OnWorldUnload();
        Assert(GpuBandwidthFastPathPatch.LastAppliedPass is null, "Release shader references on world unload.");
        Assert(ShaderWarmupPatch.PixelSlots == 16 && ShaderWarmupPatch.VertexSlots == 4, "Save every FNA sampler slot.");
        var texCtor = typeof(TextureCollection).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(int), typeof(bool[])], null)!;
        var sampCtor = typeof(SamplerStateCollection).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(int), typeof(bool[])], null)!;
        var maliVertexTex = (TextureCollection)texCtor.Invoke([0, new bool[4]]);
        var maliVertexSamp = (SamplerStateCollection)sampCtor.Invoke([0, new bool[4]]);
        var pixelTex = (TextureCollection)texCtor.Invoke([16, new bool[16]]);
        var shortSamp = (SamplerStateCollection)sampCtor.Invoke([8, new bool[16]]);
        Assert(ShaderWarmupPatch.BoundSlotCount(maliVertexTex, maliVertexSamp, ShaderWarmupPatch.VertexSlots) == 0 &&
            ShaderWarmupPatch.TextureSlotCount(maliVertexTex, ShaderWarmupPatch.VertexSlots) == 0 &&
            ShaderWarmupPatch.BoundSlotCount(pixelTex, shortSamp, ShaderWarmupPatch.PixelSlots) == 8 &&
            ShaderWarmupPatch.BoundSlotCount(null, shortSamp, ShaderWarmupPatch.PixelSlots) == 0,
            "Clamp texture/sampler slot counts to backing array bounds (Mali GLES has 0 vertex texture slots).");
        Assert(EntityAndLightingFastPathPatch.OverridesWorldDraw(typeof(BeamItem)) &&
            !EntityAndLightingFastPathPatch.OverridesWorldDraw(typeof(DummyItem)), "Only custom world draws protect loot beams.");
        Rectangle areas = EntityAndLightingFastPathPatch.UnionLightAreas(
            EntityAndLightingFastPathPatch.UnionLightAreas(new Rectangle(0, 0, 8, 8), new Rectangle(300, 300, 20, 20)),
            new Rectangle(-400, -400, 60, 60));
        Assert(areas.Contains(307, 303) && areas.Contains(-392, -359) && areas.Contains(0, 0) &&
            EntityAndLightingFastPathPatch.ShouldRejectLight(1000, 1000, Vector3.One, areas),
            "Active, working and live lights survive while distant lights are rejected.");
        Assert(SimulationAndWorldFastPathPatch.CanSkipSurfaceSky(1000, 10, 0) &&
            !SimulationAndWorldFastPathPatch.CanSkipSurfaceSky(1000, 10, 1), "An active sky must draw underground.");
        var clip = new Rectangle(0, 0, 40, 40);
        var scissor = new Rectangle(20, 0, 40, 40);
        Assert(UiAndInventoryFastPathPatch.ClipChildren(clip, false, scissor) == clip &&
            UiAndInventoryFastPathPatch.ClipChildren(clip, true, scissor).Width == 20, "Ignore a disabled stale scissor.");
        Assert(EntityReplayPatch.DustViewMatches(Vector2.Zero, Vector2.One, Vector2.Zero, Vector2.One) &&
            !EntityReplayPatch.DustViewMatches(Vector2.Zero, Vector2.One, Vector2.One, Vector2.One) &&
            !EntityReplayPatch.DustViewMatches(Vector2.Zero, Vector2.One, Vector2.Zero, Vector2.One * 2),
            "Camera pan or zoom must invalidate dust replay.");
        var closed = new List<object>();
        try
        {
            HighFpsFramePatch.CloseBegunInterpolators(["old", "broken", "begun", "unstarted"], [0, 1, 1, 1], 1, 3, item =>
            {
                closed.Add(item);
                if (Equals(item, "broken")) throw new InvalidOperationException();
            });
        }
        catch (InvalidOperationException) { }
        Assert(closed.SequenceEqual(new object[] { "broken", "begun" }), "Close every begun interpolator once even when one throws.");
    }

    private static void TestModEffectLifetimes()
    {
        var particles = new System.Collections.ArrayList { "dead", "spawn", "tail" };
        var nested = new System.Collections.ArrayList { "child" };
        var steps = new List<object>();
        LuminancePerfPatch.UpdateMetaballs("outer", particles, (owner, particle) =>
        {
            steps.Add(particle);
            if (Equals(particle, "spawn"))
            {
                particles.Add("new");
                LuminancePerfPatch.UpdateMetaballs("inner", nested, (m, _) => Equals(m, "inner"));
            }
            return Equals(owner, "outer") && Equals(particle, "dead");
        });
        Assert(nested.Count == 0 && steps.SequenceEqual(new object[] { "dead", "spawn", "tail" }) &&
            particles.Cast<object>().SequenceEqual(new object[] { "spawn", "tail", "new" }),
            "Preserve appended metaballs and owner identity across recursive updates.");
        var leases = new System.Collections.ArrayList();
        using var first = new MemoryStream();
        try
        {
            ModPackFixesCalamity.TryRestoreLayers(leases, 2, i => i == 0 ? first : throw new InvalidOperationException());
        }
        catch (InvalidOperationException) { }
        Assert(leases.Count == 0 && !first.CanWrite, "A partial target restore must roll back.");
        Assert(ModPackFixesCalamity.TryRestoreLayers(leases, 2, _ => new object()) && leases.Count == 2,
            "Retry a transient target failure without a mod reload.");
        Assert(!ModPackFixesOtherMods.StarsDialogueAlreadyArchived(true, "NewDialogueCategory", 42),
            "Unknown dialogue categories must reach the mod.");
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var filter = typeof(NoxusBossPerfPatch).GetField("_cachedCosmicWaterFilter", flags)!;
        var lastRead = typeof(NoxusBossPerfPatch).GetField("_tileTargetLastReadTick", flags)!;
        filter.SetValue(null, new object());
        lastRead.SetValue(null, 999u);
        NoxusBossPerfPatch.OnWorldUnload();
        Assert(filter.GetValue(null) is null && (uint)lastRead.GetValue(null)! == 0,
            "World unload must release the cosmic water filter and stale demand ticks.");
    }

    private static void TestSurfaceRecovery()
    {
        var bridge = DispatchProxy.Create<IAndroidBridge, DisplayBridge>();
        FullscreenPresentPatch.ResetCachedSurfaceState();
        static bool Lost(out int w, out int h) { w = h = 0; return false; }
        static bool Present(out int w, out int h) { w = 1920; h = 1080; return true; }
        Assert(FullscreenPresentPatch.TryResolveSurfaceSize(bridge, true, 0, Lost, out _, out _, out bool egl, out _) && !egl,
            "A missing EGL surface can use Android bounds.");
        Assert(FullscreenPresentPatch.TryResolveSurfaceSize(bridge, true, 17, Present, out int width, out _, out egl, out _) &&
            egl && width == 1920, "Retry EGL after one transient surface loss.");
        FullscreenPresentPatch.InvalidateSurface(null, EventArgs.Empty);
        Assert(FullscreenPresentPatch.TryResolveSurfaceSize(bridge, true, 18, Lost, out width, out _, out egl, out _) &&
            !egl && width == 1280, "A window or focus event must invalidate cached EGL bounds immediately.");
        FullscreenPresentPatch.ResetCachedSurfaceState();
    }

    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;

    private static T Fixture<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }

    private static void TestWorldCaptureSafety()
    {
        var scene = Fixture<FilterManager>();
        var screen = Fixture<RenderTarget2D>();
        var other = Fixture<RenderTarget2D>();
        Assert(DecoupledWorldScalePatch.IsSceneCapture(scene, scene, screen, screen) &&
            !DecoupledWorldScalePatch.IsSceneCapture(scene, scene, other, screen) &&
            !DecoupledWorldScalePatch.IsSceneCapture(Fixture<FilterManager>(), scene, screen, screen) &&
            !DecoupledWorldScalePatch.IsSceneCapture(scene, scene, null, null), "Only the actual scene and target qualify.");
        RenderTargetBinding[] bindings = [new(other), new(screen)];
        Assert(DecoupledWorldScalePatch.IncludesScreen(bindings, screen) &&
            DecoupledWorldScalePatch.IncludesScreen(bindings, other) &&
            !DecoupledWorldScalePatch.IncludesScreen([new(other)], screen) &&
            bindings[0].RenderTarget == other && bindings[1].RenderTarget == screen,
            "MRT detection must inspect secondary slots without mutating the caller.");
        var world = Fixture<RenderTarget2D>();
        typeof(Texture2D).GetProperty("Width")!.SetValue(world, 960);
        typeof(Texture2D).GetProperty("Height")!.SetValue(world, 540);
        RenderTargetBinding[] saved = [new(other), new(world)];
        var native = DecoupledWorldScalePatch.MatchMrtSize(saved, screen, world);
        Assert(native[1].RenderTarget == screen && saved[1].RenderTarget == world,
            "A saved world binding must return to native size alongside native attachments.");
        typeof(Texture2D).GetProperty("Width")!.SetValue(other, 960);
        typeof(Texture2D).GetProperty("Height")!.SetValue(other, 540);
        var scaled = DecoupledWorldScalePatch.MatchMrtSize(bindings, screen, world);
        Assert(scaled[1].RenderTarget == world && bindings[1].RenderTarget == screen &&
            DecoupledWorldScalePatch.MatchMrtSize(scaled, screen, world) == scaled,
            "Already matching MRT sets require no new array.");
        Assert(DecoupledWorldScalePatch.UsesNativeScreenSize(new(1920, 1080), 1920, 1080) &&
            !DecoupledWorldScalePatch.UsesNativeScreenSize(new(960, 540), 1920, 1080) &&
            !DecoupledWorldScalePatch.UsesNativeScreenSize(new(1920, 720), 1920, 1080),
            "Do not rescale a zoomed or custom shader size.");
        var restored = DecoupledWorldScalePatch.MapLogicalViewportToWorld(
            new Viewport(0, 0, 2400, 1602) { MinDepth = 0.1f, MaxDepth = 0.9f }, 2400, 1602, 1080, 720);
        Assert(restored.X == 0 && restored.Y == 0 && restored.Width == 1080 && restored.Height == 720 &&
            restored.MinDepth == 0.1f && restored.MaxDepth == 0.9f,
            "Restoring a native logical viewport during world capture must map back to exact world target bounds.");
        var subRect = DecoupledWorldScalePatch.MapLogicalViewportToWorld(
            new Viewport(240, 160, 1200, 801), 2400, 1602, 1080, 720);
        Assert(subRect.X == 108 && subRect.Y == 72 && subRect.Width == 540 && subRect.Height == 360,
            "Sub-viewports written in logical native coordinates must scale cleanly into world target bounds.");
        var clamped = DecoupledWorldScalePatch.MapLogicalViewportToWorld(
            new Viewport(2399, 1601, 500, 500), 2400, 1602, 1080, 720);
        Assert(clamped.X >= 0 && clamped.Y >= 0 && clamped.Width >= 1 && clamped.Height >= 1 &&
            clamped.X + clamped.Width <= 1080 && clamped.Y + clamped.Height <= 720,
            "Mapped viewports must stay strictly within world target bounds.");
    }

    private static void TestFrameStatisticsHistory()
    {
        FrameStatistics.Unpublish();
        Assert(FrameStatistics.CopyRecentHistory(null) == 0 && FrameStatistics.CopyRecentHistory(Array.Empty<float>()) == 0,
            "Null or empty destination must return zero samples.");
        for (int i = 1; i <= 260; i++) FrameStatistics.RecordHistorySample(i);
        FrameStatistics.RecordHistorySample(float.NaN);
        FrameStatistics.RecordHistorySample(-5f);
        var full = new float[256];
        Assert(FrameStatistics.CopyRecentHistory(full) == 256 && full[0] == 5f && full[255] == 260f,
            "Frame history ring buffer must keep the latest 256 valid samples in chronological order.");
        var tail = new float[4];
        Assert(FrameStatistics.CopyRecentHistory(tail) == 4 && tail[0] == 257f && tail[3] == 260f,
            "Smaller destination must receive the newest samples.");
        FrameStatistics.Unpublish();
        Assert(FrameStatistics.CopyRecentHistory(full) == 0,
            "Unpublish must clear frame-time history.");
    }

    private static void TestTechniqueSwitch()
    {
        // FNA's public CurrentTechnique setter calls the native renderer. Populate
        // the same managed fields without requiring a graphics context.
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var effect = Fixture<Effect>();
        var parameters = Fixture<EffectParameterCollection>();
        typeof(EffectParameterCollection).GetField("elements", fields)!.SetValue(parameters, new List<EffectParameter>());
        typeof(Effect).GetProperty("Parameters")!.SetValue(effect, parameters);
        var technique = typeof(Effect).GetField("INTERNAL_currentTechnique", fields)!;

        EffectPass Switch(string name)
        {
            var pass = Fixture<EffectPass>();
            typeof(EffectPass).GetProperty("Name")!.SetValue(pass, name);
            var passes = Fixture<EffectPassCollection>();
            typeof(EffectPassCollection).GetField("singleItem", fields)!.SetValue(passes, pass);
            var current = Fixture<EffectTechnique>();
            typeof(EffectTechnique).GetProperty("Passes")!.SetValue(current, passes);
            technique.SetValue(effect, current);
            return pass;
        }

        var first = Switch("AutoloadPass");
        var slots = new LuminancePerfPatch.EffectParamSlotCache(effect);
        Assert(slots.GetPass(null) == first, "Resolve the initial default pass.");
        var second = Switch("AutoloadPass");
        Assert(slots.GetPass(null) == second && slots.GetPass("AutoloadPass") == second,
            "A same-named pass from the old technique cannot be reused.");
        var named = Switch("Other");
        Assert(slots.GetPass(null) is null && slots.GetPass("Other") == named,
            "Named passes follow the current technique and preserve default fallback.");
    }

    private static void TestMultiplayerGuards()
    {
        int ticks = 0;
        for (int i = 0; i < 30; i++)
            Assert(MultiplayerPerfPatch.TryHoldForTiles(true, ref ticks), "Briefly wait for tile delivery.");
        for (int i = 0; i < 2000; i++)
            if (MultiplayerPerfPatch.TryHoldForTiles(true, ref ticks)) throw new Exception("Tile hold rearmed during one gap.");
        Assert(ticks == 30 && !MultiplayerPerfPatch.TryHoldForTiles(false, ref ticks) && ticks == 0 &&
            MultiplayerPerfPatch.TryHoldForTiles(true, ref ticks), "Only a fresh gap gets a new hold budget.");

        Player[] players = [Fixture<Player>(), Fixture<Player>()];
        players[0].active = players[1].active = true;
        var p = Fixture<Projectile>();
        p.active = p.friendly = true;
        p.owner = 0;
        p.whoAmI = 5;
        p.damage = 10;
        p.type = ProjectileID.WoodenArrowFriendly;
        p.aiStyle = 1;
        bool Ordinary() => MultiplayerPerfPatch.IsOrdinaryRemoteAttack(p, 1, players);
        Assert(Ordinary(), "An ordinary remote arrow remains eligible for optimization.");
        foreach (int ai in new[] { -1, 0, 7, 13, 15, 19, 20, 61, 75, 84, 99, 165 })
        {
            p.aiStyle = ai;
            Assert(!Ordinary(), $"Keep custom, held and tethered projectile AI {ai}.");
        }
        p.aiStyle = 1;
        foreach (string flag in new[] { "npcProj", "trap", "minion", "sentry", "bobber", "hostile" })
        {
            var field = typeof(Projectile).GetField(flag)!;
            field.SetValue(p, true);
            Assert(!Ordinary(), $"Preserve projectile flagged {flag} even when owner is zero.");
            field.SetValue(p, false);
        }
        p.extraUpdates = 10;
        Assert(!Ordinary(), "Do not throttle rapidly traversing beams with basic AI.");
        p.extraUpdates = 0;
        players[0].heldProj = 5;
        Assert(!Ordinary(), "The remote held weapon stays visible.");
        players[0].heldProj = -1;
        players[0].hostile = players[1].hostile = true;
        Assert(!Ordinary(), "PvP remains authoritative.");
        players[0].hostile = false;
        p.type = ProjectileID.Count;
        Assert(!Ordinary(), "A mod projectile may draw well beyond its hitbox.");
        p.type = ProjectileID.WoodenArrowFriendly;
        p.owner = 1;
        Assert(!Ordinary(), "The local player's attacks are never skipped.");
    }

    private static void TestModCacheIsolation()
    {
        Assert(typeof(ModPackFixesCalamity).GetMethod("ApplyOverhaulEmptyAmmoItem", PrivateStatic) is null &&
            typeof(ModPackFixesOtherMods).GetMethod("ApplyThrowerAllowedMods", PrivateStatic) is null,
            "Keep the original per-instance ammo and allowed-mod constructors.");
        Assert(typeof(ModPackFixesOtherMods).GetMethod("ApplyOmniSwingCache", PrivateStatic) is null,
            "Do not replace per-item and live config evaluation with a type-only OmniSwing hook.");
        int[] ids = [2, 7];
        ((int[])ModPackFixesOtherMods.CopyConstantIds(ids))[1] = 0;
        var list = new List<int>(ids);
        ((List<int>)ModPackFixesOtherMods.CopyConstantIds(list)).Clear();
        Assert(ids[1] == 7 && list.Count == 2, "Mutating one constant getter result must not alter its template.");
        var slots = new List<int>();
        ModPackFixesOtherMods.ListSetOrAppend(slots, 3, 9);
        ModPackFixesOtherMods.ListSetOrAppend(slots, 1, 4);
        ModPackFixesOtherMods.ListSetOrAppend(slots, 4, 11);
        Assert(slots.SequenceEqual(new[] { 0, 4, 0, 9, 11 }), "Out-of-order sync must preserve sparse indices.");
        var sky = typeof(ModPackFixesOtherMods).GetField("_skyCloudLastTs", PrivateStatic)!;
        sky.SetValue(null, 123L);
        ModPackFixesOtherMods.OnWorldUnload();
        Assert((long)sky.GetValue(null)! == 0, "World unload resets the cloud clock.");

        var tags = new TextAndUiFastPathPatch.ItemTagTemplates();
        var culture = Fixture<GameCulture>();
        var original = new Item { type = 2, stack = 3 };
        Assert(tags.Get("2", "s3", culture) is null, "An unseen item tag must parse normally.");
        tags.Remember("2", "s3", original);
        original.stack = 5;
        var first = tags.Get("2", "s3", culture)!;
        Assert(first.stack == 3 && first != original, "The first snippet cannot alter the stored template.");
        first.stack = 10;
        Assert(tags.Get("2", "s3", culture)!.stack == 3 &&
            tags.Get("2", "s3", Fixture<GameCulture>()) is null, "Each tag owns its item and culture changes invalidate templates.");

        var queue = new Queue<object>();
        queue.Enqueue(new object());
        var drain = typeof(CalamityPerfPatch).GetMethod("DrainSpawnQueue", PrivateStatic)!;
        bool threw = false;
        try
        {
            Action<object, bool, int> fail = (_, _, _) => throw new InvalidOperationException("spawn");
            drain.Invoke(null, [new Dictionary<int, Queue<object>> { [1] = queue }, false, fail]);
        }
        catch (TargetInvocationException e) when (e.InnerException?.Message == "spawn") { threw = true; }
        var scratch = (List<object>)typeof(CalamityPerfPatch).GetField("DeadCollectionCleanupScratch", PrivateStatic)!.GetValue(null)!;
        Assert(threw && queue.Count == 0 && scratch.Count == 0, "A throwing particle spawn cannot retain scratch references.");
    }

    private sealed class VaultOverride
    {
        public static bool LoadenContent => true;
        public static List<VaultOverride> UniversalInstances { get; } = new();
        public static Dictionary<int, Dictionary<Type, VaultOverride>> ByID { get; } = new();
        public bool CanOverride() => true;
        public bool CanLoadLocalization => false;
        public LocalizedText DisplayName => null!;
        public void ModifyName(Item item, ref string name) => name = "name";
        public void ModifyAffixName(Item item, ref string name) => name = "affix";
    }

    private sealed class TileOnlyVaultOverride
    {
        public static Dictionary<int, Dictionary<Type, TileOnlyVaultOverride>> ByID { get; } = new();
    }

    private sealed class BadUniversalVaultOverride
    {
        public static int UniversalInstances => 0;
        public static Dictionary<int, Dictionary<Type, BadUniversalVaultOverride>> ByID { get; } = new();
    }

    private static void TestOverrideDispatch()
    {
        var overrides = ModPackFixesInnoVault.OverrideTypes.Of(typeof(VaultOverride), () => 8, requireUniversal: true);
        Assert(overrides is not null, "ItemOverride-like type with UniversalInstances and ByID must bind.");
        Assert(!overrides!.Has(2), "An empty override registry may reject an unknown ID.");
        VaultOverride.UniversalInstances.Add(new());
        try
        {
            Assert(overrides.Has(2) && overrides.Has(2, 0, typeof(VaultOverride).GetMethod("ModifyName")!),
                "Both fast rejects must honor universal overrides even after a negative lookup.");
            Assert(ModPackFixesInnoVault.NameWalker<VaultOverride>.Bind(typeof(VaultOverride), typeof(VaultOverride)),
                "Bind the InnoVault fixture.");
            ModPackFixesInnoVault.NameWalker<VaultOverride>.BindOrig(typeof(Func<Item, string>), true);
            var item = new Item { type = 2 };
            item.SetNameOverride("previous");
            Func<Item, string> read = i => i.Name;
            Assert(ModPackFixesInnoVault.NameWalker<VaultOverride>.AffixName(read, item) == "affix" &&
                item.Name == "previous", "Use universal ModifyAffixName and restore the previous name.");
            Func<Item, string> fail = _ => throw new InvalidOperationException("format");
            bool threw = false;
            try { ModPackFixesInnoVault.NameWalker<VaultOverride>.AffixName(fail, item); }
            catch (InvalidOperationException e) when (e.Message == "format") { threw = true; }
            Assert(threw && item.Name == "previous", "Throwing affix formatters cannot leak the temporary name.");
        }
        finally
        {
            VaultOverride.UniversalInstances.Clear();
            ModPackFixesInnoVault.NameWalker<VaultOverride>.Clear();
        }

        // TileOverride registers TargetID == -2 into ByID directly and has no UniversalInstances.
        Assert(ModPackFixesInnoVault.OverrideTypes.Of(typeof(TileOnlyVaultOverride), () => 8, requireUniversal: true) is null,
            "ItemOverride-style callers requiring UniversalInstances must still fail closed when it is absent.");
        var tileOverrides = ModPackFixesInnoVault.OverrideTypes.Of(typeof(TileOnlyVaultOverride), () => 8, requireUniversal: false);
        Assert(tileOverrides is not null,
            "TileOverride-style callers without UniversalInstances must bind ByID fast reject.");
        try
        {
            Assert(!tileOverrides!.Has(3), "Unregistered tile ID must fast-reject.");
            TileOnlyVaultOverride.ByID[3] = new Dictionary<Type, TileOnlyVaultOverride> { [typeof(TileOnlyVaultOverride)] = new() };
            Assert(tileOverrides.Has(3) && !tileOverrides.Has(4),
                "TileOverride fast reject must rebuild when ByID grows and match registered IDs.");
        }
        finally
        {
            TileOnlyVaultOverride.ByID.Clear();
        }

        Assert(ModPackFixesInnoVault.OverrideTypes.Of(typeof(BadUniversalVaultOverride), () => 8, requireUniversal: false) is null,
            "Non-ICollection UniversalInstances property must fail closed even when universal is optional.");

        var optionalWithUniversal = ModPackFixesInnoVault.OverrideTypes.Of(typeof(VaultOverride), () => 8, requireUniversal: false);
        Assert(optionalWithUniversal is not null && !optionalWithUniversal!.Has(2),
            "Optional universal lookup must still bind UniversalInstances when present.");
        VaultOverride.UniversalInstances.Add(new());
        try
        {
            Assert(optionalWithUniversal!.Has(2),
                "Optional universal lookup must honor UniversalInstances if a future TileOverride adds it.");
        }
        finally
        {
            VaultOverride.UniversalInstances.Clear();
        }
    }

    private static void TestFrameState()
    {
        var item = new Item { type = ItemID.Count, stack = 1, damage = 10, createTile = -1, tileWand = -1 };
        Assert(!UiAndInventoryFastPathPatch.IsPureCombatWeaponForSmartCursor(item), "Modded tools keep smart targeting.");
        var player = Fixture<Player>();
        var head = new EngineFastPathPatch.MapHeadCacheKey(player, Color.White);
        foreach (string field in new[] { "beard", "faceFlower", "cBeard", "cFaceFlower" })
        {
            var slot = typeof(Player).GetField(field)!;
            slot.SetValue(player, 1);
            Assert(!head.Equals(new EngineFastPathPatch.MapHeadCacheKey(player, Color.White)), $"Map head must refresh {field}.");
            slot.SetValue(player, 0);
        }

        NPC[] npcs = new NPC[4];
        int hint = 0;
        Assert(!EngineFastPathPatch.HasActiveNpc(npcs, 5, ref hint), "Do not fabricate an NPC on a miss.");
        var npc = Fixture<NPC>();
        npc.active = true;
        npc.type = 5;
        npcs[3] = npc;
        Assert(EngineFastPathPatch.HasActiveNpc(npcs, 5, ref hint) && hint == 3, "Direct NPC insertion invalidates a miss.");
        npcs[0] = npc;
        npcs[3] = null!;
        Assert(EngineFastPathPatch.HasActiveNpc(npcs, 5, ref hint) && hint == 0, "Recover an earlier NPC after direct replacement.");
        npc.type++;
        Assert(!EngineFastPathPatch.HasActiveNpc(npcs, 5, ref hint), "A transformed NPC cannot satisfy the old hint.");

        var chest = Fixture<Chest>();
        Chest[] chests = [chest];
        SimulationAndWorldFastPathPatch.UpdateChestFrames(chests, [0u]);
        chest.frame = 2;
        chest.frameCounter = 6;
        SimulationAndWorldFastPathPatch.UpdateChestFrames(chests, [0u]);
        Assert(chest.frameCounter == 5 && chest.frame == 1, "Direct edits on a previously idle chest animate immediately.");
        chests[0] = Fixture<Chest>();
        SimulationAndWorldFastPathPatch.UpdateChestFrames(chests, [1u]);
        Assert(chests[0].frameCounter == 1 && chests[0].frame == 1, "A replacement chest respects its open bit.");

        var engine = Fixture<LightingEngine>();
        var area = typeof(LightingEngine).GetField("_workingProcessedArea", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var active = typeof(LightingEngine).GetField("_activeProcessedArea", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var box = new Rectangle(1, 2, 3, 4);
        area.SetValue(engine, box);
        typeof(HighFpsFramePatch).GetMethod("SettleBlur", PrivateStatic)!.Invoke(null, [engine, true]);
        Assert((Rectangle)active.GetValue(engine)! == box, "Early blur settlement must present before any OnHoldPresent call.");
    }

    private static void TestFancyLightingAndWarmupFixes()
    {
        // Build real external-assembly detour/IL methods so IlConflictGuard treats them as Workshop mods.
        var asm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("FakeExternalMod"),
            System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var mod = asm.DefineDynamicModule("FakeExternalMod");
        var typeBuilder = mod.DefineType("FakeExternalMod.ModHooks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);

        MethodInfo DefineNoopDetour(string name, Type[] paramTypes)
        {
            var mb = typeBuilder.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, typeof(void), paramTypes);
            var il = mb.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            return mb;
        }

        DefineNoopDetour("OnEngine", [typeof(Action<LightingEngine>), typeof(LightingEngine)]);
        DefineNoopDetour("OnLightMap", [typeof(Action<LightMap>), typeof(LightMap)]);
        DefineNoopDetour("OnProcessArea", [typeof(Action<LightingEngine, Rectangle>), typeof(LightingEngine), typeof(Rectangle)]);
        DefineNoopDetour("OnMain", [typeof(Action<Terraria.Main>), typeof(Terraria.Main)]);
        var externalHooksType = typeBuilder.CreateType()!;

        MethodInfo onEngine = externalHooksType.GetMethod("OnEngine")!;
        MethodInfo onLightMap = externalHooksType.GetMethod("OnLightMap")!;
        MethodInfo onProcessArea = externalHooksType.GetMethod("OnProcessArea")!;
        MethodInfo onMain = externalHooksType.GetMethod("OnMain")!;

        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        // PF-21: BlurAhead must skip when an external lighting mod hooks ProcessBlur, LightMap.Blur,
        // ProcessArea, or Present, while still allowing Calamity's UpdateLightDecay hook.
        Assert(!HighFpsFramePatch.HasExternalLightingHooks(out _),
            "BlurAhead must remain eligible when no external lighting hooks exist.");

        MethodInfo decayMethod = typeof(LightingEngine).GetMethod("UpdateLightDecay", any, null, Type.EmptyTypes, null)!;
        using (new Hook(decayMethod, onEngine))
        {
            Assert(!HighFpsFramePatch.HasExternalLightingHooks(out _),
                "External UpdateLightDecay hook (e.g. Calamity) must not disable BlurAhead.");
        }

        MethodInfo processBlurMethod = typeof(LightingEngine).GetMethod("ProcessBlur", any, null, Type.EmptyTypes, null)!;
        using (new Hook(processBlurMethod, onEngine))
        {
            Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? detail) &&
                detail is not null && detail.Contains("LightingEngine.ProcessBlur", StringComparison.Ordinal),
                "External LightingEngine.ProcessBlur hook must disable BlurAhead.");
        }

        MethodInfo mapBlurMethod = typeof(LightMap).GetMethod("Blur", any, null, Type.EmptyTypes, null)!;
        using (new Hook(mapBlurMethod, onLightMap))
        {
            Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? detail) &&
                detail is not null && detail.Contains("LightMap.Blur", StringComparison.Ordinal),
                "External LightMap.Blur hook must disable BlurAhead.");
        }

        MethodInfo processAreaMethod = typeof(LightingEngine).GetMethod("ProcessArea", any, null, [typeof(Rectangle)], null)!;
        using (new Hook(processAreaMethod, onProcessArea))
        {
            Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? detail) &&
                detail is not null && detail.Contains("LightingEngine.ProcessArea", StringComparison.Ordinal),
                "External LightingEngine.ProcessArea hook must disable BlurAhead.");
        }

        MethodInfo presentMethod = typeof(LightingEngine).GetMethod("Present", any, null, Type.EmptyTypes, null)!;
        using (new Hook(presentMethod, onEngine))
        {
            Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? detail) &&
                detail is not null && detail.Contains("LightingEngine.Present", StringComparison.Ordinal),
                "External LightingEngine.Present hook must disable BlurAhead.");
        }

        Assert(!HighFpsFramePatch.HasExternalLightingHooks(out _),
            "BlurAhead eligibility must recover once external lighting hooks are disposed.");

        // PF-21 refinement: NoxusBoss.TileDisablingSystem.IgnorePointLights detour on ProcessBlur
        // must keep BlurAhead active when TilesAreUninteractable is inspectable, while still
        // failing closed on missing property, ILHook, or coexisting lighting mods (e.g. FancyLighting).
        var noxusAsm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("NoxusBoss"),
            System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var noxusMod = noxusAsm.DefineDynamicModule("NoxusBoss");
        var noxusTypeBuilder = noxusMod.DefineType(
            "NoxusBoss.Core.World.TileDisabling.TileDisablingSystem",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var tilesDisabledField = noxusTypeBuilder.DefineField(
            "_tilesDisabled",
            typeof(bool),
            FieldAttributes.Public | FieldAttributes.Static);
        var tilesDisabledGetter = noxusTypeBuilder.DefineMethod(
            "get_TilesAreUninteractable",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName,
            typeof(bool),
            Type.EmptyTypes);
        var getterIl = tilesDisabledGetter.GetILGenerator();
        getterIl.Emit(System.Reflection.Emit.OpCodes.Ldsfld, tilesDisabledField);
        getterIl.Emit(System.Reflection.Emit.OpCodes.Ret);
        var tilesDisabledProp = noxusTypeBuilder.DefineProperty(
            "TilesAreUninteractable",
            PropertyAttributes.None,
            typeof(bool),
            null);
        tilesDisabledProp.SetGetMethod(tilesDisabledGetter);
        var ignorePointLightsMb = noxusTypeBuilder.DefineMethod(
            "IgnorePointLights",
            MethodAttributes.Public | MethodAttributes.Static,
            typeof(void),
            [typeof(Action<LightingEngine>), typeof(LightingEngine)]);
        ignorePointLightsMb.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
        var ignorePointLightsIlMb = noxusTypeBuilder.DefineMethod(
            "IgnorePointLights",
            MethodAttributes.Public | MethodAttributes.Static,
            typeof(void),
            [typeof(MonoMod.Cil.ILContext)]);
        ignorePointLightsIlMb.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
        var noxusType = noxusTypeBuilder.CreateType()!;
        FieldInfo noxusFlagField = noxusType.GetField("_tilesDisabled", BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo noxusIgnoreMethod = noxusType.GetMethod(
            "IgnorePointLights",
            BindingFlags.Public | BindingFlags.Static,
            null,
            [typeof(Action<LightingEngine>), typeof(LightingEngine)],
            null)!;
        MethodInfo noxusIgnoreIlMethod = noxusType.GetMethod(
            "IgnorePointLights",
            BindingFlags.Public | BindingFlags.Static,
            null,
            [typeof(MonoMod.Cil.ILContext)],
            null)!;

        Func<bool>? boundNoxusGetter = HighFpsFramePatch.TryBindNoxusTilesDisabled(noxusType.Assembly);
        Assert(boundNoxusGetter is not null, "TryBindNoxusTilesDisabled must bind static TilesAreUninteractable getter.");
        Assert(HighFpsFramePatch.TryBindNoxusTilesDisabled(externalHooksType.Assembly) is null,
            "TryBindNoxusTilesDisabled must return null when TileDisablingSystem is absent.");

        using (new Hook(processBlurMethod, noxusIgnoreMethod))
        {
            Assert(!HighFpsFramePatch.HasExternalLightingHooks(out _, out Func<bool>? bypass, () => boundNoxusGetter) &&
                bypass is not null,
                "NoxusBoss IgnorePointLights detour alone must allow BlurAhead with a live TilesAreUninteractable bypass.");

            noxusFlagField.SetValue(null, false);
            Assert(!bypass!(), "Bypass delegate must reflect TilesAreUninteractable == false.");
            noxusFlagField.SetValue(null, true);
            Assert(bypass(), "Bypass delegate must reflect TilesAreUninteractable == true.");
            noxusFlagField.SetValue(null, false);

            Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? failClosedDetail, out Func<bool>? nullBypass, () => null) &&
                nullBypass is null && failClosedDetail is not null &&
                failClosedDetail.Contains(HighFpsFramePatch.NoxusIgnorePointLightsSource, StringComparison.Ordinal),
                "NoxusBoss IgnorePointLights must fail closed when TilesAreUninteractable cannot be resolved.");

            using (new Hook(processBlurMethod, onEngine))
            {
                Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? comboDetail, out Func<bool>? comboBypass, () => boundNoxusGetter) &&
                    comboBypass is null && comboDetail is not null &&
                    comboDetail.Contains("FakeExternalMod", StringComparison.Ordinal),
                    "Coexisting external ProcessBlur detour (e.g. FancyLighting + NoxusBoss) must still disable BlurAhead.");
            }

            using (new Hook(mapBlurMethod, onLightMap))
            {
                Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? mapDetail, out Func<bool>? mapBypass, () => boundNoxusGetter) &&
                    mapBypass is null && mapDetail is not null &&
                    mapDetail.Contains("LightMap.Blur", StringComparison.Ordinal),
                    "Coexisting external LightMap.Blur hook (e.g. FancyLighting + NoxusBoss) must still disable BlurAhead.");
            }
        }

        // ILHook on ProcessBlur with the exact allowlisted NoxusBoss method name must still disable BlurAhead.
        using (new ILHook(processBlurMethod, (MonoMod.Cil.ILContext.Manipulator)Delegate.CreateDelegate(typeof(MonoMod.Cil.ILContext.Manipulator), noxusIgnoreIlMethod)))
        {
            Assert(HighFpsFramePatch.HasExternalLightingHooks(out string? ilDetail, out Func<bool>? ilBypass, () => boundNoxusGetter) &&
                ilBypass is null && ilDetail is not null &&
                ilDetail.Contains(HighFpsFramePatch.NoxusIgnorePointLightsSource, StringComparison.Ordinal),
                "External ILHook on LightingEngine.ProcessBlur must always disable BlurAhead even with the allowlisted name.");
        }

        // Runtime bypass check in OnStartBlur: synchronous orig(self) when TilesAreUninteractable == true
        // (including settling an already in-flight blur), non-blocking fast path when false.
        MethodInfo onStartBlur = typeof(HighFpsFramePatch).GetMethod("OnStartBlur", PrivateStatic)!;
        Type engineOrigType = typeof(HighFpsFramePatch).GetNestedType("EngineOrig", BindingFlags.NonPublic)!;
        FieldInfo blurActiveField = typeof(HighFpsFramePatch).GetField("_blurActive", PrivateStatic)!;
        FieldInfo blurDecayField = typeof(HighFpsFramePatch).GetField("_blurDecay", PrivateStatic)!;
        FieldInfo blurLightsField = typeof(HighFpsFramePatch).GetField("_blurPerFrameLights", PrivateStatic)!;
        FieldInfo blurBypassField = typeof(HighFpsFramePatch).GetField("_blurBypassCheck", PrivateStatic)!;
        FieldInfo blurInFlightField = typeof(HighFpsFramePatch).GetField("_blurInFlight", PrivateStatic)!;
        FieldInfo blurOwnerField = typeof(HighFpsFramePatch).GetField("_blurOwner", PrivateStatic)!;
        FieldInfo workingAreaField = typeof(LightingEngine).GetField("_workingProcessedArea", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo resetAllMethod = typeof(HighFpsFramePatch).GetMethod("ResetAll", PrivateStatic)!;
        try
        {
            int origCalls = 0;
            int decayCalls = 0;
            int lightCalls = 0;
            Action<LightingEngine> origAction = _ => origCalls++;
            Delegate engineOrig = Delegate.CreateDelegate(engineOrigType, origAction.Target, origAction.Method);
            var lightingFixture = Fixture<LightingEngine>();

            blurActiveField.SetValue(null, true);
            blurDecayField.SetValue(null, (Action<LightingEngine>)(_ => decayCalls++));
            blurLightsField.SetValue(null, (Action<LightingEngine>)(_ => lightCalls++));
            blurBypassField.SetValue(null, boundNoxusGetter);

            noxusFlagField.SetValue(null, true);
            onStartBlur.Invoke(null, [engineOrig, lightingFixture]);
            Assert(origCalls == 1 && decayCalls == 0 && lightCalls == 0 && !(bool)blurInFlightField.GetValue(null)!,
                "OnStartBlur must invoke orig(ProcessBlur) synchronously when TilesAreUninteractable is true.");

            var pendingBox = new Rectangle(5, 6, 7, 8);
            workingAreaField.SetValue(lightingFixture, pendingBox);
            blurOwnerField.SetValue(null, lightingFixture);
            blurInFlightField.SetValue(null, true);
            onStartBlur.Invoke(null, [engineOrig, lightingFixture]);
            Assert(origCalls == 2 && !(bool)blurInFlightField.GetValue(null)! &&
                (Rectangle)activeAreaField.GetValue(lightingFixture)! == pendingBox,
                "OnStartBlur bypass must settle and present any in-flight background blur before calling orig(ProcessBlur).");

            noxusFlagField.SetValue(null, false);
            onStartBlur.Invoke(null, [engineOrig, lightingFixture]);
            Assert(origCalls == 2 && decayCalls == 1 && lightCalls == 1,
                "OnStartBlur must run the BlurAhead path when TilesAreUninteractable is false.");
        }
        finally
        {
            noxusFlagField.SetValue(null, false);
            resetAllMethod.Invoke(null, null);
        }

        // PF-22: RenderTargetCachePatch must disable round-robin parking only on external RenderTiles/RenderTiles2
        // hooks (FancyLighting), keeping parking active when only RenderWalls (SpiritReforged) is hooked.
        RenderTargetCachePatch.DetectExternalTargetDrawHooks();
        Assert(RenderTargetCachePatch.AllowRoundRobinParking,
            "Round-robin parking must default to enabled when no tile render hooks exist.");

        MethodInfo renderWallsMethod = typeof(Terraria.Main).GetMethod("RenderWalls", any, null, Type.EmptyTypes, null)!;
        using (new Hook(renderWallsMethod, onMain))
        {
            RenderTargetCachePatch.DetectExternalTargetDrawHooks();
            Assert(RenderTargetCachePatch.AllowRoundRobinParking,
                "Wall-only RenderWalls hook (e.g. SpiritReforged) must keep round-robin parking active.");
        }

        MethodInfo renderTilesMethod = typeof(Terraria.Main).GetMethod("RenderTiles", any, null, Type.EmptyTypes, null)!;
        using (new Hook(renderTilesMethod, onMain))
        {
            RenderTargetCachePatch.DetectExternalTargetDrawHooks();
            Assert(!RenderTargetCachePatch.AllowRoundRobinParking,
                "External Main.RenderTiles hook (e.g. FancyLighting) must disable round-robin parking.");
        }

        MethodInfo renderTiles2Method = typeof(Terraria.Main).GetMethod("RenderTiles2", any, null, Type.EmptyTypes, null)!;
        using (new Hook(renderTiles2Method, onMain))
        {
            RenderTargetCachePatch.DetectExternalTargetDrawHooks();
            Assert(!RenderTargetCachePatch.AllowRoundRobinParking,
                "External Main.RenderTiles2 hook must disable round-robin parking.");
        }

        RenderTargetCachePatch.DetectExternalTargetDrawHooks();
        Assert(RenderTargetCachePatch.AllowRoundRobinParking,
            "Round-robin parking must recover once external tile hooks are disposed.");

        // PF-23: LazyTexturesPatch load-time request hook loop must reject open generic methods and types.
        Assert(LazyTexturesPatch.CanHookLoadTimeRequestMethod(null, typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.LoadTextureProbe))!),
            "Concrete load-time texture request methods remain hookable.");
        Assert(!LazyTexturesPatch.CanHookLoadTimeRequestMethod(null, typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.GenericRead))!),
            "Open generic methods must be skipped before creating ILHook.");
        Assert(!LazyTexturesPatch.CanHookLoadTimeRequestMethod(null, typeof(GenericPixels<>).GetMethod("Write")!),
            "Methods declared on open generic types must be skipped before creating ILHook.");

        // PF-24: ShaderWarmupPatch.WarmTechnique must switch Effect.CurrentTechnique and restore it in finally.
        MethodInfo warmTechnique = typeof(ShaderWarmupPatch).GetMethod("WarmTechnique", PrivateStatic)!;
        using var warmBody = new MonoMod.Utils.DynamicMethodDefinition(warmTechnique);
        var warmCalls = warmBody.Definition.Body.Instructions
            .Select(i => i.Operand)
            .OfType<Mono.Cecil.MethodReference>()
            .Select(m => m.Name)
            .ToArray();
        Assert(warmCalls.Contains("get_CurrentTechnique") && warmCalls.Count(n => n == "set_CurrentTechnique") >= 2,
            "WarmTechnique must save, switch, and restore Effect.CurrentTechnique.");
        Assert(warmBody.Definition.Body.ExceptionHandlers.Any(h => h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally),
            "WarmTechnique must restore Effect.CurrentTechnique in a finally block across budget yields.");
    }

    private static void TestPatchTextLocalization()
    {
        Assert(PatchText.Format("en", "NoRoom") == "No room is currently open.", "English PatchText lookup failed.");
        Assert(PatchText.Format("zh", "NoRoom") == "当前没有创建房间。", "Chinese PatchText lookup failed.");
        Assert(PatchText.Format("ru", "NoRoom") == "Нет открытой комнаты.", "Russian PatchText lookup failed.");
        Assert(PatchText.Format("es", "NoRoom") == "No hay salas abiertas.", "Spanish PatchText lookup failed.");
        Assert(PatchText.Format("pt", "NoRoom") == "Nenhuma sala aberta.", "Portuguese PatchText lookup failed.");
        Assert(PatchText.Format("pt", "EnterWorld").Contains("multijogador", StringComparison.Ordinal),
            "Portuguese EnterWorld spelling check failed.");
        Assert(PatchText.Format("fr", "NoRoom") == "No room is currently open.", "Unknown language must fall back to English.");
        Assert(PatchText.Format(null, "RoomOpened", "192.168.1.5", 7777) == "Room opened. Join address: 192.168.1.5, port 7777.",
            "Placeholder formatting in PatchText failed.");

        // NativeRenderKernels must default to opt-in (off) and mark all hot P/Invokes SuppressGCTransition.
        Assert(!NativeRenderKernels.IsAvailable,
            "NativeRenderKernels must remain disabled by default unless TML_ENABLE_RUST_RENDER_KERNELS=1.");
        foreach (MethodInfo m in typeof(NativeRenderKernels).GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
        {
            if (m.Name != "NativeVersion" && m.IsDefined(typeof(DllImportAttribute), inherit: false))
            {
                Assert(m.IsDefined(typeof(SuppressGCTransitionAttribute), inherit: false),
                    $"NativeRenderKernels.{m.Name} must carry [SuppressGCTransition].");
            }
        }

        // Verify FastRandom water-shimmer sequence matches Rust water_shimmer vector.
        var rng = new Terraria.Utilities.FastRandom(0x1234_5678_9ABCUL);
        int[] expected = [98, 98, 98, 98, 99, 98, 98, 99, 99, 98, 99, 98, 99, 99, 99, 98];
        for (int idx = 0; idx < expected.Length; idx++)
        {
            Assert(rng.WithModifier((ulong)idx).Next(98, 100) == expected[idx],
                $"FastRandom shimmer vector mismatch at index {idx}.");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Test assertion failed: {message}");
        }

        _passed++;
    }
}

internal sealed class InvalidatedBucket : System.Collections.Hashtable
{
    public override System.Collections.IDictionaryEnumerator GetEnumerator() => throw new InvalidOperationException();
}

internal sealed class GenericPixels<T> where T : struct
{
    public void Write(Texture2D texture, T[] data) => texture.SetData(data);
}

internal static class ScannerFixture
{
    public static void GenericRead<T>(Texture2D texture, T[] data) where T : struct => texture.GetData(data);
    public static Action<Color[]> ReadDelegate(Texture2D texture) => texture.GetData<Color>;
    public static Asset<Texture2D> LoadTextureProbe() =>
        ModContent.Request<Texture2D>("FakeMod/Item", AssetRequestMode.AsyncLoad);

    public static Asset<Effect> LoadEffectProbe() =>
        ModContent.Request<Effect>("FakeMod/Shader", AssetRequestMode.AsyncLoad);

    public static int PlainLoadProbe(int x) => x + 1;

    public static int PixelAccessAfterSwitchProbe(Texture2D tex, int branch, Color[] buf)
    {
        int acc = branch switch
        {
            0 => 10,
            1 => 20,
            2 => 30,
            3 => 40,
            4 => 50,
            _ => 60,
        };
        bool same = acc == 30;
        if (same)
        {
            tex.GetData(buf);
        }

        return acc;
    }
}

internal sealed class DummySystem : ModSystem { }
internal sealed class DummyNpc : ModNPC { }
internal sealed class DummyProjectile : ModProjectile { }
internal sealed class BeamProjectile : ModProjectile
{
    public override bool PreDraw(ref Color lightColor) => false;
}
internal sealed class DummyItem : ModItem { }
internal sealed class BeamItem : ModItem
{
    public override bool PreDrawInWorld(SpriteBatch batch, Color light, Color alpha, ref float rotation, ref float scale, int index) => false;
}

public class DisplayBridge : DispatchProxy
{
    protected override object? Invoke(MethodInfo? target, object?[]? args)
    {
        if (target?.Name != nameof(IAndroidBridge.TryGetDisplaySize)) throw new NotSupportedException();
        args![0] = 1280;
        args[1] = 720;
        return true;
    }
}
internal sealed class FakeParticleRenderer { }
internal sealed class PlainColdHelper { }
