using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent;
using Terraria.Graphics.Light;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 11 #27: Dirty-strip GPU-scroll <c>wallTarget</c> updates &amp; zero-change <c>tileTarget</c>/
/// <c>tile2Target</c> reuse skips.
/// <list type="bullet">
/// <item>Tracks a 4-wide NEON <see cref="LightMap"/> snapshot + <c>SquareTileFrame</c>/<c>SquareWallFrame</c>
/// edit bounds so moving torches/projectiles never leave stale light halos on scrolled targets.</item>
/// <item>For <c>wallTarget</c>: GPU-scrolls unchanged pixels via a companion <c>PreserveContents</c>
/// ping-pong target and scissor-redraws only newly exposed scroll strips + dynamic-light/edit dirty
/// rects when total dirty area is &lt;45% of the viewport (falling back to full <c>RenderWalls</c> on
/// zoom/mode changes, teleports, hammering cracks, animated walls, or external mod wall hooks).</item>
/// <item>For <c>tileTarget</c> &amp; <c>tile2Target</c>: safely skips full target rebuilds when camera
/// origin, tile edits, animated <c>Main.tileFrame</c> counters, and NEON <see cref="LightMap"/> diff
/// are all provably unchanged (preserving <c>TileDrawing._specialsCount</c> intact).</item>
/// </list>
/// </summary>
internal static unsafe class DirtyStripTileTargetPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const float LightDiffThreshold = 0.012f; // ~3/255 channel delta
    private const float MaxDirtyAreaRatio = 0.45f;

    private delegate void MainNoArgOrig(Main self);
    private delegate void MainNoArgHook(MainNoArgOrig orig, Main self);
    private delegate void SquareFrameOrig(int i, int j, bool resetFrame);
    private delegate void SquareFrameHook(SquareFrameOrig orig, int i, int j, bool resetFrame);

    private static readonly RasterizerState ScissorRasterizer = new RasterizerState
    {
        CullMode = CullMode.CullCounterClockwiseFace,
        ScissorTestEnable = true,
    };

    private static readonly DepthStencilState WallDepthReadDisabled = DepthStencilState.None;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLightMap")]
    private static extern ref LightMap EngineActiveLightMapRef(LightingEngine engine);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeProcessedArea")]
    private static extern ref Rectangle EngineActiveAreaRef(LightingEngine engine);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_colors")]
    private static extern ref Vector3[] LightMapColorsRef(LightMap map);

    private static LightingEngine? _lightingEngine;
    private static bool _lightingEngineResolved;

    // ---- Shared edit & invalidation tracking ----
    private static bool _wallEditDirty;
    private static int _wallEditMinX, _wallEditMaxX, _wallEditMinY, _wallEditMaxY;
    private static bool _tileEditDirty;
    private static bool _tile2EditDirty;

    // ---- wallTarget ping-pong scroll & light snapshot ----
    private static RenderTarget2D? _wallScrollTarget;
    private static bool _wallValid;
    private static int _wallScreenX, _wallScreenY, _wallOffScreen;
    private static int _wallWidth, _wallHeight;
    private static Vector2 _wallZoom;
    private static bool _wallSawAnimated;
    private static Vector3[] _wallPrevLight = Array.Empty<Vector3>();
    private static Rectangle _wallPrevLightArea;
    private static int _wallPrevLightHeight;

    // ---- tileTarget / tile2Target zero-change snapshot ----
    private static bool _tileValid;
    private static int _tileScreenX, _tileScreenY, _tileOffScreen;
    private static Vector2 _tileZoom;
    private static Vector3[] _tilePrevLight = Array.Empty<Vector3>();
    private static Rectangle _tilePrevLightArea;
    private static int _tilePrevLightHeight;
    private static int[] _tilePrevAnimFrames = Array.Empty<int>();

    private static bool _tile2Valid;
    private static int _tile2ScreenX, _tile2ScreenY, _tile2OffScreen;
    private static Vector2 _tile2Zoom;
    private static Vector3[] _tile2PrevLight = Array.Empty<Vector3>();
    private static Rectangle _tile2PrevLightArea;
    private static int _tile2PrevLightHeight;
    private static int[] _tile2PrevAnimFrames = Array.Empty<int>();

    private static bool _allowTileSkip = true;
    private static bool _allowTile2Skip = true;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();

        if (string.Equals(Environment.GetEnvironmentVariable("TML_DIRTY_STRIP_TARGETS"), "0", StringComparison.Ordinal))
        {
            return created;
        }

        if (!config.TileBatching && config.RenderTargetCadence <= 0)
        {
            return created;
        }

        ResetState();
        DetectExternalTileHooks();

        // Priority 845 runs right inside RenderTargetCachePatch (850) so empty-target skips run first.
        var order = new DetourConfig("app.com.tmlpocket.perf.dirtystrip", priority: 845);
        try
        {
            created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "RenderWalls"), (MainNoArgHook)OnRenderWalls, order));
            if (_allowTileSkip)
            {
                created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "RenderTiles"), (MainNoArgHook)OnRenderTiles, order));
            }
            if (_allowTile2Skip)
            {
                created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "RenderTiles2"), (MainNoArgHook)OnRenderTiles2, order));
            }
            created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "InitTargets"), (MainNoArgHook)OnTargetsReset, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "ReleaseTargets"), (MainNoArgHook)OnTargetsReset, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(WorldGen), "SquareTileFrame", typeof(int), typeof(int), typeof(bool)), (SquareFrameHook)OnSquareTileFrame, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(WorldGen), "SquareWallFrame", typeof(int), typeof(int), typeof(bool)), (SquareFrameHook)OnSquareWallFrame, order));

            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfDirtyStrip] Active: wallGpuScroll={(WorldRenderFastPathPatch.CanDrawWallsRect ? "on" : "skip-only")}, " +
                $"tileZeroSkip={(_allowTileSkip ? "on" : "mod")}, tile2ZeroSkip={(_allowTile2Skip ? "on" : "mod")}.");
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--) created[i].Dispose();
            created.Clear();
            ResetState();
            Console.WriteLine($"[MobilePerfDirtyStrip] Skipped: {ex.Message}");
        }

        return created;
    }

    internal static void ResetState()
    {
        DisposeScrollTarget();
        _wallValid = false;
        _tileValid = false;
        _tile2Valid = false;
        _wallEditDirty = false;
        _tileEditDirty = false;
        _tile2EditDirty = false;
        _lightingEngine = null;
        _lightingEngineResolved = false;
    }

    private static void DisposeScrollTarget()
    {
        RenderTarget2D? rt = _wallScrollTarget;
        _wallScrollTarget = null;
        if (rt is not null && !rt.IsDisposed)
        {
            try { rt.Dispose(); } catch { }
        }
    }

    private static void DetectExternalTileHooks()
    {
        try
        {
            MethodInfo? renderTiles = typeof(Main).GetMethod("RenderTiles", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? renderTiles2 = typeof(Main).GetMethod("RenderTiles2", AnyFlags, null, Type.EmptyTypes, null);
            _allowTileSkip = renderTiles is not null && !HasExternalHooks(renderTiles);
            _allowTile2Skip = renderTiles2 is not null && !HasExternalHooks(renderTiles2);
        }
        catch
        {
            _allowTileSkip = false;
            _allowTile2Skip = false;
        }
    }

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private static LightingEngine? GetLightingEngine()
    {
        if (!_lightingEngineResolved)
        {
            _lightingEngineResolved = true;
            try
            {
                _lightingEngine = typeof(Lighting).GetField("NewEngine", AnyFlags)?.GetValue(null) as LightingEngine;
            }
            catch
            {
                _lightingEngine = null;
            }
        }
        return _lightingEngine;
    }

    private static void OnTargetsReset(MainNoArgOrig orig, Main self)
    {
        DisposeScrollTarget();
        _wallValid = false;
        _tileValid = false;
        _tile2Valid = false;
        orig(self);
    }

    private static void OnSquareTileFrame(SquareFrameOrig orig, int i, int j, bool resetFrame)
    {
        orig(i, j, resetFrame);
        if (RenderTargetCachePatch.SuppressOffscreenFrameDirty) return;
        _tileEditDirty = true;
        _tile2EditDirty = true;
        RecordWallEdit(i, j); // Placing/removing solid tiles changes wall occlusion.
    }

    private static void OnSquareWallFrame(SquareFrameOrig orig, int i, int j, bool resetFrame)
    {
        orig(i, j, resetFrame);
        if (RenderTargetCachePatch.SuppressOffscreenFrameDirty) return;
        RecordWallEdit(i, j);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordWallEdit(int x, int y)
    {
        if (!_wallEditDirty)
        {
            _wallEditDirty = true;
            _wallEditMinX = x;
            _wallEditMaxX = x;
            _wallEditMinY = y;
            _wallEditMaxY = y;
        }
        else
        {
            if (x < _wallEditMinX) _wallEditMinX = x;
            if (x > _wallEditMaxX) _wallEditMaxX = x;
            if (y < _wallEditMinY) _wallEditMinY = y;
            if (y > _wallEditMaxY) _wallEditMaxY = y;
        }
    }

    // =========================================================================
    // wallTarget: Zero-change skip + GPU-scroll & NEON light-diff dirty strips
    // =========================================================================

    private static void OnRenderWalls(MainNoArgOrig orig, Main self)
    {
        if (Main.drawToScreen || self.wallTarget is null || self.wallTarget.IsDisposed)
        {
            _wallValid = false;
            orig(self);
            return;
        }

        LightingEngine? engine = Lighting.Mode == LightMode.Color ? GetLightingEngine() : null;
        if (engine is null || Main.renderNow || _wallSawAnimated || IsHammeringWalls())
        {
            FullRenderWallsAndSnapshot(orig, self, engine);
            return;
        }

        int curX = (int)Main.screenPosition.X;
        int curY = (int)Main.screenPosition.Y;
        int offScreen = Main.offScreenRange;
        int rtW = self.wallTarget.Width;
        int rtH = self.wallTarget.Height;
        Vector2 zoom = Main.GameViewMatrix.Zoom;

        if (!_wallValid || _wallOffScreen != offScreen || _wallWidth != rtW || _wallHeight != rtH || _wallZoom != zoom)
        {
            FullRenderWallsAndSnapshot(orig, self, engine);
            return;
        }

        int dx = curX - _wallScreenX;
        int dy = curY - _wallScreenY;
        if (Math.Abs(dx) >= rtW / 2 || Math.Abs(dy) >= rtH / 2)
        {
            FullRenderWallsAndSnapshot(orig, self, engine);
            return;
        }

        ComputeWallTileBounds(curX, curY, offScreen, out int xStart, out int xEnd, out int yStart, out int yEnd);
        int totalTiles = (xEnd - xStart) * (yEnd - yStart);
        if (totalTiles <= 0)
        {
            FullRenderWallsAndSnapshot(orig, self, engine);
            return;
        }

        // Diff NEON LightMap across the overlapping tile region.
        LightMap curMap = EngineActiveLightMapRef(engine);
        Rectangle curArea = EngineActiveAreaRef(engine);
        Vector3[] curColors = LightMapColorsRef(curMap);
        int curHeight = curMap.Height;

        bool lightDirty = DiffLightMapDirtyBounds(
            curColors, curArea, curHeight,
            _wallPrevLight, _wallPrevLightArea, _wallPrevLightHeight,
            xStart, xEnd, yStart, yEnd,
            out int lMinX, out int lMaxX, out int lMinY, out int lMaxY);

        bool editDirty = _wallEditDirty;
        int eMinX = _wallEditMinX - 2;
        int eMaxX = _wallEditMaxX + 2;
        int eMinY = _wallEditMinY - 2;
        int eMaxY = _wallEditMaxY + 2;
        if (editDirty)
        {
            // Clip edit box to visible wall target bounds.
            if (eMaxX < xStart || eMinX >= xEnd || eMaxY < yStart || eMinY >= yEnd)
            {
                editDirty = false;
            }
        }

        // Case 0: Completely unchanged (no scroll, no light change, no edit) -> 0 work!
        if (dx == 0 && dy == 0 && !lightDirty && !editDirty)
        {
            _wallEditDirty = false;
            return;
        }

        // If external mods hooked WallDrawing.DrawWalls, we can only skip zero-change frames safely.
        if (!WorldRenderFastPathPatch.CanDrawWallsRect)
        {
            FullRenderWallsAndSnapshot(orig, self, engine);
            return;
        }

        // Collect up to 3 dirty tile rectangles (scroll X strip, scroll Y strip, light/edit union).
        Span<Rectangle> dirtyRects = stackalloc Rectangle[3];
        int rectCount = 0;
        int dirtyTileArea = 0;

        if (dx > 0)
        {
            int stripW = (dx + 15) / 16 + 2;
            int sx = Math.Max(xStart, xEnd - stripW);
            var r = new Rectangle(sx, yStart, xEnd - sx, yEnd - yStart);
            dirtyRects[rectCount++] = r;
            dirtyTileArea += r.Width * r.Height;
        }
        else if (dx < 0)
        {
            int stripW = (-dx + 15) / 16 + 2;
            int ex = Math.Min(xEnd, xStart + stripW);
            var r = new Rectangle(xStart, yStart, ex - xStart, yEnd - yStart);
            dirtyRects[rectCount++] = r;
            dirtyTileArea += r.Width * r.Height;
        }

        if (dy > 0)
        {
            int stripH = (dy + 15) / 16 + 2;
            int sy = Math.Max(yStart, yEnd - stripH);
            var r = new Rectangle(xStart, sy, xEnd - xStart, yEnd - sy);
            dirtyRects[rectCount++] = r;
            dirtyTileArea += r.Width * r.Height;
        }
        else if (dy < 0)
        {
            int stripH = (-dy + 15) / 16 + 2;
            int ey = Math.Min(yEnd, yStart + stripH);
            var r = new Rectangle(xStart, yStart, xEnd - xStart, ey - yStart);
            dirtyRects[rectCount++] = r;
            dirtyTileArea += r.Width * r.Height;
        }

        if (lightDirty || editDirty)
        {
            int uMinX = lightDirty && editDirty ? Math.Min(lMinX - 1, eMinX) : (lightDirty ? lMinX - 1 : eMinX);
            int uMaxX = lightDirty && editDirty ? Math.Max(lMaxX + 1, eMaxX) : (lightDirty ? lMaxX + 1 : eMaxX);
            int uMinY = lightDirty && editDirty ? Math.Min(lMinY - 1, eMinY) : (lightDirty ? lMinY - 1 : eMinY);
            int uMaxY = lightDirty && editDirty ? Math.Max(lMaxY + 1, eMaxY) : (lightDirty ? lMaxY + 1 : eMaxY);

            uMinX = Math.Clamp(uMinX, xStart, xEnd - 1);
            uMaxX = Math.Clamp(uMaxX, xStart, xEnd - 1);
            uMinY = Math.Clamp(uMinY, yStart, yEnd - 1);
            uMaxY = Math.Clamp(uMaxY, yStart, yEnd - 1);

            var r = new Rectangle(uMinX, uMinY, (uMaxX - uMinX) + 1, (uMaxY - uMinY) + 1);
            dirtyRects[rectCount++] = r;
            dirtyTileArea += r.Width * r.Height;
        }

        if (rectCount == 0 || dirtyTileArea > (int)(totalTiles * MaxDirtyAreaRatio))
        {
            FullRenderWallsAndSnapshot(orig, self, engine);
            return;
        }

        // Ensure PreserveContents companion target for 1-blit GPU scroll & ping-pong swap.
        GraphicsDevice gd = self.GraphicsDevice;
        RenderTarget2D? dst = EnsureWallScrollTarget(gd, self.wallTarget);
        if (dst is null)
        {
            FullRenderWallsAndSnapshot(orig, self, engine);
            return;
        }

        RenderTarget2D src = self.wallTarget;
        gd.SetRenderTarget(dst);
        gd.DepthStencilState = WallDepthReadDisabled;
        gd.Clear(Color.Transparent);

        // 1-quad GPU scroll copy of previous baked wall pixels into dst at (-dx, -dy).
        Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
        Main.spriteBatch.Draw(src, new Vector2(-dx, -dy), Color.White);
        Main.spriteBatch.End();

        // Clear only the dirty pixel rects to transparent (0,0,0,0) with Opaque MagicPixel,
        // then redraw each dirty tile strip with ScissorTestEnable so 32x32 wall quads clip cleanly.
        Texture2D pixel = TextureAssets.MagicPixel.Value;
        Rectangle prevScissor = gd.ScissorRectangle;
        bool sawAnimated = false;

        Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
        for (int r = 0; r < rectCount; r++)
        {
            Rectangle px = TileRectToPixelRect(dirtyRects[r], curX, curY, offScreen, rtW, rtH);
            if (px.Width > 0 && px.Height > 0)
            {
                Main.spriteBatch.Draw(pixel, px, Color.Transparent);
            }
        }
        Main.spriteBatch.End();

        for (int r = 0; r < rectCount; r++)
        {
            Rectangle tr = dirtyRects[r];
            Rectangle px = TileRectToPixelRect(tr, curX, curY, offScreen, rtW, rtH);
            if (px.Width <= 0 || px.Height <= 0) continue;

            gd.ScissorRectangle = px;
            Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.LinearClamp, DepthStencilState.None, ScissorRasterizer);
            Main.tileBatch.Begin(ScissorRasterizer, Matrix.Identity);
            // Expand tile iteration by 1 tile around scissor rect so 32x32 wall bleed fills edge pixels seamlessly.
            WorldRenderFastPathPatch.DrawWallsRange(
                self.WallsRenderer,
                tr.Left - 1, tr.Right + 1,
                tr.Top - 1, tr.Bottom + 1,
                drawTileCracks: false,
                out bool stripAnim);
            sawAnimated |= stripAnim;
            Main.tileBatch.End();
            Main.spriteBatch.End();
        }

        gd.ScissorRectangle = prevScissor;
        gd.SetRenderTarget(null);

        // Ping-pong swap: dst becomes the active Main.wallTarget (0 extra copy!).
        self.wallTarget = dst;
        _wallScrollTarget = src;
        _wallScreenX = curX;
        _wallScreenY = curY;
        _wallOffScreen = offScreen;
        _wallWidth = rtW;
        _wallHeight = rtH;
        _wallZoom = zoom;
        _wallSawAnimated = sawAnimated;
        _wallEditDirty = false;
        SnapshotLightMap(curColors, curArea, curHeight, ref _wallPrevLight, out _wallPrevLightArea, out _wallPrevLightHeight);
    }

    private static void FullRenderWallsAndSnapshot(MainNoArgOrig orig, Main self, LightingEngine? engine)
    {
        _wallEditDirty = false;
        orig(self);

        if (engine is null || Main.drawToScreen || self.wallTarget is null || self.wallTarget.IsDisposed ||
            RenderTargetCachePatch.IsWallCleanEmpty)
        {
            _wallValid = false;
            return;
        }

        LightMap map = EngineActiveLightMapRef(engine);
        SnapshotLightMap(LightMapColorsRef(map), EngineActiveAreaRef(engine), map.Height,
            ref _wallPrevLight, out _wallPrevLightArea, out _wallPrevLightHeight);

        _wallScreenX = (int)Main.screenPosition.X;
        _wallScreenY = (int)Main.screenPosition.Y;
        _wallOffScreen = Main.offScreenRange;
        _wallWidth = self.wallTarget.Width;
        _wallHeight = self.wallTarget.Height;
        _wallZoom = Main.GameViewMatrix.Zoom;
        _wallSawAnimated = WorldRenderFastPathPatch.LastWallDrawSawAnimated;
        _wallValid = true;
    }

    private static RenderTarget2D? EnsureWallScrollTarget(GraphicsDevice gd, RenderTarget2D wallTarget)
    {
        if (_wallScrollTarget is not null && !_wallScrollTarget.IsDisposed &&
            _wallScrollTarget.Width == wallTarget.Width &&
            _wallScrollTarget.Height == wallTarget.Height &&
            _wallScrollTarget.Format == wallTarget.Format)
        {
            return _wallScrollTarget;
        }

        DisposeScrollTarget();
        try
        {
            _wallScrollTarget = new RenderTarget2D(
                gd,
                wallTarget.Width,
                wallTarget.Height,
                mipMap: false,
                wallTarget.Format,
                DepthFormat.None,
                preferredMultiSampleCount: 0,
                RenderTargetUsage.PreserveContents);
            return _wallScrollTarget;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsHammeringWalls()
    {
        Player? p = Main.LocalPlayer;
        return p is not null && p.itemAnimation > 0 && p.HeldItem is not null && p.HeldItem.hammer > 0;
    }

    private static void ComputeWallTileBounds(int screenPosX, int screenPosY, int offScreen, out int xStart, out int xEnd, out int yStart, out int yEnd)
    {
        int firstX = (int)((screenPosX - offScreen) / 16f - 1f);
        int lastX = (int)((screenPosX + Main.screenWidth + offScreen) / 16f) + 2;
        int firstY = (int)((screenPosY - offScreen) / 16f - 1f);
        int lastY = (int)((screenPosY + Main.screenHeight + offScreen) / 16f) + 5;
        int padX = offScreen / 16;
        int padY = offScreen / 16;
        if (firstX - padX < 4) firstX = padX + 4;
        if (lastX + padX > Main.maxTilesX - 4) lastX = Main.maxTilesX - padX - 4;
        if (firstY - padY < 4) firstY = padY + 4;
        if (lastY + padY > Main.maxTilesY - 4) lastY = Main.maxTilesY - padY - 4;

        Point overdraw = Main.GetScreenOverdrawOffset();
        xStart = Math.Max(4, firstX - padX + overdraw.X);
        xEnd = Math.Min(Main.maxTilesX - 4, lastX + padX - overdraw.X);
        yStart = Math.Max(4, firstY - padY + overdraw.Y);
        yEnd = Math.Min(Main.maxTilesY - 4, lastY + padY - overdraw.Y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Rectangle TileRectToPixelRect(Rectangle tileRect, int screenPosX, int screenPosY, int offScreen, int rtW, int rtH)
    {
        int left = Math.Clamp((tileRect.Left << 4) - screenPosX + offScreen, 0, rtW);
        int top = Math.Clamp((tileRect.Top << 4) - screenPosY + offScreen, 0, rtH);
        int right = Math.Clamp((tileRect.Right << 4) - screenPosX + offScreen, 0, rtW);
        int bottom = Math.Clamp((tileRect.Bottom << 4) - screenPosY + offScreen, 0, rtH);
        return new Rectangle(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    // =========================================================================
    // tileTarget & tile2Target: Zero-change reuse skip (preserves _specialsCount)
    // =========================================================================

    private static void OnRenderTiles(MainNoArgOrig orig, Main self)
    {
        if (TrySkipStaticTileTarget(
            self, self.tileTarget,
            ref _tileValid, ref _tileEditDirty,
            ref _tileScreenX, ref _tileScreenY, ref _tileOffScreen, ref _tileZoom,
            ref _tilePrevLight, ref _tilePrevLightArea, ref _tilePrevLightHeight, ref _tilePrevAnimFrames))
        {
            return;
        }

        _tileEditDirty = false;
        orig(self);
        SnapshotTileTargetState(
            self.tileTarget,
            ref _tileValid,
            out _tileScreenX, out _tileScreenY, out _tileOffScreen, out _tileZoom,
            ref _tilePrevLight, out _tilePrevLightArea, out _tilePrevLightHeight, ref _tilePrevAnimFrames);
    }

    private static void OnRenderTiles2(MainNoArgOrig orig, Main self)
    {
        if (TrySkipStaticTileTarget(
            self, self.tile2Target,
            ref _tile2Valid, ref _tile2EditDirty,
            ref _tile2ScreenX, ref _tile2ScreenY, ref _tile2OffScreen, ref _tile2Zoom,
            ref _tile2PrevLight, ref _tile2PrevLightArea, ref _tile2PrevLightHeight, ref _tile2PrevAnimFrames))
        {
            return;
        }

        _tile2EditDirty = false;
        orig(self);
        SnapshotTileTargetState(
            self.tile2Target,
            ref _tile2Valid,
            out _tile2ScreenX, out _tile2ScreenY, out _tile2OffScreen, out _tile2Zoom,
            ref _tile2PrevLight, out _tile2PrevLightArea, out _tile2PrevLightHeight, ref _tile2PrevAnimFrames);
    }

    private static bool TrySkipStaticTileTarget(
        Main self, RenderTarget2D? target,
        ref bool valid, ref bool editDirty,
        ref int prevX, ref int prevY, ref int prevOffScreen, ref Vector2 prevZoom,
        ref Vector3[] prevLight, ref Rectangle prevLightArea, ref int prevLightHeight,
        ref int[] prevAnimFrames)
    {
        if (!valid || editDirty || Main.drawToScreen || Main.renderNow || target is null || target.IsDisposed)
        {
            return false;
        }

        Player? p = Main.LocalPlayer;
        if (p is not null && p.itemAnimation > 0 && p.HeldItem is not null && p.HeldItem.pick > 0)
        {
            return false;
        }

        int curX = (int)Main.screenPosition.X;
        int curY = (int)Main.screenPosition.Y;
        if (curX != prevX || curY != prevY || Main.offScreenRange != prevOffScreen || Main.GameViewMatrix.Zoom != prevZoom)
        {
            return false;
        }

        int[] curFrames = Main.tileFrame;
        if (prevAnimFrames.Length != curFrames.Length || !prevAnimFrames.AsSpan().SequenceEqual(curFrames.AsSpan()))
        {
            return false;
        }

        LightingEngine? engine = Lighting.Mode == LightMode.Color ? GetLightingEngine() : null;
        if (engine is null)
        {
            return false;
        }

        ComputeWallTileBounds(curX, curY, prevOffScreen, out int xStart, out int xEnd, out int yStart, out int yEnd);
        LightMap curMap = EngineActiveLightMapRef(engine);
        bool lightChanged = DiffLightMapDirtyBounds(
            LightMapColorsRef(curMap), EngineActiveAreaRef(engine), curMap.Height,
            prevLight, prevLightArea, prevLightHeight,
            xStart, xEnd, yStart, yEnd,
            out _, out _, out _, out _);

        return !lightChanged;
    }

    private static void SnapshotTileTargetState(
        RenderTarget2D? target,
        ref bool valid,
        out int screenX, out int screenY, out int offScreen, out Vector2 zoom,
        ref Vector3[] prevLight, out Rectangle prevLightArea, out int prevLightHeight,
        ref int[] prevAnimFrames)
    {
        screenX = (int)Main.screenPosition.X;
        screenY = (int)Main.screenPosition.Y;
        offScreen = Main.offScreenRange;
        zoom = Main.GameViewMatrix.Zoom;
        prevLightArea = default;
        prevLightHeight = 0;

        LightingEngine? engine = Lighting.Mode == LightMode.Color ? GetLightingEngine() : null;
        if (engine is null || Main.drawToScreen || target is null || target.IsDisposed)
        {
            valid = false;
            return;
        }

        LightMap map = EngineActiveLightMapRef(engine);
        SnapshotLightMap(LightMapColorsRef(map), EngineActiveAreaRef(engine), map.Height,
            ref prevLight, out prevLightArea, out prevLightHeight);

        int[] curFrames = Main.tileFrame;
        if (prevAnimFrames.Length != curFrames.Length)
        {
            prevAnimFrames = new int[curFrames.Length];
        }
        Array.Copy(curFrames, prevAnimFrames, curFrames.Length);
        valid = true;
    }

    // =========================================================================
    // 4-wide NEON LightMap snapshot & dirty bounding-box diff
    // =========================================================================

    private static void SnapshotLightMap(
        Vector3[] src, Rectangle area, int height,
        ref Vector3[] dst, out Rectangle dstArea, out int dstHeight)
    {
        int count = area.Width * height;
        if (count <= 0 || count > src.Length)
        {
            dstArea = default;
            dstHeight = 0;
            return;
        }

        if (dst.Length < count)
        {
            dst = new Vector3[count];
        }
        Array.Copy(src, 0, dst, 0, count);
        dstArea = area;
        dstHeight = height;
    }

    /// <summary>
    /// Compares two column-major <see cref="LightMap"/> color buffers over the visible world tile
    /// bounds <c>[xStart..xEnd) x [yStart..yEnd)</c> using 4-wide ARM64 NEON SIMD and returns the
    /// tight inclusive world-tile bounding box of tiles whose RGB light changed by &gt;<see cref="LightDiffThreshold"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool DiffLightMapDirtyBounds(
        Vector3[] curColors, Rectangle curArea, int curHeight,
        Vector3[] prevColors, Rectangle prevArea, int prevHeight,
        int xStart, int xEnd, int yStart, int yEnd,
        out int dirtyMinX, out int dirtyMaxX, out int dirtyMinY, out int dirtyMaxY)
    {
        dirtyMinX = int.MaxValue;
        dirtyMaxX = int.MinValue;
        dirtyMinY = int.MaxValue;
        dirtyMaxY = int.MinValue;

        if (curHeight <= 0 || prevHeight <= 0 || curColors.Length == 0 || prevColors.Length == 0)
        {
            dirtyMinX = xStart; dirtyMaxX = xEnd - 1;
            dirtyMinY = yStart; dirtyMaxY = yEnd - 1;
            return true;
        }

        int overlapMinX = Math.Max(xStart, Math.Max(curArea.Left, prevArea.Left));
        int overlapMaxX = Math.Min(xEnd, Math.Min(curArea.Right, prevArea.Right));
        int overlapMinY = Math.Max(yStart, Math.Max(curArea.Top, prevArea.Top));
        int overlapMaxY = Math.Min(yEnd, Math.Min(curArea.Bottom, prevArea.Bottom));
        if (overlapMinX >= overlapMaxX || overlapMinY >= overlapMaxY)
        {
            dirtyMinX = xStart; dirtyMaxX = xEnd - 1;
            dirtyMinY = yStart; dirtyMaxY = yEnd - 1;
            return true;
        }

        int rows = overlapMaxY - overlapMinY;
        int floatLen = rows * 3;
        bool useNeon = AdvSimd.IsSupported && floatLen >= 4;
        Vector128<float> threshVec = useNeon ? Vector128.Create(LightDiffThreshold) : default;

        fixed (Vector3* curBase = curColors)
        fixed (Vector3* prevBase = prevColors)
        {
            for (int wx = overlapMinX; wx < overlapMaxX; wx++)
            {
                int curColStart = (wx - curArea.X) * curHeight + (overlapMinY - curArea.Y);
                int prevColStart = (wx - prevArea.X) * prevHeight + (overlapMinY - prevArea.Y);
                if (curColStart < 0 || curColStart + rows > curColors.Length ||
                    prevColStart < 0 || prevColStart + rows > prevColors.Length)
                {
                    continue;
                }

                float* cf = (float*)(curBase + curColStart);
                float* pf = (float*)(prevBase + prevColStart);

                int firstFloatDiff = -1;
                int lastFloatDiff = -1;

                if (useNeon)
                {
                    int f = 0;
                    int vecEnd = floatLen - 3;
                    // Fast SIMD scan to find if this column has ANY light change at all (~95% skip immediately).
                    for (; f < vecEnd; f += 4)
                    {
                        Vector128<float> diff = AdvSimd.Abs(AdvSimd.Subtract(AdvSimd.LoadVector128(cf + f), AdvSimd.LoadVector128(pf + f)));
                        Vector128<uint> gt = AdvSimd.CompareGreaterThan(diff, threshVec).AsUInt32();
                        if ((gt.AsUInt64().GetElement(0) | gt.AsUInt64().GetElement(1)) != 0UL)
                        {
                            if (firstFloatDiff < 0) firstFloatDiff = f;
                            lastFloatDiff = f + 3;
                        }
                    }
                    for (; f < floatLen; f++)
                    {
                        if (MathF.Abs(cf[f] - pf[f]) > LightDiffThreshold)
                        {
                            if (firstFloatDiff < 0) firstFloatDiff = f;
                            lastFloatDiff = f;
                        }
                    }
                }
                else
                {
                    for (int f = 0; f < floatLen; f++)
                    {
                        if (MathF.Abs(cf[f] - pf[f]) > LightDiffThreshold)
                        {
                            if (firstFloatDiff < 0) firstFloatDiff = f;
                            lastFloatDiff = f;
                        }
                    }
                }

                if (firstFloatDiff >= 0)
                {
                    int minWy = overlapMinY + (firstFloatDiff / 3);
                    int maxWy = overlapMinY + Math.Min(rows - 1, lastFloatDiff / 3);
                    if (wx < dirtyMinX) dirtyMinX = wx;
                    if (wx > dirtyMaxX) dirtyMaxX = wx;
                    if (minWy < dirtyMinY) dirtyMinY = minWy;
                    if (maxWy > dirtyMaxY) dirtyMaxY = maxWy;
                }
            }
        }

        return dirtyMinX <= dirtyMaxX;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
