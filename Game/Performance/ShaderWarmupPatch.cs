using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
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

    private const int FrameBudgetMs = 16;
    private const int MaxTotalElapsedMs = 6000;
    private const int MaxEffectsToWarm = 140;
    private const int MaxPassesToWarm = 280;
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly VertexPositionColorTexture[] WarmupTriangle =
    {
        new(new Vector3(-1f, -1f, 0f), Color.White, Vector2.Zero),
        new(new Vector3(1f, -1f, 0f), Color.White, Vector2.UnitX),
        new(new Vector3(-1f, 1f, 0f), Color.White, Vector2.UnitY),
    };

    private static readonly Queue<Effect> PendingEffects = new();
    private static volatile bool _done = true;
    private static bool _collected;
    private static string? _pendingStampPath;
    private static string? _pendingStampValue;
    private static RenderTarget2D? _target;
    private static Texture2D? _pixel;
    private static int _warmedEffects;
    private static int _warmedPasses;
    private static int _skippedPasses;
    private static int _warmupFrames;
    private static long _totalWarmupMs;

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
        if (StampMatches(stampPath, stampValue))
        {
            Console.WriteLine($"[MobilePerfShaderWarmup] Cache hit ({stampValue[..12]}); skipped.");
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
    }

    private static void StepWarmup()
    {
        // Never delay gameplay once the player leaves the title menu.
        if (!Main.gameMenu)
        {
            FinishWarmup(writeStamp: _warmedPasses > 0, reason: "entered-world");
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
            if (PendingEffects.Count == 0)
            {
                FinishWarmup(writeStamp: true, reason: "no-effects");
                return;
            }
        }

        var sw = Stopwatch.StartNew();
        _warmupFrames++;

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

            while (PendingEffects.Count > 0)
            {
                if (sw.ElapsedMilliseconds >= FrameBudgetMs ||
                    _warmedPasses >= MaxPassesToWarm ||
                    _totalWarmupMs + sw.ElapsedMilliseconds >= MaxTotalElapsedMs)
                {
                    break;
                }

                Effect effect = PendingEffects.Dequeue();
                if (effect.IsDisposed)
                {
                    continue;
                }

                EffectTechnique? technique = effect.CurrentTechnique;
                if (technique == null)
                {
                    continue;
                }

                bool effectWarmed = false;
                foreach (EffectPass pass in technique.Passes)
                {
                    if (_warmedPasses >= MaxPassesToWarm)
                    {
                        break;
                    }

                    try
                    {
                        pass.Apply();
                        device.DrawUserPrimitives(PrimitiveType.TriangleList, WarmupTriangle, 0, 1);
                        _warmedPasses++;
                        effectWarmed = true;
                    }
                    catch
                    {
                        // Custom vertex declarations or mod-specific required parameters can fail safely.
                        _skippedPasses++;
                    }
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

        if (PendingEffects.Count == 0 ||
            _warmedPasses >= MaxPassesToWarm ||
            _totalWarmupMs >= MaxTotalElapsedMs)
        {
            FinishWarmup(writeStamp: true, reason: "complete");
        }
    }

    private static void FinishWarmup(bool writeStamp, string reason)
    {
        _done = true;
        PendingEffects.Clear();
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
            $"[MobilePerfShaderWarmup] Done ({reason}): effects={_warmedEffects}, passes={_warmedPasses}, " +
            $"skipped={_skippedPasses}, frames={_warmupFrames}, time={_totalWarmupMs}ms.");
    }

    private static void CollectEffects()
    {
        var seen = new HashSet<Effect>(ReferenceEqualityComparer.Instance);

        void TryAdd(Effect? effect)
        {
            if (effect == null || effect.IsDisposed || seen.Count >= MaxEffectsToWarm)
            {
                return;
            }

            if (seen.Add(effect))
            {
                PendingEffects.Enqueue(effect);
            }
        }

        // 1. Core vanilla shaders on Main
        TryAdd(ReadEffectMember(typeof(Main), "pixelShader"));
        TryAdd(ReadEffectMember(typeof(Main), "tileShader"));
        TryAdd(ReadEffectMember(typeof(Main), "screenShader"));

        // 2. GameShaders (Armor, Hair, Misc)
        CollectShaderSet(GameShaders.Armor, TryAdd);
        CollectShaderSet(GameShaders.Hair, TryAdd);
        if (GameShaders.Misc != null)
        {
            foreach (MiscShaderData data in GameShaders.Misc.Values)
            {
                TryAdd(SafeGetShader(data));
            }
        }

        // 3. Filters.Scene screen shaders
        try
        {
            object? filterMap = Filters.Scene?.GetType().GetField("_effects", AnyFlags)?.GetValue(Filters.Scene);
            if (filterMap is IDictionary dict)
            {
                foreach (object? value in dict.Values)
                {
                    if (value is Filter filter)
                    {
                        TryAdd(SafeGetShader(filter.GetShader()));
                    }
                }
            }
        }
        catch
        {
            // Ignore reflection differences across tML versions.
        }

        // 4. Loaded mod Asset<Effect> instances (Calamity, Luminance, NoxusBoss, Thorium, etc.)
        try
        {
            FieldInfo? assetsField = typeof(AssetRepository).GetField("_assets", AnyFlags);
            if (assetsField != null && ModLoader.Mods != null)
            {
                foreach (Mod mod in ModLoader.Mods)
                {
                    if (seen.Count >= MaxEffectsToWarm)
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
                            if (seen.Count >= MaxEffectsToWarm)
                            {
                                break;
                            }

                            if (entry is Asset<Effect> { IsLoaded: true } effectAsset)
                            {
                                TryAdd(effectAsset.Value);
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

    private static string ComputeEnvironmentStamp()
    {
        var sb = new StringBuilder(256);
        sb.Append("v1|");
        sb.Append(Environment.GetEnvironmentVariable("TML_LAUNCHER_VERSION") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("FNA3D_OPENGL_DRIVER") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("FNA3D_OPENGL_LIBRARY") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("SDL_GPU_DRIVER") ?? string.Empty).Append('|');
        sb.Append(Environment.GetEnvironmentVariable("VULKAN_PTR") ?? string.Empty).Append('|');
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

    private static bool StampMatches(string path, string expected)
    {
        try
        {
            return File.Exists(path) &&
                string.Equals(File.ReadAllText(path).Trim(), expected, StringComparison.OrdinalIgnoreCase);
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

    private static void ResetState()
    {
        _done = true;
        _collected = false;
        _pendingStampPath = null;
        _pendingStampValue = null;
        _warmedEffects = 0;
        _warmedPasses = 0;
        _skippedPasses = 0;
        _warmupFrames = 0;
        _totalWarmupMs = 0;
        PendingEffects.Clear();
        DisposeGpuScratch();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
