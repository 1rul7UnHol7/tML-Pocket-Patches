using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Xna.Framework;
using MobileLauncher.Bootstrap.Platform;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Throttles per-frame <c>Main.DoLightTiles</c> refreshes according to
/// <see cref="PerfConfig.LightingUpdateBudget"/> while always preserving immediate
/// lighting updates on teleports, camera jumps, mode changes, and <c>Main.renderNow</c>.
/// </summary>
public static class LightingBudgetPatch
{
    private delegate void DoUpdateInWorldOrig(Main main, Stopwatch sw);
    private delegate void DoUpdateInWorldHook(DoUpdateInWorldOrig orig, Main main, Stopwatch sw);
    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);
    private delegate void DoLightTilesOrig(Main main);
    private delegate void DoLightTilesHook(DoLightTilesOrig orig, Main main);

    private static int _configuredLightingBudget;
    private static bool _thermalAutoStepDown;
    private static Func<AndroidThermalPressure>? _getThermalPressure;
    private static AndroidThermalPressure _lastLoggedThermalPressure = AndroidThermalPressure.Normal;

    private static long _simTickCounter;
    private static uint _lastGameUpdateCount = uint.MaxValue;
    private static long _lastLightSimTick;
    private static int _skippedCalls;
    private static int _savedRenderCount = -1;
    private static bool _hasLastLightState;
    private static Vector2 _lastLightScreenPos;
    private static LightMode _lastLightMode;

    // Lighting installs before RenderTargetCachePatch, so its live flag is still false here.
    internal static bool NeedsBackBufferRestore(int renderTargetCadence) => renderTargetCadence <= 0;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config, Func<AndroidThermalPressure> getThermalPressure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(getThermalPressure);

        var created = new List<IDisposable>();
        // Light thermal mode preserves lighting cadence and only softens dust budget.
        bool thermalLightingStep = string.Equals(config.EffectiveThermalStepDownMode, PerfConfig.ThermalModeOn, StringComparison.Ordinal);
        // Budget <= 1 means every-frame lighting: skip hooking DoLightTiles entirely unless thermal step-down can raise it.
        if (config.LightingUpdateBudget <= 1 && !thermalLightingStep)
        {
            ResetState();
            return created;
        }

        if (DetectHighFpsSupportMod())
        {
            ResetState();
            Console.WriteLine("[MobilePerfLighting] HighFPSSupport detected; skipping DoLightTiles throttle hook.");
            return created;
        }

        _configuredLightingBudget = config.LightingUpdateBudget;
        _thermalAutoStepDown = thermalLightingStep;
        _getThermalPressure = getThermalPressure;
        _lastLoggedThermalPressure = AndroidThermalPressure.Normal;
        _simTickCounter = 0;
        _lastGameUpdateCount = uint.MaxValue;
        _lastLightSimTick = 0;
        _skippedCalls = 0;
        _savedRenderCount = -1;
        _hasLastLightState = false;
        _lastLightScreenPos = Vector2.Zero;
        _lastLightMode = default;

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.lighting", priority: 900);
            var drawOrder = new DetourConfig("app.com.tmlpocket.perf.lighting.draw", priority: 840);
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "DoUpdateInWorld", typeof(Stopwatch)),
                (DoUpdateInWorldHook)OnDoUpdateInWorld,
                hookOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "DoDraw", typeof(GameTime)),
                (DoDrawHook)OnDoDraw,
                drawOrder));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "DoLightTiles"),
                (DoLightTilesHook)OnDoLightTiles,
                hookOrder));
            if (NeedsBackBufferRestore(config.RenderTargetCadence))
            {
                MethodInfo doDraw = PerfPatchManager.Method(typeof(Main), "DoDraw", typeof(GameTime));
                created.Add(new ILHook(doDraw, il =>
                {
                    RenderTargetCachePatch.TryPatchDoDrawBackBufferRestore(il);
                }, drawOrder));
            }
            created.Insert(0, new StateResetDisposable());

            Console.WriteLine(
                $"[MobilePerfLighting] Active: lightingBudget={config.LightingUpdateBudget}, " +
                $"thermalStep={config.EffectiveThermalStepDownMode}, " +
                $"backbufferRestore={(NeedsBackBufferRestore(config.RenderTargetCadence) ? RenderTargetCachePatch.BackBufferRestoreStatus : "cadence")}.");
            return created;
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            throw;
        }
    }

    internal static int ComputeEffectiveLightingBudget(
        int configuredBudget,
        bool thermalAutoStepDown,
        AndroidThermalPressure pressure)
    {
        int effective = configuredBudget > 0
            ? Math.Clamp(configuredBudget, PerfConfig.MinLightingCadence, PerfConfig.MaxLightingCadence)
            : 0;

        if (!thermalAutoStepDown || pressure < AndroidThermalPressure.Throttling)
        {
            return effective;
        }

        return effective <= 0
            ? PerfConfig.MinLightingCadence
            : Math.Min(PerfConfig.MaxLightingCadence, effective + 1);
    }

    internal static bool ShouldRunLightingPass(
        int effectiveBudget,
        long currentSimTick,
        long lastLightSimTick,
        int skippedCalls,
        bool hasLastState,
        bool renderNow,
        bool cameraJumped,
        bool modeChanged)
    {
        if (effectiveBudget <= 0 || !hasLastState || renderNow || cameraJumped || modeChanged)
        {
            return true;
        }

        if (effectiveBudget == 1)
        {
            return currentSimTick != lastLightSimTick;
        }

        long simDelta = currentSimTick - lastLightSimTick;
        if (simDelta >= effectiveBudget)
        {
            return true;
        }

        return skippedCalls >= effectiveBudget * 2;
    }

    internal static bool HasCameraJumped(Vector2 currentScreenPos, Vector2 lastScreenPos, int offScreenRange)
    {
        float threshold = Math.Max(128f, offScreenRange * 0.75f);
        return Vector2.DistanceSquared(currentScreenPos, lastScreenPos) > threshold * threshold;
    }

    private static void OnDoUpdateInWorld(DoUpdateInWorldOrig orig, Main main, Stopwatch sw)
    {
        if (!Main.dedServ)
        {
            // Guard against HighFpsFramePatch.TickSplit invoking DoUpdateInWorld 4x per tick.
            uint updateCount = Main.GameUpdateCount;
            if (updateCount != _lastGameUpdateCount)
            {
                _lastGameUpdateCount = updateCount;
                _simTickCounter++;
            }
        }

        orig(main, sw);
    }

    private static void OnDoLightTiles(DoLightTilesOrig orig, Main main)
    {
        if (Main.dedServ || Main.gameMenu || Main.gamePaused || Main.drawSkip)
        {
            RestoreSavedRenderCount();
            orig(main);
            RecordLightPass();
            return;
        }

        AndroidThermalPressure pressure = _getThermalPressure?.Invoke() ?? AndroidThermalPressure.Normal;
        if (_thermalAutoStepDown && pressure != _lastLoggedThermalPressure)
        {
            _lastLoggedThermalPressure = pressure;
            int loggedBudget = ComputeEffectiveLightingBudget(_configuredLightingBudget, true, pressure);
            Console.WriteLine($"[MobilePerfLighting] Thermal pressure={pressure}; effectiveLightingBudget={loggedBudget}.");
        }

        int effectiveBudget = ComputeEffectiveLightingBudget(_configuredLightingBudget, _thermalAutoStepDown, pressure);
        bool cameraJumped = _hasLastLightState && HasCameraJumped(Main.screenPosition, _lastLightScreenPos, Main.offScreenRange);
        bool modeChanged = _hasLastLightState && Lighting.Mode != _lastLightMode;

        if (ShouldRunLightingPass(
                effectiveBudget,
                _simTickCounter,
                _lastLightSimTick,
                _skippedCalls,
                _hasLastLightState,
                Main.renderNow || Main.renderCount >= 4,
                cameraJumped,
                modeChanged))
        {
            RestoreSavedRenderCount();
            orig(main);
            RecordLightPass();
            return;
        }

        // Park renderCount at -1 while throttled only when RenderTargetCachePatch isn't already pacing
        // the round-robin (avoids cadence/lighting phase-lock freezing offscreen RT refreshes).
        if (!RenderTargetCachePatch.IsRoundRobinManaged &&
            !RenderTargetCachePatch.RebuildRequiredThisFrame &&
            Main.renderCount is >= 0 and <= 3)
        {
            _savedRenderCount = Main.renderCount;
            Main.renderCount = -1;
        }

        _skippedCalls++;
    }

    private static void OnDoDraw(DoDrawOrig orig, Main main, GameTime gameTime)
    {
        try
        {
            orig(main, gameTime);
        }
        finally
        {
            RestoreSavedRenderCount();
        }
    }

    internal static int ComputeRestoredRenderCount(int currentRenderCount, int savedRenderCount) =>
        currentRenderCount <= 0 && savedRenderCount >= 0 ? savedRenderCount : currentRenderCount;

    private static void RestoreSavedRenderCount()
    {
        // Main.DoDraw increments renderCount from -1 to 0 at end-of-frame; restore in either <= 0 state.
        Main.renderCount = ComputeRestoredRenderCount(Main.renderCount, _savedRenderCount);
        _savedRenderCount = -1;
    }

    private static void RecordLightPass()
    {
        _lastLightSimTick = _simTickCounter;
        _lastLightScreenPos = Main.screenPosition;
        _lastLightMode = Lighting.Mode;
        _hasLastLightState = true;
        _skippedCalls = 0;
    }

    private static void ResetState()
    {
        if (_savedRenderCount >= 0 && Main.renderCount <= 0)
        {
            Main.renderCount = _savedRenderCount;
        }
        else if (Main.renderCount == -1)
        {
            Main.renderCount = 0;
        }

        _configuredLightingBudget = 0;
        _thermalAutoStepDown = false;
        _getThermalPressure = null;
        _lastLoggedThermalPressure = AndroidThermalPressure.Normal;
        _simTickCounter = 0;
        _lastGameUpdateCount = uint.MaxValue;
        _lastLightSimTick = 0;
        _skippedCalls = 0;
        _savedRenderCount = -1;
        _hasLastLightState = false;
        _lastLightScreenPos = Vector2.Zero;
        _lastLightMode = default;
    }

    private static bool DetectHighFpsSupportMod()
    {
        try
        {
            return ModLoader.HasMod("HighFPSSupport");
        }
        catch
        {
            return false;
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
