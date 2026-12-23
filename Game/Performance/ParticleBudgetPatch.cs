using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Platform;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.GameContent;
using Terraria.Graphics.Renderers;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Provides opt-in off-screen culling for visual dust, gore, and world particles,
/// plus a configurable soft dust budget with optional ADPF thermal step-down.
/// </summary>
public static class ParticleBudgetPatch
{
    internal const float DefaultDustCullMargin = 480f;
    internal const float LowEndDustCullMargin = 240f;
    internal const float SpecialDustCullMargin = 1080f;
    internal const float GoreSpawnMargin = 480f;
    internal const float LowEndGoreSpawnMargin = 240f;
    internal const float GoreDrawMargin = 320f;
    internal const float LowEndGoreDrawMargin = 200f;
    internal const float GoreUpdateMargin = 320f;
    internal const float LowEndGoreUpdateMargin = 200f;
    internal const float GoreDeactivateMargin = 640f;
    internal const float LowEndGoreDeactivateMargin = 400f;
    internal const int ThermalWarmDustBudget = 4500;
    internal const int ThermalThrottlingDustBudget = 3000;

    private delegate void DoUpdateInWorldOrig(Main main, Stopwatch sw);
    private delegate void DoUpdateInWorldHook(DoUpdateInWorldOrig orig, Main main, Stopwatch sw);
    private delegate int NewDustOrig(Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);
    private delegate int NewDustHook(NewDustOrig orig, Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);
    private delegate void UpdateDustOrig();
    private delegate void UpdateDustHook(UpdateDustOrig orig);
    private delegate void ParticleDrawOrig(ParticleRenderer self, SpriteBatch spriteBatch);
    private delegate void ParticleDrawHook(ParticleDrawOrig orig, ParticleRenderer self, SpriteBatch spriteBatch);
    private delegate int NewGoreOrig(IEntitySource source, Vector2 position, Vector2 velocity, int type, float scale);
    private delegate int NewGoreHook(NewGoreOrig orig, IEntitySource source, Vector2 position, Vector2 velocity, int type, float scale);
    private delegate void GoreUpdateOrig(Gore self);
    private delegate void GoreUpdateHook(GoreUpdateOrig orig, Gore self);

    private static int _configuredDustBudget;
    private static int _effectiveDustBudget;
    private static bool _dustCullEnabled;
    private static bool _budgetCountedThisTick;
    private static string _thermalStepDownMode = PerfConfig.ThermalModeOff;
    private static bool _lowEndMargins;
    private static Func<AndroidThermalPressure>? _getThermalPressure;
    private static AndroidThermalPressure _lastLoggedThermalPressure = AndroidThermalPressure.Normal;
    private static int _lastObservedActiveDust = -1;
    private static int _dustSpawnedSinceCull;
    private static bool _viewportCacheInitialized;
    private static bool _cachedViewportValid;
    private static bool _cachedHasCamera;
    private static float _cachedScreenX;
    private static float _cachedScreenY;
    private static int _cachedScreenWidth;
    private static int _cachedScreenHeight;
    private static float _cachedZoomX;
    private static float _cachedZoomY;
    private static float _cachedViewportLeft;
    private static float _cachedViewportTop;
    private static float _cachedViewportWidth;
    private static float _cachedViewportHeight;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config, Func<AndroidThermalPressure> getThermalPressure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(getThermalPressure);

        var created = new List<IDisposable>();
        string thermalMode = config.EffectiveThermalStepDownMode;
        bool thermalEnabled = !string.Equals(thermalMode, PerfConfig.ThermalModeOff, StringComparison.Ordinal);
        bool needDustBudget = (config.MaxActiveDustBudget > 0 && config.MaxActiveDustBudget < PerfConfig.MaxDustBudget) || thermalEnabled;
        bool needDustCull = config.OffscreenDustCulling;
        bool needGoreCull = config.OffscreenGoreCulling;

        if (!needDustBudget && !needDustCull && !needGoreCull)
        {
            ResetState();
            return created;
        }

