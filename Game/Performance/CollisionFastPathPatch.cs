using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ID;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates hot-path heap allocations, redundant tile lookups, and provably dead work in
/// <see cref="Collision.SlopeCollision"/>, <see cref="Collision.TileCollision"/>, and
/// <see cref="Collision.CheckAABBvLineCollision(Vector2, Vector2, Vector2, Vector2, float, ref float)"/>
/// with exact physics parity across all devices:
/// <list type="bullet">
/// <item><see cref="Collision.SlopeCollision"/>: replaces the per-call <c>new bool[5]</c> heap
/// allocation with a 4-bit stack mask, caches <see cref="Tile"/> once per coordinate, skips non-sloped
/// tiles immediately, and avoids calling <see cref="Collision.TileCollision"/> with zero delta when no
/// slope was contacted.</item>
/// <item><see cref="Collision.TileCollision"/>: returns <see cref="Vector2.Zero"/> immediately after
/// clearing <see cref="Collision.up"/> and <see cref="Collision.down"/> when <c>Velocity == Vector2.Zero</c>
/// (all four contact branches are mathematically unreachable when <c>Position + Velocity == Position</c>).</item>
/// <item><see cref="Collision.CheckAABBvLineCollision(Vector2, Vector2, Vector2, Vector2, float, ref float)"/>:
/// replaces the per-hit <c>new Vector2[4]</c> heap array and <c>Atan2</c> + 4x <c>RotatedBy</c>
/// (<c>Sin</c>/<c>Cos</c>) with stack storage and direct unit-vector rotation.</item>
/// </list>
/// </summary>
internal static class CollisionFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.collision", priority: 900);
            int installed = 0;

            MethodInfo? tileCollision = typeof(Collision).GetMethod(
                nameof(Collision.TileCollision),
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(Vector2), typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(int) },
                null);
            if (IlConflictGuard.TryInstallILHook(
                    "Collision.TileCollisionZeroVel",
                    tileCollision,
                    TryApplyTileCollisionZeroVel,
                    config: hookOrder).Hook is { } tileHook)
            {
                created.Add(tileHook);
                installed++;
            }

            MethodInfo? slopeCollision = typeof(Collision).GetMethod(
                nameof(Collision.SlopeCollision),
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(Vector2), typeof(int), typeof(int), typeof(float), typeof(bool) },
                null);
            MethodInfo? slopeFast = typeof(CollisionFastPathPatch).GetMethod(nameof(SlopeCollisionFast), AnyFlags);
            if (slopeFast is not null && IlConflictGuard.TryInstallFastPathILHook(
                    "Collision.SlopeCollisionFast",
                    slopeCollision,
                    slopeFast,
                    config: hookOrder).Hook is { } slopeHook)
            {
                created.Add(slopeHook);
                installed++;
            }

            MethodInfo? checkLine = typeof(Collision).GetMethod(
                nameof(Collision.CheckAABBvLineCollision),
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(Vector2), typeof(Vector2), typeof(Vector2), typeof(float), typeof(float).MakeByRefType() },
                null);
            MethodInfo? checkLineFast = typeof(CollisionFastPathPatch).GetMethod(nameof(CheckAabbLineWidthFast), AnyFlags);
            if (checkLineFast is not null && IlConflictGuard.TryInstallFastPathILHook(
                    "Collision.CheckAabbLineWidthFast",
                    checkLine,
                    checkLineFast,
                    config: hookOrder).Hook is { } lineHook)
            {
                created.Add(lineHook);
                installed++;
            }

            if (installed > 0)
            {
                Console.WriteLine($"[MobilePerfCollision] Active: hooks={installed}/3.");
            }

            return created;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            Console.WriteLine($"[MobilePerfCollision] Skipped ({ex.Message}).");
            return Array.Empty<IDisposable>();
        }
    }

    private static bool TryApplyTileCollisionZeroVel(ILContext il)
    {
        MethodInfo? tryZero = typeof(CollisionFastPathPatch).GetMethod(nameof(TryClearOnZeroVelocity), AnyFlags);
        MethodInfo? vecZero = typeof(Vector2).GetProperty(nameof(Vector2.Zero))?.GetGetMethod();
        if (tryZero is null || vecZero is null || il.Instrs.Count == 0)
        {
            return false;
        }

        Instruction first = il.Instrs[0];
        var cursor = new ILCursor(il);
        cursor.Emit(OpCodes.Ldarg_1);
        cursor.Emit(OpCodes.Call, il.Import(tryZero));
        cursor.Emit(OpCodes.Brfalse, first);
        cursor.Emit(OpCodes.Call, il.Import(vecZero));
        cursor.Emit(OpCodes.Ret);
        return true;
    }

    private static bool TryClearOnZeroVelocity(Vector2 velocity)
    {
        // When velocity is exact zero, vector2 == vector3 so all four directional contact branches
        // inside TileCollision contradict the strict overlap guard; only clearing up/down has effect.
        if (velocity.X == 0f && velocity.Y == 0f)
        {
            Collision.up = false;
            Collision.down = false;
            return true;
        }

        return false;
    }

    private static Vector4 SlopeCollisionFast(
        Vector2 position,
        Vector2 velocity,
        int width,
        int height,
        float gravity,
        bool fall)
    {
        Collision.stair = false;
        Collision.stairFall = false;
        Collision.sloping = false;

        int slopeMask = 0;
        float y = position.Y;
        float y2 = position.Y;
        Vector2 vector = position;
        Vector2 vector2 = position;
        Vector2 vector3 = velocity;

        int maxX = Main.maxTilesX - 1;
        int maxY = Main.maxTilesY - 1;
        int startX = Utils.Clamp((int)(position.X / 16f) - 1, 0, maxX);
        int endX = Utils.Clamp((int)((position.X + width) / 16f) + 2, 0, maxX);
        int startY = Utils.Clamp((int)(position.Y / 16f) - 1, 0, maxY);
        int endY = Utils.Clamp((int)((position.Y + height) / 16f) + 2, 0, maxY);

        Tilemap tiles = Main.tile;
        bool[] tileSolid = Main.tileSolid;
        bool[] tileSolidTop = Main.tileSolidTop;
        bool[] platforms = TileID.Sets.Platforms;
        float posRight = position.X + width;
        float posBottom = position.Y + height;
        float absVelX = Math.Abs(velocity.X);

        for (int i = startX; i < endX; i++)
        {
            float tileX = i * 16;
            for (int j = startY; j < endY; j++)
            {
                Tile tile = tiles[i, j];
                if (!tile.HasTile || tile.IsActuated)
                {
                    continue;
                }

                // Non-sloped tiles cannot affect any output or flag inside SlopeCollision.
                int slope = (int)tile.Slope;
                if (slope == 0)
                {
                    continue;
                }

                ushort tileType = tile.TileType;
                if (!tileSolid[tileType] && (!tileSolidTop[tileType] || tile.TileFrameY != 0))
                {
                    continue;
                }

                float tileY = j * 16;
                float hitY = tileY;
                int hitHeight = 16;
                if (tile.IsHalfBlock)
                {
                    hitY += 8f;
                    hitHeight = 8;
                }

                if (!(posRight > tileX) || !(position.X < tileX + 16f) || !(posBottom > hitY) || !(position.Y < hitY + hitHeight))
                {
                    continue;
                }

                bool isPlatform = platforms[tileType];
                if (isPlatform)
                {
                    if (velocity.Y < 0f ||
                        posBottom < tileY ||
                        posBottom - (1f + absVelX) > tileY + 16f ||
                        (((slope == 1 && velocity.X >= 0f) || (slope == 2 && velocity.X <= 0f)) && posBottom / 16f - 1f == j))
                    {
                        continue;
                    }
                }

                bool fallPlatform = fall && isPlatform;
                if (!(posRight > tileX) || !(position.X < tileX + 16f) || !(posBottom > tileY) || !(position.Y < tileY + 16f))
                {
                    continue;
                }

                float num4 = 0f;
                if (slope == 3 || slope == 4)
                {
                    if (slope == 3)
                    {
                        num4 = position.X - tileX;
                    }
                    else
                    {
                        num4 = tileX + 16f - posRight;
                    }

                    if (num4 >= 0f)
                    {
                        if (position.Y <= tileY + 16f - num4)
                        {
                            float num5 = tileY + 16f - vector.Y - num4;
                            if (position.Y + num5 > y2)
                            {
                                vector2.Y = position.Y + num5;
                                y2 = vector2.Y;
                                if (vector3.Y < 0.0101f)
                                {
                                    vector3.Y = 0.0101f;
                                }

                                slopeMask |= 1 << slope;
                            }
                        }
                    }
                    else if (position.Y > tileY)
                    {
                        float num6 = tileY + 16f;
                        if (vector2.Y < num6)
                        {
                            vector2.Y = num6;
                            if (vector3.Y < 0.0101f)
                            {
                                vector3.Y = 0.0101f;
                            }
                        }
                    }

                    continue;
                }

                if (slope != 1 && slope != 2)
                {
                    continue;
                }

                if (slope == 1)
                {
                    num4 = position.X - tileX;
                }
                else
                {
                    num4 = tileX + 16f - posRight;
                }

                if (num4 >= 0f)
                {
                    if (!(posBottom >= tileY + num4))
                    {
                        continue;
                    }

                    float num7 = tileY - (vector.Y + height) + num4;
                    if (!(position.Y + num7 < y))
                    {
                        continue;
                    }

                    if (fallPlatform)
                    {
                        Collision.stairFall = true;
                        continue;
                    }

                    Collision.stair = isPlatform;
                    vector2.Y = position.Y + num7;
                    y = vector2.Y;
                    if (vector3.Y > 0f)
                    {
                        vector3.Y = 0f;
                    }

                    slopeMask |= 1 << slope;
                    continue;
                }

                if (isPlatform && !(posBottom - 4f - absVelX <= tileY))
                {
                    if (fallPlatform)
                    {
                        Collision.stairFall = true;
                    }

                    continue;
                }

                float num8 = tileY - height;
                if (!(vector2.Y > num8))
                {
                    continue;
                }

                if (fallPlatform)
                {
                    Collision.stairFall = true;
                    continue;
                }

                Collision.stair = isPlatform;
                vector2.Y = num8;
                if (vector3.Y > 0f)
                {
                    vector3.Y = 0f;
                }
            }
        }

        Vector2 delta = vector2 - position;
        if (delta.X == 0f && delta.Y == 0f)
        {
            Collision.up = false;
            Collision.down = false;
            return new Vector4(vector2, vector3.X, vector3.Y);
        }

        Vector2 resolved = Collision.TileCollision(position, delta, width, height);
        if (resolved.Y > delta.Y)
        {
            float num9 = delta.Y - resolved.Y;
            vector2.Y = position.Y + resolved.Y;
            if ((slopeMask & (1 << 1)) != 0)
            {
                vector2.X = position.X - num9;
            }

            if ((slopeMask & (1 << 2)) != 0)
            {
                vector2.X = position.X + num9;
            }

            vector3.X = 0f;
            vector3.Y = 0f;
            Collision.up = false;
        }
        else if (resolved.Y < delta.Y)
        {
            float num10 = resolved.Y - delta.Y;
            vector2.Y = position.Y + resolved.Y;
            if ((slopeMask & (1 << 3)) != 0)
            {
                vector2.X = position.X - num10;
            }

            if ((slopeMask & (1 << 4)) != 0)
            {
                vector2.X = position.X + num10;
            }

            vector3.X = 0f;
            vector3.Y = 0f;
        }

        return new Vector4(vector2, vector3.X, vector3.Y);
    }

    private static bool CheckAabbLineWidthFast(
        Vector2 objectPosition,
        Vector2 objectDimensions,
        Vector2 lineStart,
        Vector2 lineEnd,
        float lineWidth,
        ref float collisionPoint)
    {
        float halfWidth = lineWidth * 0.5f;
        Vector2 position = lineStart;
        Vector2 dimensions = lineEnd - lineStart;
        if (dimensions.X > 0f)
        {
            dimensions.X += lineWidth;
            position.X -= halfWidth;
        }
        else
        {
            position.X += dimensions.X - halfWidth;
            dimensions.X = 0f - dimensions.X + lineWidth;
        }

        if (dimensions.Y > 0f)
        {
            dimensions.Y += lineWidth;
            position.Y -= halfWidth;
        }
        else
        {
            position.Y += dimensions.Y - halfWidth;
            dimensions.Y = 0f - dimensions.Y + lineWidth;
        }

        if (!Collision.CheckAABBvAABBCollision(objectPosition, objectDimensions, position, dimensions))
        {
            return false;
        }

        Vector2 v0 = objectPosition - lineStart;
        Vector2 v2 = v0 + objectDimensions;
        Vector2 lineVec = lineEnd - lineStart;
        float lineLength = lineVec.Length();

        float cos;
        float sin;
        if (lineLength > 0f)
        {
            float invLen = 1f / lineLength;
            cos = lineVec.X * invLen;
            sin = lineVec.Y * invLen;
        }
        else
        {
            cos = 1f;
            sin = 0f;
        }

        // Rotate the 4 AABB corners by -atan2(lineVec.Y, lineVec.X):
        // x' = x*cos + y*sin, y' = -x*sin + y*cos.
        Span<Vector2> corners = stackalloc Vector2[4];
        corners[0] = new Vector2(v0.X * cos + v0.Y * sin, -v0.X * sin + v0.Y * cos);
        corners[1] = new Vector2(v2.X * cos + v0.Y * sin, -v2.X * sin + v0.Y * cos);
        corners[2] = new Vector2(v2.X * cos + v2.Y * sin, -v2.X * sin + v2.Y * cos);
        corners[3] = new Vector2(v0.X * cos + v2.Y * sin, -v0.X * sin + v2.Y * cos);

        collisionPoint = lineLength;
        bool result = false;
        for (int i = 0; i < 4; i++)
        {
            Vector2 c = corners[i];
            if (Math.Abs(c.Y) < halfWidth && c.X < collisionPoint && c.X >= 0f)
            {
                collisionPoint = c.X;
                result = true;
            }
        }

        Vector2 topStart = new Vector2(0f, halfWidth);
        Vector2 bottomStart = new Vector2(0f, 0f - halfWidth);
        // Both segment edges are horizontal vectors (lineLength, 0f).
        for (int j = 0; j < 4; j++)
        {
            int next = (j + 1) & 3;
            Vector2 edgeStart = corners[j];
            Vector2 edgeDir = corners[next] - edgeStart;
            float denom = lineLength * edgeDir.Y;
            if (denom == 0f)
            {
                continue;
            }

            float invDenom = 1f / denom;

            // Top boundary segment: (0, +halfWidth) -> (lineLength, +halfWidth)
            float topRelX = edgeStart.X - topStart.X;
            float topRelY = edgeStart.Y - topStart.Y;
            float tTop = (topRelX * edgeDir.Y - topRelY * edgeDir.X) * invDenom;
            if (tTop >= 0f && tTop <= 1f)
            {
                float uTop = (-topRelY * lineLength) * invDenom;
                if (uTop >= 0f && uTop <= 1f)
                {
                    result = true;
                    collisionPoint = Math.Min(collisionPoint, tTop * lineLength);
                }
            }

            // Bottom boundary segment: (0, -halfWidth) -> (lineLength, -halfWidth)
            float botRelX = edgeStart.X - bottomStart.X;
            float botRelY = edgeStart.Y - bottomStart.Y;
            float tBot = (botRelX * edgeDir.Y - botRelY * edgeDir.X) * invDenom;
            if (tBot >= 0f && tBot <= 1f)
            {
                float uBot = (-botRelY * lineLength) * invDenom;
                if (uBot >= 0f && uBot <= 1f)
                {
                    result = true;
                    collisionPoint = Math.Min(collisionPoint, tBot * lineLength);
                }
            }
        }

        return result;
    }
}
