using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;

namespace MobileLauncher.Patches.Performance;

internal static class DrawMurderAuroraScratchPatch
{
    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        if (!config.HotLoopPooling)
        {
            return Array.Empty<IDisposable>();
        }

        var target = typeof(Main).GetMethod("DrawMurderAurora",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Projectile) }, null);
        if (target is null || IlConflictGuard.Inspect(target).HasExternalDetours)
        {
            return Array.Empty<IDisposable>();
        }

        var result = IlConflictGuard.TryInstallILHook("HotLoopPooling.DrawMurderAurora", target, TryApply);
        return result.Hook is null ? Array.Empty<IDisposable>() : new[] { result.Hook };
    }

    // Each sprite consumes only values written in this iteration. A float local per
    // value keeps nested calls independent without a pool or a per-draw detour.
    internal static bool TryApply(ILContext il)
    {
        var ops = il.Instrs;
        var arrays = ops.Where(i => i.OpCode == OpCodes.Newarr).ToArray();
        if (arrays.Length != 5 || !TryFindSpriteLoop(il, out int index, out int start, out int end))
        {
            return false;
        }

        // Collect the entire rewrite first so an unfamiliar build keeps the original body.
        var locals = new List<VariableDefinition>();
        var edits = new List<(Instruction Op, OpCode Code, VariableDefinition? Local)>();
        void Skip(Instruction op) => edits.Add((op, OpCodes.Nop, null));

        foreach (var array in arrays)
        {
            // Require explicit local operands. Short forms for locals 0..3 have no operand.
            if (array.Operand is not TypeReference { MetadataType: MetadataType.Single } ||
                array.Previous?.MatchLdcI4(15) != true || array.Next?.Operand is not VariableDefinition local ||
                local.Index < 4 || local.VariableType.FullName != "System.Single[]" ||
                !array.Next.MatchStloc(local.Index) || locals.Contains(local) || ops.IndexOf(array) >= start)
            {
                return false;
            }

            locals.Add(local);
            Skip(array.Previous);
            Skip(array);
            Skip(array.Next);
        }

        // Slots are x, y, hue, unused fade and scale. The address loads update y and scale.
        var expected = new (int Slot, Code Access)[]
        {
            (0, Code.Stelem_R4), (1, Code.Stelem_R4), (1, Code.Ldelema),
            (2, Code.Stelem_R4), (2, Code.Stelem_R4), (3, Code.Stelem_R4),
            (4, Code.Stelem_R4), (4, Code.Ldelema), (2, Code.Ldelem_R4),
            (0, Code.Ldelem_R4), (1, Code.Ldelem_R4), (4, Code.Ldelem_R4), (4, Code.Ldelem_R4)
        };
        int seen = 0;
        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            if (op.Operand is not VariableDefinition local || !locals.Contains(local) || arrays.Contains(op.Previous))
            {
                continue;
            }
            if (i < start || i >= end || seen == expected.Length ||
                !op.MatchLdloc(local.Index) || !op.Next.MatchLdloc(index))
            {
                return false;
            }

            var (slot, access) = expected[seen++];
            if (locals[slot] != local)
            {
                return false;
            }

            Skip(op);
            Skip(op.Next);
            int element = i + 2;
            if (slot == 3)
            {
                // This exact fade expression is write-only. Never discard unknown calls.
                if (!IsUnusedFade(il, element, index))
                {
                    return false;
                }
                while (ops[element].OpCode != OpCodes.Stelem_R4)
                {
                    Skip(ops[element++]);
                }
                Skip(ops[element]);
                continue;
            }

            if (access == Code.Stelem_R4)
            {
                while (element < end && IsSpriteMath(ops[element]))
                {
                    element++;
                }
            }
            if (element >= end || ops[element].OpCode.Code != access)
            {
                return false;
            }

            var replacement = access switch
            {
                Code.Stelem_R4 => OpCodes.Stloc,
                Code.Ldelema => OpCodes.Ldloca,
                _ => OpCodes.Ldloc
            };
            edits.Add((ops[element], replacement, local));
        }

        if (seen != expected.Length)
        {
            return false;
        }

        foreach (var local in locals)
        {
            local.VariableType = il.Method.Module.TypeSystem.Single;
        }
        foreach (var (op, code, local) in edits)
        {
            op.OpCode = code;
            op.Operand = local;
        }
        return true;
    }

    private static bool TryFindSpriteLoop(ILContext il, out int index, out int start, out int end)
    {
        var ops = il.Instrs;
        var branches = ops.Where(i => i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch).ToArray();
        index = start = end = -1;
        if (il.Body.HasExceptionHandlers || branches.Length != 2 ||
            !branches[0].MatchBr(out var test) || !branches[1].MatchBlt(out var body))
        {
            return false;
        }

        start = ops.IndexOf(branches[0]) + 1;
        end = ops.IndexOf(branches[1]) - 6;
        if (start < 3 || end <= start || body.Target != ops[start] || test.Target != ops[end + 4] ||
            !ops[start - 3].MatchLdcI4(0) || !ops[start - 2].MatchStloc(out int counter) ||
            !ops[end - 1].MatchCall(typeof(Main), "EntitySpriteDraw") ||
            !ops[end].MatchLdloc(counter) || !ops[end + 1].MatchLdcI4(1) || !ops[end + 2].MatchAdd() ||
            !ops[end + 3].MatchStloc(counter) || !ops[end + 4].MatchLdloc(counter) || !ops[end + 5].MatchLdcI4(15) ||
            ops.Count(i => i.MatchStloc(counter)) != 2 || ops.Any(i => i.MatchLdloca(counter)))
        {
            return false;
        }

        index = counter;
        return true;
    }

    private static bool IsUnusedFade(ILContext il, int at, int index)
    {
        var cursor = new ILCursor(il) { Index = at };
        return cursor.TryGotoNext(MoveType.Before,
            i => i.MatchLdcR8(1), i => i.MatchLdcR4(1), i => i.MatchLdloc(index), i => i.MatchConvR4(),
            i => i.MatchMul(), i => i.MatchLdcR4(15), i => i.MatchDiv(), i => i.MatchConvR8(),
            i => i.MatchLdcR8(2), i => i.MatchCall(typeof(Math), nameof(Math.Pow)),
            i => i.MatchSub(), i => i.MatchConvR4(), i => i.OpCode == OpCodes.Stelem_R4) && cursor.Index == at;
    }

    private static bool IsSpriteMath(Instruction op) =>
        op.MatchLdloc(out _) || op.OpCode.Code is Code.Ldc_I4_1 or Code.Conv_R4 or Code.Conv_R8 or
            Code.Ldc_R4 or Code.Mul or Code.Add or Code.Sub or Code.Div ||
        op.MatchCall(typeof(Math), nameof(Math.Sin));
}
