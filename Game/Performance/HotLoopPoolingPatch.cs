using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using ReLogic.Threading;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.GameInput;
using Terraria.Graphics.Light;
using Terraria.ModLoader;
using Terraria.Utilities;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Profile-guided hot-loop allocation, syscall, and reflection eliminations:
/// caches repeated controls asset/reflection queries, pools per-frame tile/wall
/// <see cref="Stopwatch"/> and <see cref="DepthStencilState"/> allocations (guarded by
/// <see cref="IlConflictGuard"/>), span-caches <c>Main.DrawFPS</c> formatting, and
/// optionally accelerates <see cref="LightMap.BlurLine"/> with <see cref="Vector128{T}"/> SIMD.
/// </summary>
public static class HotLoopPoolingPatch
{
    private const long UiTextureAvailableCacheMs = 5000;
    private const float LightBlurThreshold = 0.0185f;
    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate bool BoolOrig();
    private delegate bool BoolHook(BoolOrig orig);
    private delegate object? StaticObjOrig();
    private delegate object? StaticObjHook(StaticObjOrig orig);
    private delegate void DrawFpsOrig(Main main);
    private delegate void DrawFpsHook(DrawFpsOrig orig, Main main);
    private delegate void DrawRainOrig(Main main);
    private delegate void DrawRainHook(DrawRainOrig orig, Main main);

    private sealed class BlurPassWork
    {
        public Vector3[] Colors = Array.Empty<Vector3>();
        public LightMaskMode[] Mask = Array.Empty<LightMaskMode>();
        public int Width;
        public int Height;
        public int NonVisiblePadding;
        public float AirDecayScalar;
        public float SolidDecayScalar;
        public Vector3 WaterDecayScalar;
        public Vector3 HoneyDecayScalar;
        public Vector128<float> AirDecay;
        public Vector128<float> SolidDecay;
        public Vector128<float> WaterDecay;
        public Vector128<float> HoneyDecay;
        public FastRandom Random;
    }

    private static BlurPassWork? _pooledBlurWork = new();
    private static readonly ParallelForAction BlurColumnsAction = BlurColumnsRange;
    private static readonly ParallelForAction BlurRowsAction = BlurRowsRange;

    private static readonly Vector128<float> MinLightVec = Vector128.Create(LightBlurThreshold);

    private static readonly Stopwatch TileDrawStopwatch = new();
    private static readonly Stopwatch WallDrawStopwatch = new();
    private static readonly Stopwatch DrawBlackStopwatch = new();

    private static long _uiTextureAvailableExpiresAt;
    private static bool _uiTextureAvailableCached;

    private static Func<object?>? _recipeBrowserGetter;
    private static Type? _cachedCalamityPlayerType;
    private static int _cachedCalamityPlayerIndex = -1;

    private static int _lastFpsValue = int.MinValue;
    private static int _lastLiquidCount = int.MinValue;
    private static int _lastGfxQualityPercent = int.MinValue;
    private static string? _lastDebugWords;
    private static string _cachedFpsText = string.Empty;

