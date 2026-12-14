using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 11 #26: GPU-instanced <see cref="SpriteBatch"/> quad expansion.
/// Replaces CPU 4-vertex (96 B/sprite) expansion &amp; upload with a compact IEEE-exact 40-byte
/// per-instance <see cref="SpriteInstance40"/> stream expanded in a 9-instruction vertex shader
/// over a static 4-vertex unit quad (<c>DrawInstancedPrimitives</c>).
/// <para>
/// Activates only for unrotated <see cref="SpriteSortMode.Deferred"/> batches with
/// <c>customEffect == null</c> and <c>numSprites &gt;= 24</c>. Mixed/rotated batches lazily
/// demote to FNA's quad buffer, and custom mod shaders are never intercepted.
/// </para>
/// </summary>
internal static unsafe class InstancedSpriteBatchPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int MinInstancedBatchSize = 24;
    private const int MaxInstancesPerChunk = 2048;
    private const int MaxSpriteArraySize = 699050;

    // Compiled fx_2_0 (vs_3_0 + ps_3_0) shader expanding SpriteInstance40 over a 4-vertex unit quad.
    // Source: MatrixTransform (c0..c3) column-major dot-product matching FNA SpriteEffect.fx byte-for-byte.
    private static readonly byte[] InstancedSpriteEffectBytes = Convert.FromBase64String(
        "AQn//vAAAAAAAAAAAwAAAAIAAABgAAAAAAAAAAAAAAAEAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAATWF0cml4VHJhbnNmb3JtAAoAAAAEAAAAjAAAAAAAAAAAAAAAAAAAAA8AAABUZXh0dXJlU2FtcG" +
        "xlcgAAAQAAABAAAAAEAAAAAAAAAAAAAAAAAAAAAgAAAA8AAAAEAAAAAAAAAAAAAAAAAAAABgAAAFBhc3MwAAAAEAAAAFNwcml0ZUluc3RhbmN" +
        "lZAACAAAAAQAAAAQAAAADAAAABAAAACAAAAAAAAAAAAAAAHQAAACIAAAAAAAAAAAAAADcAAAAAAAAAAEAAADQAAAAAAAAAAIAAACSAAAAAAAA" +
        "AKQAAACgAAAAkwAAAAAAAAC8AAAAuAAAAAAAAAACAAAAAAAAAAAAAAD/////AQAAAAAAAADUAAAAAAP///7/IQBDVEFCHAAAAFcAAAAAA///A" +
        "QAAABwAAAAAAAAgUAAAADAAAAADAAAAAQACAEAAAAAAAAAAVGV4dHVyZVNhbXBsZXIAqwQADAABAAEAAQAAAAAAAABwc18zXzAATWljcm9zb2" +
        "Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlciAxMC4xAKsfAAACCgAAgAAAD5AfAAACBQAAgAEAA5AfAAACAAAAkAAID6BCAAADAAAPgAEA5JA" +
        "ACOSgBQAAAwAID4AAAOSAAADkkP//AAAAAAAAAAAAAP////8AAAAAAAAAANwBAAAAA/7//v8xAENUQUIcAAAAlwAAAAAD/v8BAAAAHAAAAAAA" +
        "ACCQAAAAMAAAAAIAAAAEAAIAQAAAAFAAAABNYXRyaXhUcmFuc2Zvcm0AAwADAAQABAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB2c18zXzAATWljcm9zb2Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlci" +
        "AxMC4xAKtRAAAFBAAPoAAAgD8AAAAAAAAAAAAAAAAfAAACAAAAgAAAD5AfAAACBQAAgAEAD5AfAAACBQABgAIAD5AfAAACCgAAgAMAD5AfAAA" +
        "CBQACgAQAD5AfAAACAAAAgAAAD+AfAAACCgAAgAEAD+AfAAACBQAAgAIAA+ABAAACAAADgAAA5JAEAAAEAQADgAAA5IABAO6QAQDkkAQAAAQB" +
        "AAyABAAAkAQARKAEABSgCQAAAwAAAeABAOSAAADkoAkAAAMAAALgAQDkgAEA5KAJAAADAAAE4AEA5IACAOSgCQAAAwAACOABAOSAAwDkoAQAA" +
        "AQCAAPgAADkgAIA7pACAOSQAQAAAgEAD+ADAOSQ//8AAA==");

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct SpriteInstance40
    {
        public float X;
        public float Y;
        public float W;
        public float H;
        public float U0;
        public float V0;
        public float DU;
        public float DV;
        public Color Color;
        public float Depth;
    }

    private sealed class BatchState
    {
        public SpriteInstance40[] Instances = new SpriteInstance40[2048];
        public bool InstancedActive;
    }

    private sealed class SharedResources : IDisposable
    {
        public readonly GraphicsDevice Device;
        public readonly int ResetEpoch;
        public readonly Effect Effect;
        public readonly EffectPass EffectPass;
        public readonly nint MatrixTransformPtr;
        public readonly VertexBuffer UnitQuadVb;
        public readonly IndexBuffer UnitQuadIb;
        public readonly DynamicVertexBuffer InstanceVb;
        public readonly VertexBufferBinding[] TwoStreamBindings;
        public readonly bool SupportsNoOverwrite;
        public int BufferOffset;

        public SharedResources(GraphicsDevice gd, int resetEpoch)
        {
            Device = gd;
            ResetEpoch = resetEpoch;
            SupportsNoOverwrite = FNA3D.FNA3D_SupportsNoOverwrite(DeviceGlRef(gd)) != 0;

            Effect = new Effect(gd, InstancedSpriteEffectBytes);
            EffectParameter? matParam = Effect.Parameters["MatrixTransform"];
            if (matParam is null)
            {
                Effect.Dispose();
                throw new InvalidOperationException("InstancedSprite effect missing MatrixTransform parameter");
            }

            MatrixTransformPtr = EffectParamValuesRef(matParam);
            EffectPass = Effect.CurrentTechnique.Passes[0];

            var unitDecl = new VertexDeclaration(
                8,
                new VertexElement(0, VertexElementFormat.Vector2, VertexElementUsage.Position, 0));
            UnitQuadVb = new VertexBuffer(gd, unitDecl, 4, BufferUsage.WriteOnly);
            UnitQuadVb.SetData(new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f),
            });

            UnitQuadIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, 6, BufferUsage.WriteOnly);
            UnitQuadIb.SetData(new short[] { 0, 1, 2, 3, 2, 1 });

            var instDecl = new VertexDeclaration(
                40,
                new VertexElement(0, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 0),
                new VertexElement(16, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 1),
                new VertexElement(32, VertexElementFormat.Color, VertexElementUsage.Color, 0),
                new VertexElement(36, VertexElementFormat.Single, VertexElementUsage.TextureCoordinate, 2));
            InstanceVb = new DynamicVertexBuffer(gd, instDecl, MaxInstancesPerChunk, BufferUsage.WriteOnly);

            TwoStreamBindings = new[]
            {
                new VertexBufferBinding(UnitQuadVb, 0, 0),
                new VertexBufferBinding(InstanceVb, 0, 1),
            };
        }

        public void Dispose()
        {
            try { InstanceVb.Dispose(); } catch { }
            try { UnitQuadIb.Dispose(); } catch { }
            try { UnitQuadVb.Dispose(); } catch { }
            try { Effect.Dispose(); } catch { }
        }
    }

    // ---- Zero-overhead [UnsafeAccessor] bindings for SpriteBatch & EffectParameter ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "GLDevice")]
    private static extern ref nint DeviceGlRef(GraphicsDevice dev);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "values")]
    private static extern ref nint EffectParamValuesRef(EffectParameter param);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "vertexBuffer")]
    private static extern ref DynamicVertexBuffer SpriteVertexBufferRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "indexBuffer")]
    private static extern ref IndexBuffer SpriteIndexBufferRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "spriteMatrixTransform")]
    private static extern ref nint SpriteMatrixTransformRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "spriteEffectPass")]
    private static extern ref EffectPass SpriteEffectPassRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "textureInfo")]
    private static extern ref Texture2D[] SpriteTextureInfoRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sortedSpriteInfos")]
    private static extern ref nint[] SpriteSortedInfosRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "numSprites")]
    private static extern ref int SpriteNumSpritesRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sortMode")]
    private static extern ref SpriteSortMode SpriteSortModeRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "blendState")]
    private static extern ref BlendState SpriteBlendStateRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "samplerState")]
    private static extern ref SamplerState SpriteSamplerStateRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "depthStencilState")]
    private static extern ref DepthStencilState SpriteDepthStateRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "rasterizerState")]
    private static extern ref RasterizerState SpriteRasterStateRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "transformMatrix")]
    private static extern ref Matrix SpriteTransformMatrixRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "customEffect")]
    private static extern ref Effect? SpriteCustomEffectRef(SpriteBatch sb);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "beginCalled")]
    private static extern ref bool SpriteBeginCalledRef(SpriteBatch sb);

    private delegate void BeginOrig(
        SpriteBatch self, SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState,
        DepthStencilState depthStencilState, RasterizerState rasterizerState, Effect effect, Matrix transformMatrix);
    private delegate void BeginHook(
        BeginOrig orig, SpriteBatch self, SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState,
        DepthStencilState depthStencilState, RasterizerState rasterizerState, Effect effect, Matrix transformMatrix);

    private delegate void PushSpriteOrig(
        SpriteBatch self, Texture2D texture,
        float sourceX, float sourceY, float sourceW, float sourceH,
        float destinationX, float destinationY, float destinationW, float destinationH,
        Color color, float originX, float originY, float rotationSin, float rotationCos, float depth, byte effects);
    private delegate void PushSpriteHook(
        PushSpriteOrig orig, SpriteBatch self, Texture2D texture,
        float sourceX, float sourceY, float sourceW, float sourceH,
        float destinationX, float destinationY, float destinationW, float destinationH,
        Color color, float originX, float originY, float rotationSin, float rotationCos, float depth, byte effects);

    private delegate void FlushBatchOrig(SpriteBatch self);
    private delegate void FlushBatchHook(FlushBatchOrig orig, SpriteBatch self);

    private static readonly ConditionalWeakTable<SpriteBatch, BatchState> BatchStates = new();
    private static SharedResources? _shared;
    private static bool _instancingDisabledPermanently;
    private static int _spriteQuadElementSize;

    // Compiled typed accessors for private nested-struct array fields (vertexInfo, spriteInfos)
    // because [UnsafeAccessor] requires exact runtime field type matching and rejects base System.Array.
    private static Func<SpriteBatch, Array>? _getVertexInfo;
    private static Action<SpriteBatch, Array>? _setVertexInfo;
    private static Func<SpriteBatch, Array>? _getSpriteInfos;
    private static Action<SpriteBatch, Array>? _setSpriteInfos;
    private static Type? _vertexInfoElementType;
    private static Type? _spriteInfoElementType;

    internal static bool EnsureTypedArrayAccessors()
    {
        if (_getVertexInfo is not null && _setVertexInfo is not null &&
            _getSpriteInfos is not null && _setSpriteInfos is not null &&
            _vertexInfoElementType is not null && _spriteInfoElementType is not null)
        {
            return true;
        }

        Type sbType = typeof(SpriteBatch);
        FieldInfo? vField = sbType.GetField("vertexInfo", AnyFlags);
        FieldInfo? sField = sbType.GetField("spriteInfos", AnyFlags);
        if (vField is null || sField is null ||
            !vField.FieldType.IsArray || !sField.FieldType.IsArray)
        {
            return false;
        }

        Type? vElem = vField.FieldType.GetElementType();
        Type? sElem = sField.FieldType.GetElementType();
        if (vElem is null || sElem is null)
        {
            return false;
        }

        ParameterExpression sbParam = Expression.Parameter(sbType, "sb");
        ParameterExpression arrParam = Expression.Parameter(typeof(Array), "arr");

        _getVertexInfo = Expression.Lambda<Func<SpriteBatch, Array>>(
            Expression.Convert(Expression.Field(sbParam, vField), typeof(Array)), sbParam).Compile();
        _setVertexInfo = Expression.Lambda<Action<SpriteBatch, Array>>(
            Expression.Assign(Expression.Field(sbParam, vField), Expression.Convert(arrParam, vField.FieldType)),
            sbParam, arrParam).Compile();
        _getSpriteInfos = Expression.Lambda<Func<SpriteBatch, Array>>(
            Expression.Convert(Expression.Field(sbParam, sField), typeof(Array)), sbParam).Compile();
        _setSpriteInfos = Expression.Lambda<Action<SpriteBatch, Array>>(
            Expression.Assign(Expression.Field(sbParam, sField), Expression.Convert(arrParam, sField.FieldType)),
            sbParam, arrParam).Compile();
        _vertexInfoElementType = vElem;
        _spriteInfoElementType = sElem;
        return true;
    }

    internal static void DemoteIfInstanced(SpriteBatch? batch)
    {
        if (batch is not null && BatchStates.TryGetValue(batch, out BatchState? state) && state.InstancedActive)
        {
            DemoteToVertexInfo(batch, state);
        }
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();

        if (!string.Equals(Environment.GetEnvironmentVariable("TML_INSTANCED_SPRITEBATCH"), "1", StringComparison.Ordinal))
        {
            return created;
        }

        if (!config.HotLoopPooling && !config.TileBatching)
        {
            return created;
        }

        ResetState();

        Type sbType = typeof(SpriteBatch);
        Type? quadType = sbType.GetNestedType("VertexPositionColorTexture4", AnyFlags);
        if (quadType is null || Marshal.SizeOf(quadType) != sizeof(RenderHotPathPatch.FastSpriteQuad))
        {
            return created;
        }
        if (sbType.GetField("vertexBuffer", AnyFlags) is null ||
            sbType.GetField("indexBuffer", AnyFlags) is null ||
            sbType.GetField("spriteMatrixTransform", AnyFlags) is null ||
            sbType.GetField("spriteEffectPass", AnyFlags) is null ||
            !EnsureTypedArrayAccessors())
        {
            return created;
        }
        _spriteQuadElementSize = sizeof(RenderHotPathPatch.FastSpriteQuad);

        MethodInfo? beginMethod = sbType.GetMethod(
            nameof(SpriteBatch.Begin), AnyFlags, null,
            new[]
            {
                typeof(SpriteSortMode), typeof(BlendState), typeof(SamplerState),
                typeof(DepthStencilState), typeof(RasterizerState), typeof(Effect), typeof(Matrix),
            },
            null);
        MethodInfo? pushMethod = sbType.GetMethod("PushSprite", AnyFlags);
        MethodInfo? flushMethod = sbType.GetMethod("FlushBatch", AnyFlags);

        if (beginMethod is null || pushMethod is null || flushMethod is null)
        {
            return created;
        }

        // Priority 906 runs outside RenderHotPathPatch's IL hook on PushSprite/FlushBatch (905)
        // so demoted/rotated/custom-effect batches still benefit from Wave 10's NEON quad writer.
        var order = new DetourConfig("app.com.tmlpocket.perf.instancedsb", priority: 906);
        try
        {
            created.Add(new Hook(beginMethod, (BeginHook)OnBegin, order));
            created.Add(new Hook(pushMethod, (PushSpriteHook)OnPushSprite, order));
            created.Add(new Hook(flushMethod, (FlushBatchHook)OnFlushBatch, order));
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine("[MobilePerfInstancedSB] Active (40 B/sprite GPU instanced quad expansion, threshold=24).");
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--) created[i].Dispose();
            created.Clear();
            Console.WriteLine($"[MobilePerfInstancedSB] Skipped: {ex.Message}");
        }

        return created;
    }

    internal static void ResetState()
    {
        SharedResources? old = _shared;
        _shared = null;
        old?.Dispose();
        _instancingDisabledPermanently = false;
    }

    private static SharedResources? TryGetSharedResources(GraphicsDevice? gd)
    {
        if (_instancingDisabledPermanently || gd is null || gd.IsDisposed)
        {
            return null;
        }

        int epoch = GpuBandwidthFastPathPatch.DeviceResetEpoch;
        SharedResources? res = _shared;
        if (res is not null && ReferenceEquals(res.Device, gd) && res.ResetEpoch == epoch)
        {
            return res;
        }

        if (!Fna3dNativeBridgePatch.IsHardwareInstancingSupported(gd))
        {
            _instancingDisabledPermanently = true;
            return null;
        }

        try
        {
            var created = new SharedResources(gd, epoch);
            _shared?.Dispose();
            _shared = created;
            return created;
        }
        catch (Exception ex)
        {
            _instancingDisabledPermanently = true;
            Console.WriteLine($"[MobilePerfInstancedSB] Disabled after shader init failure: {ex.Message}");
            return null;
        }
    }

    private static void OnBegin(
        BeginOrig orig, SpriteBatch self,
        SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState,
        DepthStencilState depthStencilState, RasterizerState rasterizerState, Effect effect, Matrix transformMatrix)
    {
        orig(self, sortMode, blendState, samplerState, depthStencilState, rasterizerState, effect, transformMatrix);

        BatchState state = BatchStates.GetOrCreateValue(self);
        state.InstancedActive =
            !_instancingDisabledPermanently &&
            sortMode == SpriteSortMode.Deferred &&
            effect is null &&
            SpriteNumSpritesRef(self) == 0 &&
            TryGetSharedResources(self.GraphicsDevice) is not null;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void OnPushSprite(
        PushSpriteOrig orig, SpriteBatch self, Texture2D texture,
        float sourceX, float sourceY, float sourceW, float sourceH,
        float destinationX, float destinationY, float destinationW, float destinationH,
        Color color, float originX, float originY, float rotationSin, float rotationCos, float depth, byte effects)
    {
        if (!BatchStates.TryGetValue(self, out BatchState? state) || !state.InstancedActive)
        {
            orig(self, texture, sourceX, sourceY, sourceW, sourceH, destinationX, destinationY, destinationW, destinationH, color, originX, originY, rotationSin, rotationCos, depth, effects);
            return;
        }

        // Any rotation (non-identity sin/cos) demotes this batch cleanly to 4-vertex quads.
        if (rotationSin != 0f || rotationCos != 1f)
        {
            DemoteToVertexInfo(self, state);
            orig(self, texture, sourceX, sourceY, sourceW, sourceH, destinationX, destinationY, destinationW, destinationH, color, originX, originY, rotationSin, rotationCos, depth, effects);
            return;
        }

        ref int numSprites = ref SpriteNumSpritesRef(self);
        Texture2D[] texArr = SpriteTextureInfoRef(self);
        if (numSprites >= texArr.Length)
        {
            if (texArr.Length >= MaxSpriteArraySize)
            {
                if (!FlushInstanced(self, state, endBatch: false))
                {
                    DemoteToVertexInfo(self, state);
                    orig(self, texture, sourceX, sourceY, sourceW, sourceH, destinationX, destinationY, destinationW, destinationH, color, originX, originY, rotationSin, rotationCos, depth, effects);
                    return;
                }
                texArr = SpriteTextureInfoRef(self);
            }
            else
            {
                int newSize = Math.Min(texArr.Length * 2, MaxSpriteArraySize);
                GrowSpriteBatchArrays(self, state, newSize);
                texArr = SpriteTextureInfoRef(self);
            }
        }

        if (state.Instances.Length < texArr.Length)
        {
            Array.Resize(ref state.Instances, texArr.Length);
        }

        ref SpriteInstance40 dst = ref state.Instances[numSprites];
        dst.X = destinationX - originX * destinationW;
        dst.Y = destinationY - originY * destinationH;
        dst.W = destinationW;
        dst.H = destinationH;

        if ((effects & 1) == 0)
        {
            dst.U0 = sourceX;
            dst.DU = sourceW;
        }
        else
        {
            dst.U0 = sourceX + sourceW;
            dst.DU = -sourceW;
        }

        if ((effects & 2) == 0)
        {
            dst.V0 = sourceY;
            dst.DV = sourceH;
        }
        else
        {
            dst.V0 = sourceY + sourceH;
            dst.DV = -sourceH;
        }

        dst.Color = color;
        dst.Depth = depth;
        texArr[numSprites] = texture;
        numSprites++;
    }

    private static void OnFlushBatch(FlushBatchOrig orig, SpriteBatch self)
    {
        if (!BatchStates.TryGetValue(self, out BatchState? state) || !state.InstancedActive)
        {
            orig(self);
            return;
        }

        int count = SpriteNumSpritesRef(self);
        if (count == 0)
        {
            state.InstancedActive = false;
            orig(self);
            return;
        }

        if (count < MinInstancedBatchSize || SpriteCustomEffectRef(self) is not null)
        {
            DemoteToVertexInfo(self, state);
            orig(self);
            return;
        }

        if (!FlushInstanced(self, state, endBatch: true))
        {
            DemoteToVertexInfo(self, state);
            orig(self);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool FlushInstanced(SpriteBatch self, BatchState state, bool endBatch)
    {
        GraphicsDevice gd = self.GraphicsDevice;
        SharedResources? shared = TryGetSharedResources(gd);
        if (shared is null) return false;

        ref int numSprites = ref SpriteNumSpritesRef(self);
        int totalSprites = numSprites;
        if (totalSprites <= 0)
        {
            if (endBatch) state.InstancedActive = false;
            return true;
        }

        // Bind render states identical to SpriteBatch.PrepRenderState().
        gd.BlendState = SpriteBlendStateRef(self);
        gd.SamplerStates[0] = SpriteSamplerStateRef(self);
        gd.DepthStencilState = SpriteDepthStateRef(self);
        gd.RasterizerState = SpriteRasterStateRef(self);

        Viewport viewport = gd.Viewport;
        float sx = (float)(2.0 / viewport.Width);
        float sy = (float)(-2.0 / viewport.Height);
        ref Matrix m = ref SpriteTransformMatrixRef(self);
        float* mat = (float*)shared.MatrixTransformPtr;
        mat[0] = sx * m.M11 - m.M14;
        mat[1] = sx * m.M21 - m.M24;
        mat[2] = sx * m.M31 - m.M34;
        mat[3] = sx * m.M41 - m.M44;
        mat[4] = sy * m.M12 + m.M14;
        mat[5] = sy * m.M22 + m.M24;
        mat[6] = sy * m.M32 + m.M34;
        mat[7] = sy * m.M42 + m.M44;
        mat[8] = m.M13;
        mat[9] = m.M23;
        mat[10] = m.M33;
        mat[11] = m.M43;
        mat[12] = m.M14;
        mat[13] = m.M24;
        mat[14] = m.M34;
        mat[15] = m.M44;

        shared.EffectPass.Apply();
        gd.Indices = shared.UnitQuadIb;

        Texture2D[] texArr = SpriteTextureInfoRef(self);
        SpriteInstance40[] instArr = state.Instances;
        VertexBufferBinding[] bindings = shared.TwoStreamBindings;

        int offset = 0;
        int remaining = totalSprites;
        while (remaining > 0)
        {
            int chunk = remaining > MaxInstancesPerChunk ? MaxInstancesPerChunk : remaining;
            int baseInstance;
            SetDataOptions opts;
            if (shared.BufferOffset + chunk > MaxInstancesPerChunk || !shared.SupportsNoOverwrite)
            {
                baseInstance = 0;
                opts = SetDataOptions.Discard;
            }
            else
            {
                baseInstance = shared.BufferOffset;
                opts = SetDataOptions.NoOverwrite;
            }

            fixed (SpriteInstance40* srcPtr = &instArr[offset])
            {
                shared.InstanceVb.SetDataPointerEXT(baseInstance * 40, (nint)srcPtr, chunk * 40, opts);
            }
            shared.BufferOffset = baseInstance + chunk;

            int runStart = 0;
            Texture2D curTex = texArr[offset];
            for (int k = 1; k < chunk; k++)
            {
                Texture2D nextTex = texArr[offset + k];
                if (!ReferenceEquals(nextTex, curTex))
                {
                    bindings[1] = new VertexBufferBinding(shared.InstanceVb, baseInstance + runStart, 1);
                    gd.SetVertexBuffers(bindings);
                    gd.Textures[0] = curTex;
                    gd.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, 4, 0, 2, k - runStart);
                    curTex = nextTex;
                    runStart = k;
                }
            }

            bindings[1] = new VertexBufferBinding(shared.InstanceVb, baseInstance + runStart, 1);
            gd.SetVertexBuffers(bindings);
            gd.Textures[0] = curTex;
            gd.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, 4, 0, 2, chunk - runStart);

            offset += chunk;
            remaining -= chunk;
        }

        // Restore SpriteBatch's standard VB/IB and SpriteEffect pass so downstream callers
        // (e.g. TileBatch.DrawBatch writing to GetVertexBuffers()[0]) see vanilla bindings.
        if (SpriteVertexBufferRef(self) is { } sbVb)
        {
            gd.SetVertexBuffer(sbVb);
        }
        if (SpriteIndexBufferRef(self) is { } sbIb)
        {
            gd.Indices = sbIb;
        }
        nint sbMatPtr = SpriteMatrixTransformRef(self);
        if (sbMatPtr != 0)
        {
            Buffer.MemoryCopy(mat, (void*)sbMatPtr, 64, 64);
        }
        SpriteEffectPassRef(self)?.Apply();

        numSprites = 0;
        if (endBatch)
        {
            state.InstancedActive = false;
        }
        return true;
    }

    private static void GrowSpriteBatchArrays(SpriteBatch self, BatchState state, int newSize)
    {
        Array vArr = _getVertexInfo!(self);
        Array newV = Array.CreateInstance(_vertexInfoElementType!, newSize);
        Array.Copy(vArr, newV, Math.Min(vArr.Length, newSize));
        _setVertexInfo!(self, newV);

        Array.Resize(ref SpriteTextureInfoRef(self), newSize);

        Array infoArr = _getSpriteInfos!(self);
        Array newInfo = Array.CreateInstance(_spriteInfoElementType!, newSize);
        Array.Copy(infoArr, newInfo, Math.Min(infoArr.Length, newSize));
        _setSpriteInfos!(self, newInfo);

        Array.Resize(ref SpriteSortedInfosRef(self), newSize);
        Array.Resize(ref state.Instances, newSize);
    }

    /// <summary>
    /// Losslessly expands buffered <see cref="SpriteInstance40"/> items back into FNA's
    /// <c>vertexInfo</c> 4-vertex quad array when a batch is demoted (small batch, rotated sprite,
    /// or direct <c>vertexInfo</c> access by <c>EntityReplayPatch</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DemoteToVertexInfo(SpriteBatch self, BatchState state)
    {
        state.InstancedActive = false;
        int count = SpriteNumSpritesRef(self);
        if (count <= 0) return;

        Array vArr = _getVertexInfo!(self);
        if (vArr.Length < count)
        {
            GrowSpriteBatchArrays(self, state, Math.Max(count, vArr.Length * 2));
            vArr = _getVertexInfo!(self);
        }
        ref byte rawBase = ref MemoryMarshal.GetArrayDataReference(vArr);
        fixed (byte* dstBytes = &rawBase)
        fixed (SpriteInstance40* srcBase = &state.Instances[0])
        {
            var dst = (RenderHotPathPatch.FastSpriteQuad*)dstBytes;
            for (int i = 0; i < count; i++)
            {
                SpriteInstance40 s = srcBase[i];
                float x0 = s.X;
                float y0 = s.Y;
                float x1 = x0 + s.W;
                float y1 = y0 + s.H;
                float u0 = s.U0;
                float v0 = s.V0;
                float u1 = u0 + s.DU;
                float v1 = v0 + s.DV;
                Color c = s.Color;
                float z = s.Depth;

                RenderHotPathPatch.FastSpriteQuad* q = dst + i;
                q->Position0 = new Vector3(x0, y0, z);
                q->Color0 = c;
                q->TextureCoordinate0 = new Vector2(u0, v0);
                q->Position1 = new Vector3(x1, y0, z);
                q->Color1 = c;
                q->TextureCoordinate1 = new Vector2(u1, v0);
                q->Position2 = new Vector3(x0, y1, z);
                q->Color2 = c;
                q->TextureCoordinate2 = new Vector2(u0, v1);
                q->Position3 = new Vector3(x1, y1, z);
                q->Color3 = c;
                q->TextureCoordinate3 = new Vector2(u1, v1);
            }
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
