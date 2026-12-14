using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Shaders;
using Terraria.Localization;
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

    private const int FrameBudgetMs = 16;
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

    private readonly record struct WarmupItem(Effect Effect, WarmupFlags Flags);
    private readonly record struct LazyShaderRequest(AssetRepository Repo, Asset<Effect> Asset, WarmupFlags Flags);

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
    private static volatile bool _done = true;
    private static bool _collected;
    private static string? _pendingStampPath;
    private static string? _pendingStampValue;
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
    private static int _lastLabelCompleted = -1;
    private static int _lastLabelTotal = -1;
    private static string _cachedProgressLabel = string.Empty;
    private static CancellationTokenSource? _jitWarmupCts;

    public static IReadOnlyList<IDisposable> Install(PerfConfig config)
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
            _pendingStampPath = stampPath;
            _pendingStampValue = stampValue;
            _collected = false;
            _done = false;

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

    private static void OnMainDoDraw(DoDrawOrig orig, Main main, GameTime gameTime)
    {
        if (!_done)
        {
            StepWarmup();
        }

        orig(main, gameTime);

        if (!_done && Main.gameMenu && !Main.showSplash && _totalQueued > 0)
        {
            DrawWarmupProgressOverlay();
        }
    }

    private static void StepWarmup()
    {
        // Never delay gameplay once the player leaves the title menu.
        if (!Main.gameMenu)
        {
            // Only write the stamp if the queue actually finished; entering a world early should resume warming next launch.
            FinishWarmup(writeStamp: PendingEffects.Count == 0 && PendingLazyLoads.Count == 0 && _warmedPasses > 0, reason: "entered-world");
            return;
        }

        GraphicsDevice? device = Main.graphics?.GraphicsDevice;
        if (device == null || device.IsDisposed || device.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal)
        {
            return;
        }

        if (!_collected)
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
        }

        var sw = Stopwatch.StartNew();
        _warmupFrames++;

        // Time-slice lazy mod Asset<Effect> loads before compiling pipelines so cold boot never hits ANR.
        while (PendingLazyLoads.Count > 0 &&
               sw.ElapsedMilliseconds < FrameBudgetMs / 2 &&
               _totalWarmupMs + sw.ElapsedMilliseconds < MaxTotalElapsedMs)
        {
            LazyShaderRequest req = PendingLazyLoads.Dequeue();
            try
            {
                Asset<Effect> loaded = req.Asset.IsLoaded
                    ? req.Asset
                    : (!string.IsNullOrEmpty(req.Asset.Name)
                        ? req.Repo.Request<Effect>(req.Asset.Name, AssetRequestMode.ImmediateLoad)
                        : req.Asset);
                if (loaded.IsLoaded && loaded.Value is Effect fx && !fx.IsDisposed && SeenEffects.Add(fx))
                {
                    PendingEffects.Enqueue(new WarmupItem(fx, req.Flags));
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

        RenderTargetBinding[]? prevTargets = null;
        Viewport prevViewport = device.Viewport;
        BlendState prevBlend = device.BlendState;
        DepthStencilState prevDepth = device.DepthStencilState;
        RasterizerState prevRaster = device.RasterizerState;

        try
        {
            _target ??= new RenderTarget2D(device, 4, 4, false, SurfaceFormat.Color, DepthFormat.None);
            if (_pixel == null)
            {
                _pixel = new Texture2D(device, 1, 1, false, SurfaceFormat.Color);
                _pixel.SetData(new[] { Color.White });
            }

            prevTargets = device.GetRenderTargets();
            device.SetRenderTarget(_target);
            device.Viewport = new Viewport(0, 0, 4, 4);
            device.BlendState = BlendState.AlphaBlend;
            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;
            for (int s = 0; s < 4; s++)
            {
                device.Textures[s] = _pixel;
                device.SamplerStates[s] = SamplerState.PointClamp;
            }

            bool isVulkan = IsVulkanBackend();

            while (PendingEffects.Count > 0)
            {
                if (sw.ElapsedMilliseconds >= FrameBudgetMs ||
                    _warmedPasses >= MaxPassesToWarm ||
                    _totalWarmupMs + sw.ElapsedMilliseconds >= MaxTotalElapsedMs)
                {
                    break;
                }

                WarmupItem item = PendingEffects.Dequeue();
                _completedQueued++;
                Effect effect = item.Effect;
                if (effect.IsDisposed)
                {
                    continue;
                }

                bool effectWarmed = false;
                EffectTechniqueCollection? techniques = effect.Techniques;
                if (techniques is not null && techniques.Count > 0)
                {
                    for (int t = 0; t < techniques.Count && _warmedPasses < MaxPassesToWarm; t++)
                    {
                        effectWarmed |= WarmTechnique(device, techniques[t], item.Flags, isVulkan);
                    }
                }
                else if (effect.CurrentTechnique is EffectTechnique currentTech)
                {
                    effectWarmed |= WarmTechnique(device, currentTech, item.Flags, isVulkan);
                }

                if (effectWarmed)
                {
                    _warmedEffects++;
                }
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
                for (int s = 0; s < 4; s++)
                {
                    device.Textures[s] = null;
                }

                if (prevTargets != null && prevTargets.Length > 0)
                {
                    device.SetRenderTargets(prevTargets);
                }
                else
                {
                    device.SetRenderTarget(null);
                }

                device.Viewport = prevViewport;
                device.BlendState = prevBlend;
                device.DepthStencilState = prevDepth;
                device.RasterizerState = prevRaster;
            }
            catch
            {
                // Device may have been lost mid-frame; ignore restore failure.
            }
        }

        _totalWarmupMs += sw.ElapsedMilliseconds;

        bool queueDrained = PendingEffects.Count == 0 && PendingLazyLoads.Count == 0;
        if (queueDrained ||
            _warmedPasses >= MaxPassesToWarm ||
            _totalWarmupMs >= MaxTotalElapsedMs)
        {
            FinishWarmup(writeStamp: true, reason: queueDrained ? "complete" : "budget-cap");
        }
    }

    private static bool WarmTechnique(GraphicsDevice device, EffectTechnique? technique, WarmupFlags flags, bool isVulkan)
    {
        if (technique == null)
        {
            return false;
        }

        bool anyWarmed = false;
        foreach (EffectPass pass in technique.Passes)
        {
            if (_warmedPasses >= MaxPassesToWarm)
            {
                break;
            }

            try
            {
                device.BlendState = BlendState.AlphaBlend;
                pass.Apply();
                device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);

                if (isVulkan)
                {
                    device.BlendState = BlendState.Additive;
                    device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);

                    if ((flags & WarmupFlags.ScreenFilter) != 0)
                    {
                        device.BlendState = BlendState.NonPremultiplied;
                        device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);
                        device.BlendState = BlendState.Opaque;
                        device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);
                    }

                    if ((flags & WarmupFlags.PrimitiveTrail) != 0)
                    {
                        device.BlendState = BlendState.AlphaBlend;
                        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupTriangle, 0, 1);
                        device.BlendState = BlendState.Additive;
                        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupTriangle, 0, 1);

                        try
                        {
                            device.BlendState = BlendState.AlphaBlend;
                            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupColorTriangle, 0, 1);
                            device.BlendState = BlendState.Additive;
                            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, WarmupColorTriangle, 0, 1);
                        }
                        catch
                        {
                            // Expected when a trail shader requires texcoord attributes.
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
        }

        return anyWarmed;
    }

    private static void DrawWarmupProgressOverlay()
    {
        try
        {
            SpriteBatch? sb = Main.spriteBatch;
            DynamicSpriteFont? font = FontAssets.MouseText?.Value;
            Texture2D? pixel = TextureAssets.MagicPixel?.Value;
            if (sb is null || font is null || pixel is null || Main.screenWidth <= 0 || Main.screenHeight <= 0)
            {
                return;
            }

            int total = Math.Max(1, _totalQueued);
            int done = Math.Clamp(_completedQueued, 0, total);
            if (done != _lastLabelCompleted || total != _lastLabelTotal)
            {
                _lastLabelCompleted = done;
                _lastLabelTotal = total;
                int pct = (int)MathF.Round((done * 100f) / total);
                bool zh = Language.ActiveCulture?.Name?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
                _cachedProgressLabel = zh
                    ? $"预编译着色器 {done}/{total} ({pct}%)"
                    : $"Compiling shaders {done}/{total} ({pct}%)";
            }

            float scale = Math.Clamp(Main.screenHeight / 720f, 0.72f, 1.2f);
            Vector2 textSize = font.MeasureString(_cachedProgressLabel) * scale;
            int padX = (int)(12f * scale);
            int padY = (int)(8f * scale);
            int barH = Math.Max(3, (int)(3f * scale));
            int boxW = (int)MathF.Ceiling(textSize.X) + padX * 2;
            int boxH = (int)MathF.Ceiling(textSize.Y) + padY * 2 + barH + 4;
            int margin = (int)(16f * scale);
            int x = Main.screenWidth - boxW - margin;
            int y = Main.screenHeight - boxH - margin;
            float fillRatio = Math.Clamp((float)done / total, 0f, 1f);
            int barW = boxW - padX * 2;
            int fillW = (int)MathF.Round(barW * fillRatio);

            sb.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.PointClamp,
                DepthStencilState.None,
                RasterizerState.CullNone,
                null,
                Matrix.Identity);
            sb.Draw(pixel, new Rectangle(x, y, boxW, boxH), new Color(12, 16, 26, 200));
            sb.DrawString(font, _cachedProgressLabel, new Vector2(x + padX, y + padY), new Color(235, 242, 255), 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            sb.Draw(pixel, new Rectangle(x + padX, y + boxH - padY - barH + 2, barW, barH), new Color(255, 255, 255, 48));
            if (fillW > 0)
            {
                sb.Draw(pixel, new Rectangle(x + padX, y + boxH - padY - barH + 2, fillW, barH), new Color(96, 213, 255, 235));
            }
            sb.End();
        }
        catch
        {
            // Non-critical progress indicator; never interfere with title menu rendering.
        }
    }

    private static void FinishWarmup(bool writeStamp, string reason)
    {
        _done = true;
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

    private static void CollectEffects()
    {
        SeenEffects.Clear();
        PendingEffects.Clear();
        PendingLazyLoads.Clear();
        var seenLazy = new HashSet<Asset<Effect>>(ReferenceEqualityComparer.Instance);

        void TryAdd(Effect? effect, WarmupFlags flags = WarmupFlags.Standard)
        {
            if (effect == null || effect.IsDisposed || SeenEffects.Count + PendingLazyLoads.Count >= MaxEffectsToWarm)
            {
                return;
            }

            if (SeenEffects.Add(effect))
            {
                PendingEffects.Enqueue(new WarmupItem(effect, ClassifyShaderName(effect.Name, flags)));
            }
        }

        // 1. Core vanilla shaders on Main
        TryAdd(ReadEffectMember(typeof(Main), "pixelShader"), WarmupFlags.Standard);
        TryAdd(ReadEffectMember(typeof(Main), "tileShader"), WarmupFlags.Standard);
        TryAdd(ReadEffectMember(typeof(Main), "screenShader"), WarmupFlags.ScreenFilter);

        // 2. GameShaders (Armor, Hair, Misc)
        CollectShaderSet(GameShaders.Armor, e => TryAdd(e, WarmupFlags.Standard));
        CollectShaderSet(GameShaders.Hair, e => TryAdd(e, WarmupFlags.Standard));
        if (GameShaders.Misc != null)
        {
            foreach (KeyValuePair<string, MiscShaderData> kv in GameShaders.Misc)
            {
                TryAdd(SafeGetShader(kv.Value), ClassifyShaderName(kv.Key, WarmupFlags.PrimitiveTrail));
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
                        TryAdd(SafeGetShader(filter.GetShader()), ClassifyShaderName(entry.Key as string, WarmupFlags.ScreenFilter));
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

                        WarmupFlags lumFlags = ClassifyShaderName(kv.Key as string, WarmupFlags.PrimitiveTrail);
                        shaderProp ??= managedShader.GetType().GetProperty("Shader", AnyFlags);
                        object? assetObj = shaderProp?.GetValue(managedShader);
                        if (assetObj is Asset<Effect> { IsLoaded: true } lumAsset)
                        {
                            TryAdd(lumAsset.Value, lumFlags);
                        }
                        else if (assetObj is Effect directEffect)
                        {
                            TryAdd(directEffect, lumFlags);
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
                                if (effectAsset.IsLoaded)
                                {
                                    TryAdd(effectAsset.Value, assetFlags);
                                }
                                else if (PendingLazyLoads.Count < MaxLazyShaderLoads &&
                                         !effectAsset.IsDisposed &&
                                         !string.IsNullOrEmpty(effectAsset.Name) &&
                                         seenLazy.Add(effectAsset))
                                {
                                    PendingLazyLoads.Enqueue(new LazyShaderRequest(repo, effectAsset, assetFlags));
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

    private static bool HasWarmVulkanPipelineCache()
    {
        const long minWarmCacheBytes = 512L * 1024L;
        const uint expectedMagic = 0x43504B56u; // "VKPC"
        const uint minFormatVersion = 2u;
        try
        {
            string? explicitPath = Environment.GetEnvironmentVariable("TML_VULKAN_PIPELINE_CACHE");
            if (!string.IsNullOrEmpty(explicitPath))
            {
                return IsWarmVulkanCacheFile(explicitPath, minWarmCacheBytes, expectedMagic, minFormatVersion);
            }
            string? cacheDir = Environment.GetEnvironmentVariable("TML_ANDROID_CACHE");
            if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir))
            {
                return false;
            }
            foreach (string file in Directory.EnumerateFiles(cacheDir, "vk_pipeline_*.bin"))
            {
                if (IsWarmVulkanCacheFile(file, minWarmCacheBytes, expectedMagic, minFormatVersion))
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

    private static bool IsWarmVulkanCacheFile(string path, long minBytes, uint expectedMagic, uint minVersion)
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
        _lastLabelCompleted = -1;
        _lastLabelTotal = -1;
        _cachedProgressLabel = string.Empty;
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
