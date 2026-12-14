using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 10 #22C &amp; #23:
/// <list type="bullet">
/// <item>NEON saturating-subtract <see cref="Dust.GetColor(Color)"/> (2 instructions, zero branches)
/// and active-only bitset iteration inside <see cref="Dust.UpdateDust"/> so empty/sparse dust pools
/// skip up to ~5,900 dead heap objects per tick with exact vanilla <c>maxDustToDraw</c> semantics.</item>
/// <item>16x16-tile settled-chunk bitmap and fast equilibrium retirement for <see cref="Liquid.UpdateLiquid"/>
/// and <see cref="Liquid.Update"/> so still lakes, oceans, and Calamity Abyss reservoirs cost 0 CPU
/// until an adjacent tile breaks, places, slopes, or receives liquid.</item>
/// </list>
/// </summary>
internal static class SimdDustAndLiquidPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int MaxDust = 6000;
    private const int ChunkShift = 4; // 16x16-tile chunks

    private delegate Color DustGetColorOrig(Dust self, Color newColor);
    private delegate Color DustGetColorHook(DustGetColorOrig orig, Dust self, Color newColor);

    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);
    private delegate void LiquidUpdateOrig(Liquid self);
    private delegate void LiquidUpdateHook(LiquidUpdateOrig orig, Liquid self);
    private delegate void AddWaterOrig(int x, int y);
    private delegate void AddWaterHook(AddWaterOrig orig, int x, int y);
    private delegate void DelWaterOrig(int l);
    private delegate void DelWaterHook(DelWaterOrig orig, int l);
    private delegate void QuickWaterOrig(int verbose, int minY, int maxY);
    private delegate void QuickWaterHook(QuickWaterOrig orig, int verbose, int minY, int maxY);
    private delegate void SquareTileFrameOrig(int i, int j, bool resetFrame);
    private delegate void SquareTileFrameHook(SquareTileFrameOrig orig, int i, int j, bool resetFrame);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "wetCounter")]
    private static extern ref int LiquidWetCounterRef(Liquid unused);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_netChangeSet")]
    private static extern ref HashSet<int> LiquidNetChangeSetRef(Liquid unused);

    // ---- #22C Dust.UpdateDust state ----
    private static uint _dustReconcileTick;
    private static int _lastMaxDustToDraw = MaxDust;

    // ---- #23 Liquid 16x16 settled-chunk bitmap state ----
    private static int _chunksX;
    private static int _chunksY;
    private static int _totalChunks;
    private static ulong[] _settledBits = Array.Empty<ulong>();
    private static ulong[] _dirtyCycleBits = Array.Empty<ulong>();
    private static ulong[] _touchedCycleBits = Array.Empty<ulong>();
    private static int[] _chunkActiveCount = Array.Empty<int>();
    private static int _internalLiquidDepth;
    private static bool _liquidBitmapActive;
    private static bool _hasWetCounterAccessor;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.wave10.simdliquid", priority: 894);

        // Do NOT detour Dust.GetColor (blocks RyuJIT inlining across thousands of dusts/frame).
        // Only patch Dust.UpdateDust active-slot skipping when ActiveEntityIndexPatch is enabled.
        bool dustColorOk = false;
        bool dustLoopOk = !Main.dedServ && config.HotLoopPooling && ActiveEntityIndexPatch.IsActive &&
                          TryInstallDustUpdateActiveLoop(created, order);
        bool liquidOk = !string.Equals(Environment.GetEnvironmentVariable("TML_LIQUID_CHUNK_BITMAP"), "0", StringComparison.Ordinal) &&
                        TryInstallLiquidSettledChunkBitmap(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfWave10SimdLiquid] Active: dustGetColorNeon={(dustColorOk ? "on" : "off")}, " +
                $"dustUpdateActiveLoop={(dustLoopOk ? "on" : "off")}, " +
                $"liquidChunkBitmap={(liquidOk ? "on" : "off")}.");
        }

        return created;
    }

    internal static void OnWorldLoad()
    {
        ResetLiquidChunks();
        _dustReconcileTick = 0;
        _lastMaxDustToDraw = Main.maxDustToDraw;
    }

    internal static void OnWorldUnload()
    {
        ResetLiquidChunks();
        _dustReconcileTick = 0;
        _lastMaxDustToDraw = MaxDust;
    }

    private static void ResetState()
    {
        _dustReconcileTick = 0;
        _lastMaxDustToDraw = MaxDust;
        _internalLiquidDepth = 0;
        _liquidBitmapActive = false;
        _hasWetCounterAccessor = false;
        _chunksX = 0;
        _chunksY = 0;
        _totalChunks = 0;
        _settledBits = Array.Empty<ulong>();
        _dirtyCycleBits = Array.Empty<ulong>();
        _touchedCycleBits = Array.Empty<ulong>();
        _chunkActiveCount = Array.Empty<int>();
    }

    // =========================================================================
    // #22C-1: NEON branchless saturating subtract for Dust.GetColor(Color)
    // =========================================================================

    private static bool TryInstallDustGetColorNeon(List<IDisposable> created, DetourConfig order)
    {
        if (!AdvSimd.IsSupported)
        {
            return false;
        }

        try
        {
            MethodInfo? getColor = typeof(Dust).GetMethod(
                nameof(Dust.GetColor), AnyFlags, null, new[] { typeof(Color) }, null);
            if (getColor is null || HasExternalHooks(getColor))
            {
                return false;
            }

            created.Add(new Hook(getColor, (DustGetColorHook)OnDustGetColorNeon, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWave10SimdLiquid] Dust.GetColor NEON skipped: {ex.Message}");
            return false;
        }
    }

    private static Color OnDustGetColorNeon(DustGetColorOrig orig, Dust self, Color newColor)
    {
        if (self.type == 284)
        {
            return Color.Transparent;
        }

        // Exact bit-for-bit match to clamp(color - (255 - newColor), 0, 255):
        // (255 - newColor.c) == (byte)(~newColor.c), so unsigned saturating subtract handles all 4 RGBA bytes in 2 NEON ops.
        Vector64<byte> vColor = Vector64.CreateScalarUnsafe(self.color.PackedValue).AsByte();
        Vector64<byte> vInvNew = Vector64.CreateScalarUnsafe(~newColor.PackedValue).AsByte();
        Color result = default;
        result.PackedValue = AdvSimd.SubtractSaturate(vColor, vInvNew).AsUInt32().ToScalar();
        return result;
    }

    // =========================================================================
    // #22C-2: Dust.UpdateDust active-slot skipping via DustMask
    // =========================================================================

    private static bool TryInstallDustUpdateActiveLoop(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? updateDust = typeof(Dust).GetMethod(
                nameof(Dust.UpdateDust), AnyFlags, null, Type.EmptyTypes, null);
            if (updateDust is null)
            {
                return false;
            }

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "Wave10.DustUpdateActiveLoop",
                updateDust,
                TryPatchDustUpdateLoop,
                skipIfExternalILHook: true,
                config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWave10SimdLiquid] Dust.UpdateDust active loop skipped: {ex.Message}");
            return false;
        }
    }

    private static bool TryPatchDustUpdateLoop(ILContext il)
    {
        MethodInfo? firstIdx = typeof(SimdDustAndLiquidPatch).GetMethod(nameof(FirstDustUpdateIndex), AnyFlags);
        MethodInfo? nextIdx = typeof(SimdDustAndLiquidPatch).GetMethod(nameof(NextDustUpdateIndex), AnyFlags);
        if (firstIdx is null || nextIdx is null)
        {
            return false;
        }

        var instrs = il.Instrs;
        int initIdx = -1;
        int loopVar = -1;
        int bodyStart = -1;

        // Match `for (int i = 0; i < 6000; i++) { Dust dust = Main.dust[i]; ... }`
        for (int i = 0; i + 6 < instrs.Count; i++)
        {
            if (instrs[i].OpCode != OpCodes.Ldc_I4_0 ||
                !TryGetStlocIndex(instrs[i + 1], out int candidateVar) ||
                (instrs[i + 2].OpCode != OpCodes.Br && instrs[i + 2].OpCode != OpCodes.Br_S))
            {
                continue;
            }

            bool matched = false;
            int searchEnd = Math.Min(instrs.Count - 2, i + 12);
            for (int k = i + 3; k < searchEnd; k++)
            {
                if (instrs[k].OpCode == OpCodes.Ldsfld &&
                    instrs[k].Operand is FieldReference fr &&
                    fr.Name == "dust" &&
                    TryGetLdlocIndex(instrs[k + 1], out int lv) &&
                    lv == candidateVar &&
                    instrs[k + 2].OpCode == OpCodes.Ldelem_Ref)
                {
                    matched = true;
                    bodyStart = k;
                    break;
                }
            }

            if (matched)
            {
                initIdx = i;
                loopVar = candidateVar;
                break;
            }
        }

        if (initIdx < 0 || loopVar < 0)
        {
            return false;
        }

        // Locate matching loop tail: `ldloc i; ldc.i4.1; add; stloc i; ldloc i; ldc.i4 6000; blt`
        int incIdx = -1;
        for (int i = bodyStart + 3; i + 6 < instrs.Count; i++)
        {
            if (TryGetLdlocIndex(instrs[i], out int lv1) && lv1 == loopVar &&
                instrs[i + 1].OpCode == OpCodes.Ldc_I4_1 &&
                instrs[i + 2].OpCode == OpCodes.Add &&
                TryGetStlocIndex(instrs[i + 3], out int sv1) && sv1 == loopVar &&
                TryGetLdlocIndex(instrs[i + 4], out int lv2) && lv2 == loopVar &&
                instrs[i + 5].MatchLdcI4(MaxDust) &&
                (instrs[i + 6].OpCode == OpCodes.Blt || instrs[i + 6].OpCode == OpCodes.Blt_S))
            {
                incIdx = i;
                break;
            }
        }

        if (incIdx < 0)
        {
            return false;
        }

        // Replace `ldc.i4.0` with `call FirstDustUpdateIndex()`.
        instrs[initIdx].OpCode = OpCodes.Call;
        instrs[initIdx].Operand = il.Import(firstIdx);

        // Replace `ldc.i4.1; add` with `call NextDustUpdateIndex(i)` in-place so all branch targets stay valid.
        instrs[incIdx + 1].OpCode = OpCodes.Call;
        instrs[incIdx + 1].Operand = il.Import(nextIdx);
        instrs[incIdx + 2].OpCode = OpCodes.Nop;
        instrs[incIdx + 2].Operand = null;
        return true;
    }

    private static bool _useDustBitsetThisTick;

    public static int FirstDustUpdateIndex()
    {
        uint tick = Main.GameUpdateCount;
        int maxDraw = Main.maxDustToDraw;
        bool needReconcile = !ActiveEntityIndexPatch.HasDustIndex ||
                             maxDraw != _lastMaxDustToDraw ||
                             unchecked(tick - _dustReconcileTick) >= 64u;
        _lastMaxDustToDraw = maxDraw;

        if (needReconcile)
        {
            _dustReconcileTick = tick;
            _useDustBitsetThisTick = false;
            return 0;
        }

        _useDustBitsetThisTick = true;
        return ActiveEntityIndexPatch.NextActiveDust(-1, MaxDust);
    }

    public static int NextDustUpdateIndex(int current)
    {
        if (!_useDustBitsetThisTick)
        {
            return current + 1;
        }

        return ActiveEntityIndexPatch.NextActiveDust(current, MaxDust);
    }

    // =========================================================================
    // #23: Settled-chunk 16x16 bitmap & fast equilibrium sleep for Liquid
    // =========================================================================

    private static bool TryInstallLiquidSettledChunkBitmap(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? updateLiquid = typeof(Liquid).GetMethod(
                nameof(Liquid.UpdateLiquid), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? liquidUpdate = typeof(Liquid).GetMethod(
                nameof(Liquid.Update), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? addWater = typeof(Liquid).GetMethod(
                nameof(Liquid.AddWater), AnyFlags, null, new[] { typeof(int), typeof(int) }, null);
            MethodInfo? delWater = typeof(Liquid).GetMethod(
                nameof(Liquid.DelWater), AnyFlags, null, new[] { typeof(int) }, null);
            MethodInfo? reInit = typeof(Liquid).GetMethod(
                nameof(Liquid.ReInit), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? startPanic = typeof(Liquid).GetMethod(
                nameof(Liquid.StartPanic), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? quickWater = typeof(Liquid).GetMethod(
                nameof(Liquid.QuickWater), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(int) }, null);
            MethodInfo? squareTileFrame = typeof(WorldGen).GetMethod(
                nameof(WorldGen.SquareTileFrame), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(bool) }, null);

            if (updateLiquid is null || liquidUpdate is null || addWater is null || delWater is null ||
                squareTileFrame is null || HasExternalHooks(updateLiquid) || HasExternalHooks(liquidUpdate))
            {
                return false;
            }

            _hasWetCounterAccessor =
                typeof(Liquid).GetField("wetCounter", AnyFlags)?.FieldType == typeof(int) &&
                typeof(Liquid).GetField("_netChangeSet", AnyFlags)?.FieldType == typeof(HashSet<int>);

            created.Add(new Hook(updateLiquid, (VoidHook)OnUpdateLiquid, order));
            created.Add(new Hook(liquidUpdate, (LiquidUpdateHook)OnLiquidUpdate, order));
            created.Add(new Hook(addWater, (AddWaterHook)OnAddWater, order));
            created.Add(new Hook(delWater, (DelWaterHook)OnDelWater, order));
            created.Add(new Hook(squareTileFrame, (SquareTileFrameHook)OnSquareTileFrame, order));

            if (reInit is not null)
            {
                created.Add(new Hook(reInit, (VoidHook)OnLiquidReset, order));
            }
            if (startPanic is not null)
            {
                created.Add(new Hook(startPanic, (VoidHook)OnLiquidReset, order));
            }
            if (quickWater is not null)
            {
                created.Add(new Hook(quickWater, (QuickWaterHook)OnQuickWater, order));
            }

            _liquidBitmapActive = true;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWave10SimdLiquid] Liquid chunk bitmap skipped: {ex.Message}");
            return false;
        }
    }

    private static void EnsureLiquidChunkArrays()
    {
        int cx = (Main.maxTilesX + 15) >> ChunkShift;
        int cy = (Main.maxTilesY + 15) >> ChunkShift;
        if (cx <= 0 || cy <= 0)
        {
            return;
        }

        if (cx == _chunksX && cy == _chunksY && _totalChunks == cx * cy)
        {
            return;
        }

        _chunksX = cx;
        _chunksY = cy;
        _totalChunks = cx * cy;
        int words = (_totalChunks + 63) >> 6;
        _settledBits = new ulong[words];
        _dirtyCycleBits = new ulong[words];
        _touchedCycleBits = new ulong[words];
        _chunkActiveCount = new int[_totalChunks];
    }

    private static void ResetLiquidChunks()
    {
        if (_settledBits.Length > 0)
        {
            Array.Clear(_settledBits);
            Array.Clear(_dirtyCycleBits);
            Array.Clear(_touchedCycleBits);
            Array.Clear(_chunkActiveCount);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetChunkIndex(int tileX, int tileY)
    {
        int cx = tileX >> ChunkShift;
        int cy = tileY >> ChunkShift;
        if ((uint)cx >= (uint)_chunksX || (uint)cy >= (uint)_chunksY)
        {
            return -1;
        }

        return cy * _chunksX + cx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsChunkSettled(int chunkIdx)
    {
        if ((uint)chunkIdx >= (uint)_totalChunks)
        {
            return false;
        }

        return (_settledBits[chunkIdx >> 6] & (1UL << (chunkIdx & 63))) != 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WakeChunkNeighborhood(int tileX, int tileY)
    {
        int total = _totalChunks;
        if (total == 0)
        {
            return;
        }

        int cx = tileX >> ChunkShift;
        int cy = tileY >> ChunkShift;
        int minX = cx > 0 ? cx - 1 : 0;
        int maxX = cx + 1 < _chunksX ? cx + 1 : _chunksX - 1;
        int minY = cy > 0 ? cy - 1 : 0;
        int maxY = cy + 1 < _chunksY ? cy + 1 : _chunksY - 1;

        for (int y = minY; y <= maxY; y++)
        {
            int row = y * _chunksX;
            for (int x = minX; x <= maxX; x++)
            {
                int idx = row + x;
                int word = idx >> 6;
                ulong bit = 1UL << (idx & 63);
                _settledBits[word] &= ~bit;
                _dirtyCycleBits[word] |= bit;
            }
        }
    }

    private static void OnLiquidReset(VoidOrig orig)
    {
        ResetLiquidChunks();
        orig();
    }

    private static void OnQuickWater(QuickWaterOrig orig, int verbose, int minY, int maxY)
    {
        ResetLiquidChunks();
        orig(verbose, minY, maxY);
    }

    private static void OnSquareTileFrame(SquareTileFrameOrig orig, int i, int j, bool resetFrame)
    {
        if (_liquidBitmapActive && !WorldGen.gen && _totalChunks > 0)
        {
            WakeChunkNeighborhood(i, j);
        }

        orig(i, j, resetFrame);
    }

    private static void OnAddWater(AddWaterOrig orig, int x, int y)
    {
        if (!_liquidBitmapActive || WorldGen.gen)
        {
            orig(x, y);
            return;
        }

        EnsureLiquidChunkArrays();
        int chunkIdx = GetChunkIndex(x, y);

        if (_internalLiquidDepth == 0)
        {
            // External caller (bucket, pump, tile break, mod): wake 3x3 chunk neighborhood.
            WakeChunkNeighborhood(x, y);
        }
        else if (chunkIdx >= 0 && IsChunkSettled(chunkIdx))
        {
            // Internal ripple hit an already-settled chunk without crossing via a live movement wake.
            return;
        }

        int beforeNum = Liquid.numLiquid;
        orig(x, y);
        if (Liquid.numLiquid > beforeNum && chunkIdx >= 0)
        {
            _chunkActiveCount[chunkIdx]++;
            int w = chunkIdx >> 6;
            _touchedCycleBits[w] |= 1UL << (chunkIdx & 63);
        }
    }

    private static void OnDelWater(DelWaterOrig orig, int l)
    {
        if (!_liquidBitmapActive || WorldGen.gen || (uint)l >= (uint)Main.liquid.Length)
        {
            orig(l);
            return;
        }

        int x = Main.liquid[l].x;
        int y = Main.liquid[l].y;
        bool wasChecking = (uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY &&
                           Main.tile[x, y].CheckingLiquid;

        _internalLiquidDepth++;
        try
        {
            orig(l);
        }
        finally
        {
            _internalLiquidDepth--;
        }

        // DelWater clears CheckingLiquid=false on (x, y) iff slot l was actually removed (even if it called AddWater on neighbors).
        if (wasChecking && !Main.tile[x, y].CheckingLiquid)
        {
            int chunkIdx = GetChunkIndex(x, y);
            if (chunkIdx >= 0)
            {
                int c = _chunkActiveCount[chunkIdx] - 1;
                _chunkActiveCount[chunkIdx] = c > 0 ? c : 0;
                _touchedCycleBits[chunkIdx >> 6] |= 1UL << (chunkIdx & 63);
            }
        }
    }

    private static void OnUpdateLiquid(VoidOrig orig)
    {
        if (!_liquidBitmapActive || WorldGen.gen)
        {
            orig();
            return;
        }

        // O(1) idle skip when zero liquid is active or buffered and no multiplayer net deltas await flush.
        if (!Liquid.panicMode &&
            Liquid.numLiquid == 0 &&
            LiquidBuffer.numLiquidBuffer == 0 &&
            (Main.netMode != 2 || (_hasWetCounterAccessor && LiquidNetChangeSetRef(null!).Count == 0)))
        {
            Liquid.panicCounter = 0;
            Liquid.quickFall = Liquid.quickSettle;
            return;
        }

        EnsureLiquidChunkArrays();
        int prevWet = _hasWetCounterAccessor ? LiquidWetCounterRef(null!) : -1;

        _internalLiquidDepth++;
        try
        {
            orig();
        }
        finally
        {
            _internalLiquidDepth--;
        }

        // When a full liquid cycle completes (wetCounter wrapped back to 0), promote completely quiet chunks to settled.
        if (_hasWetCounterAccessor && prevWet > 0 && LiquidWetCounterRef(null!) == 0)
        {
            FinalizeLiquidCycleChunks();
        }
    }

    private static void FinalizeLiquidCycleChunks()
    {
        int words = _touchedCycleBits.Length;
        for (int w = 0; w < words; w++)
        {
            ulong touched = _touchedCycleBits[w];
            if (touched == 0UL)
            {
                continue;
            }

            ulong dirty = _dirtyCycleBits[w];
            ulong quiet = touched & ~dirty;
            int baseIdx = w << 6;
            while (quiet != 0UL)
            {
                int bit = (int)ulong.TrailingZeroCount(quiet);
                quiet &= quiet - 1UL;
                int idx = baseIdx + bit;
                if (idx < _totalChunks && _chunkActiveCount[idx] == 0)
                {
                    _settledBits[w] |= 1UL << bit;
                }
            }

            _touchedCycleBits[w] = 0UL;
            _dirtyCycleBits[w] = 0UL;
        }
    }

    private static void OnLiquidUpdate(LiquidUpdateOrig orig, Liquid self)
    {
        if (!_liquidBitmapActive || WorldGen.gen)
        {
            orig(self);
            return;
        }

        int x = self.x;
        int y = self.y;
        int chunkIdx = GetChunkIndex(x, y);
        if (chunkIdx >= 0)
        {
            int w = chunkIdx >> 6;
            ulong b = 1UL << (chunkIdx & 63);
            _touchedCycleBits[w] |= b;

            if ((_settledBits[w] & b) != 0UL)
            {
                self.kill = 999;
                return;
            }
        }

        // Fast 5-tile equilibrium short-circuit for completely immobilized interior full-liquid tiles
        // (avoids 8 full cycles = 80 ticks of 500-line horizontal averaging inside oceans/lakes/Abyss).
        if ((uint)x > 3u && x < Main.maxTilesX - 4 && (uint)y > 3u && y < Main.maxTilesY - 4)
        {
            Tile center = Main.tile[x, y];
            byte liq = center.LiquidAmount;
            int liqType = center.LiquidType;
            if (liq == byte.MaxValue &&
                !center.HasTile &&
                liqType != 1 && // Let lava run full vanilla LavaCheck/grass-burn semantics.
                !(y > Main.UnderworldLayer && liqType == 0) &&
                IsStaticEquilibriumNeighbor(Main.tile[x, y + 1], liqType) &&
                IsStaticEquilibriumNeighbor(Main.tile[x - 1, y], liqType) &&
                IsStaticEquilibriumNeighbor(Main.tile[x + 1, y], liqType) &&
                IsUpperEquilibriumNeighbor(Main.tile[x, y - 1], liqType))
            {
                self.kill = 999;
                return;
            }

            _internalLiquidDepth++;
            try
            {
                orig(self);
            }
            finally
            {
                _internalLiquidDepth--;
            }

            if (center.LiquidAmount != liq || center.LiquidType != liqType)
            {
                if (chunkIdx >= 0)
                {
                    _dirtyCycleBits[chunkIdx >> 6] |= 1UL << (chunkIdx & 63);
                }

                // If moving liquid is within 3 tiles of a 16x16 chunk boundary, wake adjacent chunks so flow crosses cleanly.
                int lx = x & 15;
                int ly = y & 15;
                if (lx <= 3 || lx >= 12 || ly <= 1 || ly >= 14)
                {
                    WakeChunkNeighborhood(x, y);
                }
            }

            return;
        }

        _internalLiquidDepth++;
        try
        {
            orig(self);
        }
        finally
        {
            _internalLiquidDepth--;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStaticEquilibriumNeighbor(Tile t, int centerLiquidType)
    {
        if (t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])
        {
            return t.LiquidAmount == 0 || t.LiquidType == centerLiquidType;
        }

        return t.LiquidAmount == byte.MaxValue && t.LiquidType == centerLiquidType;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUpperEquilibriumNeighbor(Tile t, int centerLiquidType) =>
        t.LiquidAmount == 0 || t.LiquidType == centerLiquidType;

    private static bool HasExternalHooks(MethodBase method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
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

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
