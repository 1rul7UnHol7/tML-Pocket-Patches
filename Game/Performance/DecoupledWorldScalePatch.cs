using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics;
using Terraria.Graphics.Effects;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Phase 6 Decoupled World Render Scale + Phase 4D Optional Dynamic Resolution Scaling (DRS):
/// Keeps the GPU BackBuffer, <c>Main.screenWidth</c>/<c>screenHeight</c>, UI, text, minimap,
/// mod interfaces, and touch input at crisp native resolution while rendering Stage 1 (the world
/// and screen filters) into a scaled <c>(worldW x worldH)</c> render target pair and upscaling
/// onto the native BackBuffer with user-selectable Smooth (<c>LinearClamp</c>) or Crisp Pixel
/// (<c>PointClamp</c>) filtering.
/// </summary>
internal static class DecoupledWorldScalePatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const float MinWorldScale = 0.25f;
    private const float DrsMinScale = 0.65f;
    private const float DrsStep = 0.05f;
    private const long DrsHysteresisMs = 4000;

    private delegate bool CanCaptureOrig(FilterManager self);
    private delegate bool CanCaptureHook(CanCaptureOrig orig, FilterManager self);
    private delegate void BeginCaptureOrig(FilterManager self, RenderTarget2D screenTarget1, Color clearColor);
    private delegate void BeginCaptureHook(BeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor);
    private delegate void EndCaptureOrig(FilterManager self, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void EndCaptureHook(EndCaptureOrig orig, FilterManager self, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void SetRenderTargetOrig(GraphicsDevice self, RenderTarget2D? renderTarget);
    private delegate void SetRenderTargetHook(SetRenderTargetOrig orig, GraphicsDevice self, RenderTarget2D? renderTarget);
    private delegate void SetRenderTargetsOrig(GraphicsDevice self, RenderTargetBinding[]? renderTargets);
    private delegate void SetRenderTargetsHook(SetRenderTargetsOrig orig, GraphicsDevice self, RenderTargetBinding[]? renderTargets);
    private delegate void ReleaseTargetsOrig(Main self);
    private delegate void ReleaseTargetsHook(ReleaseTargetsOrig orig, Main self);

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object SyncLock = new();

    private static bool _enabled;
    private static bool _drsEnabled;
    private static bool _crispFilter;
    private static float _baseScale = 1f;
    private static float _activeScale = 1f;
    private static float _drsMinScale = DrsMinScale;
    private static long _drsStressSinceMs;
    private static long _drsCoolSinceMs;
    private static long _drsLastChangeMs;

    private static RenderTarget2D? _worldTarget1;
    private static readonly RenderTargetBinding[] SingleWorldTargetBinding = new RenderTargetBinding[1];
    private static int _worldW;
    private static int _worldH;
    private static int _explicitWorldW;
    private static int _explicitWorldH;
    private static bool _loggedExplicitTarget;
    private static int _nativeW;
    private static int _nativeH;
    private static bool _capturingScaledWorld;
    private static bool _boundToWorldTarget;
    private static bool _inInternalEndCapture;
    private static bool _lockedGameViewportOverride;
    private static bool _lockedBackgroundViewportOverride;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_overrideSystemViewport")]
    private static extern ref bool ViewMatrixOverrideSystemViewportRef(SpriteViewMatrix self);

    private static MethodInfo? _endCaptureMethod;
    private static FieldInfo? _filterCaptureThisFrameField;
    private static FieldInfo? _filterOnPostDrawField;
    private static bool _endCaptureHooksInspected;
    private static bool _checkLuminanceModifiers;
    private static bool _checkInfernumEndCapture;
    private static bool _checkNoxusBossEndCapture;
    private static bool _hasUnknownEndCaptureHook;
    private static int _fastPathFrames;
    private static int _nativePathFrames;
    private static int _pathChangeLogs;
    private static string _lastEndCapturePath = "none";
    private static string _lastNativeReason = "none";
    private static string _unknownEndCaptureSource = string.Empty;

    internal static float ActiveWorldScale => _activeScale;

    /// <summary>Which composite path the last EndCapture used: "fast-blit", "native-filter" or "none".</summary>
    internal static string LastEndCapturePath => _lastEndCapturePath;

    /// <summary>Why the last native-filter composite was required.</summary>
    internal static string LastNativeReason => _lastNativeReason;

    /// <summary>Frames composited straight from the world target onto the backbuffer.</summary>
    internal static int FastPathFrames => _fastPathFrames;

    /// <summary>Frames that needed the native-sized intermediate (filters / mod EndCapture hooks).</summary>
    internal static int NativePathFrames => _nativePathFrames;

    internal static int Initialize()
    {
        lock (SyncLock)
        {
            if (Hooks.Count > 0)
            {
                return 0;
            }
        }

        // Do NOT read Terraria.Main.dedServ here: Initialize() runs during PatchSession.Initialize
        // before tModLoader sets Terraria.Program.SavePath, so touching Main would trigger Main..cctor()
        // and throw ArgumentNullException(path1).
        if (string.Equals(Environment.GetEnvironmentVariable("TML_DEDICATED_SERVER"), "1", StringComparison.Ordinal))
        {
            return 0;
        }

        bool decoupledEnv = string.Equals(Environment.GetEnvironmentVariable("TML_DECOUPLED_WORLD_SCALE"), "1", StringComparison.Ordinal);
        bool drsEnv = string.Equals(Environment.GetEnvironmentVariable("TML_DYNAMIC_RES_SCALE"), "1", StringComparison.Ordinal);
        if (!decoupledEnv && !drsEnv)
        {
            return 0;
        }

        int percent = 100;
        if (int.TryParse(Environment.GetEnvironmentVariable("TML_RENDER_RESOLUTION_PERCENT"), out int parsed))
        {
            percent = Math.Clamp(parsed, 25, 100);
        }

        bool fixed1080 = string.Equals(Environment.GetEnvironmentVariable("TML_FIXED_2400_1080"), "1", StringComparison.Ordinal);
        _ = int.TryParse(Environment.GetEnvironmentVariable("TML_CUSTOM_RESOLUTION_WIDTH"), out int customW);
        _ = int.TryParse(Environment.GetEnvironmentVariable("TML_CUSTOM_RESOLUTION_HEIGHT"), out int customH);
        bool hasCustomRes = customW > 0 && customH > 0;
        bool hasExplicitRes = hasCustomRes || fixed1080;

        // With an explicit resolution the BackBuffer stays at native size (ImportedGameCompatibility
        // only shrinks it when decoupling is off), so the requested (W x H) becomes the absolute size
        // of the world render target instead of a fraction of the BackBuffer.
        _explicitWorldW = hasCustomRes ? customW : fixed1080 ? 2400 : 0;
        _explicitWorldH = hasCustomRes ? customH : fixed1080 ? 1080 : 0;

        float baseScale = ComputeBaseWorldScale(decoupledEnv, hasExplicitRes, percent);
        if (_explicitWorldW <= 0 && baseScale >= 0.995f && !drsEnv)
        {
            return 0;
        }

        _baseScale = baseScale;
        _activeScale = _baseScale;
        _drsEnabled = drsEnv;
        _drsMinScale = Math.Min(_baseScale, DrsMinScale);
        _crispFilter = string.Equals(Environment.GetEnvironmentVariable("TML_WORLD_UPSCALE_FILTER"), "crisp", StringComparison.OrdinalIgnoreCase);
        _drsStressSinceMs = 0;
        _drsCoolSinceMs = 0;
        _drsLastChangeMs = 0;
        _enabled = true;

        var created = new List<IDisposable>();
        try
        {
            _filterCaptureThisFrameField = typeof(FilterManager).GetField("_captureThisFrame", AnyFlags);
            _filterOnPostDrawField = typeof(FilterManager).GetField("OnPostDraw", AnyFlags);

            // Priority 950 runs strictly outer to GpuBandwidthFastPathPatch.FilterBypass (902)
            // and mod FilterManager hooks (Luminance/Calamity/Infernum at 0) so scaled world capture
            // works even when no screen filter is active, while delegating to FilterBypass at 100%.
            var order = new DetourConfig("app.com.tmlpocket.perf.decoupledworld", priority: 950);

            MethodInfo canCapture = typeof(FilterManager).GetMethod(nameof(FilterManager.CanCapture), AnyFlags, null, Type.EmptyTypes, null)!;
            MethodInfo beginCapture = typeof(FilterManager).GetMethod(nameof(FilterManager.BeginCapture), AnyFlags, null, new[] { typeof(RenderTarget2D), typeof(Color) }, null)!;
            MethodInfo endCapture = typeof(FilterManager).GetMethod(nameof(FilterManager.EndCapture), AnyFlags, null, new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) }, null)!;
            _endCaptureMethod = endCapture;
            _endCaptureHooksInspected = false;
            MethodInfo setRt1 = typeof(GraphicsDevice).GetMethod(nameof(GraphicsDevice.SetRenderTarget), AnyFlags, null, new[] { typeof(RenderTarget2D) }, null)!;
            MethodInfo setRtN = typeof(GraphicsDevice).GetMethod(nameof(GraphicsDevice.SetRenderTargets), AnyFlags, null, new[] { typeof(RenderTargetBinding[]) }, null)!;
            MethodInfo releaseTargets = typeof(Main).GetMethod("ReleaseTargets", AnyFlags, null, Type.EmptyTypes, null)!;
            MethodInfo prepRenderState = typeof(SpriteBatch).GetMethod("PrepRenderState", AnyFlags, null, Type.EmptyTypes, null)!;

            created.Add(new Hook(canCapture, (CanCaptureHook)OnCanCapture, order));
            created.Add(new Hook(beginCapture, (BeginCaptureHook)OnBeginCapture, order));
            created.Add(new Hook(endCapture, (EndCaptureHook)OnEndCapture, order));
            created.Add(new Hook(setRt1, (SetRenderTargetHook)OnSetRenderTarget, order));
            created.Add(new Hook(setRtN, (SetRenderTargetsHook)OnSetRenderTargets, order));
            created.Add(new Hook(releaseTargets, (ReleaseTargetsHook)OnReleaseTargets, order));

            GuardedHookResult sbRes = IlConflictGuard.TryInstallILHook(
                "SpriteBatch.DecoupledWorldViewport",
                prepRenderState,
                TryPatchSpriteBatchViewport,
                skipIfExternalILHook: false,
                config: order);
            if (sbRes.Hook is null)
            {
                throw new InvalidOperationException("Could not patch SpriteBatch.PrepRenderState viewport lookup.");
            }
            created.Add(sbRes.Hook);

            lock (SyncLock)
            {
                Hooks.AddRange(created);
                created.Clear();
            }

            Console.WriteLine(
                $"[MobilePerfWorldScale] Active: baseScale={(int)Math.Round(_baseScale * 100)}%, " +
                $"filter={(_crispFilter ? "crisp" : "smooth")}, drs={(_drsEnabled ? "on" : "off")}.");
            return 0;
        }
        catch (Exception ex)
        {
            _enabled = false;
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            DisposeTargets();
            Console.WriteLine($"[MobilePerfWorldScale] Skipped ({ex.Message}).");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            _enabled = false;
            _capturingScaledWorld = false;
            _boundToWorldTarget = false;
            toDispose = new List<IDisposable>(Hooks);
            Hooks.Clear();
        }

        for (int i = toDispose.Count - 1; i >= 0; i--)
        {
            toDispose[i].Dispose();
        }

        ClearViewMatrixViewportOverrides();
        DisposeTargets();
    }

    internal static float ComputeBaseWorldScale(bool decoupledEnv, bool hasExplicitRes, int percent)
    {
        if (!decoupledEnv || hasExplicitRes)
        {
            return 1f;
        }

        int clamped = Math.Clamp(percent, 25, 100);
        // BackBuffer has a 50% floor (ImportedGameCompatibility): at >=50%, BackBuffer already matches
        // target percent (no extra RT pass needed); below 50%, UI stays at 50% while world renders at
        // (percent / 50)% of the 50% BackBuffer (= exact target percent of physical screen).
        return clamped < 50 ? Math.Clamp(clamped / 50f, 0.5f, 1f) : 1f;
    }

    internal static float StepDrsScale(
        float currentScale,
        float baseCeiling,
        float minFloor,
        float smoothedFrameMs,
        float targetBudgetMs,
        long nowMs,
        ref long stressSinceMs,
        ref long coolSinceMs,
        ref long lastChangeMs)
    {
        if (smoothedFrameMs <= 0f || targetBudgetMs <= 0f)
        {
            return currentScale;
        }

        bool stressed = smoothedFrameMs > targetBudgetMs * 0.95f;
        bool comfortable = smoothedFrameMs < targetBudgetMs * 0.65f;

        if (stressed)
        {
            coolSinceMs = 0;
            if (stressSinceMs == 0)
            {
                stressSinceMs = nowMs;
            }
            else if (nowMs - stressSinceMs >= DrsHysteresisMs &&
                     nowMs - lastChangeMs >= DrsHysteresisMs &&
                     currentScale > minFloor + 0.001f)
            {
                stressSinceMs = nowMs;
                lastChangeMs = nowMs;
                return Math.Max(minFloor, (float)Math.Round((currentScale - DrsStep) * 20f) / 20f);
            }
        }
        else if (comfortable)
        {
            stressSinceMs = 0;
            if (coolSinceMs == 0)
            {
                coolSinceMs = nowMs;
            }
            else if (nowMs - coolSinceMs >= DrsHysteresisMs &&
                     nowMs - lastChangeMs >= DrsHysteresisMs &&
                     currentScale < baseCeiling - 0.001f)
            {
                coolSinceMs = nowMs;
                lastChangeMs = nowMs;
                return Math.Min(baseCeiling, (float)Math.Round((currentScale + DrsStep) * 20f) / 20f);
            }
        }
        else
        {
            stressSinceMs = 0;
            coolSinceMs = 0;
        }

        return currentScale;
    }

    private static bool IsActiveThisFrame()
    {
        if (!_enabled || Main.dedServ || Main.mapFullscreen)
        {
            return false;
        }

        if (Main.gameMenu)
        {
            // Re-inspect FilterManager.EndCapture hooks after any mod reload in the menu.
            _endCaptureHooksInspected = false;
            return false;
        }

        if (_drsEnabled && !Main.gamePaused)
        {
            UpdateDynamicScale();
        }

        return _explicitWorldW > 0 || _activeScale < 0.995f;
    }

    private static void UpdateDynamicScale()
    {
        float smoothedMs = AdpfPatch.LastSmoothedFrameMs;
        int targetFps = FrameRate.Patcher.ActiveTargetFps;
        if (targetFps <= 0)
        {
            targetFps = 60;
        }

        float budgetMs = 1000f / targetFps;
        float prev = _activeScale;
        float next = StepDrsScale(
            prev,
            _baseScale,
            _drsMinScale,
            smoothedMs,
            budgetMs,
            Environment.TickCount64,
            ref _drsStressSinceMs,
            ref _drsCoolSinceMs,
            ref _drsLastChangeMs);

        if (Math.Abs(next - prev) >= 0.001f)
        {
            _activeScale = next;
            Console.WriteLine(
                $"[MobilePerfWorldScale] DRS scale -> {(int)Math.Round(next * 100)}% (ema={smoothedMs:F1}ms, budget={budgetMs:F1}ms).");
        }
    }

    private static bool OnCanCapture(CanCaptureOrig orig, FilterManager self)
    {
        if (IsActiveThisFrame())
        {
            return true;
        }

        return orig(self);
    }

    private static void OnBeginCapture(BeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor)
    {
        if (!IsActiveThisFrame() || Main.graphics?.GraphicsDevice is not GraphicsDevice device || device.IsDisposed)
        {
            _capturingScaledWorld = false;
            _boundToWorldTarget = false;
            orig(self, screenTarget1, clearColor);
            return;
        }

        int bbW = device.PresentationParameters.BackBufferWidth;
        int bbH = device.PresentationParameters.BackBufferHeight;
        if (bbW <= 0 || bbH <= 0)
        {
            _capturingScaledWorld = false;
            _boundToWorldTarget = false;
            orig(self, screenTarget1, clearColor);
            return;
        }

        int desiredW;
        int desiredH;
        if (_explicitWorldW > 0 && _explicitWorldH > 0)
        {
            // Absolute target (custom resolution / fixed 1080p). DRS, when also enabled, scales
            // relative to it. The floor is low enough to honour values like 240x160.
            float scale = _drsEnabled ? Math.Clamp(_activeScale, 0.25f, 1f) : 1f;
            desiredW = Math.Max(128, ((int)Math.Round(_explicitWorldW * scale)) & ~1);
            desiredH = Math.Max(96, ((int)Math.Round(_explicitWorldH * scale)) & ~1);
        }
        else
        {
            desiredW = Math.Max(320, ((int)Math.Round(bbW * _activeScale)) & ~1);
            desiredH = Math.Max(200, ((int)Math.Round(bbH * _activeScale)) & ~1);
        }

        if (!_loggedExplicitTarget && _explicitWorldW > 0)
        {
            _loggedExplicitTarget = true;
            Console.WriteLine($"[MobilePerfWorldScale] explicit world target {desiredW}x{desiredH} inside {bbW}x{bbH} UI backbuffer.");
        }
        SurfaceFormat targetFmt = screenTarget1?.Format ?? device.PresentationParameters.BackBufferFormat;
        DepthFormat targetDepth = screenTarget1?.DepthStencilFormat ?? device.PresentationParameters.DepthStencilFormat;
        EnsureTargets(device, desiredW, desiredH, bbW, bbH, targetFmt, targetDepth);
        if (_worldTarget1 is null)
        {
            _capturingScaledWorld = false;
            _boundToWorldTarget = false;
            orig(self, screenTarget1, clearColor);
            return;
        }

        // Lock GameViewMatrix & BackgroundViewMatrix onto the native BackBuffer viewport
        // BEFORE binding the scaled _worldTarget1. Otherwise SpriteViewMatrix.Rebuild() reads
        // GraphicsDevice.Viewport (worldW x worldH) and shifts the zoom pivot & NormalizedTransformationmatrix
        // to the top-left corner instead of screen center (bbW/2, bbH/2).
        LockViewMatrixViewportOverrides(bbW, bbH);

        _capturingScaledWorld = true;
        _filterCaptureThisFrameField?.SetValue(self, true);
        device.SetRenderTarget(_worldTarget1);
        device.Clear(clearColor);
    }

    private static void OnEndCapture(
        EndCaptureOrig orig,
        FilterManager self,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor)
    {
        if (!_capturingScaledWorld || _worldTarget1 is null)
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        _capturingScaledWorld = false;
        _boundToWorldTarget = false;
        ClearViewMatrixViewportOverrides();

        GraphicsDevice? device = Main.graphics?.GraphicsDevice;
        if (device is null || device.IsDisposed)
        {
            return;
        }

        SamplerState sampler = _crispFilter ? SamplerState.PointClamp : SamplerState.LinearClamp;
        bool needNativeFilterPipeline = NeedsNativeEndCapturePipeline(self);
        if (!needNativeFilterPipeline)
        {
            _lastNativeReason = "none";
        }

        if (needNativeFilterPipeline && screenTarget1 is not null && !screenTarget1.IsDisposed)
        {
            _nativePathFrames++;
            LogEndCapturePath("native-filter");

            // Upscale the scaled world into native-sized screenTarget1 first so every vanilla filter,
            // Luminance screen modifier (black holes/rifts/cutscenes), mod EndCapture shader,
            // OnPostDraw overlay, and Gravity Potion flip operates at exact native coordinates.
            device.SetRenderTarget(screenTarget1);
            device.Clear(clearColor);
            Main.spriteBatch.Begin(
                SpriteSortMode.Immediate,
                BlendState.Opaque,
                sampler,
                DepthStencilState.None,
                RasterizerState.CullNone);
            Main.spriteBatch.Draw(_worldTarget1, new Rectangle(0, 0, screenTarget1.Width, screenTarget1.Height), Color.White);
            Main.spriteBatch.End();

            _inInternalEndCapture = true;
            try
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            }
            finally
            {
                _inInternalEndCapture = false;
            }
            return;
        }

        // Fast path (no active screen filters / mod EndCapture hooks): upscale directly onto
        // the crisp native BackBuffer (or caller's finalTexture) in a single fullscreen pass.
        _fastPathFrames++;
        LogEndCapturePath("fast-blit");
        _filterCaptureThisFrameField?.SetValue(self, false);
        device.SetRenderTarget(finalTexture);
        device.Clear(clearColor);
        int destW = finalTexture?.Width ?? device.PresentationParameters.BackBufferWidth;
        int destH = finalTexture?.Height ?? device.PresentationParameters.BackBufferHeight;
        Main.spriteBatch.Begin(
            SpriteSortMode.Immediate,
            BlendState.Opaque,
            sampler,
            DepthStencilState.None,
            RasterizerState.CullNone);
        Main.spriteBatch.Draw(_worldTarget1, new Rectangle(0, 0, destW, destH), Color.White);
        Main.spriteBatch.End();
    }

    private static void LogEndCapturePath(string path)
    {
        if (_lastEndCapturePath == path)
        {
            return;
        }

        _lastEndCapturePath = path;
        // Path switches are rare (a filter starts/stops). Cap the log so a per-frame toggle
        // between paths cannot flood the log.
        if (_pathChangeLogs >= 8)
        {
            return;
        }

        _pathChangeLogs++;
        Console.WriteLine(
            $"[MobilePerfWorldScale] EndCapture composite path={path} reason={_lastNativeReason} (fast={_fastPathFrames} native={_nativePathFrames}).");
    }

    private static bool NeedsNativeEndCapturePipeline(FilterManager self)
    {
        if (!_endCaptureHooksInspected)
        {
            _endCaptureHooksInspected = true;
            _checkLuminanceModifiers = false;
            _checkInfernumEndCapture = false;
            _checkNoxusBossEndCapture = false;
            _hasUnknownEndCaptureHook = false;
            if (_endCaptureMethod is not null)
            {
                IlInspectionResult info = IlConflictGuard.Inspect(_endCaptureMethod);
                if (info.HasExternalILHooks)
                {
                    _hasUnknownEndCaptureHook = true;
                    _unknownEndCaptureSource = info.ExternalILHookSources.Count > 0
                        ? info.ExternalILHookSources[0]
                        : "ILHook";
                }
                else if (info.HasExternalDetours)
                {
                    foreach (string src in info.ExternalDetourSources)
                    {
                        if (src == "Luminance:Luminance.Core.Graphics.ScreenModifierManager.EndCaptureDetour" &&
                            LuminancePerfPatch.CanInspectScreenModifiers)
                        {
                            _checkLuminanceModifiers = true;
                        }
                        else if (src == InfernumPerfPatch.FilterCaptureEndCaptureSource &&
                                 InfernumPerfPatch.CanInspectEndCapture)
                        {
                            _checkInfernumEndCapture = true;
                        }
                        else if (src == NoxusBossPerfPatch.ScreenShatterEndCaptureSource &&
                                 NoxusBossPerfPatch.CanInspectEndCapture)
                        {
                            _checkNoxusBossEndCapture = true;
                        }
                        else
                        {
                            _hasUnknownEndCaptureHook = true;
                            _unknownEndCaptureSource = src;
                            break;
                        }
                    }
                }
            }
        }

        if (_hasUnknownEndCaptureHook)
        {
            _lastNativeReason = _unknownEndCaptureSource.Length > 0
                ? $"unknown-hook:{_unknownEndCaptureSource}"
                : "unknown-hook";
            return true;
        }

        if (_checkLuminanceModifiers && LuminancePerfPatch.HasActiveScreenModifiers())
        {
            _lastNativeReason = $"luminance:{LuminancePerfPatch.LastScreenModifierDetail}";
            return true;
        }

        if (_checkInfernumEndCapture && InfernumPerfPatch.HasActiveEndCaptureEffects())
        {
            _lastNativeReason = "infernum-effects";
            return true;
        }

        if (_checkNoxusBossEndCapture && NoxusBossPerfPatch.HasActiveEndCaptureEffects())
        {
            _lastNativeReason = "noxusboss-effects";
            return true;
        }

        if (self.HasActiveFilter())
        {
            _lastNativeReason = "active-filter";
            return true;
        }

        if (_filterOnPostDrawField?.GetValue(self) is not null)
        {
            _lastNativeReason = "onpostdraw";
            return true;
        }

        Player[]? players = Main.player;
        int myPlayer = Main.myPlayer;
        if (players is not null && (uint)myPlayer < (uint)players.Length && players[myPlayer]?.gravDir == -1f)
        {
            _lastNativeReason = "gravity-flip";
            return true;
        }

        if (Main.GameViewMatrix is not null && Main.GameViewMatrix.Effects != SpriteEffects.None)
        {
            _lastNativeReason = "view-matrix";
            return true;
        }

        return false;
    }

    private static void OnSetRenderTarget(SetRenderTargetOrig orig, GraphicsDevice self, RenderTarget2D? renderTarget)
    {
        if (_capturingScaledWorld && !_inInternalEndCapture && _worldTarget1 is not null)
        {
            if (ReferenceEquals(renderTarget, Main.screenTarget))
            {
                renderTarget = _worldTarget1;
            }

            _boundToWorldTarget = ReferenceEquals(renderTarget, _worldTarget1);
        }
        else
        {
            _boundToWorldTarget = false;
        }

        orig(self, renderTarget);
    }

    private static void OnSetRenderTargets(SetRenderTargetsOrig orig, GraphicsDevice self, RenderTargetBinding[]? renderTargets)
    {
        if (_capturingScaledWorld && !_inInternalEndCapture && _worldTarget1 is not null &&
            renderTargets is not null && renderTargets.Length == 1)
        {
            if (ReferenceEquals(renderTargets[0].RenderTarget, Main.screenTarget))
            {
                SingleWorldTargetBinding[0] = new RenderTargetBinding(_worldTarget1);
                renderTargets = SingleWorldTargetBinding;
            }

            _boundToWorldTarget = ReferenceEquals(renderTargets[0].RenderTarget, _worldTarget1);
        }
        else
        {
            _boundToWorldTarget = false;
        }

        orig(self, renderTargets);
    }

    private static void OnReleaseTargets(ReleaseTargetsOrig orig, Main self)
    {
        DisposeTargets();
        orig(self);
    }

    private static bool TryPatchSpriteBatchViewport(ILContext il)
    {
        MethodInfo? replacement = typeof(DecoupledWorldScalePatch).GetMethod(
            nameof(GetSpriteBatchViewport), BindingFlags.Static | BindingFlags.NonPublic);
        if (replacement is null)
        {
            return false;
        }

        int replaced = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode == CecilOpCodes.Callvirt || ins.OpCode == CecilOpCodes.Call) &&
                ins.Operand is MethodReference mr &&
                mr.Name == "get_Viewport" &&
                mr.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.GraphicsDevice")
            {
                ins.OpCode = CecilOpCodes.Call;
                ins.Operand = il.Import(replacement);
                replaced++;
            }
        }

        return replaced > 0;
    }

    private static Viewport GetSpriteBatchViewport(GraphicsDevice device)
    {
        Viewport vp = device.Viewport;
        if (_boundToWorldTarget &&
            vp.Width == _worldW &&
            vp.Height == _worldH &&
            _nativeW > 0 &&
            _nativeH > 0)
        {
            return new Viewport(vp.X, vp.Y, _nativeW, _nativeH);
        }

        return vp;
    }

    private static void EnsureTargets(
        GraphicsDevice device,
        int worldW,
        int worldH,
        int nativeW,
        int nativeH,
        SurfaceFormat fmt,
        DepthFormat depthFmt)
    {
        _nativeW = nativeW;
        _nativeH = nativeH;

        if (_worldTarget1 is not null && !_worldTarget1.IsDisposed && !_worldTarget1.IsContentLost &&
            _worldW == worldW && _worldH == worldH &&
            _worldTarget1.Format == fmt && _worldTarget1.DepthStencilFormat == depthFmt)
        {
            return;
        }

        DisposeTargets();
        // Match Main.screenTarget's DepthFormat and PreserveContents so mid-frame mod RT switches
        // (e.g. Calamity pixelation, Luminance/NoxusBoss metaballs) never discard world pixels or stencil.
        _worldTarget1 = new RenderTarget2D(device, worldW, worldH, false, fmt, depthFmt, 0, RenderTargetUsage.PreserveContents);
        _worldW = worldW;
        _worldH = worldH;
    }

    private static void LockViewMatrixViewportOverrides(int nativeW, int nativeH)
    {
        Viewport nativeVp = new Viewport(0, 0, nativeW, nativeH);
        if (Main.GameViewMatrix is not null && !ViewMatrixOverrideSystemViewportRef(Main.GameViewMatrix))
        {
            _ = Main.GameViewMatrix.TransformationMatrix;
            Main.GameViewMatrix.SetViewportOverride(nativeVp);
            _lockedGameViewportOverride = true;
        }

        if (Main.BackgroundViewMatrix is not null && !ViewMatrixOverrideSystemViewportRef(Main.BackgroundViewMatrix))
        {
            _ = Main.BackgroundViewMatrix.TransformationMatrix;
            Main.BackgroundViewMatrix.SetViewportOverride(nativeVp);
            _lockedBackgroundViewportOverride = true;
        }
    }

    private static void ClearViewMatrixViewportOverrides()
    {
        if (_lockedGameViewportOverride)
        {
            _lockedGameViewportOverride = false;
            try { Main.GameViewMatrix?.ClearViewportOverride(); } catch { }
        }

        if (_lockedBackgroundViewportOverride)
        {
            _lockedBackgroundViewportOverride = false;
            try { Main.BackgroundViewMatrix?.ClearViewportOverride(); } catch { }
        }
    }

    private static void DisposeTargets()
    {
        try { _worldTarget1?.Dispose(); } catch { }
        _worldTarget1 = null;
        _worldW = 0;
        _worldH = 0;
    }
}
