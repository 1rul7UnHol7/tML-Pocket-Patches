using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.Map;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Opt-in P/Invoke bridge to ARM64 NEON rendering, lighting, viewport-scan, minimap, and
/// vertex-replay kernels compiled into <c>libmain.so</c> (<c>tml-perf-core</c> Rust crate).
/// Disabled by default because .NET 10 TieredPGO <c>AdvSimd.Arm64</c> + single-pass C# paths
/// outperformed the cross-FFI kernels on Snapdragon 8 Gen 2 / Turnip benchmarks; opt in via
/// <c>TML_ENABLE_RUST_RENDER_KERNELS=1</c> for A/B testing.
/// </summary>
internal static unsafe class NativeRenderKernels
{
    private const uint MinAbiVersion = 1;
    private const uint V2AbiVersion = 2;

    internal const uint ViewportFlagHasTiles = 1u << 0;
    internal const uint ViewportFlagHasWalls = 1u << 1;
    internal const uint ViewportFlagHasNormalLiquid = 1u << 2;
    internal const uint ViewportFlagHasShimmerLiquid = 1u << 3;
    internal const uint ViewportScanError = uint.MaxValue;

    [StructLayout(LayoutKind.Sequential)]
    internal struct VertexTranslateRange
    {
        public int Start;
        public int End;
        public float Dx;
        public float Dy;
    }

    internal struct TileDataPointers
    {
        public ulong* TileStates;
        public ushort* WallTypes;
        public byte* Liquids;
    }

    private static Func<uint>? _getTileDataLength;
    private static Func<nint>? _getTileStatesPtr;
    private static Func<nint>? _getWallTypesPtr;
    private static Func<nint>? _getLiquidsPtr;

    private static readonly uint ProbedVersion = ProbeVersion();
    internal static readonly bool IsAvailable = ProbedVersion >= MinAbiVersion;
    internal static readonly bool IsV2Available = ProbedVersion >= V2AbiVersion;
    internal static readonly bool IsTileDataAvailable = IsV2Available && InitTileDataAccessors();

