using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Compatibility;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Patches.Rendering;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

namespace MobileLauncher.Patches;

/// <summary>Owns the bundled adapters and the content-load lifecycle for selected instance patches.</summary>
public sealed class PatchSession : IDisposable
{
    private delegate void PresentHook(Action<GraphicsDevice> original, GraphicsDevice device);
    private delegate Task JitModsAsyncOrig(CancellationToken token);
    private delegate Task JitModsAsyncHook(JitModsAsyncOrig orig, CancellationToken token);

    private readonly List<IDisposable> hooks = new();
    private bool _lastAstcGameplayCacheOnly;
    private long _lastPresentTimestamp;

    public static IDisposable Initialize(Assembly game, IAndroidBridge bridge)
    {
        var session = new PatchSession();
        try
        {
            Compatibility.ConsoleCompatibility.Install(session.hooks);
            Compatibility.TcpSocketTeardownGuard.Install(session.hooks);
            if (Environment.GetEnvironmentVariable("TML_DEDICATED_SERVER") == "1")
            {
                if (Performance.ModLoadFastPathPatch.Initialize() != 0)
                    Console.WriteLine("[MobilePatches] Dedicated server mod load fast-path failed; continuing with default mod loading.");
                if (IsTruthyEnv("TML_FAST_MOD_LOAD"))
                    session.InstallFastModLoad();
                session.hooks.Add(Hosting.DedicatedServer.InstallServerListener());
                Hosting.DedicatedServer.InstallLoadProgress(session.hooks);
                return session;
            }
            // A dependency can JIT DoUpdateInWorld while loading, before other mods register their hooks.
            Compatibility.ParticleUpdateCompatibility.Prepare();
            Touch.TouchInputPatch.Apply(session.hooks, game);
            Compatibility.ItemStackFontFallback.Install(session.hooks);
            FrameStatistics.Publish();
            if (FrameStatistics.ShouldInstallPhaseHooks())
                FrameStatistics.InstallPhaseHooks(session.hooks);
            session.InstallRendering(bridge);
            Ui.ModLoadUiSyncPatch.Install(session.hooks, bridge);
            if (Performance.ModLoadFastPathPatch.Initialize() != 0)
                Console.WriteLine("[MobilePatches] Mod load fast-path initialization failed; continuing with default mod loading.");
            var enabled = (Environment.GetEnvironmentVariable("TML_MOBILE_PATCHES") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            // The frame timing lifecycle must wrap hosting's lifecycle during reloads.
            if (!enabled.Contains("mobile-hosting"))
                session.hooks.Add(Hosting.DedicatedServer.Install());
            if (Hosting.Patcher.Initialize(IntPtr.Zero, 0) != 0 && enabled.Contains("mobile-hosting"))
                session.hooks.Add(Hosting.DedicatedServer.Install());
            AppContext.SetData("tMLPocket.StartDedicatedHost", (Action)Hosting.DedicatedServer.StartRoom);
            AppContext.SetData("tMLPocket.StartIntegratedHost", (Action)Hosting.Patcher.StartIntegrated);
            AppContext.SetData("tMLPocket.CanStartIntegratedHost", (Func<bool>)Hosting.Patcher.CanStartIntegrated);
            int frameCap = Environment.GetEnvironmentVariable("TML_GAME_FRAME_RATE_CAP") switch
            {
                "0" => 0,
                "120" => 120,
                null when enabled.Contains("mobile-framerate") => 120,
                _ => 60
            };
            bridge.SetTargetFrameRate(FrameRate.Patcher.ResolveNativeTargetFps(frameCap == 0 ? 0 : 60));
            FrameRate.Patcher.AttachBridge(bridge, frameCap);
            if (frameCap == 60)
                FrameRate.Patcher.InstallStockSixtyFpsGuard(session.hooks);
            if (frameCap != 60 && FrameRate.Patcher.Initialize(IntPtr.Zero, 0) != 0)
                bridge.ShowToast("高帧率补丁安装失败，已回退为原生帧率");
            bool enableGcTuning = enabled.Contains("mobile-perf-gc") || IsTruthyEnv("TML_PERF_GC_TUNING");
            if (enableGcTuning && Performance.GcTuningPatch.Initialize(bridge) != 0)
                Console.WriteLine("[MobilePatches] GC tuning patch initialization failed; continuing with default GC behavior.");
            bool enablePerfSuite = enabled.Contains("mobile-perf") || IsTruthyEnv("TML_PERF_SUITE");
            if (Performance.PerfPatchManager.Initialize(bridge, enablePerfSuite) != 0)
                Console.WriteLine("[MobilePatches] Performance patch suite initialization failed; continuing with defaults.");
            if (Performance.AdpfPatch.Initialize(bridge) != 0)
                Console.WriteLine("[MobilePatches] ADPF bridge patch initialization failed; continuing without ADPF hooks.");
            if (Performance.DecoupledWorldScalePatch.Initialize() != 0)
                Console.WriteLine("[MobilePatches] Decoupled world render scale skipped; using standard display scaling.");
            bool fastModLoad = IsTruthyEnv("TML_FAST_MOD_LOAD");
            if (fastModLoad)
                session.InstallFastModLoad();
            Console.WriteLine($"[MobilePatches] Ready; required=touch,fullscreen,console,resources; optional={string.Join(',', enabled)}; gcTuning={(enableGcTuning ? "on" : "off")}; perfSuite={(enablePerfSuite ? "on" : "off")}; fastModLoad={(fastModLoad ? "on" : "off")}.");
            ModTargets.TargetedPatches.Attach(session.hooks, enabled);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private void InstallRendering(IAndroidBridge bridge)
    {
        var firstFrame = new FirstFrameSignal(bridge.HideStartupStatus);
        Action<int> reportFrameRate = bridge.ReportFrameRate;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        // The overload with GraphicsAdapter owns the reset.
        var reset = typeof(GraphicsDevice).GetMethod("Reset", flags, null,
            new[] { typeof(PresentationParameters), typeof(GraphicsAdapter) }, null)!;
        hooks.Add(new RuntimeMethodHook(reset, (args, next) =>
        {
            var parameters = (PresentationParameters)args[1];
            FullscreenPresentPatch.ResetPrefix(parameters, bridge);
            return next();
        }));
        // FNA's Game.EndDraw calls the parameterless overload directly; it does
        // not delegate to Present(Rectangle?, Rectangle?, IntPtr).
        var present = typeof(GraphicsDevice).GetMethod("Present", flags, null, Type.EmptyTypes, null)!;
        hooks.Add(new Hook(present, (PresentHook)((original, device) =>
        {
            // An invisible layer may stop consuming buffers. Keep pumping game-thread
            // uploads and callbacks without waiting for a swap or the display's vsync.
            if ((Terraria.Main.gameMenu || Performance.ModLoadFastPathPatch.IsLoadingOrSplash) &&
                Environment.GetEnvironmentVariable("TML_BACKGROUND_MOD_LOAD") == "1")
            {
                Thread.Sleep(16);
                return;
            }
            bool inActiveGameplay = !Terraria.Main.gameMenu &&
                !Terraria.Main.gamePaused &&
                !Performance.ModLoadFastPathPatch.IsLoadingOrSplash;
            if (inActiveGameplay != _lastAstcGameplayCacheOnly)
            {
                _lastAstcGameplayCacheOnly = inActiveGameplay;
                try { SDL2.SDL.SDL_SetHint("TML_ASTC_GAMEPLAY_CACHE_ONLY", inActiveGameplay ? "1" : "0"); }
                catch { }
            }
            Performance.AdpfPatch.OnBeforePresent(bridge);
            long presentStart = Stopwatch.GetTimestamp();
            if (FullscreenPresentPatch.PresentPrefix(device, bridge, out bool presented))
            {
                original(device);
                presented = true;
            }
            long presentEnd = Stopwatch.GetTimestamp();
            long presentElapsed = presentEnd - presentStart;
            if (presented)
            {
                double frameMs = _lastPresentTimestamp != 0
                    ? Stopwatch.GetElapsedTime(_lastPresentTimestamp, presentEnd).TotalMilliseconds
                    : 0.0;
                _lastPresentTimestamp = presentEnd;
                double presentMs = presentElapsed * 1000.0 / Stopwatch.Frequency;
                FrameRate.Patcher.PaceStockFrames(bridge, frameMs, presentMs);
                FrameStatistics.AfterPresent(reportFrameRate, presentElapsed);
                firstFrame.AfterPresent(() => null);
            }
        })));
    }

    private void InstallFastModLoad()
    {
        try
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            MethodInfo? jitModsAsync = typeof(ModContent).GetMethod("JITModsAsync", flags, null, new[] { typeof(CancellationToken) }, null);
            if (jitModsAsync == null)
            {
                Console.WriteLine("[MobileFastLoad] ModContent.JITModsAsync not found; using stock mod loading.");
                return;
            }
            hooks.Add(new Hook(jitModsAsync, (JitModsAsyncHook)((orig, token) =>
            {
                Console.WriteLine($"[MobileFastLoad] Skipping eager JITModsAsync ({ModLoader.Mods.Length} mod(s)); CoreCLR will JIT methods on demand.");
                return Task.CompletedTask;
            }), new DetourConfig("app.com.tmlpocket.perf.skip-eager-jit", priority: 1000)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobileFastLoad] Hook installation failed; using stock mod loading: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_lastAstcGameplayCacheOnly)
        {
            _lastAstcGameplayCacheOnly = false;
            try { SDL2.SDL.SDL_SetHint("TML_ASTC_GAMEPLAY_CACHE_ONLY", "0"); }
            catch { }
        }
        AppContext.SetData("tMLPocket.StartDedicatedHost", null);
        AppContext.SetData("tMLPocket.StartIntegratedHost", null);
        AppContext.SetData("tMLPocket.CanStartIntegratedHost", null);
        FrameStatistics.Unpublish();
        Performance.AdpfPatch.Shutdown();
        Performance.DecoupledWorldScalePatch.Shutdown();
        Performance.PerfPatchManager.Shutdown();
        Performance.GcTuningPatch.Shutdown();
        Performance.ModLoadFastPathPatch.Shutdown();
        Ui.ModLoadUiSyncPatch.Reset();
        FrameRate.Patcher.Shutdown();
        Hosting.Patcher.Shutdown();
        for (int index = hooks.Count - 1; index >= 0; index--) hooks[index].Dispose();
        hooks.Clear();
    }

    private static bool IsTruthyEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "1", StringComparison.Ordinal) ||
            string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }
}
