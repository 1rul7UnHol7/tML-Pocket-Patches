using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using OpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 7 zero-visual-loss simulation &amp; UI fast paths:
/// <list type="number">
/// <item><b>#6 Zero-Alloc Spatial Grid for <see cref="Projectile.Damage"/></b>: replaces the
/// full 200-slot <see cref="Main.npc"/> scan in <see cref="Projectile.Damage"/> with a flat
/// 16x16-tile (256x256 px) spatial hash grid backed by a stack-only 256-bit bitmask
/// (<see cref="NpcMask200"/>). Candidates are iterated in exact ascending <c>whoAmI</c> order
/// via <see cref="BitOperations.TrailingZeroCount(ulong)"/> with zero heap allocations, automatic
/// active-NPC fallback for beams/whips/custom-<c>Colliding</c> projectiles, and mid-tick
/// <see cref="NPC.NewNPC"/> / <see cref="NPC.StrikeNPC"/> synchronization.</item>
/// <item><b>#7 <see cref="Recipe.FindRecipes"/> Inverted-Index Cache</b>: indexes every active
/// recipe once by its rarest required ingredient/group into a flat CSR table so crafting/loot
/// updates evaluate only the ~30-200 recipes matching owned items (sorted by recipe index for
/// 100% identical ordering) instead of rescanning 25,000+ modded recipes.</item>
/// </list>
/// </summary>
internal static class SpatialGridAndRecipePatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int MaxNpcs = 200;
    private const int CellShift = 8; // 256 px = 16x16 tiles
    private const int GridBuckets = 1024;
    private const int GridBucketMask = GridBuckets - 1;
    private const float NpcCellPadPx = 24f; // Covers NPC 414's 8 px hitbox expansion + sub-tick jitter.
    private const int MaxGridCellsPerEntity = 16;

    // Vanilla projectile types with custom non-AABB hit logic in Terraria.Projectile.Colliding().
    private static readonly int[] VanillaCustomCollidingTypes =
    {
        85, 455, 461, 464, 466, 537, 580, 598, 607, 611, 614, 623, 632, 636, 642, 661,
        684, 686, 687, 697, 699, 707, 711, 756, 758, 802, 842, 871, 872, 877, 878, 879,
        919, 923, 927, 932, 933, 938, 939, 940, 941, 942, 943, 944, 945, 961, 963, 973,
        974, 985,
    };

    private delegate int NewNpcOrig(
        IEntitySource source,
        int x,
        int y,
        int type,
        int start,
        float ai0,
        float ai1,
        float ai2,
        float ai3,
        int target);
    private delegate int NewNpcHook(
        NewNpcOrig orig,
        IEntitySource source,
        int x,
        int y,
        int type,
        int start,
        float ai0,
        float ai1,
        float ai2,
        float ai3,
        int target);
    private delegate int StrikeNpcOrig(NPC self, NPC.HitInfo hit, bool fromNet, bool noPlayerInteraction);
    private delegate int StrikeNpcHook(StrikeNpcOrig orig, NPC self, NPC.HitInfo hit, bool fromNet, bool noPlayerInteraction);
    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);

    /// <summary>
    /// Stack-only 200-bit NPC candidate bitmask enabling zero-alloc, re-entrant, ascending
    /// <c>whoAmI</c> iteration inside <see cref="Projectile.Damage"/>.
    /// </summary>
    internal struct NpcMask200
    {
        public ulong M0;
        public ulong M1;
        public ulong M2;
        public ulong M3;
        public int SpawnVersion;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(int index)
        {
            uint u = (uint)index;
            ulong bit = 1UL << (int)(u & 63u);
            switch (u >> 6)
            {
                case 0: M0 |= bit; break;
                case 1: M1 |= bit; break;
                case 2: M2 |= bit; break;
                case 3: M3 |= bit; break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void OrWith(in NpcMask200 other)
        {
            M0 |= other.M0;
            M1 |= other.M1;
            M2 |= other.M2;
            M3 |= other.M3;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int NextIndex(int prevIndex)
        {
            int next = prevIndex + 1;
            if ((uint)next >= MaxNpcs)
            {
                return MaxNpcs;
            }

            int word = next >> 6;
            ulong w;
            if (word == 0)
            {
                w = M0 & (~0UL << (next & 63));
                if (w != 0UL) return (int)ulong.TrailingZeroCount(w);
                word = 1;
                next = 64;
            }
            if (word == 1)
            {
                w = M1 & (~0UL << (next & 63));
                if (w != 0UL) return 64 + (int)ulong.TrailingZeroCount(w);
                word = 2;
                next = 128;
            }
            if (word == 2)
            {
                w = M2 & (~0UL << (next & 63));
                if (w != 0UL) return 128 + (int)ulong.TrailingZeroCount(w);
                word = 3;
                next = 192;
            }

            w = M3 & (~0UL << (next & 63));
            if (w != 0UL)
            {
                int idx = 192 + (int)ulong.TrailingZeroCount(w);
                return idx < MaxNpcs ? idx : MaxNpcs;
            }

            return MaxNpcs;
        }
    }

    // ---- #6 Spatial Grid state ----
    private static readonly uint[] BucketStamp = new uint[GridBuckets];
    private static readonly NpcMask200[] Buckets = new NpcMask200[GridBuckets];
    private static uint _gridGen;
    private static uint _builtTick;
    private static bool _gridDirty = true;
    private static NpcMask200 _allActiveNpcMask;
    private static NpcMask200 _largeNpcMask;
    private static NpcMask200 _spawnedMidTickMask;
    private static int _spawnedMidTickVersion;
    private static bool[]? _standardAabbProjTypes;
    private static bool _externalCollidingHooks;

    // ---- #7 Recipe inverted-index state ----
    private static Action<bool>? _setDelayedFindRecipes;
    private static Func<Dictionary<int, int>?>? _getOwnedItems;
    private static Action? _clearAvailableRecipes;
    private static Action? _collectGuideRecipes;
    private static Action<Player>? _collectItemsToCraftWithFrom;
    private static Func<Player, Recipe, bool>? _playerMeetsTileRequirements;
    private static Func<Player, Recipe, bool>? _playerMeetsEnvironmentConditions;
    private static Func<Recipe, bool>? _collectedEnoughItemsNew;
    private static Action<int>? _addToAvailableRecipes;
    private static Action<int>? _tryRefocusingRecipe;
    private static Action<float>? _visuallyRepositionRecipes;
    private static Func<Recipe, int[], int>? _extractQuickLookupPairs;

    private static Recipe[]? _indexedRecipesRef;
    private static int _indexedNumRecipes = -1;
    private static bool _recipeIndexDirty = true;
    private static Dictionary<int, long>? _keyToBucketSpan;
    private static int[] _bucketRecipeIds = Array.Empty<int>();
    private static int[] _alwaysCheckRecipes = Array.Empty<int>();
    private static int[] _candidateBuffer = new int[512];
    private static int[] _extractScratch = new int[64];

    private sealed class ResetDisposable : IDisposable
    {
        public void Dispose() => ResetAll();
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        ResetAll();
        var order = new DetourConfig("app.com.tmlpocket.perf.spatialrecipe", priority: 894);

        bool spatialOk = TryInstallSpatialGrid(created, order);
        bool recipeOk = TryInstallRecipeIndex(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new ResetDisposable());
            Console.WriteLine(
                $"[MobilePerfWave7] Active: npcSpatialGrid={(spatialOk ? "on" : "off")}, " +
                $"recipeIndexCache={(recipeOk ? "on" : "off")}.");
        }

        return created;
    }

    internal static void OnWorldUnload()
    {
        _gridDirty = true;
        _spawnedMidTickMask = default;
        _spawnedMidTickVersion = 0;
        _recipeIndexDirty = true;
    }

    private static void ResetAll()
    {
        _gridDirty = true;
        _builtTick = 0;
        _allActiveNpcMask = default;
        _largeNpcMask = default;
        _spawnedMidTickMask = default;
        _spawnedMidTickVersion = 0;
        _standardAabbProjTypes = null;
        _externalCollidingHooks = false;

        _indexedRecipesRef = null;
        _indexedNumRecipes = -1;
        _recipeIndexDirty = true;
        _keyToBucketSpan = null;
        _bucketRecipeIds = Array.Empty<int>();
        _alwaysCheckRecipes = Array.Empty<int>();
    }

    // =========================================================================
    // #6: Zero-Alloc 16x16-Tile Flat Spatial Grid for Projectile.Damage()
    // =========================================================================

    private static bool TryInstallSpatialGrid(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? damageMethod = typeof(Projectile).GetMethod(
                nameof(Projectile.Damage), AnyFlags, null, Type.EmptyTypes, null);
            if (damageMethod is null)
            {
                return false;
            }

            MethodInfo? collidingMethod = typeof(Projectile).GetMethod(
                nameof(Projectile.Colliding),
                AnyFlags,
                null,
                new[] { typeof(Rectangle), typeof(Rectangle) },
                null);
            _externalCollidingHooks = collidingMethod is not null &&
                (IlConflictGuard.Inspect(collidingMethod).HasExternalILHooks ||
                 IlConflictGuard.Inspect(collidingMethod).HasExternalDetours);

            _standardAabbProjTypes = BuildStandardAabbProjectileTable();

            // End-of-chain surgical IL edit mutates only the NPC loop init/step instructions in place,
            // preserving all branch targets from both vanilla and mod IL hooks (Calamity/Luminance/Infernum).
            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "Wave7.ProjectileDamageNpcSpatialGrid",
                damageMethod,
                TryApplyProjectileDamageSpatialGridIL,
                skipIfExternalILHook: false,
                config: null);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);

            MethodInfo? newNpc = typeof(NPC).GetMethod(
                nameof(NPC.NewNPC),
                AnyFlags,
                null,
                new[]
                {
                    typeof(IEntitySource),
                    typeof(int), typeof(int), typeof(int), typeof(int),
                    typeof(float), typeof(float), typeof(float), typeof(float),
                    typeof(int),
                },
                null);
            if (newNpc is not null)
            {
                created.Add(new Hook(newNpc, (NewNpcHook)OnNewNpc, order));
            }

            MethodInfo? strikeNpc = typeof(NPC).GetMethod(
                nameof(NPC.StrikeNPC),
                AnyFlags,
                null,
                new[] { typeof(NPC.HitInfo), typeof(bool), typeof(bool) },
                null);
            if (strikeNpc is not null)
            {
                created.Add(new Hook(strikeNpc, (StrikeNpcHook)OnStrikeNpc, order));
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWave7] npcSpatialGrid skipped: {ex.Message}");
            return false;
        }
    }

    private static bool[] BuildStandardAabbProjectileTable()
    {
        int count = Math.Max(ProjectileLoader.ProjectileCount, (int)ProjectileID.Count);
        var standard = new bool[count];
        Array.Fill(standard, true);

        for (int i = 0; i < VanillaCustomCollidingTypes.Length; i++)
        {
            int t = VanillaCustomCollidingTypes[i];
            if ((uint)t < (uint)standard.Length)
            {
                standard[t] = false;
            }
        }

        // Mark modded projectiles that override ModProjectile.Colliding.
        MethodInfo? baseColliding = typeof(ModProjectile).GetMethod(
            nameof(ModProjectile.Colliding),
            AnyFlags,
            null,
            new[] { typeof(Rectangle), typeof(Rectangle) },
            null);
        for (int t = ProjectileID.Count; t < count; t++)
        {
            ModProjectile? mp = ProjectileLoader.GetProjectile(t);
            if (mp is null)
            {
                continue;
            }

            MethodInfo? impl = mp.GetType().GetMethod(
                nameof(ModProjectile.Colliding),
                AnyFlags,
                null,
                new[] { typeof(Rectangle), typeof(Rectangle) },
                null);
            if (impl is not null && baseColliding is not null && impl.DeclaringType != baseColliding.DeclaringType)
            {
                standard[t] = false;
            }
        }

        // Mark projectile types targeted by any GlobalProjectile.Colliding hook.
        FieldInfo? hookField = typeof(ProjectileLoader).GetField("HookColliding", AnyFlags);
        if (hookField?.GetValue(null) is GlobalHookList<GlobalProjectile> hookList)
        {
            FieldInfo? globalsField = typeof(GlobalHookList<GlobalProjectile>).GetField("hookGlobals", AnyFlags);
            FieldInfo? byTypeField = typeof(GlobalHookList<GlobalProjectile>).GetField("hookGlobalsByType", AnyFlags);
            if (globalsField?.GetValue(hookList) is GlobalProjectile[] hookGlobals && hookGlobals.Length > 0)
            {
                if (byTypeField?.GetValue(hookList) is GlobalProjectile[][] byType)
                {
                    int limit = Math.Min(byType.Length, standard.Length);
                    for (int t = 0; t < limit; t++)
                    {
                        GlobalProjectile[]? list = byType[t];
                        if (list is not null && list.Length > 0)
                        {
                            standard[t] = false;
                        }
                    }
                }
                else
                {
                    // Conservative fallback if internal layout differs.
                    Array.Fill(standard, false);
                }
            }
        }

        return standard;
    }

    private static bool TryApplyProjectileDamageSpatialGridIL(ILContext il)
    {
        var instrs = il.Instrs;
        if (instrs.Count < 40)
        {
            return false;
        }

        FieldInfo? mainNpcField = typeof(Main).GetField(nameof(Main.npc), AnyFlags);
        FieldInfo? entityActiveField = typeof(Entity).GetField(nameof(Entity.active), AnyFlags);
        MethodInfo? collidingMethod = typeof(Projectile).GetMethod(
            nameof(Projectile.Colliding),
            AnyFlags,
            null,
            new[] { typeof(Rectangle), typeof(Rectangle) },
            null);
        MethodInfo? beginQueryMethod = typeof(SpatialGridAndRecipePatch).GetMethod(
            nameof(BeginNpcDamageQuery), AnyFlags);
        MethodInfo? nextIndexMethod = typeof(SpatialGridAndRecipePatch).GetMethod(
            nameof(NextNpcDamageIndex), AnyFlags);
        if (mainNpcField is null || entityActiveField is null || collidingMethod is null ||
            beginQueryMethod is null || nextIndexMethod is null)
        {
            return false;
        }

        // Locate the NPC Damage loop:
        //   init0: ldc.i4.0
        //   init1: stloc V_i
        //   init2: br condLabel
        //   body0: ldsfld Main.npc
        //   body1: ldloc V_i
        //   body2: ldelem.ref
        //   body3: ldfld Entity.active
        int initIdx = -1;
        VariableDefinition? loopVar = null;
        Instruction? condInstr = null;

        for (int i = 0; i + 6 < instrs.Count; i++)
        {
            if (instrs[i].OpCode != OpCodes.Ldc_I4_0)
            {
                continue;
            }
            if (!TryGetStlocVar(instrs[i + 1], il, out VariableDefinition? candidateVar) || candidateVar is null)
            {
                continue;
            }
            if ((instrs[i + 2].OpCode != OpCodes.Br && instrs[i + 2].OpCode != OpCodes.Br_S) ||
                instrs[i + 2].Operand is not Instruction target)
            {
                continue;
            }
            if (instrs[i + 3].OpCode != OpCodes.Ldsfld || !MatchesField(instrs[i + 3].Operand, mainNpcField))
            {
                continue;
            }
            if (!TryGetLdlocVar(instrs[i + 4], il, out VariableDefinition? bodyVar) || bodyVar != candidateVar)
            {
                continue;
            }
            if (instrs[i + 5].OpCode != OpCodes.Ldelem_Ref)
            {
                continue;
            }
            if (instrs[i + 6].OpCode != OpCodes.Ldfld || !MatchesField(instrs[i + 6].Operand, entityActiveField))
            {
                continue;
            }

            initIdx = i;
            loopVar = candidateVar;
            condInstr = target;
            break;
        }

        if (initIdx < 0 || loopVar is null || condInstr is null)
        {
            return false;
        }

        int condIdx = instrs.IndexOf(condInstr);
        if (condIdx < initIdx + 10 || condIdx + 5 >= instrs.Count)
        {
            return false;
        }

        // Verify loop step directly precedes condInstr:
        //   step0: ldloc V_i
        //   step1: ldc.i4.1
        //   step2: add
        //   step3: stloc V_i
        //   cond0: ldloc V_i
        //   cond1: ldc.i4 200
        //   cond2: clt
        int stepIdx = condIdx - 4;
        if (!TryGetLdlocVar(instrs[stepIdx], il, out VariableDefinition? stepReadVar) || stepReadVar != loopVar ||
            instrs[stepIdx + 1].OpCode != OpCodes.Ldc_I4_1 ||
            instrs[stepIdx + 2].OpCode != OpCodes.Add ||
            !TryGetStlocVar(instrs[stepIdx + 3], il, out VariableDefinition? stepWriteVar) || stepWriteVar != loopVar)
        {
            return false;
        }

        if (!TryGetLdlocVar(instrs[condIdx], il, out VariableDefinition? condVar) || condVar != loopVar ||
            !IsConstInt(instrs[condIdx + 1], MaxNpcs) ||
            instrs[condIdx + 2].OpCode != OpCodes.Clt)
        {
            return false;
        }

        // Locate myRect local by finding `ldarg.0; ldloc V_myRect; ...; call Projectile::Colliding` inside the loop.
        VariableDefinition? myRectVar = null;
        for (int i = initIdx + 7; i < stepIdx; i++)
        {
            if (instrs[i].OpCode != OpCodes.Call && instrs[i].OpCode != OpCodes.Callvirt)
            {
                continue;
            }
            if (!MatchesMethod(instrs[i].Operand, collidingMethod))
            {
                continue;
            }

            // Walk backward up to 8 instructions for `ldarg.0; ldloc <Rectangle>`.
            for (int k = Math.Max(initIdx + 7, i - 8); k + 1 < i; k++)
            {
                if (instrs[k].OpCode == OpCodes.Ldarg_0 &&
                    TryGetLdlocVar(instrs[k + 1], il, out VariableDefinition? rectCand) &&
                    rectCand is not null &&
                    rectCand.VariableType.FullName == typeof(Rectangle).FullName)
                {
                    myRectVar = rectCand;
                    break;
                }
            }

            if (myRectVar is not null)
            {
                break;
            }
        }

        if (myRectVar is null)
        {
            return false;
        }

        var maskVar = new VariableDefinition(il.Import(typeof(NpcMask200)));
        il.Body.Variables.Add(maskVar);

        var beginRef = il.Import(beginQueryMethod);
        var nextRef = il.Import(nextIndexMethod);

        // Mutate step0..step2 IN PLACE so every continue branch targeting step0 remains 100% valid.
        instrs[stepIdx].OpCode = OpCodes.Ldloca;
        instrs[stepIdx].Operand = maskVar;
        instrs[stepIdx + 1].OpCode = OpCodes.Ldloc;
        instrs[stepIdx + 1].Operand = loopVar;
        instrs[stepIdx + 2].OpCode = OpCodes.Call;
        instrs[stepIdx + 2].Operand = nextRef;

        // Mutate init0 IN PLACE and insert 3 instructions before init1 (`stloc V_i`).
        instrs[initIdx].OpCode = OpCodes.Ldarg_0;
        instrs[initIdx].Operand = null;
        instrs.Insert(initIdx + 1, Instruction.Create(OpCodes.Ldloc, myRectVar));
        instrs.Insert(initIdx + 2, Instruction.Create(OpCodes.Ldloca, maskVar));
        instrs.Insert(initIdx + 3, Instruction.Create(OpCodes.Call, beginRef));

        return true;
    }

    private static int OnNewNpc(
        NewNpcOrig orig,
        IEntitySource source,
        int x,
        int y,
        int type,
        int start,
        float ai0,
        float ai1,
        float ai2,
        float ai3,
        int target)
    {
        int idx = orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);
        if ((uint)idx < MaxNpcs)
        {
            _gridDirty = true;
            _spawnedMidTickMask.Set(idx);
            _spawnedMidTickVersion++;
        }
        return idx;
    }

    private static int OnStrikeNpc(StrikeNpcOrig orig, NPC self, NPC.HitInfo hit, bool fromNet, bool noPlayerInteraction)
    {
        int result = orig(self, hit, fromNet, noPlayerInteraction);
        // OnHitByProjectile can teleport or transform the struck NPC; rebuild grid cleanly on next query.
        _gridDirty = true;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashCell(int cx, int cy) => ((cx * 73856093) ^ (cy * 19349663)) & GridBucketMask;

    private static void RebuildNpcGrid()
    {
        uint gen = _gridGen + 1u;
        if (gen == 0u)
        {
            Array.Clear(BucketStamp, 0, BucketStamp.Length);
            gen = 1u;
        }
        _gridGen = gen;

        NpcMask200 allActive = default;
        NpcMask200 largeMask = default;

        NPC[]? npcs = Main.npc;
        if (npcs is not null)
        {
            int limit = Math.Min(MaxNpcs, npcs.Length);
            for (int i = 0; i < limit; i++)
            {
                NPC? npc = npcs[i];
                if (npc is null || !npc.active)
                {
                    continue;
                }

                allActive.Set(i);

                float x = npc.position.X + npc.netOffset.X;
                float y = npc.position.Y + npc.netOffset.Y;
                int w = npc.width > 0 ? npc.width : 0;
                int h = npc.height > 0 ? npc.height : 0;

                int minCx = (int)MathF.Floor(x - NpcCellPadPx) >> CellShift;
                int maxCx = (int)MathF.Floor(x + w + NpcCellPadPx) >> CellShift;
                int minCy = (int)MathF.Floor(y - NpcCellPadPx) >> CellShift;
                int maxCy = (int)MathF.Floor(y + h + NpcCellPadPx) >> CellShift;

                long span = (long)(maxCx - minCx + 1) * (long)(maxCy - minCy + 1);
                if (span <= 0 || span > MaxGridCellsPerEntity)
                {
                    largeMask.Set(i);
                    continue;
                }

                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    for (int cy = minCy; cy <= maxCy; cy++)
                    {
                        int b = HashCell(cx, cy);
                        if (BucketStamp[b] != gen)
                        {
                            BucketStamp[b] = gen;
                            Buckets[b] = default;
                        }
                        Buckets[b].Set(i);
                    }
                }
            }
        }

        _allActiveNpcMask = allActive;
        _largeNpcMask = largeMask;
        _spawnedMidTickMask = default;
        _spawnedMidTickVersion = 0;
        _builtTick = Main.GameUpdateCount;
        _gridDirty = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanUseSpatialBox(Projectile proj)
    {
        if (_externalCollidingHooks)
        {
            return false;
        }

        int aiStyle = proj.aiStyle;
        if (aiStyle == 15 || aiStyle == 19 || aiStyle == 137 || aiStyle == 190)
        {
            return false;
        }

        int type = proj.type;
        bool[]? std = _standardAabbProjTypes;
        if (std is null || (uint)type >= (uint)std.Length || !std[type])
        {
            return false;
        }

        bool[] whips = ProjectileID.Sets.IsAWhip;
        if ((uint)type < (uint)whips.Length && whips[type])
        {
            return false;
        }

        return true;
    }

    internal static int BeginNpcDamageQuery(Projectile proj, Rectangle myRect, out NpcMask200 mask)
    {
        if (_gridDirty || _builtTick != Main.GameUpdateCount)
        {
            RebuildNpcGrid();
        }

        if (!CanUseSpatialBox(proj))
        {
            mask = _allActiveNpcMask;
            mask.SpawnVersion = _spawnedMidTickVersion;
            return mask.NextIndex(-1);
        }

        int minCx = myRect.X >> CellShift;
        int maxCx = (myRect.X + (myRect.Width > 0 ? myRect.Width : 0)) >> CellShift;
        int minCy = myRect.Y >> CellShift;
        int maxCy = (myRect.Y + (myRect.Height > 0 ? myRect.Height : 0)) >> CellShift;

        long span = (long)(maxCx - minCx + 1) * (long)(maxCy - minCy + 1);
        if (span <= 0 || span > MaxGridCellsPerEntity)
        {
            mask = _allActiveNpcMask;
        }
        else
        {
            mask = _largeNpcMask;
            uint gen = _gridGen;
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                for (int cy = minCy; cy <= maxCy; cy++)
                {
                    int b = HashCell(cx, cy);
                    if (BucketStamp[b] == gen)
                    {
                        mask.OrWith(in Buckets[b]);
                    }
                }
            }
        }

        mask.SpawnVersion = _spawnedMidTickVersion;
        return mask.NextIndex(-1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextNpcDamageIndex(ref NpcMask200 mask, int prevIndex)
    {
        int curVer = _spawnedMidTickVersion;
        if (mask.SpawnVersion != curVer)
        {
            mask.OrWith(in _spawnedMidTickMask);
            mask.SpawnVersion = curVer;
        }

        return mask.NextIndex(prevIndex);
    }

    // =========================================================================
    // #7: Recipe.FindRecipes() Rarest-Ingredient Inverted-Index Cache
    // =========================================================================

    private static bool TryInstallRecipeIndex(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type recType = typeof(Recipe);
            MethodInfo? findRecipes = recType.GetMethod(
                nameof(Recipe.FindRecipes), AnyFlags, null, new[] { typeof(bool) }, null);
            MethodInfo? fastFind = typeof(SpatialGridAndRecipePatch).GetMethod(
                nameof(TryFastFindRecipes), AnyFlags, null, new[] { typeof(bool) }, null);
            if (findRecipes is null || fastFind is null)
            {
                return false;
            }

            if (!BindRecipeAccessors(recType))
            {
                return false;
            }

            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "Wave7.RecipeFindRecipesInvertedIndex",
                findRecipes,
                fastFind,
                config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);

            MethodInfo? setupRecipes = recType.GetMethod(
                nameof(Recipe.SetupRecipes), AnyFlags, null, Type.EmptyTypes, null);
            if (setupRecipes is not null)
            {
                created.Add(new Hook(setupRecipes, (VoidHook)OnSetupRecipes, order));
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWave7] recipeIndexCache skipped: {ex.Message}");
            return false;
        }
    }

    private static bool BindRecipeAccessors(Type recType)
    {
        FieldInfo? delayedField = recType.GetField("_hasDelayedFindRecipes", AnyFlags);
        FieldInfo? ownedField = recType.GetField("_ownedItems", AnyFlags);
        FieldInfo? quickField = recType.GetField("requiredItemQuickLookup", AnyFlags);

        MethodInfo? clearAvail = recType.GetMethod("ClearAvailableRecipes", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? guideRec = recType.GetMethod("CollectGuideRecipes", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? collectItems = recType.GetMethod("CollectItemsToCraftWithFrom", AnyFlags, null, new[] { typeof(Player) }, null);
        MethodInfo? meetsTiles = recType.GetMethod("PlayerMeetsTileRequirements", AnyFlags, null, new[] { typeof(Player), recType }, null);
        MethodInfo? meetsEnv = recType.GetMethod("PlayerMeetsEnvironmentConditions", AnyFlags, null, new[] { typeof(Player), recType }, null);
        MethodInfo? enoughNew = recType.GetMethod("CollectedEnoughItemsToCraftRecipeNew", AnyFlags, null, new[] { recType }, null);
        MethodInfo? addAvail = recType.GetMethod("AddToAvailableRecipes", AnyFlags, null, new[] { typeof(int) }, null);
        MethodInfo? refocus = recType.GetMethod("TryRefocusingRecipe", AnyFlags, null, new[] { typeof(int) }, null);
        MethodInfo? repos = recType.GetMethod("VisuallyRepositionRecipes", AnyFlags, null, new[] { typeof(float) }, null);

        if (delayedField is null || ownedField is null || quickField is null ||
            clearAvail is null || guideRec is null || collectItems is null ||
            meetsTiles is null || meetsEnv is null || enoughNew is null ||
            addAvail is null || refocus is null || repos is null)
        {
            return false;
        }

        Func<Recipe, int[], int>? extractor = BuildQuickLookupExtractor(recType, quickField);
        if (extractor is null)
        {
            return false;
        }

        // Compile fast static field accessors for _hasDelayedFindRecipes and _ownedItems.
        var setDelayDm = new DynamicMethod("Wave7_SetDelayedFindRecipes", typeof(void), new[] { typeof(bool) }, recType, true);
        ILGenerator il1 = setDelayDm.GetILGenerator();
        il1.Emit(EmitOpCodes.Ldarg_0);
        il1.Emit(EmitOpCodes.Stsfld, delayedField);
        il1.Emit(EmitOpCodes.Ret);

        var getOwnedDm = new DynamicMethod("Wave7_GetOwnedItems", typeof(Dictionary<int, int>), Type.EmptyTypes, recType, true);
        ILGenerator il2 = getOwnedDm.GetILGenerator();
        il2.Emit(EmitOpCodes.Ldsfld, ownedField);
        il2.Emit(EmitOpCodes.Ret);

        _setDelayedFindRecipes = (Action<bool>)setDelayDm.CreateDelegate(typeof(Action<bool>));
        _getOwnedItems = (Func<Dictionary<int, int>?>)getOwnedDm.CreateDelegate(typeof(Func<Dictionary<int, int>?>));
        _clearAvailableRecipes = (Action)Delegate.CreateDelegate(typeof(Action), clearAvail);
        _collectGuideRecipes = (Action)Delegate.CreateDelegate(typeof(Action), guideRec);
        _collectItemsToCraftWithFrom = (Action<Player>)Delegate.CreateDelegate(typeof(Action<Player>), collectItems);
        _playerMeetsTileRequirements = (Func<Player, Recipe, bool>)Delegate.CreateDelegate(typeof(Func<Player, Recipe, bool>), meetsTiles);
        _playerMeetsEnvironmentConditions = (Func<Player, Recipe, bool>)Delegate.CreateDelegate(typeof(Func<Player, Recipe, bool>), meetsEnv);
        _collectedEnoughItemsNew = (Func<Recipe, bool>)Delegate.CreateDelegate(typeof(Func<Recipe, bool>), enoughNew);
        _addToAvailableRecipes = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), addAvail);
        _tryRefocusingRecipe = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), refocus);
        _visuallyRepositionRecipes = (Action<float>)Delegate.CreateDelegate(typeof(Action<float>), repos);
        _extractQuickLookupPairs = extractor;

        return true;
    }

    private static Func<Recipe, int[], int>? BuildQuickLookupExtractor(Type recType, FieldInfo quickField)
    {
        Type? elemType = quickField.FieldType.GetElementType();
        if (elemType is null || !elemType.IsValueType)
        {
            return null;
        }

        FieldInfo? keyField = elemType.GetField("itemIdOrRecipeGroup", AnyFlags);
        FieldInfo? stackField = elemType.GetField("stack", AnyFlags);
        FieldInfo? reqListField = recType.GetField("requiredItem", AnyFlags);
        MethodInfo? countGetter = reqListField?.FieldType.GetProperty("Count")?.GetGetMethod();
        if (keyField is null || stackField is null || reqListField is null || countGetter is null)
        {
            return null;
        }

        // Emits: int Extract(Recipe r, int[] outPairs) -> writes (key, stack) pairs, returns entry count (-1 if truncated/null).
        var dm = new DynamicMethod(
            "Wave7_ExtractRecipeQuickLookup",
            typeof(int),
            new[] { recType, typeof(int[]) },
            recType,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();

        LocalBuilder arrLocal = il.DeclareLocal(quickField.FieldType);
        LocalBuilder limitLocal = il.DeclareLocal(typeof(int));
        LocalBuilder idxLocal = il.DeclareLocal(typeof(int));
        LocalBuilder keyLocal = il.DeclareLocal(typeof(int));
        LocalBuilder entryAddrLocal = il.DeclareLocal(elemType.MakeByRefType());

        Label retNegOne = il.DefineLabel();
        Label retZero = il.DefineLabel();
        Label loopCond = il.DefineLabel();
        Label loopBody = il.DefineLabel();
        Label loopDone = il.DefineLabel();

        // arr = r.requiredItemQuickLookup; if (arr == null) return -1;
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldfld, quickField);
        il.Emit(EmitOpCodes.Stloc, arrLocal);
        il.Emit(EmitOpCodes.Ldloc, arrLocal);
        il.Emit(EmitOpCodes.Brfalse, retNegOne);

        // reqCount = r.requiredItem?.Count
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldfld, reqListField);
        il.Emit(EmitOpCodes.Dup);
        il.Emit(EmitOpCodes.Brfalse, retZero);
        il.Emit(EmitOpCodes.Callvirt, countGetter);
        il.Emit(EmitOpCodes.Stloc, limitLocal);

        // if (limit > arr.Length || limit * 2 > outPairs.Length) return -1;
        il.Emit(EmitOpCodes.Ldloc, limitLocal);
        il.Emit(EmitOpCodes.Ldloc, arrLocal);
        il.Emit(EmitOpCodes.Ldlen);
        il.Emit(EmitOpCodes.Conv_I4);
        il.Emit(EmitOpCodes.Bgt, retNegOne);

        il.Emit(EmitOpCodes.Ldloc, limitLocal);
        il.Emit(EmitOpCodes.Ldc_I4_2);
        il.Emit(EmitOpCodes.Mul);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldlen);
        il.Emit(EmitOpCodes.Conv_I4);
        il.Emit(EmitOpCodes.Bgt, retNegOne);

        // idx = 0; goto loopCond;
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Stloc, idxLocal);
        il.Emit(EmitOpCodes.Br, loopCond);

        il.MarkLabel(loopBody);
        il.Emit(EmitOpCodes.Ldloc, arrLocal);
        il.Emit(EmitOpCodes.Ldloc, idxLocal);
        il.Emit(EmitOpCodes.Ldelema, elemType);
        il.Emit(EmitOpCodes.Stloc, entryAddrLocal);

        il.Emit(EmitOpCodes.Ldloc, entryAddrLocal);
        il.Emit(EmitOpCodes.Ldfld, keyField);
        il.Emit(EmitOpCodes.Stloc, keyLocal);
        il.Emit(EmitOpCodes.Ldloc, keyLocal);
        il.Emit(EmitOpCodes.Brfalse, loopDone);

        // outPairs[idx * 2] = key;
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldloc, idxLocal);
        il.Emit(EmitOpCodes.Ldc_I4_2);
        il.Emit(EmitOpCodes.Mul);
        il.Emit(EmitOpCodes.Ldloc, keyLocal);
        il.Emit(EmitOpCodes.Stelem_I4);

        // outPairs[idx * 2 + 1] = stack;
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldloc, idxLocal);
        il.Emit(EmitOpCodes.Ldc_I4_2);
        il.Emit(EmitOpCodes.Mul);
        il.Emit(EmitOpCodes.Ldc_I4_1);
        il.Emit(EmitOpCodes.Add);
        il.Emit(EmitOpCodes.Ldloc, entryAddrLocal);
        il.Emit(EmitOpCodes.Ldfld, stackField);
        il.Emit(EmitOpCodes.Stelem_I4);

        il.Emit(EmitOpCodes.Ldloc, idxLocal);
        il.Emit(EmitOpCodes.Ldc_I4_1);
        il.Emit(EmitOpCodes.Add);
        il.Emit(EmitOpCodes.Stloc, idxLocal);

        il.MarkLabel(loopCond);
        il.Emit(EmitOpCodes.Ldloc, idxLocal);
        il.Emit(EmitOpCodes.Ldloc, limitLocal);
        il.Emit(EmitOpCodes.Blt, loopBody);

        il.MarkLabel(loopDone);
        il.Emit(EmitOpCodes.Ldloc, idxLocal);
        il.Emit(EmitOpCodes.Ret);

        il.MarkLabel(retZero);
        il.Emit(EmitOpCodes.Pop);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ret);

        il.MarkLabel(retNegOne);
        il.Emit(EmitOpCodes.Ldc_I4_M1);
        il.Emit(EmitOpCodes.Ret);

        return (Func<Recipe, int[], int>)dm.CreateDelegate(typeof(Func<Recipe, int[], int>));
    }

    private static void OnSetupRecipes(VoidOrig orig)
    {
        orig();
        _recipeIndexDirty = true;
    }

    private static void EnsureRecipeIndex(Recipe[] recipes)
    {
        int numRecipes = Recipe.numRecipes;
        if (!_recipeIndexDirty &&
            _keyToBucketSpan is not null &&
            ReferenceEquals(_indexedRecipesRef, recipes) &&
            _indexedNumRecipes == numRecipes)
        {
            return;
        }

        Func<Recipe, int[], int> extract = _extractQuickLookupPairs!;
        int maxScan = Math.Min(recipes.Length, Recipe.maxRecipes);

        // Determine actual active recipe prefix (vanilla FindRecipes breaks at first createItem.type == 0).
        int activeCount = 0;
        for (int i = 0; i < maxScan; i++)
        {
            Recipe? r = recipes[i];
            if (r is null || r.createItem is null || r.createItem.type == 0)
            {
                break;
            }
            activeCount = i + 1;
        }

        // Pass 1: compute document frequency of each ingredient/group key across active recipes.
        var freq = new Dictionary<int, int>(Math.Max(64, activeCount / 4));
        int[] scratch = _extractScratch;
        for (int i = 0; i < activeCount; i++)
        {
            Recipe r = recipes[i];
            int needLen = (r.requiredItem?.Count ?? 0) * 2;
            if (needLen > scratch.Length)
            {
                scratch = new int[Math.Max(needLen, scratch.Length * 2)];
                _extractScratch = scratch;
            }

            int n = extract(r, scratch);
            if (n <= 0)
            {
                continue;
            }

            for (int k = 0; k < n; k++)
            {
                int key = scratch[k * 2];
                freq.TryGetValue(key, out int c);
                freq[key] = c + 1;
            }
        }

        // Pass 2: assign every recipe to its single rarest ingredient key (or alwaysCheck if 0-ingredient / stack<=0).
        var chosenKey = new int[activeCount];
        var bucketCounts = new Dictionary<int, int>(freq.Count);
        var alwaysCheck = new List<int>(16);
        int indexedTotal = 0;

        for (int i = 0; i < activeCount; i++)
        {
            Recipe r = recipes[i];
            int n = extract(r, scratch);
            if (n <= 0)
            {
                alwaysCheck.Add(i);
                continue;
            }

            int bestKey = 0;
            int bestFreq = int.MaxValue;
            bool hasNonPositiveStack = false;
            for (int k = 0; k < n; k++)
            {
                int key = scratch[k * 2];
                int stack = scratch[k * 2 + 1];
                if (stack <= 0)
                {
                    hasNonPositiveStack = true;
                    break;
                }

                int f = freq.TryGetValue(key, out int val) ? val : int.MaxValue;
                if (f < bestFreq)
                {
                    bestFreq = f;
                    bestKey = key;
                }
            }

            if (hasNonPositiveStack || bestKey == 0)
            {
                alwaysCheck.Add(i);
                continue;
            }

            chosenKey[i] = bestKey;
            bucketCounts.TryGetValue(bestKey, out int bc);
            bucketCounts[bestKey] = bc + 1;
            indexedTotal++;
        }

        // Pack into flat CSR array + (offset << 32 | count) dictionary.
        var keyToSpan = new Dictionary<int, long>(bucketCounts.Count);
        var writeCursor = new Dictionary<int, int>(bucketCounts.Count);
        int offset = 0;
        foreach (KeyValuePair<int, int> kv in bucketCounts)
        {
            keyToSpan[kv.Key] = ((long)offset << 32) | (uint)kv.Value;
            writeCursor[kv.Key] = offset;
            offset += kv.Value;
        }

        var bucketRecipeIds = new int[indexedTotal];
        for (int i = 0; i < activeCount; i++)
        {
            int key = chosenKey[i];
            if (key == 0)
            {
                continue;
            }

            int pos = writeCursor[key];
            bucketRecipeIds[pos] = i;
            writeCursor[key] = pos + 1;
        }

        _keyToBucketSpan = keyToSpan;
        _bucketRecipeIds = bucketRecipeIds;
        _alwaysCheckRecipes = alwaysCheck.Count > 0 ? alwaysCheck.ToArray() : Array.Empty<int>();
        _indexedRecipesRef = recipes;
        _indexedNumRecipes = numRecipes;
        _recipeIndexDirty = false;
    }

    private static bool TryFastFindRecipes(bool canDelayCheck)
    {
        if (canDelayCheck)
        {
            _setDelayedFindRecipes!(true);
            return true;
        }

        Recipe[]? recipes = Main.recipe;
        if (recipes is null || Main.availableRecipe is null || Main.availableRecipeY is null)
        {
            return false;
        }

        int focusIdx = Main.focusRecipe;
        if ((uint)focusIdx >= (uint)Main.availableRecipe.Length || (uint)focusIdx >= (uint)Main.availableRecipeY.Length)
        {
            return false;
        }

        int prevRecipe = Main.availableRecipe[focusIdx];
        float prevY = Main.availableRecipeY[focusIdx];

        _clearAvailableRecipes!();

        if (Main.guideItem is not null && !Main.guideItem.IsAir && Main.guideItem.Name != "")
        {
            _collectGuideRecipes!();
            _tryRefocusingRecipe!(prevRecipe);
            _visuallyRepositionRecipes!(prevY);
            return true;
        }

        Player player = Main.LocalPlayer;
        _collectItemsToCraftWithFrom!(player);

        Dictionary<int, int>? ownedItems = _getOwnedItems!();
        if (ownedItems is null)
        {
            return false;
        }

        EnsureRecipeIndex(recipes);
        Dictionary<int, long>? keyToSpan = _keyToBucketSpan;
        if (keyToSpan is null)
        {
            return false;
        }

        int candCount = 0;
        int[] cands = _candidateBuffer;

        int[] always = _alwaysCheckRecipes;
        if (always.Length > 0)
        {
            if (candCount + always.Length > cands.Length)
            {
                cands = GrowCandidateBuffer(candCount + always.Length);
            }
            Array.Copy(always, 0, cands, candCount, always.Length);
            candCount += always.Length;
        }

        int[] bucketIds = _bucketRecipeIds;
        foreach (KeyValuePair<int, int> kv in ownedItems)
        {
            if (kv.Value <= 0)
            {
                continue;
            }

            if (!keyToSpan.TryGetValue(kv.Key, out long packed))
            {
                continue;
            }

            int off = (int)(packed >> 32);
            int len = (int)(uint)packed;
            if (candCount + len > cands.Length)
            {
                cands = GrowCandidateBuffer(candCount + len);
            }

            Array.Copy(bucketIds, off, cands, candCount, len);
            candCount += len;
        }

        // Preserve 100% vanilla ascending recipe index ordering in Main.availableRecipe.
        if (candCount > 1)
        {
            Array.Sort(cands, 0, candCount);
        }

        Func<Player, Recipe, bool> meetsTiles = _playerMeetsTileRequirements!;
        Func<Player, Recipe, bool> meetsEnv = _playerMeetsEnvironmentConditions!;
        Func<Recipe, bool> enoughItems = _collectedEnoughItemsNew!;
        Action<int> addAvailable = _addToAvailableRecipes!;

        for (int k = 0; k < candCount; k++)
        {
            int idx = cands[k];
            Recipe recipe = recipes[idx];
            if (recipe is null || recipe.createItem.type == 0)
            {
                continue;
            }
            if (recipe.Disabled)
            {
                continue;
            }

            if (meetsTiles(player, recipe) &&
                meetsEnv(player, recipe) &&
                enoughItems(recipe) &&
                RecipeLoader.RecipeAvailable(recipe))
            {
                addAvailable(idx);
            }
        }

        _tryRefocusingRecipe!(prevRecipe);
        _visuallyRepositionRecipes!(prevY);
        return true;
    }

    private static int[] GrowCandidateBuffer(int required)
    {
        int nextSize = Math.Max(required, _candidateBuffer.Length * 2);
        var grown = new int[nextSize];
        Array.Copy(_candidateBuffer, 0, grown, 0, _candidateBuffer.Length);
        _candidateBuffer = grown;
        return grown;
    }

    // ---- Cecil IL matching helpers ----

    private static bool TryGetLdlocVar(Instruction ins, ILContext il, out VariableDefinition? v)
    {
        v = null;
        var vars = il.Body.Variables;
        Code c = ins.OpCode.Code;
        if (c == Code.Ldloc_0 && vars.Count > 0) { v = vars[0]; return true; }
        if (c == Code.Ldloc_1 && vars.Count > 1) { v = vars[1]; return true; }
        if (c == Code.Ldloc_2 && vars.Count > 2) { v = vars[2]; return true; }
        if (c == Code.Ldloc_3 && vars.Count > 3) { v = vars[3]; return true; }
        if ((c == Code.Ldloc_S || c == Code.Ldloc) && ins.Operand is VariableDefinition vd)
        {
            v = vd;
            return true;
        }
        return false;
    }

    private static bool TryGetStlocVar(Instruction ins, ILContext il, out VariableDefinition? v)
    {
        v = null;
        var vars = il.Body.Variables;
        Code c = ins.OpCode.Code;
        if (c == Code.Stloc_0 && vars.Count > 0) { v = vars[0]; return true; }
        if (c == Code.Stloc_1 && vars.Count > 1) { v = vars[1]; return true; }
        if (c == Code.Stloc_2 && vars.Count > 2) { v = vars[2]; return true; }
        if (c == Code.Stloc_3 && vars.Count > 3) { v = vars[3]; return true; }
        if ((c == Code.Stloc_S || c == Code.Stloc) && ins.Operand is VariableDefinition vd)
        {
            v = vd;
            return true;
        }
        return false;
    }

    private static bool IsConstInt(Instruction ins, int expected)
    {
        if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int iv) return iv == expected;
        if (ins.OpCode == OpCodes.Ldc_I4_S && ins.Operand is sbyte sv) return sv == expected;
        return false;
    }

    private static bool MatchesField(object? operand, FieldInfo expected) =>
        operand is Mono.Cecil.FieldReference fr &&
        fr.Name == expected.Name &&
        fr.DeclaringType.FullName == expected.DeclaringType?.FullName;

    private static bool MatchesMethod(object? operand, MethodInfo expected) =>
        operand is Mono.Cecil.MethodReference mr &&
        mr.Name == expected.Name &&
        mr.DeclaringType.FullName == expected.DeclaringType?.FullName &&
        mr.Parameters.Count == expected.GetParameters().Length;
}
