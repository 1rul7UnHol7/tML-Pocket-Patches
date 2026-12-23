using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Patches.Performance;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Effects;

namespace MobileLauncher.Patches.Rendering;

/// <summary>Measures completed swaps, including frames skipped by the simulation.</summary>
internal static class FrameStatistics
{
    private const string SampleKey = "MobileLauncher.FrameStatistics";
    private const string HistoryKey = "MobileLauncher.FrameHistory";
    private const int HistoryLength = 256;
    private const double LogIntervalSeconds = 10.0;

    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);
    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);
    private delegate void DoLightTilesOrig(Main main);
    private delegate void DoLightTilesHook(DoLightTilesOrig orig, Main main);
    private delegate void DrawNoArgOrig(Main main);
    private delegate void DrawNoArgHook(DrawNoArgOrig orig, Main main);
    private delegate void EndCaptureOrig(FilterManager manager, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void EndCaptureHook(EndCaptureOrig orig, FilterManager manager, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);

    private static readonly double[] frameTimes = new double[1024];
    private static readonly float[] historyFrameMs = new float[HistoryLength];
    private static readonly double sampleSeconds = Math.Clamp(BuiltinPatchSettings.Integer("mobile-fullscreen", "sampleMs", 1000), 250, 2000) / 1000d;
    private static long started;
    private static long previousPresent;
    private static long lastLogged;
    private static int frames;
    private static int sampleCount;
    private static int historyHead;
    private static int historyCount;
    private static int lastGc0;
    private static int lastGc1;
    private static int lastGc2;
    private static int lastFrameGc0;
    private static int lastFrameGc1;
    private static int lastFrameGc2;
    private static int phaseFrames;
    private static long updateTicks;
    private static long drawTotalTicks;
    private static long lightTicks;
    private static long fxTicks;
    private static long presentTicks;
    private static long rtBuildTicks;
    private static long frameUpdateTicks;
    private static long frameMainUpdateTicks;
    private static long frameDrawTotalTicks;
    private static long frameMainDrawTicks;
    private static long frameLightTicks;
    private static long frameFxTicks;
    private static long frameRtBuildTicks;
    private static double worstFrameMs;
    private static long worstUpdateTicks;
    private static long worstMainUpdateTicks;
    private static long worstLightTicks;
    private static long worstDrawExclTicks;
    private static long worstMainDrawTicks;
    private static long worstRtBuildTicks;
    private static long worstFxTicks;
    private static long worstPresentTicks;
    private static int worstGc0;
    private static int worstGc1;
    private static int worstGc2;
    private static bool phaseHooksInstalled;
    private static (double Fps, double MeanMs, double LowFps, double P95Ms, double WorstMs) sample;

    internal static bool ShouldInstallPhaseHooks() =>
        ShouldInstallPhaseHooks(Environment.GetEnvironmentVariable);

    internal static bool ShouldInstallPhaseHooks(Func<string, string?> getEnv) =>
        IsTruthy(getEnv("TML_RENDER_DIAGNOSTICS")) ||
        IsTruthy(getEnv("TML_VULKAN_DIAGNOSTICS")) ||
        IsTruthy(getEnv("TML_PERF_PHASE_STATS"));

    private static bool IsTruthy(string? value) =>
        string.Equals(value, "1", StringComparison.Ordinal) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    internal static void InstallPhaseHooks(List<IDisposable> hooks)
    {
        phaseHooksInstalled = true;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var order = new DetourConfig("app.com.tmlpocket.perf.framestats", priority: 1000);
        var outerOrder = new DetourConfig("app.com.tmlpocket.perf.framestats.outer", priority: 1050);
        try
        {
            MethodInfo? mainUpdate = typeof(Main).GetMethod("Update", flags, null, new[] { typeof(GameTime) }, null);
            if (mainUpdate != null)
            {
                hooks.Add(new Hook(mainUpdate, (DoDrawHook)((orig, main, gameTime) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main, gameTime); }
                    finally { frameMainUpdateTicks += Stopwatch.GetTimestamp() - start; }
                }), outerOrder));
            }

            MethodInfo? mainDraw = typeof(Main).GetMethod("Draw", flags, null, new[] { typeof(GameTime) }, null);
            if (mainDraw != null)
            {
                hooks.Add(new Hook(mainDraw, (DoDrawHook)((orig, main, gameTime) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main, gameTime); }
                    finally { frameMainDrawTicks += Stopwatch.GetTimestamp() - start; }
                }), outerOrder));
            }

            MethodInfo? doUpdate = typeof(Main).GetMethod("DoUpdate", flags, null, new[] { typeof(GameTime).MakeByRefType() }, null);
            if (doUpdate != null)
            {
                hooks.Add(new Hook(doUpdate, (DoUpdateHook)((DoUpdateOrig orig, Main main, ref GameTime gameTime) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main, ref gameTime); }
                    finally
                    {
                        long dt = Stopwatch.GetTimestamp() - start;
                        updateTicks += dt;
                        frameUpdateTicks += dt;
                    }
                }), order));
            }

            MethodInfo? doDraw = typeof(Main).GetMethod("DoDraw", flags, null, new[] { typeof(GameTime) }, null);
            if (doDraw != null)
            {
                hooks.Add(new Hook(doDraw, (DoDrawHook)((orig, main, gameTime) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main, gameTime); }
                    finally
                    {
                        long dt = Stopwatch.GetTimestamp() - start;
                        drawTotalTicks += dt;
                        frameDrawTotalTicks += dt;
                    }
                }), order));
            }

            MethodInfo? doLightTiles = typeof(Main).GetMethod("DoLightTiles", flags, null, Type.EmptyTypes, null);
            if (doLightTiles != null)
            {
                hooks.Add(new Hook(doLightTiles, (DoLightTilesHook)((orig, main) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main); }
                    finally
                    {
                        long dt = Stopwatch.GetTimestamp() - start;
                        lightTicks += dt;
                        frameLightTicks += dt;
                    }
                }), order));
            }

            foreach (string rtMethod in new[] { "RenderTiles", "RenderTiles2", "RenderWalls", "RenderBackground", "RenderWater" })
            {
                MethodInfo? m = typeof(Main).GetMethod(rtMethod, flags, null, Type.EmptyTypes, null);
                if (m != null)
                {
                    hooks.Add(new Hook(m, (DrawNoArgHook)((orig, main) =>
                    {
                        long start = Stopwatch.GetTimestamp();
                        try { orig(main); }
                        finally
                        {
                            long dt = Stopwatch.GetTimestamp() - start;
                            rtBuildTicks += dt;
                            frameRtBuildTicks += dt;
                        }
                    }), order));
                }
            }

            MethodInfo? endCapture = typeof(FilterManager).GetMethod(
                "EndCapture",
                flags,
                null,
                new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                null);
            if (endCapture != null)
            {
                hooks.Add(new Hook(endCapture, (EndCaptureHook)((orig, manager, finalTex, target1, target2, clearColor) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(manager, finalTex, target1, target2, clearColor); }
                    finally
                    {
                        long dt = Stopwatch.GetTimestamp() - start;
                        fxTicks += dt;
                        frameFxTicks += dt;
                    }
                }), order));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfStats] Phase timing hook setup incomplete: {ex.Message}");
        }
    }

    internal static void Publish()
    {
        AppContext.SetData(SampleKey,
            (Func<(double, double, double, double, double)>)(() => sample));
        AppContext.SetData(HistoryKey, (Func<float[], int>)CopyRecentHistory);
    }

    internal static void Unpublish()
    {
        AppContext.SetData(SampleKey, null);
        AppContext.SetData(HistoryKey, null);
        started = previousPresent = lastLogged = 0;
        frames = sampleCount = 0;
        historyHead = historyCount = 0;
        lastGc0 = lastGc1 = lastGc2 = 0;
        lastFrameGc0 = lastFrameGc1 = lastFrameGc2 = 0;
        phaseHooksInstalled = false;
        ResetPhaseWindow();
        sample = default;
    }

    internal static void AfterPresent(Action<int> reportFrameRate, long presentElapsedTicks = 0)
    {
        long now = Stopwatch.GetTimestamp();
        if (previousPresent == 0 || now - previousPresent >= Stopwatch.Frequency * 2)
        {
            // Start a fresh window after startup or a suspended render loop.
            started = previousPresent = lastLogged = now;
            frames = sampleCount = 0;
            historyHead = historyCount = 0;
            lastGc0 = lastFrameGc0 = GC.CollectionCount(0);
            lastGc1 = lastFrameGc1 = GC.CollectionCount(1);
            lastGc2 = lastFrameGc2 = GC.CollectionCount(2);
            ResetPhaseWindow();
            sample = default;
            return;
        }
        double frameMs = Stopwatch.GetElapsedTime(previousPresent, now).TotalMilliseconds;
        frameTimes[sampleCount++ % frameTimes.Length] = frameMs;
        RecordHistorySample((float)frameMs);
        previousPresent = now;
        frames++;
        phaseFrames++;
        presentTicks += presentElapsedTicks;
        int curGc0 = GC.CollectionCount(0);
        int curGc1 = GC.CollectionCount(1);
        int curGc2 = GC.CollectionCount(2);
        int fg0 = curGc0 - lastFrameGc0;
        int fg1 = curGc1 - lastFrameGc1;
        int fg2 = curGc2 - lastFrameGc2;
        lastFrameGc0 = curGc0;
        lastFrameGc1 = curGc1;
        lastFrameGc2 = curGc2;
        if (frameMs > worstFrameMs)
        {
            worstFrameMs = frameMs;
            worstUpdateTicks = frameUpdateTicks;
            worstMainUpdateTicks = frameMainUpdateTicks;
            worstLightTicks = frameLightTicks;
            worstDrawExclTicks = Math.Max(0L, frameDrawTotalTicks - frameLightTicks - frameFxTicks);
            worstMainDrawTicks = frameMainDrawTicks;
            worstRtBuildTicks = frameRtBuildTicks;
            worstFxTicks = frameFxTicks;
            worstPresentTicks = presentElapsedTicks;
            worstGc0 = fg0;
            worstGc1 = fg1;
            worstGc2 = fg2;
        }
        frameUpdateTicks = 0;
        frameMainUpdateTicks = 0;
        frameDrawTotalTicks = 0;
        frameMainDrawTicks = 0;
        frameLightTicks = 0;
        frameFxTicks = 0;
        frameRtBuildTicks = 0;
        double elapsed = Stopwatch.GetElapsedTime(started, now).TotalSeconds;
        if (elapsed < sampleSeconds) return;

        int count = Math.Min(sampleCount, frameTimes.Length);
        Array.Sort(frameTimes, 0, count);
        int slowFrames = (count + 99) / 100;
        double slowTotal = 0;
        for (int i = count - slowFrames; i < count; i++) slowTotal += frameTimes[i];
        sample = (frames / elapsed, elapsed * 1000 / frames,
            slowTotal > 0 ? 1000 * slowFrames / slowTotal : 0,
            frameTimes[(int)Math.Ceiling(count * .95) - 1], frameTimes[count - 1]);
        started = now;
        frames = sampleCount = 0;
        reportFrameRate((int)Math.Round(sample.Fps));

        if (Stopwatch.GetElapsedTime(lastLogged, now).TotalSeconds >= LogIntervalSeconds)
        {
            lastLogged = now;
            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            int d0 = gc0 - lastGc0;
            int d1 = gc1 - lastGc1;
            int d2 = gc2 - lastGc2;
            lastGc0 = gc0;
            lastGc1 = gc1;
            lastGc2 = gc2;

            double tickToMs = 1000.0 / Stopwatch.Frequency;
            double invFrameMs = phaseFrames > 0 ? tickToMs / (double)phaseFrames : 0.0;
            double updMs = updateTicks * invFrameMs;
            double lightMs = lightTicks * invFrameMs;
            double fxMs = fxTicks * invFrameMs;
            double drawExclMs = Math.Max(0.0, (drawTotalTicks - lightTicks - fxTicks) * invFrameMs);
            double presMs = presentTicks * invFrameMs;
            double rtBuildMs = rtBuildTicks * invFrameMs;
            double wFrameMs = worstFrameMs;
            double wUpdMs = worstUpdateTicks * tickToMs;
            double wMainUpdMs = worstMainUpdateTicks * tickToMs;
            double wLightMs = worstLightTicks * tickToMs;
            double wDrawMs = worstDrawExclTicks * tickToMs;
            double wMainDrawMs = worstMainDrawTicks * tickToMs;
            double wRtMs = worstRtBuildTicks * tickToMs;
            double wFxMs = worstFxTicks * tickToMs;
            double wPresMs = worstPresentTicks * tickToMs;
            double wOutUpdMs = Math.Max(0.0, wMainUpdMs - wUpdMs);
            double wOutDrawMs = Math.Max(0.0, wMainDrawMs - (wDrawMs + wLightMs + wFxMs));
            double wOtherMs = Math.Max(0.0, wFrameMs - Math.Max(wMainUpdMs, wUpdMs) - Math.Max(wMainDrawMs, wDrawMs + wLightMs + wFxMs) - wPresMs);
            int wG0 = worstGc0;
            int wG1 = worstGc1;
            int wG2 = worstGc2;
            ResetPhaseWindow();

            string state = Main.gameMenu ? "menu" : (Main.gamePaused ? "paused" : "world");
            long heapMiB = GC.GetTotalMemory(false) / (1024L * 1024L);
            float headroom = AdpfPatch.CurrentThermalHeadroom;
            string headroomText = float.IsFinite(headroom)
                ? headroom.ToString("0.00", CultureInfo.InvariantCulture)
                : "n/a";
            int forcedRenderNow = RenderTargetCachePatch.ConsumeForcedRenderNowCount();
            string emptyMaskText = RenderTargetCachePatch.FormatCleanEmptyMask(RenderTargetCachePatch.CurrentCleanEmptyMask);
            if (phaseHooksInstalled)
            {
                string gapText = (wOutUpdMs + wOutDrawMs + wOtherMs) >= 3.0
                    ? string.Create(CultureInfo.InvariantCulture, $" gap=u{wOutUpdMs:0.0}/d{wOutDrawMs:0.0}/o{wOtherMs:0.0}")
                    : string.Empty;
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[MobilePerfStats] state={state} fps={sample.Fps:0.0} avg={sample.MeanMs:0.0}ms p95={sample.P95Ms:0.0}ms 1%low={sample.LowFps:0.0} max={sample.WorstMs:0.0}ms | phases upd={updMs:0.0} light={lightMs:0.0} draw={drawExclMs:0.0}(rt={rtBuildMs:0.0}) fx={fxMs:0.0} pres={presMs:0.0}ms | worst={wFrameMs:0.0}ms(upd={wUpdMs:0.0} light={wLightMs:0.0} draw={wDrawMs:0.0}(rt={wRtMs:0.0}) fx={wFxMs:0.0} pres={wPresMs:0.0}{gapText} gc=+{wG0}/+{wG1}/+{wG2}) | heap={heapMiB}MiB gc=+{d0}/+{d1}/+{d2} | thermal={AdpfPatch.CurrentThermalPressure}({headroomText}) | dustCap={Main.maxDustToDraw} | rt rn={forcedRenderNow} empty={emptyMaskText}"));
            }
            else
            {
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[MobilePerfStats] state={state} fps={sample.Fps:0.0} avg={sample.MeanMs:0.0}ms p95={sample.P95Ms:0.0}ms 1%low={sample.LowFps:0.0} max={sample.WorstMs:0.0}ms | pres={presMs:0.0}ms | worst={wFrameMs:0.0}ms(pres={wPresMs:0.0} gc=+{wG0}/+{wG1}/+{wG2}) | heap={heapMiB}MiB gc=+{d0}/+{d1}/+{d2} | thermal={AdpfPatch.CurrentThermalPressure}({headroomText}) | dustCap={Main.maxDustToDraw} | rt rn={forcedRenderNow} empty={emptyMaskText}"));
            }
        }
    }

    internal static void RecordHistorySample(float frameMs)
    {
        if (!float.IsFinite(frameMs) || frameMs < 0f) return;
        historyFrameMs[historyHead] = frameMs;
        historyHead = (historyHead + 1) % historyFrameMs.Length;
        if (historyCount < historyFrameMs.Length) historyCount++;
    }

    internal static int CopyRecentHistory(float[]? destination)
    {
        if (destination is null || destination.Length == 0) return 0;
        int count = Math.Min(historyCount, destination.Length);
        int start = (historyHead - count + historyFrameMs.Length) % historyFrameMs.Length;
        for (int i = 0; i < count; i++)
            destination[i] = historyFrameMs[(start + i) % historyFrameMs.Length];
        return count;
    }

    private static void ResetPhaseWindow()
    {
        phaseFrames = 0;
        updateTicks = 0;
        drawTotalTicks = 0;
        lightTicks = 0;
        fxTicks = 0;
        presentTicks = 0;
        rtBuildTicks = 0;
        frameUpdateTicks = 0;
        frameMainUpdateTicks = 0;
        frameDrawTotalTicks = 0;
        frameMainDrawTicks = 0;
        frameLightTicks = 0;
        frameFxTicks = 0;
        frameRtBuildTicks = 0;
        worstFrameMs = 0;
        worstUpdateTicks = 0;
        worstMainUpdateTicks = 0;
        worstLightTicks = 0;
        worstDrawExclTicks = 0;
        worstMainDrawTicks = 0;
        worstRtBuildTicks = 0;
        worstFxTicks = 0;
        worstPresentTicks = 0;
        worstGc0 = 0;
        worstGc1 = 0;
        worstGc2 = 0;
    }
}
