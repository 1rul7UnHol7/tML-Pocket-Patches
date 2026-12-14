using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Liquid;
using Terraria.GameInput;
using Terraria.Graphics.Light;
using Terraria.Graphics.Shaders;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Reduces per-frame entity, particle, water-mask, and dynamic-light overhead during boss fights
/// and busy scenes across all Android devices:
/// <list type="bullet">
/// <item><c>#24 Main.DrawDust</c>: hoists loop-invariant <c>Lighting.GetColor</c> out of 10-step
/// dust trail loops and buckets shader-bearing dusts by <see cref="ArmorShaderData"/> to minimize
/// <see cref="SpriteBatch"/> Immediate-mode flushes.</item>
/// <item><c>#30 LiquidRenderer.SetWaveMaskData</c>: generation-gates GPU texture uploads so
/// <c>WaterShaderData.StepLiquids</c> skips redundant ~150 KiB <c>Texture2D.SetData</c> uploads
/// when <c>LiquidRenderer.PrepareDraw</c> has not produced new mask data.</item>
/// <item><c>#32 Main.DrawItems</c>: skips offscreen world items (&gt;256 px outside viewport) before
/// texture/lighting/mod draw callbacks.</item>
/// <item><c>#42 LightingEngine.AddLight</c>: drops sub-visible (&lt;=0.0185f) and far-offscreen
/// dynamic light emissions before appending to <c>_perFrameLights</c>.</item>
/// <item><c>#64 Main.DrawProjectiles</c>: buckets dyed minions/pets/grapples by desired shader ID
/// so interleaved dyed &amp; undyed projectiles stop thrashing <see cref="SpriteBatch"/> Begin/End.</item>
/// </list>
/// </summary>
internal static class EntityAndLightingFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const float ItemCullPaddingPx = 256f;
    private const float LightMinThreshold = 0.0185f;
    private const int LightAreaPaddingTiles = 40;

    private delegate void DrawItemDelegate(Main self, Item item, int whoami);
    private delegate void DrawProjDelegate(Main self, int i);

    private delegate void PrepareDrawOrig(LiquidRenderer self, Rectangle drawArea);
    private delegate void PrepareDrawHook(PrepareDrawOrig orig, LiquidRenderer self, Rectangle drawArea);
    private delegate void SetWaveMaskDataOrig(LiquidRenderer self, ref Texture2D texture);
    private delegate void SetWaveMaskDataHook(SetWaveMaskDataOrig orig, LiquidRenderer self, ref Texture2D texture);

    private delegate void AddLightOrig(LightingEngine self, int x, int y, Vector3 color);
    private delegate void AddLightHook(AddLightOrig orig, LightingEngine self, int x, int y, Vector3 color);

    // ---- #24 DrawDust reusable shader bucket & Dust.NewDust O(1) free-slot hint ----
    private static int[] _shadedDustIndices = new int[256];
    private static ArmorShaderData[] _shadedDustShaders = new ArmorShaderData[256];
    private static bool _dustVisualCullEnabled;
    private static int _firstFreeDustHint;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Draw")]
    private static extern void CallModDustDraw(ModDust modDust, Dust dust, Color alpha, float scale);

    // ---- #30 LiquidRenderer wave mask generation gate ----
    private sealed class WaveGenBox
    {
        public long Generation;
    }

    private static readonly ConditionalWeakTable<Texture2D, WaveGenBox> WaveTextureGens = new();
    private static long _waveMaskGeneration;

    // ---- #32 & #64 Main delegates ----
    private static DrawItemDelegate? _drawItem;
    private static DrawProjDelegate? _drawProj;
    private static readonly int[] ShadedProjIndices = new int[1000];
    private static readonly int[] ShadedProjShaders = new int[1000];

    // ---- #42 LightingEngine accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeProcessedArea")]
    private static extern ref Rectangle LightingActiveAreaRef(LightingEngine engine);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();
        _dustVisualCullEnabled = config.OffscreenVisualDrawCulling;

        var order = new DetourConfig("app.com.tmlpocket.perf.entitylight", priority: 900);

        bool deferDustToReplay = config.ReplayEntityDraws && !PerfPatchManager.HasStandalonePerformanceFixesMod();
        bool dustOk = !deferDustToReplay && TryInstallDrawDust(created, order);
        bool dustHintOk = TryInstallDustSlotHint(created, order);
        bool waveOk = TryInstallWaveMaskGate(created, order);
        bool itemsOk = TryInstallDrawItemsCull(created, order);
        bool lightOk = TryInstallAddLightCull(created, order);
        bool projOk = TryInstallDrawProjectilesBucket(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfEntityLight] Active: dustBucket={(dustOk ? "on" : "off")}, " +
                $"dustSlotHint={(dustHintOk ? "on" : "off")}, " +
                $"waveMaskGate={(waveOk ? "on" : "off")}, " +
                $"itemCull={(itemsOk ? "on" : "off")}, " +
                $"addLightCull={(lightOk ? "on" : "off")}, " +
                $"projShaderBucket={(projOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #24: Main.DrawDust shader bucketing & hoisted Lighting.GetColor
    // =========================================================================

    private static bool TryInstallDrawDust(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawDust = typeof(Main).GetMethod("DrawDust", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? modDustDraw = typeof(ModDust).GetMethod(
                "Draw", AnyFlags, null, new[] { typeof(Dust), typeof(Color), typeof(float) }, null);
            MethodInfo? fastDraw = typeof(EntityAndLightingFastPathPatch).GetMethod(
                nameof(TryFastDrawDust), AnyFlags, null, new[] { typeof(Main) }, null);
            if (drawDust is null || modDustDraw is null || fastDraw is null)
            {
                return false;
            }

            // EndOfChain ILHook so mod On_Main.DrawDust detours (e.g. Luminance ParticleManager) execute around us.
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "EntityLight.DrawDustFast", drawDust, fastDraw, config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfEntityLight] dustBucket skipped: {ex.Message}");
            return false;
        }
    }

    private static bool TryFastDrawDust(Main self)
    {
        Vector2 screenPosition = Main.screenPosition;
        int minX = (int)screenPosition.X - 1000;
        int minY = (int)screenPosition.Y - 1050;
        int maxX = (int)screenPosition.X + Main.screenWidth + 1000;
        int maxY = (int)screenPosition.Y + Main.screenHeight + 1050;
        // Union with zoomed-out camera bounds so boss zoom-out (Calamity/Infernum/WotG) never deletes visible dust.
        if (Main.Camera is not null && Main.GameViewMatrix is not null)
        {
            Vector2 scaledPos = Main.Camera.ScaledPosition;
            Vector2 scaledSize = Main.Camera.ScaledSize;
            int scaledMinX = (int)scaledPos.X - 1000;
            int scaledMinY = (int)scaledPos.Y - 1050;
            int scaledMaxX = (int)(scaledPos.X + scaledSize.X) + 1000;
            int scaledMaxY = (int)(scaledPos.Y + scaledSize.Y) + 1050;
            if (scaledMinX < minX) minX = scaledMinX;
            if (scaledMinY < minY) minY = scaledMinY;
            if (scaledMaxX > maxX) maxX = scaledMaxX;
            if (scaledMaxY > maxY) maxY = scaledMaxY;
        }

        SpriteBatch sb = Main.spriteBatch;
        Texture2D dustTex = TextureAssets.Dust.Value;
        Dust[] dusts = Main.dust;
        int limit = Math.Min(Main.maxDustToDraw, dusts.Length);
        bool useDustIndex = ActiveEntityIndexPatch.HasDustIndex;
        if (useDustIndex && ActiveEntityIndexPatch.ActiveDustCount == 0)
        {
            TimeLogger.DetailedDrawTime(24);
            return true;
        }
        bool visualCull = _dustVisualCullEnabled;
        int shadedCount = 0;

        sb.Begin(
            SpriteSortMode.Deferred,
            BlendState.AlphaBlend,
            SamplerState.PointClamp,
            DepthStencilState.None,
            RasterizerState.CullNone,
            null,
            Main.Transform);

        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<int> vMinX4 = Vector128.Create(minX - 4);
            Vector128<int> vMaxX = Vector128.Create(maxX);
            Vector128<int> vMinY4 = Vector128.Create(minY - 4);
            Vector128<int> vMaxY = Vector128.Create(maxY);

            int cur = useDustIndex ? ActiveEntityIndexPatch.NextActiveDust(-1, limit) : 0;
            while (cur < limit)
            {
                int i0 = cur;
                Dust d0 = dusts[i0];
                cur = useDustIndex ? ActiveEntityIndexPatch.NextActiveDust(i0, limit) : (i0 + 1);
                if (!d0.active)
                {
                    continue;
                }

                // Gather up to 4 active dusts for a single SIMD 4-wide viewport bounds test.
                int i1 = -1, i2 = -1, i3 = -1;
                Dust? d1 = null, d2 = null, d3 = null;
                while (cur < limit && d1 is null)
                {
                    int idx = cur;
                    cur = useDustIndex ? ActiveEntityIndexPatch.NextActiveDust(idx, limit) : (idx + 1);
                    if (dusts[idx].active) { i1 = idx; d1 = dusts[idx]; }
                }
                while (cur < limit && d2 is null)
                {
                    int idx = cur;
                    cur = useDustIndex ? ActiveEntityIndexPatch.NextActiveDust(idx, limit) : (idx + 1);
                    if (dusts[idx].active) { i2 = idx; d2 = dusts[idx]; }
                }
                while (cur < limit && d3 is null)
                {
                    int idx = cur;
                    cur = useDustIndex ? ActiveEntityIndexPatch.NextActiveDust(idx, limit) : (idx + 1);
                    if (dusts[idx].active) { i3 = idx; d3 = dusts[idx]; }
                }

                if (d3 is not null)
                {
                    Vector128<float> fx = Vector128.Create(d0.position.X, d1!.position.X, d2!.position.X, d3.position.X);
                    Vector128<float> fy = Vector128.Create(d0.position.Y, d1.position.Y, d2.position.Y, d3.position.Y);
                    Vector128<int> ix = AdvSimd.IsSupported ? AdvSimd.ConvertToInt32RoundToZero(fx) : Vector128.ConvertToInt32(fx);
                    Vector128<int> iy = AdvSimd.IsSupported ? AdvSimd.ConvertToInt32RoundToZero(fy) : Vector128.ConvertToInt32(fy);
                    Vector128<int> oob =
                        Vector128.LessThanOrEqual(ix, vMinX4) |
                        Vector128.GreaterThanOrEqual(ix, vMaxX) |
                        Vector128.LessThanOrEqual(iy, vMinY4) |
                        Vector128.GreaterThanOrEqual(iy, vMaxY);

                    uint mask = oob.ExtractMostSignificantBits();
                    if ((mask & 1u) != 0u) { d0.active = false; if (i0 < _firstFreeDustHint) _firstFreeDustHint = i0; }
                    else EmitOrBucketDust(sb, dustTex, d0, i0, screenPosition, visualCull, ref shadedCount);

                    if ((mask & 2u) != 0u) { d1.active = false; if (i1 < _firstFreeDustHint) _firstFreeDustHint = i1; }
                    else EmitOrBucketDust(sb, dustTex, d1, i1, screenPosition, visualCull, ref shadedCount);

                    if ((mask & 4u) != 0u) { d2.active = false; if (i2 < _firstFreeDustHint) _firstFreeDustHint = i2; }
                    else EmitOrBucketDust(sb, dustTex, d2, i2, screenPosition, visualCull, ref shadedCount);

                    if ((mask & 8u) != 0u) { d3.active = false; if (i3 < _firstFreeDustHint) _firstFreeDustHint = i3; }
                    else EmitOrBucketDust(sb, dustTex, d3, i3, screenPosition, visualCull, ref shadedCount);
                }
                else
                {
                    ProcessSingleDustBounds(sb, dustTex, d0, i0, minX, minY, maxX, maxY, screenPosition, visualCull, ref shadedCount);
                    if (d1 is not null) ProcessSingleDustBounds(sb, dustTex, d1, i1, minX, minY, maxX, maxY, screenPosition, visualCull, ref shadedCount);
                    if (d2 is not null) ProcessSingleDustBounds(sb, dustTex, d2, i2, minX, minY, maxX, maxY, screenPosition, visualCull, ref shadedCount);
                }
            }
        }
        else
        {
            for (int i = useDustIndex ? ActiveEntityIndexPatch.NextActiveDust(-1, limit) : 0;
                 i < limit;
                 i = useDustIndex ? ActiveEntityIndexPatch.NextActiveDust(i, limit) : (i + 1))
            {
                Dust dust = dusts[i];
                if (!dust.active)
                {
                    continue;
                }

                ProcessSingleDustBounds(sb, dustTex, dust, i, minX, minY, maxX, maxY, screenPosition, visualCull, ref shadedCount);
            }
        }

        sb.End();

        if (shadedCount > 0)
        {
            // Group shaded dusts by ArmorShaderData reference so each unique shader uses one Immediate batch.
            for (int i = 0; i < shadedCount; i++)
            {
                ArmorShaderData? shader = _shadedDustShaders[i];
                if (shader is null)
                {
                    continue;
                }

                sb.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.AlphaBlend,
                    SamplerState.PointClamp,
                    DepthStencilState.None,
                    RasterizerState.CullNone,
                    null,
                    Main.Transform);
                shader.Apply(null);

                bool needReapply = false;
                for (int j = i; j < shadedCount; j++)
                {
                    if (!ReferenceEquals(_shadedDustShaders[j], shader))
                    {
                        continue;
                    }

                    _shadedDustShaders[j] = null!;
                    Dust d = dusts[_shadedDustIndices[j]];
                    if (needReapply)
                    {
                        shader.Apply(null);
                        needReapply = false;
                    }

                    DrawSingleDust(sb, dustTex, d, screenPosition);
                    if (d.type >= Terraria.ID.DustID.Count)
                    {
                        needReapply = true;
                    }
                }

                sb.End();
            }
        }

        Main.pixelShader.CurrentTechnique.Passes[0].Apply();
        TimeLogger.DetailedDrawTime(25);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ProcessSingleDustBounds(
        SpriteBatch sb, Texture2D dustTex, Dust dust, int idx,
        int minX, int minY, int maxX, int maxY,
        Vector2 screenPosition, bool visualCull, ref int shadedCount)
    {
        int dx = (int)dust.position.X;
        int dy = (int)dust.position.Y;
        if (dx + 4 <= minX || dx >= maxX || dy + 4 <= minY || dy >= maxY)
        {
            dust.active = false;
            if (idx < _firstFreeDustHint)
            {
                _firstFreeDustHint = idx;
            }
            return;
        }

        EmitOrBucketDust(sb, dustTex, dust, idx, screenPosition, visualCull, ref shadedCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitOrBucketDust(
        SpriteBatch sb, Texture2D dustTex, Dust dust, int idx,
        Vector2 screenPosition, bool visualCull, ref int shadedCount)
    {
        if (visualCull && !ParallelAndLockPatch.ShouldDrawDust(dust))
        {
            return;
        }

        ArmorShaderData? shader = dust.shader;
        if (shader is not null)
        {
            if (shadedCount >= _shadedDustIndices.Length)
            {
                int nextCap = _shadedDustIndices.Length * 2;
                Array.Resize(ref _shadedDustIndices, nextCap);
                Array.Resize(ref _shadedDustShaders, nextCap);
            }

            _shadedDustIndices[shadedCount] = idx;
            _shadedDustShaders[shadedCount] = shader;
            shadedCount++;
            return;
        }

        DrawSingleDust(sb, dustTex, dust, screenPosition);
    }

    // =========================================================================
    // Dust.NewDust O(1) amortized free-slot cursor (eliminates O(N^2) scans)
    // =========================================================================

    private static bool TryInstallDustSlotHint(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? newDust = typeof(Dust).GetMethod(
                nameof(Dust.NewDust),
                AnyFlags,
                null,
                new[]
                {
                    typeof(Vector2), typeof(int), typeof(int), typeof(int),
                    typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float)
                },
                null);
            MethodInfo? updateDust = typeof(Dust).GetMethod(
                nameof(Dust.UpdateDust), AnyFlags, null, Type.EmptyTypes, null);
            if (newDust is null || updateDust is null)
            {
                return false;
            }

            GuardedHookResult newRes = IlConflictGuard.TryInstallILHook(
                "EntityLight.DustNewDustSlotHint", newDust, TryPatchDustNewDustSlotHint, config: order);
            if (newRes.Hook is null)
            {
                return false;
            }

            GuardedHookResult updRes = IlConflictGuard.TryInstallILHook(
                "EntityLight.DustUpdateResetHint", updateDust, TryPatchDustUpdateResetHint, config: order);
            if (updRes.Hook is null)
            {
                newRes.Hook.Dispose();
                return false;
            }

            created.Add(newRes.Hook);
            created.Add(updRes.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfEntityLight] dustSlotHint skipped: {ex.Message}");
            return false;
        }
    }

    private static bool TryPatchDustNewDustSlotHint(ILContext il)
    {
        MethodInfo? findFree = typeof(EntityAndLightingFastPathPatch).GetMethod(
            nameof(FindFirstFreeDustIndex), AnyFlags, null, Type.EmptyTypes, null);
        if (findFree is null)
        {
            return false;
        }

        var instrs = il.Instrs;
        for (int i = 0; i + 6 < instrs.Count; i++)
        {
            // Match vanilla `for (int i = 0; i < 6000; i++) { Dust dust = Main.dust[i]; ... }`
            if (instrs[i].OpCode != OpCodes.Ldc_I4_0)
            {
                continue;
            }

            if (!TryGetStlocIndex(instrs[i + 1], out int loopVar))
            {
                continue;
            }

            if (instrs[i + 2].OpCode != OpCodes.Br && instrs[i + 2].OpCode != OpCodes.Br_S)
            {
                continue;
            }

            // Verify Main.dust[loopVar] appears immediately inside the loop body.
            bool matchedBody = false;
            int searchEnd = Math.Min(instrs.Count - 2, i + 10);
            for (int k = i + 3; k < searchEnd; k++)
            {
                if (instrs[k].OpCode == OpCodes.Ldsfld &&
                    instrs[k].Operand is FieldReference fr &&
                    fr.Name == "dust" &&
                    TryGetLdlocIndex(instrs[k + 1], out int loadedVar) &&
                    loadedVar == loopVar &&
                    instrs[k + 2].OpCode == OpCodes.Ldelem_Ref)
                {
                    matchedBody = true;
                    break;
                }
            }

            if (!matchedBody)
            {
                continue;
            }

            instrs[i].OpCode = OpCodes.Call;
            instrs[i].Operand = il.Import(findFree);
            return true;
        }

        return false;
    }

    private static bool TryPatchDustUpdateResetHint(ILContext il)
    {
        MethodInfo? resetHint = typeof(EntityAndLightingFastPathPatch).GetMethod(
            nameof(ResetFirstFreeDustHint), AnyFlags, null, Type.EmptyTypes, null);
        if (resetHint is null || il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        cursor.Emit(OpCodes.Call, il.Import(resetHint));
        return true;
    }

    internal static int FindFirstFreeDustIndex()
    {
        Dust[]? dusts = Main.dust;
        if (dusts is null)
        {
            return 0;
        }

        int len = Math.Min(6000, dusts.Length);
        int hint = _firstFreeDustHint;
        if ((uint)hint >= (uint)len)
        {
            hint = 0;
        }

        for (int i = hint; i < len; i++)
        {
            if (!dusts[i].active)
            {
                _firstFreeDustHint = i;
                return i;
            }
        }

        for (int i = 0; i < hint; i++)
        {
            if (!dusts[i].active)
            {
                _firstFreeDustHint = i;
                return i;
            }
        }

        _firstFreeDustHint = 0;
        return 6000;
    }

    private static void ResetFirstFreeDustHint()
    {
        _firstFreeDustHint = 0;
    }

    private static bool TryGetStlocIndex(Instruction instr, out int index)
    {
        if (instr.OpCode == OpCodes.Stloc_0) { index = 0; return true; }
        if (instr.OpCode == OpCodes.Stloc_1) { index = 1; return true; }
        if (instr.OpCode == OpCodes.Stloc_2) { index = 2; return true; }
        if (instr.OpCode == OpCodes.Stloc_3) { index = 3; return true; }
        if ((instr.OpCode == OpCodes.Stloc_S || instr.OpCode == OpCodes.Stloc) && instr.Operand is VariableDefinition vd)
        {
            index = vd.Index;
            return true;
        }

        index = -1;
        return false;
    }

    private static bool TryGetLdlocIndex(Instruction instr, out int index)
    {
        if (instr.OpCode == OpCodes.Ldloc_0) { index = 0; return true; }
        if (instr.OpCode == OpCodes.Ldloc_1) { index = 1; return true; }
        if (instr.OpCode == OpCodes.Ldloc_2) { index = 2; return true; }
        if (instr.OpCode == OpCodes.Ldloc_3) { index = 3; return true; }
        if ((instr.OpCode == OpCodes.Ldloc_S || instr.OpCode == OpCodes.Ldloc) && instr.Operand is VariableDefinition vd)
        {
            index = vd.Index;
            return true;
        }

        index = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DrawSingleDust(SpriteBatch sb, Texture2D dustTex, Dust dust, Vector2 screenPosition)
    {
        float scale = dust.GetVisualScale();
        int type = dust.type;

        // Hoist Lighting.GetColor once per dust instead of repeating up to 11x inside trail loops.
        Color baseLight = Lighting.GetColor((int)((double)dust.position.X + 4.0) / 16, (int)((double)dust.position.Y + 4.0) / 16);

        if ((type >= 130 && type <= 134) ||
            type == 278 ||
            (type >= 219 && type <= 223 && dust.fadeIn == 0f) ||
            ((type == 226 || type == 272) && dust.fadeIn == 0f))
        {
            float count = (Math.Abs(dust.velocity.X) + Math.Abs(dust.velocity.Y)) * 3f;
            if (count > 10f) count = 10f;
            Color trailColor = dust.GetAlpha(baseLight);
            Vector2 origin4 = new Vector2(4f, 4f);
            Vector2 basePos = dust.position - screenPosition;
            Vector2 vel = dust.velocity;
            for (int t = 0; (float)t < count; t++)
            {
                float trailScale = dust.scale * (1f - t * 0.1f);
                sb.Draw(dustTex, basePos - vel * t, dust.frame, trailColor, dust.rotation, origin4, trailScale, SpriteEffects.None, 0f);
            }
        }
        else if (type == 264 && dust.fadeIn == 0f)
        {
            float count = (Math.Abs(dust.velocity.X) + Math.Abs(dust.velocity.Y)) * 10f;
            if (count > 10f) count = 10f;
            Color alphaColor = dust.GetAlpha(baseLight) * 0.3f;
            Color tintedColor = dust.GetColor(alphaColor);
            Vector2 origin5 = new Vector2(5f, 5f);
            Vector2 basePos = dust.position - screenPosition;
            Vector2 vel = dust.velocity;
            for (int t = 0; (float)t < count; t++)
            {
                Vector2 pos = basePos - vel * t;
                float trailScale = dust.scale * (1f - t * 0.1f);
                sb.Draw(dustTex, pos, dust.frame, alphaColor, dust.rotation, origin5, trailScale, SpriteEffects.None, 0f);
                sb.Draw(dustTex, pos, dust.frame, tintedColor, dust.rotation, origin5, trailScale, SpriteEffects.None, 0f);
            }
        }

        Color newColor = (type == 6 || type == 15 || (type >= 59 && type <= 64)) ? Color.White : baseLight;
        newColor = dust.GetAlpha(newColor);
        if (type == 213)
        {
            scale = 1f;
        }

        ModDust? modDust = DustLoader.GetDust(type);
        if (modDust is not null)
        {
            if (modDust.PreDraw(dust))
            {
                CallModDustDraw(modDust, dust, newColor, scale);
            }

            if (newColor == Color.Black)
            {
                dust.active = false;
            }

            return;
        }

        Vector2 drawPos = dust.position - screenPosition;
        float visualRot = dust.GetVisualRotation();
        Vector2 origin = new Vector2(4f, 4f);
        sb.Draw(dustTex, drawPos, dust.frame, newColor, visualRot, origin, scale, SpriteEffects.None, 0f);
        if (dust.color.PackedValue != 0)
        {
            Color overlay = dust.GetColor(newColor);
            if (overlay.PackedValue != 0)
            {
                sb.Draw(dustTex, drawPos, dust.frame, overlay, visualRot, origin, scale, SpriteEffects.None, 0f);
            }
        }

        if (newColor == Color.Black)
        {
            dust.active = false;
        }
    }

    // =========================================================================
    // #30: Generation-gated LiquidRenderer.SetWaveMaskData upload skip
    // =========================================================================

    private static bool TryInstallWaveMaskGate(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? prepareDraw = typeof(LiquidRenderer).GetMethod(
                nameof(LiquidRenderer.PrepareDraw), AnyFlags, null, new[] { typeof(Rectangle) }, null);
            MethodInfo? setWaveMask = typeof(LiquidRenderer).GetMethod(
                nameof(LiquidRenderer.SetWaveMaskData), AnyFlags, null, new[] { typeof(Texture2D).MakeByRefType() }, null);
            if (prepareDraw is null || setWaveMask is null || HasExternalHooks(setWaveMask))
            {
                return false;
            }

            created.Add(new Hook(prepareDraw, (PrepareDrawHook)OnLiquidPrepareDraw, order));
            created.Add(new Hook(setWaveMask, (SetWaveMaskDataHook)OnSetWaveMaskData, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfEntityLight] waveMaskGate skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnLiquidPrepareDraw(PrepareDrawOrig orig, LiquidRenderer self, Rectangle drawArea)
    {
        orig(self, drawArea);
        _waveMaskGeneration++;
    }

    private static void OnSetWaveMaskData(SetWaveMaskDataOrig orig, LiquidRenderer self, ref Texture2D texture)
    {
        long gen = _waveMaskGeneration;
        if (gen > 0 && texture is not null && !texture.IsDisposed)
        {
            Rectangle area = self.GetCachedDrawArea();
            if (texture.Width >= area.Height && texture.Height >= area.Width)
            {
                WaveGenBox box = WaveTextureGens.GetOrCreateValue(texture);
                if (box.Generation == gen)
                {
                    return;
                }
            }
        }

        orig(self, ref texture);
        if (texture is not null && !texture.IsDisposed)
        {
            WaveTextureGens.GetOrCreateValue(texture).Generation = gen;
        }
    }

    // =========================================================================
    // #32: Offscreen item culling in Main.DrawItems
    // =========================================================================

    private static bool TryInstallDrawItemsCull(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawItems = typeof(Main).GetMethod(nameof(Main.DrawItems), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? drawItem = typeof(Main).GetMethod("DrawItem", AnyFlags, null, new[] { typeof(Item), typeof(int) }, null);
            MethodInfo? fastItems = typeof(EntityAndLightingFastPathPatch).GetMethod(
                nameof(TryFastDrawItems), AnyFlags, null, new[] { typeof(Main) }, null);
            if (drawItems is null || drawItem is null || fastItems is null)
            {
                return false;
            }

            _drawItem = (DrawItemDelegate)Delegate.CreateDelegate(typeof(DrawItemDelegate), drawItem);
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "EntityLight.DrawItemsFast", drawItems, fastItems, config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfEntityLight] itemCull skipped: {ex.Message}");
            return false;
        }
    }

    private static bool TryFastDrawItems(Main self)
    {
        DrawItemDelegate? drawItem = _drawItem;
        if (drawItem is null)
        {
            return false;
        }

        Vector2 screenPos = Main.screenPosition;
        float left = screenPos.X;
        float top = screenPos.Y;
        float right = left + Main.screenWidth;
        float bottom = top + Main.screenHeight;
        if (Main.Camera is not null)
        {
            Vector2 sp = Main.Camera.ScaledPosition;
            Vector2 ss = Main.Camera.ScaledSize;
            if (ss.X > 0f && ss.Y > 0f)
            {
                if (sp.X < left) left = sp.X;
                if (sp.Y < top) top = sp.Y;
                if (sp.X + ss.X > right) right = sp.X + ss.X;
                if (sp.Y + ss.Y > bottom) bottom = sp.Y + ss.Y;
            }
        }

        float minX = left - ItemCullPaddingPx;
        float minY = top - ItemCullPaddingPx;
        float maxX = right + ItemCullPaddingPx;
        float maxY = bottom + ItemCullPaddingPx;

        bool useItemIndex = ActiveEntityIndexPatch.HasItemIndex;
        if (useItemIndex && ActiveEntityIndexPatch.ActiveItemCount == 0)
        {
            return true;
        }

        Item[] items = Main.item;
        for (int i = useItemIndex ? ActiveEntityIndexPatch.NextActiveItem(-1, 400) : 0;
             i < 400;
             i = useItemIndex ? ActiveEntityIndexPatch.NextActiveItem(i, 400) : (i + 1))
        {
            Item item = items[i];
            if (!item.active || item.IsAir)
            {
                continue;
            }

            if (item.position.X + item.width < minX ||
                item.position.X > maxX ||
                item.position.Y + item.height < minY ||
                item.position.Y > maxY)
            {
                continue;
            }

            drawItem(self, item, i);
        }

        return true;
    }

    // =========================================================================
    // #42: LightingEngine.AddLight sub-visible & offscreen rejection
    // =========================================================================

    private static bool TryInstallAddLightCull(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type leType = typeof(LightingEngine);
            MethodInfo? addLight = leType.GetMethod(
                nameof(LightingEngine.AddLight),
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int), typeof(Vector3) },
                null);
            if (addLight is null || HasExternalHooks(addLight) ||
                leType.GetField("_activeProcessedArea", AnyFlags) is null)
            {
                return false;
            }

            created.Add(new Hook(addLight, (AddLightHook)OnAddLight, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfEntityLight] addLightCull skipped: {ex.Message}");
            return false;
        }
    }

    internal static bool ShouldRejectLight(int x, int y, Vector3 color, Rectangle activeArea)
    {
        if (color.X <= LightMinThreshold && color.Y <= LightMinThreshold && color.Z <= LightMinThreshold)
        {
            return true;
        }

        if (activeArea.Width > 0 && activeArea.Height > 0)
        {
            if (x < activeArea.X - LightAreaPaddingTiles ||
                x >= activeArea.X + activeArea.Width + LightAreaPaddingTiles ||
                y < activeArea.Y - LightAreaPaddingTiles ||
                y >= activeArea.Y + activeArea.Height + LightAreaPaddingTiles)
            {
                return true;
            }
        }

        return false;
    }

    private static void OnAddLight(AddLightOrig orig, LightingEngine self, int x, int y, Vector3 color)
    {
        if (ShouldRejectLight(x, y, color, LightingActiveAreaRef(self)))
        {
            return;
        }

        orig(self, x, y, color);
    }

    // =========================================================================
    // #64: Main.DrawProjectiles shader bucketing for dyed minions/pets/grapples
    // =========================================================================

    private static bool TryInstallDrawProjectilesBucket(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawProjs = typeof(Main).GetMethod("DrawProjectiles", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? drawProj = typeof(Main).GetMethod("DrawProj", AnyFlags, null, new[] { typeof(int) }, null);
            MethodInfo? fastProjs = typeof(EntityAndLightingFastPathPatch).GetMethod(
                nameof(TryFastDrawProjectiles), AnyFlags, null, new[] { typeof(Main) }, null);
            if (drawProjs is null || drawProj is null || fastProjs is null)
            {
                return false;
            }

            _drawProj = (DrawProjDelegate)Delegate.CreateDelegate(typeof(DrawProjDelegate), drawProj);
            // EndOfChain ILHook so mod On_Main.DrawProjectiles detours (e.g. Luminance PrimitivePixelationSystem) run cleanly.
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "EntityLight.DrawProjectilesFast", drawProjs, fastProjs, config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfEntityLight] projShaderBucket skipped: {ex.Message}");
            return false;
        }
    }

    private static bool TryFastDrawProjectiles(Main self)
    {
        DrawProjDelegate? drawProj = _drawProj;
        if (drawProj is null)
        {
            return false;
        }

        bool useProjIndex = ActiveEntityIndexPatch.HasProjIndex;
        if (useProjIndex && ActiveEntityIndexPatch.ActiveProjCount == 0)
        {
            TimeLogger.DetailedDrawTime(20);
            return true;
        }

        PlayerInput.SetZoom_MouseInWorld();
        Main.spriteBatch.Begin(
            SpriteSortMode.Deferred,
            BlendState.AlphaBlend,
            Main.DefaultSamplerState,
            DepthStencilState.None,
            Main.Rasterizer,
            null,
            Main.Transform);

        Main.CurrentDrawnEntity = null;
        Main.CurrentDrawnEntityShader = 0;

        Projectile[] projectiles = Main.projectile;
        bool ignoreErrors = Main.ignoreErrors;
        int shadedCount = 0;

        int projLimit = Math.Min(Main.maxProjectiles, Math.Min(projectiles.Length, ShadedProjIndices.Length));
        for (int i = useProjIndex ? ActiveEntityIndexPatch.NextActiveProjectile(-1, projLimit) : 0;
             i < projLimit;
             i = useProjIndex ? ActiveEntityIndexPatch.NextActiveProjectile(i, projLimit) : (i + 1))
        {
            Projectile p = projectiles[i];
            if (!p.active || p.type <= 0 || p.hide)
            {
                continue;
            }

            int shader = Main.GetProjectileDesiredShader(p);
            if (shader != 0)
            {
                ShadedProjIndices[shadedCount] = i;
                ShadedProjShaders[shadedCount] = shader;
                shadedCount++;
                continue;
            }

            DrawOneProjectile(self, drawProj, projectiles, i, ignoreErrors);
        }

        if (shadedCount > 1)
        {
            // Stable insertion sort by shader ID (typically <30 dyed minions/pets/grapples).
            for (int i = 1; i < shadedCount; i++)
            {
                int idxKey = ShadedProjIndices[i];
                int shaderKey = ShadedProjShaders[i];
                int j = i - 1;
                while (j >= 0 && ShadedProjShaders[j] > shaderKey)
                {
                    ShadedProjIndices[j + 1] = ShadedProjIndices[j];
                    ShadedProjShaders[j + 1] = ShadedProjShaders[j];
                    j--;
                }

                ShadedProjIndices[j + 1] = idxKey;
                ShadedProjShaders[j + 1] = shaderKey;
            }
        }

        for (int i = 0; i < shadedCount; i++)
        {
            DrawOneProjectile(self, drawProj, projectiles, ShadedProjIndices[i], ignoreErrors);
        }

        Main.CurrentDrawnEntity = null;
        Main.CurrentDrawnEntityShader = 0;
        Main.spriteBatch.End();
        TimeLogger.DetailedDrawTime(20);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DrawOneProjectile(Main self, DrawProjDelegate drawProj, Projectile[] projectiles, int index, bool ignoreErrors)
    {
        if (!ignoreErrors)
        {
            drawProj(self, index);
            return;
        }

        try
        {
            drawProj(self, index);
        }
        catch (Exception ex)
        {
            TimeLogger.DrawException(ex);
            projectiles[index].active = false;
        }
    }

    // ---- Helpers & cleanup ------------------------------------------------------------------

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private static void ResetState()
    {
        _waveMaskGeneration = 0;
        _dustVisualCullEnabled = false;
        _firstFreeDustHint = 0;
        Array.Clear(_shadedDustShaders, 0, _shadedDustShaders.Length);
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
