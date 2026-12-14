using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 11 #31: Batched native FNA3D command submit + <c>[SuppressGCTransition]</c> P/Invoke bridge.
/// <list type="bullet">
/// <item>Routes bounded, non-blocking FNA3D state setters through direct
/// <c>delegate* unmanaged[Cdecl, SuppressGCTransition]</c> function pointers resolved from the
/// active FNA3D library, eliminating managed-to-native GC cooperative/preemptive transitions.</item>
/// <item>Packs dirty Blend/Depth/Rasterizer/Sampler/VertexBuffer state + draw submission in
/// <see cref="GraphicsDevice.DrawIndexedPrimitives"/>, <see cref="GraphicsDevice.DrawInstancedPrimitives"/>,
/// and <see cref="GraphicsDevice.DrawPrimitives"/> into a single native call to
/// <c>FNA3D_SubmitDrawIndexedBatch</c> using stack-copied state structs (100% GC-safe during
/// cold pipeline compilation).</item>
/// </list>
/// </summary>
internal static unsafe class Fna3dNativeBridgePatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal const uint BatchFlagBlendState = 1u << 0;
    internal const uint BatchFlagDepthState = 1u << 1;
    internal const uint BatchFlagRasterState = 1u << 2;
    internal const uint BatchFlagApplyVb = 1u << 3;
    internal const uint BatchFlagVbUpdated = 1u << 4;
    internal const uint BatchFlagInstanced = 1u << 5;
    internal const uint BatchFlagDrawNonIndexed = 1u << 6;
    internal const uint BatchFlagEffect = 1u << 7;

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatchSamplerSlot
    {
        public IntPtr Texture;
        public IntPtr Sampler;
        public int Index;
        public int Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DrawIndexedBatchPacket
    {
        public IntPtr BlendState;
        public IntPtr DepthStencilState;
        public IntPtr RasterizerState;
        public IntPtr FragmentSamplers;
        public IntPtr VertexSamplers;
        public IntPtr VertexBindings;
        public IntPtr Indices;
        public IntPtr Effect;
        public IntPtr EffectStateChanges;
        public uint Flags;
        public int FragmentSamplerCount;
        public int VertexSamplerCount;
        public int NumVertexBindings;
        public uint EffectPass;
        public int PrimitiveType;
        public int BaseVertex;
        public int MinVertexIndex;
        public int NumVertices;
        public int StartIndex;
        public int PrimitiveCount;
        public int InstanceCount;
        public int IndexElementSize;
        public int Reserved;
    }

    // ---- Native function pointers ----
    // Pure non-allocating, non-logging state setters: SuppressGCTransition is safe.
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_Viewport*, void> _fnSetViewport;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, Rectangle*, void> _fnSetScissorRect;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_BlendState*, void> _fnSetBlendState;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_DepthStencilState*, void> _fnSetDepthStencilState;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_RasterizerState*, void> _fnApplyRasterizerState;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, Color*, void> _fnSetBlendFactor;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, void> _fnSetMultiSampleMask;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, void> _fnSetReferenceStencil;

    // Direct Cdecl pointers (NOT SuppressGCTransition) for functions that may allocate,
    // compile shaders, or invoke managed FNA3D_LogError reverse-P/Invoke callbacks.
    private static delegate* unmanaged[Cdecl]<nint, int, nint, FNA3D.FNA3D_SamplerState*, void> _fnVerifySampler;
    private static delegate* unmanaged[Cdecl]<nint, int, nint, FNA3D.FNA3D_SamplerState*, void> _fnVerifyVertexSampler;
    private static delegate* unmanaged[Cdecl]<nint, FNA3D.FNA3D_VertexBufferBinding*, int, byte, int, void> _fnApplyVertexBufferBindings;
    private static delegate* unmanaged[Cdecl]<nint, nint, uint, nint, void> _fnApplyEffect;

    // Batched draw submit: normal Cdecl (NOT SuppressGCTransition) because cold pipeline miss may compile shaders.
    private static delegate* unmanaged[Cdecl]<nint, DrawIndexedBatchPacket*, void> _fnSubmitDrawIndexedBatch;

    // Cached hardware-instancing support per GLDevice handle.
    private static nint _cachedInstancingDevice;
    private static byte _cachedInstancingResult;

    // Cached last VB baseVertex to allow skipping redundant ApplyVertexBufferBindings on GLES/Vulkan.
    private static GraphicsDevice? _lastVbDevice;
    private static int _lastVbBaseVertex;
    private static int _lastVbCount;

    internal static bool HasBatchSubmit => _fnSubmitDrawIndexedBatch != null;

    // ---- Zero-overhead [UnsafeAccessor] bindings for FNA internals ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "GLDevice")]
    private static extern ref nint DeviceGlRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "currentBlend")]
    private static extern ref BlendState? DeviceCurrentBlendRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "nextBlend")]
    private static extern ref BlendState? DeviceNextBlendRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "currentDepthStencil")]
    private static extern ref DepthStencilState? DeviceCurrentDepthRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "nextDepthStencil")]
    private static extern ref DepthStencilState? DeviceNextDepthRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modifiedSamplers")]
    private static extern ref bool[] DeviceModifiedSamplersRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modifiedVertexSamplers")]
    private static extern ref bool[] DeviceModifiedVertexSamplersRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "vertexBufferBindings")]
    private static extern ref VertexBufferBinding[] DeviceVertexBufferBindingsRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "nativeBufferBindings")]
    private static extern ref FNA3D.FNA3D_VertexBufferBinding[] DeviceNativeBufferBindingsRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "vertexBufferCount")]
    private static extern ref int DeviceVertexBufferCountRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "vertexBuffersUpdated")]
    private static extern ref bool DeviceVertexBuffersUpdatedRef(GraphicsDevice dev);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "textures")]
    private static extern ref Texture[] TexCollectionArrayRef(TextureCollection col);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "samplers")]
    private static extern ref SamplerState[] SamplerCollectionArrayRef(SamplerStateCollection col);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "state")]
    private static extern ref FNA3D.FNA3D_BlendState BlendStateStructRef(BlendState bs);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "state")]
    private static extern ref FNA3D.FNA3D_DepthStencilState DepthStateStructRef(DepthStencilState ds);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "state")]
    private static extern ref FNA3D.FNA3D_RasterizerState RasterStateStructRef(RasterizerState rs);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "state")]
    private static extern ref FNA3D.FNA3D_SamplerState SamplerStateStructRef(SamplerState ss);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "texture")]
    private static extern ref nint TextureHandleRef(Texture tex);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "buffer")]
    private static extern ref nint VertexBufferHandleRef(VertexBuffer vb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "buffer")]
    private static extern ref nint IndexBufferHandleRef(IndexBuffer ib);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "elements")]
    private static extern ref VertexElement[] VertexDeclElementsRef(VertexDeclaration vd);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "elementsPin")]
    private static extern ref nint VertexDeclElementsPinRef(VertexDeclaration vd);

    // ---- Hook delegate types ----
    private delegate void SetViewportOrig(nint device, ref FNA3D.FNA3D_Viewport viewport);
    private delegate void SetViewportHook(SetViewportOrig orig, nint device, ref FNA3D.FNA3D_Viewport viewport);
    private delegate void SetScissorOrig(nint device, ref Rectangle scissor);
    private delegate void SetScissorHook(SetScissorOrig orig, nint device, ref Rectangle scissor);
    private delegate void SetBlendOrig(nint device, ref FNA3D.FNA3D_BlendState state);
    private delegate void SetBlendHook(SetBlendOrig orig, nint device, ref FNA3D.FNA3D_BlendState state);
    private delegate void SetDepthOrig(nint device, ref FNA3D.FNA3D_DepthStencilState state);
    private delegate void SetDepthHook(SetDepthOrig orig, nint device, ref FNA3D.FNA3D_DepthStencilState state);
    private delegate void ApplyRasterOrig(nint device, ref FNA3D.FNA3D_RasterizerState state);
    private delegate void ApplyRasterHook(ApplyRasterOrig orig, nint device, ref FNA3D.FNA3D_RasterizerState state);
    private delegate void VerifySamplerOrig(nint device, int index, nint texture, ref FNA3D.FNA3D_SamplerState sampler);
    private delegate void VerifySamplerHook(VerifySamplerOrig orig, nint device, int index, nint texture, ref FNA3D.FNA3D_SamplerState sampler);
    private delegate void ApplyVbOrig(nint device, FNA3D.FNA3D_VertexBufferBinding* bindings, int numBindings, byte bindingsUpdated, int baseVertex);
    private delegate void ApplyVbHook(ApplyVbOrig orig, nint device, FNA3D.FNA3D_VertexBufferBinding* bindings, int numBindings, byte bindingsUpdated, int baseVertex);
    private delegate void ApplyEffectOrig(nint device, nint effect, uint pass, nint stateChanges);
    private delegate void ApplyEffectHook(ApplyEffectOrig orig, nint device, nint effect, uint pass, nint stateChanges);
    private delegate void BeginPassRestoreOrig(nint device, nint effect, nint stateChanges);
    private delegate void BeginPassRestoreHook(BeginPassRestoreOrig orig, nint device, nint effect, nint stateChanges);
    private delegate void EndPassRestoreOrig(nint device, nint effect);
    private delegate void EndPassRestoreHook(EndPassRestoreOrig orig, nint device, nint effect);
    private delegate void SetBlendFactorOrig(nint device, ref Color blendFactor);
    private delegate void SetBlendFactorHook(SetBlendFactorOrig orig, nint device, ref Color blendFactor);
    private delegate void SetIntOrig(nint device, int value);
    private delegate void SetIntHook(SetIntOrig orig, nint device, int value);
    private delegate byte SupportsInstancingOrig(nint device);
    private delegate byte SupportsInstancingHook(SupportsInstancingOrig orig, nint device);

    private delegate void DrawIndexedOrig(GraphicsDevice self, PrimitiveType primitiveType, int baseVertex, int minVertexIndex, int numVertices, int startIndex, int primitiveCount);
    private delegate void DrawIndexedHook(DrawIndexedOrig orig, GraphicsDevice self, PrimitiveType primitiveType, int baseVertex, int minVertexIndex, int numVertices, int startIndex, int primitiveCount);
    private delegate void DrawInstancedOrig(GraphicsDevice self, PrimitiveType primitiveType, int baseVertex, int minVertexIndex, int numVertices, int startIndex, int primitiveCount, int instanceCount);
    private delegate void DrawInstancedHook(DrawInstancedOrig orig, GraphicsDevice self, PrimitiveType primitiveType, int baseVertex, int minVertexIndex, int numVertices, int startIndex, int primitiveCount, int instanceCount);
    private delegate void DrawPrimitivesOrig(GraphicsDevice self, PrimitiveType primitiveType, int vertexStart, int primitiveCount);
    private delegate void DrawPrimitivesHook(DrawPrimitivesOrig orig, GraphicsDevice self, PrimitiveType primitiveType, int vertexStart, int primitiveCount);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();

        if (string.Equals(Environment.GetEnvironmentVariable("TML_FNA3D_NATIVE_BRIDGE"), "0", StringComparison.Ordinal))
        {
            return created;
        }

        ResetState();

        if (!TryResolveNativeExports(out int setterExports, out bool hasBatch))
        {
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.fna3dbridge", priority: 904);
        int setterHooks = InstallStatelessSetterHooks(created, order);
        int drawHooks = hasBatch ? InstallBatchedDrawHooks(created, order) : 0;

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfBridge] Active: suppressGcSetters={setterHooks}/{setterExports}, " +
                $"batchedDrawSubmit={(drawHooks > 0 ? $"on ({drawHooks} paths)" : "off")}");
        }

        return created;
    }

    internal static void ResetState()
    {
        _cachedInstancingDevice = 0;
        _cachedInstancingResult = 0;
        _lastVbDevice = null;
        _lastVbBaseVertex = int.MinValue;
        _lastVbCount = -1;
    }

    internal static bool IsHardwareInstancingSupported(GraphicsDevice dev)
    {
        nint gl = DeviceGlRef(dev);
        if (gl == 0) return false;
        if (_cachedInstancingDevice == gl) return _cachedInstancingResult != 0;
        byte supported = FNA3D.FNA3D_SupportsHardwareInstancing(gl);
        _cachedInstancingDevice = gl;
        _cachedInstancingResult = supported;
        return supported != 0;
    }

    private static bool TryResolveNativeExports(out int setterCount, out bool hasBatch)
    {
        setterCount = 0;
        hasBatch = false;

        // Resolve via FNA.dll's assembly so we always bind to the exact FNA3D .so FNA loaded
        // (libFNA3D_sdl3.so, libFNA3D_017.so, or libFNA3D_016.so) without loading a second copy.
        if (!NativeLibrary.TryLoad("FNA3D", typeof(FNA3D).Assembly, null, out IntPtr lib) || lib == IntPtr.Zero)
        {
            return false;
        }

        _fnSetViewport = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_Viewport*, void>)TryExport(lib, "FNA3D_SetViewport", ref setterCount);
        _fnSetScissorRect = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, Rectangle*, void>)TryExport(lib, "FNA3D_SetScissorRect", ref setterCount);
        _fnSetBlendState = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_BlendState*, void>)TryExport(lib, "FNA3D_SetBlendState", ref setterCount);
        _fnSetDepthStencilState = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_DepthStencilState*, void>)TryExport(lib, "FNA3D_SetDepthStencilState", ref setterCount);
        _fnApplyRasterizerState = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, FNA3D.FNA3D_RasterizerState*, void>)TryExport(lib, "FNA3D_ApplyRasterizerState", ref setterCount);
        _fnVerifySampler = (delegate* unmanaged[Cdecl]<nint, int, nint, FNA3D.FNA3D_SamplerState*, void>)TryExport(lib, "FNA3D_VerifySampler", ref setterCount);
        _fnVerifyVertexSampler = (delegate* unmanaged[Cdecl]<nint, int, nint, FNA3D.FNA3D_SamplerState*, void>)TryExport(lib, "FNA3D_VerifyVertexSampler", ref setterCount);
        _fnApplyVertexBufferBindings = (delegate* unmanaged[Cdecl]<nint, FNA3D.FNA3D_VertexBufferBinding*, int, byte, int, void>)TryExport(lib, "FNA3D_ApplyVertexBufferBindings", ref setterCount);
        _fnApplyEffect = (delegate* unmanaged[Cdecl]<nint, nint, uint, nint, void>)TryExport(lib, "FNA3D_ApplyEffect", ref setterCount);
        _fnSetBlendFactor = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, Color*, void>)TryExport(lib, "FNA3D_SetBlendFactor", ref setterCount);
        _fnSetMultiSampleMask = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, void>)TryExport(lib, "FNA3D_SetMultiSampleMask", ref setterCount);
        _fnSetReferenceStencil = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, void>)TryExport(lib, "FNA3D_SetReferenceStencil", ref setterCount);

        if (NativeLibrary.TryGetExport(lib, "FNA3D_SubmitDrawIndexedBatch", out IntPtr batchAddr) && batchAddr != IntPtr.Zero)
        {
            _fnSubmitDrawIndexedBatch = (delegate* unmanaged[Cdecl]<nint, DrawIndexedBatchPacket*, void>)batchAddr;
            hasBatch = true;
        }
        else
        {
            _fnSubmitDrawIndexedBatch = null;
        }

        return setterCount > 0 || hasBatch;
    }

    private static IntPtr TryExport(IntPtr lib, string name, ref int count)
    {
        if (NativeLibrary.TryGetExport(lib, name, out IntPtr addr) && addr != IntPtr.Zero)
        {
            count++;
            return addr;
        }
        return IntPtr.Zero;
    }

    private static int InstallStatelessSetterHooks(List<IDisposable> created, DetourConfig order)
    {
        int hooks = 0;
        Type t = typeof(FNA3D);

        if (_fnSetViewport != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SetViewport), AnyFlags), (SetViewportHook)OnSetViewport, order);
        if (_fnSetScissorRect != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SetScissorRect), AnyFlags), (SetScissorHook)OnSetScissorRect, order);
        if (_fnSetBlendState != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SetBlendState), AnyFlags), (SetBlendHook)OnSetBlendState, order);
        if (_fnSetDepthStencilState != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SetDepthStencilState), AnyFlags), (SetDepthHook)OnSetDepthStencilState, order);
        if (_fnApplyRasterizerState != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_ApplyRasterizerState), AnyFlags), (ApplyRasterHook)OnApplyRasterizerState, order);
        if (_fnVerifySampler != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_VerifySampler), AnyFlags), (VerifySamplerHook)OnVerifySampler, order);
        if (_fnVerifyVertexSampler != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_VerifyVertexSampler), AnyFlags), (VerifySamplerHook)OnVerifyVertexSampler, order);
        if (_fnApplyVertexBufferBindings != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_ApplyVertexBufferBindings), AnyFlags), (ApplyVbHook)OnApplyVertexBufferBindings, order);
        if (_fnApplyEffect != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_ApplyEffect), AnyFlags), (ApplyEffectHook)OnApplyEffect, order);
        if (_fnSetBlendFactor != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SetBlendFactor), AnyFlags), (SetBlendFactorHook)OnSetBlendFactor, order);
        if (_fnSetMultiSampleMask != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SetMultiSampleMask), AnyFlags), (SetIntHook)OnSetMultiSampleMask, order);
        if (_fnSetReferenceStencil != null)
            hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SetReferenceStencil), AnyFlags), (SetIntHook)OnSetReferenceStencil, order);

        hooks += TryHook(created, t.GetMethod(nameof(FNA3D.FNA3D_SupportsHardwareInstancing), AnyFlags), (SupportsInstancingHook)OnSupportsHardwareInstancing, order);
        return hooks;
    }

    private static int InstallBatchedDrawHooks(List<IDisposable> created, DetourConfig order)
    {
        int hooks = 0;
        Type gd = typeof(GraphicsDevice);

        // Verify all required internal fields exist before replacing draw entrypoints.
        if (gd.GetField("GLDevice", AnyFlags) is null ||
            gd.GetField("currentBlend", AnyFlags) is null ||
            gd.GetField("nextBlend", AnyFlags) is null ||
            gd.GetField("currentDepthStencil", AnyFlags) is null ||
            gd.GetField("nextDepthStencil", AnyFlags) is null ||
            gd.GetField("modifiedSamplers", AnyFlags) is null ||
            gd.GetField("modifiedVertexSamplers", AnyFlags) is null ||
            gd.GetField("vertexBufferBindings", AnyFlags) is null ||
            gd.GetField("nativeBufferBindings", AnyFlags) is null ||
            gd.GetField("vertexBufferCount", AnyFlags) is null ||
            gd.GetField("vertexBuffersUpdated", AnyFlags) is null)
        {
            return 0;
        }

        MethodInfo? drawIndexed = gd.GetMethod(
            nameof(GraphicsDevice.DrawIndexedPrimitives), AnyFlags, null,
            new[] { typeof(PrimitiveType), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) }, null);
        MethodInfo? drawInstanced = gd.GetMethod(
            nameof(GraphicsDevice.DrawInstancedPrimitives), AnyFlags, null,
            new[] { typeof(PrimitiveType), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) }, null);
        MethodInfo? drawPrims = gd.GetMethod(
            nameof(GraphicsDevice.DrawPrimitives), AnyFlags, null,
            new[] { typeof(PrimitiveType), typeof(int), typeof(int) }, null);

        hooks += TryHook(created, drawIndexed, (DrawIndexedHook)OnDrawIndexedPrimitives, order);
        hooks += TryHook(created, drawInstanced, (DrawInstancedHook)OnDrawInstancedPrimitives, order);
        hooks += TryHook(created, drawPrims, (DrawPrimitivesHook)OnDrawPrimitives, order);

        if (hooks > 0)
        {
            Type fna3d = typeof(FNA3D);
            TryHook(created, fna3d.GetMethod(nameof(FNA3D.FNA3D_BeginPassRestore), AnyFlags), (BeginPassRestoreHook)OnBeginPassRestore, order);
            TryHook(created, fna3d.GetMethod(nameof(FNA3D.FNA3D_EndPassRestore), AnyFlags), (EndPassRestoreHook)OnEndPassRestore, order);
        }
        return hooks;
    }

    private static int TryHook(List<IDisposable> created, MethodInfo? target, Delegate hook, DetourConfig order)
    {
        if (target is null) return 0;
        try
        {
            created.Add(new Hook(target, hook, order));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfBridge] Hook {target.DeclaringType?.Name}.{target.Name} skipped: {ex.Message}");
            return 0;
        }
    }

    // ---- SuppressGCTransition stateless setter hooks ----

    private static void OnSetViewport(SetViewportOrig orig, nint device, ref FNA3D.FNA3D_Viewport viewport)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, ref viewport); return; }
        fixed (FNA3D.FNA3D_Viewport* ptr = &viewport) _fnSetViewport(device, ptr);
    }

    private static void OnSetScissorRect(SetScissorOrig orig, nint device, ref Rectangle scissor)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, ref scissor); return; }
        fixed (Rectangle* ptr = &scissor) _fnSetScissorRect(device, ptr);
    }

    private static void OnSetBlendState(SetBlendOrig orig, nint device, ref FNA3D.FNA3D_BlendState state)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, ref state); return; }
        fixed (FNA3D.FNA3D_BlendState* ptr = &state) _fnSetBlendState(device, ptr);
    }

    private static void OnSetDepthStencilState(SetDepthOrig orig, nint device, ref FNA3D.FNA3D_DepthStencilState state)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, ref state); return; }
        fixed (FNA3D.FNA3D_DepthStencilState* ptr = &state) _fnSetDepthStencilState(device, ptr);
    }

    private static void OnApplyRasterizerState(ApplyRasterOrig orig, nint device, ref FNA3D.FNA3D_RasterizerState state)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, ref state); return; }
        fixed (FNA3D.FNA3D_RasterizerState* ptr = &state) _fnApplyRasterizerState(device, ptr);
    }

    private static void OnVerifySampler(VerifySamplerOrig orig, nint device, int index, nint texture, ref FNA3D.FNA3D_SamplerState sampler)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, index, texture, ref sampler); return; }
        fixed (FNA3D.FNA3D_SamplerState* ptr = &sampler) _fnVerifySampler(device, index, texture, ptr);
    }

    private static void OnVerifyVertexSampler(VerifySamplerOrig orig, nint device, int index, nint texture, ref FNA3D.FNA3D_SamplerState sampler)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, index, texture, ref sampler); return; }
        fixed (FNA3D.FNA3D_SamplerState* ptr = &sampler) _fnVerifyVertexSampler(device, index, texture, ptr);
    }

    private static void OnApplyVertexBufferBindings(ApplyVbOrig orig, nint device, FNA3D.FNA3D_VertexBufferBinding* bindings, int numBindings, byte bindingsUpdated, int baseVertex)
    {
        _lastVbDevice = null;
        if (!ThreadCheck.IsMainThread) { orig(device, bindings, numBindings, bindingsUpdated, baseVertex); return; }
        _fnApplyVertexBufferBindings(device, bindings, numBindings, bindingsUpdated, baseVertex);
    }

    private static void OnApplyEffect(ApplyEffectOrig orig, nint device, nint effect, uint pass, nint stateChanges)
    {
        // Program/shader switches require ApplyVertexBufferBindings on the next draw
        // (GLES3 runs MOJOSHADER_glProgramReady + attrib binds; Vulkan updates VB binding state).
        _lastVbDevice = null;
        if (!ThreadCheck.IsMainThread) { orig(device, effect, pass, stateChanges); return; }
        _fnApplyEffect(device, effect, pass, stateChanges);
    }

    private static void OnBeginPassRestore(BeginPassRestoreOrig orig, nint device, nint effect, nint stateChanges)
    {
        _lastVbDevice = null;
        orig(device, effect, stateChanges);
    }

    private static void OnEndPassRestore(EndPassRestoreOrig orig, nint device, nint effect)
    {
        _lastVbDevice = null;
        orig(device, effect);
    }

    private static void OnSetBlendFactor(SetBlendFactorOrig orig, nint device, ref Color blendFactor)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, ref blendFactor); return; }
        fixed (Color* ptr = &blendFactor) _fnSetBlendFactor(device, ptr);
    }

    private static void OnSetMultiSampleMask(SetIntOrig orig, nint device, int mask)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, mask); return; }
        _fnSetMultiSampleMask(device, mask);
    }

    private static void OnSetReferenceStencil(SetIntOrig orig, nint device, int reference)
    {
        if (!ThreadCheck.IsMainThread) { orig(device, reference); return; }
        _fnSetReferenceStencil(device, reference);
    }

    private static byte OnSupportsHardwareInstancing(SupportsInstancingOrig orig, nint device)
    {
        if (device != 0 && _cachedInstancingDevice == device)
        {
            return _cachedInstancingResult;
        }
        byte result = orig(device);
        if (device != 0)
        {
            _cachedInstancingDevice = device;
            _cachedInstancingResult = result;
        }
        return result;
    }

    // ---- Batched single-transition draw submission ----

    private static void OnDrawIndexedPrimitives(
        DrawIndexedOrig orig, GraphicsDevice self,
        PrimitiveType primitiveType, int baseVertex, int minVertexIndex, int numVertices, int startIndex, int primitiveCount)
    {
        if (!ThreadCheck.IsMainThread || self is null || self.Indices is null || self.RasterizerState is null)
        {
            orig(self!, primitiveType, baseVertex, minVertexIndex, numVertices, startIndex, primitiveCount);
            return;
        }

        SubmitBatchedDraw(
            self,
            primitiveType,
            baseVertex,
            minVertexIndex,
            numVertices,
            startIndex,
            primitiveCount,
            instanceCount: 1,
            indices: IndexBufferHandleRef(self.Indices),
            indexElementSize: self.Indices.IndexElementSize,
            drawFlags: 0u);
    }

    private static void OnDrawInstancedPrimitives(
        DrawInstancedOrig orig, GraphicsDevice self,
        PrimitiveType primitiveType, int baseVertex, int minVertexIndex, int numVertices, int startIndex, int primitiveCount, int instanceCount)
    {
        if (!ThreadCheck.IsMainThread || self is null || self.Indices is null || self.RasterizerState is null)
        {
            orig(self!, primitiveType, baseVertex, minVertexIndex, numVertices, startIndex, primitiveCount, instanceCount);
            return;
        }

        if (!IsHardwareInstancingSupported(self))
        {
            throw new NoSuitableGraphicsDeviceException("Your hardware does not support hardware instancing!");
        }

        SubmitBatchedDraw(
            self,
            primitiveType,
            baseVertex,
            minVertexIndex,
            numVertices,
            startIndex,
            primitiveCount,
            instanceCount,
            indices: IndexBufferHandleRef(self.Indices),
            indexElementSize: self.Indices.IndexElementSize,
            drawFlags: BatchFlagInstanced);
    }

    private static void OnDrawPrimitives(
        DrawPrimitivesOrig orig, GraphicsDevice self,
        PrimitiveType primitiveType, int vertexStart, int primitiveCount)
    {
        if (!ThreadCheck.IsMainThread || self is null || self.RasterizerState is null)
        {
            orig(self!, primitiveType, vertexStart, primitiveCount);
            return;
        }

        SubmitBatchedDraw(
            self,
            primitiveType,
            baseVertex: vertexStart,
            minVertexIndex: 0,
            numVertices: 0,
            startIndex: 0,
            primitiveCount: primitiveCount,
            instanceCount: 1,
            indices: 0,
            indexElementSize: IndexElementSize.SixteenBits,
            drawFlags: BatchFlagDrawNonIndexed);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SubmitBatchedDraw(
        GraphicsDevice dev,
        PrimitiveType primitiveType,
        int baseVertex,
        int minVertexIndex,
        int numVertices,
        int startIndex,
        int primitiveCount,
        int instanceCount,
        nint indices,
        IndexElementSize indexElementSize,
        uint drawFlags)
    {
        DrawIndexedBatchPacket packet = default;
        uint flags = drawFlags;

        // Stack-copied state structs ensure 100% GC safety even if cold pipeline creation runs.
        FNA3D.FNA3D_BlendState blendCopy;
        FNA3D.FNA3D_DepthStencilState depthCopy;
        FNA3D.FNA3D_RasterizerState rasterCopy;

        ref BlendState? curBlend = ref DeviceCurrentBlendRef(dev);
        BlendState? nextBlend = DeviceNextBlendRef(dev);

        if (!ReferenceEquals(curBlend, nextBlend))
        {
            if (nextBlend is not null)
            {
                blendCopy = BlendStateStructRef(nextBlend);
                packet.BlendState = (IntPtr)(&blendCopy);
                flags |= BatchFlagBlendState;
            }
            curBlend = nextBlend;
        }

        ref DepthStencilState? curDepth = ref DeviceCurrentDepthRef(dev);
        DepthStencilState? nextDepth = DeviceNextDepthRef(dev);
        if (!ReferenceEquals(curDepth, nextDepth))
        {
            if (nextDepth is not null)
            {
                depthCopy = DepthStateStructRef(nextDepth);
                packet.DepthStencilState = (IntPtr)(&depthCopy);
                flags |= BatchFlagDepthState;
            }
            curDepth = nextDepth;
        }

        RasterizerState rs = dev.RasterizerState;
        if (!GpuBandwidthFastPathPatch.IsRasterizerClean(dev, rs))
        {
            rasterCopy = RasterStateStructRef(rs);
            packet.RasterizerState = (IntPtr)(&rasterCopy);
            flags |= BatchFlagRasterState;
            GpuBandwidthFastPathPatch.RecordAppliedRasterizerState(dev);
        }

        // Stack-allocated dirty sampler lists (copied only for modified slots).
        BatchSamplerSlot* fragSlots = stackalloc BatchSamplerSlot[16];
        FNA3D.FNA3D_SamplerState* fragStates = stackalloc FNA3D.FNA3D_SamplerState[16];
        int fragCount = 0;

        bool lazyActive = PerfFixes.LazyTexturesPatch.Active;
        bool[] modS = DeviceModifiedSamplersRef(dev);
        bool hasDirtyFrag = modS.Length == 16
            ? ((Unsafe.As<bool, ulong>(ref modS[0]) | Unsafe.As<bool, ulong>(ref modS[8])) != 0UL)
            : true;
        if (hasDirtyFrag)
        {
            if (lazyActive)
            {
                PerfFixes.LazyTexturesPatch.PreResolveSamplers(dev);
            }
            Texture[] texArr = TexCollectionArrayRef(dev.Textures);
            SamplerState[] sampArr = SamplerCollectionArrayRef(dev.SamplerStates);
            int len = modS.Length;
            for (int i = 0; i < len; i++)
            {
                if (!modS[i]) continue;
                modS[i] = false;
                if (fragCount < 16)
                {
                    Texture? tex = texArr[i];
                    fragStates[fragCount] = SamplerStateStructRef(sampArr[i]);
                    fragSlots[fragCount].Texture = tex is not null ? TextureHandleRef(tex) : IntPtr.Zero;
                    fragSlots[fragCount].Sampler = (IntPtr)(fragStates + fragCount);
                    fragSlots[fragCount].Index = i;
                    fragSlots[fragCount].Pad = 0;
                    fragCount++;
                }
            }
            if (fragCount > 0)
            {
                packet.FragmentSamplers = (IntPtr)fragSlots;
                packet.FragmentSamplerCount = fragCount;
            }
        }

        BatchSamplerSlot* vertSlots = stackalloc BatchSamplerSlot[4];
        FNA3D.FNA3D_SamplerState* vertStates = stackalloc FNA3D.FNA3D_SamplerState[4];
        int vertCount = 0;

        bool[] modV = DeviceModifiedVertexSamplersRef(dev);
        bool hasDirtyVert = modV.Length == 4
            ? (Unsafe.As<bool, uint>(ref modV[0]) != 0u)
            : true;
        if (hasDirtyVert)
        {
            Texture[] vTexArr = TexCollectionArrayRef(dev.VertexTextures);
            SamplerState[] vSampArr = SamplerCollectionArrayRef(dev.VertexSamplerStates);
            int len = modV.Length;
            for (int j = 0; j < len; j++)
            {
                if (!modV[j]) continue;
                modV[j] = false;
                if (vertCount < 4)
                {
                    Texture? tex = vTexArr[j];
                    if (lazyActive && tex is not null)
                    {
                        Texture resolved = PerfFixes.LazyTexturesPatch.Bind(tex);
                        if (!ReferenceEquals(resolved, tex))
                        {
                            vTexArr[j] = resolved;
                            tex = resolved;
                        }
                    }
                    vertStates[vertCount] = SamplerStateStructRef(vSampArr[j]);
                    vertSlots[vertCount].Texture = tex is not null ? TextureHandleRef(tex) : IntPtr.Zero;
                    vertSlots[vertCount].Sampler = (IntPtr)(vertStates + vertCount);
                    vertSlots[vertCount].Index = j;
                    vertSlots[vertCount].Pad = 0;
                    vertCount++;
                }
            }
            if (vertCount > 0)
            {
                packet.VertexSamplers = (IntPtr)vertSlots;
                packet.VertexSamplerCount = vertCount;
            }
        }

        // Notify EntityReplayPatch unconditionally because SubmitBatchedDraw bypasses ApplySamplers.
        GpuBandwidthFastPathPatch.NotifyDirectDraw();

        int vbCount = DeviceVertexBufferCountRef(dev);
        ref bool vbUpdated = ref DeviceVertexBuffersUpdatedRef(dev);
        int vbBaseVertex = (drawFlags & BatchFlagDrawNonIndexed) != 0 ? 0 : baseVertex;
        FNA3D.FNA3D_VertexBufferBinding[] nativeBindings = DeviceNativeBufferBindingsRef(dev);

        if (vbCount < 0) vbCount = 0;
        if (vbCount > nativeBindings.Length) vbCount = nativeBindings.Length;

        if (vbUpdated && vbCount > 0)
        {
            VertexBufferBinding[] managedBindings = DeviceVertexBufferBindingsRef(dev);
            int limit = Math.Min(vbCount, managedBindings.Length);
            for (int i = 0; i < limit; i++)
            {
                VertexBuffer? vb = managedBindings[i].VertexBuffer;
                ref FNA3D.FNA3D_VertexBufferBinding dst = ref nativeBindings[i];
                if (vb is null)
                {
                    dst.vertexBuffer = 0;
                    dst.vertexDeclaration.vertexStride = 0;
                    dst.vertexDeclaration.elementCount = 0;
                    dst.vertexDeclaration.elements = 0;
                    dst.vertexOffset = 0;
                    dst.instanceFrequency = 0;
                    continue;
                }
                VertexDeclaration vd = vb.VertexDeclaration;
                dst.vertexBuffer = VertexBufferHandleRef(vb);
                dst.vertexDeclaration.vertexStride = vd.VertexStride;
                dst.vertexDeclaration.elementCount = VertexDeclElementsRef(vd).Length;
                dst.vertexDeclaration.elements = VertexDeclElementsPinRef(vd);
                dst.vertexOffset = managedBindings[i].VertexOffset;
                dst.instanceFrequency = managedBindings[i].InstanceFrequency;
            }
            vbCount = limit;
        }

        bool needApplyVb = vbCount > 0 &&
            (vbUpdated || !ReferenceEquals(dev, _lastVbDevice) || vbBaseVertex != _lastVbBaseVertex || vbCount != _lastVbCount);
        if (needApplyVb)
        {
            flags |= BatchFlagApplyVb;
            if (vbUpdated)
            {
                flags |= BatchFlagVbUpdated;
            }
            vbUpdated = false;
            _lastVbDevice = dev;
            _lastVbBaseVertex = vbBaseVertex;
            _lastVbCount = vbCount;
        }
        else if (vbUpdated)
        {
            vbUpdated = false;
        }

        packet.Indices = indices;
        packet.Flags = flags;
        packet.NumVertexBindings = vbCount;
        packet.PrimitiveType = (int)primitiveType;
        packet.BaseVertex = baseVertex;
        packet.MinVertexIndex = minVertexIndex;
        packet.NumVertices = numVertices;
        packet.StartIndex = startIndex;
        packet.PrimitiveCount = primitiveCount;
        packet.InstanceCount = instanceCount;
        packet.IndexElementSize = (int)indexElementSize;

        nint glDevice = DeviceGlRef(dev);
        if ((flags & BatchFlagApplyVb) != 0 && vbCount > 0 && nativeBindings.Length > 0)
        {
            fixed (FNA3D.FNA3D_VertexBufferBinding* vbPtr = &nativeBindings[0])
            {
                packet.VertexBindings = (IntPtr)vbPtr;
                _fnSubmitDrawIndexedBatch(glDevice, &packet);
            }
        }
        else
        {
            _fnSubmitDrawIndexedBatch(glDevice, &packet);
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
