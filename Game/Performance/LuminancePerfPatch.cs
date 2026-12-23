using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Runtime bugfix and zero-visual-loss optimization module for the <c>Luminance</c> library mod
/// (used by Wrath of the Gods / NoxusBoss and other VFX-heavy mods).
/// Automatically activates whenever <c>Luminance</c> is loaded and cleans up on <see cref="ModLoader.Unload"/>.
/// <list type="bullet">
/// <item>Fixes global FNA <see cref="RasterizerState"/> singleton corruption in <c>Utilities</c> and
/// <c>PrimitiveRenderer</c>, and ensures <c>RenderCircle</c>/<c>RenderCircleEdge</c> bind scissor state.</item>
/// <item>Eliminates 4x empty half-screen RT clears, 4x empty full-screen composites, and 4x list
/// allocations per frame in <c>PrimitivePixelationSystem</c>, and fixes <c>RenderToPrimsNextFrame</c>
/// missing-key throws.</item>
/// <item>Fixes <c>ManagedRenderTarget.IsDisposed</c> VRAM leak on recreation, respects
/// <c>ShouldResetUponScreenResize</c>, raises idle RT GC timeout (10s -&gt; 60s), and eliminates
/// per-frame <c>GetRenderTargets()</c>/<c>SetRenderTargets()</c> flushes when backbuffer-bound.</item>
/// <item>Switches <c>PrimitiveRenderer</c> VBO/IBO uploads from per-draw <see cref="SetDataOptions.Discard"/>
/// to a <see cref="SetDataOptions.NoOverwrite"/> ring buffer, and replaces O(N^2) <c>Where().ElementAt()</c>
/// and per-trail <c>List&lt;Vector2&gt;</c> allocations in <c>AssignPointsRectangleTrail</c>.</item>
/// <item>Skips empty <c>ParticleManager</c> and <c>MetaballManager</c> <see cref="SpriteBatch"/> passes,
/// replaces O(N^2) dead-particle removal with O(N) compaction, fixes <c>OnWorldUnload</c> manual-renderer
/// leaks, and fixes <c>Particle.Spawn</c> repeated index-0 eviction.</item>
/// <item>Caches <see cref="EffectParameter"/>/<see cref="EffectPass"/> lookups and eliminates
/// <c>"textureSize" + i</c> strings and <c>globalTime</c> boxing in <c>ManagedShader</c>/<c>ManagedScreenFilter</c>,
/// fixes array-mutation caching bug, and skips <c>ShaderManager.ApplyScreenFilters</c> <c>gravDir == -1</c>
/// RT flips when 0 filters are active.</item>
/// <item>Fixes <c>ScreenShakeSystem.ShakeInfo.None</c> per-frame allocation + LINQ <c>.Sum()</c>,
/// <c>InternalBalancingManager.ApplyFromProjectile</c> empty-rules Dictionary allocation,
/// <c>BlockerSystem.UpdateUI</c> <c>BlockUI</c>/<c>BlockInputs</c> copy-paste bug, and adds tight
/// screen-space bounding-box drawing for standard <c>MetaballType.RenderLayerWithShader</c>.</item>
/// </list>
/// </summary>
internal static class LuminancePerfPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int UnusedRenderTargetTimeoutFrames = 3600; // 60s at 60 FPS (vanilla Luminance: 600 = 10s)

    private static readonly string[] TextureSizeParamNames =
    {
        "textureSize0", "textureSize1", "textureSize2", "textureSize3",
        "textureSize4", "textureSize5", "textureSize6", "textureSize7",
        "textureSize8", "textureSize9", "textureSize10", "textureSize11",
        "textureSize12", "textureSize13", "textureSize14", "textureSize15"
    };

    private static readonly RasterizerState IsolatedCullClockwiseScreen = new()
    {
        CullMode = CullMode.CullClockwiseFace,
        ScissorTestEnable = true
    };

    private static readonly RasterizerState IsolatedCullCounterClockwiseScreen = new()
    {
        CullMode = CullMode.CullCounterClockwiseFace,
        ScissorTestEnable = true
    };

    private static readonly RasterizerState IsolatedCullNoneScreen = new()
    {
        CullMode = CullMode.None,
        ScissorTestEnable = true
    };

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetCount")]
    private static extern ref int DeviceRenderTargetCountRef(GraphicsDevice device);

    // ---- PrimitivePixelationSystem state ----
    private delegate void CheckMonolithsOrig(On_Main.orig_CheckMonoliths orig);
    private delegate void CheckMonolithsHook(Action<object, On_Main.orig_CheckMonoliths> orig, object self, On_Main.orig_CheckMonoliths checkOrig);
    private delegate void DrawTargetScaledHook(Action<object> orig, object target);

    private static readonly List<object>[] PixelLayerLists = { new(16), new(16), new(16), new(16) };
    private static readonly bool[] PixelLayerHasContent = new bool[4];
    private static Type? _pixelRendererInterface;
    private static Func<object, int>? _getPixelLayer;
    private static Action<object, SpriteBatch>? _renderPixelatedPrimitives;
    private static Func<object?>? _getPixelTargetBeforeNpcs;
    private static Func<object?>? _getPixelTargetAfterNpcs;
    private static Func<object?>? _getPixelTargetBeforeProjs;
    private static Func<object?>? _getPixelTargetAfterProjs;
    private static Action<bool>? _setPixelCurrentlyRendering;
    private static bool _pixelationHookActive;

    internal static bool IsPixelationHookActive => _pixelationHookActive;
    private static IDictionary? _pixelCustomActions;
    private static readonly object?[] PixelLayerKeys = new object?[4];

    // ---- RenderTargetManager / ManagedRenderTarget state ----
    private delegate RenderTarget2D GetTargetHook(Func<object, RenderTarget2D> orig, object self);
    private delegate void HandleRtUpdateHook(Action<object, GameTime> orig, object self, GameTime gameTime);
    private delegate void ResizeRtHook(
        Action<object, On_Main.orig_SetDisplayMode, int, int, bool> orig,
        object self,
        On_Main.orig_SetDisplayMode setDisplayOrig,
        int width,
        int height,
        bool fullscreen);

    private static Func<object, bool>? _getRtIsUninitialized;
    private static Action<object, bool>? _setRtIsDisposed;
    private static Func<object, bool>? _getRtShouldReset;
    private static Func<object, bool>? _getRtWaitingForFirstInit;
    private static Func<object, bool>? _getRtSubjectToGc;
    private static Func<object, int>? _getRtTimeSinceLastUsage;
    private static Action<object, int>? _setRtTimeSinceLastUsage;
    private static Action<object, int, int>? _recreateRt;
    private static Func<object, RenderTarget2D>? _getManagedRtTarget;
    private static IList? _managedTargetsList;
    private static FieldInfo? _rtUpdateEventField;
    private static Action<Delegate>? _invokeRtUpdateEvent;

    // ---- PrimitiveRenderer ring-buffer & trail scratch state ----
    private delegate bool AssignPointsHook(
        Func<IEnumerable<Vector2>, object, int, bool> orig,
        IEnumerable<Vector2> positions,
        object settings,
        int pointsToCreate);
    private delegate void SetDynamicVbDataDelegate(
        DynamicVertexBuffer vb,
        int offsetInBytes,
        Array data,
        int startIndex,
        int elementCount,
        int vertexStride,
        SetDataOptions options);

    private static Vector2[] _trailScratch = new Vector2[2000];
    private static Func<DynamicVertexBuffer?>? _getPrimVb;
    private static Func<DynamicIndexBuffer?>? _getPrimIb;
    private static Func<Array?>? _getPrimMainVerts;
    private static Func<short[]?>? _getPrimMainIndices;
    private static Func<short[]?>? _getPrimQuadIndices;
    private static Func<Vector2[]?>? _getPrimMainPositions;
    private static Action<short>? _setPrimPositionsIndex;
    private static Func<object, bool>? _getPrimSettingsSmoothen;
    private static Func<object, Delegate?>? _getPrimSettingsOffsetFunc;
    private static Func<Delegate, float, Vector2>? _invokeOffsetFunc;
    private static SetDynamicVbDataDelegate? _setDynamicVbData;
    private static DynamicVertexBuffer? _lastPrimVb;
    private static DynamicIndexBuffer? _lastPrimIb;
    private static int _primVertCursor;
    private static int _primIdxCursor;

    // ---- ParticleManager & Particle state ----
    private delegate void VoidInstanceHook(Action<object> orig, object self);
    private delegate void DrawParticlesHook(Action<object, On_Main.orig_DrawDust, Main> orig, object self, On_Main.orig_DrawDust drawOrig, Main main);
    private delegate object ParticleSpawnHook(Func<object, object> orig, object self);

    private static IList? _activeParticles;
    private static IDictionary? _drawCollectionsByBlend;
    private static IDictionary? _manualDrawCollections;
    private static IDictionary? _manualRenderers;
    private static readonly object ParticleSyncLock = new();
    private static readonly List<(object Key, IList List)> ParticleDrawSnapshot = new(8);
    private static readonly List<ArrayList> ParticleBuffers = new(8);

    internal static void CopyParticleBucket(IList source, ArrayList buffer)
    {
        buffer.Clear();
        for (int i = 0; i < source.Count; i++) buffer.Add(source[i]);
    }
    private static readonly List<object> ManualRendererSnapshot = new(8);
    private static Func<object, bool>? _stepAndCheckParticleDead;
    private static Func<object, bool>? _isParticleDead;
    private static Func<object, bool>? _getParticleManuallyDrawn;
    private static Action<object, SpriteBatch>? _drawParticle;
    private static Action<object, object>? _manualRendererRemove;
    private static Action<object>? _manualRendererRender;
    private static Action<object>? _particleKill;
    private static Func<int>? _getMaxParticlesConfig;
    private static int _particleEvictHint;

    // ---- ManagedShader / ManagedScreenFilter / ShaderManager state ----
    private delegate bool TrySetParamHook(Func<object, string, object, bool> orig, object self, string name, object value);
    private delegate void SetTexHook(Action<object, Texture2D, int, SamplerState?> orig, object self, Texture2D tex, int index, SamplerState? sampler);
    private delegate void ManagedShaderApplyHook(Action<object, string> orig, object self, string passName);
    private delegate void ApplyScreenFiltersHook(
        Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> orig,
        RenderTarget2D a,
        RenderTarget2D screenTarget1,
        RenderTarget2D b,
        Color clearColor);

    internal sealed class EffectParamSlotCache
    {
        public readonly Effect Effect;
        public readonly Dictionary<string, EffectParameter?> Params = new(StringComparer.Ordinal);
        public readonly EffectParameter?[] TextureSize = new EffectParameter?[16];
        public readonly EffectParameter? GlobalTime;
        public readonly EffectParameter? Opacity;
        public readonly EffectParameter? FocusPosition;
        public readonly EffectParameter? ScreenPosition;
        public readonly EffectParameter? ScreenSize;
        public readonly EffectTechnique? Technique;
        public readonly EffectPass? DefaultPass;
        public readonly Dictionary<string, EffectPass?> Passes = new(StringComparer.Ordinal);

        public EffectParamSlotCache(Effect effect)
        {
            Effect = effect;
            EffectParameterCollection p = effect.Parameters;
            for (int i = 0; i < p.Count; i++)
            {
                EffectParameter param = p[i];
                if (param.Name is not null)
                {
                    Params[param.Name] = param;
                }
            }

            for (int i = 0; i < 16; i++)
            {
                Params.TryGetValue(TextureSizeParamNames[i], out TextureSize[i]);
            }

            Params.TryGetValue("globalTime", out GlobalTime);
            Params.TryGetValue("opacity", out Opacity);
            Params.TryGetValue("focusPosition", out FocusPosition);
            Params.TryGetValue("screenPosition", out ScreenPosition);
            Params.TryGetValue("screenSize", out ScreenSize);

            Technique = effect.CurrentTechnique;
            EffectPassCollection? passes = Technique?.Passes;
            if (passes is not null)
            {
                for (int i = 0; i < passes.Count; i++)
                {
                    EffectPass pass = passes[i];
                    if (pass.Name is not null)
                    {
                        Passes[pass.Name] = pass;
                    }
                }

                Passes.TryGetValue("AutoloadPass", out DefaultPass);
            }
        }

        internal EffectPass? GetPass(string? name)
        {
            // Parameters belong to the effect. Passes belong to one technique only.
            EffectTechnique current = Effect.CurrentTechnique;
            if (!ReferenceEquals(current, Technique))
                return current.Passes[name ?? "AutoloadPass"];

            return name is null or "AutoloadPass" ? DefaultPass : Passes.GetValueOrDefault(name);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public EffectParameter? GetParam(string name) =>
            Params.TryGetValue(name, out EffectParameter? param) ? param : null;
    }

    private sealed class ManagedShaderRuntimeState
    {
        public Effect? LastEffect;
        public float LastGlobalTime = float.NaN;
    }

    private static readonly ConditionalWeakTable<Effect, EffectParamSlotCache> EffectSlotCaches = new();
    private static readonly ConditionalWeakTable<object, ManagedShaderRuntimeState> ManagedShaderStates = new();
    private static Func<object, Ref<Effect>?>? _getManagedShaderRef;
    private static Func<object, Dictionary<string, object>?>? _getManagedShaderParamCache;
    private static Func<object, bool>? _getManagedShaderDisposed;
    private static Func<object, Ref<Effect>?>? _getScreenFilterRef;
    private static Func<object, Dictionary<string, object>?>? _getScreenFilterParamCache;
    private static Func<object, float>? _getScreenFilterOpacity;
    private static Func<object, Vector2>? _getScreenFilterFocusPos;
    private static Func<object, IDictionary?>? _getScreenFilterDeferredTex;
    private static Func<object, Texture2D?>? _getDeferredTexTexture;
    private static Func<object, int>? _getDeferredTexIndex;
    private static Func<object, SamplerState?>? _getDeferredTexSampler;
    private static Action<object, bool, string?>? _screenFilterApply;
    private static Func<IDictionary?>? _getFiltersDict;
    private static Func<object?>? _getShaderMainTarget;
    private static Func<object?>? _getShaderAuxTarget;
    private static readonly List<object> ActiveFiltersScratch = new(8);

    // ---- MetaballManager / MetaballType state ----
    private static IList? _metaballTypesList;
    private static Func<object, bool>? _getMetaballShouldRender;
    private static Func<object, bool>? _getMetaballDrawnManually;
    private static Func<object, IList?>? _getMetaballLayerTargets;
    private static Func<object, IList?>? _getMetaballParticles;
    private static Func<object, Vector2>? _getMetaballInstCenter;
    private static Func<object, float>? _getMetaballInstSize;
    private static Func<object, object, bool>? _stepAndCheckMetaballDead;
    private static Action<object>? _metaballUpdate;
    private static Func<object, SpriteBatch, bool>? _metaballCustomBegin;
    private static Action<object>? _metaballDrawInstances;
    private static Action<object>? _metaballRenderLayerWithShader;
    private static Action<object, int>? _metaballPrepareShaderForTarget;
    private static MethodInfo? _baseMetaballDrawInstances;
    private static MethodInfo? _baseMetaballExtraDrawing;
    private static MethodInfo? _baseMetaballCustomBegin;
    private static readonly Dictionary<Type, bool> MetaballCanUseTightBbox = new();

    // ---- ScreenShakeSystem state ----
    private delegate object GetShakeNoneHook(Func<object> orig);
    private delegate float GetShakeIntensityHook(Func<float> orig);

    private static object? _cachedShakeNone;
    private static IList? _shakesList;
    private static FieldInfo? _universalRumbleField;
    private static Func<object, float>? _getShakeStrength;
    private static Action<object, float>? _setShakeStrength;
    private static Func<object, float>? _getShakeDissipation;
    private static Action<object>? _applyShake;

    // ---- InternalBalancingManager state ----
    private delegate void ApplyFromProjOrig(NPC npc, ref NPC.HitModifiers modifiers, Projectile proj);
    private delegate void ApplyFromProjHook(ApplyFromProjOrig orig, NPC npc, ref NPC.HitModifiers modifiers, Projectile proj);

    private static Func<Array?>? _getNpcHitRulesTable;
    private static Action<int>? _populateNpcHitRules;

    // ---- BlockerSystem state ----
    private delegate void UpdateUiHook(Action<object, GameTime> orig, object self, GameTime gameTime);

    private static IList? _blockerConditions;
    private static Action<bool>? _setAnythingWasBlocked;
    private static Func<object, bool>? _getBlockInputs;
    private static Func<object, bool>? _getBlockUi;
    private static Func<object, Func<bool>?>? _getBlockIsInEffect;

    // ---- ScreenModifierManager inspector (for Luminance-aware FilterManager bypass) ----
    private static Func<ICollection?>? _getScreenModifiersList;
    private static Func<bool>? _getCutsceneAnyActive;
    private static bool _screenModifierInspectorReady;

    internal static bool CanInspectScreenModifiers => _screenModifierInspectorReady;

    internal static bool HasActiveScreenModifiers()
    {
        if (!_screenModifierInspectorReady)
        {
            return true;
        }

        ICollection? mods = _getScreenModifiersList?.Invoke();
        // Vanilla Luminance registers exactly 2 modifiers (CutsceneManager.DrawWorld + ShaderManager.ApplyScreenFilters).
        // If any other mod registers a custom ScreenModifier, never bypass FilterManager.
        if (mods is null || mods.Count != 2)
        {
            return true;
        }

        if (_getCutsceneAnyActive?.Invoke() == true)
        {
            return true;
        }

        IDictionary? filters = _getFiltersDict?.Invoke();
        Func<object, float>? getOpacity = _getScreenFilterOpacity;
        if (filters is null || getOpacity is null)
        {
            return true;
        }

        if (filters.Count > 0)
        {
            IDictionaryEnumerator e = filters.GetEnumerator();
            while (e.MoveNext())
            {
                object? f = e.Value;
                if (f is not null && getOpacity(f) > 0f)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        if (!ModLoader.TryGetMod("Luminance", out Mod? luminanceMod) || luminanceMod?.Code is null)
        {
            return created;
        }

        return InstallForAssembly(luminanceMod.Code, luminanceMod.Version.ToString());
    }

    internal static IReadOnlyList<IDisposable> InstallForAssembly(Assembly luminanceAsm, string versionLabel)
    {
        ArgumentNullException.ThrowIfNull(luminanceAsm);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.luminance", priority: 900);

        bool rasterOk = TryFixRasterizerSingletons(luminanceAsm);
        bool pixelOk = TryInstallPixelationFastPath(luminanceAsm, created, order);
        _pixelationHookActive = pixelOk;
        bool rtOk = TryInstallRenderTargetFixes(luminanceAsm, created, order);
        int primCount = TryInstallPrimitiveRendererFastPaths(luminanceAsm, created, order);
        int partCount = TryInstallParticleManagerFastPaths(luminanceAsm, created, order);
        int shaderCount = TryInstallShaderFastPaths(luminanceAsm, created, order);
        int metaCount = TryInstallMetaballFastPaths(luminanceAsm, created, order);
        bool shakeOk = TryInstallScreenShakeFix(luminanceAsm, created, order);
        bool balanceOk = TryInstallBalancingFastExit(luminanceAsm, created, order);
        bool blockerOk = TryInstallBlockerSystemFix(luminanceAsm, created, order);
        TryBindScreenModifierInspector(luminanceAsm);

        if (created.Count > 0 || rasterOk || _screenModifierInspectorReady)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfLuminance] Active (v{versionLabel}): " +
                $"rasterIsolate={(rasterOk ? "on" : "off")}, " +
                $"pixelSkip={(pixelOk ? "on" : "off")}, " +
                $"rtFix={(rtOk ? "on" : "off")}, " +
                $"primRing={primCount}/5, " +
                $"particles={partCount}/4, " +
                $"shaders={shaderCount}/7, " +
                $"metaballs={metaCount}/3, " +
                $"shake={(shakeOk ? "on" : "off")}, " +
                $"balance={(balanceOk ? "on" : "off")}, " +
                $"blocker={(blockerOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // 1. Global RasterizerState singleton corruption fix
    // =========================================================================

    private static bool TryFixRasterizerSingletons(Assembly asm)
    {
        try
        {
            // Restore FNA's shared mutable RasterizerState singletons in case Luminance already mutated them.
            RasterizerState.CullNone.ScissorTestEnable = false;
            RasterizerState.CullClockwise.ScissorTestEnable = false;
            RasterizerState.CullCounterClockwise.ScissorTestEnable = false;

            Type? utilType = asm.GetType("Luminance.Common.Utilities.Utilities");
            if (utilType is null)
            {
                return false;
            }

            FieldInfo? cwField = utilType.GetField("cullClockwiseAndScreen", AnyFlags);
            FieldInfo? ccwField = utilType.GetField("cullCounterclockwiseAndScreen", AnyFlags);
            FieldInfo? noneField = utilType.GetField("cullOnlyScreen", AnyFlags);
            if (cwField?.FieldType != typeof(RasterizerState) ||
                ccwField?.FieldType != typeof(RasterizerState) ||
                noneField?.FieldType != typeof(RasterizerState))
            {
                return false;
            }

            cwField.SetValue(null, IsolatedCullClockwiseScreen);
            ccwField.SetValue(null, IsolatedCullCounterClockwiseScreen);
            noneField.SetValue(null, IsolatedCullNoneScreen);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] rasterIsolate skipped: {ex.Message}");
            return false;
        }
    }

    private static void TryBindScreenModifierInspector(Assembly asm)
    {
        try
        {
            Type? smType = asm.GetType("Luminance.Core.Graphics.ScreenModifierManager");
            Type? csType = asm.GetType("Luminance.Core.Cutscenes.CutsceneManager");
            Type? shaderMgrType = asm.GetType("Luminance.Core.Graphics.ShaderManager");
            Type? filterType = asm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
            if (smType is null || csType is null || shaderMgrType is null || filterType is null)
            {
                return;
            }

            FieldInfo? modsField = smType.GetField("screenModifiers", AnyFlags);
            MethodInfo? anyActiveGet = csType.GetProperty("AnyActive", AnyFlags)?.GetGetMethod(true);
            FieldInfo? filtersField = shaderMgrType.GetField("filters", AnyFlags);
            MethodInfo? opacityGet = filterType.GetProperty("Opacity", AnyFlags)?.GetGetMethod(true);
            if (modsField is null || anyActiveGet is null || filtersField is null || opacityGet is null)
            {
                return;
            }

            _getScreenModifiersList = EmitStaticFieldGetter<ICollection?>(modsField);
            _getCutsceneAnyActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), anyActiveGet);
            _getFiltersDict ??= EmitStaticFieldGetter<IDictionary?>(filtersField);
            _getScreenFilterOpacity ??= EmitInstanceMethodFunc<float>(filterType, opacityGet);
            _screenModifierInspectorReady = true;
        }
        catch
        {
            _screenModifierInspectorReady = false;
        }
    }

    // =========================================================================
    // 2. PrimitivePixelationSystem empty RT clear / overdraw / alloc skip
    // =========================================================================

    private static bool TryInstallPixelationFastPath(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("Luminance.Core.Graphics.PrimitivePixelationSystem");
            Type? ifaceType = asm.GetType("Luminance.Core.Graphics.IPixelatedPrimitiveRenderer");
            Type? layerEnum = asm.GetType("Luminance.Core.Graphics.PixelationPrimitiveLayer");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
            if (sysType is null || ifaceType is null || layerEnum is null || rtType is null)
            {
                return false;
            }

            MethodInfo? drawToTargets = sysType.GetMethod("DrawToTargets", AnyFlags);
            MethodInfo? drawTargetScaled = sysType.GetMethod("DrawTargetScaled", AnyFlags);
            MethodInfo? layerGetter = ifaceType.GetProperty("LayerToRenderTo", AnyFlags)?.GetGetMethod(true);
            MethodInfo? renderMethod = ifaceType.GetMethod("RenderPixelatedPrimitives", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? setRendering = sysType.GetProperty("CurrentlyRendering", AnyFlags)?.GetSetMethod(true);
            FieldInfo? fBeforeNpcs = sysType.GetField("PixelationTarget_BeforeNPCs", AnyFlags);
            FieldInfo? fAfterNpcs = sysType.GetField("PixelationTarget_AfterNPCs", AnyFlags);
            FieldInfo? fBeforeProjs = sysType.GetField("PixelationTarget_BeforeProjectiles", AnyFlags);
            FieldInfo? fAfterProjs = sysType.GetField("PixelationTarget_AfterProjectiles", AnyFlags);
            FieldInfo? fCustomActions = sysType.GetField("CustomDrawActionsByLayer", AnyFlags);
            MethodInfo? rtTargetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);

            if (drawToTargets is null || drawTargetScaled is null || layerGetter is null || renderMethod is null ||
                setRendering is null || fBeforeNpcs is null || fAfterNpcs is null || fBeforeProjs is null ||
                fAfterProjs is null || fCustomActions is null || rtTargetGetter is null)
            {
                return false;
            }

            if (fCustomActions.GetValue(null) is not IDictionary customDict)
            {
                return false;
            }

            // Pre-seed all 4 enum keys so RenderToPrimsNextFrame never throws KeyNotFoundException before CheckMonoliths.
            for (int i = 0; i < 4; i++)
            {
                object enumKey = Enum.ToObject(layerEnum, i);
                if (!customDict.Contains(enumKey))
                {
                    customDict[enumKey] = new Queue<Action>();
                }

                PixelLayerKeys[i] = enumKey;
            }

            _pixelRendererInterface = ifaceType;
            _pixelCustomActions = customDict;
            _getPixelLayer = EmitInterfaceIntGetter(ifaceType, layerGetter);
            _renderPixelatedPrimitives = EmitInterfaceSpriteBatchCall(ifaceType, renderMethod);
            _getPixelTargetBeforeNpcs = EmitStaticObjectGetter(fBeforeNpcs);
            _getPixelTargetAfterNpcs = EmitStaticObjectGetter(fAfterNpcs);
            _getPixelTargetBeforeProjs = EmitStaticObjectGetter(fBeforeProjs);
            _getPixelTargetAfterProjs = EmitStaticObjectGetter(fAfterProjs);
            _setPixelCurrentlyRendering = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), setRendering);
            _getManagedRtTarget ??= EmitInstanceMethodFunc<RenderTarget2D>(rtType, rtTargetGetter);

            created.Add(new Hook(drawToTargets, (CheckMonolithsHook)OnPixelDrawToTargets, order));
            created.Add(new Hook(drawTargetScaled, (DrawTargetScaledHook)OnPixelDrawTargetScaled, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] pixelSkip skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnPixelDrawToTargets(
        Action<object, On_Main.orig_CheckMonoliths> orig,
        object self,
        On_Main.orig_CheckMonoliths checkOrig)
    {
        if (Main.gameMenu)
        {
            PixelLayerHasContent[0] = false;
            PixelLayerHasContent[1] = false;
            PixelLayerHasContent[2] = false;
            PixelLayerHasContent[3] = false;
            checkOrig();
            return;
        }

        Type? iface = _pixelRendererInterface;
        Func<object, int>? getLayer = _getPixelLayer;
        Action<object, SpriteBatch>? renderPrim = _renderPixelatedPrimitives;
        Func<object, RenderTarget2D>? getRt = _getManagedRtTarget;
        if (iface is null || getLayer is null || renderPrim is null || getRt is null)
        {
            orig(self, checkOrig);
            return;
        }

        PixelLayerLists[0].Clear();
        PixelLayerLists[1].Clear();
        PixelLayerLists[2].Clear();
        PixelLayerLists[3].Clear();

        Projectile[] projectiles = Main.projectile;
        int projLen = Math.Min(Main.maxProjectiles, projectiles.Length);
        for (int i = 0; i < projLen; i++)
        {
            Projectile p = projectiles[i];
            if (p is not null && p.active)
            {
                ModProjectile? mp = p.ModProjectile;
                if (mp is not null && iface.IsInstanceOfType(mp))
                {
                    int layer = getLayer(mp);
                    if ((uint)layer > 3u) layer = 3;
                    PixelLayerLists[layer].Add(mp);
                }
            }
        }

        NPC[] npcs = Main.npc;
        int npcLen = Math.Min(Main.maxNPCs, npcs.Length);
        for (int i = 0; i < npcLen; i++)
        {
            NPC n = npcs[i];
            if (n is not null && n.active)
            {
                ModNPC? mn = n.ModNPC;
                if (mn is not null && iface.IsInstanceOfType(mn))
                {
                    int layer = getLayer(mn);
                    if ((uint)layer > 3u) layer = 3;
                    PixelLayerLists[layer].Add(mn);
                }
            }
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        RenderTargetBinding[]? saved = DeviceRenderTargetCountRef(gd) > 0 ? gd.GetRenderTargets() : null;
        bool swappedAny = false;
        _setPixelCurrentlyRendering!(true);
        try
        {
            DrawPixelLayerIfNonEmpty(0, _getPixelTargetBeforeNpcs!(), PixelLayerLists[0], _pixelCustomActions?[PixelLayerKeys[0]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
            DrawPixelLayerIfNonEmpty(1, _getPixelTargetAfterNpcs!(), PixelLayerLists[1], _pixelCustomActions?[PixelLayerKeys[1]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
            DrawPixelLayerIfNonEmpty(2, _getPixelTargetBeforeProjs!(), PixelLayerLists[2], _pixelCustomActions?[PixelLayerKeys[2]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
            DrawPixelLayerIfNonEmpty(3, _getPixelTargetAfterProjs!(), PixelLayerLists[3], _pixelCustomActions?[PixelLayerKeys[3]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
        }
        finally
        {
            _setPixelCurrentlyRendering(false);
            if (swappedAny)
            {
                if (saved is null) gd.SetRenderTarget(null);
                else gd.SetRenderTargets(saved);
            }
        }

        checkOrig();
    }

    private static void DrawPixelLayerIfNonEmpty(
        int layerIdx,
        object? managedRt,
        List<object> renderers,
        Queue<Action>? manualQueue,
        Action<object, SpriteBatch> renderPrim,
        Func<object, RenderTarget2D> getRt,
        ref bool swappedAny)
    {
        PixelLayerHasContent[layerIdx] = false;
        int rCount = renderers.Count;
        int qCount = manualQueue?.Count ?? 0;
        if (rCount == 0 && qCount == 0)
        {
            return;
        }

        if (managedRt is null)
        {
            return;
        }

        RenderTarget2D? rt = getRt(managedRt);
        if (rt is null || rt.IsDisposed || rt.IsContentLost) return;
        GraphicsDevice gd = Main.graphics.GraphicsDevice;
        swappedAny = true;
        gd.SetRenderTarget(rt);
        gd.Clear(Color.Transparent);

        SpriteBatch sb = Main.spriteBatch;
        sb.Begin(
            SpriteSortMode.Immediate,
            BlendState.AlphaBlend,
            Main.DefaultSamplerState,
            DepthStencilState.None,
            Main.Rasterizer,
            null);

        try
        {
            for (int i = 0; i < rCount; i++)
                renderPrim(renderers[i], sb);
            if (manualQueue is not null)
                while (manualQueue.TryDequeue(out Action? act)) act();
        }
        finally
        {
            sb.End();
        }
        PixelLayerHasContent[layerIdx] = true;
    }

    private static void OnPixelDrawTargetScaled(Action<object> orig, object target)
    {
        if (target is null || _getManagedRtTarget?.Invoke(target) is not { IsDisposed: false, IsContentLost: false })
        {
            return;
        }

        if (ReferenceEquals(target, _getPixelTargetBeforeNpcs?.Invoke()))
        {
            if (!PixelLayerHasContent[0]) return;
        }
        else if (ReferenceEquals(target, _getPixelTargetAfterNpcs?.Invoke()))
        {
            if (!PixelLayerHasContent[1]) return;
        }
        else if (ReferenceEquals(target, _getPixelTargetBeforeProjs?.Invoke()))
        {
            if (!PixelLayerHasContent[2]) return;
        }
        else if (ReferenceEquals(target, _getPixelTargetAfterProjs?.Invoke()))
        {
            if (!PixelLayerHasContent[3]) return;
        }

        orig(target);
    }

    // =========================================================================
    // 3. RenderTargetManager & ManagedRenderTarget leak + resize + flush fixes
    // =========================================================================

    private static bool TryInstallRenderTargetFixes(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? rtmType = asm.GetType("Luminance.Core.Graphics.RenderTargetManager");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
            if (rtmType is null || rtType is null)
            {
                return false;
            }

            MethodInfo? targetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);
            MethodInfo? isUninitGetter = rtType.GetProperty("IsUninitialized", AnyFlags)?.GetGetMethod(true);
            MethodInfo? setDisposed = rtType.GetProperty("IsDisposed", AnyFlags)?.GetSetMethod(true);
            MethodInfo? shouldResetGetter = rtType.GetProperty("ShouldResetUponScreenResize", AnyFlags)?.GetGetMethod(true);
            MethodInfo? waitingGetter = rtType.GetProperty("WaitingForFirstInitialization", AnyFlags)?.GetGetMethod(true);
            MethodInfo? subjectGcGetter = rtType.GetProperty("SubjectToGarbageCollection", AnyFlags)?.GetGetMethod(true);
            MethodInfo? timeGetter = rtType.GetProperty("TimeSinceLastUsage", AnyFlags)?.GetGetMethod(true);
            MethodInfo? timeSetter = rtType.GetProperty("TimeSinceLastUsage", AnyFlags)?.GetSetMethod(true);
            MethodInfo? recreateMethod = rtType.GetMethod("Recreate", AnyFlags, null, new[] { typeof(int), typeof(int) }, null);

            MethodInfo? handleUpdate = rtmType.GetMethod("HandleTargetUpdateLoop", AnyFlags);
            MethodInfo? resizeTargets = rtmType.GetMethod("ResizeScreenSizedTargets", AnyFlags);
            FieldInfo? targetsField = rtmType.GetField("ManagedTargets", AnyFlags);
            FieldInfo? updateEventField = rtmType.GetField("RenderTargetUpdateLoopEvent", AnyFlags);

            if (targetGetter is null || isUninitGetter is null || setDisposed is null ||
                shouldResetGetter is null || waitingGetter is null || subjectGcGetter is null ||
                timeGetter is null || timeSetter is null || recreateMethod is null ||
                handleUpdate is null || resizeTargets is null || targetsField is null || updateEventField is null)
            {
                return false;
            }

            if (targetsField.GetValue(null) is not IList targetsList)
            {
                return false;
            }

            _getRtIsUninitialized = EmitInstanceMethodFunc<bool>(rtType, isUninitGetter);
            _setRtIsDisposed = EmitInstanceAction<bool>(rtType, setDisposed);
            _getRtShouldReset = EmitInstanceMethodFunc<bool>(rtType, shouldResetGetter);
            _getRtWaitingForFirstInit = EmitInstanceMethodFunc<bool>(rtType, waitingGetter);
            _getRtSubjectToGc = EmitInstanceMethodFunc<bool>(rtType, subjectGcGetter);
            _getRtTimeSinceLastUsage = EmitInstanceMethodFunc<int>(rtType, timeGetter);
            _setRtTimeSinceLastUsage = EmitInstanceAction<int>(rtType, timeSetter);
            _recreateRt = EmitInstanceAction2<int, int>(rtType, recreateMethod);
            _managedTargetsList = targetsList;
            _rtUpdateEventField = updateEventField;
            _invokeRtUpdateEvent = EmitVoidDelegateInvoker(updateEventField.FieldType);

            created.Add(new Hook(targetGetter, (GetTargetHook)OnManagedRtGetTarget, order));
            created.Add(new Hook(handleUpdate, (HandleRtUpdateHook)OnHandleTargetUpdateLoop, order));
            created.Add(new Hook(resizeTargets, (ResizeRtHook)OnResizeScreenSizedTargets, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] rtFix skipped: {ex.Message}");
            return false;
        }
    }

    private static RenderTarget2D OnManagedRtGetTarget(Func<object, RenderTarget2D> orig, object self)
    {
        bool wasUninit = _getRtIsUninitialized!(self);
        RenderTarget2D rt = orig(self);
        if (wasUninit)
        {
            // Luminance forgets to clear IsDisposed after lazy recreation, causing permanent GPU VRAM leaks.
            _setRtIsDisposed!(self, false);
        }

        return rt;
    }

    private static void OnHandleTargetUpdateLoop(Action<object, GameTime> orig, object self, GameTime gameTime)
    {
        Delegate? updateEvent = _rtUpdateEventField?.GetValue(null) as Delegate;
        if (updateEvent is not null)
        {
            GraphicsDevice gd = Main.instance.GraphicsDevice;
            Action<Delegate> invokeRt = _invokeRtUpdateEvent!;
            if (DeviceRenderTargetCountRef(gd) == 0)
            {
                // Backbuffer is already bound (99.9% of frames): avoid GetRenderTargets() allocation
                // and only reset to backbuffer if a subscriber actually left an RT bound.
                invokeRt(updateEvent);
                if (DeviceRenderTargetCountRef(gd) != 0)
                {
                    gd.SetRenderTarget(null);
                }
            }
            else
            {
                RenderTargetBinding[] saved = gd.GetRenderTargets();
                invokeRt(updateEvent);
                gd.SetRenderTargets(saved);
            }
        }

        IList? targets = _managedTargetsList;
        if (targets is null)
        {
            return;
        }

        int count = targets.Count;
        for (int i = 0; i < count; i++)
        {
            object? t = targets[i];
            if (t is not null && _getRtSubjectToGc!(t) && !_getRtIsUninitialized!(t))
            {
                int age = _getRtTimeSinceLastUsage!(t) + 1;
                _setRtTimeSinceLastUsage!(t, age);
                if (age >= UnusedRenderTargetTimeoutFrames && t is IDisposable disp)
                {
                    disp.Dispose();
                }
            }
        }
    }

    private static void OnResizeScreenSizedTargets(
        Action<object, On_Main.orig_SetDisplayMode, int, int, bool> orig,
        object self,
        On_Main.orig_SetDisplayMode setDisplayOrig,
        int width,
        int height,
        bool fullscreen)
    {
        int oldW = Main.screenWidth;
        int oldH = Main.screenHeight;
        setDisplayOrig(width, height, fullscreen);
        if (Main.screenWidth == oldW && Main.screenHeight == oldH)
        {
            return;
        }

        IList? targets = _managedTargetsList;
        if (targets is null)
        {
            return;
        }

        int count = targets.Count;
        for (int i = 0; i < count; i++)
        {
            object? target = targets[i];
            if (target is not null && _getRtShouldReset!(target) && !_getRtWaitingForFirstInit!(target))
            {
                object captured = target;
                Main.QueueMainThreadAction(() => _recreateRt!(captured, Main.screenWidth, Main.screenHeight));
            }
        }
    }

    // =========================================================================
    // 4. PrimitiveRenderer NoOverwrite ring buffer + O(N) trail + raster fix
    // =========================================================================

    private static int TryInstallPrimitiveRendererFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? primType = asm.GetType("Luminance.Core.Graphics.PrimitiveRenderer");
            Type? settingsType = asm.GetType("Luminance.Core.Graphics.PrimitiveSettings");
            Type? vertexType = asm.GetType("Luminance.Core.Graphics.VertexPosition2DColorTexture");
            if (primType is null || settingsType is null || vertexType is null)
            {
                return 0;
            }

            FieldInfo? fVb = primType.GetField("VertexBuffer", AnyFlags);
            FieldInfo? fIb = primType.GetField("IndexBuffer", AnyFlags);
            FieldInfo? fVerts = primType.GetField("MainVertices", AnyFlags);
            FieldInfo? fIndices = primType.GetField("MainIndices", AnyFlags);
            FieldInfo? fQuadIndices = primType.GetField("QuadIndices", AnyFlags);
            FieldInfo? fMainPos = primType.GetField("MainPositions", AnyFlags);
            FieldInfo? fPosIdx = primType.GetField("PositionsIndex", AnyFlags);
            FieldInfo? fVertIdx = primType.GetField("VerticesIndex", AnyFlags);
            FieldInfo? fIdxIdx = primType.GetField("IndicesIndex", AnyFlags);

            if (fVb is null || fIb is null || fVerts is null || fIndices is null || fQuadIndices is null ||
                fMainPos is null || fPosIdx is null || fVertIdx is null || fIdxIdx is null)
            {
                return 0;
            }

            _setDynamicVbData = EmitSetDynamicVbData(vertexType);
            if (_setDynamicVbData is null)
            {
                return 0;
            }

            _getPrimVb = EmitStaticFieldGetter<DynamicVertexBuffer?>(fVb);
            _getPrimIb = EmitStaticFieldGetter<DynamicIndexBuffer?>(fIb);
            _getPrimMainVerts = EmitStaticFieldGetter<Array?>(fVerts);
            _getPrimMainIndices = EmitStaticFieldGetter<short[]?>(fIndices);
            _getPrimQuadIndices = EmitStaticFieldGetter<short[]?>(fQuadIndices);
            _getPrimMainPositions = EmitStaticFieldGetter<Vector2[]?>(fMainPos);
            _setPrimPositionsIndex = EmitStaticFieldSetter<short>(fPosIdx);

            // 4a. PrivateRender: isolated rasterizer + NoOverwrite ring-buffer draw
            MethodInfo? privateRender = primType.GetMethod("PrivateRender", AnyFlags, null, Type.EmptyTypes, null);
            if (privateRender is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimPrivateRenderRing",
                privateRender,
                il => PatchPrimIndexedDrawAndRaster(il, fVertIdx, fIdxIdx, useQuadIndices: false),
                config: order).Hook is { } h1)
            {
                created.Add(h1);
                count++;
            }

            // 4b. RenderQuad (Vector2 scale overload): isolated rasterizer + NoOverwrite ring-buffer draw
            MethodInfo? renderQuad = primType.GetMethod(
                "RenderQuad",
                AnyFlags,
                null,
                new[]
                {
                    typeof(Texture2D), typeof(Vector2), typeof(Vector2), typeof(float),
                    typeof(Color?), asm.GetType("Luminance.Core.Graphics.ManagedShader")!, typeof(Quaternion?)
                },
                null);
            if (renderQuad is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimRenderQuadRing",
                renderQuad,
                il => PatchPrimIndexedDrawAndRaster(il, fVertIdx, fIdxIdx, useQuadIndices: true),
                config: order).Hook is { } h2)
            {
                created.Add(h2);
                count++;
            }

            // 4c. RenderCircle: add isolated rasterizer + NoOverwrite ring-buffer draw
            MethodInfo? renderCircle = primType.GetMethod("RenderCircle", AnyFlags);
            if (renderCircle is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimRenderCircleRing",
                renderCircle,
                il => PatchPrimIndexedDrawAndRaster(il, fVertIdx, fIdxIdx, useQuadIndices: false, insertRasterBeforeApply: true),
                config: order).Hook is { } h3)
            {
                created.Add(h3);
                count++;
            }

            // 4d. RenderCircleEdge: add isolated rasterizer + NoOverwrite ring-buffer strip draw
            MethodInfo? renderCircleEdge = primType.GetMethod("RenderCircleEdge", AnyFlags);
            if (renderCircleEdge is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimRenderCircleEdgeRing",
                renderCircleEdge,
                il => PatchPrimStripDrawAndRaster(il, fVertIdx),
                config: order).Hook is { } h4)
            {
                created.Add(h4);
                count++;
            }

            // 4e. AssignPointsRectangleTrail: zero-alloc O(N) scratch array (eliminates O(N^2) Where/ElementAt & new List)
            MethodInfo? assignPoints = primType.GetMethod("AssignPointsRectangleTrail", AnyFlags);
            MethodInfo? smoothenGetter = settingsType.GetProperty("Smoothen", AnyFlags)?.GetGetMethod(true);
            MethodInfo? offsetGetter = settingsType.GetProperty("OffsetFunction", AnyFlags)?.GetGetMethod(true);
            Type? offsetDelType = settingsType.GetNestedType("VertexOffsetFunction", AnyFlags);
            if (assignPoints is not null && smoothenGetter is not null && offsetGetter is not null && offsetDelType is not null)
            {
                _getPrimSettingsSmoothen = EmitInstanceMethodFunc<bool>(settingsType, smoothenGetter);
                _getPrimSettingsOffsetFunc = EmitInstanceMethodFunc<Delegate?>(settingsType, offsetGetter);
                _invokeOffsetFunc = EmitFloatToVector2DelegateInvoker(offsetDelType);
                created.Add(new Hook(assignPoints, (AssignPointsHook)OnAssignPointsRectangleTrail, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] primRing skipped: {ex.Message}");
        }

        return count;
    }

    private static bool PatchPrimIndexedDrawAndRaster(
        ILContext il,
        FieldInfo vertIdxField,
        FieldInfo idxIdxField,
        bool useQuadIndices,
        bool insertRasterBeforeApply = false)
    {
        MethodInfo? applyRaster = typeof(LuminancePerfPatch).GetMethod(nameof(ApplyIsolatedPrimRasterizer), AnyFlags);
        MethodInfo? uploadDraw = typeof(LuminancePerfPatch).GetMethod(
            useQuadIndices ? nameof(UploadAndDrawQuad) : nameof(UploadAndDrawMainIndexed), AnyFlags);
        if (applyRaster is null || uploadDraw is null)
        {
            return false;
        }

        // Replace `GraphicsDevice.RasterizerState = RasterizerState.CullNone; .ScissorTestEnable = true; ScissorRectangle = ...`
        // if present, or insert ApplyIsolatedPrimRasterizer before VertexBuffer.SetData.
        int vbSetIdx = -1;
        int drawIdx = -1;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            if (il.Instrs[i].OpCode == CecilOpCodes.Ldsfld &&
                il.Instrs[i].Operand is FieldReference fr &&
                fr.Name == "VertexBuffer" &&
                vbSetIdx < 0)
            {
                vbSetIdx = i;
            }
            else if (vbSetIdx >= 0 &&
                     (il.Instrs[i].OpCode == CecilOpCodes.Callvirt || il.Instrs[i].OpCode == CecilOpCodes.Call) &&
                     il.Instrs[i].Operand is MethodReference mr &&
                     mr.Name == "DrawIndexedPrimitives")
            {
                drawIdx = i;
                break;
            }
        }

        if (vbSetIdx < 0 || drawIdx <= vbSetIdx)
        {
            return false;
        }

        // Neutralize any `set_ScissorTestEnable(true)` mutation on the global RasterizerState.CullNone singleton.
        if (!insertRasterBeforeApply)
        {
            for (int i = 0; i < vbSetIdx; i++)
            {
                if ((il.Instrs[i].OpCode == CecilOpCodes.Call || il.Instrs[i].OpCode == CecilOpCodes.Ldsfld) &&
                    ((il.Instrs[i].Operand is FieldReference f && f.Name == "CullNone") ||
                     (il.Instrs[i].Operand is MethodReference m && m.Name == "get_CullNone")))
                {
                    // Replace RasterizerState.CullNone with our isolated state field so .ScissorTestEnable = true
                    // only touches IsolatedCullNoneScreen (never FNA's shared CullNone singleton).
                    FieldInfo isolatedField = typeof(LuminancePerfPatch).GetField(nameof(IsolatedCullNoneScreen), AnyFlags)!;
                    il.Instrs[i].OpCode = CecilOpCodes.Ldsfld;
                    il.Instrs[i].Operand = il.Import(isolatedField);
                }
            }
        }

        // Replace [vbSetIdx .. drawIdx] with call to UploadAndDraw* (keeping original first instruction as jump target!).
        var cursor = new ILCursor(il);
        cursor.Index = vbSetIdx;
        cursor.Emit(CecilOpCodes.Call, il.Import(applyRaster));

        if (useQuadIndices)
        {
            cursor.Emit(CecilOpCodes.Call, il.Import(uploadDraw));
        }
        else
        {
            cursor.Emit(CecilOpCodes.Ldsfld, il.Import(vertIdxField));
            cursor.Emit(CecilOpCodes.Ldsfld, il.Import(idxIdxField));
            cursor.Emit(CecilOpCodes.Call, il.Import(uploadDraw));
        }

        int removeCount = drawIdx - vbSetIdx + 1;
        cursor.RemoveRange(removeCount);
        return true;
    }

    private static bool PatchPrimStripDrawAndRaster(ILContext il, FieldInfo vertIdxField)
    {
        MethodInfo? applyRaster = typeof(LuminancePerfPatch).GetMethod(nameof(ApplyIsolatedPrimRasterizer), AnyFlags);
        MethodInfo? uploadStrip = typeof(LuminancePerfPatch).GetMethod(nameof(UploadAndDrawMainStrip), AnyFlags);
        if (applyRaster is null || uploadStrip is null)
        {
            return false;
        }

        int vbSetIdx = -1;
        int drawIdx = -1;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            if (il.Instrs[i].OpCode == CecilOpCodes.Ldsfld &&
                il.Instrs[i].Operand is FieldReference fr &&
                fr.Name == "VertexBuffer" &&
                vbSetIdx < 0)
            {
                vbSetIdx = i;
            }
            else if (vbSetIdx >= 0 &&
                     (il.Instrs[i].OpCode == CecilOpCodes.Callvirt || il.Instrs[i].OpCode == CecilOpCodes.Call) &&
                     il.Instrs[i].Operand is MethodReference mr &&
                     mr.Name == "DrawPrimitives")
            {
                drawIdx = i;
                break;
            }
        }

        if (vbSetIdx < 0 || drawIdx <= vbSetIdx)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        cursor.Index = vbSetIdx;
        cursor.Emit(CecilOpCodes.Call, il.Import(applyRaster));
        cursor.Emit(CecilOpCodes.Ldsfld, il.Import(vertIdxField));
        cursor.Emit(CecilOpCodes.Call, il.Import(uploadStrip));
        cursor.RemoveRange(drawIdx - vbSetIdx + 1);
        return true;
    }

    private static void ApplyIsolatedPrimRasterizer()
    {
        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.RasterizerState = IsolatedCullNoneScreen;
        gd.ScissorRectangle = gd.Viewport.Bounds;
    }

    private static void UploadAndDrawMainIndexed(short vertCount, short idxCount)
    {
        short[]? indices = _getPrimMainIndices?.Invoke();
        if (indices is not null)
        {
            UploadAndDrawIndexedCore(vertCount, indices, idxCount);
        }
    }

    private static void UploadAndDrawQuad()
    {
        short[]? quadIndices = _getPrimQuadIndices?.Invoke();
        if (quadIndices is not null)
        {
            UploadAndDrawIndexedCore(4, quadIndices, quadIndices.Length);
        }
    }

    private static void UploadAndDrawIndexedCore(int vertCount, short[] indices, int idxCount)
    {
        DynamicVertexBuffer? vb = _getPrimVb?.Invoke();
        DynamicIndexBuffer? ib = _getPrimIb?.Invoke();
        Array? verts = _getPrimMainVerts?.Invoke();
        SetDynamicVbDataDelegate? setVb = _setDynamicVbData;
        if (vb is null || vb.IsDisposed || ib is null || ib.IsDisposed || verts is null || setVb is null || vertCount <= 0 || idxCount < 3)
        {
            return;
        }

        if (!ReferenceEquals(vb, _lastPrimVb) || vb.IsContentLost)
        {
            _lastPrimVb = vb;
            _primVertCursor = 0;
        }

        if (!ReferenceEquals(ib, _lastPrimIb) || ib.IsContentLost)
        {
            _lastPrimIb = ib;
            _primIdxCursor = 0;
        }

        int stride = vb.VertexDeclaration.VertexStride;
        SetDataOptions vOpt;
        if (_primVertCursor + vertCount > vb.VertexCount || _primVertCursor == 0)
        {
            _primVertCursor = 0;
            vOpt = SetDataOptions.Discard;
        }
        else
        {
            vOpt = SetDataOptions.NoOverwrite;
        }

        int baseVertex = _primVertCursor;
        setVb(vb, baseVertex * stride, verts, 0, vertCount, stride, vOpt);
        _primVertCursor = baseVertex + vertCount;

        SetDataOptions iOpt;
        if (_primIdxCursor + idxCount > ib.IndexCount || _primIdxCursor == 0)
        {
            _primIdxCursor = 0;
            iOpt = SetDataOptions.Discard;
        }
        else
        {
            iOpt = SetDataOptions.NoOverwrite;
        }

        int startIndex = _primIdxCursor;
        ib.SetData(startIndex * sizeof(short), indices, 0, idxCount, iOpt);
        _primIdxCursor = startIndex + idxCount;

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.SetVertexBuffer(vb);
        gd.Indices = ib;
        gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, baseVertex, 0, vertCount, startIndex, idxCount / 3);
    }

    private static void UploadAndDrawMainStrip(short vertCount)
    {
        DynamicVertexBuffer? vb = _getPrimVb?.Invoke();
        Array? verts = _getPrimMainVerts?.Invoke();
        SetDynamicVbDataDelegate? setVb = _setDynamicVbData;
        if (vb is null || vb.IsDisposed || verts is null || setVb is null || vertCount < 3)
        {
            return;
        }

        if (!ReferenceEquals(vb, _lastPrimVb) || vb.IsContentLost)
        {
            _lastPrimVb = vb;
            _primVertCursor = 0;
        }

        int stride = vb.VertexDeclaration.VertexStride;
        SetDataOptions vOpt;
        if (_primVertCursor + vertCount > vb.VertexCount || _primVertCursor == 0)
        {
            _primVertCursor = 0;
            vOpt = SetDataOptions.Discard;
        }
        else
        {
            vOpt = SetDataOptions.NoOverwrite;
        }

        int baseVertex = _primVertCursor;
        setVb(vb, baseVertex * stride, verts, 0, vertCount, stride, vOpt);
        _primVertCursor = baseVertex + vertCount;

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.SetVertexBuffer(vb);
        gd.DrawPrimitives(PrimitiveType.TriangleStrip, baseVertex, vertCount - 2);
    }

    private static bool OnAssignPointsRectangleTrail(
        Func<IEnumerable<Vector2>, object, int, bool> orig,
        IEnumerable<Vector2> positions,
        object settings,
        int pointsToCreate)
    {
        Vector2[]? mainPos = _getPrimMainPositions?.Invoke();
        if (mainPos is null || positions is null || settings is null)
        {
            return orig(positions!, settings!, pointsToCreate);
        }

        pointsToCreate = Math.Min(pointsToCreate, 1999);
        bool smoothen = _getPrimSettingsSmoothen!(settings);
        Vector2 screenPos = Main.screenPosition;

        if (!smoothen)
        {
            // Materialize non-zero positions once into _trailScratch (O(N) instead of O(N^2) Where().ElementAt()).
            int count = CopyNonZeroPositions(positions, ref _trailScratch);
            if (count <= 2)
            {
                _setPrimPositionsIndex!(0);
                return false;
            }

            float denom = pointsToCreate - 1f;
            float countMinus1 = count - 1;
            short posIdx = 0;
            for (int i = 0; i < pointsToCreate; i++)
            {
                float t = (float)i / denom;
                float scaled = t * countMinus1;
                int idx = (int)scaled;
                Vector2 a = _trailScratch[idx];
                Vector2 b = _trailScratch[(idx + 1) % count];
                mainPos[posIdx++] = Vector2.Lerp(a, b, scaled % 0.99999f) - screenPos;
            }

            _setPrimPositionsIndex!(posIdx);
            return true;
        }

        // Smoothen == true: single pass into _trailScratch (replaces per-draw `new List<Vector2>()`).
        Delegate? offsetFunc = _getPrimSettingsOffsetFunc!(settings);
        Func<Delegate, float, Vector2>? invokeOffset = _invokeOffsetFunc;
        int totalInput = positions is ICollection<Vector2> col ? col.Count : CountEnumerable(positions);
        int validCount = 0;
        if (positions is Vector2[] arr)
        {
            if (_trailScratch.Length < arr.Length) Array.Resize(ref _trailScratch, arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                Vector2 p = arr[i];
                if (p == Vector2.Zero) continue;
                Vector2 off = -screenPos;
                if (offsetFunc is not null) off += invokeOffset!(offsetFunc, (float)validCount / totalInput);
                _trailScratch[validCount++] = p + off;
            }
        }
        else if (positions is IList<Vector2> list)
        {
            int n = list.Count;
            if (_trailScratch.Length < n) Array.Resize(ref _trailScratch, n);
            for (int i = 0; i < n; i++)
            {
                Vector2 p = list[i];
                if (p == Vector2.Zero) continue;
                Vector2 off = -screenPos;
                if (offsetFunc is not null) off += invokeOffset!(offsetFunc, (float)validCount / totalInput);
                _trailScratch[validCount++] = p + off;
            }
        }
        else
        {
            foreach (Vector2 p in positions)
            {
                if (p == Vector2.Zero) continue;
                if (validCount >= _trailScratch.Length) Array.Resize(ref _trailScratch, _trailScratch.Length * 2);
                Vector2 off = -screenPos;
                if (offsetFunc is not null) off += invokeOffset!(offsetFunc, (float)validCount / totalInput);
                _trailScratch[validCount++] = p + off;
            }
        }

        if (validCount <= 4)
        {
            _setPrimPositionsIndex!(1);
            return false;
        }

        short outIdx = 1;
        float lastIndexF = validCount - 1f;
        for (int i = 0; i < pointsToCreate; i++)
        {
            float t = (float)i / pointsToCreate;
            float scaled = t * lastIndexF;
            float amount = scaled % 1f;
            int idx = (int)scaled;
            Vector2 v1 = _trailScratch[idx];
            Vector2 v2 = _trailScratch[idx + 1];
            Vector2 v0 = idx > 0 ? _trailScratch[idx - 1] : v1 * 2f - v2;
            Vector2 v3 = idx < validCount - 2 ? _trailScratch[idx + 2] : v2 * 2f - v1;
            mainPos[outIdx++] = Vector2.CatmullRom(v0, v1, v2, v3, amount);
        }

        mainPos[0] = _trailScratch[0];
        mainPos[outIdx++] = _trailScratch[validCount - 1];
        _setPrimPositionsIndex!(outIdx);
        return true;
    }

    private static int CopyNonZeroPositions(IEnumerable<Vector2> positions, ref Vector2[] dst)
    {
        int count = 0;
        if (positions is Vector2[] arr)
        {
            if (dst.Length < arr.Length) Array.Resize(ref dst, arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                Vector2 p = arr[i];
                if (p != Vector2.Zero) dst[count++] = p;
            }
            return count;
        }

        if (positions is IList<Vector2> list)
        {
            int n = list.Count;
            if (dst.Length < n) Array.Resize(ref dst, n);
            for (int i = 0; i < n; i++)
            {
                Vector2 p = list[i];
                if (p != Vector2.Zero) dst[count++] = p;
            }
            return count;
        }

        foreach (Vector2 p in positions)
        {
            if (p != Vector2.Zero)
            {
                if (count >= dst.Length) Array.Resize(ref dst, dst.Length * 2);
                dst[count++] = p;
            }
        }

        return count;
    }

    private static int CountEnumerable(IEnumerable<Vector2> positions)
    {
        int n = 0;
        foreach (Vector2 _ in positions) n++;
        return n;
    }

    // =========================================================================
    // 5. ParticleManager & Particle fast paths + leaks/eviction fixes
    // =========================================================================

    private static int TryInstallParticleManagerFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? pmType = asm.GetType("Luminance.Core.Graphics.ParticleManager");
            Type? partType = asm.GetType("Luminance.Core.Graphics.Particle");
            Type? manualIface = asm.GetType("Luminance.Core.Graphics.IManualParticleRenderer");
            Type? cfgType = asm.GetType("Luminance.Core.Config");
            if (pmType is null || partType is null || manualIface is null)
            {
                return 0;
            }

            _activeParticles = pmType.GetField("ActiveParticles", AnyFlags)?.GetValue(null) as IList;
            _drawCollectionsByBlend = pmType.GetField("DrawCollectionsByBlendState", AnyFlags)?.GetValue(null) as IDictionary;
            _manualDrawCollections = pmType.GetField("ManualDrawCollections", AnyFlags)?.GetValue(null) as IDictionary;
            _manualRenderers = pmType.GetField("ManualRenderers", AnyFlags)?.GetValue(null) as IDictionary;
            if (_activeParticles is null || _drawCollectionsByBlend is null || _manualRenderers is null)
            {
                return 0;
            }

            _stepAndCheckParticleDead = EmitStepAndCheckParticleDead(partType);
            _isParticleDead = EmitIsParticleDead(partType);
            MethodInfo? manualGetter = partType.GetProperty("ManuallyDrawn", AnyFlags)?.GetGetMethod(true);
            MethodInfo? drawMethod = partType.GetMethod("Draw", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? killMethod = partType.GetMethod("Kill", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? removeMethod = manualIface.GetMethod("RemoveParticle", AnyFlags);
            MethodInfo? renderMethod = manualIface.GetMethod("RenderParticles", AnyFlags);
            if (_stepAndCheckParticleDead is null || _isParticleDead is null || manualGetter is null ||
                drawMethod is null || killMethod is null || removeMethod is null || renderMethod is null)
            {
                return 0;
            }

            _getParticleManuallyDrawn = EmitInstanceMethodFunc<bool>(partType, manualGetter);
            _drawParticle = EmitInterfaceSpriteBatchCall(partType, drawMethod);
            _particleKill = EmitInstanceVoidCall(partType, killMethod);
            _manualRendererRemove = EmitInterfaceObjectArgCall(manualIface, removeMethod, partType);
            _manualRendererRender = EmitInstanceVoidCall(manualIface, renderMethod);

            MethodInfo? postUpdate = pmType.GetMethod("PostUpdateDusts", AnyFlags);
            if (postUpdate is not null)
            {
                created.Add(new Hook(postUpdate, (VoidInstanceHook)OnParticlePostUpdateDusts, order));
                count++;
            }

            MethodInfo? drawParticles = pmType.GetMethod("DrawParticles", AnyFlags);
            if (drawParticles is not null)
            {
                created.Add(new Hook(drawParticles, (DrawParticlesHook)OnDrawParticles, order));
                count++;
            }

            MethodInfo? onWorldUnload = pmType.GetMethod("OnWorldUnload", AnyFlags);
            if (onWorldUnload is not null)
            {
                created.Add(new Hook(onWorldUnload, (VoidInstanceHook)OnParticleWorldUnload, order));
                count++;
            }

            MethodInfo? spawnMethod = partType.GetMethod("Spawn", AnyFlags, null, Type.EmptyTypes, null);
            if (spawnMethod is not null && cfgType is not null)
            {
                MethodInfo? maxGetter = cfgType.GetProperty("MaxParticles", AnyFlags)?.GetGetMethod(true);
                if (maxGetter is not null)
                {
                    _getMaxParticlesConfig = EmitGetMaxParticlesConfig(cfgType, maxGetter);
                    if (_getMaxParticlesConfig is not null)
                    {
                        created.Add(new Hook(spawnMethod, (ParticleSpawnHook)OnParticleSpawn, order));
                        count++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] particles skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnParticlePostUpdateDusts(Action<object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            OnParticlePostUpdateDustsCore(orig, self);
        }
    }

    private static void OnParticlePostUpdateDustsCore(Action<object> orig, object self)
    {
        IList? active = _activeParticles;
        if (active is null || active.Count == 0)
        {
            return;
        }

        Func<object, bool> stepAndCheck = _stepAndCheckParticleDead!;
        Func<object, bool> getManual = _getParticleManuallyDrawn!;
        IDictionary? manualRenderers = _manualRenderers;
        Action<object, object>? removeManual = _manualRendererRemove;

        int n = active.Count;
        int write = 0;
        bool anyNonManualDead = false;
        for (int i = 0; i < n && i < active.Count; i++)
        {
            object p = active[i]!;
            int countBefore = active.Count;
            bool dead = stepAndCheck(p);
            if (active.Count < countBefore)
            {
                // A particle's Update() shrank or cleared ActiveParticles directly; re-sync bounds safely.
                n = Math.Min(n, active.Count);
                if (write > active.Count)
                {
                    write = active.Count;
                }

                if (i >= n)
                {
                    break;
                }
            }

            if (dead)
            {
                if (getManual(p))
                {
                    object? renderer = manualRenderers?[p.GetType()];
                    if (renderer is not null)
                    {
                        removeManual!(renderer, p);
                    }
                }
                else
                {
                    anyNonManualDead = true;
                }
            }
            else if (write < active.Count)
            {
                if (write != i) active[write] = p;
                write++;
            }
        }

        int tailEnd = Math.Min(n, active.Count);
        if (write < tailEnd)
        {
            for (int i = tailEnd - 1; i >= write; i--)
            {
                active.RemoveAt(i);
            }
        }

        if (anyNonManualDead && _drawCollectionsByBlend is not null)
        {
            Func<object, bool> isDead = _isParticleDead!;
            foreach (DictionaryEntry entry in _drawCollectionsByBlend)
            {
                if (entry.Value is not IList list || list.Count == 0)
                {
                    continue;
                }

                int ln = list.Count;
                int lw = 0;
                for (int i = 0; i < ln; i++)
                {
                    object p = list[i]!;
                    if (!isDead(p))
                    {
                        if (lw != i) list[lw] = p;
                        lw++;
                    }
                }

                for (int i = ln - 1; i >= lw; i--)
                {
                    list.RemoveAt(i);
                }
            }
        }

        _particleEvictHint = 0;
    }

    private static void OnDrawParticles(
        Action<object, On_Main.orig_DrawDust, Main> orig,
        object self,
        On_Main.orig_DrawDust drawOrig,
        Main main)
    {
        drawOrig(main);

        SpriteBatch sb = Main.spriteBatch;
        IDictionary? byBlend = _drawCollectionsByBlend;
        ParticleDrawSnapshot.Clear();
        ManualRendererSnapshot.Clear();
        lock (ParticleSyncLock)
        {
            if (byBlend is not null)
            {
                try
                {
                    foreach (DictionaryEntry entry in byBlend)
                    {
                        if (entry.Key is not null && entry.Value is IList list && list.Count > 0)
                        {
                            int slot = ParticleDrawSnapshot.Count;
                            if (slot == ParticleBuffers.Count) ParticleBuffers.Add(new ArrayList(list.Count));
                            CopyParticleBucket(list, ParticleBuffers[slot]);
                            ParticleDrawSnapshot.Add((entry.Key, ParticleBuffers[slot]));
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                    ParticleDrawSnapshot.Clear();
                }
            }

            if (_manualRenderers is not null)
            {
                foreach (DictionaryEntry entry in _manualRenderers)
                {
                    if (entry.Value is not null) ManualRendererSnapshot.Add(entry.Value);
                }
            }
        }

        if (ParticleDrawSnapshot.Count > 0)
        {
            Action<object, SpriteBatch> drawP = _drawParticle!;
            Matrix transform = Main.GameViewMatrix.TransformationMatrix;
            for (int snapshotIndex = 0; snapshotIndex < ParticleDrawSnapshot.Count; snapshotIndex++)
            {
                (object key, IList list) = ParticleDrawSnapshot[snapshotIndex];

                sb.Begin(
                    SpriteSortMode.Deferred,
                    (BlendState)key,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null,
                    transform);
                try
                {
                    int count = list.Count;
                    for (int i = 0; i < count; i++)
                    {
                        drawP(list[i]!, sb);
                    }
                }
                finally
                {
                    sb.End();
                }
            }
        }

        // Manual renderers read their own mutable Particles lists directly.
        lock (ParticleSyncLock)
        {
            Action<object> renderManual = _manualRendererRender!;
            for (int i = 0; i < ManualRendererSnapshot.Count; i++)
            {
                renderManual(ManualRendererSnapshot[i]);
            }
        }

        // Only begin an Immediate SpriteBatch when at least one non-manual metaball actually wants to render.
        IList? metaballs = _metaballTypesList;
        if (metaballs is not null && metaballs.Count > 0 && _getMetaballShouldRender is not null &&
            _getMetaballDrawnManually is not null && _metaballRenderLayerWithShader is not null)
        {
            bool anyAutoMetaball = false;
            int mCount = metaballs.Count;
            for (int i = 0; i < mCount; i++)
            {
                object? m = metaballs[i];
                if (m is not null && _getMetaballShouldRender(m) && !_getMetaballDrawnManually(m))
                {
                    anyAutoMetaball = true;
                    break;
                }
            }

            if (anyAutoMetaball)
            {
                sb.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.AlphaBlend,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null,
                    Main.GameViewMatrix.TransformationMatrix);
                try
                {
                    for (int i = 0; i < mCount; i++)
                    {
                        object? m = metaballs[i];
                        if (m is not null && _getMetaballShouldRender(m) && !_getMetaballDrawnManually(m))
                        {
                            _metaballRenderLayerWithShader(m);
                        }
                    }
                }
                finally
                {
                    sb.End();
                }
            }
        }
    }

    private static void OnParticleWorldUnload(Action<object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            orig(self);
            if (_manualDrawCollections is not null)
            {
                foreach (DictionaryEntry entry in _manualDrawCollections)
                {
                    (entry.Value as IList)?.Clear();
                }
            }

            if (_manualRenderers is not null)
            {
                foreach (DictionaryEntry entry in _manualRenderers)
                {
                    if (entry.Value is null) continue;
                    FieldInfo? particlesField = entry.Value.GetType().GetField("Particles", AnyFlags);
                    (particlesField?.GetValue(entry.Value) as IList)?.Clear();
                }
            }

            _particleEvictHint = 0;
        }
    }

    private static object OnParticleSpawn(Func<object, object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            return OnParticleSpawnCore(orig, self);
        }
    }

    private static object OnParticleSpawnCore(Func<object, object> orig, object self)
    {
        if (Main.dedServ)
        {
            return self;
        }

        IList? active = _activeParticles;
        int maxP = _getMaxParticlesConfig!();
        if (active is not null && active.Count > maxP)
        {
            int count = active.Count;
            // Only intervene when ActiveParticles[0] is already dead (so Luminance's
            // ActiveParticles.First().Kill() would be a wasted no-op instead of evicting
            // the next live oldest particle). When index 0 is still live, let orig(self)
            // kill it once without double-killing.
            if (count > 0 && _isParticleDead!(active[0]!))
            {
                int start = _particleEvictHint;
                if ((uint)start >= (uint)count) start = 1;
                bool evicted = false;
                for (int i = start; i < count; i++)
                {
                    object p = active[i]!;
                    if (!_isParticleDead!(p))
                    {
                        _particleKill!(p);
                        _particleEvictHint = i + 1;
                        evicted = true;
                        break;
                    }
                }

                if (!evicted)
                {
                    for (int i = 1; i < start; i++)
                    {
                        object p = active[i]!;
                        if (!_isParticleDead!(p))
                        {
                            _particleKill!(p);
                            _particleEvictHint = i + 1;
                            break;
                        }
                    }
                }
            }
            else
            {
                _particleEvictHint = 1;
            }
        }

        return orig(self);
    }

    // =========================================================================
    // 6. ManagedShader / ManagedScreenFilter / ShaderManager GC & bug fixes
    // =========================================================================

    private static int TryInstallShaderFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? msType = asm.GetType("Luminance.Core.Graphics.ManagedShader");
            Type? sfType = asm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
            Type? smType = asm.GetType("Luminance.Core.Graphics.ShaderManager");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");

            if (msType is not null)
            {
                FieldInfo? fShader = msType.GetField("Shader", AnyFlags);
                FieldInfo? fCache = msType.GetField("parameterCache", AnyFlags);
                MethodInfo? disposedGetter = msType.GetProperty("Disposed", AnyFlags)?.GetGetMethod(true);
                MethodInfo? trySet = msType.GetMethod("TrySetParameter", AnyFlags, null, new[] { typeof(string), typeof(object) }, null);
                MethodInfo? setTex = msType.GetMethod("SetTexture", AnyFlags, null, new[] { typeof(Texture2D), typeof(int), typeof(SamplerState) }, null);
                MethodInfo? apply = msType.GetMethod("Apply", AnyFlags, null, new[] { typeof(string) }, null);
                MethodInfo? resetCache = msType.GetMethod("ResetCache", AnyFlags, null, Type.EmptyTypes, null);

                if (fShader is not null && fCache is not null && disposedGetter is not null)
                {
                    _getManagedShaderRef = EmitInstanceFieldGetter<Ref<Effect>?>(msType, fShader);
                    _getManagedShaderParamCache = EmitInstanceFieldGetter<Dictionary<string, object>?>(msType, fCache);
                    _getManagedShaderDisposed = EmitInstanceMethodFunc<bool>(msType, disposedGetter);

                    if (trySet is not null)
                    {
                        created.Add(new Hook(trySet, (TrySetParamHook)OnManagedShaderTrySetParameter, order));
                        count++;
                    }

                    if (setTex is not null)
                    {
                        created.Add(new Hook(setTex, (SetTexHook)OnManagedShaderSetTexture, order));
                        count++;
                    }

                    if (apply is not null)
                    {
                        created.Add(new Hook(apply, (ManagedShaderApplyHook)OnManagedShaderApply, order));
                        count++;
                    }

                    if (resetCache is not null)
                    {
                        created.Add(new Hook(resetCache, (VoidInstanceHook)OnManagedShaderResetCache, order));
                    }
                }
            }

            if (sfType is not null)
            {
                MethodInfo? shaderGetter = sfType.GetProperty("Shader", AnyFlags)?.GetGetMethod(true);
                FieldInfo? fCache = sfType.GetField("parameterCache", AnyFlags);
                MethodInfo? opacityGetter = sfType.GetProperty("Opacity", AnyFlags)?.GetGetMethod(true);
                MethodInfo? focusGetter = sfType.GetProperty("FocusPosition", AnyFlags)?.GetGetMethod(true);
                FieldInfo? fDeferred = sfType.GetField("DeferredTextures", AnyFlags);
                Type? defTexType = sfType.GetNestedType("DeferredTexture", AnyFlags);

                if (shaderGetter is not null && fCache is not null && opacityGetter is not null &&
                    focusGetter is not null && fDeferred is not null && defTexType is not null)
                {
                    _getScreenFilterRef = EmitInstanceMethodFunc<Ref<Effect>?>(sfType, shaderGetter);
                    _getScreenFilterParamCache = EmitInstanceFieldGetter<Dictionary<string, object>?>(sfType, fCache);
                    _getScreenFilterOpacity = EmitInstanceMethodFunc<float>(sfType, opacityGetter);
                    _getScreenFilterFocusPos = EmitInstanceMethodFunc<Vector2>(sfType, focusGetter);
                    _getScreenFilterDeferredTex = EmitInstanceFieldGetter<IDictionary?>(sfType, fDeferred);

                    MethodInfo? texGetter = defTexType.GetProperty("Texture", AnyFlags)?.GetGetMethod(true);
                    MethodInfo? idxGetter = defTexType.GetProperty("Index", AnyFlags)?.GetGetMethod(true);
                    MethodInfo? sampGetter = defTexType.GetProperty("SamplerState", AnyFlags)?.GetGetMethod(true);
                    if (texGetter is not null && idxGetter is not null && sampGetter is not null)
                    {
                        _getDeferredTexTexture = EmitInstanceMethodFunc<Texture2D?>(defTexType, texGetter);
                        _getDeferredTexIndex = EmitInstanceMethodFunc<int>(defTexType, idxGetter);
                        _getDeferredTexSampler = EmitInstanceMethodFunc<SamplerState?>(defTexType, sampGetter);
                    }

                    MethodInfo? trySet = sfType.GetMethod("TrySetParameter", AnyFlags, null, new[] { typeof(string), typeof(object) }, null);
                    if (trySet is not null)
                    {
                        created.Add(new Hook(trySet, (TrySetParamHook)OnScreenFilterTrySetParameter, order));
                        count++;
                    }

                    MethodInfo? setCommon = sfType.GetMethod("SetCommonParameters", AnyFlags, null, Type.EmptyTypes, null);
                    if (setCommon is not null)
                    {
                        created.Add(new Hook(setCommon, (VoidInstanceHook)OnScreenFilterSetCommonParameters, order));
                        count++;
                    }

                    MethodInfo? supplyDef = sfType.GetMethod("SupplyDeferredTextures", AnyFlags, null, Type.EmptyTypes, null);
                    if (supplyDef is not null && _getDeferredTexTexture is not null)
                    {
                        created.Add(new Hook(supplyDef, (VoidInstanceHook)OnScreenFilterSupplyDeferredTextures, order));
                        count++;
                    }

                    MethodInfo? applyMethod = sfType.GetMethod("Apply", AnyFlags, null, new[] { typeof(bool), typeof(string) }, null);
                    if (applyMethod is not null)
                    {
                        _screenFilterApply = EmitInstanceAction2<bool, string?>(sfType, applyMethod);
                    }
                }
            }

            if (smType is not null && rtType is not null && _getScreenFilterOpacity is not null && _screenFilterApply is not null)
            {
                FieldInfo? fFilters = smType.GetField("filters", AnyFlags);
                MethodInfo? mainTargetGetter = smType.GetProperty("MainTarget", AnyFlags)?.GetGetMethod(true);
                MethodInfo? auxTargetGetter = smType.GetProperty("AuxiliaryTarget", AnyFlags)?.GetGetMethod(true);
                MethodInfo? rtTargetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);
                MethodInfo? applyFilters = smType.GetMethod("ApplyScreenFilters", AnyFlags);

                if (fFilters is not null && mainTargetGetter is not null && auxTargetGetter is not null &&
                    rtTargetGetter is not null && applyFilters is not null)
                {
                    _getFiltersDict = EmitStaticFieldGetter<IDictionary?>(fFilters);
                    _getShaderMainTarget = EmitStaticMethodObjectGetter(mainTargetGetter);
                    _getShaderAuxTarget = EmitStaticMethodObjectGetter(auxTargetGetter);
                    _getManagedRtTarget ??= EmitInstanceMethodFunc<RenderTarget2D>(rtType, rtTargetGetter);

                    created.Add(new Hook(applyFilters, (ApplyScreenFiltersHook)OnApplyScreenFilters, order));
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] shaders skipped: {ex.Message}");
        }

        return count;
    }

    private static EffectParamSlotCache GetSlotCache(Effect effect) =>
        EffectSlotCaches.GetValue(effect, static e => new EffectParamSlotCache(e));

    private static bool TrySetParamCore(Effect effect, Dictionary<string, object> cache, string name, object value)
    {
        EffectParameter? p = GetSlotCache(effect).GetParam(name);
        if (p is null)
        {
            return false;
        }

        // Never treat Array values as cache hits via Array.Equals (reference equality), because mods
        // frequently mutate float[]/Vector2[]/Matrix[] buffers in place between frames.
        bool isArray = value is Array;
        if (!isArray && cache.TryGetValue(name, out object? existing) && existing is not null && existing.Equals(value))
        {
            return false;
        }

        if (!isArray)
        {
            cache[name] = value;
        }
        else
        {
            cache.Remove(name);
        }

        switch (value)
        {
            case float v: p.SetValue(v); return true;
            case Vector2 v: p.SetValue(v); return true;
            case Vector4 v: p.SetValue(v); return true;
            case Matrix v: p.SetValue(v); return true;
            case Color c: p.SetValue(c.ToVector3()); return true;
            case Vector3 v: p.SetValue(v); return true;
            case bool v: p.SetValue(v); return true;
            case int v: p.SetValue(v); return true;
            case Rectangle r: p.SetValue(new Vector4(r.X, r.Y, r.Width, r.Height)); return true;
            case Texture2D t: p.SetValue(t); return true;
            case float[] a: p.SetValue(a); return true;
            case Vector2[] a: p.SetValue(a); return true;
            case Vector3[] a: p.SetValue(a); return true;
            case Vector4[] a: p.SetValue(a); return true;
            case Matrix[] a: p.SetValue(a); return true;
            case int[] a: p.SetValue(a); return true;
            case bool[] a: p.SetValue(a); return true;
            default: return false;
        }
    }

    private static bool OnManagedShaderTrySetParameter(
        Func<object, string, object, bool> orig, object self, string name, object value)
    {
        if (Main.dedServ || name is null)
        {
            return false;
        }

        Effect? effect = _getManagedShaderRef!(self)?.Value;
        Dictionary<string, object>? cache = _getManagedShaderParamCache!(self);
        if (effect is null || cache is null)
        {
            return orig(self, name, value);
        }

        if (name == "globalTime" && value is float f)
        {
            ManagedShaderRuntimeState state = ManagedShaderStates.GetOrCreateValue(self);
            if (ReferenceEquals(state.LastEffect, effect) && state.LastGlobalTime == f)
            {
                return false;
            }

            EffectParameter? gt = GetSlotCache(effect).GlobalTime;
            if (gt is null) return false;
            state.LastEffect = effect;
            state.LastGlobalTime = f;
            gt.SetValue(f);
            return true;
        }

        return TrySetParamCore(effect, cache, name, value);
    }

    private static void OnManagedShaderSetTexture(
        Action<object, Texture2D, int, SamplerState?> orig,
        object self,
        Texture2D texture,
        int textureIndex,
        SamplerState? samplerStateOverride)
    {
        if (Main.dedServ)
        {
            return;
        }

        Effect? effect = _getManagedShaderRef!(self)?.Value;
        if (effect is not null && texture is not null && (uint)textureIndex < 16u)
        {
            EffectParameter? sizeParam = GetSlotCache(effect).TextureSize[textureIndex];
            if (sizeParam is not null)
            {
                sizeParam.SetValue(new Vector2(texture.Width, texture.Height));
                _getManagedShaderParamCache!(self)?.Remove(TextureSizeParamNames[textureIndex]);
            }
        }
        else if (effect is not null && texture is not null)
        {
            TrySetParamCore(effect, _getManagedShaderParamCache!(self)!, $"textureSize{textureIndex}", texture.Size());
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.Textures[textureIndex] = texture;
        if (samplerStateOverride is not null)
        {
            gd.SamplerStates[textureIndex] = samplerStateOverride;
        }
    }

    private static void OnManagedShaderApply(Action<object, string> orig, object self, string passName)
    {
        if (Main.dedServ || _getManagedShaderDisposed!(self))
        {
            return;
        }

        Effect? effect = _getManagedShaderRef!(self)?.Value;
        if (effect is null)
        {
            orig(self, passName);
            return;
        }

        EffectParamSlotCache slots = GetSlotCache(effect);
        if (slots.GlobalTime is not null)
        {
            float now = Main.GlobalTimeWrappedHourly;
            ManagedShaderRuntimeState state = ManagedShaderStates.GetOrCreateValue(self);
            if (!ReferenceEquals(state.LastEffect, effect) || state.LastGlobalTime != now)
            {
                state.LastEffect = effect;
                state.LastGlobalTime = now;
                slots.GlobalTime.SetValue(now);
                _getManagedShaderParamCache!(self)?.Remove("globalTime");
            }
        }

        EffectPass? pass = slots.GetPass(passName);
        if (pass is not null)
        {
            pass.Apply();
        }
        else if (passName is null)
        {
            effect.CurrentTechnique.Passes[0].Apply();
        }
        else
        {
            effect.CurrentTechnique.Passes[passName].Apply();
        }
    }

    private static void OnManagedShaderResetCache(Action<object> orig, object self)
    {
        orig(self);
        if (ManagedShaderStates.TryGetValue(self, out ManagedShaderRuntimeState? state))
        {
            state.LastEffect = null;
            state.LastGlobalTime = float.NaN;
        }
    }

    private static bool OnScreenFilterTrySetParameter(
        Func<object, string, object, bool> orig, object self, string name, object value)
    {
        if (Main.dedServ || name is null)
        {
            return false;
        }

        Effect? effect = _getScreenFilterRef!(self)?.Value;
        Dictionary<string, object>? cache = _getScreenFilterParamCache!(self);
        if (effect is null || cache is null)
        {
            return orig(self, name, value);
        }

        return TrySetParamCore(effect, cache, name, value);
    }

    private static void OnScreenFilterSetCommonParameters(Action<object> orig, object self)
    {
        Effect? effect = _getScreenFilterRef!(self)?.Value;
        if (effect is null)
        {
            orig(self);
            return;
        }

        EffectParamSlotCache slots = GetSlotCache(effect);
        slots.GlobalTime?.SetValue(Main.GlobalTimeWrappedHourly);
        slots.Opacity?.SetValue(_getScreenFilterOpacity!(self));
        slots.FocusPosition?.SetValue(_getScreenFilterFocusPos!(self));
        slots.ScreenPosition?.SetValue(Main.screenPosition);
        slots.ScreenSize?.SetValue(new Vector2(Main.screenWidth, Main.screenHeight));
        Dictionary<string, object>? cache = _getScreenFilterParamCache?.Invoke(self);
        if (cache is not null && cache.Count > 0)
        {
            cache.Remove("globalTime");
            cache.Remove("opacity");
            cache.Remove("focusPosition");
            cache.Remove("screenPosition");
            cache.Remove("screenSize");
        }
    }

    private static void OnScreenFilterSupplyDeferredTextures(Action<object> orig, object self)
    {
        Effect? effect = _getScreenFilterRef!(self)?.Value;
        IDictionary? deferred = _getScreenFilterDeferredTex!(self);
        if (effect is null || deferred is null || deferred.Count == 0)
        {
            return;
        }

        EffectParamSlotCache slots = GetSlotCache(effect);
        Dictionary<string, object>? cache = _getScreenFilterParamCache?.Invoke(self);
        GraphicsDevice gd = Main.instance.GraphicsDevice;
        foreach (DictionaryEntry entry in deferred)
        {
            object? dt = entry.Value;
            if (dt is null) continue;
            int idx = _getDeferredTexIndex!(dt);
            Texture2D? tex = _getDeferredTexTexture!(dt);
            SamplerState? samp = _getDeferredTexSampler!(dt);
            if (tex is not null)
            {
                if ((uint)idx < 16u)
                {
                    slots.TextureSize[idx]?.SetValue(new Vector2(tex.Width, tex.Height));
                    cache?.Remove(TextureSizeParamNames[idx]);
                }
                else
                {
                    string sizeName = $"textureSize{idx}";
                    slots.GetParam(sizeName)?.SetValue(tex.Size());
                    cache?.Remove(sizeName);
                }
            }

            gd.Textures[idx] = tex;
            if (samp is not null)
            {
                gd.SamplerStates[idx] = samp;
            }
        }
    }

    private static void OnApplyScreenFilters(
        Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> orig,
        RenderTarget2D unused1,
        RenderTarget2D screenTarget1,
        RenderTarget2D unused2,
        Color clearColor)
    {
        IDictionary? filters = _getFiltersDict?.Invoke();
        if (filters is null || filters.Count == 0)
        {
            return;
        }

        ActiveFiltersScratch.Clear();
        Func<object, float> getOpacity = _getScreenFilterOpacity!;
        foreach (DictionaryEntry entry in filters)
        {
            object? f = entry.Value;
            if (f is not null && getOpacity(f) > 0f)
            {
                ActiveFiltersScratch.Add(f);
            }
        }

        // Skip both gravDir == -1f RT blits when no Luminance screen filter is active.
        if (ActiveFiltersScratch.Count == 0)
        {
            return;
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        SpriteBatch sb = Main.spriteBatch;
        Func<object, RenderTarget2D> getRt = _getManagedRtTarget!;
        object mainManaged = _getShaderMainTarget!()!;
        object auxManaged = _getShaderAuxTarget!()!;

        RenderTarget2D? output = null;
        RenderTarget2D input = screenTarget1;
        if (Main.player[Main.myPlayer].gravDir == -1f)
        {
            RenderTarget2D auxRt = getRt(auxManaged);
            output = auxRt;
            gd.SetRenderTarget(auxRt);
            gd.Clear(clearColor);
            sb.Begin(
                SpriteSortMode.Immediate,
                BlendState.AlphaBlend,
                SamplerState.LinearClamp,
                DepthStencilState.Default,
                RasterizerState.CullNone,
                null,
                Matrix.Invert(Main.GameViewMatrix.EffectMatrix));
            sb.Draw(input, Vector2.Zero, null, Color.White, 0f, Vector2.Zero, 1f, SpriteEffects.FlipVertically, 0f);
            sb.End();
            input = auxRt;
        }

        RenderTarget2D mainRt = getRt(mainManaged);
        Action<object, bool, string?> applyFilter = _screenFilterApply!;
        int activeCount = ActiveFiltersScratch.Count;
        for (int i = 0; i < activeCount; i++)
        {
            output = ReferenceEquals(input, mainRt) ? getRt(auxManaged) : mainRt;
            gd.SetRenderTarget(output);
            gd.Clear(clearColor);
            sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend);
            applyFilter(ActiveFiltersScratch[i], true, null);
            sb.Draw(input, Vector2.Zero, Main.ColorOfTheSkies);
            sb.End();
            input = output;
        }

        ActiveFiltersScratch.Clear();

        if (output is not null)
        {
            gd.SetRenderTarget(screenTarget1);
            // Replace every pixel, including transparent pixels from the filter.
            sb.Begin(SpriteSortMode.Deferred, BlendState.Opaque);
            sb.Draw(output, Vector2.Zero, Color.White);
            sb.End();
        }
    }

    // =========================================================================
    // 7. MetaballManager & MetaballType zero-LINQ + tight bounding-box draw
    // =========================================================================

    private static int TryInstallMetaballFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? mmType = asm.GetType("Luminance.Core.Graphics.MetaballManager");
            Type? mtType = asm.GetType("Luminance.Core.Graphics.MetaballType");
            Type? miType = asm.GetType("Luminance.Core.Graphics.MetaballInstance");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
            if (mmType is null || mtType is null || miType is null || rtType is null)
            {
                return 0;
            }

            _metaballTypesList = mmType.GetField("MetaballTypes", AnyFlags)?.GetValue(null) as IList;
            MethodInfo? shouldRenderGetter = mtType.GetProperty("ShouldRender", AnyFlags)?.GetGetMethod(true);
            MethodInfo? drawnManuallyGetter = mtType.GetProperty("DrawnManually", AnyFlags)?.GetGetMethod(true);
            FieldInfo? fLayerTargets = mtType.GetField("LayerTargets", AnyFlags);
            FieldInfo? fParticles = mtType.GetField("Particles", AnyFlags);
            FieldInfo? fCenter = miType.GetField("Center", AnyFlags);
            FieldInfo? fSize = miType.GetField("Size", AnyFlags);
            MethodInfo? updateMethod = mtType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? customBegin = mtType.GetMethod("PerformCustomSpritebatchBegin", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? drawInstances = mtType.GetMethod("DrawInstances", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? extraDrawing = mtType.GetMethod("ExtraDrawing", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? renderLayer = mtType.GetMethod("RenderLayerWithShader", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? prepareShader = mtType.GetMethod("PrepareShaderForTarget", AnyFlags, null, new[] { typeof(int) }, null);
            MethodInfo? rtTargetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);

            if (_metaballTypesList is null || shouldRenderGetter is null || drawnManuallyGetter is null ||
                fLayerTargets is null || fParticles is null || fCenter is null || fSize is null ||
                updateMethod is null || customBegin is null || drawInstances is null || extraDrawing is null ||
                renderLayer is null || prepareShader is null || rtTargetGetter is null)
            {
                return 0;
            }

            _getMetaballShouldRender = EmitInstanceMethodFunc<bool>(mtType, shouldRenderGetter);
            _getMetaballDrawnManually = EmitInstanceMethodFunc<bool>(mtType, drawnManuallyGetter);
            _getMetaballLayerTargets = EmitInstanceFieldGetter<IList?>(mtType, fLayerTargets);
            _getMetaballParticles = EmitInstanceFieldGetter<IList?>(mtType, fParticles);
            _getMetaballInstCenter = EmitInstanceFieldGetter<Vector2>(miType, fCenter);
            _getMetaballInstSize = EmitInstanceFieldGetter<float>(miType, fSize);
            _stepAndCheckMetaballDead = EmitStepAndCheckMetaballDead(mtType, miType);
            _metaballUpdate = EmitInstanceVoidCall(mtType, updateMethod);
            _metaballCustomBegin = EmitInstanceMethodFunc1<SpriteBatch, bool>(mtType, customBegin);
            _metaballDrawInstances = EmitInstanceVoidCall(mtType, drawInstances);
            _metaballRenderLayerWithShader = EmitInstanceVoidCall(mtType, renderLayer);
            _metaballPrepareShaderForTarget = EmitInstanceAction<int>(mtType, prepareShader);
            _getManagedRtTarget ??= EmitInstanceMethodFunc<RenderTarget2D>(rtType, rtTargetGetter);
            _baseMetaballDrawInstances = drawInstances;
            _baseMetaballExtraDrawing = extraDrawing;
            _baseMetaballCustomBegin = customBegin;

            MethodInfo? prepareTargets = mmType.GetMethod("PrepareMetaballTargets", AnyFlags);
            if (prepareTargets is not null)
            {
                created.Add(new Hook(prepareTargets, (VoidInstanceHook)OnPrepareMetaballTargets, order));
                count++;
            }

            if (_stepAndCheckMetaballDead is not null)
            {
                created.Add(new Hook(updateMethod, (VoidInstanceHook)OnMetaballUpdate, order));
                count++;
            }

            created.Add(new Hook(renderLayer, (VoidInstanceHook)OnMetaballRenderLayerWithShader, order));
            count++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] metaballs skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnPrepareMetaballTargets(Action<object> orig, object self)
    {
        if (Main.gameMenu)
        {
            return;
        }

        IList? types = _metaballTypesList;
        if (types is null || types.Count == 0)
        {
            return;
        }

        bool swappedAny = false;
        GraphicsDevice gd = Main.graphics.GraphicsDevice;
        RenderTargetBinding[] savedTargets = gd.GetRenderTargets();
        SpriteBatch sb = Main.spriteBatch;
        Func<object, RenderTarget2D> getRt = _getManagedRtTarget!;

        try
        {
            int count = types.Count;
            for (int i = 0; i < count; i++)
            {
                object? item = types[i];
                if (item is null || !_getMetaballShouldRender!(item))
                {
                    continue;
                }

                if (!Main.gamePaused)
                {
                    _metaballUpdate!(item);
                }

                IList? layers = _getMetaballLayerTargets!(item);
                if (layers is null || layers.Count == 0)
                {
                    continue;
                }

                int layerCount = layers.Count;
                for (int l = 0; l < layerCount; l++)
                {
                    object? layerRt = layers[l];
                    if (layerRt is null) continue;
                    RenderTarget2D target = getRt(layerRt);
                    if (target is null || target.IsDisposed || target.IsContentLost) continue;
                    swappedAny = true;
                    gd.SetRenderTarget(target);
                    gd.Clear(Color.Transparent);

                    if (!_metaballCustomBegin!(item, sb))
                    {
                        sb.Begin(
                            SpriteSortMode.Deferred,
                            BlendState.AlphaBlend,
                            Main.DefaultSamplerState,
                            DepthStencilState.Default,
                            RasterizerState.CullNone,
                            null,
                            Matrix.Identity);
                    }

                    try
                    {
                        _metaballDrawInstances!(item);
                    }
                    finally
                    {
                        sb.End();
                    }
                }
            }
        }
        finally
        {
            if (swappedAny) gd.SetRenderTargets(savedTargets);
        }
    }

    private static void OnMetaballUpdate(Action<object> orig, object self)
    {
        IList? particles = _getMetaballParticles!(self);
        if (particles is null || particles.Count == 0)
        {
            return;
        }

        UpdateMetaballs(self, particles, _stepAndCheckMetaballDead!);
    }

    internal static void UpdateMetaballs(object owner, IList particles, Func<object, object, bool> stepAndKill)
    {
        int count = particles.Count;
        // The prefix must remain intact while callbacks run. Newly appended
        // particles survive untouched and start updating on the next tick.
        object[] snapshot = System.Buffers.ArrayPool<object>.Shared.Rent(count);
        bool[]? rented = null;
        try
        {
            particles.CopyTo(snapshot, 0);
            Span<bool> dead = count <= 1024 ? stackalloc bool[count] : rented = System.Buffers.ArrayPool<bool>.Shared.Rent(count);
            for (int i = 0; i < count; i++)
                dead[i] = snapshot[i] is null || stepAndKill(owner, snapshot[i]);

            if (particles.Count < count) return;
            for (int i = 0; i < count; i++)
                if (!ReferenceEquals(particles[i], snapshot[i])) return;

            int write = 0;
            for (int i = 0; i < particles.Count; i++)
            {
                if (i < count && dead[i]) continue;
                if (write != i) particles[write] = particles[i];
                write++;
            }
            while (particles.Count > write) particles.RemoveAt(particles.Count - 1);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<bool>.Shared.Return(rented);
            Array.Clear(snapshot, 0, count);
            System.Buffers.ArrayPool<object>.Shared.Return(snapshot);
        }
    }

    private static bool CanMetaballUseTightBbox(object metaball)
    {
        Type t = metaball.GetType();
        if (MetaballCanUseTightBbox.TryGetValue(t, out bool cached))
        {
            return cached;
        }

        MethodInfo? drawInst = t.GetMethod("DrawInstances", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? extraDraw = t.GetMethod("ExtraDrawing", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? customBegin = t.GetMethod("PerformCustomSpritebatchBegin", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
        bool ok = drawInst == _baseMetaballDrawInstances &&
                  extraDraw == _baseMetaballExtraDrawing &&
                  customBegin == _baseMetaballCustomBegin;
        MetaballCanUseTightBbox[t] = ok;
        return ok;
    }

    private static void OnMetaballRenderLayerWithShader(Action<object> orig, object self)
    {
        IList? layers = _getMetaballLayerTargets!(self);
        if (layers is null || layers.Count == 0)
        {
            return;
        }

        if (!CanMetaballUseTightBbox(self))
        {
            orig(self);
            return;
        }

        IList? particles = _getMetaballParticles!(self);
        if (particles is null || particles.Count == 0)
        {
            return;
        }

        Vector2 screenPos = Main.screenPosition;
        Vector2 frameDelta = Main.screenLastPosition - screenPos;
        float padX = MathF.Abs(frameDelta.X) + 32f;
        float padY = MathF.Abs(frameDelta.Y) + 32f;

        float minX = float.MaxValue;
        float minY = float.MaxValue;
        float maxX = float.MinValue;
        float maxY = float.MinValue;
        int pCount = particles.Count;
        for (int i = 0; i < pCount; i++)
        {
            object p = particles[i]!;
            Vector2 c = _getMetaballInstCenter!(p) - screenPos;
            float half = MathF.Abs(_getMetaballInstSize!(p)) * 0.5f;
            float x0 = c.X - half - padX;
            float y0 = c.Y - half - padY;
            float x1 = c.X + half + padX;
            float y1 = c.Y + half + padY;
            if (x0 < minX) minX = x0;
            if (y0 < minY) minY = y0;
            if (x1 > maxX) maxX = x1;
            if (y1 > maxY) maxY = y1;
        }

        SpriteBatch sb = Main.spriteBatch;
        Func<object, RenderTarget2D> getRt = _getManagedRtTarget!;
        int layerCount = layers.Count;
        for (int i = 0; i < layerCount; i++)
        {
            RenderTarget2D rt = getRt(layers[i]!);
            int w = rt.Width;
            int h = rt.Height;
            if (w != Main.screenWidth || h != Main.screenHeight)
            {
                _metaballPrepareShaderForTarget!(self, i);
                sb.Draw(rt, frameDelta, Color.White);
                continue;
            }

            int ix0 = Math.Clamp((int)MathF.Floor(minX), 0, w);
            int iy0 = Math.Clamp((int)MathF.Floor(minY), 0, h);
            int ix1 = Math.Clamp((int)MathF.Ceiling(maxX), 0, w);
            int iy1 = Math.Clamp((int)MathF.Ceiling(maxY), 0, h);
            int bw = ix1 - ix0;
            int bh = iy1 - iy0;
            if (bw <= 0 || bh <= 0)
            {
                continue;
            }

            _metaballPrepareShaderForTarget!(self, i);
            if ((long)bw * bh < (long)w * h * 85L / 100L)
            {
                Rectangle src = new Rectangle(ix0, iy0, bw, bh);
                sb.Draw(rt, new Vector2(ix0 + frameDelta.X, iy0 + frameDelta.Y), src, Color.White);
            }
            else
            {
                sb.Draw(rt, frameDelta, Color.White);
            }
        }
    }

    // =========================================================================
    // 8. ScreenShakeSystem.ShakeInfo.None singleton + zero-alloc ModifyScreenPosition
    // =========================================================================

    private static bool TryInstallScreenShakeFix(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("Luminance.Core.Graphics.ScreenShakeSystem");
            Type? infoType = sysType?.GetNestedType("ShakeInfo", AnyFlags);
            if (sysType is null || infoType is null)
            {
                return false;
            }

            MethodInfo? noneGetter = infoType.GetProperty("None", AnyFlags)?.GetGetMethod(true);
            MethodInfo? intensityGetter = sysType.GetProperty("OverallShakeIntensity", AnyFlags)?.GetGetMethod(true);
            MethodInfo? modifyScreen = sysType.GetMethod("ModifyScreenPosition", AnyFlags, null, Type.EmptyTypes, null);
            FieldInfo? fShakes = sysType.GetField("shakes", AnyFlags);
            FieldInfo? fRumble = sysType.GetField("universalRumble", AnyFlags);
            FieldInfo? fStrength = infoType.GetField("ShakeStrength", AnyFlags);
            FieldInfo? fDissip = infoType.GetField("ShakeStrengthDissipationIncrement", AnyFlags);
            MethodInfo? applyMethod = infoType.GetMethod("Apply", AnyFlags, null, Type.EmptyTypes, null);

            if (noneGetter is null || intensityGetter is null || modifyScreen is null ||
                fShakes is null || fRumble is null || fStrength is null || fDissip is null || applyMethod is null)
            {
                return false;
            }

            _shakesList = fShakes.GetValue(null) as IList;
            if (_shakesList is null)
            {
                return false;
            }

            _cachedShakeNone = Activator.CreateInstance(infoType);
            if (_cachedShakeNone is null)
            {
                return false;
            }

            _universalRumbleField = fRumble;
            _getShakeStrength = EmitInstanceFieldGetter<float>(infoType, fStrength);
            _setShakeStrength = EmitInstanceFieldSetter<float>(infoType, fStrength);
            _getShakeDissipation = EmitInstanceFieldGetter<float>(infoType, fDissip);
            _applyShake = EmitInstanceVoidCall(infoType, applyMethod);

            // Point idle universalRumble at our cached None singleton so `!= None` stops firing every frame.
            object? currentRumble = fRumble.GetValue(null);
            if (currentRumble is null || _getShakeStrength(currentRumble) <= 0f)
            {
                fRumble.SetValue(null, _cachedShakeNone);
            }

            created.Add(new Hook(noneGetter, (GetShakeNoneHook)OnGetShakeNone, order));
            created.Add(new Hook(intensityGetter, (GetShakeIntensityHook)OnGetOverallShakeIntensity, order));
            created.Add(new Hook(modifyScreen, (VoidInstanceHook)OnModifyScreenPosition, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] shake skipped: {ex.Message}");
            return false;
        }
    }

    private static object OnGetShakeNone(Func<object> orig) => _cachedShakeNone!;

    private static float OnGetOverallShakeIntensity(Func<float> orig)
    {
        IList? list = _shakesList;
        if (list is null || list.Count == 0)
        {
            return 0f;
        }

        float sum = 0f;
        Func<object, float> getStr = _getShakeStrength!;
        for (int i = 0; i < list.Count; i++)
        {
            sum += getStr(list[i]!);
        }

        return sum;
    }

    private static void OnModifyScreenPosition(Action<object> orig, object self)
    {
        IList? shakes = _shakesList;
        object? rumble = _universalRumbleField?.GetValue(null);
        int shakeCount = shakes?.Count ?? 0;
        bool hasRumble = rumble is not null && !ReferenceEquals(rumble, _cachedShakeNone) && _getShakeStrength!(rumble) > 0f;
        if (shakeCount == 0 && !hasRumble)
        {
            return;
        }

        Func<object, float> getStr = _getShakeStrength!;
        Action<object, float> setStr = _setShakeStrength!;
        Func<object, float> getDiss = _getShakeDissipation!;
        Action<object> apply = _applyShake!;

        float totalIntensity = 0f;
        if (shakes is not null && shakeCount > 0)
        {
            int write = 0;
            for (int i = 0; i < shakeCount; i++)
            {
                object s = shakes[i]!;
                if (getStr(s) > 0f)
                {
                    if (write != i) shakes[write] = s;
                    write++;
                }
            }

            for (int i = shakeCount - 1; i >= write; i--)
            {
                shakes.RemoveAt(i);
            }

            for (int i = 0; i < write; i++)
            {
                object s = shakes[i]!;
                apply(s);
                float next = MathHelper.Clamp(getStr(s) - getDiss(s), 0f, 50f);
                setStr(s, next);
                totalIntensity += next;
            }
        }

        if (hasRumble && totalIntensity < getStr(rumble!))
        {
            apply(rumble!);
            shakes?.Clear();
            float next = MathHelper.Clamp(getStr(rumble!) - getDiss(rumble!), 0f, 50f);
            setStr(rumble!, next);
            if (next <= 0f)
            {
                _universalRumbleField!.SetValue(null, _cachedShakeNone);
            }
        }
    }

    // =========================================================================
    // 9. InternalBalancingManager.ApplyFromProjectile empty-rules fast exit
    // =========================================================================

    private static bool TryInstallBalancingFastExit(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? bmType = asm.GetType("Luminance.Core.Balancing.InternalBalancingManager");
            if (bmType is null)
            {
                return false;
            }

            MethodInfo? applyFromProj = bmType.GetMethod(
                "ApplyFromProjectile",
                AnyFlags,
                null,
                new[] { typeof(NPC), typeof(NPC.HitModifiers).MakeByRefType(), typeof(Projectile) },
                null);
            MethodInfo? populate = bmType.GetMethod("PopulateArrayIfRequired", AnyFlags, null, new[] { typeof(int) }, null);
            FieldInfo? tableField = bmType.GetField("npcHitRulesTable", AnyFlags);
            if (applyFromProj is null || populate is null || tableField is null)
            {
                return false;
            }

            _getNpcHitRulesTable = EmitStaticFieldGetter<Array?>(tableField);
            _populateNpcHitRules = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), populate);
            created.Add(new Hook(applyFromProj, (ApplyFromProjHook)OnApplyFromProjectile, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] balance skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnApplyFromProjectile(ApplyFromProjOrig orig, NPC npc, ref NPC.HitModifiers modifiers, Projectile proj)
    {
        Array? table = _getNpcHitRulesTable?.Invoke();
        if (table is not null && npc is not null && (uint)npc.type < (uint)table.Length)
        {
            object? entry = table.GetValue(npc.type);
            if (entry is null)
            {
                _populateNpcHitRules!(npc.type);
                entry = table.GetValue(npc.type);
            }

            if (entry is IList rules && rules.Count == 0)
            {
                return;
            }
        }

        orig(npc!, ref modifiers, proj);
    }

    // =========================================================================
    // 10. BlockerSystem.UpdateUI copy-paste bug fix (BlockUI -> BlockInputs)
    // =========================================================================

    private static bool TryInstallBlockerSystemFix(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? bsType = asm.GetType("Luminance.Core.Graphics.BlockerSystem");
            Type? condType = bsType?.GetNestedType("BlockCondition", AnyFlags);
            if (bsType is null || condType is null)
            {
                return false;
            }

            MethodInfo? updateUi = bsType.GetMethod("UpdateUI", AnyFlags, null, new[] { typeof(GameTime) }, null);
            FieldInfo? fConds = bsType.GetField("blockerConditions", AnyFlags);
            MethodInfo? setAnything = bsType.GetProperty("AnythingWasBlockedLastFrame", AnyFlags)?.GetSetMethod(true);
            MethodInfo? getInputs = condType.GetProperty("BlockInputs", AnyFlags)?.GetGetMethod(true);
            MethodInfo? getUi = condType.GetProperty("BlockUI", AnyFlags)?.GetGetMethod(true);
            MethodInfo? getInEffect = condType.GetProperty("BlockIsInEffect", AnyFlags)?.GetGetMethod(true);

            if (updateUi is null || fConds is null || setAnything is null ||
                getInputs is null || getUi is null || getInEffect is null)
            {
                return false;
            }

            _blockerConditions = fConds.GetValue(null) as IList;
            if (_blockerConditions is null)
            {
                return false;
            }

            _setAnythingWasBlocked = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), setAnything);
            _getBlockInputs = EmitInstanceMethodFunc<bool>(condType, getInputs);
            _getBlockUi = EmitInstanceMethodFunc<bool>(condType, getUi);
            _getBlockIsInEffect = EmitInstanceMethodFunc<Func<bool>?>(condType, getInEffect);

            created.Add(new Hook(updateUi, (UpdateUiHook)OnBlockerUpdateUi, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] blocker skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnBlockerUpdateUi(Action<object, GameTime> orig, object self, GameTime gameTime)
    {
        _setAnythingWasBlocked!(false);
        IList? conds = _blockerConditions;
        if (conds is null || conds.Count == 0)
        {
            return;
        }

        int origCount = conds.Count;
        int write = 0;
        bool anyHideUi = false;
        bool anyBlockInput = false;

        for (int i = 0; i < origCount; i++)
        {
            object c = conds[i]!;
            bool bIn = _getBlockInputs!(c);
            bool bUi = _getBlockUi!(c);
            bool active = (bIn || bUi) && (_getBlockIsInEffect!(c)?.Invoke() ?? false);
            if (active)
            {
                if (bIn)
                {
                    Main.blockInput = true;
                    anyBlockInput = true;
                }

                if (bUi)
                {
                    Main.hideUI = true;
                    anyHideUi = true;
                }

                _setAnythingWasBlocked(true);
                if (write != i) conds[write] = c;
                write++;
            }
        }

        if (write < origCount)
        {
            for (int i = origCount - 1; i >= write; i--)
            {
                conds.RemoveAt(i);
            }

            // Fixes Luminance bug where blockInput checked b.BlockUI instead of b.BlockInputs.
            Main.hideUI = anyHideUi;
            Main.blockInput = anyBlockInput;
        }
    }

    // =========================================================================
    // Compiled DynamicMethod helpers (zero per-frame reflection / boxing)
    // =========================================================================

    private static Func<object?> EmitStaticObjectGetter(FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_GetStatic_{field.Name}", typeof(object), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object?>>();
    }

    private static Func<object?> EmitStaticMethodObjectGetter(MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallStatic_{method.Name}", typeof(object), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object?>>();
    }

    private static Func<T> EmitStaticFieldGetter<T>(FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_GetStaticT_{field.Name}", typeof(T), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<T>>();
    }

    private static Action<T> EmitStaticFieldSetter<T>(FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_SetStaticT_{field.Name}", typeof(void), new[] { typeof(T) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Stsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<T>>();
    }

    private static Func<object, T> EmitInstanceFieldGetter<T>(Type owner, FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_GetFld_{owner.Name}_{field.Name}", typeof(T), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, T>>();
    }

    private static Action<object, T> EmitInstanceFieldSetter<T>(Type owner, FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_SetFld_{owner.Name}_{field.Name}", typeof(void), new[] { typeof(object), typeof(T) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Stfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, T>>();
    }

    private static Func<object, T> EmitInstanceMethodFunc<T>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallF_{owner.Name}_{method.Name}", typeof(T), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, T>>();
    }

    private static Func<object, TArg, TRes> EmitInstanceMethodFunc1<TArg, TRes>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallF1_{owner.Name}_{method.Name}", typeof(TRes), new[] { typeof(object), typeof(TArg) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, TArg, TRes>>();
    }

    private static Action<object> EmitInstanceVoidCall(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallV_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object>>();
    }

    private static Action<object, T> EmitInstanceAction<T>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallA1_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object), typeof(T) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, T>>();
    }

    private static Action<object, T1, T2> EmitInstanceAction2<T1, T2>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallA2_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object), typeof(T1), typeof(T2) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, T1, T2>>();
    }

    private static Func<object, int> EmitInterfaceIntGetter(Type iface, MethodInfo getter)
    {
        var dm = new DynamicMethod($"Lum_IfaceInt_{getter.Name}", typeof(int), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, iface);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, int>>();
    }

    private static Action<object, SpriteBatch> EmitInterfaceSpriteBatchCall(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_SbCall_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object), typeof(SpriteBatch) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, SpriteBatch>>();
    }

    private static Action<object, object> EmitInterfaceObjectArgCall(Type iface, MethodInfo method, Type argType)
    {
        var dm = new DynamicMethod($"Lum_ObjArg_{method.Name}", typeof(void), new[] { typeof(object), typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, iface);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Castclass, argType);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, object>>();
    }

    private static Action<Delegate> EmitVoidDelegateInvoker(Type delType)
    {
        MethodInfo invoke = delType.GetMethod("Invoke")!;
        var dm = new DynamicMethod("Lum_InvokeVoidDelegate", typeof(void), new[] { typeof(Delegate) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, delType);
        il.Emit(EmitOpCodes.Callvirt, invoke);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<Delegate>>();
    }

    private static Func<Delegate, float, Vector2> EmitFloatToVector2DelegateInvoker(Type delType)
    {
        MethodInfo invoke = delType.GetMethod("Invoke")!;
        var dm = new DynamicMethod("Lum_InvokeOffsetFunc", typeof(Vector2), new[] { typeof(Delegate), typeof(float) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, delType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Callvirt, invoke);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<Delegate, float, Vector2>>();
    }

    private static SetDynamicVbDataDelegate? EmitSetDynamicVbData(Type vertexType)
    {
        MethodInfo? genericSetData = null;
        foreach (MethodInfo m in typeof(DynamicVertexBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name != "SetData" || !m.IsGenericMethodDefinition) continue;
            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length == 6 &&
                ps[0].ParameterType == typeof(int) &&
                ps[1].ParameterType.IsArray &&
                ps[2].ParameterType == typeof(int) &&
                ps[3].ParameterType == typeof(int) &&
                ps[4].ParameterType == typeof(int) &&
                ps[5].ParameterType == typeof(SetDataOptions))
            {
                genericSetData = m;
                break;
            }
        }

        if (genericSetData is null)
        {
            return null;
        }

        MethodInfo closed = genericSetData.MakeGenericMethod(vertexType);
        Type arrayType = vertexType.MakeArrayType();
        var dm = new DynamicMethod(
            "Lum_SetDynamicVbData",
            typeof(void),
            new[] { typeof(DynamicVertexBuffer), typeof(int), typeof(Array), typeof(int), typeof(int), typeof(int), typeof(SetDataOptions) },
            typeof(LuminancePerfPatch),
            true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Castclass, arrayType);
        il.Emit(EmitOpCodes.Ldarg_3);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)4);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)5);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)6);
        il.Emit(EmitOpCodes.Callvirt, closed);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<SetDynamicVbDataDelegate>();
    }

    private static Func<object, bool>? EmitStepAndCheckParticleDead(Type partType)
    {
        MethodInfo? update = partType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
        FieldInfo? fPos = partType.GetField("Position", AnyFlags);
        FieldInfo? fVel = partType.GetField("Velocity", AnyFlags);
        FieldInfo? fTime = partType.GetField("Time", AnyFlags);
        FieldInfo? fLife = partType.GetField("Lifetime", AnyFlags);
        MethodInfo? vecAdd = typeof(Vector2).GetMethod("op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
        if (update is null || fPos is null || fVel is null || fTime is null || fLife is null || vecAdd is null)
        {
            return null;
        }

        var dm = new DynamicMethod("Lum_StepParticle", typeof(bool), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder pLocal = il.DeclareLocal(partType);
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, partType);
        il.Emit(EmitOpCodes.Stloc, pLocal);

        // p.Update();
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Callvirt, update);

        // p.Position = p.Position + p.Velocity;
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fPos);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fVel);
        il.Emit(EmitOpCodes.Call, vecAdd);
        il.Emit(EmitOpCodes.Stfld, fPos);

        // p.Time = p.Time + 1; return p.Time >= p.Lifetime;
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fTime);
        il.Emit(EmitOpCodes.Ldc_I4_1);
        il.Emit(EmitOpCodes.Add);
        il.Emit(EmitOpCodes.Stfld, fTime);

        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fTime);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fLife);
        il.Emit(EmitOpCodes.Clt);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ceq);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, bool>>();
    }

    private static Func<object, bool>? EmitIsParticleDead(Type partType)
    {
        FieldInfo? fTime = partType.GetField("Time", AnyFlags);
        FieldInfo? fLife = partType.GetField("Lifetime", AnyFlags);
        if (fTime is null || fLife is null) return null;

        var dm = new DynamicMethod("Lum_IsParticleDead", typeof(bool), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder pLocal = il.DeclareLocal(partType);
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, partType);
        il.Emit(EmitOpCodes.Stloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fTime);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fLife);
        il.Emit(EmitOpCodes.Clt);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ceq);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, bool>>();
    }

    private static Func<int>? EmitGetMaxParticlesConfig(Type cfgType, MethodInfo maxGetter)
    {
        MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), Type.EmptyTypes)?.MakeGenericMethod(cfgType);
        if (getInst is null) return null;

        var dm = new DynamicMethod("Lum_GetMaxParticles", typeof(int), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Call, getInst);
        il.Emit(maxGetter.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, maxGetter);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<int>>();
    }

    private static Func<object, object, bool>? EmitStepAndCheckMetaballDead(Type mtType, Type miType)
    {
        MethodInfo? updateP = mtType.GetMethod("UpdateParticle", AnyFlags, null, new[] { miType }, null);
        MethodInfo? shouldKill = mtType.GetMethod("ShouldKillParticle", AnyFlags, null, new[] { miType }, null);
        FieldInfo? fCenter = miType.GetField("Center", AnyFlags);
        FieldInfo? fVel = miType.GetField("Velocity", AnyFlags);
        MethodInfo? vecAdd = typeof(Vector2).GetMethod("op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
        if (updateP is null || shouldKill is null || fCenter is null || fVel is null || vecAdd is null)
        {
            return null;
        }

        var dm = new DynamicMethod("Lum_StepMetaball", typeof(bool), new[] { typeof(object), typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder mLocal = il.DeclareLocal(mtType);
        LocalBuilder pLocal = il.DeclareLocal(miType);

        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, mtType);
        il.Emit(EmitOpCodes.Stloc, mLocal);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Castclass, miType);
        il.Emit(EmitOpCodes.Stloc, pLocal);

        // owner.UpdateParticle(p);
        il.Emit(EmitOpCodes.Ldloc, mLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Callvirt, updateP);

        // p.Center = p.Center + p.Velocity;
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fCenter);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fVel);
        il.Emit(EmitOpCodes.Call, vecAdd);
        il.Emit(EmitOpCodes.Stfld, fCenter);

        // return owner.ShouldKillParticle(p);
        il.Emit(EmitOpCodes.Ldloc, mLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Callvirt, shouldKill);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, object, bool>>();
    }

    private static void ResetState()
    {
        for (int i = 0; i < 4; i++)
        {
            PixelLayerLists[i].Clear();
            PixelLayerHasContent[i] = false;
            PixelLayerKeys[i] = null;
        }

        _pixelRendererInterface = null;
        _getPixelLayer = null;
        _renderPixelatedPrimitives = null;
        _getPixelTargetBeforeNpcs = null;
        _getPixelTargetAfterNpcs = null;
        _getPixelTargetBeforeProjs = null;
        _getPixelTargetAfterProjs = null;
        _setPixelCurrentlyRendering = null;
        _pixelationHookActive = false;
        _pixelCustomActions = null;

        _getRtIsUninitialized = null;
        _setRtIsDisposed = null;
        _getRtShouldReset = null;
        _getRtWaitingForFirstInit = null;
        _getRtSubjectToGc = null;
        _getRtTimeSinceLastUsage = null;
        _setRtTimeSinceLastUsage = null;
        _recreateRt = null;
        _getManagedRtTarget = null;
        _managedTargetsList = null;
        _rtUpdateEventField = null;
        _invokeRtUpdateEvent = null;

        _getPrimVb = null;
        _getPrimIb = null;
        _getPrimMainVerts = null;
        _getPrimMainIndices = null;
        _getPrimQuadIndices = null;
        _getPrimMainPositions = null;
        _setPrimPositionsIndex = null;
        _getPrimSettingsSmoothen = null;
        _getPrimSettingsOffsetFunc = null;
        _invokeOffsetFunc = null;
        _setDynamicVbData = null;
        _lastPrimVb = null;
        _lastPrimIb = null;
        _primVertCursor = 0;
        _primIdxCursor = 0;

        _activeParticles = null;
        _drawCollectionsByBlend = null;
        _manualDrawCollections = null;
        _manualRenderers = null;
        _stepAndCheckParticleDead = null;
        _isParticleDead = null;
        _getParticleManuallyDrawn = null;
        _drawParticle = null;
        _manualRendererRemove = null;
        _manualRendererRender = null;
        ParticleBuffers.Clear();
        ParticleDrawSnapshot.Clear();
        ManualRendererSnapshot.Clear();
        _particleKill = null;
        _getMaxParticlesConfig = null;
        _particleEvictHint = 0;

        _getManagedShaderRef = null;
        _getManagedShaderParamCache = null;
        _getManagedShaderDisposed = null;
        _getScreenFilterRef = null;
        _getScreenFilterParamCache = null;
        _getScreenFilterOpacity = null;
        _getScreenFilterFocusPos = null;
        _getScreenFilterDeferredTex = null;
        _getDeferredTexTexture = null;
        _getDeferredTexIndex = null;
        _getDeferredTexSampler = null;
        _screenFilterApply = null;
        _getFiltersDict = null;
        _getShaderMainTarget = null;
        _getShaderAuxTarget = null;
        ActiveFiltersScratch.Clear();

        _metaballTypesList = null;
        _getMetaballShouldRender = null;
        _getMetaballDrawnManually = null;
        _getMetaballLayerTargets = null;
        _getMetaballParticles = null;
        _getMetaballInstCenter = null;
        _getMetaballInstSize = null;
        _stepAndCheckMetaballDead = null;
        _metaballUpdate = null;
        _metaballCustomBegin = null;
        _metaballDrawInstances = null;
        _metaballRenderLayerWithShader = null;
        _metaballPrepareShaderForTarget = null;
        _baseMetaballDrawInstances = null;
        _baseMetaballExtraDrawing = null;
        _baseMetaballCustomBegin = null;
        MetaballCanUseTightBbox.Clear();

        _cachedShakeNone = null;
        _shakesList = null;
        _universalRumbleField = null;
        _getShakeStrength = null;
        _setShakeStrength = null;
        _getShakeDissipation = null;
        _applyShake = null;

        _getNpcHitRulesTable = null;
        _populateNpcHitRules = null;

        _blockerConditions = null;
        _setAnythingWasBlocked = null;
        _getBlockInputs = null;
        _getBlockUi = null;
        _getBlockIsInEffect = null;

        _getScreenModifiersList = null;
        _getCutsceneAnyActive = null;
        _screenModifierInspectorReady = false;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
