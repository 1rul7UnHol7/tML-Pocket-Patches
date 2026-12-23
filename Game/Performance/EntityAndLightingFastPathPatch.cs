using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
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
/// <item><c>#64 Main.DrawProjectiles</c>: draws projectiles in index order.</item>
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

    // ---- Dust.NewDust O(1) free-slot hint ----
    private static int _firstFreeDustHint;

    // ---- #30 LiquidRenderer wave mask generation gate ----
    private sealed class WaveGenBox
    {
        public long Generation;
        public WaveGenBox? Owner;
    }

    private static readonly ConditionalWeakTable<Texture2D, WaveGenBox> WaveTextureGens = new();
    private static readonly ConditionalWeakTable<LiquidRenderer, WaveGenBox> WaveRendererGens = new();

    // ---- #32 & #64 Main delegates ----
    private static DrawItemDelegate? _drawItem;
    private static DrawProjDelegate? _drawProj;
    private static readonly ConditionalWeakTable<Type, StrongBox<bool>> CustomItemDraw = new();

    internal static bool OverridesWorldDraw(Type type) => CustomItemDraw.GetValue(type, static t =>
    {
        MethodInfo? draw = t.GetMethod(nameof(ModItem.PreDrawInWorld), [typeof(SpriteBatch), typeof(Color),
            typeof(Color), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(int)]);
        return new StrongBox<bool>(draw?.DeclaringType != typeof(ModItem) &&
            draw?.GetBaseDefinition().DeclaringType == typeof(ModItem));
    }).Value;

    // ---- #42 LightingEngine accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeProcessedArea")]
    private static extern ref Rectangle LightingActiveAreaRef(LightingEngine engine);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingProcessedArea")]
    private static extern ref Rectangle LightingWorkingAreaRef(LightingEngine engine);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();

        var order = new DetourConfig("app.com.tmlpocket.perf.entitylight", priority: 900);

        bool dustHintOk = TryInstallDustSlotHint(created, order);
        bool waveOk = TryInstallWaveMaskGate(created, order);
        bool itemsOk = TryInstallDrawItemsCull(created, order);
        bool lightOk = TryInstallAddLightCull(created, order);
        bool projOk = TryInstallDrawProjectiles(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfEntityLight] Active: " +
                $"dustSlotHint={(dustHintOk ? "on" : "off")}, " +
                $"waveMaskGate={(waveOk ? "on" : "off")}, " +
                $"itemCull={(itemsOk ? "on" : "off")}, " +
                $"addLightCull={(lightOk ? "on" : "off")}, " +
                $"projectileOrder={(projOk ? "on" : "off")}.");
        }

        return created;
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
        long runBefore = EngineFastPathPatch.LiquidPrepareRunCount;
        orig(self, drawArea);
        if (!EngineFastPathPatch.LiquidPrepareHookActive || EngineFastPathPatch.LiquidPrepareRunCount != runBefore)
        {
            WaveRendererGens.GetOrCreateValue(self).Generation++;
        }
    }

    private static void OnSetWaveMaskData(SetWaveMaskDataOrig orig, LiquidRenderer self, ref Texture2D texture)
    {
        WaveGenBox renderer = WaveRendererGens.GetOrCreateValue(self);
        long gen = renderer.Generation;
        if (gen > 0 && texture is not null && !texture.IsDisposed)
        {
            Rectangle area = self.GetCachedDrawArea();
            if (texture.Width >= area.Height && texture.Height >= area.Width)
            {
                WaveGenBox box = WaveTextureGens.GetOrCreateValue(texture);
                if (box.Owner == renderer && box.Generation == gen)
                {
                    return;
                }
            }
        }

        orig(self, ref texture);
        if (texture is not null && !texture.IsDisposed)
        {
            WaveGenBox box = WaveTextureGens.GetOrCreateValue(texture);
            box.Owner = renderer;
            box.Generation = gen;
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

    internal static void ComputeZoomedItemCullBounds(
        Vector2 screenPos,
        int screenWidth,
        int screenHeight,
        Vector2? cameraScaledPos,
        Vector2? cameraScaledSize,
        Vector2 zoom,
        float padding,
        out float minX,
        out float minY,
        out float maxX,
        out float maxY)
    {
        float left = screenPos.X;
        float top = screenPos.Y;
        float right = left + screenWidth;
        float bottom = top + screenHeight;

        if (cameraScaledPos is { } sp && cameraScaledSize is { } ss && ss.X > 0f && ss.Y > 0f)
        {
            if (sp.X < left) left = sp.X;
            if (sp.Y < top) top = sp.Y;
            if (sp.X + ss.X > right) right = sp.X + ss.X;
            if (sp.Y + ss.Y > bottom) bottom = sp.Y + ss.Y;
        }

        if (zoom.X > 0.05f && zoom.X < 1f)
        {
            float extraX = screenWidth * (1f / zoom.X - 1f) * 0.5f;
            float zLeft = screenPos.X - extraX;
            float zRight = screenPos.X + screenWidth + extraX;
            if (zLeft < left) left = zLeft;
            if (zRight > right) right = zRight;
        }

        if (zoom.Y > 0.05f && zoom.Y < 1f)
        {
            float extraY = screenHeight * (1f / zoom.Y - 1f) * 0.5f;
            float zTop = screenPos.Y - extraY;
            float zBottom = screenPos.Y + screenHeight + extraY;
            if (zTop < top) top = zTop;
            if (zBottom > bottom) bottom = zBottom;
        }

        minX = left - padding;
        minY = top - padding;
        maxX = right + padding;
        maxY = bottom + padding;
    }

    private static bool TryFastDrawItems(Main self)
    {
        DrawItemDelegate? drawItem = _drawItem;
        if (drawItem is null)
        {
            return false;
        }

        Item[]? items = Main.item;
        if (items is null)
        {
            return false;
        }

        Vector2? cameraPos = Main.Camera is not null ? Main.Camera.ScaledPosition : null;
        Vector2? cameraSize = Main.Camera is not null ? Main.Camera.ScaledSize : null;
        Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
        ComputeZoomedItemCullBounds(
            Main.screenPosition,
            Main.screenWidth,
            Main.screenHeight,
            cameraPos,
            cameraSize,
            zoom,
            ItemCullPaddingPx,
            out float minX,
            out float minY,
            out float maxX,
            out float maxY);

        int limit = Math.Min(Main.maxItems, items.Length);
        for (int i = 0; i < limit; i++)
        {
            Item item = items[i];
            if (item is null || !item.active || item.IsAir)
            {
                continue;
            }

            bool customWorldDraw = item.ModItem is not null &&
                OverridesWorldDraw(item.ModItem.GetType());
            float itemWidth = Math.Max(1f, item.width * Math.Max(1f, item.scale));
            float itemHeight = Math.Max(1f, item.height * Math.Max(1f, item.scale));
            if (!customWorldDraw && (item.position.X + itemWidth < minX ||
                item.position.X > maxX || item.position.Y + itemHeight < minY || item.position.Y > maxY))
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
        Rectangle active = LightingActiveAreaRef(self);
        Rectangle working = LightingWorkingAreaRef(self);
        Rectangle live = default;
        if (ParticleBudgetPatch.TryGetViewport(out float left, out float top, out float width, out float height))
        {
            live = new Rectangle((int)MathF.Floor(left / 16f), (int)MathF.Floor(top / 16f),
                (int)MathF.Ceiling(width / 16f) + 1, (int)MathF.Ceiling(height / 16f) + 1);
        }
        Rectangle union = UnionLightAreas(UnionLightAreas(active, working), live);
        if (ShouldRejectLight(x, y, color, union))
        {
            return;
        }

        orig(self, x, y, color);
    }

    internal static Rectangle UnionLightAreas(Rectangle a, Rectangle b)
    {
        if (a.Width <= 0 || a.Height <= 0) return b;
        if (b.Width <= 0 || b.Height <= 0) return a;
        int left = Math.Min(a.Left, b.Left);
        int top = Math.Min(a.Top, b.Top);
        int right = Math.Max(a.Right, b.Right);
        int bottom = Math.Max(a.Bottom, b.Bottom);
        return new Rectangle(left, top, right - left, bottom - top);
    }

    // =========================================================================
    // #64: Main.DrawProjectiles in vanilla index order
    // =========================================================================

    private static bool TryInstallDrawProjectiles(List<IDisposable> created, DetourConfig order)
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
            Console.WriteLine($"[MobilePerfEntityLight] projectileOrder skipped: {ex.Message}");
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
        // Preserve vanilla projectile index order. Shader bucketing is unsafe
        // because dyed and undyed projectiles can overlap, and the old scratch
        // arrays silently capped worlds at 1000 projectiles.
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
        int projLimit = Math.Min(Main.maxProjectiles, projectiles.Length);
        for (int i = 0; i < projLimit; i++)
        {
            Projectile p = projectiles[i];
            if (!p.active || p.type <= 0 || p.hide)
            {
                continue;
            }
            DrawOneProjectile(self, drawProj, projectiles, i, ignoreErrors);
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
        _firstFreeDustHint = 0;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
