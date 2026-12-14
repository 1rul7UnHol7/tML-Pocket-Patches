using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics;
using Terraria.Graphics.Light;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates repeated <see cref="ILightingEngine"/> interface dispatch, rectangle containment
/// checks, and multi-lookup overhead in <see cref="Lighting.GetCornerColors"/>,
/// <see cref="Lighting.GetColor(int, int)"/>, <see cref="Lighting.GetColor(int, int, Color)"/>,
/// <see cref="Lighting.GetColorClamped"/>, <see cref="Lighting.GetColor(Point)"/>,
/// <see cref="Lighting.GetColor(Point, Color)"/>, <see cref="Lighting.Brightness"/>,
/// <see cref="Lighting.GetSubLight"/>, <see cref="Lighting.GetColor9Slice"/>, and
/// <see cref="Lighting.GetColor4Slice"/> when running the vanilla <see cref="LightingEngine"/>.
/// Uses JIT-inlined <see cref="UnsafeAccessorAttribute"/> field reads to stay live across
/// double-buffer <c>Present()</c> swaps and automatically falls back if any mod hooks
/// <see cref="LightingEngine.GetColor"/>, hooks an individual <see cref="Lighting"/> overload,
/// swaps the lighting engine, or changes lighting mode.
/// </summary>
internal static class LightingFastColorPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate Color GetColorOrig(int x, int y);
    private delegate Color GetColorHook(GetColorOrig orig, int x, int y);

    private delegate Color GetColorTintOrig(int x, int y, Color oldColor);
    private delegate Color GetColorTintHook(GetColorTintOrig orig, int x, int y, Color oldColor);

    private delegate Color GetColorPointOrig(Point tileCoords);
    private delegate Color GetColorPointHook(GetColorPointOrig orig, Point tileCoords);

    private delegate Color GetColorPointTintOrig(Point tileCoords, Color originalColor);
    private delegate Color GetColorPointTintHook(GetColorPointTintOrig orig, Point tileCoords, Color originalColor);

    private delegate float BrightnessOrig(int x, int y);
    private delegate float BrightnessHook(BrightnessOrig orig, int x, int y);

    private delegate Vector3 GetSubLightOrig(Vector2 position);
    private delegate Vector3 GetSubLightHook(GetSubLightOrig orig, Vector2 position);

    private delegate void GetCornerColorsOrig(int centerX, int centerY, out VertexColors vertices, float scale);
    private delegate void GetCornerColorsHook(GetCornerColorsOrig orig, int centerX, int centerY, out VertexColors vertices, float scale);

    private delegate void GetColor9SliceColorOrig(int centerX, int centerY, ref Color[] slices);
    private delegate void GetColor9SliceColorHook(GetColor9SliceColorOrig orig, int centerX, int centerY, ref Color[] slices);

    private delegate void GetColor9SliceVecOrig(int x, int y, ref Vector3[] slices);
    private delegate void GetColor9SliceVecHook(GetColor9SliceVecOrig orig, int x, int y, ref Vector3[] slices);

    private delegate void GetColor4SliceColorOrig(int centerX, int centerY, ref Color[] slices);
    private delegate void GetColor4SliceColorHook(GetColor4SliceColorOrig orig, int centerX, int centerY, ref Color[] slices);

    private delegate void GetColor4SliceVecOrig(int x, int y, ref Vector3[] slices);
    private delegate void GetColor4SliceVecHook(GetColor4SliceVecOrig orig, int x, int y, ref Vector3[] slices);

    private static LightingEngine? _newEngine;

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_activeEngine")]
    private static extern ref ILightingEngine ActiveEngineRef(Lighting unused);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLightMap")]
    private static extern ref LightMap ActiveLightMapRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeProcessedArea")]
    private static extern ref Rectangle ActiveProcessedAreaRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_colors")]
    private static extern ref Vector3[] LightMapColorsRef(LightMap map);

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
            MethodInfo? engineGetColor = typeof(LightingEngine).GetMethod(
                nameof(LightingEngine.GetColor),
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int) },
                null);
            if (engineGetColor is null || !IsUnhooked(engineGetColor))
            {
                Console.WriteLine("[MobilePerfLightLookup] Skipped (LightingEngine.GetColor unavailable or hooked by mod).");
                return created;
            }

            if (!TryVerifyFieldLayout())
            {
                Console.WriteLine("[MobilePerfLightLookup] Skipped (LightingEngine internals did not match).");
                return created;
            }

            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.lightlookup", priority: 900);
            int installed = 0;

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetCornerColors), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(VertexColors).MakeByRefType(), typeof(float) }, null),
                    (GetCornerColorsHook)OnGetCornerColors,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor), AnyFlags, null, new[] { typeof(int), typeof(int) }, null),
                    (GetColorHook)OnGetColor,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(Color) }, null),
                    (GetColorTintHook)OnGetColorWithTint,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColorClamped), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(Color) }, null),
                    (GetColorTintHook)OnGetColorClamped,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor), AnyFlags, null, new[] { typeof(Point) }, null),
                    (GetColorPointHook)OnGetColorPoint,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor), AnyFlags, null, new[] { typeof(Point), typeof(Color) }, null),
                    (GetColorPointTintHook)OnGetColorPointWithTint,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.Brightness), AnyFlags, null, new[] { typeof(int), typeof(int) }, null),
                    (BrightnessHook)OnBrightness,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetSubLight), AnyFlags, null, new[] { typeof(Vector2) }, null),
                    (GetSubLightHook)OnGetSubLight,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor9Slice), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(Color[]).MakeByRefType() }, null),
                    (GetColor9SliceColorHook)OnGetColor9SliceColor,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor9Slice), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(Vector3[]).MakeByRefType() }, null),
                    (GetColor9SliceVecHook)OnGetColor9SliceVec,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor4Slice), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(Color[]).MakeByRefType() }, null),
                    (GetColor4SliceColorHook)OnGetColor4SliceColor,
                    hookOrder))
            {
                installed++;
            }

            if (TryInstallHook(
                    created,
                    typeof(Lighting).GetMethod(nameof(Lighting.GetColor4Slice), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(Vector3[]).MakeByRefType() }, null),
                    (GetColor4SliceVecHook)OnGetColor4SliceVec,
                    hookOrder))
            {
                installed++;
            }

            if (installed > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine($"[MobilePerfLightLookup] Active: direct LightMap lookup hooks={installed}/12.");
            }
            else
            {
                ResetState();
            }

            return created;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            Console.WriteLine($"[MobilePerfLightLookup] Skipped ({ex.Message}).");
            return Array.Empty<IDisposable>();
        }
    }

    private static bool TryInstallHook(List<IDisposable> created, MethodInfo? target, Delegate hookDelegate, DetourConfig config)
    {
        if (target is null || !IsUnhooked(target))
        {
            return false;
        }

        created.Add(new Hook(target, hookDelegate, config));
        return true;
    }

    private static bool IsUnhooked(MethodInfo method)
    {
        IlInspectionResult inspection = IlConflictGuard.Inspect(method);
        return !inspection.HasExternalILHooks && !inspection.HasExternalDetours;
    }

    private static bool TryVerifyFieldLayout()
    {
        FieldInfo? newEngineField = typeof(Lighting).GetField("NewEngine", AnyFlags);
        FieldInfo? activeEngineField = typeof(Lighting).GetField("_activeEngine", AnyFlags);
        FieldInfo? activeLightMapField = typeof(LightingEngine).GetField("_activeLightMap", AnyFlags);
        FieldInfo? activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", AnyFlags);
        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", AnyFlags);

        if (newEngineField?.GetValue(null) is not LightingEngine newEngine ||
            activeEngineField is null || activeEngineField.FieldType != typeof(ILightingEngine) ||
            activeLightMapField is null || activeLightMapField.FieldType != typeof(LightMap) ||
            activeAreaField is null || activeAreaField.FieldType != typeof(Rectangle) ||
            colorsField is null || colorsField.FieldType != typeof(Vector3[]))
        {
            return false;
        }

        _newEngine = newEngine;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetActiveLightGrid(
        out Vector3[] colors,
        out int areaX,
        out int areaY,
        out int areaW,
        out int areaH,
        out int mapH)
    {
        LightingEngine? engine = _newEngine;
        if (engine is null ||
            !Lighting.UsingNewLighting ||
            !ReferenceEquals(ActiveEngineRef(null!), engine))
        {
            colors = null!;
            areaX = areaY = areaW = areaH = mapH = 0;
            return false;
        }

        LightMap map = ActiveLightMapRef(engine);
        if (map is null)
        {
            colors = null!;
            areaX = areaY = areaW = areaH = mapH = 0;
            return false;
        }

        ref Rectangle area = ref ActiveProcessedAreaRef(engine);
        Vector3[] rawColors = LightMapColorsRef(map);
        int h = map.Height;
        int w = area.Width;
        int ah = area.Height;
        if (rawColors is null || h <= 0 || w <= 0 || ah <= 0 || ah > h ||
            (long)(w - 1) * h + (ah - 1) >= rawColors.Length)
        {
            colors = null!;
            areaX = areaY = areaW = areaH = mapH = 0;
            return false;
        }

        colors = rawColors;
        areaX = area.X;
        areaY = area.Y;
        areaW = w;
        areaH = ah;
        mapH = h;
        return true;
    }

    private static readonly Vector128<float> VecZero = Vector128<float>.Zero;
    private static readonly Vector128<float> Vec255 = Vector128.Create(255f);
    private static readonly Vector128<uint> AlphaMaskVec = Vector128.Create(0xFF000000u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PackColor(float r, float g, float b)
    {
        if (AdvSimd.IsSupported)
        {
            Vector128<float> v = Vector128.Create(r, g, b, 255f);
            v = Vector128.Min(Vector128.Max(v, VecZero), Vec255);
            Vector128<int> iv = AdvSimd.ConvertToInt32RoundToZero(v);
            Vector64<ushort> u16 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(iv);
            Vector64<byte> u8 = AdvSimd.ExtractNarrowingSaturateLower(u16.ToVector128Unsafe());
            return u8.AsUInt32().ToScalar() | 0xFF000000u;
        }

        uint ir = (uint)(int)Math.Clamp(r, 0f, 255f);
        uint ig = (uint)(int)Math.Clamp(g, 0f, 255f);
        uint ib = (uint)(int)Math.Clamp(b, 0f, 255f);
        return ir | (ig << 8) | (ib << 16) | 0xFF000000u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> PackColor4Neon(
        Vector128<float> c0,
        Vector128<float> c1,
        Vector128<float> c2,
        Vector128<float> c3)
    {
        Vector128<int> i0 = AdvSimd.ConvertToInt32RoundToZero(Vector128.Min(Vector128.Max(c0, VecZero), Vec255));
        Vector128<int> i1 = AdvSimd.ConvertToInt32RoundToZero(Vector128.Min(Vector128.Max(c1, VecZero), Vec255));
        Vector128<int> i2 = AdvSimd.ConvertToInt32RoundToZero(Vector128.Min(Vector128.Max(c2, VecZero), Vec255));
        Vector128<int> i3 = AdvSimd.ConvertToInt32RoundToZero(Vector128.Min(Vector128.Max(c3, VecZero), Vec255));

        Vector128<ushort> u01 = AdvSimd.ExtractNarrowingSaturateUnsignedUpper(
            AdvSimd.ExtractNarrowingSaturateUnsignedLower(i0), i1);
        Vector128<ushort> u23 = AdvSimd.ExtractNarrowingSaturateUnsignedUpper(
            AdvSimd.ExtractNarrowingSaturateUnsignedLower(i2), i3);
        Vector128<byte> packed = AdvSimd.ExtractNarrowingSaturateUpper(
            AdvSimd.ExtractNarrowingSaturateLower(u01), u23);
        return packed.AsUInt32() | AlphaMaskVec;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> LoadRgbVec(ref Vector3 v) =>
        Vector128.LoadUnsafe(ref Unsafe.As<Vector3, float>(ref v));

    private static Color OnGetColor(GetColorOrig orig, int x, int y)
    {
        if (Main.gameMenu)
        {
            return Color.White;
        }

        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH))
        {
            return orig(x, y);
        }

        int dx = x - areaX;
        int dy = y - areaY;
        if ((uint)dx >= (uint)areaW || (uint)dy >= (uint)areaH)
        {
            return new Color(0, 0, 0, 255);
        }

        ref Vector3 c = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(colors), dx * mapH + dy);
        float scale = Lighting.GlobalBrightness * 255f;
        Color result = default;
        result.PackedValue = PackColor(c.X * scale, c.Y * scale, c.Z * scale);
        return result;
    }

    private static Color OnGetColorWithTint(GetColorTintOrig orig, int x, int y, Color oldColor)
    {
        if (Main.gameMenu)
        {
            return oldColor;
        }

        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH))
        {
            return orig(x, y, oldColor);
        }

        int dx = x - areaX;
        int dy = y - areaY;
        if ((uint)dx >= (uint)areaW || (uint)dy >= (uint)areaH)
        {
            return new Color(0, 0, 0, 255);
        }

        // Matches vanilla Lighting.GetColor(x, y, oldColor): no GlobalBrightness scaling.
        ref Vector3 c = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(colors), dx * mapH + dy);
        Color result = default;
        result.PackedValue = PackColor(c.X * oldColor.R, c.Y * oldColor.G, c.Z * oldColor.B);
        return result;
    }

    private static Color OnGetColorClamped(GetColorTintOrig orig, int x, int y, Color oldColor)
    {
        if (Main.gameMenu)
        {
            return oldColor;
        }

        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH))
        {
            return orig(x, y, oldColor);
        }

        int dx = x - areaX;
        int dy = y - areaY;
        if ((uint)dx >= (uint)areaW || (uint)dy >= (uint)areaH)
        {
            return new Color(0, 0, 0, 255);
        }

        ref Vector3 c = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(colors), dx * mapH + dy);
        float rx = c.X < 1f ? c.X : 1f;
        float ry = c.Y < 1f ? c.Y : 1f;
        float rz = c.Z < 1f ? c.Z : 1f;
        Color result = default;
        result.PackedValue = PackColor(rx * oldColor.R, ry * oldColor.G, rz * oldColor.B);
        return result;
    }

    private static Color OnGetColorPoint(GetColorPointOrig orig, Point tileCoords)
    {
        if (Main.gameMenu)
        {
            return Color.White;
        }

        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH))
        {
            return orig(tileCoords);
        }

        int dx = tileCoords.X - areaX;
        int dy = tileCoords.Y - areaY;
        if ((uint)dx >= (uint)areaW || (uint)dy >= (uint)areaH)
        {
            return new Color(0, 0, 0, 255);
        }

        ref Vector3 c = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(colors), dx * mapH + dy);
        float scale = Lighting.GlobalBrightness * 255f;
        Color result = default;
        result.PackedValue = PackColor(c.X * scale, c.Y * scale, c.Z * scale);
        return result;
    }

    private static Color OnGetColorPointWithTint(GetColorPointTintOrig orig, Point tileCoords, Color originalColor)
    {
        if (Main.gameMenu)
        {
            return originalColor;
        }

        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH))
        {
            return orig(tileCoords, originalColor);
        }

        int dx = tileCoords.X - areaX;
        int dy = tileCoords.Y - areaY;
        if ((uint)dx >= (uint)areaW || (uint)dy >= (uint)areaH)
        {
            return new Color(0, 0, 0, 255);
        }

        ref Vector3 c = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(colors), dx * mapH + dy);
        Color result = default;
        result.PackedValue = PackColor(c.X * originalColor.R, c.Y * originalColor.G, c.Z * originalColor.B);
        return result;
    }

    private static float OnBrightness(BrightnessOrig orig, int x, int y)
    {
        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH))
        {
            return orig(x, y);
        }

        int dx = x - areaX;
        int dy = y - areaY;
        if ((uint)dx >= (uint)areaW || (uint)dy >= (uint)areaH)
        {
            return 0f;
        }

        ref Vector3 c = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(colors), dx * mapH + dy);
        return Lighting.GlobalBrightness * (c.X + c.Y + c.Z) / 3f;
    }

    private static Vector3 OnGetSubLight(GetSubLightOrig orig, Vector2 position)
    {
        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH) ||
            areaW < 2 ||
            areaH < 2)
        {
            return orig(position);
        }

        float vx = position.X * (1f / 16f) - 0.5f;
        float vy = position.Y * (1f / 16f) - 0.5f;
        int tileX = (int)vx;
        int tileY = (int)vy;
        int dx = tileX - areaX;
        int dy = tileY - areaY;
        if ((uint)dx >= (uint)(areaW - 1) || (uint)dy >= (uint)(areaH - 1))
        {
            return orig(position);
        }

        float fx = vx % 1f;
        float fy = vy % 1f;
        int idx = dx * mapH + dy;
        ref Vector3 baseRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 c00 = ref Unsafe.Add(ref baseRef, idx);
        ref Vector3 c01 = ref Unsafe.Add(ref c00, 1);
        ref Vector3 c10 = ref Unsafe.Add(ref baseRef, idx + mapH);
        ref Vector3 c11 = ref Unsafe.Add(ref c10, 1);

        Vector3 top = Vector3.Lerp(c00, c10, fx);
        Vector3 bot = Vector3.Lerp(c01, c11, fx);
        return Vector3.Lerp(top, bot, fy);
    }

    private static void OnGetCornerColors(GetCornerColorsOrig orig, int centerX, int centerY, out VertexColors vertices, float scale)
    {
        if (!TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH) ||
            areaW < 3 ||
            areaH < 3)
        {
            orig(centerX, centerY, out vertices, scale);
            return;
        }

        int dx = centerX - areaX;
        int dy = centerY - areaY;
        if ((uint)(dx - 1) >= (uint)(areaW - 2) || (uint)(dy - 1) >= (uint)(areaH - 2))
        {
            orig(centerX, centerY, out vertices, scale);
            return;
        }

        int mid = dx * mapH + dy;
        ref Vector3 baseRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 cMid = ref Unsafe.Add(ref baseRef, mid);
        ref Vector3 cUp = ref Unsafe.Add(ref cMid, -1);
        ref Vector3 cDown = ref Unsafe.Add(ref cMid, 1);
        ref Vector3 cLeft = ref Unsafe.Add(ref baseRef, mid - mapH);
        ref Vector3 cTL = ref Unsafe.Add(ref cLeft, -1);
        ref Vector3 cBL = ref Unsafe.Add(ref cLeft, 1);
        ref Vector3 cRight = ref Unsafe.Add(ref baseRef, mid + mapH);
        ref Vector3 cTR = ref Unsafe.Add(ref cRight, -1);
        ref Vector3 cBR = ref Unsafe.Add(ref cRight, 1);

        float factor = Lighting.GlobalBrightness * scale * 63.75f;
        if (AdvSimd.IsSupported && Unsafe.SizeOf<VertexColors>() == 16 && mid + mapH + 2 < colors.Length)
        {
            Vector128<float> vFactor = Vector128.Create(factor);
            Vector128<float> vMid = LoadRgbVec(ref cMid);
            Vector128<float> vUp = LoadRgbVec(ref cUp);
            Vector128<float> vDown = LoadRgbVec(ref cDown);
            Vector128<float> vLm = LoadRgbVec(ref cLeft) + vMid;
            Vector128<float> vRm = LoadRgbVec(ref cRight) + vMid;
            Vector128<float> vTL = (vUp + LoadRgbVec(ref cTL) + vLm) * vFactor;
            Vector128<float> vTR = (vUp + LoadRgbVec(ref cTR) + vRm) * vFactor;
            Vector128<float> vBL = (vDown + LoadRgbVec(ref cBL) + vLm) * vFactor;
            Vector128<float> vBR = (vDown + LoadRgbVec(ref cBR) + vRm) * vFactor;

            vertices = default;
            Unsafe.As<VertexColors, Vector128<uint>>(ref vertices) = PackColor4Neon(vTL, vTR, vBL, vBR);
            return;
        }

        float lmX = cLeft.X + cMid.X, lmY = cLeft.Y + cMid.Y, lmZ = cLeft.Z + cMid.Z;
        float rmX = cRight.X + cMid.X, rmY = cRight.Y + cMid.Y, rmZ = cRight.Z + cMid.Z;
        vertices = default;
        vertices.TopLeftColor.PackedValue = PackColor(
            (cUp.X + cTL.X + lmX) * factor,
            (cUp.Y + cTL.Y + lmY) * factor,
            (cUp.Z + cTL.Z + lmZ) * factor);
        vertices.TopRightColor.PackedValue = PackColor(
            (cUp.X + cTR.X + rmX) * factor,
            (cUp.Y + cTR.Y + rmY) * factor,
            (cUp.Z + cTR.Z + rmZ) * factor);
        vertices.BottomLeftColor.PackedValue = PackColor(
            (cDown.X + cBL.X + lmX) * factor,
            (cDown.Y + cBL.Y + lmY) * factor,
            (cDown.Z + cBL.Z + lmZ) * factor);
        vertices.BottomRightColor.PackedValue = PackColor(
            (cDown.X + cBR.X + rmX) * factor,
            (cDown.Y + cBR.Y + rmY) * factor,
            (cDown.Z + cBR.Z + rmZ) * factor);
    }

    private static void OnGetColor9SliceColor(GetColor9SliceColorOrig orig, int centerX, int centerY, ref Color[] slices)
    {
        if (slices is null || slices.Length < 9 ||
            !TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH) ||
            areaW < 3 ||
            areaH < 3)
        {
            orig(centerX, centerY, ref slices!);
            return;
        }

        int dx = centerX - areaX;
        int dy = centerY - areaY;
        if ((uint)(dx - 1) >= (uint)(areaW - 2) || (uint)(dy - 1) >= (uint)(areaH - 2))
        {
            orig(centerX, centerY, ref slices);
            return;
        }

        int mid = dx * mapH + dy;
        ref Vector3 baseRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 cMid = ref Unsafe.Add(ref baseRef, mid);
        ref Vector3 cLeft = ref Unsafe.Add(ref baseRef, mid - mapH);
        ref Vector3 cRight = ref Unsafe.Add(ref baseRef, mid + mapH);
        float factor = Lighting.GlobalBrightness * 255f;

        ref Color outRef = ref MemoryMarshal.GetArrayDataReference(slices);
        ref Vector3 v0 = ref Unsafe.Add(ref cLeft, -1);
        ref Vector3 v6 = ref Unsafe.Add(ref cLeft, 1);
        ref Vector3 v1 = ref Unsafe.Add(ref cMid, -1);
        ref Vector3 v7 = ref Unsafe.Add(ref cMid, 1);
        ref Vector3 v2 = ref Unsafe.Add(ref cRight, -1);
        ref Vector3 v8 = ref Unsafe.Add(ref cRight, 1);

        if (AdvSimd.IsSupported && mid + mapH + 2 < colors.Length)
        {
            Vector128<float> vf = Vector128.Create(factor);
            Vector128<uint> row0 = PackColor4Neon(
                LoadRgbVec(ref v0) * vf,
                LoadRgbVec(ref v1) * vf,
                LoadRgbVec(ref v2) * vf,
                LoadRgbVec(ref cLeft) * vf);
            Vector128<uint> row1 = PackColor4Neon(
                LoadRgbVec(ref cMid) * vf,
                LoadRgbVec(ref cRight) * vf,
                LoadRgbVec(ref v6) * vf,
                LoadRgbVec(ref v7) * vf);
            Unsafe.WriteUnaligned(ref Unsafe.As<Color, byte>(ref outRef), row0);
            Unsafe.WriteUnaligned(ref Unsafe.As<Color, byte>(ref Unsafe.Add(ref outRef, 4)), row1);
            Unsafe.Add(ref outRef, 8).PackedValue = PackColor(v8.X * factor, v8.Y * factor, v8.Z * factor);
            return;
        }

        Unsafe.Add(ref outRef, 0).PackedValue = PackColor(v0.X * factor, v0.Y * factor, v0.Z * factor);
        Unsafe.Add(ref outRef, 3).PackedValue = PackColor(cLeft.X * factor, cLeft.Y * factor, cLeft.Z * factor);
        Unsafe.Add(ref outRef, 6).PackedValue = PackColor(v6.X * factor, v6.Y * factor, v6.Z * factor);
        Unsafe.Add(ref outRef, 1).PackedValue = PackColor(v1.X * factor, v1.Y * factor, v1.Z * factor);
        Unsafe.Add(ref outRef, 4).PackedValue = PackColor(cMid.X * factor, cMid.Y * factor, cMid.Z * factor);
        Unsafe.Add(ref outRef, 7).PackedValue = PackColor(v7.X * factor, v7.Y * factor, v7.Z * factor);
        Unsafe.Add(ref outRef, 2).PackedValue = PackColor(v2.X * factor, v2.Y * factor, v2.Z * factor);
        Unsafe.Add(ref outRef, 5).PackedValue = PackColor(cRight.X * factor, cRight.Y * factor, cRight.Z * factor);
        Unsafe.Add(ref outRef, 8).PackedValue = PackColor(v8.X * factor, v8.Y * factor, v8.Z * factor);
    }

    private static void OnGetColor9SliceVec(GetColor9SliceVecOrig orig, int x, int y, ref Vector3[] slices)
    {
        if (slices is null || slices.Length < 9 ||
            !TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH) ||
            areaW < 3 ||
            areaH < 3)
        {
            orig(x, y, ref slices!);
            return;
        }

        int dx = x - areaX;
        int dy = y - areaY;
        if ((uint)(dx - 1) >= (uint)(areaW - 2) || (uint)(dy - 1) >= (uint)(areaH - 2))
        {
            orig(x, y, ref slices);
            return;
        }

        int mid = dx * mapH + dy;
        ref Vector3 baseRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 cMid = ref Unsafe.Add(ref baseRef, mid);
        ref Vector3 cLeft = ref Unsafe.Add(ref baseRef, mid - mapH);
        ref Vector3 cRight = ref Unsafe.Add(ref baseRef, mid + mapH);
        float brightness = Lighting.GlobalBrightness;

        ref Vector3 outRef = ref MemoryMarshal.GetArrayDataReference(slices);
        Unsafe.Add(ref outRef, 0) = Unsafe.Add(ref cLeft, -1) * brightness;
        Unsafe.Add(ref outRef, 3) = cLeft * brightness;
        Unsafe.Add(ref outRef, 6) = Unsafe.Add(ref cLeft, 1) * brightness;
        Unsafe.Add(ref outRef, 1) = Unsafe.Add(ref cMid, -1) * brightness;
        Unsafe.Add(ref outRef, 4) = cMid * brightness;
        Unsafe.Add(ref outRef, 7) = Unsafe.Add(ref cMid, 1) * brightness;
        Unsafe.Add(ref outRef, 2) = Unsafe.Add(ref cRight, -1) * brightness;
        Unsafe.Add(ref outRef, 5) = cRight * brightness;
        Unsafe.Add(ref outRef, 8) = Unsafe.Add(ref cRight, 1) * brightness;
    }

    private static void OnGetColor4SliceColor(GetColor4SliceColorOrig orig, int centerX, int centerY, ref Color[] slices)
    {
        if (slices is null || slices.Length < 4 ||
            !TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH) ||
            areaW < 3 ||
            areaH < 3)
        {
            orig(centerX, centerY, ref slices!);
            return;
        }

        int dx = centerX - areaX;
        int dy = centerY - areaY;
        if ((uint)(dx - 1) >= (uint)(areaW - 2) || (uint)(dy - 1) >= (uint)(areaH - 2))
        {
            orig(centerX, centerY, ref slices);
            return;
        }

        int mid = dx * mapH + dy;
        ref Vector3 baseRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 cUp = ref Unsafe.Add(ref baseRef, mid - 1);
        ref Vector3 cDown = ref Unsafe.Add(ref baseRef, mid + 1);
        ref Vector3 cLeft = ref Unsafe.Add(ref baseRef, mid - mapH);
        ref Vector3 cRight = ref Unsafe.Add(ref baseRef, mid + mapH);

        float sumUp = cUp.X + cUp.Y + cUp.Z;
        float sumDown = cDown.X + cDown.Y + cDown.Z;
        float sumRight = cRight.X + cRight.Y + cRight.Z;
        float sumLeft = cLeft.X + cLeft.Y + cLeft.Z;
        float factor = Lighting.GlobalBrightness * 255f;

        ref Color outRef = ref MemoryMarshal.GetArrayDataReference(slices);
        ref Vector3 s0 = ref (sumUp >= sumLeft ? ref cLeft : ref cUp);
        ref Vector3 s1 = ref (sumUp >= sumRight ? ref cRight : ref cUp);
        ref Vector3 s2 = ref (sumDown >= sumLeft ? ref cLeft : ref cDown);
        ref Vector3 s3 = ref (sumDown >= sumRight ? ref cRight : ref cDown);

        if (AdvSimd.IsSupported && mid + mapH + 1 < colors.Length)
        {
            Vector128<float> vf = Vector128.Create(factor);
            Vector128<uint> packed4 = PackColor4Neon(
                LoadRgbVec(ref s0) * vf,
                LoadRgbVec(ref s1) * vf,
                LoadRgbVec(ref s2) * vf,
                LoadRgbVec(ref s3) * vf);
            Unsafe.WriteUnaligned(ref Unsafe.As<Color, byte>(ref outRef), packed4);
            return;
        }

        Unsafe.Add(ref outRef, 0).PackedValue = PackColor(s0.X * factor, s0.Y * factor, s0.Z * factor);
        Unsafe.Add(ref outRef, 1).PackedValue = PackColor(s1.X * factor, s1.Y * factor, s1.Z * factor);
        Unsafe.Add(ref outRef, 2).PackedValue = PackColor(s2.X * factor, s2.Y * factor, s2.Z * factor);
        Unsafe.Add(ref outRef, 3).PackedValue = PackColor(s3.X * factor, s3.Y * factor, s3.Z * factor);
    }

    private static void OnGetColor4SliceVec(GetColor4SliceVecOrig orig, int x, int y, ref Vector3[] slices)
    {
        if (slices is null || slices.Length < 4 ||
            !TryGetActiveLightGrid(out Vector3[] colors, out int areaX, out int areaY, out int areaW, out int areaH, out int mapH) ||
            areaW < 3 ||
            areaH < 3)
        {
            orig(x, y, ref slices!);
            return;
        }

        int dx = x - areaX;
        int dy = y - areaY;
        if ((uint)(dx - 1) >= (uint)(areaW - 2) || (uint)(dy - 1) >= (uint)(areaH - 2))
        {
            orig(x, y, ref slices);
            return;
        }

        int mid = dx * mapH + dy;
        ref Vector3 baseRef = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 cUp = ref Unsafe.Add(ref baseRef, mid - 1);
        ref Vector3 cDown = ref Unsafe.Add(ref baseRef, mid + 1);
        ref Vector3 cLeft = ref Unsafe.Add(ref baseRef, mid - mapH);
        ref Vector3 cRight = ref Unsafe.Add(ref baseRef, mid + mapH);

        float sumUp = cUp.X + cUp.Y + cUp.Z;
        float sumDown = cDown.X + cDown.Y + cDown.Z;
        float sumRight = cRight.X + cRight.Y + cRight.Z;
        float sumLeft = cLeft.X + cLeft.Y + cLeft.Z;
        float brightness = Lighting.GlobalBrightness;

        ref Vector3 outRef = ref MemoryMarshal.GetArrayDataReference(slices);
        Unsafe.Add(ref outRef, 0) = (sumUp >= sumLeft ? cLeft : cUp) * brightness;
        Unsafe.Add(ref outRef, 1) = (sumUp >= sumRight ? cRight : cUp) * brightness;
        Unsafe.Add(ref outRef, 2) = (sumDown >= sumLeft ? cLeft : cDown) * brightness;
        Unsafe.Add(ref outRef, 3) = (sumDown >= sumRight ? cRight : cDown) * brightness;
    }

    private static void ResetState()
    {
        _newEngine = null;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