    private static Func<LightMap, Vector3[]>? _getLightColors;
    private static Func<LightMap, LightMaskMode[]>? _getLightMask;
    private static Func<LightMap, FastRandom>? _getLightRandom;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling && !config.SimdLightBlur)
        {
            ResetState();
            return created;
        }

        ResetState();

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.hotloop", priority: 900);
            int controlsOptimized = 0;
            int ilOptimizations = 0;
            bool simdActive = false;

            if (config.HotLoopPooling)
            {
                if (TryInstallUiTextureAvailableCache(created, hookOrder))
                {
                    controlsOptimized++;
                }

                if (TryInstallRecipeBrowserGetter(created, hookOrder))
                {
                    controlsOptimized++;
                }

                if (TryInstallCalamityPlayerFastLookup(created, hookOrder))
                {
                    controlsOptimized++;
                }

                GuardedHookResult tileSwResult = IlConflictGuard.TryInstallILHook(
                    "HotLoopPooling.TileDrawingStopwatch",
                    PerfPatchManager.Method(
                        typeof(TileDrawing),
                        nameof(TileDrawing.Draw),
                        typeof(bool), typeof(bool), typeof(bool), typeof(int)),
                    TryApplyTileDrawStopwatchPool,
                    config: hookOrder);
                if (tileSwResult.Hook is not null)
                {
                    created.Add(tileSwResult.Hook);
                    ilOptimizations++;
                }

                var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.hotloop.end", priority: null);
                GuardedHookResult wallSwResult = IlConflictGuard.TryInstallILHook(
                    "HotLoopPooling.WallDrawingStopwatch",
                    PerfPatchManager.Method(typeof(WallDrawing), nameof(WallDrawing.DrawWalls)),
                    TryApplyWallDrawStopwatchPool,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (wallSwResult.Hook is not null)
                {
                    created.Add(wallSwResult.Hook);
                    ilOptimizations++;
                }

                GuardedHookResult drawBlackSwResult = IlConflictGuard.TryInstallILHook(
                    "HotLoopPooling.DrawBlackStopwatch",
                    typeof(Main).GetMethod("DrawBlack", AnyFlags, null, new[] { typeof(bool) }, null),
                    TryApplyDrawBlackStopwatchPool,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (drawBlackSwResult.Hook is not null)
                {
                    created.Add(drawBlackSwResult.Hook);
                    ilOptimizations++;
                }

                GuardedHookResult renderWallsDepthResult = IlConflictGuard.TryInstallILHook(
                    "HotLoopPooling.RenderWallsDepthState",
                    PerfPatchManager.Method(typeof(Main), "RenderWalls"),
                    TryApplyRenderWallsDepthStateCache,
                    config: hookOrder);
                if (renderWallsDepthResult.Hook is not null)
                {
                    created.Add(renderWallsDepthResult.Hook);
                    ilOptimizations++;
                }

                GuardedHookResult renderBlackDepthResult = IlConflictGuard.TryInstallILHook(
                    "HotLoopPooling.RenderBlackDepthState",
                    PerfPatchManager.Method(typeof(Main), "RenderBlack"),
                    TryApplyRenderWallsDepthStateCache,
                    config: hookOrder);
                if (renderBlackDepthResult.Hook is not null)
                {
                    created.Add(renderBlackDepthResult.Hook);
                    ilOptimizations++;
                }

                created.Add(new Hook(
                    PerfPatchManager.Method(typeof(Main), "DrawFPS"),
                    (DrawFpsHook)OnDrawFPS,
                    hookOrder));

                MethodInfo? drawRainMethod = typeof(Main).GetMethod("DrawRain", AnyFlags, null, Type.EmptyTypes, null);
                if (drawRainMethod is not null)
                {
                    IlInspectionResult rainInspection = IlConflictGuard.Inspect(drawRainMethod);
                    if (!rainInspection.HasExternalILHooks && !rainInspection.HasExternalDetours)
                    {
                        created.Add(new Hook(drawRainMethod, (DrawRainHook)OnDrawRain, hookOrder));
                        ilOptimizations++;
                    }
                }
            }

            if (config.SimdLightBlur && TryEnsureLightMapAccessors())
            {
                // Install as EndOfChain ILHooks so mod On_LightMap.BlurPass/Clear detours (e.g.
                // NoxusBoss custom lighting) execute around our SIMD implementation instead of
                // being bypassed by an outer detour.
                MethodInfo lightClear = PerfPatchManager.Method(typeof(LightMap), nameof(LightMap.Clear));
                GuardedHookResult clearRes = IlConflictGuard.TryInstallILHook(
                    "HotLoopPooling.LightMapClearFast",
                    lightClear,
                    TryApplyLightMapClearFast,
                    config: hookOrder);
                if (clearRes.Hook is not null)
                {
                    created.Add(clearRes.Hook);
                }

                MethodInfo lightBlur = PerfPatchManager.Method(typeof(LightMap), "BlurPass");
                GuardedHookResult blurRes = IlConflictGuard.TryInstallILHook(
                    "HotLoopPooling.LightMapBlurPassSimd",
                    lightBlur,
                    TryApplyLightMapBlurPassSimd,
                    config: hookOrder);
                if (blurRes.Hook is not null)
                {
                    created.Add(blurRes.Hook);
                    simdActive = true;
                }
            }

            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfHotLoop] Active: hotLoopPool={(config.HotLoopPooling ? "on" : "off")} " +
                $"(controls={controlsOptimized}, il={ilOptimizations}), " +
                $"simdLight={(simdActive ? (Vector128.IsHardwareAccelerated ? "on:vector128-hw" : "on:vector128-sw") : "off")}.");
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

    internal static Stopwatch GetTileDrawStopwatch()
    {
        TileDrawStopwatch.Reset();
        return TileDrawStopwatch;
    }

    internal static Stopwatch GetWallDrawStopwatch()
    {
        WallDrawStopwatch.Reset();
        return WallDrawStopwatch;
    }

    internal static Stopwatch GetDrawBlackStopwatch()
    {
        DrawBlackStopwatch.Reset();
        return DrawBlackStopwatch;
    }

    internal static DepthStencilState GetDepthEnabledState() => DepthStencilState.Default;

    internal static string FormatFpsReadout(int frameRate, int totalLiquids, int gfxQualityPercent, string? debugWords)
    {
        if (frameRate == _lastFpsValue &&
            totalLiquids == _lastLiquidCount &&
            gfxQualityPercent == _lastGfxQualityPercent &&
            string.Equals(debugWords, _lastDebugWords, StringComparison.Ordinal))
        {
            return _cachedFpsText;
        }

        Span<char> buffer = stackalloc char[128];
        int pos = 0;

        if (frameRate.TryFormat(buffer, out int written))
        {
            pos += written;
        }

        AppendLiteral(buffer, ref pos, " (");
        if (totalLiquids.TryFormat(buffer[pos..], out written))
        {
            pos += written;
        }

        AppendLiteral(buffer, ref pos, ") (");
        if (gfxQualityPercent.TryFormat(buffer[pos..], out written))
        {
            pos += written;
        }

        AppendLiteral(buffer, ref pos, "%) ");

        string formatted;
        if (string.IsNullOrEmpty(debugWords))
        {
            formatted = new string(buffer[..pos]);
        }
        else if (pos + debugWords.Length <= buffer.Length)
        {
            debugWords.AsSpan().CopyTo(buffer[pos..]);
            formatted = new string(buffer[..(pos + debugWords.Length)]);
        }
        else
        {
            formatted = string.Concat(buffer[..pos], debugWords);
        }

        _lastFpsValue = frameRate;
        _lastLiquidCount = totalLiquids;
        _lastGfxQualityPercent = gfxQualityPercent;
        _lastDebugWords = debugWords;
        _cachedFpsText = formatted;
        return formatted;
    }

    internal static bool TryApplyTileDrawStopwatchPool(ILContext il) =>
        TryReplaceStopwatchCtor(il, PerfPatchManager.Method(typeof(HotLoopPoolingPatch), nameof(GetTileDrawStopwatch)));

    internal static bool TryApplyWallDrawStopwatchPool(ILContext il) =>
        TryReplaceStopwatchCtor(il, PerfPatchManager.Method(typeof(HotLoopPoolingPatch), nameof(GetWallDrawStopwatch)));

    internal static bool TryApplyDrawBlackStopwatchPool(ILContext il) =>
        TryReplaceStopwatchCtor(il, PerfPatchManager.Method(typeof(HotLoopPoolingPatch), nameof(GetDrawBlackStopwatch)));

    private static void OnDrawRain(DrawRainOrig orig, Main main)
    {
        bool shouldUpdate = main.IsActive || Main.netMode != 0;
        Rain[]? rains = Main.rain;
        Texture2D? rainTexture = TextureAssets.Rain?.Value;
        SpriteBatch? sb = Main.spriteBatch;
        if (rains is null || rainTexture is null || sb is null)
        {
            orig(main);
            return;
        }

        int count = Math.Min(Main.maxRain, rains.Length);
        Vector2 screenPos = Main.screenPosition;
        Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
        float padX = (zoom.X > 0.05f && zoom.X < 1f)
            ? (Main.screenWidth * (1f / zoom.X - 1f) * 0.5f + 64f)
            : 64f;
        float padY = (zoom.Y > 0.05f && zoom.Y < 1f)
            ? (Main.screenHeight * (1f / zoom.Y - 1f) * 0.5f + 64f)
            : 64f;
        float minX = screenPos.X - padX;
        float maxX = screenPos.X + Main.screenWidth + padX;
        float minY = screenPos.Y - padY;
        float maxY = screenPos.Y + Main.screenHeight + padY;

        float shimmer = Main.shimmerAlpha;
        bool hasShimmer = shimmer > 0f;
        float shimmerScale = 1f - shimmer;
        Rectangle source = new Rectangle(0, 0, 2, 40);
        Vector2 zero = Vector2.Zero;
        WaterStylesLoader? waterStylesLoader = null;
        int lastWaterStyle = -1;
        Texture2D? lastModRainTexture = null;

        for (int i = 0; i < count; i++)
        {
            Rain rain = rains[i];
            if (!rain.active)
            {
                continue;
            }

            float rx = rain.position.X;
            float ry = rain.position.Y;
            if (rx >= minX && rx <= maxX && ry >= minY && ry <= maxY)
            {
                Texture2D? drawTexture = rainTexture;
                if (rain.waterStyle >= 15)
                {
                    if (rain.waterStyle != lastWaterStyle)
                    {
                        waterStylesLoader ??= LoaderManager.Get<WaterStylesLoader>();
                        lastWaterStyle = rain.waterStyle;
                        lastModRainTexture = waterStylesLoader?.Get(rain.waterStyle)?.GetRainTexture()?.Value;
                    }
                    drawTexture = lastModRainTexture;
                }

                if (drawTexture is not null)
                {
                    source.X = rain.type * 4;
                    Color color = Lighting.GetColor((int)(rx + 4f) >> 4, (int)(ry + 4f) >> 4) * 0.85f;
                    if (hasShimmer)
                    {
                        color *= shimmerScale;
                    }

                    sb.Draw(drawTexture, rain.position - screenPos, source, color, rain.rotation, zero, rain.scale, SpriteEffects.None, 0f);
                }
            }

            if (shouldUpdate)
            {
                rain.Update();
            }
        }

        TimeLogger.DetailedDrawTime(23);
    }

    internal static bool TryApplyRenderWallsDepthStateCache(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchNewobj(typeof(DepthStencilState)),
                i => i.OpCode == CecilOpCodes.Dup,
                i => i.MatchLdcI4(1),
                i => i.MatchCallvirt(typeof(DepthStencilState), "set_DepthBufferEnable")))
        {
            return false;
        }

        // Replace `new DepthStencilState { DepthBufferEnable = true }` while keeping
        // any branch labels pointing at the first instruction intact.
        cursor.Next!.OpCode = CecilOpCodes.Call;
        cursor.Next.Operand = il.Import(PerfPatchManager.Method(typeof(HotLoopPoolingPatch), nameof(GetDepthEnabledState)));
        cursor.Index++;
        cursor.RemoveRange(3);
        return true;
    }

    internal static void BlurLineSimd(
        Vector3[] colors,
        LightMaskMode[] mask,
        int startIndex,
        int endIndex,
        int stride,
        Vector128<float> airVec,
        Vector128<float> solidVec,
        Vector128<float> waterVec,
        Vector128<float> honeyVec,
        FastRandom random)
    {
        ref Vector3 colorsRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref LightMaskMode maskRef = ref MemoryMarshal.GetArrayDataReference(mask);
        int lastSafeSimdIndex = colors.Length - 2;

        Vector128<float> light = Vector128<float>.Zero;
        int stopIndex = endIndex + stride;

        // Branchless ARM64-friendly recurrence (no ExtractMostSignificantBits NEON->GPR stalls):
        // inactive lanes are zeroed immediately so 0 * decay stays 0 without tracking an active mask.
        for (int i = startIndex; i != stopIndex; i += stride)
        {
            ref Vector3 col = ref Unsafe.Add(ref colorsRef, i);
            Vector128<float> tileColor = i <= lastSafeSimdIndex
                ? Unsafe.As<Vector3, Vector128<float>>(ref col)
                : Vector128.Create(col.X, col.Y, col.Z, 0f);

            light = Vector128.Max(light, tileColor);
            Vector128<float> keep = Vector128.GreaterThanOrEqual(light, MinLightVec);
            Vector128<float> updated = Vector128.ConditionalSelect(keep, light, tileColor);

            Unsafe.As<Vector3, Vector64<float>>(ref col) = updated.GetLower();
            col.Z = updated.GetElement(2);

            light = Vector128.BitwiseAnd(light, keep);

            switch (Unsafe.Add(ref maskRef, i))
            {
                case LightMaskMode.None:
                    light = Vector128.Multiply(light, airVec);
                    break;
                case LightMaskMode.Solid:
                    light = Vector128.Multiply(light, solidVec);
                    break;
                case LightMaskMode.Water:
                    {
                        float shimmer = random.WithModifier((ulong)i).Next(98, 100) / 100f;
                        light = Vector128.Multiply(light, Vector128.Multiply(waterVec, Vector128.Create(shimmer)));
                        break;
                    }
                case LightMaskMode.Honey:
                    light = Vector128.Multiply(light, honeyVec);
                    break;
            }
        }
    }

    internal static void BlurFourRowsSimd(
        Vector3[] colors,
        LightMaskMode[] mask,
        int startIndex,
        int endIndex,
        int stride,
        Vector128<float> airVec,
        Vector128<float> solidVec,
        float airScalar,
        float solidScalar,
        Vector3 waterScalar,
        Vector3 honeyScalar,
        FastRandom random)
    {
        ref Vector3 colorsRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref LightMaskMode maskRef = ref MemoryMarshal.GetArrayDataReference(mask);

        Vector128<float> lightR = Vector128<float>.Zero;
        Vector128<float> lightG = Vector128<float>.Zero;
        Vector128<float> lightB = Vector128<float>.Zero;
        int stopIndex = endIndex + stride;

        // LightMap is column-major (idx = x * height + y), so 4 adjacent rows at column x
        // occupy 48 contiguous bytes (a single L1 cache line) and fill all 4 NEON lanes.
        if (AdvSimd.Arm64.IsSupported)
        {
            unsafe
            {
                fixed (Vector3* pColors = colors)
                {
                    for (int idx = startIndex; idx != stopIndex; idx += stride)
                    {
                        float* p = (float*)(pColors + idx);
                        (Vector128<float> tileR, Vector128<float> tileG, Vector128<float> tileB) =
                            AdvSimd.Arm64.Load3xVector128AndUnzip(p);

                        lightR = Vector128.Max(lightR, tileR);
                        Vector128<float> keepR = Vector128.GreaterThanOrEqual(lightR, MinLightVec);
                        Vector128<float> outR = Vector128.ConditionalSelect(keepR, lightR, tileR);
                        lightR = Vector128.BitwiseAnd(lightR, keepR);

                        lightG = Vector128.Max(lightG, tileG);
                        Vector128<float> keepG = Vector128.GreaterThanOrEqual(lightG, MinLightVec);
                        Vector128<float> outG = Vector128.ConditionalSelect(keepG, lightG, tileG);
                        lightG = Vector128.BitwiseAnd(lightG, keepG);

                        lightB = Vector128.Max(lightB, tileB);
                        Vector128<float> keepB = Vector128.GreaterThanOrEqual(lightB, MinLightVec);
                        Vector128<float> outB = Vector128.ConditionalSelect(keepB, lightB, tileB);
                        lightB = Vector128.BitwiseAnd(lightB, keepB);

                        AdvSimd.Arm64.StoreVectorAndZip(p, (outR, outG, outB));

                        ref LightMaskMode m0 = ref Unsafe.Add(ref maskRef, idx);
                        uint mask4 = Unsafe.As<LightMaskMode, uint>(ref m0);
                        if (mask4 == 0u)
                        {
                            lightR = Vector128.Multiply(lightR, airVec);
                            lightG = Vector128.Multiply(lightG, airVec);
                            lightB = Vector128.Multiply(lightB, airVec);
                        }
                        else if (mask4 == 0x01010101u)
                        {
                            lightR = Vector128.Multiply(lightR, solidVec);
                            lightG = Vector128.Multiply(lightG, solidVec);
                            lightB = Vector128.Multiply(lightB, solidVec);
                        }
                        else
                        {
                            ResolveRowMaskDecay(m0, idx, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR0, out float dG0, out float dB0);
                            ResolveRowMaskDecay(Unsafe.Add(ref m0, 1), idx + 1, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR1, out float dG1, out float dB1);
                            ResolveRowMaskDecay(Unsafe.Add(ref m0, 2), idx + 2, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR2, out float dG2, out float dB2);
                            ResolveRowMaskDecay(Unsafe.Add(ref m0, 3), idx + 3, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR3, out float dG3, out float dB3);
                            lightR = Vector128.Multiply(lightR, Vector128.Create(dR0, dR1, dR2, dR3));
                            lightG = Vector128.Multiply(lightG, Vector128.Create(dG0, dG1, dG2, dG3));
                            lightB = Vector128.Multiply(lightB, Vector128.Create(dB0, dB1, dB2, dB3));
                        }
                    }
                }
            }

            return;
        }

        for (int idx = startIndex; idx != stopIndex; idx += stride)
        {
            ref Vector3 c0 = ref Unsafe.Add(ref colorsRef, idx);
            ref Vector3 c1 = ref Unsafe.Add(ref c0, 1);
            ref Vector3 c2 = ref Unsafe.Add(ref c0, 2);
            ref Vector3 c3 = ref Unsafe.Add(ref c0, 3);

            Vector128<float> tileR = Vector128.Create(c0.X, c1.X, c2.X, c3.X);
            Vector128<float> tileG = Vector128.Create(c0.Y, c1.Y, c2.Y, c3.Y);
            Vector128<float> tileB = Vector128.Create(c0.Z, c1.Z, c2.Z, c3.Z);

            lightR = Vector128.Max(lightR, tileR);
            Vector128<float> keepR = Vector128.GreaterThanOrEqual(lightR, MinLightVec);
            Vector128<float> outR = Vector128.ConditionalSelect(keepR, lightR, tileR);
            lightR = Vector128.BitwiseAnd(lightR, keepR);

            lightG = Vector128.Max(lightG, tileG);
            Vector128<float> keepG = Vector128.GreaterThanOrEqual(lightG, MinLightVec);
            Vector128<float> outG = Vector128.ConditionalSelect(keepG, lightG, tileG);
            lightG = Vector128.BitwiseAnd(lightG, keepG);

            lightB = Vector128.Max(lightB, tileB);
            Vector128<float> keepB = Vector128.GreaterThanOrEqual(lightB, MinLightVec);
            Vector128<float> outB = Vector128.ConditionalSelect(keepB, lightB, tileB);
            lightB = Vector128.BitwiseAnd(lightB, keepB);

            c0.X = outR.GetElement(0);
            c0.Y = outG.GetElement(0);
            c0.Z = outB.GetElement(0);
            c1.X = outR.GetElement(1);
            c1.Y = outG.GetElement(1);
            c1.Z = outB.GetElement(1);
            c2.X = outR.GetElement(2);
            c2.Y = outG.GetElement(2);
            c2.Z = outB.GetElement(2);
            c3.X = outR.GetElement(3);
            c3.Y = outG.GetElement(3);
            c3.Z = outB.GetElement(3);

            ref LightMaskMode m0 = ref Unsafe.Add(ref maskRef, idx);
            uint mask4 = Unsafe.As<LightMaskMode, uint>(ref m0);
            if (mask4 == 0u)
            {
                lightR = Vector128.Multiply(lightR, airVec);
                lightG = Vector128.Multiply(lightG, airVec);
                lightB = Vector128.Multiply(lightB, airVec);
            }
            else if (mask4 == 0x01010101u)
            {
                lightR = Vector128.Multiply(lightR, solidVec);
                lightG = Vector128.Multiply(lightG, solidVec);
                lightB = Vector128.Multiply(lightB, solidVec);
            }
            else
            {
                ResolveRowMaskDecay(m0, idx, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR0, out float dG0, out float dB0);
                ResolveRowMaskDecay(Unsafe.Add(ref m0, 1), idx + 1, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR1, out float dG1, out float dB1);
                ResolveRowMaskDecay(Unsafe.Add(ref m0, 2), idx + 2, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR2, out float dG2, out float dB2);
                ResolveRowMaskDecay(Unsafe.Add(ref m0, 3), idx + 3, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR3, out float dG3, out float dB3);
                lightR = Vector128.Multiply(lightR, Vector128.Create(dR0, dR1, dR2, dR3));
                lightG = Vector128.Multiply(lightG, Vector128.Create(dG0, dG1, dG2, dG3));
                lightB = Vector128.Multiply(lightB, Vector128.Create(dB0, dB1, dB2, dB3));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ResolveRowMaskDecay(
        LightMaskMode mode,
        int index,
        float airScalar,
        float solidScalar,
        Vector3 waterScalar,
        Vector3 honeyScalar,
        FastRandom random,
        out float r,
        out float g,
        out float b)
    {
        switch (mode)
        {
            case LightMaskMode.None:
                r = g = b = airScalar;
                return;
            case LightMaskMode.Solid:
                r = g = b = solidScalar;
                return;
            case LightMaskMode.Water:
                {
                    float shimmer = random.WithModifier((ulong)index).Next(98, 100) / 100f;
                    r = waterScalar.X * shimmer;
                    g = waterScalar.Y * shimmer;
                    b = waterScalar.Z * shimmer;
                    return;
                }
            case LightMaskMode.Honey:
                r = honeyScalar.X;
                g = honeyScalar.Y;
                b = honeyScalar.Z;
                return;
            default:
                r = g = b = 1f;
                return;
        }
    }

    private static void BlurColumnsRange(int start, int end, object context)
    {
        var work = (BlurPassWork)context;
        int height = work.Height;
        int pad = work.NonVisiblePadding;
        int forwardEndOffset = height - 1 - pad;
        int reverseStartOffset = height - 1;

        int x = start;
        for (; x <= end - 4; x += 4)
        {
            int col0 = x * height;
            BlurFourColumnsSimd(
                work.Colors,
                work.Mask,
                col0,
                height,
                0,
                forwardEndOffset,
                1,
                work.AirDecayScalar,
                work.SolidDecayScalar,
                work.WaterDecayScalar,
                work.HoneyDecayScalar,
                work.Random);
            BlurFourColumnsSimd(
                work.Colors,
                work.Mask,
                col0,
                height,
                reverseStartOffset,
                pad,
                -1,
                work.AirDecayScalar,
                work.SolidDecayScalar,
                work.WaterDecayScalar,
                work.HoneyDecayScalar,
                work.Random);
        }

        for (; x < end; x++)
        {
            int colBase = x * height;
            BlurLineSimd(
                work.Colors,
                work.Mask,
                colBase,
                colBase + forwardEndOffset,
                1,
                work.AirDecay,
                work.SolidDecay,
                work.WaterDecay,
                work.HoneyDecay,
                work.Random);
            BlurLineSimd(
                work.Colors,
                work.Mask,
                colBase + reverseStartOffset,
                colBase + pad,
                -1,
                work.AirDecay,
                work.SolidDecay,
                work.WaterDecay,
                work.HoneyDecay,
                work.Random);
        }
    }

    private static void BlurFourColumnsSimd(
        Vector3[] colors,
        LightMaskMode[] mask,
        int baseCol0,
        int height,
        int startY,
        int endY,
        int stepY,
        float airScalar,
        float solidScalar,
        Vector3 waterScalar,
        Vector3 honeyScalar,
        FastRandom random)
    {
        Vector128<float> lightR = Vector128<float>.Zero;
        Vector128<float> lightG = Vector128<float>.Zero;
        Vector128<float> lightB = Vector128<float>.Zero;
        Vector128<float> airVec = Vector128.Create(airScalar);
        Vector128<float> solidVec = Vector128.Create(solidScalar);

        ref Vector3 colorsRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref LightMaskMode maskRef = ref MemoryMarshal.GetArrayDataReference(mask);
        int c0Base = baseCol0;
        int c1Base = baseCol0 + height;
        int c2Base = c1Base + height;
        int c3Base = c2Base + height;
        int stopY = endY + stepY;

        for (int y = startY; y != stopY; y += stepY)
        {
            int i0 = c0Base + y;
            int i1 = c1Base + y;
            int i2 = c2Base + y;
            int i3 = c3Base + y;

            ref Vector3 v0 = ref Unsafe.Add(ref colorsRef, i0);
            ref Vector3 v1 = ref Unsafe.Add(ref colorsRef, i1);
            ref Vector3 v2 = ref Unsafe.Add(ref colorsRef, i2);
            ref Vector3 v3 = ref Unsafe.Add(ref colorsRef, i3);

            Vector128<float> tileR = Vector128.Create(v0.X, v1.X, v2.X, v3.X);
            Vector128<float> tileG = Vector128.Create(v0.Y, v1.Y, v2.Y, v3.Y);
            Vector128<float> tileB = Vector128.Create(v0.Z, v1.Z, v2.Z, v3.Z);

            lightR = Vector128.Max(lightR, tileR);
            Vector128<float> keepR = Vector128.GreaterThanOrEqual(lightR, MinLightVec);
            Vector128<float> outR = Vector128.ConditionalSelect(keepR, lightR, tileR);
            lightR = Vector128.BitwiseAnd(lightR, keepR);

            lightG = Vector128.Max(lightG, tileG);
            Vector128<float> keepG = Vector128.GreaterThanOrEqual(lightG, MinLightVec);
            Vector128<float> outG = Vector128.ConditionalSelect(keepG, lightG, tileG);
            lightG = Vector128.BitwiseAnd(lightG, keepG);

            lightB = Vector128.Max(lightB, tileB);
            Vector128<float> keepB = Vector128.GreaterThanOrEqual(lightB, MinLightVec);
            Vector128<float> outB = Vector128.ConditionalSelect(keepB, lightB, tileB);
            lightB = Vector128.BitwiseAnd(lightB, keepB);

            v0.X = outR.GetElement(0); v0.Y = outG.GetElement(0); v0.Z = outB.GetElement(0);
            v1.X = outR.GetElement(1); v1.Y = outG.GetElement(1); v1.Z = outB.GetElement(1);
            v2.X = outR.GetElement(2); v2.Y = outG.GetElement(2); v2.Z = outB.GetElement(2);
            v3.X = outR.GetElement(3); v3.Y = outG.GetElement(3); v3.Z = outB.GetElement(3);

            LightMaskMode m0 = Unsafe.Add(ref maskRef, i0);
            LightMaskMode m1 = Unsafe.Add(ref maskRef, i1);
            LightMaskMode m2 = Unsafe.Add(ref maskRef, i2);
            LightMaskMode m3 = Unsafe.Add(ref maskRef, i3);
            if (((int)m0 | (int)m1 | (int)m2 | (int)m3) == 0)
            {
                lightR = Vector128.Multiply(lightR, airVec);
                lightG = Vector128.Multiply(lightG, airVec);
                lightB = Vector128.Multiply(lightB, airVec);
            }
            else if (m0 == LightMaskMode.Solid && m1 == LightMaskMode.Solid && m2 == LightMaskMode.Solid && m3 == LightMaskMode.Solid)
            {
                lightR = Vector128.Multiply(lightR, solidVec);
                lightG = Vector128.Multiply(lightG, solidVec);
                lightB = Vector128.Multiply(lightB, solidVec);
            }
            else
            {
                ResolveRowMaskDecay(m0, i0, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR0, out float dG0, out float dB0);
                ResolveRowMaskDecay(m1, i1, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR1, out float dG1, out float dB1);
                ResolveRowMaskDecay(m2, i2, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR2, out float dG2, out float dB2);
                ResolveRowMaskDecay(m3, i3, airScalar, solidScalar, waterScalar, honeyScalar, random, out float dR3, out float dG3, out float dB3);
                lightR = Vector128.Multiply(lightR, Vector128.Create(dR0, dR1, dR2, dR3));
                lightG = Vector128.Multiply(lightG, Vector128.Create(dG0, dG1, dG2, dG3));
                lightB = Vector128.Multiply(lightB, Vector128.Create(dB0, dB1, dB2, dB3));
            }
        }
    }

    private static void BlurRowsRange(int start, int end, object context)
    {
        var work = (BlurPassWork)context;
        int width = work.Width;
        int height = work.Height;
        int pad = work.NonVisiblePadding;
        int forwardEndCol = (width - 1 - pad) * height;
        int reverseStartCol = (width - 1) * height;
        int reverseEndCol = pad * height;

        int y = start;
        // Strictly stay within [start, end) so parallel worker slices never overlap on all-big SoCs.
        for (; y <= end - 4; y += 4)
        {
            BlurFourRowsSimd(
                work.Colors,
                work.Mask,
                y,
                forwardEndCol + y,
                height,
                work.AirDecay,
                work.SolidDecay,
                work.AirDecayScalar,
                work.SolidDecayScalar,
                work.WaterDecayScalar,
                work.HoneyDecayScalar,
                work.Random);
            BlurFourRowsSimd(
                work.Colors,
                work.Mask,
                reverseStartCol + y,
                reverseEndCol + y,
                -height,
                work.AirDecay,
                work.SolidDecay,
                work.AirDecayScalar,
                work.SolidDecayScalar,
                work.WaterDecayScalar,
                work.HoneyDecayScalar,
                work.Random);
        }

        for (; y < end; y++)
        {
            BlurLineSimd(
                work.Colors,
                work.Mask,
                y,
                forwardEndCol + y,
                height,
                work.AirDecay,
                work.SolidDecay,
                work.WaterDecay,
                work.HoneyDecay,
                work.Random);
            BlurLineSimd(
                work.Colors,
                work.Mask,
                reverseStartCol + y,
                reverseEndCol + y,
                -height,
                work.AirDecay,
                work.SolidDecay,
                work.WaterDecay,
                work.HoneyDecay,
                work.Random);
        }
    }

    private static bool TryReplaceStopwatchCtor(ILContext il, MethodInfo replacement)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchNewobj(typeof(Stopwatch))))
        {
            return false;
        }

        cursor.Next!.OpCode = CecilOpCodes.Call;
        cursor.Next.Operand = il.Import(replacement);
        return true;
    }

    private static void OnDrawFPS(DrawFpsOrig orig, Main main)
    {
        if (!Main.showFrameRate)
        {
            return;
        }

        if (Main.spriteBatch is null || FontAssets.MouseText?.Value is null)
        {
            orig(main);
            return;
        }

        string text = FormatFpsReadout(
            Main.frameRate,
            Liquid.numLiquid + LiquidBuffer.numLiquidBuffer,
            (int)(Main.gfxQuality * 100f),
            Main.debugWords);

        int y = Main.gameMenu ? 4 : Main.screenHeight - 24;
        var position = new Vector2(4f, y);
        if (PlayerInput.SettingsForUI.ShowGamepadHints && !Main.gameMenu)
        {
            Vector2 measured = FontAssets.MouseText.Value.MeasureString(text);
            position.X = (Main.screenWidth - 4) - measured.X;
        }

        byte c = Main.mouseTextColor;
        Main.spriteBatch.DrawString(
            FontAssets.MouseText.Value,
            text,
            position,
            new Color(c, c, c, c),
            0f,
            Vector2.Zero,
            1f,
            SpriteEffects.None,
            0f);
    }

    private static bool TryApplyLightMapClearFast(ILContext il) =>
        TryEmitLightMapEarlyReturn(il, nameof(TryFastLightMapClear));

    private static bool TryApplyLightMapBlurPassSimd(ILContext il) =>
        TryEmitLightMapEarlyReturn(il, nameof(TrySimdLightMapBlurPass));

    private static bool TryEmitLightMapEarlyReturn(ILContext il, string helperName)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        MethodInfo? helper = typeof(HotLoopPoolingPatch).GetMethod(helperName, AnyFlags, null, new[] { typeof(LightMap) }, null);
        if (helper is null)
        {
            return false;
        }

        Mono.Cecil.Cil.Instruction first = il.Instrs[0];
        var cursor = new ILCursor(il);
        cursor.Emit(CecilOpCodes.Ldarg_0);
        cursor.Emit(CecilOpCodes.Call, il.Import(helper));
        cursor.Emit(CecilOpCodes.Brfalse, first);
        cursor.Emit(CecilOpCodes.Ret);
        return true;
    }

    private static bool TryFastLightMapClear(LightMap self)
    {
        Vector3[]? colors = _getLightColors?.Invoke(self);
        LightMaskMode[]? mask = _getLightMask?.Invoke(self);
        if (colors is null || mask is null)
        {
            return false;
        }

        Array.Clear(colors, 0, colors.Length);
        Array.Clear(mask, 0, mask.Length);
        return true;
    }

    private static bool TrySimdLightMapBlurPass(LightMap self)
    {
        Vector3[]? colors = _getLightColors?.Invoke(self);
        LightMaskMode[]? mask = _getLightMask?.Invoke(self);
        int width = self.Width;
        int height = self.Height;
        int pad = self.NonVisiblePadding;

        if (colors is null || mask is null || _getLightRandom is null ||
            width <= 0 || height <= 0 ||
            pad < 0 || pad >= width || pad >= height ||
            width * height > colors.Length || colors.Length != mask.Length)
        {
            return false;
        }

        float air = self.LightDecayThroughAir;
        float solid = self.LightDecayThroughSolid;
        Vector3 water = self.LightDecayThroughWater;
        Vector3 honey = self.LightDecayThroughHoney;
        BlurPassWork work = Interlocked.Exchange(ref _pooledBlurWork, null) ?? new BlurPassWork();
        work.Colors = colors;
        work.Mask = mask;
        work.Width = width;
        work.Height = height;
        work.NonVisiblePadding = pad;
        work.AirDecayScalar = air;
        work.SolidDecayScalar = solid;
        work.WaterDecayScalar = water;
        work.HoneyDecayScalar = honey;
        work.AirDecay = Vector128.Create(air);
        work.SolidDecay = Vector128.Create(solid);
        work.WaterDecay = Vector128.Create(water.X, water.Y, water.Z, 0f);
        work.HoneyDecay = Vector128.Create(honey.X, honey.Y, honey.Z, 0f);
        work.Random = _getLightRandom(self);

        try
        {
            ParallelAndLockPatch.For(0, width, BlurColumnsAction, work);
            ParallelAndLockPatch.For(0, height, BlurRowsAction, work);
            return true;
        }
        finally
        {
            work.Colors = Array.Empty<Vector3>();
            work.Mask = Array.Empty<LightMaskMode>();
            Interlocked.CompareExchange(ref _pooledBlurWork, work, null);
        }
    }

    private static BlurPassWork? _workerBlurWork = new();

    /// <summary>
    /// Runs a single NEON/Vector128 <see cref="LightMap"/> blur pass inline on the calling thread
    /// (used by the dedicated Wave 10 <c>tml-light-blur</c> worker so it never steals ThreadPool
    /// cores from the main render thread).
    /// </summary>
    internal static bool TrySimdLightMapBlurPassInline(LightMap self)
    {
        if (!TryEnsureLightMapAccessors())
        {
            return false;
        }

        Vector3[]? colors = _getLightColors?.Invoke(self);
        LightMaskMode[]? mask = _getLightMask?.Invoke(self);
        int width = self.Width;
        int height = self.Height;
        int pad = self.NonVisiblePadding;

        if (colors is null || mask is null || _getLightRandom is null ||
            width <= 0 || height <= 0 ||
            pad < 0 || pad >= width || pad >= height ||
            width * height > colors.Length || colors.Length != mask.Length)
        {
            return false;
        }

        float air = self.LightDecayThroughAir;
        float solid = self.LightDecayThroughSolid;
        Vector3 water = self.LightDecayThroughWater;
        Vector3 honey = self.LightDecayThroughHoney;
        BlurPassWork work = Interlocked.Exchange(ref _workerBlurWork, null) ?? new BlurPassWork();
        work.Colors = colors;
        work.Mask = mask;
        work.Width = width;
        work.Height = height;
        work.NonVisiblePadding = pad;
        work.AirDecayScalar = air;
        work.SolidDecayScalar = solid;
        work.WaterDecayScalar = water;
        work.HoneyDecayScalar = honey;
        work.AirDecay = Vector128.Create(air);
        work.SolidDecay = Vector128.Create(solid);
        work.WaterDecay = Vector128.Create(water.X, water.Y, water.Z, 0f);
        work.HoneyDecay = Vector128.Create(honey.X, honey.Y, honey.Z, 0f);
        work.Random = _getLightRandom(self);

        try
        {
            BlurColumnsRange(0, width, work);
            BlurRowsRange(0, height, work);
            return true;
        }
        finally
        {
            work.Colors = Array.Empty<Vector3>();
            work.Mask = Array.Empty<LightMaskMode>();
            Interlocked.CompareExchange(ref _workerBlurWork, work, null);
        }
    }

    private static bool TryInstallUiTextureAvailableCache(List<IDisposable> created, DetourConfig hookOrder)
    {
        Type? assetsType = FindLoadedType("MobileJoystick.UiTextureAssets");
        if (assetsType is null)
        {
            return false;
        }

        // Modern MobileLauncher.Gameplay already caches UiTextureAssets.Available in a
        // static readonly bool field; wrapping it in a MonoMod SyncProxy adds ~650ms overhead.
        FieldInfo? cachedField = assetsType.GetField("IsAvailable", AnyFlags);
        if (cachedField is not null && cachedField.IsStatic && cachedField.IsInitOnly && cachedField.FieldType == typeof(bool))
        {
            return false;
        }

        MethodInfo? getter = assetsType.GetMethod("get_Available", AnyFlags, null, Type.EmptyTypes, null);
        if (getter is null || getter.ReturnType != typeof(bool) || !getter.IsStatic)
        {
            return false;
        }

        created.Add(new Hook(getter, (BoolHook)OnUiTextureAssetsAvailable, hookOrder));
        return true;
    }

    private static bool OnUiTextureAssetsAvailable(BoolOrig orig)
    {
        long now = Environment.TickCount64;
        if (now < _uiTextureAvailableExpiresAt)
        {
            return _uiTextureAvailableCached;
        }

        bool value = orig();
        _uiTextureAvailableCached = value;
        _uiTextureAvailableExpiresAt = now + UiTextureAvailableCacheMs;
        return value;
    }

    private static bool TryInstallRecipeBrowserGetter(List<IDisposable> created, DetourConfig hookOrder)
    {
        Type? externalUiType = FindLoadedType("MobileJoystick.MobileExternalUiSystem");
        MethodInfo? getter = externalUiType?.GetMethod("get_RecipeBrowserRoot", AnyFlags, null, Type.EmptyTypes, null);
        FieldInfo? instanceFieldHolder = externalUiType?.GetField("recipeBrowserInstance", AnyFlags);
        if (getter is null || !getter.IsStatic || instanceFieldHolder is null)
        {
            return false;
        }

        if (instanceFieldHolder.GetValue(null) is not FieldInfo targetStaticField || !targetStaticField.IsStatic)
        {
            return false;
        }

        _recipeBrowserGetter = CreateStaticFieldGetter(targetStaticField);
        if (_recipeBrowserGetter is null)
        {
            return false;
        }

        created.Add(new Hook(getter, (StaticObjHook)OnGetRecipeBrowserRoot, hookOrder));
        return true;
    }

    private static object? OnGetRecipeBrowserRoot(StaticObjOrig orig) =>
        _recipeBrowserGetter is not null ? _recipeBrowserGetter() : orig();

    private static bool TryInstallCalamityPlayerFastLookup(List<IDisposable> created, DetourConfig hookOrder)
    {
        Type? calamityUiType = FindLoadedType("MobileJoystick.MobileCalamityUiSystem");
        MethodInfo? getter = calamityUiType?.GetMethod("get_CalamityPlayer", AnyFlags, null, Type.EmptyTypes, null);
        if (getter is null || !getter.IsStatic || getter.ReturnType != typeof(object))
        {
            return false;
        }

        created.Add(new Hook(getter, (StaticObjHook)OnGetCalamityPlayer, hookOrder));
        return true;
    }

    private static object? OnGetCalamityPlayer(StaticObjOrig orig)
    {
        Player? localPlayer = Main.LocalPlayer;
        if (localPlayer is null)
        {
            return null;
        }

        RefReadOnlyArray<ModPlayer> players = localPlayer.ModPlayers;
        Type? targetType = _cachedCalamityPlayerType;
        int cachedIndex = _cachedCalamityPlayerIndex;

        if (targetType is not null)
        {
            if ((uint)cachedIndex < (uint)players.Length && players[cachedIndex].GetType() == targetType)
            {
                return players[cachedIndex];
            }

            for (int i = 0; i < players.Length; i++)
            {
                if (players[i].GetType() == targetType)
                {
                    _cachedCalamityPlayerIndex = i;
                    return players[i];
                }
            }

            return null;
        }

        object? found = orig();
        if (found is not null)
        {
            Type foundType = found.GetType();
            _cachedCalamityPlayerType = foundType;
            for (int i = 0; i < players.Length; i++)
            {
                if (ReferenceEquals(players[i], found))
                {
                    _cachedCalamityPlayerIndex = i;
                    break;
                }
            }
        }

        return found;
    }

    private static bool TryEnsureLightMapAccessors()
    {
        if (_getLightColors is not null && _getLightMask is not null && _getLightRandom is not null)
        {
            return true;
        }

        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", AnyFlags);
        FieldInfo? maskField = typeof(LightMap).GetField("_mask", AnyFlags);
        FieldInfo? randomField = typeof(LightMap).GetField("_random", AnyFlags);
        if (colorsField is null || maskField is null || randomField is null)
        {
            return false;
        }

        _getLightColors = CreateInstanceFieldGetter<LightMap, Vector3[]>(colorsField);
        _getLightMask = CreateInstanceFieldGetter<LightMap, LightMaskMode[]>(maskField);
        _getLightRandom = CreateInstanceFieldGetter<LightMap, FastRandom>(randomField);
        return _getLightColors is not null && _getLightMask is not null && _getLightRandom is not null;
    }

    private static Type? FindLoadedType(string fullName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? type = assembly.GetType(fullName, throwOnError: false);
            if (type is not null)
            {
                return type;
            }
        }

        return null;
    }

    private static Func<object?>? CreateStaticFieldGetter(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"GetStatic_{field.DeclaringType?.Name}_{field.Name}",
                typeof(object),
                Type.EmptyTypes,
                field.DeclaringType ?? typeof(HotLoopPoolingPatch),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldsfld, field);
            if (field.FieldType.IsValueType)
            {
                il.Emit(EmitOpCodes.Box, field.FieldType);
            }

            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Func<object?>>();
        }
        catch
        {
            return null;
        }
    }

    internal static Func<TOwner, TField>? CreateInstanceFieldGetter<TOwner, TField>(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"GetField_{typeof(TOwner).Name}_{field.Name}",
                typeof(TField),
                new[] { typeof(TOwner) },
                typeof(TOwner),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldarg_0);
            il.Emit(EmitOpCodes.Ldfld, field);
            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Func<TOwner, TField>>();
        }
        catch
        {
            return null;
        }
    }

    private static void AppendLiteral(Span<char> buffer, ref int pos, ReadOnlySpan<char> literal)
    {
        if (pos + literal.Length <= buffer.Length)
        {
            literal.CopyTo(buffer[pos..]);
            pos += literal.Length;
        }
    }

    private static void ResetState()
    {
        _uiTextureAvailableExpiresAt = 0;
        _uiTextureAvailableCached = false;
        _recipeBrowserGetter = null;
        _cachedCalamityPlayerType = null;
        _cachedCalamityPlayerIndex = -1;
        _lastFpsValue = int.MinValue;
        _lastLiquidCount = int.MinValue;
        _lastGfxQualityPercent = int.MinValue;
        _lastDebugWords = null;
        _cachedFpsText = string.Empty;
        BlurPassWork? pooled = Volatile.Read(ref _pooledBlurWork);
        if (pooled is not null)
        {
            pooled.Colors = Array.Empty<Vector3>();
            pooled.Mask = Array.Empty<LightMaskMode>();
        }
        BlurPassWork? workerPooled = Volatile.Read(ref _workerBlurWork);
        if (workerPooled is not null)
        {
            workerPooled.Colors = Array.Empty<Vector3>();
            workerPooled.Mask = Array.Empty<LightMaskMode>();
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
