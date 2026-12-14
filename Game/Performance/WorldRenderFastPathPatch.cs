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
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.GameContent.Liquid;
using Terraria.Graphics;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates world-layer CPU &amp; vertex bloat across cavern, underground, and surface scenes:
/// <list type="bullet">
/// <item><c>#18 Main.DrawBackground / OldDrawBackground</c>: collapses 9-slice/4-slice underground
/// background quads into single 16x16 quads (4x–9x fewer background vertices and lighting calls).</item>
/// <item><c>#21 TileDrawing.DrawSingleTile &amp; DrawLiquidBehindTiles</c>: early-exits pitch-black
/// plain solid terrain tiles before <c>GetTileDrawData</c>/<c>GetTileDrawTexture</c>, and switches
/// <c>DrawLiquidBehindTiles</c> to column-major with dry-viewport &amp; air-tile pre-culling.</item>
/// <item><c>#22 Main.DrawBlack</c>: column-major vertical run-length batching matching
/// <c>Main.tile[x, y]</c> memory layout + short-circuiting <c>HasFullWater</c> on dark/dry/walled tiles.</item>
/// <item><c>#23 WallDrawing.DrawWalls</c>: fast-inlined <c>FullTile</c> checking center tile before
/// cross-column neighbors, <c>IsLoaded</c>-gated <c>LoadWall</c>, hoisted outline texture/blend,
/// and bitmask-guarded <c>WallLoader</c> hooks.</item>
/// <item><c>#31 TileDrawing.PostDrawTiles</c>: skips empty <c>SpriteBatch.Begin/End</c> passes when
/// no special swaying tiles are queued in the viewport.</item>
/// </list>
/// </summary>
internal static class WorldRenderFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void DrawSingleTileOrig(
        TileDrawing self, TileDrawInfo drawData, bool solidLayer, int waterStyleOverride,
        Vector2 screenPosition, Vector2 screenOffset, int tileX, int tileY);
    private delegate void DrawSingleTileHook(
        DrawSingleTileOrig orig, TileDrawing self, TileDrawInfo drawData, bool solidLayer, int waterStyleOverride,
        Vector2 screenPosition, Vector2 screenOffset, int tileX, int tileY);

    private delegate void DrawLiquidBehindOrig(TileDrawing self, int waterStyleOverride);
    private delegate void DrawLiquidBehindHook(DrawLiquidBehindOrig orig, TileDrawing self, int waterStyleOverride);

    private delegate void PostDrawTilesOrig(TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets);
    private delegate void PostDrawTilesHook(PostDrawTilesOrig orig, TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets);

    private delegate void DrawBlackOrig(Main self, bool force);
    private delegate void DrawBlackHook(DrawBlackOrig orig, Main self, bool force);

    private delegate void DrawWallsOrig(WallDrawing self);
    private delegate void DrawWallsHook(DrawWallsOrig orig, WallDrawing self);

    private delegate void GetScreenDrawAreaDelegate(
        TileDrawing self, Vector2 screenPosition, Vector2 offSet,
        out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY);

    private delegate void DrawTileLiquidBehindDelegate(
        TileDrawing self, bool solidLayer, bool inFrontOfPlayers, int waterStyleOverride,
        Vector2 screenPosition, Vector2 screenOffset, int tileX, int tileY, Tile tileCache);

    private delegate Texture2D WallGetTileDrawTextureDelegate(WallDrawing self, Tile tile, int tileX, int tileY);

    // ---- #21 Plain solid terrain mask (safe to early-exit when tileLight == (0,0,0)) ----
    private static readonly int[] PlainTerrainTileIds =
    {
        0,   // Dirt
        1,   // Stone
        2,   // Grass
        23,  // CorruptGrass
        25,  // Ebonstone
        40,  // ClayBlock
        53,  // Sand
        56,  // Obsidian
        57,  // Ash
        59,  // Mud
        60,  // JungleGrass
        70,  // MushroomGrass
        109, // HallowedGrass
        112, // Ebonsand
        116, // Pearlsand
        117, // Pearlstone
        123, // Silt
        147, // SnowBlock
        161, // IceBlock
        163, // CorruptIce
        164, // HallowedIce
        199, // CrimsonGrass
        200, // FleshIce
        203, // Crimstone
        224, // Slush
        225, // Hive
        234, // Crimsand
        367, // Marble
        368, // Granite
        396, // Sandstone
        397, // HardenedSand
        398, // CorruptHardenedSand
        399, // CrimsonHardenedSand
        400, // CorruptSandstone
        401, // CrimsonSandstone
        402, // HallowHardenedSand
        403, // HallowSandstone
        633, // AshGrass
    };

    private static bool[] _plainDarkSkippableMask = Array.Empty<bool>();
    private static bool _hasGlobalEmitParticles;

    // ---- TileDrawing accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_localPlayer")]
    private static extern ref Player? TileDrawingLocalPlayerRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_specialsCount")]
    private static extern ref int[]? TileDrawingSpecialsCountRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_hatRackTileEntityPositions")]
    private static extern ref Dictionary<Point, int>? TileDrawingHatRacksRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_displayDollTileEntityPositions")]
    private static extern ref Dictionary<Point, int>? TileDrawingDisplayDollsRef(TileDrawing self);

    private static GetScreenDrawAreaDelegate? _getScreenDrawArea;
    private static DrawTileLiquidBehindDelegate? _drawTileLiquidBehind;

    // ---- WallDrawing accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tileArray")]
    private static extern ref Tilemap WallDrawingTileArrayRef(WallDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_shouldShowInvisibleWalls")]
    private static extern ref bool WallDrawingShowInvisibleRef(WallDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_glowPaintColors")]
    private static extern ref VertexColors WallDrawingGlowPaintRef(WallDrawing? self);

    private static WallGetTileDrawTextureDelegate? _wallGetTileDrawTexture;

    internal static bool CanDrawWallsRect => _wallGetTileDrawTexture is not null;
    internal static bool LastWallDrawSawAnimated { get; private set; }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();
        if (!config.TileBatching && !config.HotLoopPooling)
        {
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.worldrender", priority: 901);

        int bgSliceHooks = InstallBackgroundSliceCollapse(created, order);
        bool darkTileOk = TryInstallDarkPlainTileSkip(created, order);
        bool liquidBehindOk = TryInstallDrawLiquidBehindTiles(created, order);
        string drawBlackMode = TryInstallDrawBlack(created, order);
        string drawWallsMode = TryInstallDrawWalls(created, order);
        bool postDrawOk = TryInstallPostDrawTilesSkip(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfWorldRender] Active: bgSingleQuad={bgSliceHooks}/2, " +
                $"darkTileSkip={(darkTileOk ? "on" : "off")}, " +
                $"liquidBehindColMajor={(liquidBehindOk ? "on" : "off")}, " +
                $"drawBlackColMajor={drawBlackMode}, " +
                $"drawWallsFast={drawWallsMode}, " +
                $"postDrawEmptySkip={(postDrawOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #18: Collapse 9-slice & 4-slice underground background tiles to 1 quad
    // =========================================================================

    private static int InstallBackgroundSliceCollapse(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.bg.end", priority: null);
            MethodInfo? drawBg = typeof(Main).GetMethod("DrawBackground", AnyFlags, null, Type.EmptyTypes, null);
            if (drawBg is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Main.DrawBackgroundSingleQuad",
                    drawBg,
                    TryPatchBackgroundSliceThresholds,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            MethodInfo? oldDrawBg = typeof(Main).GetMethod("OldDrawBackground", AnyFlags, null, Type.EmptyTypes, null);
            if (oldDrawBg is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Main.OldDrawBackgroundSingleQuad",
                    oldDrawBg,
                    TryPatchBackgroundSliceThresholds,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] bgSingleQuad skipped: {ex.Message}");
        }

        return count;
    }

    private static bool TryPatchBackgroundSliceThresholds(ILContext il)
    {
        // Both DrawBackground and OldDrawBackground compute near the top:
        //   int num4 = (int)(255f * (1f - gfxQuality) + 140f * gfxQuality);  // 9-slice threshold
        //   int num5 = (int)(200f * (1f - gfxQuality) + 40f * gfxQuality);   // 4-slice threshold
        // Raising those thresholds to 256 bypasses the 9-quad and 4-quad CPU slice loops so every
        // underground/cavern/underworld background tile renders as 1 quad (matching Low quality's
        // single-quad path while preserving High quality everywhere else).
        int patched = 0;
        int scanLimit = Math.Min(il.Instrs.Count, 140);
        for (int i = 0; i + 4 < scanLimit; i++)
        {
            Instruction ins = il.Instrs[i];
            if (ins.OpCode == CecilOpCodes.Ldc_R4 && ins.Operand is float f)
            {
                if (f == 255f || f == 140f || f == 200f || f == 40f)
                {
                    // Verify gfxQuality is loaded within the next 6 instructions so we never touch unrelated constants.
                    bool nearGfxQuality = false;
                    int end = Math.Min(scanLimit, i + 7);
                    for (int k = i + 1; k < end; k++)
                    {
                        if (il.Instrs[k].OpCode == CecilOpCodes.Ldsfld &&
                            il.Instrs[k].Operand is FieldReference fr &&
                            fr.Name == "gfxQuality")
                        {
                            nearGfxQuality = true;
                            break;
                        }
                    }

                    if (nearGfxQuality)
                    {
                        ins.Operand = 256f;
                        patched++;
                    }
                }
            }
        }

        return patched >= 4;
    }

    // =========================================================================
    // #21a: Early exit pitch-black plain terrain tiles in TileDrawing.DrawSingleTile
    // =========================================================================

    private static bool TryInstallDarkPlainTileSkip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            _hasGlobalEmitParticles = HasAnyGlobalEmitParticlesHook();

            if (typeof(TileDrawing).GetField("_localPlayer", AnyFlags) is null)
            {
                return false;
            }

            MethodInfo? drawSingle = typeof(TileDrawing).GetMethod(
                "DrawSingleTile",
                AnyFlags,
                null,
                new[]
                {
                    typeof(TileDrawInfo), typeof(bool), typeof(int),
                    typeof(Vector2), typeof(Vector2), typeof(int), typeof(int),
                },
                null);
            if (drawSingle is null || HasExternalHooks(drawSingle))
            {
                return false;
            }

            BuildPlainDarkSkippableMask();
            created.Add(new Hook(drawSingle, (DrawSingleTileHook)OnDrawSingleTile, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] darkTileSkip skipped: {ex.Message}");
            return false;
        }
    }

    private static bool HasAnyGlobalEmitParticlesHook()
    {
        try
        {
            FieldInfo? field = typeof(TileLoader).GetField("HookEmitParticles", AnyFlags);
            if (field?.GetValue(null) is Array arr && arr.Length > 0)
            {
                return true;
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    private static void BuildPlainDarkSkippableMask()
    {
        int len = Math.Max(Main.tileSolid.Length, 700);
        bool[] mask = new bool[len];
        for (int i = 0; i < PlainTerrainTileIds.Length; i++)
        {
            int id = PlainTerrainTileIds[i];
            if ((uint)id >= (uint)mask.Length)
            {
                continue;
            }

            if (Main.tileLighted[id] ||
                (id < TileID.Sets.HasOutlines.Length && TileID.Sets.HasOutlines[id]) ||
                TileDrawBatchPatch.MayHaveTileDrawHooks(id))
            {
                continue;
            }

            mask[id] = true;
        }

        _plainDarkSkippableMask = mask;
    }

    private static void OnDrawSingleTile(
        DrawSingleTileOrig orig, TileDrawing self, TileDrawInfo drawData, bool solidLayer, int waterStyleOverride,
        Vector2 screenPosition, Vector2 screenOffset, int tileX, int tileY)
    {
        Tile tile = Main.tile[tileX, tileY];
        ushort type = tile.TileType;
        bool[] mask = _plainDarkSkippableMask;
        if ((uint)type < (uint)mask.Length && mask[type])
        {
            Player? player = TileDrawingLocalPlayerRef(self);
            if (player is not null &&
                !player.dangerSense &&
                !player.findTreasure &&
                !player.biomeSight &&
                !tile.IsTileFullbright &&
                !(tile.WallType > 0 && (tile.WallType == 318 || tile.IsWallFullbright)))
            {
                Color light = Lighting.GetColor(tileX, tileY);
                if (light.R == 0 && light.G == 0 && light.B == 0)
                {
                    if (_hasGlobalEmitParticles && !Main.gamePaused && Main.instance.IsActive)
                    {
                        TileLoader.EmitParticles(tileX, tileY, tile, type, tile.TileFrameX, tile.TileFrameY, light, true);
                    }
                    return;
                }
            }
        }

        orig(self, drawData, solidLayer, waterStyleOverride, screenPosition, screenOffset, tileX, tileY);
    }

    // =========================================================================
    // #21b: Column-major DrawLiquidBehindTiles + dry-viewport & air pre-cull
    // =========================================================================

    private static bool TryInstallDrawLiquidBehindTiles(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? target = typeof(TileDrawing).GetMethod(
                nameof(TileDrawing.DrawLiquidBehindTiles), AnyFlags, null, new[] { typeof(int) }, null);
            MethodInfo? getArea = typeof(TileDrawing).GetMethod(
                "GetScreenDrawArea",
                AnyFlags,
                null,
                new[]
                {
                    typeof(Vector2), typeof(Vector2),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                },
                null);
            MethodInfo? drawOne = typeof(TileDrawing).GetMethod(
                "DrawTile_LiquidBehindTile",
                AnyFlags,
                null,
                new[]
                {
                    typeof(bool), typeof(bool), typeof(int),
                    typeof(Vector2), typeof(Vector2), typeof(int), typeof(int), typeof(Tile),
                },
                null);
            if (target is null || getArea is null || drawOne is null || HasExternalHooks(target))
            {
                return false;
            }

            _getScreenDrawArea = (GetScreenDrawAreaDelegate)Delegate.CreateDelegate(typeof(GetScreenDrawAreaDelegate), getArea);
            _drawTileLiquidBehind = (DrawTileLiquidBehindDelegate)Delegate.CreateDelegate(typeof(DrawTileLiquidBehindDelegate), drawOne);
            created.Add(new Hook(target, (DrawLiquidBehindHook)OnDrawLiquidBehindTiles, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] liquidBehindColMajor skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnDrawLiquidBehindTiles(DrawLiquidBehindOrig orig, TileDrawing self, int waterStyleOverride)
    {
        if (!Main.drawToScreen && RenderTargetCachePatch.IsWaterCleanEmpty)
        {
            return;
        }

        Vector2 unscaledPosition = Main.Camera.UnscaledPosition;
        Vector2 offset = Main.drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange, Main.offScreenRange);
        _getScreenDrawArea!(
            self,
            unscaledPosition,
            offset + (unscaledPosition - Main.Camera.ScaledPosition),
            out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY);

        Tilemap tilemap = Main.tile;
        bool[] solidTop = Main.tileSolidTop;
        bool[] blocksWater = TileID.Sets.BlocksWaterDrawingBehindSelf;
        int xStart = firstTileX - 2;
        int xEnd = lastTileX + 2;
        int yStart = firstTileY;
        int yEnd = lastTileY + 4;

        // Column-major traversal matching Main.tile[x, y] layout; skip inactive/solidTop/blocking tiles
        // before calling DrawTile_LiquidBehindTile (which otherwise fetches 4 neighbor tiles first).
        for (int x = xStart; x < xEnd; x++)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                Tile tile = tilemap[x, y];
                if (!tile.HasTile || tile.IsActuated)
                {
                    continue;
                }

                ushort type = tile.TileType;
                if (solidTop[type] || (blocksWater[type] && tile.Slope == SlopeType.Solid))
                {
                    continue;
                }

                _drawTileLiquidBehind!(self, false, false, waterStyleOverride, unscaledPosition, offset, x, y, tile);
            }
        }
    }

    // =========================================================================
    // #22: Column-major Main.DrawBlack + HasFullWater gating
    // =========================================================================

    private static string TryInstallDrawBlack(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawBlack = typeof(Main).GetMethod("DrawBlack", AnyFlags, null, new[] { typeof(bool) }, null);
            if (drawBlack is null)
            {
                return "off";
            }

            if (!HasExternalHooks(drawBlack))
            {
                created.Add(new Hook(drawBlack, (DrawBlackHook)OnDrawBlack, order));
                return "on";
            }

            // Modded DrawBlack (e.g. Calamity/Infernum black-threshold ILHooks): preserve mod ILHooks
            // untouched while short-circuiting LiquidRenderer.HasFullWater on dry viewports.
            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.black.end", priority: null);
            GuardedHookResult ilRes = IlConflictGuard.TryInstallILHook(
                "Main.DrawBlackWaterGuard",
                drawBlack,
                TryPatchDrawBlackWaterGuard,
                skipIfExternalILHook: false,
                config: endOfChainOrder);
            if (ilRes.Hook is not null)
            {
                created.Add(ilRes.Hook);
                return "il-water";
            }

            return "off";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] drawBlackColMajor skipped: {ex.Message}");
            return "off";
        }
    }

    private static bool TryPatchDrawBlackWaterGuard(ILContext il)
    {
        MethodInfo? replacement = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(HasFullWaterFast), BindingFlags.Static | BindingFlags.NonPublic);
        if (replacement is null)
        {
            return false;
        }

        int replaced = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode == CecilOpCodes.Callvirt || ins.OpCode == CecilOpCodes.Call) &&
                ins.Operand is MethodReference mr &&
                mr.Name == "HasFullWater" &&
                mr.DeclaringType.FullName == "Terraria.GameContent.Liquid.LiquidRenderer" &&
                mr.Parameters.Count == 2)
            {
                ins.OpCode = CecilOpCodes.Call;
                ins.Operand = il.Import(replacement);
                replaced++;
            }
        }

        return replaced > 0;
    }

    private static bool HasFullWaterFast(LiquidRenderer renderer, int x, int y)
    {
        if (!Main.drawToScreen && RenderTargetCachePatch.IsWaterCleanEmpty)
        {
            return false;
        }

        return renderer.HasFullWater(x, y);
    }

    private static void OnDrawBlack(DrawBlackOrig orig, Main self, bool force)
    {
        if (Main.shimmerAlpha == 1f)
        {
            return;
        }

        bool drawToScreen = Main.drawToScreen;
        Vector2 screenPosition = Main.screenPosition;
        Vector2 offset = drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange, Main.offScreenRange);
        Color tileColor = Main.tileColor;
        int avg = (tileColor.R + tileColor.G + tileColor.B) / 3;
        float baseThreshold = (float)((double)avg * 0.4) / 255f;
        if (Lighting.Mode == LightMode.Retro)
        {
            baseThreshold = Math.Max(0f, (float)(tileColor.R - 55) / 255f);
        }
        else if (Lighting.Mode == LightMode.Trippy)
        {
            baseThreshold = Math.Max(0f, (float)(avg - 55) / 255f);
        }

        Point overdraw = Main.GetScreenOverdrawOffset();
        int padX = -Main.offScreenRange / 16 + overdraw.X;
        int padY = -Main.offScreenRange / 16 + overdraw.Y;
        int minX = (int)((screenPosition.X - offset.X) / 16f - 1f) + padX;
        int maxX = (int)((screenPosition.X + Main.screenWidth + offset.X) / 16f) + 2 - padX;
        int minY = (int)((screenPosition.Y - offset.Y) / 16f - 1f) + padY;
        int maxY = (int)((screenPosition.Y + Main.screenHeight + offset.Y) / 16f) + 5 - padY;

        int maxTilesX = Main.maxTilesX;
        int maxTilesY = Main.maxTilesY;
        if (minX < 0) minX = padX;
        if (maxX > maxTilesX) maxX = maxTilesX - padX;
        if (minY < 0) minY = padY;
        if (maxY > maxTilesY) maxY = maxTilesY - padY;

        double worldSurface = Main.worldSurface;
        int underworldLayer = Main.UnderworldLayer;
        if (!force)
        {
            if (minY < maxTilesY / 2)
            {
                int surfCap = (int)worldSurface + 1;
                if (maxY > surfCap) maxY = surfCap;
                if (minY > surfCap) minY = surfCap;
            }
            else
            {
                if (maxY < underworldLayer) maxY = underworldLayer;
                if (minY < underworldLayer) minY = underworldLayer;
            }
        }

        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        // Preserve vanilla InWorld bailout check before iterating.
        if (!WorldGen.InWorld(minX, minY) || !WorldGen.InWorld(maxX - 1, maxY - 1))
        {
            orig(self, force);
            return;
        }

        bool edgeActive = LiquidEdgeRenderer.Active;
        bool showInvisible = Main.ShouldShowInvisibleWalls();
        bool checkWater = !(!drawToScreen && RenderTargetCachePatch.IsWaterCleanEmpty);
        LiquidRenderer? liquidRenderer = checkWater ? LiquidRenderer.Instance : null;
        Tilemap tilemap = Main.tile;
        bool[] blockLight = Main.tileBlockLight;
        bool[] wallTransparent = WallID.Sets.Transparent;
        Texture2D blackTex = TextureAssets.BlackTile.Value;
        SpriteBatch sb = Main.spriteBatch;
        Vector2 originShift = offset - screenPosition;

        // Column-major traversal matching Main.tile[x, y] and Lighting grid layout; emits vertical strips.
        for (int x = minX; x < maxX; x++)
        {
            int y = minY;
            while (y < maxY)
            {
                int runStart = y;
                for (; y < maxY; y++)
                {
                    bool inUnderworld = y >= underworldLayer;
                    float threshold = inUnderworld ? 0.2f : baseThreshold;
                    Tile testTile = tilemap[x, y];
                    float brightness = (float)Math.Floor(Lighting.Brightness(x, y) * 255f) / 255f;

                    if (brightness > threshold)
                    {
                        break;
                    }

                    // Reordered: skip HasFullWater when brightness < 1/51 (99% of dark tiles) or viewport is dry.
                    if (edgeActive && liquidRenderer is not null && brightness >= 1f / 51f)
                    {
                        if ((((testTile.Slope != SlopeType.Solid || testTile.IsHalfBlock) && brightness >= 1f / 51f) ||
                             brightness > 1f / 51f) &&
                            liquidRenderer.HasFullWater(x, y))
                        {
                            break;
                        }
                    }

                    byte liquid = testTile.LiquidAmount;
                    bool darkEnough = (!inUnderworld && liquid < 250) || WorldGen.SolidTile(testTile) || (liquid >= 200 && brightness == 0f);
                    if (!darkEnough)
                    {
                        break;
                    }

                    bool solidOpaque = testTile.HasTile && blockLight[testTile.TileType] && (!testTile.IsTileInvisible | showInvisible);
                    bool wallOpaque = !wallTransparent[testTile.WallType] && (!testTile.IsWallInvisible | showInvisible);
                    if (!solidOpaque && !wallOpaque)
                    {
                        break;
                    }

                    if (!drawToScreen && liquidRenderer is not null &&
                        testTile.WallType == 0 && !testTile.IsHalfBlock && (double)y > worldSurface &&
                        liquidRenderer.HasFullWater(x, y))
                    {
                        break;
                    }
                }

                int runLen = y - runStart;
                if (runLen > 0)
                {
                    sb.Draw(
                        blackTex,
                        new Vector2(x << 4, runStart << 4) + originShift,
                        new Rectangle(0, 0, 16, runLen << 4),
                        Color.Black);
                }

                y++;
            }
        }
    }

    // =========================================================================
    // #23: WallDrawing.DrawWalls fast path
    // =========================================================================

    private static string TryInstallDrawWalls(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type wdType = typeof(WallDrawing);
            MethodInfo? drawWalls = wdType.GetMethod(nameof(WallDrawing.DrawWalls), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? getTex = wdType.GetMethod(
                "GetTileDrawTexture", AnyFlags, null, new[] { typeof(Tile), typeof(int), typeof(int) }, null);
            const BindingFlags InstNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags StatNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
            if (drawWalls is null || getTex is null ||
                wdType.GetField("_tileArray", InstNonPublic)?.FieldType != typeof(Tilemap) ||
                wdType.GetField("_shouldShowInvisibleWalls", InstNonPublic)?.FieldType != typeof(bool) ||
                wdType.GetField("_glowPaintColors", StatNonPublic)?.FieldType != typeof(VertexColors))
            {
                return "off";
            }

            if (!HasExternalHooks(drawWalls))
            {
                _wallGetTileDrawTexture = (WallGetTileDrawTextureDelegate)Delegate.CreateDelegate(
                    typeof(WallGetTileDrawTextureDelegate), getTex);
                created.Add(new Hook(drawWalls, (DrawWallsHook)OnDrawWalls, order));
                return "on";
            }

            // Modded DrawWalls (e.g. Calamity DrawingFrameOffsetForWallSupport): preserve mod ILHooks
            // while fast-inlining FullTile occlusion (center tile before cross-column neighbors) and
            // IsLoaded-gated LoadWall inside the vanilla loop.
            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.walls.end", priority: null);
            GuardedHookResult ilRes = IlConflictGuard.TryInstallILHook(
                "WallDrawing.DrawWallsInnerFast",
                drawWalls,
                TryPatchDrawWallsInnerFast,
                skipIfExternalILHook: false,
                config: endOfChainOrder);
            if (ilRes.Hook is not null)
            {
                created.Add(ilRes.Hook);
                return "il-inner";
            }

            return "off";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] drawWallsFast skipped: {ex.Message}");
            return "off";
        }
    }

    private static bool TryPatchDrawWallsInnerFast(ILContext il)
    {
        MethodInfo? fullTileFast = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(FullTileFast), BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo? loadWallFast = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(LoadWallIfNeeded), BindingFlags.Static | BindingFlags.NonPublic);
        if (fullTileFast is null || loadWallFast is null)
        {
            return false;
        }

        int replaced = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode == CecilOpCodes.Call || ins.OpCode == CecilOpCodes.Callvirt) &&
                ins.Operand is MethodReference mr)
            {
                if (mr.Name == "FullTile" &&
                    mr.DeclaringType.FullName == "Terraria.GameContent.Drawing.WallDrawing" &&
                    mr.Parameters.Count == 2)
                {
                    ins.OpCode = CecilOpCodes.Call;
                    ins.Operand = il.Import(fullTileFast);
                    replaced++;
                }
                else if (mr.Name == "LoadWall" &&
                    mr.DeclaringType.FullName == "Terraria.Main" &&
                    mr.Parameters.Count == 1)
                {
                    ins.OpCode = CecilOpCodes.Call;
                    ins.Operand = il.Import(loadWallFast);
                    replaced++;
                }
            }
        }

        return replaced > 0;
    }

    private static bool FullTileFast(WallDrawing self, int x, int y)
    {
        Tilemap tileArray = WallDrawingTileArrayRef(self);
        Tile tile = tileArray[x, y];
        return IsFullOccludingTileFast(
            tileArray,
            tile,
            x,
            y,
            WallDrawingShowInvisibleRef(self),
            Main.tileSolid,
            Main.tileSolidTop,
            Main.tileLargeFrames,
            TileID.Sets.DrawsWalls);
    }

    private static void LoadWallIfNeeded(Main main, int wall)
    {
        var wallAssets = TextureAssets.Wall;
        if ((uint)wall < (uint)wallAssets.Length && !wallAssets[wall].IsLoaded)
        {
            main.LoadWall(wall);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFullOccludingTileFast(
        Tilemap tileArray, Tile tile, int x, int y,
        bool showInvisibleWalls, bool[] tileSolid, bool[] tileSolidTop,
        byte[] tileLargeFrames, bool[] drawsWalls)
    {
        // Fast reject: ~70% of walled tiles have air or non-solid tiles in front — avoid touching x-1/x+1 columns.
        if (!tile.HasTile)
        {
            return false;
        }

        ushort type = tile.TileType;
        if (!tileSolid[type] || tileSolidTop[type])
        {
            return false;
        }

        if (type < drawsWalls.Length && drawsWalls[type])
        {
            return false;
        }

        if (tile.IsTileInvisible && !showInvisibleWalls)
        {
            return false;
        }

        int frameX = tile.TileFrameX;
        int frameY = tile.TileFrameY;
        bool frameOccludes;
        if (tileLargeFrames[type] > 0)
        {
            frameOccludes = (frameY == 18 || frameY == 108) &&
                ((frameX >= 18 && frameX <= 54) || (frameX >= 108 && frameX <= 144));
        }
        else if (frameY == 18)
        {
            frameOccludes = (frameX >= 18 && frameX <= 54) || (frameX >= 108 && frameX <= 144);
        }
        else if (frameY >= 90 && frameY <= 196)
        {
            frameOccludes = frameX <= 70 || (frameX >= 144 && frameX <= 232);
        }
        else
        {
            frameOccludes = false;
        }

        if (!frameOccludes)
        {
            return false;
        }

        return tileArray[x - 1, y].BlockType == BlockType.Solid && tileArray[x + 1, y].BlockType == BlockType.Solid;
    }

    private static void OnDrawWalls(DrawWallsOrig orig, WallDrawing self)
    {
        int offScreenRange = Main.offScreenRange;
        bool drawToScreen = Main.drawToScreen;
        Vector2 screenPosition = Main.screenPosition;
        int screenWidth = Main.screenWidth;
        int screenHeight = Main.screenHeight;
        int maxTilesX = Main.maxTilesX;
        int maxTilesY = Main.maxTilesY;

        Vector2 offset = drawToScreen ? Vector2.Zero : new Vector2(offScreenRange, offScreenRange);
        int firstX = (int)((screenPosition.X - offset.X) / 16f - 1f);
        int lastX = (int)((screenPosition.X + screenWidth + offset.X) / 16f) + 2;
        int firstY = (int)((screenPosition.Y - offset.Y) / 16f - 1f);
        int lastY = (int)((screenPosition.Y + screenHeight + offset.Y) / 16f) + 5;
        int padX = offScreenRange / 16;
        int padY = offScreenRange / 16;
        if (firstX - padX < 4) firstX = padX + 4;
        if (lastX + padX > maxTilesX - 4) lastX = maxTilesX - padX - 4;
        if (firstY - padY < 4) firstY = padY + 4;
        if (lastY + padY > maxTilesY - 4) lastY = maxTilesY - padY - 4;

        Point overdraw = Main.GetScreenOverdrawOffset();
        int xStart = firstX - padX + overdraw.X;
        int xEnd = lastX + padX - overdraw.X;
        int yStart = firstY - padY + overdraw.Y;
        int yEnd = lastY + padY - overdraw.Y;

        DrawWallsRange(self, xStart, xEnd, yStart, yEnd, drawTileCracks: true, out bool sawAnimated);
        LastWallDrawSawAnimated = sawAnimated;
    }

    internal static void DrawWallsRange(
        WallDrawing self,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        bool drawTileCracks,
        out bool sawAnimated)
    {
        sawAnimated = false;
        float gfxQuality = Main.gfxQuality;
        int offScreenRange = Main.offScreenRange;
        bool drawToScreen = Main.drawToScreen;
        Vector2 screenPosition = Main.screenPosition;
        int screenPosX = (int)screenPosition.X;
        int screenPosY = (int)screenPosition.Y;
        int maxTilesX = Main.maxTilesX;
        int maxTilesY = Main.maxTilesY;
        int[] wallBlend = Main.wallBlend;
        SpriteBatch spriteBatch = Main.spriteBatch;
        TileBatch tileBatch = Main.tileBatch;
        Tilemap tileArray = Main.tile;
        WallDrawingTileArrayRef(self) = tileArray;

        int minX = Math.Max(4, xStart);
        int maxX = Math.Min(maxTilesX - 4, xEnd);
        int minY = Math.Max(4, yStart);
        int maxY = Math.Min(maxTilesY - 4, yEnd);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        int outlineBase = (int)(120f * (1f - gfxQuality) + 40f * gfxQuality);
        int outlineR = (int)(outlineBase * 0.4f);
        int outlineG = (int)(outlineBase * 0.35f);
        int outlineB = (int)(outlineBase * 0.3f);
        Vector2 offset = drawToScreen ? Vector2.Zero : new Vector2(offScreenRange, offScreenRange);

        bool showInvisibleWalls = WallDrawingShowInvisibleRef(self);
        VertexColors glowPaintColors = WallDrawingGlowPaintRef(null);
        bool notRetro = Lighting.NotRetro;
        bool[] wallLight = Main.wallLight;
        byte[] wallFrame = Main.wallFrame;
        byte[] wallFrameCounter = Main.wallFrameCounter;
        bool[] tileSolid = Main.tileSolid;
        bool[] tileSolidTop = Main.tileSolidTop;
        byte[] tileLargeFrames = Main.tileLargeFrames;
        bool[] drawsWalls = TileID.Sets.DrawsWalls;
        var wallAssets = TextureAssets.Wall;
        Texture2D wallOutlineTex = TextureAssets.WallOutline.Value;
        int underworldLayer = Main.UnderworldLayer;
        VertexColors vertices = default;
        Rectangle srcRect = new Rectangle(0, 0, 32, 32);
        Rectangle outlineLeft = new Rectangle(0, 0, 2, 16);
        Rectangle outlineRight = new Rectangle(14, 0, 2, 16);
        Rectangle outlineTop = new Rectangle(0, 0, 16, 2);
        Rectangle outlineBottom = new Rectangle(0, 14, 16, 2);

        for (int x = minX; x < maxX; x++)
        {
            float drawBaseX = (x << 4) - screenPosX + offset.X;
            for (int y = minY; y < maxY; y++)
            {
                Tile tile = tileArray[x, y];
                ushort wall = tile.WallType;
                if (wall == 0 ||
                    IsFullOccludingTileFast(tileArray, tile, x, y, showInvisibleWalls, tileSolid, tileSolidTop, tileLargeFrames, drawsWalls) ||
                    ((wall == 318 || tile.IsWallInvisible) && !showInvisibleWalls))
                {
                    continue;
                }

                if (wall == 44 || wall == 346 || (uint)(wall - 242) <= 1u)
                {
                    sawAnimated = true;
                }

                bool drawWall = !TileDrawBatchPatch.MayHaveWallPreDraw(wall) || WallLoader.PreDraw(x, y, wall, spriteBatch);
                if (drawWall)
                {
                    Color color = (wall == 318 || tile.IsWallFullbright) ? Color.White : Lighting.GetColor(x, y);
                    if (color.R == 0 && color.G == 0 && color.B == 0 && y < underworldLayer)
                    {
                        continue;
                    }

                    if (!wallAssets[wall].IsLoaded)
                    {
                        Main.instance.LoadWall(wall);
                    }

                    srcRect.X = tile.WallFrameX;
                    if ((uint)(wall - 242) <= 1u)
                    {
                        int anim = (wallFrameCounter[wall] + x * 11 + y * 27) % 160;
                        srcRect.Y = tile.WallFrameY + 180 * (anim / 20);
                    }
                    else
                    {
                        srcRect.Y = tile.WallFrameY + wallFrame[wall] * 180;
                    }

                    float drawBaseY = (y << 4) - screenPosY + offset.Y;
                    Texture2D tex = _wallGetTileDrawTexture!(self, tile, x, y);

                    if (notRetro && !wallLight[wall] && wall != 241 && (wall < 88 || wall > 93) && !WorldGen.SolidTile(tile))
                    {
                        if (wall == 346 || wall == 44)
                        {
                            Color disco = new Color((byte)Main.DiscoR, (byte)Main.DiscoG, (byte)Main.DiscoB);
                            vertices.TopLeftColor = disco;
                            vertices.TopRightColor = disco;
                            vertices.BottomLeftColor = disco;
                            vertices.BottomRightColor = disco;
                        }
                        else if (tile.IsWallFullbright)
                        {
                            vertices = glowPaintColors;
                        }
                        else
                        {
                            Lighting.GetCornerColors(x, y, out vertices);
                            if ((uint)(wall - 341) <= 4u)
                            {
                                vertices.TopLeftColor = Color.Lerp(vertices.TopLeftColor, Color.White, 0.5f);
                                vertices.TopRightColor = Color.Lerp(vertices.TopRightColor, Color.White, 0.5f);
                                vertices.BottomLeftColor = Color.Lerp(vertices.BottomLeftColor, Color.White, 0.5f);
                                vertices.BottomRightColor = Color.Lerp(vertices.BottomRightColor, Color.White, 0.5f);
                            }
                        }

                        tileBatch.Draw(tex, new Vector2(drawBaseX - 8f, drawBaseY - 8f), srcRect, vertices, Vector2.Zero, 1f, SpriteEffects.None);
                    }
                    else
                    {
                        Color drawColor = color;
                        if (wall == 44 || wall == 346)
                        {
                            drawColor = new Color(Main.DiscoR, Main.DiscoG, Main.DiscoB);
                        }
                        if ((uint)(wall - 341) <= 4u)
                        {
                            drawColor = Color.Lerp(drawColor, Color.White, 0.5f);
                        }

                        spriteBatch.Draw(tex, new Vector2(drawBaseX - 8f, drawBaseY - 8f), srcRect, drawColor, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                    }

                    if (color.R > outlineR || color.G > outlineG || color.B > outlineB)
                    {
                        int blendHere = wallBlend[wall];
                        ushort wLeft = tileArray[x - 1, y].WallType;
                        if (wLeft > 0 && wallBlend[wLeft] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX, drawBaseY), outlineLeft, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }

                        ushort wRight = tileArray[x + 1, y].WallType;
                        if (wRight > 0 && wallBlend[wRight] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX + 14f, drawBaseY), outlineRight, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }

                        ushort wTop = tileArray[x, y - 1].WallType;
                        if (wTop > 0 && wallBlend[wTop] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX, drawBaseY), outlineTop, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }

                        ushort wBottom = tileArray[x, y + 1].WallType;
                        if (wBottom > 0 && wallBlend[wBottom] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX, drawBaseY + 14f), outlineBottom, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }
                    }
                }

                if (TileDrawBatchPatch.MayHaveWallPostDraw(wall))
                {
                    WallLoader.PostDraw(x, y, wall, spriteBatch);
                }
            }
        }

        if (drawTileCracks)
        {
            Main.instance.DrawTileCracks(2, Main.LocalPlayer.hitReplace);
            Main.instance.DrawTileCracks(2, Main.LocalPlayer.hitTile);
        }
    }

    // =========================================================================
    // #31: Skip empty TileDrawing.PostDrawTiles SpriteBatch Begin/End passes
    // =========================================================================

    private static bool TryInstallPostDrawTilesSkip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type td = typeof(TileDrawing);
            MethodInfo? postDraw = td.GetMethod(
                nameof(TileDrawing.PostDrawTiles),
                AnyFlags,
                null,
                new[] { typeof(bool), typeof(bool), typeof(bool) },
                null);
            if (postDraw is null ||
                td.GetField("_specialsCount", AnyFlags) is null ||
                td.GetField("_hatRackTileEntityPositions", AnyFlags) is null ||
                td.GetField("_displayDollTileEntityPositions", AnyFlags) is null)
            {
                return false;
            }

            MethodInfo skipHelper = typeof(WorldRenderFastPathPatch).GetMethod(
                nameof(ShouldSkipPostDrawTiles), BindingFlags.Static | BindingFlags.NonPublic)!;
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "TileDrawing.PostDrawTilesEmptySkip", postDraw, skipHelper, order);
            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] postDrawEmptySkip skipped: {ex.Message}");
            return false;
        }
    }

    private static bool ShouldSkipPostDrawTiles(
        TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets)
    {
        if (intoRenderTargets)
        {
            return true;
        }

        int[]? counts = TileDrawingSpecialsCountRef(self);
        if (counts is not null && counts.Length >= 15)
        {
            if (!solidLayer)
            {
                // All non-solid TileCounterType buckets drawn inside PostDrawTiles (0, 3..13).
                int total =
                    counts[0] + counts[3] + counts[4] + counts[5] + counts[6] +
                    counts[7] + counts[8] + counts[9] + counts[10] + counts[11] +
                    counts[12] + counts[13];
                if (total == 0)
                {
                    return true;
                }
            }
            else
            {
                Dictionary<Point, int>? hats = TileDrawingHatRacksRef(self);
                Dictionary<Point, int>? dolls = TileDrawingDisplayDollsRef(self);
                if (counts[14] == 0 &&
                    (hats is null || hats.Count == 0) &&
                    (dolls is null || dolls.Count == 0))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private static void ResetState()
    {
        _plainDarkSkippableMask = Array.Empty<bool>();
        _hasGlobalEmitParticles = false;
        _getScreenDrawArea = null;
        _drawTileLiquidBehind = null;
        _wallGetTileDrawTexture = null;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
