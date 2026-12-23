using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Compatibility;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Patches.Ui;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Shaders;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Time-sliced, one-time GPU shader/pipeline warmup pass triggered on the title menu after
/// <c>ModContent.Load</c>. Draws a single offscreen triangle per loaded vanilla/mod
/// <see cref="EffectPass"/> into a tiny 4x4 render target so OpenGL/ANGLE/Vulkan/DXVK driver
/// caches are populated before entering a world — eliminating cold-shader frame spikes without
/// risking an ANR. Keyed by a SHA-256 stamp of launcher/renderer/driver/mod list so subsequent
/// launches skip immediately.
/// </summary>
internal static class ShaderWarmupPatch
{
    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);

    private const int OrbitFrameBudgetMs = 45;
    private const int BackgroundFrameBudgetMs = 12;
    private const long OrbitEmitIntervalMs = 80;
    private const long DeviceUnavailableTimeoutMs = 5000;
    private const int ShaderStageIndex = 5;
    private const int ShaderStageCount = 6;
    private const int MaxTotalElapsedMs = 20000;
    private const int MaxEffectsToWarm = 768;
    private const int MaxPassesToWarm = 3000;
    private const int MaxLazyShaderLoads = 384;
    private const int MaxJitPrePromoteMethods = 800;
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [Flags]
    private enum WarmupFlags
    {
        Standard = 0,
        ScreenFilter = 1,
        PrimitiveTrail = 2,
    }

    private readonly record struct WarmupItem(Effect Effect, WarmupFlags Flags, string ModId, string ModName, string ShaderName);
    private readonly record struct LazyShaderRequest(AssetRepository Repo, Asset<Effect> Asset, WarmupFlags Flags, string ModId, string ModName, string ShaderName);

    private static readonly VertexPositionColorTexture[] WarmupTriangle =
    {
        new(new Vector3(-1f, -1f, 0f), Color.White, Vector2.Zero),
        new(new Vector3(1f, -1f, 0f), Color.White, Vector2.UnitX),
        new(new Vector3(-1f, 1f, 0f), Color.White, Vector2.UnitY),
    };

    private static readonly VertexPositionColor[] WarmupColorTriangle =
    {
        new(new Vector3(-1f, -1f, 0f), Color.White),
        new(new Vector3(1f, -1f, 0f), Color.White),
        new(new Vector3(-1f, 1f, 0f), Color.White),
    };

    private static readonly Queue<WarmupItem> PendingEffects = new();
    private static readonly Queue<LazyShaderRequest> PendingLazyLoads = new();
    private static readonly HashSet<Effect> SeenEffects = new(ReferenceEqualityComparer.Instance);
    internal const int PixelSlots = 16;
    internal const int VertexSlots = 4;
    private static readonly bool HasTextureCollectionArrayField =
        typeof(TextureCollection).GetField("textures", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType == typeof(Texture[]);
    private static readonly bool HasSamplerCollectionArrayField =
        typeof(SamplerStateCollection).GetField("samplers", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType == typeof(SamplerState[]);
    private static readonly SamplerState?[] SavedSamplers = new SamplerState?[PixelSlots + VertexSlots];
    private static readonly Texture?[] SavedTextures = new Texture?[PixelSlots + VertexSlots];

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "textures")]
    private static extern ref Texture?[]? TextureCollectionArrayRef(TextureCollection collection);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "samplers")]
    private static extern ref SamplerState?[]? SamplerCollectionArrayRef(SamplerStateCollection collection);

    // Mali GLES 3.2 exposes 16 combined units, leaving VertexTextures/VertexSamplerStates with 0 slots.
    internal static int TextureSlotCount(TextureCollection? collection, int maxSlots)
    {
        if (collection is null || maxSlots <= 0 || !HasTextureCollectionArrayField) return 0;
        Texture?[]? arr = TextureCollectionArrayRef(collection);
        return arr is null ? 0 : Math.Min(arr.Length, maxSlots);
    }

    internal static int SamplerSlotCount(SamplerStateCollection? collection, int maxSlots)
    {
        if (collection is null || maxSlots <= 0 || !HasSamplerCollectionArrayField) return 0;
        SamplerState?[]? arr = SamplerCollectionArrayRef(collection);
        return arr is null ? 0 : Math.Min(arr.Length, maxSlots);
    }

    internal static int BoundSlotCount(TextureCollection? textures, SamplerStateCollection? samplers, int maxSlots) =>
        Math.Min(TextureSlotCount(textures, maxSlots), SamplerSlotCount(samplers, maxSlots));
    private static WarmupItem? _inProgressItem;
    private static int _inProgressTechIndex;
    private static int _inProgressPassIndex;
    private static bool _inProgressEffectWarmed;
    private static volatile bool _done = true;
    private static bool _collected;
    private static string? _pendingStampPath;
    private static string? _pendingStampValue;
    private const int MojoSymTypeVertexShader = 16;
    private const int MojoUsagePosition = 0;
    private const int MojoUsageTexCoord = 5;
    private const int MojoUsageColor = 10;

    internal enum VertexInputCompat
    {
        StandardWithTexCoord,
        PositionColorOnly,
        Incompatible,
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMojoEffectShaderContext
    {
        public IntPtr compileShader;
        public IntPtr shaderAddRef;
        public IntPtr deleteShader;
        public IntPtr getParseData;
        public IntPtr bindShaders;
        public IntPtr getBoundShaders;
        public IntPtr mapUniformBufferMemory;
        public IntPtr unmapUniformBufferMemory;
        public IntPtr getError;
        public IntPtr shaderContext;
        public IntPtr m;
        public IntPtr f;
        public IntPtr malloc_data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMojoEffect
    {
        public int error_count;
        public IntPtr errors;
        public int param_count;
        public IntPtr @params;
        public int technique_count;
        public IntPtr techniques;
        public int object_count;
        public IntPtr objects;
        public IntPtr current_technique;
        public int current_pass;
        public int restore_shader_state;
        public IntPtr state_changes;
        public IntPtr current_vert_raw;
        public IntPtr current_pixl_raw;
        public IntPtr current_vert;
        public IntPtr current_pixl;
        public IntPtr prev_vertex_shader;
        public IntPtr prev_pixel_shader;
        public NativeMojoEffectShaderContext ctx;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMojoEffectShader
    {
        public int type;
        public uint technique;
        public uint pass;
        public uint is_preshader;
        public uint preshader_param_count;
        public IntPtr preshader_params;
        public uint param_count;
        public IntPtr @params;
        public uint sampler_count;
        public IntPtr samplers;
        public IntPtr shader;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMojoParseData
    {
        public int error_count;
        public IntPtr errors;
        public IntPtr profile;
        public IntPtr output;
        public int output_len;
        public int instruction_count;
        public uint shader_type;
        public int major_ver;
        public int minor_ver;
        public IntPtr mainfn;
        public int uniform_count;
        public IntPtr uniforms;
        public int constant_count;
        public IntPtr constants;
        public int sampler_count;
        public IntPtr samplers;
        public int attribute_count;
        public IntPtr attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMojoAttribute
    {
        public int usage;
        public int index;
        public IntPtr name;
    }

    private static readonly FieldInfo? EffectDataField =
        typeof(Effect).GetField("effectData", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? SpriteEffectPassField =
        typeof(SpriteBatch).GetField("spriteEffectPass", BindingFlags.Instance | BindingFlags.NonPublic);

    private static RenderTarget2D? _target;
    private static Texture2D? _pixel;
    private static int _totalQueued;
    private static int _completedQueued;
    private static int _lazyLoadedCount;
    private static int _warmedEffects;
    private static int _warmedPasses;
    private static int _skippedPasses;
    private static int _warmupFrames;
    private static long _totalWarmupMs;
    private static IAndroidBridge? _bridge;
    private static volatile bool _orbitStageArmed;
    private static volatile bool _orbitStageActive;
    private static volatile bool _skipRequested;
    private static int _orbitFinishedEmitted;
    private static bool _orbitIsReload;
    private static readonly Action<bool>? SetStartupHoldDelegate = ResolveSetStartupHold();

    private static Action<bool>? ResolveSetStartupHold()
    {
        try
        {
            MethodInfo? m = typeof(FirstFrameSignal).GetMethod(
                "SetStartupHold",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(bool) },
                null);
            return m is not null ? (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), m) : null;
        }
        catch
        {
            return null;
        }
    }
    private static int _orbitHighestPercent;
    private static long _lastOrbitEmitTicks;
    private static long _deviceUnavailableSinceTicks;
    private static int _orbitSkipHandled;
    private static string _activeModId = string.Empty;
    private static string _activeModName = "Terraria";
    private static string _activeShaderName = string.Empty;
    private static string _activePhaseLabel = "Preparing Shaders";
    private static CancellationTokenSource? _skipListenerCts;
    private static CancellationTokenSource? _jitWarmupCts;

    internal static bool IsOrbitStageActive => _orbitStageActive;

    internal static bool PredictColdWarmupPending()
    {
        if (Main.dedServ || !PerfPatchManager.IsSuiteActive)
        {
            return false;
        }

        string? envToggle = Environment.GetEnvironmentVariable("TML_SHADER_WARMUP");
        if (string.Equals(envToggle, "0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(envToggle, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            return !StampMatches(ResolveStampPath(), ComputeEnvironmentStamp());
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<IDisposable> Install(PerfConfig config, IAndroidBridge? bridge = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        if (Main.dedServ)
        {
            return created;
        }

        string? envToggle = Environment.GetEnvironmentVariable("TML_SHADER_WARMUP");
        if (string.Equals(envToggle, "0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(envToggle, "false", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[MobilePerfShaderWarmup] Disabled by TML_SHADER_WARMUP.");
            return created;
        }

        string stampPath = ResolveStampPath();
        string stampValue = ComputeEnvironmentStamp();
        bool shaderCacheHit = StampMatches(stampPath, stampValue);
        StartIdleCombatJitPrePromotion();
        if (shaderCacheHit)
        {
            Console.WriteLine($"[MobilePerfShaderWarmup] Cache hit ({stampValue[..12]}); shader warmup skipped.");
            created.Add(new StateResetDisposable());
            return created;
        }

        try
        {
            _bridge = bridge;
            _pendingStampPath = stampPath;
            _pendingStampValue = stampValue;
            _collected = false;
            _done = false;

            if (bridge is not null && bridge is not NullAndroidBridge && ModLoadUiSyncPatch.IsSyncActive)
            {
                _orbitStageArmed = true;
                SetStartupHoldDelegate?.Invoke(true);
            }

            var order = new DetourConfig("app.com.tmlpocket.perf.shaderwarmup", priority: 910);
            created.Add(new StateResetDisposable());
            created.Add(new Hook(
                PerfPatchManager.Method(typeof(Main), "DoDraw", typeof(GameTime)),
                (DoDrawHook)OnMainDoDraw,
                order));
            Console.WriteLine($"[MobilePerfShaderWarmup] Scheduled one-time warmup ({stampValue[..12]}).");
        }
        catch (Exception ex)
        {
            ResetState();
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            Console.WriteLine($"[MobilePerfShaderWarmup] Skipped ({ex.Message}).");
        }

        return created;
    }

    internal static bool TryBeginOrbitStage(IAndroidBridge bridge, bool isReload)
    {
        if (_done || !_orbitStageArmed || bridge is NullAndroidBridge)
        {
            CancelOrbitStage();
            return false;
        }

        _bridge = bridge;
        _orbitIsReload = isReload;
        _orbitStageActive = true;
        _skipRequested = false;
        _lastOrbitEmitTicks = 0;
        _deviceUnavailableSinceTicks = 0;
        Interlocked.Exchange(ref _orbitSkipHandled, 0);
        Interlocked.Exchange(ref _orbitFinishedEmitted, 0);
        _orbitHighestPercent = ModLoadUiSyncPatch.ComputeWeightedPercent(ShaderStageIndex, 0f, isReload);
        _activeModId = string.Empty;
        _activeModName = "Terraria";
        _activeShaderName = string.Empty;
        _activePhaseLabel = "Preparing Shaders";

        bridge.DrainLauncherActions();
        StartSkipListener(bridge);
        EmitOrbitProgress(force: true);
        return true;
    }

    internal static void CancelOrbitStage()
    {
        StopSkipListener();
        _orbitStageArmed = false;
        _orbitStageActive = false;
        _skipRequested = false;
        SetStartupHoldDelegate?.Invoke(false);
    }

    private static void SkipOrbitStage()
    {
        if (Interlocked.Exchange(ref _orbitSkipHandled, 1) != 0)
        {
            return;
        }

        bool wasReload = _orbitIsReload;
        IAndroidBridge? bridge = _bridge;
        CancelOrbitStage();
        EmitOrbitFinished(bridge, wasReload);
        Console.WriteLine("[MobilePerfShaderWarmup] Orbit stage skipped by user; continuing silently in background.");
    }

    private static void OnMainDoDraw(DoDrawOrig orig, Main main, GameTime gameTime)
    {
        if (!_done)
        {
            StepWarmup();
        }

        orig(main, gameTime);
    }

    private static void StepWarmup()
    {
        if (_orbitStageArmed && !_orbitStageActive)
        {
            if (ModLoadUiSyncPatch.IsSyncActive)
            {
                return;
            }
            CancelOrbitStage();
        }

        if (_orbitStageActive && _skipRequested)
        {
            SkipOrbitStage();
            return;
        }

        // Never delay gameplay once the player leaves the title menu.
        if (!Main.gameMenu)
        {
            // Only write the stamp if the queue actually finished; entering a world early should resume warming next launch.
            FinishWarmup(writeStamp: !_inProgressItem.HasValue && PendingEffects.Count == 0 && PendingLazyLoads.Count == 0 && _warmedPasses > 0, reason: "entered-world");
            return;
        }

        GraphicsDevice? device = Main.graphics?.GraphicsDevice;
        if (device == null || device.IsDisposed || device.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal)
        {
            long now = Stopwatch.GetTimestamp();
            if (_deviceUnavailableSinceTicks == 0)
            {
                _deviceUnavailableSinceTicks = now;
            }
            else if ((now - _deviceUnavailableSinceTicks) * 1000L / Stopwatch.Frequency >= DeviceUnavailableTimeoutMs)
            {
                FinishWarmup(writeStamp: false, reason: "device-unavailable");
            }
            return;
        }
        _deviceUnavailableSinceTicks = 0;

        if (!_collected)
        {
            try
            {
                CollectEffects();
                _collected = true;
                _totalQueued = PendingEffects.Count + PendingLazyLoads.Count;
                _completedQueued = 0;
                if (_totalQueued == 0)
                {
                    FinishWarmup(writeStamp: true, reason: "no-effects");
                    return;
                }

                if (_orbitStageActive)
                {
                    if (PendingLazyLoads.Count > 0)
                    {
                        LazyShaderRequest first = PendingLazyLoads.Peek();
                        _activeModId = first.ModId;
                        _activeModName = first.ModName;
                        _activeShaderName = first.ShaderName;
                        _activePhaseLabel = "Loading Shaders";
                    }
                    else if (PendingEffects.Count > 0)
                    {
                        WarmupItem first = PendingEffects.Peek();
                        _activeModId = first.ModId;
                        _activeModName = first.ModName;
                        _activeShaderName = first.ShaderName;
                        _activePhaseLabel = "Compiling Shaders";
                    }
                    EmitOrbitProgress(force: true);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MobilePerfShaderWarmup] Effect collection aborted cleanly: {ex.Message}");
                FinishWarmup(writeStamp: false, reason: "collect-error");
                return;
            }
        }

        int frameBudgetMs = _orbitStageActive ? OrbitFrameBudgetMs : BackgroundFrameBudgetMs;
        var sw = Stopwatch.StartNew();
        _warmupFrames++;

        // Time-slice lazy mod Asset<Effect> loads before compiling pipelines so cold boot never hits ANR.
        while (PendingLazyLoads.Count > 0 &&
               !(_orbitStageActive && _skipRequested) &&
               sw.ElapsedMilliseconds < frameBudgetMs / 2 &&
               _totalWarmupMs + sw.ElapsedMilliseconds < MaxTotalElapsedMs)
        {
            LazyShaderRequest req = PendingLazyLoads.Dequeue();
            _activeModId = req.ModId;
            _activeModName = req.ModName;
            _activeShaderName = req.ShaderName;
            _activePhaseLabel = "Loading Shaders";
            try
            {
                Asset<Effect> loaded = req.Asset.IsLoaded
                    ? req.Asset
                    : (!string.IsNullOrEmpty(req.Asset.Name)
                        ? req.Repo.Request<Effect>(req.Asset.Name, AssetRequestMode.ImmediateLoad)
                        : req.Asset);
                if (loaded.IsLoaded && loaded.Value is Effect fx && !fx.IsDisposed && SeenEffects.Add(fx))
                {
                    PendingEffects.Enqueue(new WarmupItem(fx, req.Flags, req.ModId, req.ModName, req.ShaderName));
                    _lazyLoadedCount++;
                }
                else
                {
                    _completedQueued++;
                }
            }
            catch
            {
                _completedQueued++;
            }
        }

        // Rebinding an active DiscardContents target would destroy the caller's work.
        if (device.GetRenderTargets().Length != 0) return;
        Rectangle prevScissor = device.ScissorRectangle;
        Viewport prevViewport = device.Viewport;
        BlendState prevBlend = device.BlendState;
        DepthStencilState prevDepth = device.DepthStencilState;
        RasterizerState prevRaster = device.RasterizerState;
        EffectPass? prevPass = GpuBandwidthFastPathPatch.LastAppliedPass;
        int pixelSlots = BoundSlotCount(device.Textures, device.SamplerStates, PixelSlots);
        int vertexSlots = BoundSlotCount(device.VertexTextures, device.VertexSamplerStates, VertexSlots);
        bool savedSlots = false;

        try
        {
            for (int i = 0; i < pixelSlots; i++)
            {
                SavedTextures[i] = device.Textures[i];
                SavedSamplers[i] = device.SamplerStates[i];
            }
            for (int i = 0; i < vertexSlots; i++)
            {
                SavedTextures[PixelSlots + i] = device.VertexTextures[i];
                SavedSamplers[PixelSlots + i] = device.VertexSamplerStates[i];
            }
            savedSlots = true;

            _target ??= new RenderTarget2D(device, 4, 4, false, SurfaceFormat.Color, DepthFormat.None);
            if (_pixel == null)
            {
                _pixel = new Texture2D(device, 1, 1, false, SurfaceFormat.Color);
                _pixel.SetData(new[] { Color.White });
            }
            EffectPass? spriteEffectPass = Main.spriteBatch is SpriteBatch sb
                ? SpriteEffectPassField?.GetValue(sb) as EffectPass
                : null;

            device.SetRenderTarget(_target);
            device.Viewport = new Viewport(0, 0, 4, 4);
            device.BlendState = BlendState.AlphaBlend;
            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;
            int bindSlots = Math.Min(4, pixelSlots);
            for (int s = 0; s < bindSlots; s++)
            {
                device.Textures[s] = _pixel;
                device.SamplerStates[s] = SamplerState.PointClamp;
            }

            bool isVulkan = IsVulkanBackend();

            while (_inProgressItem.HasValue || PendingEffects.Count > 0)
            {
                if (!HasWarmupBudgetRemaining(
                        sw.ElapsedMilliseconds,
                        frameBudgetMs,
                        _totalWarmupMs,
                        _warmedPasses,
                        _orbitStageActive,
                        _skipRequested))
                {
                    break;
                }

                WarmupItem item;
                if (_inProgressItem.HasValue)
                {
                    item = _inProgressItem.Value;
                }
                else
                {
                    item = PendingEffects.Dequeue();
                    _inProgressItem = item;
                    _inProgressTechIndex = 0;
                    _inProgressPassIndex = 0;
                    _inProgressEffectWarmed = false;
                }

                _activeModId = item.ModId;
                _activeModName = item.ModName;
                _activeShaderName = item.ShaderName;
                _activePhaseLabel = "Compiling Shaders";
                Effect effect = item.Effect;
                if (effect.IsDisposed)
                {
                    ClearInProgressItem();
                    _completedQueued++;
                    continue;
                }

                // On Vulkan (SDL_GPU), drawing a shader whose vertex inputs do not match our
                // warmup vertex declaration fails vkCreateGraphicsPipelines and calls FNA3D_LogError,
                // which aborts CoreCLR across the reverse-P/Invoke boundary (uncatchable SIGABRT).
                VertexInputCompat inputCompat = isVulkan
                    ? InspectEffectVertexInputs(effect)
                    : VertexInputCompat.StandardWithTexCoord;
                if (inputCompat == VertexInputCompat.Incompatible)
                {
                    int skipped = Math.Max(1, effect.CurrentTechnique?.Passes.Count ?? 1);
                    _skippedPasses += skipped;
                    Console.WriteLine($"[MobilePerfShaderWarmup] Skipped custom-vertex shader on Vulkan: {item.ModName}/{item.ShaderName}");
                    ClearInProgressItem();
                    _completedQueued++;
                    continue;
                }

                bool budgetExceeded = false;
                EffectTechniqueCollection? techniques = effect.Techniques;
                if (techniques is not null && techniques.Count > 0)
                {
                    while (_inProgressTechIndex < techniques.Count && _warmedPasses < MaxPassesToWarm)
                    {
                        bool techFinished = WarmTechnique(
                            device,
                            effect,
                            techniques[_inProgressTechIndex],
                            spriteEffectPass,
                            item.Flags,
                            isVulkan,
                            inputCompat,
                            sw,
                            frameBudgetMs,
                            ref _inProgressPassIndex,
                            ref _inProgressEffectWarmed);
                        if (!techFinished)
                        {
                            budgetExceeded = true;
                            break;
                        }

                        _inProgressTechIndex++;
                        _inProgressPassIndex = 0;
                    }
                }
                else if (effect.CurrentTechnique is EffectTechnique currentTech)
                {
                    bool techFinished = WarmTechnique(
                        device,
                        effect,
                        currentTech,
                        spriteEffectPass,
                        item.Flags,
                        isVulkan,
                        inputCompat,
                        sw,
                        frameBudgetMs,
                        ref _inProgressPassIndex,
                        ref _inProgressEffectWarmed);
                    if (!techFinished)
                    {
                        budgetExceeded = true;
                    }
                }

                if (budgetExceeded)
                {
                    break;
                }

                if (_inProgressEffectWarmed)
                {
                    _warmedEffects++;
                }

                ClearInProgressItem();
                _completedQueued++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfShaderWarmup] Aborted cleanly: {ex.Message}");
            FinishWarmup(writeStamp: false, reason: "error");
            return;
        }
        finally
        {
            try
            {
                device.SetRenderTarget(null);
                device.Viewport = prevViewport;
                device.ScissorRectangle = prevScissor;
                try
                {
                    if (Main.spriteBatch is SpriteBatch restoreSb &&
                        SpriteEffectPassField?.GetValue(restoreSb) is EffectPass restoreSpritePass)
                        restoreSpritePass.Apply();
                    prevPass?.Apply();
                }
                finally
                {
                    // Applying an effect can itself replace textures and render states.
                    device.BlendState = prevBlend;
                    device.DepthStencilState = prevDepth;
                    device.RasterizerState = prevRaster;
                    if (savedSlots)
                    {
                        for (int i = 0; i < pixelSlots; i++)
                        {
                            device.Textures[i] = SavedTextures[i];
                            device.SamplerStates[i] = SavedSamplers[i];
                        }
                        for (int i = 0; i < vertexSlots; i++)
                        {
                            device.VertexTextures[i] = SavedTextures[PixelSlots + i];
                            device.VertexSamplerStates[i] = SavedSamplers[PixelSlots + i];
                        }
                    }
                }
            }
            catch
            {
                // Device may have been lost mid-frame; ignore restore failure.
            }
            finally
            {
                Array.Clear(SavedTextures);
                Array.Clear(SavedSamplers);
            }
        }

        _totalWarmupMs += sw.ElapsedMilliseconds;

        if (_orbitStageActive && _skipRequested)
        {
            SkipOrbitStage();
            return;
        }

        bool queueDrained = !_inProgressItem.HasValue && PendingEffects.Count == 0 && PendingLazyLoads.Count == 0;
        if (queueDrained ||
            _warmedPasses >= MaxPassesToWarm ||
            _totalWarmupMs >= MaxTotalElapsedMs)
        {
            FinishWarmup(writeStamp: true, reason: queueDrained ? "complete" : "budget-cap");
            return;
        }

        if (_orbitStageActive)
        {
            EmitOrbitProgress(force: false);
        }
    }

    internal static bool HasWarmupBudgetRemaining(
        long frameElapsedMs,
        int frameBudgetMs,
        long totalWarmupMs,
        int warmedPasses,
        bool orbitStageActive,
        bool skipRequested)
    {
        if (orbitStageActive && skipRequested)
        {
            return false;
        }

        return frameElapsedMs < frameBudgetMs &&
               warmedPasses < MaxPassesToWarm &&
               totalWarmupMs + frameElapsedMs < MaxTotalElapsedMs;
    }

    private static void ClearInProgressItem()
    {
        _inProgressItem = null;
        _inProgressTechIndex = 0;
        _inProgressPassIndex = 0;
        _inProgressEffectWarmed = false;
    }

    private static VertexInputCompat InspectEffectVertexInputs(Effect effect)
    {
        try
        {
            IntPtr effectData = EffectDataField?.GetValue(effect) is IntPtr ptr ? ptr : IntPtr.Zero;
            return InspectMojoEffectPointer(effectData);
        }
        catch
        {
            return VertexInputCompat.Incompatible;
        }
    }

    internal static unsafe VertexInputCompat InspectMojoEffectPointer(IntPtr effectData)
    {
        if (effectData == IntPtr.Zero)
        {
            return VertexInputCompat.Incompatible;
        }

        NativeMojoEffect* fx = (NativeMojoEffect*)effectData;
        if (fx->object_count <= 0 || fx->objects == IntPtr.Zero)
        {
            return VertexInputCompat.StandardWithTexCoord;
        }

        int count = fx->object_count;
        if (count > 4096)
        {
            return VertexInputCompat.Incompatible;
        }

        NativeMojoEffectShader* objs = (NativeMojoEffectShader*)fx->objects;
        bool hasCustomVs = false;
        bool needsTexCoord0 = false;

        for (int i = 0; i < count; i++)
        {
            if (objs[i].type != MojoSymTypeVertexShader ||
                objs[i].is_preshader != 0 ||
                objs[i].shader == IntPtr.Zero)
            {
                continue;
            }

            hasCustomVs = true;
            if (fx->ctx.getParseData == IntPtr.Zero)
            {
                return VertexInputCompat.Incompatible;
            }

            var getParseData = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)fx->ctx.getParseData;
            NativeMojoParseData* pd = (NativeMojoParseData*)getParseData(objs[i].shader);
            if (pd == null || pd->attribute_count < 0 || pd->attribute_count > 32)
            {
                return VertexInputCompat.Incompatible;
            }

            if (pd->attribute_count > 0 && pd->attributes == IntPtr.Zero)
            {
                return VertexInputCompat.Incompatible;
            }

            NativeMojoAttribute* attrs = (NativeMojoAttribute*)pd->attributes;
            for (int a = 0; a < pd->attribute_count; a++)
            {
                int usage = attrs[a].usage;
                int index = attrs[a].index;
                if (usage == MojoUsagePosition && index == 0)
                {
                    continue;
                }
                if (usage == MojoUsageColor && index == 0)
                {
                    continue;
                }
                if (usage == MojoUsageTexCoord && index == 0)
                {
                    needsTexCoord0 = true;
                    continue;
                }

                // Custom attribute (e.g. NORMAL0..5, COLOR1, TEXCOORD1+, instancing streams).
                return VertexInputCompat.Incompatible;
            }
        }

        return hasCustomVs && !needsTexCoord0
            ? VertexInputCompat.PositionColorOnly
            : VertexInputCompat.StandardWithTexCoord;
    }

    private static bool WarmTechnique(
        GraphicsDevice device,
        Effect effect,
        EffectTechnique? technique,
        EffectPass? spriteEffectPass,
        WarmupFlags flags,
        bool isVulkan,
        VertexInputCompat inputCompat,
        Stopwatch sw,
        int frameBudgetMs,
        ref int passIndex,
        ref bool anyWarmed)
    {
        if (technique == null)
        {
            return true;
        }

        EffectPassCollection passes = technique.Passes;
        int passCount = passes.Count;
        if (passIndex >= passCount)
        {
            return true;
        }

        if (!HasWarmupBudgetRemaining(
                sw.ElapsedMilliseconds,
                frameBudgetMs,
                _totalWarmupMs,
                _warmedPasses,
                _orbitStageActive,
                _skipRequested))
        {
            return false;
        }

        EffectTechnique? prevTechnique = effect.CurrentTechnique;
        bool switchedTechnique = !ReferenceEquals(prevTechnique, technique);
        if (switchedTechnique)
        {
            try
            {
                effect.CurrentTechnique = technique;
            }
            catch
            {
                _skippedPasses += Math.Max(1, passCount - passIndex);
                passIndex = passCount;
                return true;
            }
        }

        try
        {
            while (passIndex < passCount)
            {
                if (!HasWarmupBudgetRemaining(
                        sw.ElapsedMilliseconds,
                        frameBudgetMs,
                        _totalWarmupMs,
                        _warmedPasses,
                        _orbitStageActive,
                        _skipRequested))
                {
                    return false;
                }

                EffectPass pass = passes[passIndex];
                passIndex++;

                try
                {
                    device.BlendState = BlendState.AlphaBlend;
                    // Rebind SpriteBatch's own SpriteEffect VS before each pass so pixel-only shaders
                    // warm up against the exact VS hash used by SpriteBatch in gameplay (never a stale custom VS).
                    spriteEffectPass?.Apply();
                    pass.Apply();
                    device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);

                    if (isVulkan &&
                        HasWarmupBudgetRemaining(
                            sw.ElapsedMilliseconds,
                            frameBudgetMs,
                            _totalWarmupMs,
                            _warmedPasses,
                            _orbitStageActive,
                            _skipRequested))
                    {
                        device.BlendState = BlendState.Additive;
                        device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);

                        if ((flags & WarmupFlags.ScreenFilter) != 0 &&
                            sw.ElapsedMilliseconds < frameBudgetMs)
                        {
                            device.BlendState = BlendState.NonPremultiplied;
                            device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);
                            if (sw.ElapsedMilliseconds < frameBudgetMs)
                            {
                                device.BlendState = BlendState.Opaque;
                                device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);
                            }
                        }

                        if ((flags & WarmupFlags.PrimitiveTrail) != 0 &&
                            sw.ElapsedMilliseconds < frameBudgetMs)
                        {
                            device.BlendState = BlendState.AlphaBlend;
                            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupTriangle, 0, 1);
                            if (sw.ElapsedMilliseconds < frameBudgetMs)
                            {
                                device.BlendState = BlendState.Additive;
                                device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupTriangle, 0, 1);
                            }

                            // Only warm VertexPositionColor (no TEXCOORD0) when the shader does not
                            // require TEXCOORD0; otherwise Vulkan pipeline creation aborts CoreCLR.
                            if (inputCompat == VertexInputCompat.PositionColorOnly &&
                                sw.ElapsedMilliseconds < frameBudgetMs)
                            {
                                try
                                {
                                    device.BlendState = BlendState.AlphaBlend;
                                    device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupColorTriangle, 0, 1);
                                    if (sw.ElapsedMilliseconds < frameBudgetMs)
                                    {
                                        device.BlendState = BlendState.Additive;
                                        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupColorTriangle, 0, 1);
                                    }
                                }
                                catch
                                {
                                    // Expected when a trail shader requires texcoord attributes.
                                }
                            }
                        }
                    }

                    _warmedPasses++;
                    anyWarmed = true;
                }
                catch
                {
                    // Custom vertex declarations or mod-specific required parameters can fail safely.
                    _skippedPasses++;
                }

                if (passIndex < passCount &&
                    !HasWarmupBudgetRemaining(
                        sw.ElapsedMilliseconds,
                        frameBudgetMs,
                        _totalWarmupMs,
                        _warmedPasses,
                        _orbitStageActive,
                        _skipRequested))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            if (switchedTechnique && prevTechnique is not null)
            {
                try
                {
                    effect.CurrentTechnique = prevTechnique;
                }
                catch
                {
                    // Ignore restore failure if the effect was disposed mid-warmup.
                }
            }
        }
    }

    private static void StartSkipListener(IAndroidBridge bridge)
    {
        StopSkipListener();
        var cts = new CancellationTokenSource();
        _skipListenerCts = cts;
        CancellationToken token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    AndroidLauncherAction action = await bridge.WaitForLauncherActionAsync(token).ConfigureAwait(false);
                    if (action == AndroidLauncherAction.Cancel)
                    {
                        bridge.DrainLauncherActions();
                        _skipRequested = true;
                        // Fallback if Main.DoDraw is paused/stalled so Skip never hangs the overlay.
                        await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
                        if (_orbitStageActive)
                        {
                            SkipOrbitStage();
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when Stage 6 completes or resets.
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MobilePerfShaderWarmup] Skip listener stopped: {ex.Message}");
            }
        }, CancellationToken.None);
    }

    private static void StopSkipListener()
    {
        CancellationTokenSource? existing = Interlocked.Exchange(ref _skipListenerCts, null);
        if (existing is null)
        {
            return;
        }
        try { existing.Cancel(); } catch { }
        try { existing.Dispose(); } catch { }
    }

    private static void EmitOrbitProgress(bool force)
    {
        IAndroidBridge? bridge = _bridge;
        if (!_orbitStageActive || bridge is null)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (!force && _lastOrbitEmitTicks != 0 &&
            (now - _lastOrbitEmitTicks) * 1000L / Stopwatch.Frequency < OrbitEmitIntervalMs)
        {
            return;
        }
        _lastOrbitEmitTicks = now;

        int total = Math.Max(0, _totalQueued);
        int done = total > 0 ? Math.Clamp(_completedQueued, 0, total) : 0;
        float fill = total > 0 ? Math.Clamp((float)done / total, 0.04f, 1f) : 0.04f;
        int rawPercent = ModLoadUiSyncPatch.ComputeWeightedPercent(ShaderStageIndex, fill, _orbitIsReload);
        _orbitHighestPercent = Math.Max(_orbitHighestPercent, rawPercent);
        int percent = Math.Clamp(_orbitHighestPercent, 0, 99);

        string sub = !string.IsNullOrEmpty(_activeShaderName)
            ? (_warmedPasses > 0 ? $"{_activeShaderName} · {_warmedPasses} PSOs" : _activeShaderName)
            : (_warmedPasses > 0 ? $"{_warmedPasses} PSOs" : string.Empty);

        try
        {
            string payload = JsonSerializer.Serialize(new
            {
                active = true,
                reload = _orbitIsReload,
                stage = ShaderStageIndex,
                stageCount = ShaderStageCount,
                stageFill = MathF.Round(fill, 3),
                stageLabel = _activePhaseLabel,
                modId = _activeModId,
                modName = _activeModName,
                modVersion = string.Empty,
                index = done,
                total,
                sub,
                cancelling = false,
            });
            bridge.SetStartupStatus(ModLoadUiSyncPatch.ModLoadStatusTitle, payload, percent);
        }
        catch
        {
            // Orbit UI sync is best-effort.
        }
    }

    private static void EmitOrbitFinished(IAndroidBridge? bridge, bool wasReload)
    {
        if (bridge is null || Interlocked.Exchange(ref _orbitFinishedEmitted, 1) != 0)
        {
            return;
        }

        try
        {
            string payload = JsonSerializer.Serialize(new
            {
                active = false,
                reload = wasReload,
                error = false,
            });
            bridge.SetStartupStatus(ModLoadUiSyncPatch.ModLoadStatusTitle, payload, 100);
        }
        catch
        {
            // Best-effort finish notification.
        }
    }

    private static void FinishWarmup(bool writeStamp, string reason)
    {
        bool wasOrbit = _orbitStageActive;
        bool wasReload = _orbitIsReload;
        IAndroidBridge? bridge = _bridge;

        _done = true;
        CancelOrbitStage();
        ClearInProgressItem();
        PendingEffects.Clear();
        PendingLazyLoads.Clear();
        SeenEffects.Clear();
        DisposeGpuScratch();

        if (writeStamp && _pendingStampPath != null && _pendingStampValue != null)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_pendingStampPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(_pendingStampPath, _pendingStampValue);
            }
            catch
            {
                // Best-effort stamp write.
            }
        }

        if (wasOrbit)
        {
            EmitOrbitFinished(bridge, wasReload);
        }

        Console.WriteLine(
            $"[MobilePerfShaderWarmup] Done ({reason}): effects={_warmedEffects} (lazyLoaded={_lazyLoadedCount}), passes={_warmedPasses}, " +
            $"skipped={_skippedPasses}, frames={_warmupFrames}, time={_totalWarmupMs}ms.");
    }

    private static WarmupFlags ClassifyShaderName(string? name, WarmupFlags baseFlags)
    {
        if (string.IsNullOrEmpty(name))
        {
            return baseFlags;
        }

        WarmupFlags flags = baseFlags;
        if (name.Contains("Screen", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Filter", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Post", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Distort", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Bloom", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Shockwave", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Sky", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Overlay", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Background", StringComparison.OrdinalIgnoreCase))
        {
            flags |= WarmupFlags.ScreenFilter;
        }

        if (name.Contains("Primitive", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Trail", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Beam", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Laser", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Streak", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Ribbon", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Slash", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Vortex", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Portal", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Metaball", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Flame", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Glow", StringComparison.OrdinalIgnoreCase))
        {
            flags |= WarmupFlags.PrimitiveTrail;
        }

        return flags;
    }

    private static string FormatShaderName(string? raw, string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        string trimmed = raw.Trim();
        int slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        if (slash >= 0 && slash + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slash + 1)..];
        }
        int colon = trimmed.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < trimmed.Length)
        {
            trimmed = trimmed[(colon + 1)..];
        }
        if (trimmed.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".fxc", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        trimmed = ModLoadUiSyncPatch.CleanDisplayText(trimmed);
        if (trimmed.Length > 36)
        {
            trimmed = trimmed[..35] + "…";
        }
        return string.IsNullOrEmpty(trimmed) ? fallback : trimmed;
    }

    private static (string ModId, string ModName) ResolveModMetadata(string? key, string fallbackModId, string fallbackModName)
    {
        if (!string.IsNullOrEmpty(key))
        {
            int sep = key.IndexOfAny(new[] { ':', '.' });
            if (sep > 0)
            {
                string candidate = key[..sep];
                try
                {
                    if (ModLoader.TryGetMod(candidate, out Mod? resolved) && resolved is not null)
                    {
                        string display = ModLoadUiSyncPatch.CleanDisplayText(
                            string.IsNullOrWhiteSpace(resolved.DisplayName) ? resolved.Name : resolved.DisplayName);
                        return (resolved.Name, string.IsNullOrEmpty(display) ? resolved.Name : display);
                    }
                }
                catch
                {
                }
            }
        }
        return (fallbackModId, fallbackModName);
    }

    private static void CollectEffects()
    {
        SeenEffects.Clear();
        ClearInProgressItem();
        PendingEffects.Clear();
        PendingLazyLoads.Clear();
        var seenLazy = new HashSet<Asset<Effect>>(ReferenceEqualityComparer.Instance);

        void TryAdd(Effect? effect, WarmupFlags flags = WarmupFlags.Standard, string modId = "", string modName = "Terraria", string? shaderName = null)
        {
            if (effect == null || effect.IsDisposed || SeenEffects.Count + PendingLazyLoads.Count >= MaxEffectsToWarm)
            {
                return;
            }

            if (SeenEffects.Add(effect))
            {
                string resolvedName = FormatShaderName(shaderName ?? effect.Name);
                PendingEffects.Enqueue(new WarmupItem(effect, ClassifyShaderName(shaderName ?? effect.Name, flags), modId, modName, resolvedName));
            }
        }

        // 1. Core vanilla shaders on Main
        TryAdd(ReadEffectMember(typeof(Main), "pixelShader"), WarmupFlags.Standard, "", "Terraria", "PixelShader");
        TryAdd(ReadEffectMember(typeof(Main), "tileShader"), WarmupFlags.Standard, "", "Terraria", "TileShader");
        TryAdd(ReadEffectMember(typeof(Main), "screenShader"), WarmupFlags.ScreenFilter, "", "Terraria", "ScreenShader");

        // 2. GameShaders (Armor, Hair, Misc)
        CollectShaderSet(GameShaders.Armor, e => TryAdd(e, WarmupFlags.Standard, "", "Terraria", e?.Name ?? "ArmorShader"));
        CollectShaderSet(GameShaders.Hair, e => TryAdd(e, WarmupFlags.Standard, "", "Terraria", e?.Name ?? "HairShader"));
        if (GameShaders.Misc != null)
        {
            try
            {
                foreach (KeyValuePair<string, MiscShaderData> kv in GameShaders.Misc)
                {
                    var (modId, modName) = ResolveModMetadata(kv.Key, "", "Terraria");
                    TryAdd(SafeGetShader(kv.Value), ClassifyShaderName(kv.Key, WarmupFlags.PrimitiveTrail), modId, modName, kv.Key);
                }
            }
            catch
            {
                // Ignore concurrent dictionary mutation or mod shader getter errors.
            }
        }

        // 3. Filters.Scene screen shaders
        try
        {
            object? filterMap = Filters.Scene?.GetType().GetField("_effects", AnyFlags)?.GetValue(Filters.Scene);
            if (filterMap is IDictionary dict)
            {
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Value is Filter filter)
                    {
                        string? key = entry.Key as string;
                        var (modId, modName) = ResolveModMetadata(key, "", "Terraria");
                        TryAdd(SafeGetShader(filter.GetShader()), ClassifyShaderName(key, WarmupFlags.ScreenFilter), modId, modName, key);
                    }
                }
            }
        }
        catch
        {
            // Ignore reflection differences across tML versions.
        }

        // 4. Luminance ManagedShader pipelines (Calamity/Infernum/WotG boss shaders)
        try
        {
            if (ModLoader.TryGetMod("Luminance", out Mod? lumMod) && lumMod?.Code is not null)
            {
                string lumDisplay = ModLoadUiSyncPatch.CleanDisplayText(
                    string.IsNullOrWhiteSpace(lumMod.DisplayName) ? lumMod.Name : lumMod.DisplayName);
                Type? shaderMgr = lumMod.Code.GetType("Luminance.Core.Graphics.ShaderManager");
                object? shadersObj =
                    shaderMgr?.GetField("Shaders", AnyFlags)?.GetValue(null) ??
                    shaderMgr?.GetProperty("Shaders", AnyFlags)?.GetValue(null);
                if (shadersObj is IDictionary lumDict)
                {
                    PropertyInfo? shaderProp = null;
                    foreach (DictionaryEntry kv in lumDict)
                    {
                        if (SeenEffects.Count + PendingLazyLoads.Count >= MaxEffectsToWarm)
                        {
                            break;
                        }

                        object? managedShader = kv.Value;
                        if (managedShader is null)
                        {
                            continue;
                        }

                        string? key = kv.Key as string;
                        var (modId, modName) = ResolveModMetadata(key, lumMod.Name, string.IsNullOrEmpty(lumDisplay) ? lumMod.Name : lumDisplay);
                        WarmupFlags lumFlags = ClassifyShaderName(key, WarmupFlags.PrimitiveTrail);
                        shaderProp ??= managedShader.GetType().GetProperty("Shader", AnyFlags);
                        object? assetObj = shaderProp?.GetValue(managedShader);
                        if (assetObj is Asset<Effect> { IsLoaded: true } lumAsset)
                        {
                            TryAdd(lumAsset.Value, lumFlags, modId, modName, key ?? lumAsset.Name);
                        }
                        else if (assetObj is Effect directEffect)
                        {
                            TryAdd(directEffect, lumFlags, modId, modName, key ?? directEffect.Name);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore reflection differences across Luminance versions.
        }

        // 5. Loaded + lazy mod Asset<Effect> instances (Calamity, Luminance, NoxusBoss, Thorium, etc.)
        try
        {
            FieldInfo? assetsField = typeof(AssetRepository).GetField("_assets", AnyFlags);
            if (assetsField != null && ModLoader.Mods != null)
            {
                foreach (Mod mod in ModLoader.Mods)
                {
                    if (SeenEffects.Count + PendingLazyLoads.Count >= MaxEffectsToWarm)
                    {
                        break;
                    }

                    AssetRepository? repo = mod.Assets;
                    if (repo == null)
                    {
                        continue;
                    }

                    string modId = mod.Name ?? string.Empty;
                    string modDisplay = ModLoadUiSyncPatch.CleanDisplayText(
                        string.IsNullOrWhiteSpace(mod.DisplayName) ? modId : mod.DisplayName);
                    if (string.IsNullOrEmpty(modDisplay))
                    {
                        modDisplay = string.IsNullOrEmpty(modId) ? "Terraria" : modId;
                    }

                    if (assetsField.GetValue(repo) is IDictionary assetDict)
                    {
                        foreach (object? entry in assetDict.Values)
                        {
                            if (SeenEffects.Count + PendingLazyLoads.Count >= MaxEffectsToWarm)
                            {
                                break;
                            }

                            if (entry is Asset<Effect> effectAsset)
                            {
                                WarmupFlags assetFlags = ClassifyShaderName(effectAsset.Name, WarmupFlags.Standard);
                                string shaderName = FormatShaderName(effectAsset.Name);
                                if (effectAsset.IsLoaded)
                                {
                                    TryAdd(effectAsset.Value, assetFlags, modId, modDisplay, shaderName);
                                }
                                else if (PendingLazyLoads.Count < MaxLazyShaderLoads &&
                                         !effectAsset.IsDisposed &&
                                         !string.IsNullOrEmpty(effectAsset.Name) &&
                                         seenLazy.Add(effectAsset))
                                {
                                    PendingLazyLoads.Enqueue(new LazyShaderRequest(repo, effectAsset, assetFlags, modId, modDisplay, shaderName));
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore reflection/concurrency issues while scanning mod assets.
        }
    }

    private static void CollectShaderSet(object? shaderSet, Action<Effect?> add)
    {
        if (shaderSet == null)
        {
            return;
        }

        try
        {
            object? list = shaderSet.GetType().GetField("_shaderData", AnyFlags)?.GetValue(shaderSet);
            if (list is IEnumerable enumerable)
            {
                foreach (object? item in enumerable)
                {
                    if (item is ShaderData data)
                    {
                        add(SafeGetShader(data));
                    }
                }
            }
        }
        catch
        {
            // Ignore reflection differences.
        }
    }

    private static Effect? ReadEffectMember(Type type, string name)
    {
        try
        {
            object? value =
                type.GetField(name, AnyFlags)?.GetValue(null) ??
                type.GetProperty(name, AnyFlags)?.GetValue(null);
            return value as Effect;
        }
        catch
        {
            return null;
        }
    }

    private static Effect? SafeGetShader(ShaderData? data)
    {
        if (data == null)
        {
            return null;
        }

        try
        {
            return data.Shader;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveStampPath()
    {
        string root = !string.IsNullOrWhiteSpace(Main.SavePath)
            ? Main.SavePath
            : Environment.GetEnvironmentVariable("TML_ANDROID_CACHE") ?? Path.GetTempPath();
        return Path.Combine(root, "userdata", "shader-warmup.stamp");
    }

    private static bool IsVulkanBackend()
    {
        string? forceDriver = Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER");
        if (string.Equals(forceDriver, "Vulkan", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(forceDriver, "SDLGPU", StringComparison.OrdinalIgnoreCase))
        {
            string? gpuDriver = Environment.GetEnvironmentVariable("SDL_GPU_DRIVER");
            return string.IsNullOrEmpty(gpuDriver) ||
                   string.Equals(gpuDriver, "vulkan", StringComparison.OrdinalIgnoreCase);
        }

        string? sdlDriver = Environment.GetEnvironmentVariable("SDL_GPU_DRIVER");
        return string.Equals(sdlDriver, "vulkan", StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeEnvironmentStamp()
    {
        var sb = new StringBuilder(256);
        sb.Append("v5|");
        sb.Append(Environment.GetEnvironmentVariable("TML_LAUNCHER_VERSION") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("FNA3D_OPENGL_DRIVER") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("FNA3D_OPENGL_LIBRARY") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("SDL_GPU_DRIVER") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("TML_VULKAN_DRIVER_ID") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("FNA3D_SHADER_LOW_PRECISION") ?? string.Empty).Append('|');
        sb.Append(Main.versionNumber ?? string.Empty).Append('|');

        try
        {
            if (ModLoader.Mods != null)
            {
                foreach (Mod mod in ModLoader.Mods.OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    sb.Append(mod.Name).Append('@').Append(mod.Version).Append(';');
                }
            }
        }
        catch
        {
            // Fallback without mod list if called early.
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    internal const uint ExpectedVulkanCacheMagic = 0x43504B56u; // "VKPC"
    internal const uint MinVulkanCacheFormatVersion = 2u;

    internal static long ComputeMinWarmVulkanCacheBytes(int loadedModCount)
    {
        // #54: Match SDL3's 256 KiB ceiling (VULKAN_PIPELINE_CACHE_WARM_BYTES_THRESHOLD) and allow
        // smaller validated VKPC v2 caches on vanilla / small modpacks so warm boots skip re-warmup.
        if (loadedModCount <= 2)
        {
            return 16L * 1024L;
        }

        if (loadedModCount <= 10)
        {
            return 64L * 1024L;
        }

        return 256L * 1024L;
    }

    private static bool HasWarmVulkanPipelineCache()
    {
        int loadedMods = Math.Max(0, (ModLoader.Mods?.Length ?? 0) - 1);
        long minWarmCacheBytes = ComputeMinWarmVulkanCacheBytes(loadedMods);
        try
        {
            string? explicitPath = Environment.GetEnvironmentVariable("TML_VULKAN_PIPELINE_CACHE");
            if (!string.IsNullOrEmpty(explicitPath))
            {
                return IsWarmVulkanCacheFile(explicitPath, minWarmCacheBytes, ExpectedVulkanCacheMagic, MinVulkanCacheFormatVersion);
            }
            string? cacheDir = Environment.GetEnvironmentVariable("TML_ANDROID_CACHE");
            if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir))
            {
                return false;
            }
            foreach (string file in Directory.EnumerateFiles(cacheDir, "vk_pipeline_*.bin"))
            {
                if (IsWarmVulkanCacheFile(file, minWarmCacheBytes, ExpectedVulkanCacheMagic, MinVulkanCacheFormatVersion))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Fall through to re-warm if cache directory cannot be inspected.
        }
        return false;
    }

    internal static bool IsWarmVulkanCacheFile(string path, long minBytes, uint expectedMagic, uint minVersion)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < minBytes)
        {
            return false;
        }
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> header = stackalloc byte[8];
        if (fs.Read(header) < 8)
        {
            return false;
        }
        uint magic = BitConverter.ToUInt32(header.Slice(0, 4));
        uint version = BitConverter.ToUInt32(header.Slice(4, 4));
        return magic == expectedMagic && version >= minVersion;
    }

    private static bool StampMatches(string path, string expected)
    {
        try
        {
            if (!File.Exists(path) ||
                !string.Equals(File.ReadAllText(path).Trim(), expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (IsVulkanBackend() && !HasWarmVulkanPipelineCache())
            {
                Console.WriteLine("[MobilePerfShaderWarmup] Vulkan pipeline cache missing/cold; re-warming shaders.");
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void DisposeGpuScratch()
    {
        try { _target?.Dispose(); } catch { }
        try { _pixel?.Dispose(); } catch { }
        _target = null;
        _pixel = null;
    }

    private static void StartIdleCombatJitPrePromotion()
    {
        // Only needed when eager pre-JIT was skipped by fast mod loading; warms hot combat/draw
        // methods on a low-priority background thread to prevent first-use Tier-0 combat hitches.
        string? fastLoad = Environment.GetEnvironmentVariable("TML_FAST_MOD_LOAD");
        if (!string.Equals(fastLoad, "1", StringComparison.Ordinal))
        {
            return;
        }

        Mod[]? mods = ModLoader.Mods;
        if (mods is null || mods.Length <= 1)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationTokenSource? prev = Interlocked.Exchange(ref _jitWarmupCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        var targetAssemblies = new List<Assembly>();
        for (int i = 0; i < mods.Length; i++)
        {
            Assembly? asm = mods[i]?.Code;
            if (asm is not null && asm != typeof(ModLoader).Assembly)
            {
                targetAssemblies.Add(asm);
            }
        }

        if (targetAssemblies.Count == 0)
        {
            return;
        }

        CancellationToken token = cts.Token;
        _ = Task.Run(() =>
        {
            ThreadPriority prevPrio = Thread.CurrentThread.Priority;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                int prepared = 0;
                var sw = Stopwatch.StartNew();
                var hotNames = new HashSet<string>(StringComparer.Ordinal)
                {
                    "AI", "PreAI", "PostAI", "PreDraw", "PostDraw", "FindFrame",
                    "DrawEffects", "DrawBatches", "PostUpdateEverything", "UpdateTargets",
                };

                for (int a = 0; a < targetAssemblies.Count && prepared < MaxJitPrePromoteMethods && !token.IsCancellationRequested; a++)
                {
                    Type[] types;
                    try
                    {
                        types = targetAssemblies[a].GetTypes();
                    }
                    catch (ReflectionTypeLoadException ex)
                    {
                        types = ex.Types.Where(t => t is not null).ToArray()!;
                    }
                    catch
                    {
                        continue;
                    }

                    for (int t = 0; t < types.Length && prepared < MaxJitPrePromoteMethods && !token.IsCancellationRequested; t++)
                    {
                        Type type = types[t];
                        if (type.IsAbstract || type.ContainsGenericParameters)
                        {
                            continue;
                        }

                        if (!typeof(ModNPC).IsAssignableFrom(type) &&
                            !typeof(ModProjectile).IsAssignableFrom(type) &&
                            !typeof(ModSystem).IsAssignableFrom(type))
                        {
                            continue;
                        }

                        MethodInfo[] methods = type.GetMethods(
                            BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        for (int m = 0; m < methods.Length && prepared < MaxJitPrePromoteMethods && !token.IsCancellationRequested; m++)
                        {
                            MethodInfo method = methods[m];
                            if (method.IsAbstract || method.ContainsGenericParameters || !hotNames.Contains(method.Name))
                            {
                                continue;
                            }

                            try
                            {
                                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                                prepared++;
                            }
                            catch
                            {
                            }
                        }
                    }
                }

                if (prepared > 0 && !token.IsCancellationRequested)
                {
                    Console.WriteLine($"[MobilePerfShaderWarmup] Background combat JIT pre-prepared {prepared} hot methods in {sw.ElapsedMilliseconds}ms.");
                }
            }
            finally
            {
                try { Thread.CurrentThread.Priority = prevPrio; } catch { }
            }
        }, token);
    }

    private static void ResetState()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _jitWarmupCts, null);
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        CancelOrbitStage();
        _bridge = null;
        _done = true;
        _collected = false;
        _pendingStampPath = null;
        _pendingStampValue = null;
        _totalQueued = 0;
        _completedQueued = 0;
        _lazyLoadedCount = 0;
        _warmedEffects = 0;
        _warmedPasses = 0;
        _skippedPasses = 0;
        _warmupFrames = 0;
        _totalWarmupMs = 0;
        _orbitIsReload = false;
        _orbitHighestPercent = 0;
        _lastOrbitEmitTicks = 0;
        _deviceUnavailableSinceTicks = 0;
        Interlocked.Exchange(ref _orbitSkipHandled, 0);
        Interlocked.Exchange(ref _orbitFinishedEmitted, 0);
        Array.Clear(SavedSamplers, 0, SavedSamplers.Length);
        _activeModId = string.Empty;
        _activeModName = "Terraria";
        _activeShaderName = string.Empty;
        _activePhaseLabel = "Preparing Shaders";
        ClearInProgressItem();
        PendingEffects.Clear();
        PendingLazyLoads.Clear();
        SeenEffects.Clear();
        DisposeGpuScratch();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
