using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Port of PerformanceFixes' <c>SectionsAhead</c>:
/// incrementally pre-frames nearby loaded-but-unframed offscreen world sections ahead of camera velocity
/// under a tight per-tick CPU budget (0.75 ms on mobile), eliminating exploration frame spikes.
/// Coordinates with <see cref="RenderTargetCachePatch.SuppressOffscreenFrameDirty"/> so offscreen
/// pre-framing never invalidates the visible viewport's render target cache.
/// </summary>
internal static class SectionsAheadPatch
{
    private const int SectionWidth = 200;
    private const int SectionHeight = 150;
    private const int NearTiles = 40;
    private const int LookTicks = 60;
    private static readonly long MobileBudgetTicks = Stopwatch.Frequency * 3 / 4000; // 0.75 ms

    private static bool _active;
    private static bool _working;
    private static int _sectionX;
    private static int _sectionY;
    private static int _column;
    private static int _startY;
    private static int _endY;
    private static int _endX;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        if (Main.dedServ || !config.PreframeSections)
        {
            Reset();
            return created;
        }

        MethodInfo? reframe = typeof(WorldGen).GetMethod(nameof(WorldGen.Reframe), new[] { typeof(int), typeof(int), typeof(bool) });
        MethodInfo? framed = typeof(WorldSections).GetMethod(nameof(WorldSections.SetSectionFramed), new[] { typeof(int), typeof(int) });
        MethodInfo? bounds = typeof(WorldGen).GetMethod(nameof(WorldGen.GetSectionBounds));
        if (reframe is null || framed is null || bounds is null)
        {
            Reset();
            return created;
        }

        _active = true;
        _working = false;
        created.Add(new AssetMemoryPatch.CallbackDisposable(Reset));
        Console.WriteLine("[MobilePerfSections] Pre-framing offscreen sections active (0.75 ms/tick budget).");
        return created;
    }

    internal static void OnWorldUnload() => _working = false;

    internal static void OnPostUpdateEverything()
    {
        if (!_active || Main.gameMenu || WorldGen.gen || Main.sectionManager is null || !Main.sectionManager.AnyUnfinishedSections)
        {
            return;
        }

        if (_working && (Main.sectionManager.SectionFramed(_sectionX, _sectionY) || !Main.sectionManager.SectionLoaded(_sectionX, _sectionY)))
        {
            _working = false;
        }

        if (!_working && !PickSection())
        {
            return;
        }

        long start = Stopwatch.GetTimestamp();
        bool prevMapUpdate = WorldGen.noMapUpdate;
        WorldGen.noMapUpdate = true;
        RenderTargetCachePatch.SuppressOffscreenFrameDirty = true;
        try
        {
            while (_column < _endX)
            {
                for (int y = _startY; y < _endY; y++)
                {
                    WorldGen.Reframe(_column, y, resetFrame: true);
                }
                _column++;
                if (Stopwatch.GetTimestamp() - start >= MobileBudgetTicks)
                {
                    break;
                }
            }
        }
        finally
        {
            RenderTargetCachePatch.SuppressOffscreenFrameDirty = false;
            WorldGen.noMapUpdate = prevMapUpdate;
        }

        if (_column >= _endX)
        {
            Main.sectionManager.SetSectionFramed(_sectionX, _sectionY);
            _working = false;
        }
    }

    private static bool PickSection()
    {
        int screenLeft = (int)(Main.screenPosition.X / 16f);
        int screenTop = (int)(Main.screenPosition.Y / 16f);
        int screenRight = (int)((Main.screenPosition.X + Main.screenWidth) / 16f);
        int screenBottom = (int)((Main.screenPosition.Y + Main.screenHeight) / 16f);

        Vector2 velocity = Main.LocalPlayer?.velocity ?? Vector2.Zero;
        int left = NearTiles + (int)(Math.Max(-velocity.X, 0f) / 16f * LookTicks);
        int right = NearTiles + (int)(Math.Max(velocity.X, 0f) / 16f * LookTicks);
        int up = NearTiles + (int)(Math.Max(-velocity.Y, 0f) / 16f * LookTicks);
        int down = NearTiles + (int)(Math.Max(velocity.Y, 0f) / 16f * LookTicks);

        int firstX = Math.Max(Netplay.GetSectionX(Math.Max(screenLeft - left, 0)), 0);
        int lastX = Math.Min(Netplay.GetSectionX(Math.Min(screenRight + right, Main.maxTilesX - 1)), Main.maxSectionsX - 1);
        int firstY = Math.Max(Netplay.GetSectionY(Math.Max(screenTop - up, 0)), 0);
        int lastY = Math.Min(Netplay.GetSectionY(Math.Min(screenBottom + down, Main.maxTilesY - 1)), Main.maxSectionsY - 1);

        int best = int.MaxValue;
        for (int sx = firstX; sx <= lastX; sx++)
        {
            for (int sy = firstY; sy <= lastY; sy++)
            {
                if (!Main.sectionManager.SectionLoaded(sx, sy) || Main.sectionManager.SectionFramed(sx, sy))
                {
                    continue;
                }

                int dx = Math.Max(Math.Max(sx * SectionWidth - screenRight, screenLeft - (sx + 1) * SectionWidth), 0);
                int dy = Math.Max(Math.Max(sy * SectionHeight - screenBottom, screenTop - (sy + 1) * SectionHeight), 0);
                int distance = Math.Max(dx, dy);
                // Keep at least 16 tiles outside the visible viewport so we never touch rendered tiles.
                if (distance >= 16 && distance < best)
                {
                    best = distance;
                    _sectionX = sx;
                    _sectionY = sy;
                }
            }
        }

        if (best == int.MaxValue)
        {
            return false;
        }

        WorldGen.GetSectionBounds(_sectionX, _sectionY, _sectionX, _sectionY, out int tileStartX, out int tileEndX, out int tileStartY, out int tileEndY);
        _column = Math.Max(1, tileStartX - 1);
        _endX = Math.Min(Main.maxTilesX - 1, tileEndX + 1);
        _startY = Math.Max(1, tileStartY - 1);
        _endY = Math.Min(Main.maxTilesY - 1, tileEndY + 1);
        _working = true;
        return true;
    }

    private static void Reset()
    {
        _active = false;
        _working = false;
        RenderTargetCachePatch.SuppressOffscreenFrameDirty = false;
    }
}
