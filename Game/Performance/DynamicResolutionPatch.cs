using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Effects;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 11 #30: Opt-in lossless-effects smart 60 FPS Dynamic Resolution Scaling + FidelityFX-style
/// CAS sharpening (<c>PerfConfig.DynamicResolutionScale</c> or <c>TML_DYNAMIC_RESOLUTION=1</c>, off by default).
/// <list type="bullet">
/// <item>Slides world capture resolution across a 4-step ladder (<c>100% -&gt; 92% -&gt; 85% -&gt; 78%</c>)
/// driven by <see cref="AdpfPatch.LastSmoothedFrameMs"/> and <see cref="AdpfPatch.GovernorState"/>
/// with strict hysteresis cooldowns (0 <c>Main.InitTargets()</c> churn).</item>
/// <item>Preserves 100% of particles, lighting, shaders, and native-resolution UI/HUD/text.</item>
/// <item>Upscales scaled world frames to the native backbuffer with a 5-tap CAS sharpening pixel shader.</item>
/// </list>
/// </summary>
internal static class DynamicResolutionPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static readonly float[] ScaleLadder = { 1.00f, 0.92f, 0.85f, 0.78f };
    private const int StepDownCooldownFrames = 45;
    private const int StepUpCooldownFrames = 120;
    private const float StepDownBudgetRatio = 0.91f; // ~15.2 ms at 60 FPS
    private const float StepUpBudgetRatio = 0.72f;   // ~12.0 ms at 60 FPS
    private const float DefaultCasSharpness = 0.55f;

    // Compiled fx_2_0 (ps_3_0, /Op no preshader) 5-tap FidelityFX-style CAS sharpening shader.
    private static readonly byte[] DrsCasEffectBytes = Convert.FromBase64String(
        "AQn//qgAAAAAAAAAAwAAAAEAAAAwAAAAAAAAAAAAAAAEAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAWAAAAVGV4ZWxTaXplQW5kU2hhcnBuZXNzA" +
        "AAACgAAAAQAAABkAAAAAAAAAAAAAAAAAAAADwAAAFRleHR1cmVTYW1wbGVyAAABAAAADwAAAAQAAAAAAAAAAAAAAAAAAAAGAAAAUGFzczAAAA" +
        "AHAAAARHJzQ2FzAAACAAAAAQAAAAMAAAACAAAABAAAACAAAAAAAAAAAAAAAEwAAABgAAAAAAAAAAAAAACcAAAAAAAAAAEAAACQAAAAAAAAAAE" +
        "AAACTAAAAAAAAAHwAAAB4AAAAAAAAAAEAAAAAAAAAAAAAAP////8AAAAAAAAAAKwDAAAAA////v80AENUQUIcAAAAowAAAAAD//8CAAAAHAAA" +
        "AAABACCcAAAARAAAAAIAAAABAAAAXAAAAGwAAAB8AAAAAwAAAAEAAgCMAAAAAAAAAFRleGVsU2l6ZUFuZFNoYXJwbmVzcwCrqwEAAwABAAQAA" +
        "QAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVGV4dHVyZVNhbXBsZXIAqwQADAABAAEAAQAAAAAAAABwc18zXzAATWljcm9zb2Z0IChSKSBITFNMIF" +
        "NoYWRlciBDb21waWxlciAxMC4xAKtRAAAFAQAPoAAAAAAAAIC/AACAPxe30ThRAAAFAgAPoJqZmT0AAAC+AACAQAAAgD8fAAACCgAAgAAAD5A" +
        "fAAACBQAAgAEAA5AfAAACAAAAkAAID6ABAAACAAAHgAEA5KAEAAAEAQAPgAAARaAAABSAAQBEkEIAAAMCAA+AAQDkgAAI5KBCAAADAQAPgAEA" +
        "7oAACOSgCgAAAwMAB4ABAOSAAgDkgAQAAAQAAA+AAABUoAAAgoABAESQQgAAAwQAD4AAAOSAAAjkoEIAAAMAAA+AAADugAAI5KAKAAADBQAHg" +
        "AAA5IAEAOSACgAAAwYAB4AFAOSAAwDkgEIAAAMDAA+AAQDkkAAI5KAKAAADBQAHgAYA5IADAOSACwAAAwYAB4ACAOSAAQDkgAIAAAMBAAeAAQ" +
        "DkgAIA5IACAAADAQAHgAQA5IABAOSACwAAAwIAB4AEAOSAAADkgAIAAAMAAAeAAADkgAEA5IALAAADAQAHgAYA5IACAOSACwAAAwIAB4ADAOSA" +
        "AQDkgAIAAAMBAAeAAgDkgQEAqqALAAADBAAHgAIA5IABAP+gCgAAAwIAB4ABAOSABQDkgAYAAAIBAAGABAAAgAYAAAIBAAKABABVgAYAAAIBA" +
        "ASABACqgAUAAAMBABeAAQDkgAIA5IAHAAACAAAIgAEAAIAGAAACAgABgAAA/4AHAAACAAAIgAEAVYAHAAACAQABgAEAqoAGAAACAgAEgAEAAI" +
        "AGAAACAgACgAAA/4ABAAACAQAEgAAAqqAEAAAEAAAIgAEAqoACAAChAgBVoAUAAAMBAAeAAAD/gAIA5IAEAAAEAAAHgAEA5IAAAOSAAwDkgAQA" +
        "AAQBAAeAAQDkgAIAqqACAP+gBgAAAgIAAYABAACABgAAAgIAAoABAFWABgAAAgIABIABAKqABQAAAwMAF4AAAOSAAgDkgAUAAAMACA+AAwDkg" +
        "AAA5JD//wAA");

    private delegate void DoDrawOrig(Main self, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main self, GameTime gameTime);
    private delegate bool FilterCanCaptureOrig(FilterManager self);
    private delegate bool FilterCanCaptureHook(FilterCanCaptureOrig orig, FilterManager self);
    private delegate void FilterBeginCaptureOrig(FilterManager self, RenderTarget2D screenTarget1, Color clearColor);
    private delegate void FilterBeginCaptureHook(FilterBeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor);
    private delegate void FilterEndCaptureOrig(FilterManager self, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void FilterEndCaptureHook(FilterEndCaptureOrig orig, FilterManager self, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void SpriteBatchBeginOrig(
        SpriteBatch self, SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState,
        DepthStencilState depthStencilState, RasterizerState rasterizerState, Effect effect, Matrix transformMatrix);
    private delegate void SpriteBatchBeginHook(
        SpriteBatchBeginOrig orig, SpriteBatch self, SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState,
        DepthStencilState depthStencilState, RasterizerState rasterizerState, Effect effect, Matrix transformMatrix);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_captureThisFrame")]
    private static extern ref bool FilterCaptureThisFrameRef(FilterManager self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "OnPostDraw")]
    private static extern ref Action? FilterOnPostDrawRef(FilterManager self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetCount")]
    private static extern ref int DeviceRenderTargetCountRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetBindings")]
    private static extern ref RenderTargetBinding[] DeviceRenderTargetBindingsRef(GraphicsDevice dev);

    private static int _scaleIndex;
    private static int _cooldownFrames;
    private static bool _captureActive;
    private static float _activeFrameScale = 1f;
    private static float _activeScaleX = 1f;
    private static float _activeScaleY = 1f;
    private static bool _hasScaledScissor;
    private static Rectangle _lastScaledScissor;
    private static bool _checkLuminanceScreenModifiers;
    private static bool _checkInfernumEndCapture;
    private static bool _checkNoxusBossEndCapture;
    private static RenderTarget2D? _activeCaptureTarget;
    private static readonly RenderTarget2D?[] ScaledTargets = new RenderTarget2D?[ScaleLadder.Length];
    private static int _cachedBackbufferW;
    private static int _cachedBackbufferH;
    private static SurfaceFormat _cachedFormat;
    private static Effect? _casEffect;
    private static EffectParameter? _casParam;
    private static GraphicsDevice? _casDevice;
    private static int _casResetEpoch;
    private static bool _casFailed;

    internal static float CurrentScale => ScaleLadder[_scaleIndex];

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();

        string? env = Environment.GetEnvironmentVariable("TML_DYNAMIC_RESOLUTION");
        if (string.Equals(env, "0", StringComparison.Ordinal))
        {
            return created;
        }

        bool enabled = config.DynamicResolutionScale || string.Equals(env, "1", StringComparison.Ordinal);
        if (!enabled)
        {
            return created;
        }

        ResetState();

        Type fmType = typeof(FilterManager);
        if (fmType.GetField("_captureThisFrame", AnyFlags) is null ||
            fmType.GetField("OnPostDraw", AnyFlags) is null)
        {
            return created;
        }

        MethodInfo beginCapture = PerfPatchManager.Method(fmType, nameof(FilterManager.BeginCapture), typeof(RenderTarget2D), typeof(Color));
        MethodInfo endCapture = PerfPatchManager.Method(fmType, nameof(FilterManager.EndCapture), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color));

        // Refuse to bypass FilterManager.EndCapture if an unrecognized external mod hooked BeginCapture/EndCapture.
        IlInspectionResult beginInfo = IlConflictGuard.Inspect(beginCapture);
        if (beginInfo.HasExternalDetours || beginInfo.HasExternalILHooks)
        {
            Console.WriteLine("[MobilePerfDRS] Skipped: external hook on FilterManager.BeginCapture.");
            return created;
        }

        IlInspectionResult endInfo = IlConflictGuard.Inspect(endCapture);
        if (endInfo.HasExternalILHooks)
        {
            Console.WriteLine("[MobilePerfDRS] Skipped: external IL hook on FilterManager.EndCapture.");
            return created;
        }

        bool checkLum = false;
        bool checkInf = false;
        bool checkNox = false;
        if (endInfo.HasExternalDetours)
        {
            foreach (string src in endInfo.ExternalDetourSources)
            {
                if (src == "Luminance:Luminance.Core.Graphics.ScreenModifierManager.EndCaptureDetour" &&
                    LuminancePerfPatch.CanInspectScreenModifiers)
                {
                    checkLum = true;
                }
                else if (src == InfernumPerfPatch.FilterCaptureEndCaptureSource &&
                         InfernumPerfPatch.CanInspectEndCapture)
                {
                    checkInf = true;
                }
                else if (src == NoxusBossPerfPatch.ScreenShatterEndCaptureSource &&
                         NoxusBossPerfPatch.CanInspectEndCapture)
                {
                    checkNox = true;
                }
                else
                {
                    Console.WriteLine($"[MobilePerfDRS] Skipped: external detour on FilterManager.EndCapture ({src}).");
                    return created;
                }
            }
        }
        _checkLuminanceScreenModifiers = checkLum;
        _checkInfernumEndCapture = checkInf;
        _checkNoxusBossEndCapture = checkNox;

        // Priority 907 wraps outside GpuBandwidthFastPathPatch (902) and InstancedSpriteBatchPatch (906).
        var order = new DetourConfig("app.com.tmlpocket.perf.drs", priority: 907);
        try
        {
            created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "DoDraw", typeof(GameTime)), (DoDrawHook)OnMainDoDraw, order));
            created.Add(new Hook(PerfPatchManager.Method(fmType, nameof(FilterManager.CanCapture)), (FilterCanCaptureHook)OnFilterCanCapture, order));
            created.Add(new Hook(beginCapture, (FilterBeginCaptureHook)OnFilterBeginCapture, order));
            created.Add(new Hook(endCapture, (FilterEndCaptureHook)OnFilterEndCapture, order));
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(SpriteBatch), nameof(SpriteBatch.Begin),
                    typeof(SpriteSortMode), typeof(BlendState), typeof(SamplerState),
                    typeof(DepthStencilState), typeof(RasterizerState), typeof(Effect), typeof(Matrix)),
                (SpriteBatchBeginHook)OnSpriteBatchBegin, order));

            created.Insert(0, new StateResetDisposable());
            Console.WriteLine("[MobilePerfDRS] Active (opt-in lossless-effects ladder 100%/92%/85%/78% + CAS upscale, native UI).");
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--) created[i].Dispose();
            created.Clear();
            ResetState();
            Console.WriteLine($"[MobilePerfDRS] Skipped: {ex.Message}");
        }

        return created;
    }

    internal static void ResetState()
    {
        _scaleIndex = 0;
        _cooldownFrames = 0;
        _captureActive = false;
        _activeFrameScale = 1f;
        _activeScaleX = 1f;
        _activeScaleY = 1f;
        _hasScaledScissor = false;
        _checkLuminanceScreenModifiers = false;
        _checkInfernumEndCapture = false;
        _checkNoxusBossEndCapture = false;
        _activeCaptureTarget = null;
        DisposeTargets();
        DisposeCas();
    }

    private static void DisposeTargets()
    {
        for (int i = 0; i < ScaledTargets.Length; i++)
        {
            RenderTarget2D? rt = ScaledTargets[i];
            ScaledTargets[i] = null;
            if (rt is not null && !rt.IsDisposed)
            {
                try { rt.Dispose(); } catch { }
            }
        }
        _cachedBackbufferW = 0;
        _cachedBackbufferH = 0;
    }

    private static void DisposeCas()
    {
        Effect? fx = _casEffect;
        _casEffect = null;
        _casParam = null;
        _casDevice = null;
        _casFailed = false;
        if (fx is not null && !fx.IsDisposed)
        {
            try { fx.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Pure hysteresis state machine for the DRS resolution ladder (assert-testable).
    /// </summary>
    internal static int StepScaleIndex(
        int currentIndex,
        ref int cooldownFrames,
        float smoothedFrameMs,
        int targetFps,
        int governorState)
    {
        if (cooldownFrames > 0)
        {
            cooldownFrames--;
            return currentIndex;
        }

        if (smoothedFrameMs <= 0f)
        {
            return currentIndex;
        }

        int effectiveFps = targetFps > 0 ? targetFps : 60;
        float budgetMs = 1000f / effectiveFps;

        if ((smoothedFrameMs > budgetMs * StepDownBudgetRatio || governorState >= 2) &&
            currentIndex < ScaleLadder.Length - 1)
        {
            cooldownFrames = StepDownCooldownFrames;
            return currentIndex + 1;
        }

        if (smoothedFrameMs < budgetMs * StepUpBudgetRatio &&
            governorState == 0 &&
            currentIndex > 0)
        {
            cooldownFrames = StepUpCooldownFrames;
            return currentIndex - 1;
        }

        return currentIndex;
    }

    private static void OnMainDoDraw(DoDrawOrig orig, Main self, GameTime gameTime)
    {
        _captureActive = false;
        _hasScaledScissor = false;
        _activeCaptureTarget = null;

        if (Main.gameMenu || Main.mapFullscreen || Main.drawToScreen || Main.dedServ)
        {
            _scaleIndex = 0;
            _cooldownFrames = 0;
            _activeFrameScale = 1f;
            orig(self, gameTime);
            return;
        }

        int prevIdx = _scaleIndex;
        _scaleIndex = StepScaleIndex(
            _scaleIndex,
            ref _cooldownFrames,
            AdpfPatch.LastSmoothedFrameMs,
            FrameRate.Patcher.ActiveTargetFps,
            AdpfPatch.GovernorState);

        if (_scaleIndex != prevIdx)
        {
            Console.WriteLine(
                $"[MobilePerfDRS] World scale -> {(int)(ScaleLadder[_scaleIndex] * 100f)}% " +
                $"(ema={AdpfPatch.LastSmoothedFrameMs:F1}ms, gov={AdpfPatch.GovernorState}).");
        }

        _activeFrameScale = ScaleLadder[_scaleIndex];
        try
        {
            orig(self, gameTime);
        }
        finally
        {
            _captureActive = false;
            _hasScaledScissor = false;
            _activeCaptureTarget = null;
        }
    }

    private static bool ShouldBypassDrs(FilterManager self)
    {
        if (FilterOnPostDrawRef(self) is not null) return true;
        if (_checkLuminanceScreenModifiers && LuminancePerfPatch.HasActiveScreenModifiers()) return true;
        if (_checkInfernumEndCapture && InfernumPerfPatch.HasActiveEndCaptureEffects()) return true;
        if (_checkNoxusBossEndCapture && NoxusBossPerfPatch.HasActiveEndCaptureEffects()) return true;
        return GpuBandwidthFastPathPatch.HasVisibleActiveFilter(self);
    }

    private static bool OnFilterCanCapture(FilterCanCaptureOrig orig, FilterManager self)
    {
        if (orig(self))
        {
            return true;
        }
        return _scaleIndex > 0 && !Main.gameMenu && !Main.mapFullscreen && !Main.drawToScreen;
    }

    private static void OnFilterBeginCapture(
        FilterBeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor)
    {
        // If a real scene filter or post-draw callback is active, keep native 1.0x resolution so
        // external screen shaders and OnPostDraw hooks see exact screenTarget dimensions.
        if (_scaleIndex <= 0 || self is null || screenTarget1 is null || ShouldBypassDrs(self))
        {
            _captureActive = false;
            _hasScaledScissor = false;
            _activeCaptureTarget = null;
            orig(self!, screenTarget1!, clearColor);
            return;
        }

        GraphicsDevice? gd = Main.instance?.GraphicsDevice;
        if (gd is null || gd.IsDisposed)
        {
            orig(self, screenTarget1, clearColor);
            return;
        }

        RenderTarget2D? scaled = GetOrCreateScaledTarget(gd, screenTarget1, _scaleIndex);
        if (scaled is null || screenTarget1.Width <= 0 || screenTarget1.Height <= 0)
        {
            orig(self, screenTarget1, clearColor);
            return;
        }

        FilterCaptureThisFrameRef(self) = true;
        _activeCaptureTarget = scaled;
        _activeScaleX = (float)scaled.Width / screenTarget1.Width;
        _activeScaleY = (float)scaled.Height / screenTarget1.Height;
        _hasScaledScissor = false;
        _captureActive = true;
        gd.SetRenderTarget(scaled);
        gd.Clear(clearColor);
    }

    private static void OnFilterEndCapture(
        FilterEndCaptureOrig orig, FilterManager self,
        RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor)
    {
        if (!_captureActive || _activeCaptureTarget is null)
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        RenderTarget2D source = _activeCaptureTarget;
        bool hadScaledScissor = _hasScaledScissor;
        _captureActive = false;
        _hasScaledScissor = false;
        _activeCaptureTarget = null;
        if (self is not null)
        {
            FilterCaptureThisFrameRef(self) = false;
        }

        GraphicsDevice? gd = Main.instance?.GraphicsDevice;
        if (gd is null || gd.IsDisposed || source.IsDisposed)
        {
            return;
        }

        gd.SetRenderTarget(finalTexture);
        gd.Clear(clearColor);

        int dstW = finalTexture is not null ? finalTexture.Width : gd.PresentationParameters.BackBufferWidth;
        int dstH = finalTexture is not null ? finalTexture.Height : gd.PresentationParameters.BackBufferHeight;
        if (hadScaledScissor)
        {
            gd.ScissorRectangle = new Rectangle(0, 0, dstW, dstH);
        }
        Effect? cas = TryGetCasEffect(gd);
        if (cas is not null && _casParam is not null)
        {
            _casParam.SetValue(new Vector4(1f / source.Width, 1f / source.Height, DefaultCasSharpness, 0f));
        }

        Main.spriteBatch.Begin(
            SpriteSortMode.Immediate,
            BlendState.Opaque,
            SamplerState.LinearClamp,
            DepthStencilState.None,
            RasterizerState.CullNone,
            cas,
            Matrix.Identity);
        Main.spriteBatch.Draw(source, new Rectangle(0, 0, dstW, dstH), Color.White);
        Main.spriteBatch.End();
    }

    private static void OnSpriteBatchBegin(
        SpriteBatchBeginOrig orig, SpriteBatch self,
        SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState,
        DepthStencilState depthStencilState, RasterizerState rasterizerState, Effect effect, Matrix transformMatrix)
    {
        if (_captureActive && _activeCaptureTarget is not null &&
            (_activeScaleX < 0.999f || _activeScaleY < 0.999f))
        {
            GraphicsDevice? gd = self.GraphicsDevice;
            if (gd is not null &&
                DeviceRenderTargetCountRef(gd) == 1 &&
                ReferenceEquals(DeviceRenderTargetBindingsRef(gd)[0].RenderTarget, _activeCaptureTarget))
            {
                // Use the exact target/backbuffer ratio (accounts for even-pixel target rounding)
                // so world coordinates map [0..screenWidth] -> [-1..1] with zero sub-pixel drift.
                transformMatrix *= Matrix.CreateScale(_activeScaleX, _activeScaleY, 1f);

                if (rasterizerState is not null && rasterizerState.ScissorTestEnable)
                {
                    Rectangle sc = gd.ScissorRectangle;
                    if (!_hasScaledScissor || sc != _lastScaledScissor)
                    {
                        int tw = _activeCaptureTarget.Width;
                        int th = _activeCaptureTarget.Height;
                        int x = Math.Clamp((int)MathF.Floor(sc.X * _activeScaleX), 0, tw);
                        int y = Math.Clamp((int)MathF.Floor(sc.Y * _activeScaleY), 0, th);
                        int r = Math.Clamp((int)MathF.Ceiling(sc.Right * _activeScaleX), x, tw);
                        int b = Math.Clamp((int)MathF.Ceiling(sc.Bottom * _activeScaleY), y, th);
                        var scaledScissor = new Rectangle(x, y, r - x, b - y);
                        gd.ScissorRectangle = scaledScissor;
                        _lastScaledScissor = scaledScissor;
                        _hasScaledScissor = true;
                    }
                }
            }
        }

        orig(self, sortMode, blendState, samplerState, depthStencilState, rasterizerState, effect, transformMatrix);
    }

    private static RenderTarget2D? GetOrCreateScaledTarget(GraphicsDevice gd, RenderTarget2D fullTarget, int index)
    {
        int w = fullTarget.Width;
        int h = fullTarget.Height;
        SurfaceFormat fmt = fullTarget.Format;

        if (_cachedBackbufferW != w || _cachedBackbufferH != h || _cachedFormat != fmt)
        {
            DisposeTargets();
            _cachedBackbufferW = w;
            _cachedBackbufferH = h;
            _cachedFormat = fmt;
        }

        RenderTarget2D? rt = ScaledTargets[index];
        if (rt is not null && !rt.IsDisposed)
        {
            return rt;
        }

        float scale = ScaleLadder[index];
        int scaledW = Math.Max(64, ((int)(w * scale)) & ~1);
        int scaledH = Math.Max(64, ((int)(h * scale)) & ~1);
        try
        {
            rt = new RenderTarget2D(
                gd, scaledW, scaledH,
                mipMap: false, fmt, DepthFormat.None,
                preferredMultiSampleCount: 0, RenderTargetUsage.DiscardContents);
            ScaledTargets[index] = rt;
            return rt;
        }
        catch
        {
            return null;
        }
    }

    private static Effect? TryGetCasEffect(GraphicsDevice gd)
    {
        if (_casFailed) return null;
        int epoch = GpuBandwidthFastPathPatch.DeviceResetEpoch;
        if (_casEffect is not null && !_casEffect.IsDisposed && ReferenceEquals(_casDevice, gd) && _casResetEpoch == epoch)
        {
            return _casEffect;
        }

        DisposeCas();
        try
        {
            var fx = new Effect(gd, DrsCasEffectBytes);
            EffectParameter? param = fx.Parameters["TexelSizeAndSharpness"];
            if (param is null)
            {
                fx.Dispose();
                _casFailed = true;
                return null;
            }
            _casEffect = fx;
            _casParam = param;
            _casDevice = gd;
            _casResetEpoch = epoch;
            return fx;
        }
        catch (Exception ex)
        {
            _casFailed = true;
            Console.WriteLine($"[MobilePerfDRS] CAS shader unavailable; using bilinear upscale: {ex.Message}");
            return null;
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