        _configuredDustBudget = config.MaxActiveDustBudget;
        _effectiveDustBudget = config.MaxActiveDustBudget;
        _dustCullEnabled = needDustCull;
        _thermalStepDownMode = thermalMode;
        _lowEndMargins = config.LowEndCullMargins;
        _getThermalPressure = getThermalPressure;
        _lastLoggedThermalPressure = AndroidThermalPressure.Normal;

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.particles", priority: 900);

            if (needDustBudget)
            {
                created.Add(new Hook(
                    PerfPatchManager.Method(typeof(Main), "DoUpdateInWorld", typeof(Stopwatch)),
                    (DoUpdateInWorldHook)OnDoUpdateInWorld,
                    hookOrder));
            }

            if (needDustCull || needDustBudget)
            {
                created.Add(new Hook(
                    PerfPatchManager.Method(
                        typeof(Dust),
                        nameof(Dust.NewDust),
                        typeof(Vector2), typeof(int), typeof(int), typeof(int),
                        typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float)),
                    (NewDustHook)OnNewDust,
                    hookOrder));
            }

            if (needDustCull)
            {
                // Vanilla has another viewport check inside NewDust. Preserve its
                // allocation logic while allowing repositioned and modded spawns.
                var viewport = IlConflictGuard.TryInstallILHook("ParticleBudget.DustViewport",
                    PerfPatchManager.Method(typeof(Dust), nameof(Dust.NewDust), typeof(Vector2), typeof(int),
                        typeof(int), typeof(int), typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float)),
                    TryPatchDustViewport, skipIfExternalILHook: false, config: hookOrder);
                if (viewport.Hook is not null) created.Add(viewport.Hook);
                created.Add(new Hook(
                    PerfPatchManager.Method(typeof(Dust), nameof(Dust.UpdateDust)),
                    (UpdateDustHook)OnUpdateDust,
                    hookOrder));

                created.Add(new Hook(
                    PerfPatchManager.Method(typeof(ParticleRenderer), nameof(ParticleRenderer.Draw), typeof(SpriteBatch)),
                    (ParticleDrawHook)OnParticleRendererDraw,
                    hookOrder));
            }

            if (needGoreCull)
            {
                created.Add(new Hook(
                    PerfPatchManager.Method(
                        typeof(Gore),
                        nameof(Gore.NewGore),
                        typeof(IEntitySource), typeof(Vector2), typeof(Vector2), typeof(int), typeof(float)),
                    (NewGoreHook)OnNewGore,
                    hookOrder));

                created.Add(new Hook(
                    PerfPatchManager.Method(typeof(Gore), nameof(Gore.Update)),
                    (GoreUpdateHook)OnGoreUpdate,
                    hookOrder));

                GuardedHookResult drawGoreResult = IlConflictGuard.TryInstallILHook(
                    "ParticleBudget.DrawGore",
                    PerfPatchManager.Method(typeof(Main), "DrawGore"),
                    TryApplyDrawGoreCull,
                    config: hookOrder);
                if (drawGoreResult.Hook is not null)
                {
                    created.Add(drawGoreResult.Hook);
                }

                GuardedHookResult drawGoreBehindResult = IlConflictGuard.TryInstallILHook(
                    "ParticleBudget.DrawGoreBehind",
                    PerfPatchManager.Method(typeof(Main), "DrawGoreBehind"),
                    TryApplyDrawGoreCull,
                    config: hookOrder);
                if (drawGoreBehindResult.Hook is not null)
                {
                    created.Add(drawGoreBehindResult.Hook);
                }
            }

            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfParticle] Active: dustCull={(needDustCull ? "on" : "off")}, " +
                $"goreCull={(needGoreCull ? "on" : "off")}, dustBudget={config.MaxActiveDustBudget}, " +
                $"lowEndMargins={(config.LowEndCullMargins ? "on" : "off")}, " +
                $"thermalStep={thermalMode}.");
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

    internal static int ComputeEffectiveDustBudget(
        int configuredBudget,
        bool thermalAutoStepDown,
        AndroidThermalPressure pressure) =>
        ComputeEffectiveDustBudget(
            configuredBudget,
            thermalAutoStepDown ? PerfConfig.ThermalModeOn : PerfConfig.ThermalModeOff,
            pressure);

    internal static int ComputeEffectiveDustBudget(
        int configuredBudget,
        string thermalStepDownMode,
        AndroidThermalPressure pressure)
    {
        int effective = configuredBudget > 0
            ? Math.Clamp(configuredBudget, PerfConfig.MinDustBudget, PerfConfig.MaxDustBudget)
            : 0;

        if (string.Equals(thermalStepDownMode, PerfConfig.ThermalModeOff, StringComparison.Ordinal))
        {
            return effective;
        }

        if (string.Equals(thermalStepDownMode, PerfConfig.ThermalModeLight, StringComparison.Ordinal))
        {
            // Light mode ignores Warm and applies a gentle 75% dust step-down only when Throttling.
            if (pressure >= AndroidThermalPressure.Throttling)
            {
                return effective > 0
                    ? Math.Max(PerfConfig.MinDustBudget, (effective * 3) / 4)
                    : ThermalWarmDustBudget;
            }

            return effective;
        }

        if (pressure == AndroidThermalPressure.Warm)
        {
            return effective > 0
                ? Math.Max(PerfConfig.MinDustBudget, (effective * 3) / 4)
                : ThermalWarmDustBudget;
        }

        if (pressure >= AndroidThermalPressure.Throttling)
        {
            return effective > 0
                ? Math.Max(PerfConfig.MinDustBudget, effective / 2)
                : ThermalThrottlingDustBudget;
        }

        return effective;
    }

    internal static float GetDustCullMargin(int dustType) =>
        (dustType >= 130 && dustType <= 134) ||
        (dustType >= 219 && dustType <= 223) ||
        dustType == 226 ||
        dustType == 278 ||
        dustType >= DustID.Count
            ? SpecialDustCullMargin
            : (_lowEndMargins ? LowEndDustCullMargin : DefaultDustCullMargin);

    internal static bool ShouldRunPreUpdateDustCull(int prevActiveDust, int limit, uint gameUpdateCount)
    {
        if (limit <= 0 || prevActiveDust <= 0)
        {
            return false;
        }

        int highPressureThreshold = Math.Max(128, limit / 2);
        return prevActiveDust >= highPressureThreshold || (gameUpdateCount & 3u) == 0u;
    }

    internal static bool TryGetViewport(out float left, out float top, out float width, out float height)
    {
        int sw = Main.screenWidth;
        int sh = Main.screenHeight;
        if (sw <= 0 || sh <= 0)
        {
            left = 0f;
            top = 0f;
            width = 0f;
            height = 0f;
            return false;
        }

        float sx = Main.screenPosition.X;
        float sy = Main.screenPosition.Y;
        bool hasCamera = Main.Camera is not null && Main.GameViewMatrix is not null;
        float zoomX = hasCamera ? Main.GameViewMatrix!.Zoom.X : 1f;
        float zoomY = hasCamera ? Main.GameViewMatrix!.Zoom.Y : 1f;

        if (_viewportCacheInitialized &&
            _cachedHasCamera == hasCamera &&
            _cachedScreenX == sx &&
            _cachedScreenY == sy &&
            _cachedScreenWidth == sw &&
            _cachedScreenHeight == sh &&
            _cachedZoomX == zoomX &&
            _cachedZoomY == zoomY)
        {
            left = _cachedViewportLeft;
            top = _cachedViewportTop;
            width = _cachedViewportWidth;
            height = _cachedViewportHeight;
            return _cachedViewportValid;
        }

        if (hasCamera)
        {
            Vector2 scaledSize = Main.Camera!.ScaledSize;
            if (scaledSize.X > 0f && scaledSize.Y > 0f)
            {
                Vector2 scaledPos = Main.Camera.ScaledPosition;
                left = scaledPos.X;
                top = scaledPos.Y;
                width = scaledSize.X;
                height = scaledSize.Y;
                CacheViewport(hasCamera, sx, sy, sw, sh, zoomX, zoomY, left, top, width, height, valid: true);
                return true;
            }
        }

        left = sx;
        top = sy;
        width = sw;
        height = sh;
        CacheViewport(hasCamera, sx, sy, sw, sh, zoomX, zoomY, left, top, width, height, valid: true);
        return true;
    }

    private static void CacheViewport(
        bool hasCamera,
        float sx,
        float sy,
        int sw,
        int sh,
        float zoomX,
        float zoomY,
        float left,
        float top,
        float width,
        float height,
        bool valid)
    {
        _cachedHasCamera = hasCamera;
        _cachedScreenX = sx;
        _cachedScreenY = sy;
        _cachedScreenWidth = sw;
        _cachedScreenHeight = sh;
        _cachedZoomX = zoomX;
        _cachedZoomY = zoomY;
        _cachedViewportLeft = left;
        _cachedViewportTop = top;
        _cachedViewportWidth = width;
        _cachedViewportHeight = height;
        _cachedViewportValid = valid;
        _viewportCacheInitialized = true;
    }

    internal static bool IsPointWithinPaddedBounds(
        Vector2 position,
        float left,
        float top,
        float width,
        float height,
        float margin) =>
        position.X >= left - margin &&
        position.X <= left + width + margin &&
        position.Y >= top - margin &&
        position.Y <= top + height + margin;

    internal static bool IsRectWithinPaddedBounds(
        float x,
        float y,
        int rectWidth,
        int rectHeight,
        float left,
        float top,
        float width,
        float height,
        float margin)
    {
        float maxX = x + Math.Max(0, rectWidth);
        float maxY = y + Math.Max(0, rectHeight);
        return maxX >= left - margin &&
            x <= left + width + margin &&
            maxY >= top - margin &&
            y <= top + height + margin;
    }

    private static void OnDoUpdateInWorld(DoUpdateInWorldOrig orig, Main main, Stopwatch sw)
    {
        if (!Main.dedServ)
        {
            AndroidThermalPressure pressure = _getThermalPressure?.Invoke() ?? AndroidThermalPressure.Normal;
            int effective = ComputeEffectiveDustBudget(_configuredDustBudget, _thermalStepDownMode, pressure);
            _effectiveDustBudget = effective;
            _budgetCountedThisTick = false;

            if (!string.Equals(_thermalStepDownMode, PerfConfig.ThermalModeOff, StringComparison.Ordinal) &&
                pressure != _lastLoggedThermalPressure)
            {
                _lastLoggedThermalPressure = pressure;
                Console.WriteLine($"[MobilePerfParticle] Thermal pressure={pressure}; effectiveDustBudget={effective}.");
            }
        }

        orig(main, sw);
    }

    internal static bool TryPatchDustViewport(ILContext il)
    {
        var c = new ILCursor(il);
        if (!c.TryGotoNext(MoveType.After, i => i.MatchCall<Rectangle>(nameof(Rectangle.Intersects)) &&
                i.Operand is MethodReference m && m.ReturnType.MetadataType == MetadataType.Boolean))
            return false;

        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Ldarg_3);
        c.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParticleBudgetPatch), nameof(AcceptDustViewport),
            typeof(bool), typeof(Vector2), typeof(int))));
        return true;
    }

    internal static bool AcceptDustViewport(bool vanilla, Vector2 position, int type) =>
        vanilla || position == Vector2.Zero || type >= DustID.Count;

    private static int OnNewDust(
        NewDustOrig orig,
        Vector2 position,
        int width,
        int height,
        int type,
        float speedX,
        float speedY,
        int alpha,
        Color newColor,
        float scale)
    {
        bool dummySpawn = position == Vector2.Zero;
        if (_dustCullEnabled && !dummySpawn && !Main.gameMenu &&
            !Main.gamePaused &&
            !WorldGen.gen &&
            !Main.dedServ &&
            TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            float margin = GetDustCullMargin(type);
            if (!IsRectWithinPaddedBounds(position.X, position.Y, width, height, vLeft, vTop, vWidth, vHeight, margin))
            {
                return Main.maxDust;
            }
        }

        // Count only on reaching the estimated limit, at most once per world tick.
        // Successful spawns update the upper bound in O(1), including during bursts.
        if (_effectiveDustBudget is > 0 and < Main.maxDust && Main.dust is not null &&
            IsDustBudgetFull(Main.dust, _effectiveDustBudget, ref _lastObservedActiveDust,
                ref _dustSpawnedSinceCull, ref _budgetCountedThisTick))
        {
            return Main.maxDust;
        }

        int index = orig(position, width, height, type, speedX, speedY, alpha, newColor, scale);
        if (index < Main.maxDust)
        {
            _dustSpawnedSinceCull++;
        }

        return index;
    }

    internal static bool IsDustBudgetFull(Dust[] dusts, int budget, ref int observed, ref int spawned, ref bool counted)
    {
        if (!counted && (observed < 0 || observed + spawned >= budget))
        {
            observed = 0;
            int limit = Math.Min(dusts.Length, Main.maxDust);
            for (int i = 0; i < limit; i++)
            {
                if (dusts[i]?.active == true) observed++;
            }
            counted = true;
            spawned = 0;
        }
        return observed + spawned >= budget;
    }

    private static void OnUpdateDust(UpdateDustOrig orig)
    {
        if (!Main.gameMenu &&
            !Main.gamePaused &&
            !Main.dedServ &&
            Main.dust is not null)
        {
            int limit = Math.Min(Main.maxDustToDraw, Main.dust.Length);
            int estimatedActive = _lastObservedActiveDust < 0
                ? limit
                : _lastObservedActiveDust + _dustSpawnedSinceCull;
            if (ShouldRunPreUpdateDustCull(estimatedActive, limit, Main.GameUpdateCount) &&
                TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
            {
                int remainingActive = 0;
                for (int i = 0; i < limit; i++)
                {
                    Dust? d = Main.dust[i];
                    if (d is null || !d.active)
                    {
                        continue;
                    }

                    float margin = GetDustCullMargin(d.type) + 16f * Math.Max(0f, d.scale - 1f) + Math.Max(Math.Abs(d.velocity.X), Math.Abs(d.velocity.Y));
                    if (!IsPointWithinPaddedBounds(d.position, vLeft, vTop, vWidth, vHeight, margin))
                    {
                        d.active = false;
                    }
                    else
                    {
                        remainingActive++;
                    }
                }

                _budgetCountedThisTick = true;
                _lastObservedActiveDust = remainingActive;
                _dustSpawnedSinceCull = 0;
            }
        }

        orig();
    }

    private static void OnParticleRendererDraw(ParticleDrawOrig orig, ParticleRenderer self, SpriteBatch spriteBatch)
    {
        if ((!ReferenceEquals(self, Main.ParticleSystem_World_BehindPlayers) &&
             !ReferenceEquals(self, Main.ParticleSystem_World_OverPlayers)) ||
            Main.gameMenu ||
            !TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            orig(self, spriteBatch);
            return;
        }

        List<IParticle> particles = self.Particles;
        for (int i = 0; i < particles.Count; i++)
        {
            IParticle particle = particles[i];
            if (particle.ShouldBeRemovedFromRenderer)
            {
                continue;
            }

            if (particle is ABasicParticle basic &&
                CanCullParticle(basic) &&
                !IsPointWithinPaddedBounds(basic.LocalPosition + self.Settings.AnchorPosition, vLeft, vTop, vWidth, vHeight,
                    _lowEndMargins ? LowEndDustCullMargin : DefaultDustCullMargin))
            {
                continue;
            }

            particle.Draw(ref self.Settings, spriteBatch);
        }
    }

    private static int OnNewGore(
        NewGoreOrig orig,
        IEntitySource source,
        Vector2 position,
        Vector2 velocity,
        int type,
        float scale)
    {
        if (type > 0 && position != Vector2.Zero &&
            !Main.gameMenu &&
            !Main.gamePaused &&
            !WorldGen.gen &&
            !Main.dedServ &&
            TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight) &&
            !IsPointWithinPaddedBounds(position, vLeft, vTop, vWidth, vHeight,
                (_lowEndMargins ? LowEndGoreSpawnMargin : GoreSpawnMargin) * Math.Max(1f, scale)))
        {
            return Main.maxGore;
        }

        return orig(source, position, velocity, type, scale);
    }

    private static void OnGoreUpdate(GoreUpdateOrig orig, Gore self)
    {
        if (self.active &&
            !Main.gameMenu &&
            !Main.gamePaused &&
            !Main.dedServ &&
            TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            float deactivateMargin = _lowEndMargins ? LowEndGoreDeactivateMargin : GoreDeactivateMargin;
            float updateMargin = _lowEndMargins ? LowEndGoreUpdateMargin : GoreUpdateMargin;
            if (!IsGoreVisible(self, vLeft, vTop, vWidth, vHeight, deactivateMargin))
            {
                self.active = false;
                return;
            }

            if (!IsGoreVisible(self, vLeft, vTop, vWidth, vHeight, updateMargin))
            {
                self.timeLeft -= 2;
                if (self.timeLeft <= 0)
                {
                    self.active = false;
                }

                return;
            }
        }

        orig(self);
    }

    internal static bool TryApplyDrawGoreCull(ILContext il)
    {
        int indexLocal = -1;
        ILLabel? continueLabel = null;

        bool matched = IlConflictGuard.HasExpectedPattern(
            il,
            i => i.MatchLdsfld(typeof(Main), nameof(Main.gore)),
            i => i.MatchLdloc(out indexLocal),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchLdfld(typeof(Gore), nameof(Gore.active)),
            i => i.MatchBrfalse(out continueLabel),
            i => i.MatchLdsfld(typeof(Main), nameof(Main.gore)),
            i => i.MatchLdloc(indexLocal),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchLdfld(typeof(Gore), nameof(Gore.type)),
            i => i.MatchLdcI4(0),
            i => i.MatchBle(out _));

        if (!matched || indexLocal < 0 || continueLabel is null)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdfld(typeof(Gore), nameof(Gore.type)),
                i => i.MatchLdcI4(0),
                i => i.MatchBle(out _)))
        {
            return false;
        }

        cursor.MoveAfterLabels();
        cursor.Emit(OpCodes.Ldloc, indexLocal);
        cursor.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParticleBudgetPatch), nameof(ShouldDrawGore), typeof(int))));
        cursor.Emit(OpCodes.Brfalse, continueLabel);
        return true;
    }

    internal static bool IsGoreVisible(Gore gore, float left, float top, float width, float height, float margin)
    {
        // Avoid loading textures just to cull. AABBRectangle uses the current
        // source frame and scale, but returns a 1x1 origin box before loading.
        var assets = TextureAssets.Gore;
        if (assets is null || (uint)gore.type >= (uint)assets.Length || assets[gore.type]?.IsLoaded != true)
            return true;
        Rectangle bounds = gore.AABBRectangle;
        return IsRectWithinPaddedBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height, left, top, width, height, margin);
    }

    internal static bool CanCullParticle(ABasicParticle particle) =>
        particle.GetType().Assembly == typeof(ABasicParticle).Assembly &&
        Math.Abs(particle.Scale.X) <= 1f && Math.Abs(particle.Scale.Y) <= 1f;

    private static bool ShouldDrawGore(int index)
    {
        Gore[]? gores = Main.gore;
        if (gores is null || (uint)index >= (uint)gores.Length)
        {
            return true;
        }

        Gore? gore = gores[index];
        if (gore is null || !gore.active)
        {
            return false;
        }

        if (!TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            return true;
        }

        return IsGoreVisible(gore, vLeft, vTop, vWidth, vHeight,
            _lowEndMargins ? LowEndGoreDrawMargin : GoreDrawMargin);
    }

    private static void ResetState()
    {
        _configuredDustBudget = 0;
        _effectiveDustBudget = 0;
        _dustCullEnabled = false;
        _budgetCountedThisTick = false;
        _thermalStepDownMode = PerfConfig.ThermalModeOff;
        _lowEndMargins = false;
        _getThermalPressure = null;
        _lastLoggedThermalPressure = AndroidThermalPressure.Normal;
        _lastObservedActiveDust = -1;
        _dustSpawnedSinceCull = 0;
        _viewportCacheInitialized = false;
        _cachedViewportValid = false;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