    private static uint ProbeVersion()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("TML_ENABLE_RUST_RENDER_KERNELS"),
                "1",
                StringComparison.Ordinal) ||
            string.Equals(
                Environment.GetEnvironmentVariable("TML_DISABLE_RUST_RENDER_KERNELS"),
                "1",
                StringComparison.Ordinal))
        {
            return 0;
        }

        if (!VerifyStructLayouts())
        {
            return 0;
        }

        try
        {
            return NativeVersion();
        }
        catch (DllNotFoundException)
        {
            return 0;
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
        catch (BadImageFormatException)
        {
            return 0;
        }
    }

    private static bool VerifyStructLayouts()
    {
        if (Unsafe.SizeOf<Vector2>() != 8 ||
            Unsafe.SizeOf<Vector3>() != 12 ||
            Unsafe.SizeOf<LightMaskMode>() != 1 ||
            Unsafe.SizeOf<MapTile>() != 4 ||
            Unsafe.SizeOf<VertexPositionColorTexture>() != 24 ||
            Unsafe.SizeOf<VertexTranslateRange>() != 16 ||
            Unsafe.SizeOf<bool>() != 1)
        {
            return false;
        }

        LightMaskMode maskNone = LightMaskMode.None;
        LightMaskMode maskSolid = LightMaskMode.Solid;
        LightMaskMode maskWater = LightMaskMode.Water;
        LightMaskMode maskHoney = LightMaskMode.Honey;
        if ((byte)maskNone != 0 ||
            (byte)maskSolid != 1 ||
            (byte)maskWater != 2 ||
            (byte)maskHoney != 3)
        {
            return false;
        }

        // Verify MapTile.Light sits at byte offset 2 (bits 16..23).
        MapTile probeTile = default;
        probeTile.Light = 0x5A;
        uint tileBits = Unsafe.As<MapTile, uint>(ref probeTile);
        if (((tileBits >> 16) & 0xFFu) != 0x5Au)
        {
            return false;
        }

        // Verify VertexPositionColorTexture.Position.X/Y sit at byte offsets 0 and 4.
        VertexPositionColorTexture probeVertex = default;
        probeVertex.Position = new Vector3(1.25f, -3.5f, 7.0f);
        float* vPtr = (float*)&probeVertex;
        if (vPtr[0] != 1.25f || vPtr[1] != -3.5f || vPtr[2] != 7.0f)
        {
            return false;
        }

        return true;
    }

    private static bool VerifyTileStructBitLayouts()
    {
        if (Unsafe.SizeOf<TileWallWireStateData>() != 8 ||
            Unsafe.SizeOf<WallTypeData>() != 2 ||
            Unsafe.SizeOf<LiquidData>() != 2)
        {
            return false;
        }

        // Verify TileWallWireStateData.HasTile sits at bit 0 of upper u32 (bitpack).
        TileWallWireStateData state = default;
        state.HasTile = true;
        ulong raw = Unsafe.As<TileWallWireStateData, ulong>(ref state);
        if (((uint)(raw >> 32)) != 1u)
        {
            return false;
        }

        // Verify LiquidData byte 0 = Amount, byte 1 bits 0..5 = LiquidType.
        LiquidData liq = default;
        liq.Amount = 173;
        liq.LiquidType = 3; // Shimmer
        ushort liqRaw = Unsafe.As<LiquidData, ushort>(ref liq);
        if ((liqRaw & 0xFFu) != 173u || (((liqRaw >> 8) & 0x3Fu) != 3u))
        {
            return false;
        }

        return true;
    }

    private static bool InitTileDataAccessors()
    {
        if (!VerifyTileStructBitLayouts())
        {
            return false;
        }

        try
        {
            Assembly terrariaAsm = typeof(Tile).Assembly;
            Type? tileDataNonGen = terrariaAsm.GetType("Terraria.TileData", throwOnError: false);
            Type? tileDataGen = terrariaAsm.GetType("Terraria.TileData`1", throwOnError: false);
            if (tileDataNonGen is null || tileDataGen is null)
            {
                return false;
            }

            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo? lenField = tileDataNonGen.GetField("<Length>k__BackingField", StaticAny);
            if (lenField is null || lenField.FieldType != typeof(uint))
            {
                return false;
            }

            Func<uint>? lenGetter = EmitStaticUIntGetter(lenField);
            Func<nint>? statesGetter = EmitTileDataPtrGetter(tileDataGen, typeof(TileWallWireStateData));
            Func<nint>? wallsGetter = EmitTileDataPtrGetter(tileDataGen, typeof(WallTypeData));
            Func<nint>? liquidsGetter = EmitTileDataPtrGetter(tileDataGen, typeof(LiquidData));

            if (lenGetter is null || statesGetter is null || wallsGetter is null || liquidsGetter is null)
            {
                return false;
            }

            _getTileDataLength = lenGetter;
            _getTileStatesPtr = statesGetter;
            _getWallTypesPtr = wallsGetter;
            _getLiquidsPtr = liquidsGetter;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Func<uint>? EmitStaticUIntGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            "NativeKernels_GetTileDataLength",
            typeof(uint),
            Type.EmptyTypes,
            field.DeclaringType!,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<uint>>();
    }

    private static Func<nint>? EmitTileDataPtrGetter(Type tileDataGen, Type elementType)
    {
        Type closed = tileDataGen.MakeGenericType(elementType);
        FieldInfo? ptrField = closed.GetField("<ptr>k__BackingField", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (ptrField is null || !ptrField.FieldType.IsPointer)
        {
            return null;
        }

        var dm = new DynamicMethod(
            $"NativeKernels_GetTileDataPtr_{elementType.Name}",
            typeof(nint),
            Type.EmptyTypes,
            closed,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, ptrField);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<nint>>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetTileDataPointers(int worldWidth, int worldHeight, out TileDataPointers pointers)
    {
        if (!IsTileDataAvailable || worldWidth <= 0 || worldHeight <= 0)
        {
            pointers = default;
            return false;
        }

        ulong required = (ulong)(uint)worldWidth * (ulong)(uint)worldHeight;
        if (required == 0 || _getTileDataLength!() < required)
        {
            pointers = default;
            return false;
        }

        nint states = _getTileStatesPtr!();
        nint walls = _getWallTypesPtr!();
        nint liquids = _getLiquidsPtr!();
        if (states == 0 || walls == 0 || liquids == 0)
        {
            pointers = default;
            return false;
        }

        pointers = new TileDataPointers
        {
            TileStates = (ulong*)states,
            WallTypes = (ushort*)walls,
            Liquids = (byte*)liquids,
        };
        return true;
    }

    [DllImport("main", EntryPoint = "tml_perf_render_kernels_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint NativeVersion();

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_lightmap_blur_columns", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void BlurColumns(
        Vector3* colors,
        LightMaskMode* mask,
        int width,
        int height,
        int nonVisiblePadding,
        int startX,
        int endX,
        float airDecay,
        float solidDecay,
        float waterR,
        float waterG,
        float waterB,
        float honeyR,
        float honeyG,
        float honeyB,
        ulong randomSeed);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_lightmap_blur_rows", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void BlurRows(
        Vector3* colors,
        LightMaskMode* mask,
        int width,
        int height,
        int nonVisiblePadding,
        int startY,
        int endY,
        float airDecay,
        float solidDecay,
        float waterR,
        float waterG,
        float waterB,
        float honeyR,
        float honeyG,
        float honeyB,
        ulong randomSeed);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_minimap_scan_slice", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int MinimapScanSlice(
        Vector3* colors,
        MapTile* mapTiles,
        int activeAreaX,
        int activeAreaY,
        int lightMapHeight,
        int worldHeight,
        int startX,
        int endX,
        int areaTop,
        int areaBottom,
        ulong* outItems,
        int outCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_copy_translate_vertices_xy", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void CopyTranslateVerticesXy(
        VertexPositionColorTexture* src,
        VertexPositionColorTexture* dst,
        int vertexCount,
        float dx,
        float dy);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_copy_vertices_max_dist_sq", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float CopyVerticesMaxDistSq(
        VertexPositionColorTexture* src,
        VertexPositionColorTexture* dst,
        int vertexCount,
        float centerX,
        float centerY);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_translate_vertex_ranges_xy", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void TranslateVertexRangesXy(
        VertexPositionColorTexture* vertices,
        int vertexCount,
        VertexTranslateRange* ranges,
        int rangeCount);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_viewport_tiles", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint ScanViewportTiles(
        ulong* tileStates,
        ushort* wallTypes,
        byte* liquids,
        int worldHeight,
        int firstX,
        int lastX,
        int firstY,
        int lastY,
        int stopWhenAnyLiquid);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_viewport_liquids", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint ScanViewportLiquids(
        byte* liquids,
        int worldHeight,
        int x0,
        int x1,
        int y0,
        int y1);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_copy_translate_vertex_ranges_xy", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void CopyTranslateVertexRangesXy(
        VertexPositionColorTexture* src,
        VertexPositionColorTexture* dst,
        int vertexCount,
        VertexTranslateRange* ranges,
        int rangeCount);
}
