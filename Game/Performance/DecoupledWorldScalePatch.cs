using System;
using System.Collections.Generic;
using System.Linq;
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
/// without screen filters) into a scaled <c>(worldW x worldH)</c> render target and upscaling
/// onto the native BackBuffer with user-selectable Smooth (<c>LinearClamp</c>) or Crisp Pixel
/// (<c>PointClamp</c>) filtering.
/// </summary>
internal static class DecoupledWorldScalePatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const float MinWorldScale = 0.30f;
    private const float DrsMinScale = 0.65f;
    private const float DrsStep = 0.05f;
    private const long DrsHysteresisMs = 4000;

    private delegate bool CanCaptureOrig(FilterManager self);
    private delegate bool CanCaptureHook(CanCaptureOrig orig, FilterManager self);
    private delegate void BeginCaptureOrig(FilterManager self, RenderTarget2D screenTarget1, Color clearColor);
    private delegate void BeginCaptureHook(BeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor);
    private delegate void EndCaptureOrig(FilterManager self, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void EndCaptureHook(EndCaptureOrig orig, FilterManager self, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void ApplyPassOrig(EffectPass pass);
    private delegate void ApplyPassHook(ApplyPassOrig orig, EffectPass pass);
    private delegate void SetRenderTargetsOrig(GraphicsDevice self, RenderTargetBinding[]? renderTargets);
    private delegate void SetRenderTargetsHook(SetRenderTargetsOrig orig, GraphicsDevice self, RenderTargetBinding[]? renderTargets);
    private delegate void SetViewportOrig(GraphicsDevice self, Viewport value);
    private delegate void SetViewportHook(SetViewportOrig orig, GraphicsDevice self, Viewport value);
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
    private static RenderTarget2D? _nativeTarget;
    private static bool _boundToWorldTarget;
    private static bool _inInternalSetRenderTargets;
    private static EffectPass? _lastCapturePass;
    private static bool _lockedGameViewportOverride;
    private static bool _lockedBackgroundViewportOverride;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_overrideSystemViewport")]
    private static extern ref bool ViewMatrixOverrideSystemViewportRef(SpriteViewMatrix self);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "parentEffect")]
    private static extern ref Effect ParentEffect(EffectPass pass);

    // FNA keeps the viewport reported by GraphicsDevice.Viewport in INTERNAL_viewport and only
    // pushes the GPU rasterization viewport in the property setter. Rewriting just the backing
    // field while the scaled world target is bound lets mods that size screen-space content from
    // GraphicsDevice.Viewport (even when the trivial getter is inlined) see native dimensions,
    // while our set_Viewport hook maps any caller save/restore back into world target bounds.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "INTERNAL_viewport")]
    private static extern ref Viewport GraphicsDeviceInternalViewportRef(GraphicsDevice self);
    private static bool _hasInternalViewportField;

    private static MethodInfo? _beginCaptureMethod;
    private static MethodInfo? _endCaptureMethod;
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_captureThisFrame")]
    private static extern ref bool CaptureThisFrame(FilterManager manager);
    private static FieldInfo? _filterOnPostDrawField;
    private static bool _endCaptureHooksInspected;
    private static bool _checkLuminanceModifiers;
    private static bool _checkInfernumEndCapture;
    private static bool _checkNoxusBossEndCapture;
    private static bool _hasUnknownEndCaptureHook;

    internal static float ActiveWorldScale => _activeScale;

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
            percent = Math.Clamp(parsed, 30, 100);
        }

        int uiPercent = 100;
        if (int.TryParse(Environment.GetEnvironmentVariable("TML_UI_RESOLUTION_PERCENT"), out int parsedUi) &&
            parsedUi is >= 30 and <= 100)
        {
            uiPercent = parsedUi;
        }

        bool fixed1080 = string.Equals(Environment.GetEnvironmentVariable("TML_FIXED_2400_1080"), "1", StringComparison.Ordinal);
        _ = int.TryParse(Environment.GetEnvironmentVariable("TML_CUSTOM_RESOLUTION_WIDTH"), out int customW);
        _ = int.TryParse(Environment.GetEnvironmentVariable("TML_CUSTOM_RESOLUTION_HEIGHT"), out int customH);
        bool hasCustomRes = customW > 0 && customH > 0;
        bool hasExplicitRes = hasCustomRes || fixed1080;

        // With an explicit resolution the BackBuffer stays at UI resolution (ImportedGameCompatibility
        // only shrinks it to custom/fixed when decoupling is off), so the requested (W x H) becomes
        // the absolute size of the world render target instead of a fraction of the BackBuffer.
        _explicitWorldW = hasCustomRes ? customW : fixed1080 ? 2400 : 0;
        _explicitWorldH = hasCustomRes ? customH : fixed1080 ? 1080 : 0;

        float baseScale = ComputeBaseWorldScale(decoupledEnv, hasExplicitRes, percent, uiPercent);
        if (_explicitWorldW <= 0 && baseScale >= 0.995f && !drsEnv)
        {
            return 0;
        }

        _baseScale = baseScale;
        _activeScale = _baseScale;
        _drsEnabled = drsEnv;
        _drsMinScale = Math.Min(_baseScale, DrsMinScale);
        string? requestedFilter = Environment.GetEnvironmentVariable("TML_WORLD_UPSCALE_FILTER");
        _crispFilter = string.Equals(requestedFilter, "crisp", StringComparison.OrdinalIgnoreCase);
        bool casFallback = string.Equals(requestedFilter, "cas", StringComparison.OrdinalIgnoreCase);
        _drsStressSinceMs = 0;
        _drsCoolSinceMs = 0;
        _drsLastChangeMs = 0;
        _enabled = true;

        var created = new List<IDisposable>();
        try
        {
            _filterOnPostDrawField = typeof(FilterManager).GetField("OnPostDraw", AnyFlags);
            _hasInternalViewportField = typeof(GraphicsDevice).GetField("INTERNAL_viewport", AnyFlags)?.FieldType == typeof(Viewport);

            // Priority 950 runs strictly outer to GpuBandwidthFastPathPatch.FilterBypass (902)
            // and mod FilterManager hooks (Luminance/Calamity/Infernum at 0) so scaled world capture
            // works even when no screen filter is active, while delegating to FilterBypass at 100%.
            var order = new DetourConfig("app.com.tmlpocket.perf.decoupledworld", priority: 950);

            MethodInfo canCapture = typeof(FilterManager).GetMethod(nameof(FilterManager.CanCapture), AnyFlags, null, Type.EmptyTypes, null)!;
            MethodInfo beginCapture = typeof(FilterManager).GetMethod(nameof(FilterManager.BeginCapture), AnyFlags, null, new[] { typeof(RenderTarget2D), typeof(Color) }, null)!;
            MethodInfo endCapture = typeof(FilterManager).GetMethod(nameof(FilterManager.EndCapture), AnyFlags, null, new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) }, null)!;
            if (typeof(FilterManager).GetField("_captureThisFrame", AnyFlags)?.FieldType != typeof(bool) || _filterOnPostDrawField is null ||
                typeof(EffectPass).GetField("parentEffect", AnyFlags)?.FieldType != typeof(Effect))
                throw new MissingFieldException("Unsupported capture or effect layout");
            _beginCaptureMethod = beginCapture;
            _endCaptureMethod = endCapture;
            _endCaptureHooksInspected = false;
            MethodInfo apply = typeof(EffectPass).GetMethod(nameof(EffectPass.Apply), Type.EmptyTypes)!;
            MethodInfo setRtN = typeof(GraphicsDevice).GetMethod(nameof(GraphicsDevice.SetRenderTargets), AnyFlags, null, new[] { typeof(RenderTargetBinding[]) }, null)!;
            MethodInfo releaseTargets = typeof(Main).GetMethod("ReleaseTargets", AnyFlags, null, Type.EmptyTypes, null)!;
            MethodInfo prepRenderState = typeof(SpriteBatch).GetMethod("PrepRenderState", AnyFlags, null, Type.EmptyTypes, null)!;

            created.Add(new Hook(canCapture, (CanCaptureHook)OnCanCapture, order));
            created.Add(new Hook(beginCapture, (BeginCaptureHook)OnBeginCapture, order));
            created.Add(new Hook(endCapture, (EndCaptureHook)OnEndCapture, order));
            created.Add(new Hook(apply, (ApplyPassHook)OnApplyPass, order));
            // FNA forwards both single-target overloads to SetRenderTargets.
            created.Add(new Hook(setRtN, (SetRenderTargetsHook)OnSetRenderTargets, order));
            MethodInfo? setViewport = _hasInternalViewportField
                ? typeof(GraphicsDevice).GetProperty(nameof(GraphicsDevice.Viewport), AnyFlags)?.SetMethod
                : null;
            if (setViewport is not null)
            {
                created.Add(new Hook(setViewport, (SetViewportHook)OnSetViewport, order));
            }
            else
            {
                _hasInternalViewportField = false;
            }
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

            string filterLabel = _crispFilter ? "crisp" : casFallback ? "smooth(cas-fallback)" : "smooth";
            Console.WriteLine(
                $"[MobilePerfWorldScale] Active: baseScale={(int)Math.Round(_baseScale * 100)}% (render={percent}%, ui={uiPercent}%), " +
                $"filter={filterLabel}, drs={(_drsEnabled ? "on" : "off")}, logicalViewport={(_hasInternalViewportField ? "on" : "off")}.");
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
            toDispose = new List<IDisposable>(Hooks);
            Hooks.Clear();
        }

        for (int i = toDispose.Count - 1; i >= 0; i--)
        {
            toDispose[i].Dispose();
        }

        DisposeTargets();
    }

    internal static float ComputeBaseWorldScale(bool decoupledEnv, bool hasExplicitRes, int percent, int uiPercent = 100)
    {
        if (!decoupledEnv || hasExplicitRes)
        {
            return 1f;
        }

        int clampedRender = Math.Clamp(percent, 30, 100);
        int clampedUi = Math.Clamp(uiPercent, 30, 100);
        // BackBuffer is sized to uiPercent (ImportedGameCompatibility): scale the world target by
        // renderPercent / uiPercent so final world resolution matches renderPercent of physical display.
        return clampedRender < clampedUi
            ? Math.Clamp((float)clampedRender / clampedUi, MinWorldScale, 1f)
            : 1f;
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

    private static bool OnCanCapture(CanCaptureOrig orig, FilterManager self) =>
        (ReferenceEquals(self, Filters.Scene) && IsActiveThisFrame()) || orig(self);

    internal static bool IsSceneCapture(FilterManager manager, FilterManager scene, RenderTarget2D? target, RenderTarget2D? screen) =>
        ReferenceEquals(manager, scene) && target is not null && ReferenceEquals(target, screen);

    private static void OnBeginCapture(BeginCaptureOrig orig, FilterManager self, RenderTarget2D screenTarget1, Color clearColor)
    {
        if (!IsSceneCapture(self, Filters.Scene, screenTarget1, Main.screenTarget))
        {
            orig(self, screenTarget1, clearColor);
            return;
        }

        // A prior interrupted draw may never have reached EndCapture.
        ResetCapture();
        if (!IsActiveThisFrame() || Main.graphics?.GraphicsDevice is not GraphicsDevice device || device.IsDisposed ||
            screenTarget1.IsDisposed || NeedsNativeEndCapturePipeline(self))
        {
            orig(self, screenTarget1, clearColor);
            return;
        }

        int bbW = device.PresentationParameters.BackBufferWidth;
        int bbH = device.PresentationParameters.BackBufferHeight;
        if (bbW <= 0 || bbH <= 0 || bbW != screenTarget1.Width || bbH != screenTarget1.Height)
        {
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
        EnsureTargets(device, desiredW, desiredH, bbW, bbH, screenTarget1.Format, screenTarget1.DepthStencilFormat);
        try
        {
            LockViewMatrixViewportOverrides(bbW, bbH);
            _nativeTarget = screenTarget1;
            CaptureThisFrame(self) = true;
            device.SetRenderTarget(_worldTarget1);
            device.Clear(clearColor);
        }
        catch
        {
            ResetCapture();
            CaptureThisFrame(self) = false;
            throw;
        }
    }

    private static void OnEndCapture(
        EndCaptureOrig orig,
        FilterManager self,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor)
    {
        if (IsSceneCapture(self, Filters.Scene, screenTarget1, _nativeTarget))
        {
            if (!ResolveWorld(screenTarget1))
            {
                CaptureThisFrame(self) = false;
                return;
            }
            // A nested custom capture may have changed this flag.
            CaptureThisFrame(self) = true;
        }

        // Even a frame with no active filter can be sampled by a later mod.
        // The native pipeline also owns texture unbinding and OnPostDraw.
        orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
    }

    private static void ResetCapture()
    {
        _nativeTarget = null;
        _lastCapturePass = null;
        _boundToWorldTarget = false;
        ClearViewMatrixViewportOverrides();
    }

    private static bool ResolveWorld(RenderTarget2D screen)
    {
        RenderTarget2D? world = _worldTarget1;
        if (screen.IsDisposed || world is null || world.IsDisposed || screen.GraphicsDevice.IsDisposed)
        {
            ResetCapture();
            return false;
        }

        GraphicsDevice device = screen.GraphicsDevice;
        SpriteBatch batch = Main.spriteBatch;
        var state = PerfFixes.EntityReplayPatch.CaptureBatchState(batch);
        try
        {
            // Deferred draws still need the scaled viewport and uniforms when flushed.
            if (state.Begun) batch.End();
        }
        finally
        {
            ResetCapture();
        }
        try
        {
            device.SetRenderTarget(screen);
            batch.Begin(SpriteSortMode.Immediate, BlendState.Opaque,
                _crispFilter ? SamplerState.PointClamp : SamplerState.LinearClamp,
                DepthStencilState.None, RasterizerState.CullNone);
            try
            {
                batch.Draw(world, new Rectangle(0, 0, screen.Width, screen.Height), Color.White);
            }
            finally
            {
                batch.End();
            }
        }
        finally
        {
            device.Textures[0] = null;
            if (state.Begun)
                batch.Begin(state.Sort, state.Blend, state.Sampler, state.Depth, state.Raster, state.Effect, state.Matrix);
        }
        return true;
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
            if (_beginCaptureMethod is not null)
            {
                IlInspectionResult begin = IlConflictGuard.Inspect(_beginCaptureMethod);
                _hasUnknownEndCaptureHook = begin.HasExternalILHooks || begin.HasExternalDetours;
            }
            if (_endCaptureMethod is not null)
            {
                IlInspectionResult info = IlConflictGuard.Inspect(_endCaptureMethod);
                if (info.HasExternalILHooks)
                {
                    _hasUnknownEndCaptureHook = true;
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
                            break;
                        }
                    }
                }
            }
        }

        if (_hasUnknownEndCaptureHook)
        {
            return true;
        }

        if (_checkLuminanceModifiers && LuminancePerfPatch.HasActiveScreenModifiers())
        {
            return true;
        }

        if (_checkInfernumEndCapture && InfernumPerfPatch.HasActiveEndCaptureEffects())
        {
            return true;
        }

        if (_checkNoxusBossEndCapture && NoxusBossPerfPatch.HasActiveEndCaptureEffects())
        {
            return true;
        }

        if (self.HasActiveFilter())
        {
            return true;
        }

        if (_filterOnPostDrawField?.GetValue(self) is not null)
        {
            return true;
        }

        Player[]? players = Main.player;
        int myPlayer = Main.myPlayer;
        if (players is not null && (uint)myPlayer < (uint)players.Length && players[myPlayer]?.gravDir == -1f)
        {
            return true;
        }

        if (Main.GameViewMatrix is not null && Main.GameViewMatrix.Effects != SpriteEffects.None)
        {
            return true;
        }

        return false;
    }

    internal static bool IncludesScreen(RenderTargetBinding[] targets, RenderTarget2D screen)
    {
        for (int i = 0; i < targets.Length; i++)
            if (ReferenceEquals(targets[i].RenderTarget, screen)) return true;
        return false;
    }

    private static void PromoteForMrt(GraphicsDevice device, RenderTarget2D screen, Texture first)
    {
        // FNA clears ALL attachments when slot zero discards. A pre-copy would be
        // immediately lost and would change the caller's shader and vertex state.
        if (first is RenderTarget2D { RenderTargetUsage: RenderTargetUsage.DiscardContents } or
            RenderTargetCube { RenderTargetUsage: RenderTargetUsage.DiscardContents })
        {
            ResetCapture();
            return;
        }

        // Unlike EndCapture the caller can continue drawing without another Begin.
        var vertices = device.GetVertexBuffers();
        var indices = device.Indices;
        // Reapplying a mod pass can change auxiliary pixel and vertex slots.
        // These snapshots are only needed on the preserving MRT transition.
        int pixels = ShaderWarmupPatch.BoundSlotCount(device.Textures, device.SamplerStates, ShaderWarmupPatch.PixelSlots);
        int vertex = ShaderWarmupPatch.BoundSlotCount(device.VertexTextures, device.VertexSamplerStates, ShaderWarmupPatch.VertexSlots);
        int slots = pixels + vertex;
        var textures = new Texture?[slots];
        var samplers = new SamplerState?[slots];
        for (int i = 0; i < pixels; i++)
        {
            textures[i] = device.Textures[i];
            samplers[i] = device.SamplerStates[i];
        }
        for (int i = 0; i < vertex; i++)
        {
            textures[pixels + i] = device.VertexTextures[i];
            samplers[pixels + i] = device.VertexSamplerStates[i];
        }
        var blend = device.BlendState;
        var raster = device.RasterizerState;
        var depth = device.DepthStencilState;
        var pass = _lastCapturePass;
        try
        {
            ResolveWorld(screen);
            if (pass is not null && ParentEffect(pass) is { IsDisposed: false } effect &&
                ReferenceEquals(effect.GraphicsDevice, device) && effect.CurrentTechnique.Passes.Contains(pass))
                pass.Apply();
        }
        finally
        {
            device.SetVertexBuffers(vertices);
            device.Indices = indices;
            for (int i = 0; i < pixels; i++)
            {
                device.Textures[i] = textures[i];
                device.SamplerStates[i] = samplers[i];
            }
            for (int i = 0; i < vertex; i++)
            {
                device.VertexTextures[i] = textures[pixels + i];
                device.VertexSamplerStates[i] = samplers[pixels + i];
            }
            device.BlendState = blend;
            device.RasterizerState = raster;
            device.DepthStencilState = depth;
        }
    }

    internal static RenderTargetBinding[] MatchMrtSize(RenderTargetBinding[] targets,
        RenderTarget2D screen, RenderTarget2D world)
    {
        // GetRenderTargets() may have exposed the scaled binding to a caller.
        // Match the other attachments without modifying its saved bindings.
        RenderTarget2D? desired = null;
        foreach (var binding in targets)
        {
            Texture t = binding.RenderTarget;
            if (ReferenceEquals(t, screen) || ReferenceEquals(t, world)) continue;
            if (t is not RenderTarget2D other) continue;
            if (other.Width == world.Width && other.Height == world.Height) desired = world;
            else if (other.Width == screen.Width && other.Height == screen.Height) desired = screen;
            break;
        }
        if (desired is null) return targets;
        RenderTarget2D replace = ReferenceEquals(desired, world) ? screen : world;
        if (!IncludesScreen(targets, replace)) return targets;
        var copy = (RenderTargetBinding[])targets.Clone();
        for (int i = 0; i < copy.Length; i++)
            if (ReferenceEquals(copy[i].RenderTarget, replace)) copy[i] = new RenderTargetBinding(desired);
        return copy;
    }

    private static void OnSetRenderTargets(SetRenderTargetsOrig orig, GraphicsDevice self, RenderTargetBinding[]? renderTargets)
    {
        RenderTarget2D? screen = _nativeTarget;
        if (screen is null || _worldTarget1 is null || !ReferenceEquals(screen.GraphicsDevice, self))
        {
            orig(self, renderTargets);
            return;
        }

        if (renderTargets is { Length: 1 } && ReferenceEquals(renderTargets[0].RenderTarget, screen))
        {
            SingleWorldTargetBinding[0] = new RenderTargetBinding(_worldTarget1);
            renderTargets = SingleWorldTargetBinding;
        }
        else if (renderTargets is { Length: > 1 })
        {
            renderTargets = MatchMrtSize(renderTargets, screen, _worldTarget1);
            if (IncludesScreen(renderTargets, screen))
                PromoteForMrt(self, screen, renderTargets[0].RenderTarget);
        }

        _boundToWorldTarget = false;
        _inInternalSetRenderTargets = true;
        try
        {
            orig(self, renderTargets);
        }
        finally
        {
            _inInternalSetRenderTargets = false;
        }
        _boundToWorldTarget = _nativeTarget is not null && renderTargets is { Length: > 0 } &&
            IncludesScreen(renderTargets, _worldTarget1);
        if (_boundToWorldTarget)
        {
            ApplyLogicalBackBufferViewport(self);
        }
    }

    internal static Viewport MapLogicalViewportToWorld(Viewport value, int nativeW, int nativeH, int worldW, int worldH)
    {
        if (nativeW <= 0 || nativeH <= 0 || worldW <= 0 || worldH <= 0 ||
            value.X < 0 || value.Y < 0 || value.Width <= 0 || value.Height <= 0 ||
            value.MinDepth < 0f || value.MaxDepth > 1f || value.MaxDepth < value.MinDepth)
        {
            return value;
        }

        if (value.X == 0 && value.Y == 0 && value.Width == nativeW && value.Height == nativeH)
        {
            return new Viewport(0, 0, worldW, worldH)
            {
                MinDepth = value.MinDepth,
                MaxDepth = value.MaxDepth,
            };
        }

        float scaleX = (float)worldW / nativeW;
        float scaleY = (float)worldH / nativeH;
        int x = Math.Clamp((int)MathF.Round(value.X * scaleX), 0, worldW - 1);
        int y = Math.Clamp((int)MathF.Round(value.Y * scaleY), 0, worldH - 1);
        int w = Math.Clamp((int)MathF.Round(value.Width * scaleX), 1, worldW - x);
        int h = Math.Clamp((int)MathF.Round(value.Height * scaleY), 1, worldH - y);
        return new Viewport(x, y, w, h)
        {
            MinDepth = value.MinDepth,
            MaxDepth = value.MaxDepth,
        };
    }

    private static void OnSetViewport(SetViewportOrig orig, GraphicsDevice self, Viewport value)
    {
        if (_inInternalSetRenderTargets || !_boundToWorldTarget || !_hasInternalViewportField ||
            _nativeTarget is null || !ReferenceEquals(self, _nativeTarget.GraphicsDevice) ||
            _worldW <= 0 || _worldH <= 0 || _nativeW <= 0 || _nativeH <= 0)
        {
            orig(self, value);
            return;
        }

        Viewport mapped = MapLogicalViewportToWorld(value, _nativeW, _nativeH, _worldW, _worldH);
        orig(self, mapped);
        try
        {
            GraphicsDeviceInternalViewportRef(self) = value;
        }
        catch
        {
            // Viewport emulation must never break rendering.
        }
    }

    private static void ApplyLogicalBackBufferViewport(GraphicsDevice device)
    {
        if (!_hasInternalViewportField || _nativeW <= 0 || _nativeH <= 0)
        {
            return;
        }

        try
        {
            // Field-only write: keep the GPU viewport at worldW x worldH so drawing still scales
            // down into the world target. FNA resets the field through the setter on the next bind.
            GraphicsDeviceInternalViewportRef(device) = new Viewport(0, 0, _nativeW, _nativeH);
        }
        catch
        {
            // Viewport emulation must never break rendering.
        }
    }

    private sealed class ScreenSizeSlot(Effect effect)
    {
        internal readonly EffectParameter? Parameter = effect.Parameters["screenSize"] ?? effect.Parameters["ScreenSize"]
            ?? effect.Parameters["uScreenSize"] ?? effect.Parameters["uScreenResolution"];
    }

    private static readonly ConditionalWeakTable<Effect, ScreenSizeSlot> ScreenSizes = new();

    internal static bool UsesNativeScreenSize(Vector2 size, int width, int height) =>
        size.X == width && size.Y == height;

    private static void OnApplyPass(ApplyPassOrig orig, EffectPass pass)
    {
        if (_nativeTarget is null)
        {
            orig(pass);
            return;
        }

        _lastCapturePass = pass;
        // gl_FragCoord is in physical target pixels. Only change an exact native
        // size for this upload, never the mod's cached value or a zoomed size.
        if (_boundToWorldTarget && _nativeTarget is { } screen &&
            ParentEffect(pass) is { } effect && ReferenceEquals(effect.GraphicsDevice, screen.GraphicsDevice) &&
            ScreenSizes.GetValue(effect, static e => new ScreenSizeSlot(e)).Parameter is
                { ParameterType: EffectParameterType.Single, ParameterClass: EffectParameterClass.Vector, ColumnCount: 2 } slot)
        {
            Vector2 original = slot.GetValueVector2();
            if (UsesNativeScreenSize(original, _nativeW, _nativeH))
            {
                slot.SetValue(new Vector2(_worldW, _worldH));
                try { orig(pass); }
                finally { slot.SetValue(original); }
                return;
            }
        }
        orig(pass);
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
            ReferenceEquals(device, _nativeTarget?.GraphicsDevice) &&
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
            ReferenceEquals(device, _worldTarget1.GraphicsDevice) && _worldW == worldW && _worldH == worldH &&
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
        ResetCapture();
        SingleWorldTargetBinding[0] = default;
        try { _worldTarget1?.Dispose(); } catch { }
        _worldTarget1 = null;
        _worldW = 0;
        _worldH = 0;
    }
}
