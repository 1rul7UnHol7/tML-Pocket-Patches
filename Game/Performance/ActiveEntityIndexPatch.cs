using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 8 #11: Compact active-entity bitsets &amp; live counters for Terraria's fixed entity pools
/// (<see cref="Main.dust"/>, <see cref="Main.projectile"/>, <see cref="Main.item"/>,
/// <see cref="Main.gore"/>, <see cref="Main.rain"/>, <see cref="Main.combatText"/>).
/// <para>
/// Rebuilds compact bitsets once per tick at authoritative <see cref="SystemLoader"/> post-update
/// boundaries and marks mid-tick spawns via <c>New*</c> hooks so direct mod writes to
/// <c>.active = true</c> are never missed while high-frequency draw/update passes skip ~1.5 MB of
/// dead struct memory in O(1) when empty or O(active) via hardware <c>TrailingZeroCount</c>.
/// </para>
/// </summary>
internal static class ActiveEntityIndexPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int MaxDust = 6000;
    private const int MaxProj = 1000;
    private const int MaxItem = 400;
    private const int MaxGore = 600;
    private const int MaxRain = 600;
    private const int MaxCombatText = 100;

    private const int DustWords = (MaxDust + 63) / 64;        // 94 ulongs (752 B)
    private const int ProjWords = (MaxProj + 63) / 64;        // 16 ulongs (128 B)
    private const int ItemWords = (MaxItem + 63) / 64;        // 7 ulongs (56 B)
    private const int GoreWords = (MaxGore + 63) / 64;        // 10 ulongs (80 B)
    private const int RainWords = (MaxRain + 63) / 64;        // 10 ulongs (80 B)
    private const int CombatTextWords = (MaxCombatText + 63) / 64; // 2 ulongs (16 B)

    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);
    private delegate int NewDustOrig(Vector2 pos, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);
    private delegate int NewDustHook(NewDustOrig orig, Vector2 pos, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);
    private delegate int NewProjOrig(IEntitySource source, float x, float y, float speedX, float speedY, int type, int damage, float knockBack, int owner, float ai0, float ai1, float ai2);
    private delegate int NewProjHook(NewProjOrig orig, IEntitySource source, float x, float y, float speedX, float speedY, int type, int damage, float knockBack, int owner, float ai0, float ai1, float ai2);
    private delegate int NewItemOrig(IEntitySource source, int x, int y, int width, int height, int type, int stack, bool noBroadcast, int pfix, bool noGrabDelay, bool reverseLookup);
    private delegate int NewItemHook(NewItemOrig orig, IEntitySource source, int x, int y, int width, int height, int type, int stack, bool noBroadcast, int pfix, bool noGrabDelay, bool reverseLookup);
    private delegate int NewGoreOrig(IEntitySource source, Vector2 pos, Vector2 vel, int type, float scale);
    private delegate int NewGoreHook(NewGoreOrig orig, IEntitySource source, Vector2 pos, Vector2 vel, int type, float scale);
    private delegate int NewRainOrig(Vector2 pos, Vector2 vel);
    private delegate int NewRainHook(NewRainOrig orig, Vector2 pos, Vector2 vel);
    private delegate int NewCombatTextOrig(Rectangle location, Color color, string text, bool dramatic, bool dot);
    private delegate int NewCombatTextHook(NewCombatTextOrig orig, Rectangle location, Color color, string text, bool dramatic, bool dot);
    private delegate void DrawMainOrig(Main self);
    private delegate void DrawMainHook(DrawMainOrig orig, Main self);

    private static readonly ulong[] DustMask = new ulong[DustWords];
    private static readonly ulong[] ProjMask = new ulong[ProjWords];
    private static readonly ulong[] ItemMask = new ulong[ItemWords];
    private static readonly ulong[] GoreMask = new ulong[GoreWords];
    private static readonly ulong[] RainMask = new ulong[RainWords];
    private static readonly ulong[] CombatTextMask = new ulong[CombatTextWords];

    private static bool _active;
    private static bool _dustReady;
    private static bool _projReady;
    private static bool _itemReady;
    private static bool _goreReady;
    private static bool _rainReady;
    private static bool _combatTextReady;

    private static int _dustCount;
    private static int _projCount;
    private static int _itemCount;
    private static int _goreCount;
    private static int _rainCount;
    private static int _combatTextCount;
    private static uint _rainReconcileTick;
    private static uint _combatReconcileTick;

    internal static bool IsActive => _active;
    internal static bool HasDustIndex => _active && _dustReady;
    internal static bool HasProjIndex => _active && _projReady;
    internal static bool HasItemIndex => _active && _itemReady;
    internal static int ActiveDustCount => _dustCount;
    internal static int ActiveProjCount => _projCount;
    internal static int ActiveItemCount => _itemCount;
    internal static int ActiveGoreCount => _goreCount;
    internal static int ActiveRainCount => _rainCount;
    internal static int ActiveCombatTextCount => _combatTextCount;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        Reset();

        var created = new List<IDisposable>();
        // Opt-in only: scanning all 7400+ dust/proj/item/gore slots every PostUpdate + 7 New* detours
        // costs more CPU than vanilla contiguous array scans (especially when EntityReplayPatch is active).
        if (Main.dedServ || !config.HotLoopPooling ||
            !string.Equals(Environment.GetEnvironmentVariable("TML_ACTIVE_ENTITY_INDEX"), "1", StringComparison.Ordinal))
        {
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.activeentities", priority: 901);

        try
        {
            // Install consumers first so unused producer hooks (e.g. Gore/Rain when skipped) are never installed.
            bool goreDrawOk = TryPatchDrawGoreLoop(created, "DrawGore", order);
            bool goreBehindOk = TryPatchDrawGoreLoop(created, "DrawGoreBehind", order);
            bool rainDrawOk = TryHookDrawRain(created, order);
            bool combatUpdateOk = TryHookUpdateCombatText(created, order);

            // Authoritative per-tick index rebuilds immediately after each pool's Update pass.
            created.Add(new Hook(PerfPatchManager.Method(typeof(SystemLoader), nameof(SystemLoader.PostUpdateDusts)), (VoidHook)OnPostUpdateDusts, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(SystemLoader), nameof(SystemLoader.PostUpdateProjectiles)), (VoidHook)OnPostUpdateProjectiles, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(SystemLoader), nameof(SystemLoader.PostUpdateItems)), (VoidHook)OnPostUpdateItems, order));
            if (goreDrawOk || goreBehindOk)
            {
                created.Add(new Hook(PerfPatchManager.Method(typeof(SystemLoader), nameof(SystemLoader.PostUpdateGores)), (VoidHook)OnPostUpdateGores, order));
            }

            // Mid-tick / draw-time spawn notifications so newly spawned entities are immediately visible.
            MethodInfo? newDust = typeof(Dust).GetMethod(
                nameof(Dust.NewDust), AnyFlags, null,
                new[] { typeof(Vector2), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float) },
                null);
            if (newDust is not null)
            {
                created.Add(new Hook(newDust, (NewDustHook)OnNewDust, order));
            }

            MethodInfo? newProj = typeof(Projectile).GetMethod(
                nameof(Projectile.NewProjectile), AnyFlags, null,
                new[] { typeof(IEntitySource), typeof(float), typeof(float), typeof(float), typeof(float), typeof(int), typeof(int), typeof(float), typeof(int), typeof(float), typeof(float), typeof(float) },
                null);
            if (newProj is not null)
            {
                created.Add(new Hook(newProj, (NewProjHook)OnNewProjectile, order));
            }

            MethodInfo? newItem = typeof(Item).GetMethod(
                nameof(Item.NewItem), AnyFlags, null,
                new[] { typeof(IEntitySource), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(int), typeof(bool), typeof(bool) },
                null);
            if (newItem is not null)
            {
                created.Add(new Hook(newItem, (NewItemHook)OnNewItem, order));
            }

            if (goreDrawOk || goreBehindOk)
            {
                MethodInfo? newGore = typeof(Gore).GetMethod(
                    nameof(Gore.NewGore), AnyFlags, null,
                    new[] { typeof(IEntitySource), typeof(Vector2), typeof(Vector2), typeof(int), typeof(float) },
                    null);
                if (newGore is not null)
                {
                    created.Add(new Hook(newGore, (NewGoreHook)OnNewGore, order));
                }
            }

            if (rainDrawOk)
            {
                MethodInfo? newRain = typeof(Rain).GetMethod("NewRain", AnyFlags, null, new[] { typeof(Vector2), typeof(Vector2) }, null);
                if (newRain is not null)
                {
                    created.Add(new Hook(newRain, (NewRainHook)OnNewRain, order));
                }

                MethodInfo? newRainForced = typeof(Rain).GetMethod("NewRainForced", AnyFlags, null, new[] { typeof(Vector2), typeof(Vector2) }, null);
                if (newRainForced is not null)
                {
                    created.Add(new Hook(newRainForced, (NewRainHook)OnNewRain, order));
                }
            }

            if (combatUpdateOk)
            {
                MethodInfo? newCombatText = typeof(CombatText).GetMethod(
                    nameof(CombatText.NewText), AnyFlags, null,
                    new[] { typeof(Rectangle), typeof(Color), typeof(string), typeof(bool), typeof(bool) },
                    null);
                if (newCombatText is not null)
                {
                    created.Add(new Hook(newCombatText, (NewCombatTextHook)OnNewCombatText, order));
                }
            }

            _active = true;
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfActiveEntities] Active: dust/proj/item bitsets=on, " +
                $"drawGore={(goreDrawOk ? "on" : "off")}, drawGoreBehind={(goreBehindOk ? "on" : "off")}, " +
                $"drawRain={(rainDrawOk ? "on" : "off")}, combatText={(combatUpdateOk ? "on" : "off")}.");
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            Reset();
            Console.WriteLine($"[MobilePerfActiveEntities] Skipped: {ex.Message}");
        }

        return created;
    }

    internal static void OnWorldUnload() => ResetCounters();

    private static void Reset()
    {
        _active = false;
        ResetCounters();
    }

    private static void ResetCounters()
    {
        _dustReady = false;
        _projReady = false;
        _itemReady = false;
        _goreReady = false;
        _rainReady = false;
        _combatTextReady = false;
        _dustCount = 0;
        _projCount = 0;
        _itemCount = 0;
        _goreCount = 0;
        _rainCount = 0;
        _combatTextCount = 0;
        _rainReconcileTick = 0;
        _combatReconcileTick = 0;
        Array.Clear(DustMask);
        Array.Clear(ProjMask);
        Array.Clear(ItemMask);
        Array.Clear(GoreMask);
        Array.Clear(RainMask);
        Array.Clear(CombatTextMask);
    }

    // ---- Generic bitset helpers (ascending order via hardware TrailingZeroCount) ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextSetBit(ulong[] mask, int prev, int limit)
    {
        int next = prev + 1;
        if ((uint)next >= (uint)limit)
        {
            return limit;
        }

        int word = next >> 6;
        int wordCount = mask.Length;
        ulong w = mask[word] & (~0UL << (next & 63));
        if (w != 0UL)
        {
            int idx = (word << 6) + (int)ulong.TrailingZeroCount(w);
            return idx < limit ? idx : limit;
        }

        for (word++; word < wordCount; word++)
        {
            w = mask[word];
            if (w != 0UL)
            {
                int idx = (word << 6) + (int)ulong.TrailingZeroCount(w);
                return idx < limit ? idx : limit;
            }
        }

        return limit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SetBit(ulong[] mask, int idx, int limit)
    {
        if ((uint)idx >= (uint)limit)
        {
            return false;
        }

        int word = idx >> 6;
        ulong bit = 1UL << (idx & 63);
        ulong prev = mask[word];
        if ((prev & bit) != 0UL)
        {
            return false;
        }

        mask[word] = prev | bit;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClearBit(ulong[] mask, int idx, int limit)
    {
        if ((uint)idx >= (uint)limit)
        {
            return false;
        }

        int word = idx >> 6;
        ulong bit = 1UL << (idx & 63);
        ulong prev = mask[word];
        if ((prev & bit) == 0UL)
        {
            return false;
        }

        mask[word] = prev & ~bit;
        return true;
    }

    // ---- Public iterators for EntityAndLightingFastPathPatch & IL hooks ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextActiveDust(int prev, int limit) => NextSetBit(DustMask, prev, Math.Min(limit, MaxDust));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextActiveProjectile(int prev, int limit) => NextSetBit(ProjMask, prev, Math.Min(limit, MaxProj));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextActiveItem(int prev, int limit) => NextSetBit(ItemMask, prev, Math.Min(limit, MaxItem));

    public static int NextActiveGore(int prev)
    {
        if (!_goreReady)
        {
            return prev + 1;
        }
        return NextSetBit(GoreMask, prev, MaxGore);
    }

    // ---- Per-tick authoritative bitset rebuilds ----

    private static void OnPostUpdateDusts(VoidOrig orig)
    {
        orig();
        Dust[] dusts = Main.dust;
        int limit = Math.Min(MaxDust, dusts.Length);
        Array.Clear(DustMask);
        int count = 0;
        for (int i = 0; i < limit; i++)
        {
            if (dusts[i].active)
            {
                DustMask[i >> 6] |= 1UL << (i & 63);
                count++;
            }
        }
        _dustCount = count;
        _dustReady = true;
    }

    private static void OnPostUpdateProjectiles(VoidOrig orig)
    {
        orig();
        Projectile[] projs = Main.projectile;
        int limit = Math.Min(MaxProj, projs.Length);
        Array.Clear(ProjMask);
        int count = 0;
        for (int i = 0; i < limit; i++)
        {
            Projectile p = projs[i];
            if (p.active && p.type > 0)
            {
                ProjMask[i >> 6] |= 1UL << (i & 63);
                count++;
            }
        }
        _projCount = count;
        _projReady = true;
    }

    private static void OnPostUpdateItems(VoidOrig orig)
    {
        orig();
        Item[] items = Main.item;
        int limit = Math.Min(MaxItem, items.Length);
        Array.Clear(ItemMask);
        int count = 0;
        for (int i = 0; i < limit; i++)
        {
            Item it = items[i];
            if (it.active && !it.IsAir)
            {
                ItemMask[i >> 6] |= 1UL << (i & 63);
                count++;
            }
        }
        _itemCount = count;
        _itemReady = true;
    }

    private static void OnPostUpdateGores(VoidOrig orig)
    {
        orig();
        Gore[] gores = Main.gore;
        int limit = Math.Min(MaxGore, gores.Length);
        Array.Clear(GoreMask);
        int count = 0;
        for (int i = 0; i < limit; i++)
        {
            Gore g = gores[i];
            if (g.active && g.type > 0)
            {
                GoreMask[i >> 6] |= 1UL << (i & 63);
                count++;
            }
        }
        _goreCount = count;
        _goreReady = true;
    }

    // ---- Mid-tick spawn notifications ----

    private static int OnNewDust(NewDustOrig orig, Vector2 pos, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale)
    {
        int idx = orig(pos, width, height, type, speedX, speedY, alpha, newColor, scale);
        if (_dustReady && SetBit(DustMask, idx, MaxDust))
        {
            _dustCount++;
        }
        return idx;
    }

    private static int OnNewProjectile(NewProjOrig orig, IEntitySource source, float x, float y, float speedX, float speedY, int type, int damage, float knockBack, int owner, float ai0, float ai1, float ai2)
    {
        int idx = orig(source, x, y, speedX, speedY, type, damage, knockBack, owner, ai0, ai1, ai2);
        if (_projReady && SetBit(ProjMask, idx, MaxProj))
        {
            _projCount++;
        }
        return idx;
    }

    private static int OnNewItem(NewItemOrig orig, IEntitySource source, int x, int y, int width, int height, int type, int stack, bool noBroadcast, int pfix, bool noGrabDelay, bool reverseLookup)
    {
        int idx = orig(source, x, y, width, height, type, stack, noBroadcast, pfix, noGrabDelay, reverseLookup);
        if (_itemReady && SetBit(ItemMask, idx, MaxItem))
        {
            _itemCount++;
        }
        return idx;
    }

    private static int OnNewGore(NewGoreOrig orig, IEntitySource source, Vector2 pos, Vector2 vel, int type, float scale)
    {
        int idx = orig(source, pos, vel, type, scale);
        if (_goreReady && SetBit(GoreMask, idx, MaxGore))
        {
            _goreCount++;
        }
        return idx;
    }

    private static int OnNewRain(NewRainOrig orig, Vector2 pos, Vector2 vel)
    {
        int idx = orig(pos, vel);
        if (SetBit(RainMask, idx, MaxRain))
        {
            _rainCount++;
        }
        return idx;
    }

    private static int OnNewCombatText(NewCombatTextOrig orig, Rectangle location, Color color, string text, bool dramatic, bool dot)
    {
        int idx = orig(location, color, text, dramatic, dot);
        if (SetBit(CombatTextMask, idx, MaxCombatText))
        {
            _combatTextCount++;
        }
        return idx;
    }

    // ---- DrawGore / DrawGoreBehind surgical loop rewrite ----

    private static bool TryPatchDrawGoreLoop(List<IDisposable> created, string methodName, DetourConfig order)
    {
        MethodInfo? target = typeof(Main).GetMethod(methodName, AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? nextGoreMethod = typeof(ActiveEntityIndexPatch).GetMethod(nameof(NextActiveGore), AnyFlags);
        if (target is null || nextGoreMethod is null)
        {
            return false;
        }

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            $"ActiveEntities.{methodName}",
            target,
            il =>
            {
                var instrs = il.Body.Instructions;
                var vars = il.Body.Variables;
                int initIdx = -1;
                VariableDefinition? loopVar = null;
                Instruction? condInstr = null;

                for (int i = 0; i + 6 < instrs.Count; i++)
                {
                    if (instrs[i].OpCode != OpCodes.Ldc_I4_0) continue;
                    if (!TryGetStloc(instrs[i + 1], vars, out VariableDefinition? cv) || cv is null) continue;
                    if ((instrs[i + 2].OpCode != OpCodes.Br && instrs[i + 2].OpCode != OpCodes.Br_S) ||
                        instrs[i + 2].Operand is not Instruction targetCond) continue;
                    if (instrs[i + 3].OpCode != OpCodes.Ldsfld || (instrs[i + 3].Operand as FieldReference)?.Name != "gore") continue;
                    if (!TryGetLdloc(instrs[i + 4], vars, out VariableDefinition? bv) || bv != cv) continue;
                    if (instrs[i + 5].OpCode != OpCodes.Ldelem_Ref) continue;
                    if (instrs[i + 6].OpCode != OpCodes.Ldfld || (instrs[i + 6].Operand as FieldReference)?.Name != "active") continue;

                    initIdx = i;
                    loopVar = cv;
                    condInstr = targetCond;
                    break;
                }

                if (initIdx < 0 || loopVar is null || condInstr is null)
                {
                    return false;
                }

                int condIdx = instrs.IndexOf(condInstr);
                int stepIdx = condIdx - 4;
                if (stepIdx <= initIdx + 6 || condIdx + 2 >= instrs.Count)
                {
                    return false;
                }

                if (!TryGetLdloc(instrs[stepIdx], vars, out VariableDefinition? sr) || sr != loopVar ||
                    instrs[stepIdx + 1].OpCode != OpCodes.Ldc_I4_1 ||
                    instrs[stepIdx + 2].OpCode != OpCodes.Add ||
                    !TryGetStloc(instrs[stepIdx + 3], vars, out VariableDefinition? sw) || sw != loopVar)
                {
                    return false;
                }

                if (!TryGetLdloc(instrs[condIdx], vars, out VariableDefinition? cr) || cr != loopVar ||
                    instrs[condIdx + 1].OpCode != OpCodes.Ldc_I4 || (int)instrs[condIdx + 1].Operand != MaxGore)
                {
                    return false;
                }

                MethodReference nextRef = il.Import(nextGoreMethod);

                // Mutate step in-place (preserving every continue branch targeting instrs[stepIdx]).
                // ldloc loopVar; [nop]; call NextActiveGore; stloc loopVar
                instrs[stepIdx + 1].OpCode = OpCodes.Nop;
                instrs[stepIdx + 1].Operand = null;
                instrs[stepIdx + 2].OpCode = OpCodes.Call;
                instrs[stepIdx + 2].Operand = nextRef;

                // Mutate init: ldc.i4.m1; call NextActiveGore; stloc loopVar
                instrs[initIdx].OpCode = OpCodes.Ldc_I4_M1;
                instrs[initIdx].Operand = null;
                var c = new ILCursor(il);
                c.Goto(initIdx + 1, MoveType.Before);
                c.Emit(OpCodes.Call, nextRef);
                return true;
            },
            config: order,
            skipIfExternalILHook: false);

        if (res.Hook is null)
        {
            return false;
        }

        created.Add(res.Hook);
        return true;
    }

    // ---- DrawRain O(1) empty skip + live counter tracking ----

    private static bool TryHookDrawRain(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? drawRain = typeof(Main).GetMethod("DrawRain", AnyFlags, null, Type.EmptyTypes, null);
        if (drawRain is null || IlConflictGuard.Inspect(drawRain).HasExternalDetours)
        {
            return false;
        }

        created.Add(new Hook(drawRain, (DrawMainHook)OnDrawRain, order));
        return true;
    }

    private static void OnDrawRain(DrawMainOrig orig, Main self)
    {
        uint tick = Main.GameUpdateCount;
        if (!_rainReady || (_rainCount == 0 && tick - _rainReconcileTick >= 120u))
        {
            RebuildRainMask();
            _rainReconcileTick = tick;
        }

        if (_rainCount == 0)
        {
            TimeLogger.DetailedDrawTime(23);
            return;
        }

        orig(self);

        // Trim deactivated raindrops from our bitset in O(active).
        Rain[] rains = Main.rain;
        int limit = Math.Min(Main.maxRain, Math.Min(MaxRain, rains.Length));
        for (int i = NextSetBit(RainMask, -1, limit); i < limit; i = NextSetBit(RainMask, i, limit))
        {
            if (!rains[i].active)
            {
                if (ClearBit(RainMask, i, MaxRain))
                {
                    _rainCount--;
                }
            }
        }
    }

    private static void RebuildRainMask()
    {
        Rain[] rains = Main.rain;
        int limit = Math.Min(Main.maxRain, Math.Min(MaxRain, rains.Length));
        Array.Clear(RainMask);
        int count = 0;
        for (int i = 0; i < limit; i++)
        {
            if (rains[i].active)
            {
                RainMask[i >> 6] |= 1UL << (i & 63);
                count++;
            }
        }
        _rainCount = count;
        _rainReady = true;
    }

    // ---- CombatText.UpdateCombatText O(1) empty skip + active bitset ----

    private static bool TryHookUpdateCombatText(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? updateCt = typeof(CombatText).GetMethod(nameof(CombatText.UpdateCombatText), AnyFlags, null, Type.EmptyTypes, null);
        if (updateCt is null)
        {
            return false;
        }

        IlInspectionResult inspect = IlConflictGuard.Inspect(updateCt);
        if (inspect.HasExternalDetours || inspect.HasExternalILHooks)
        {
            return false;
        }

        created.Add(new Hook(updateCt, (VoidHook)OnUpdateCombatText, order));
        return true;
    }

    private static void OnUpdateCombatText(VoidOrig orig)
    {
        uint tick = Main.GameUpdateCount;
        if (!_combatTextReady || (_combatTextCount == 0 && tick - _combatReconcileTick >= 60u))
        {
            RebuildCombatTextMask();
            _combatReconcileTick = tick;
        }

        if (_combatTextCount == 0)
        {
            return;
        }

        CombatText[] texts = Main.combatText;
        int limit = Math.Min(MaxCombatText, texts.Length);
        for (int i = NextSetBit(CombatTextMask, -1, limit); i < limit; i = NextSetBit(CombatTextMask, i, limit))
        {
            CombatText ct = texts[i];
            if (ct.active)
            {
                ct.Update();
                if (!ct.active && ClearBit(CombatTextMask, i, MaxCombatText))
                {
                    _combatTextCount--;
                }
            }
            else if (ClearBit(CombatTextMask, i, MaxCombatText))
            {
                _combatTextCount--;
            }
        }
    }

    private static void RebuildCombatTextMask()
    {
        CombatText[] texts = Main.combatText;
        int limit = Math.Min(MaxCombatText, texts.Length);
        Array.Clear(CombatTextMask);
        int count = 0;
        for (int i = 0; i < limit; i++)
        {
            if (texts[i].active)
            {
                CombatTextMask[i >> 6] |= 1UL << (i & 63);
                count++;
            }
        }
        _combatTextCount = count;
        _combatTextReady = true;
    }

    private static bool TryGetLdloc(Instruction ins, Mono.Collections.Generic.Collection<VariableDefinition> vars, out VariableDefinition? v)
    {
        v = null;
        Code code = ins.OpCode.Code;
        if (code == Code.Ldloc_0) { v = vars[0]; return true; }
        if (code == Code.Ldloc_1) { v = vars[1]; return true; }
        if (code == Code.Ldloc_2) { v = vars[2]; return true; }
        if (code == Code.Ldloc_3) { v = vars[3]; return true; }
        if ((code == Code.Ldloc_S || code == Code.Ldloc) && ins.Operand is VariableDefinition vd) { v = vd; return true; }
        return false;
    }

    private static bool TryGetStloc(Instruction ins, Mono.Collections.Generic.Collection<VariableDefinition> vars, out VariableDefinition? v)
    {
        v = null;
        Code code = ins.OpCode.Code;
        if (code == Code.Stloc_0) { v = vars[0]; return true; }
        if (code == Code.Stloc_1) { v = vars[1]; return true; }
        if (code == Code.Stloc_2) { v = vars[2]; return true; }
        if (code == Code.Stloc_3) { v = vars[3]; return true; }
        if ((code == Code.Stloc_S || code == Code.Stloc) && ins.Operand is VariableDefinition vd) { v = vd; return true; }
        return false;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => Reset();
    }
}
