using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Hosting;

/// <summary>
/// Targeted compatibility hooks active only while Lightweight/Integrated Host is running
/// (<see cref="Main.netMode"/> == 2 and <see cref="Main.dedServ"/> == false).
/// Fixes Calamity boss summons / server-side packet relays and vanilla Luminance client rendering guards.
/// </summary>
internal static class HostModCompat
{
    private const BindingFlags AnyMethodFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly DetourConfig CompatOrder =
        new("app.com.tmlpocket.hosting.modcompat", priority: int.MaxValue);

    internal static Action Open()
    {
        var hooks = new List<IDisposable>();
        try
        {
            if (ModLoader.TryGetMod("CalamityMod", out Mod calamity))
                InstallCalamityHooks(calamity.Code, hooks);
            if (ModLoader.TryGetMod("Luminance", out Mod luminance))
                InstallLuminanceHooks(luminance.Code, hooks);
        }
        catch (Exception ex)
        {
            Patcher.Log($"Integrated hosting mod compat partially skipped: {ex.Message}");
        }

        if (hooks.Count > 0)
            Patcher.Log($"Integrated hosting mod compat active ({hooks.Count} hook(s)).");

        return () =>
        {
            for (int i = hooks.Count - 1; i >= 0; i--)
            {
                try { hooks[i].Dispose(); }
                catch (Exception ex) { Patcher.Log("Error disposing hosting mod compat hook.", ex); }
            }
            hooks.Clear();
        };
    }

    private static void InstallCalamityHooks(Assembly assembly, List<IDisposable> hooks)
    {
        // Local host item summons check Main.netMode == 0 (or switch on 0/1 with no case 2).
        HookAllByName(assembly, "CalamityMod.CalamityUtils", "SpawnBossUsingItem", ProjectNetModeAsSinglePlayer, hooks);
        HookAllByName(assembly, "CalamityMod.CalamityUtils", "SpawnBossOnPosUsingItem", ProjectNetModeAsSinglePlayer, hooks);
        HookAllByName(assembly, "CalamityMod.CalamityNetcode", "NewNPC_ClientSide", ProjectNetModeAsSinglePlayer, hooks);

        // Server-side packet handlers, Old Duke fishing spawn, and broadcast helpers gate on Main.dedServ.
        HookAllByName(assembly, "CalamityMod.Packets.SpawnBossOnPositionPacket", "HandlePacket", ProjectDedServTrue, hooks);
        HookAllByName(assembly, "CalamityMod.Packets.SpawnNPCOnPlayerPacket", "HandlePacket", ProjectDedServTrue, hooks);
        HookAllByName(assembly, "CalamityMod.CalamityUtils", "SpawnOldDuke", ProjectDedServTrue, hooks);
        HookAllByName(assembly, "CalamityMod.CalamityNetcode", "SyncWorld", ProjectDedServTrue, hooks);
        HookAllByName(assembly, "CalamityMod.CalamityNetcode", "SyncNPC", ProjectDedServTrue, hooks);
        HookAllByName(assembly, "CalamityMod.Packets.CalamityPacket", "CloneAndBroadcast", ProjectDedServTrue, hooks);
    }

    private static void InstallLuminanceHooks(Assembly assembly, List<IDisposable> hooks)
    {
        // Vanilla Luminance guards rendering on Main.netMode == 2 instead of Main.dedServ.
        HookAllByName(assembly, "Luminance.Core.Graphics.ManagedShader", "TrySetParameter", ProjectNetModeAsSinglePlayer, hooks);
        HookAllByName(assembly, "Luminance.Core.Graphics.ManagedShader", "SetTexture", ProjectNetModeAsSinglePlayer, hooks);
        HookAllByName(assembly, "Luminance.Core.Graphics.ManagedShader", "Apply", ProjectNetModeAsSinglePlayer, hooks);
        HookAllByName(assembly, "Luminance.Core.Graphics.Particle", "Spawn", ProjectNetModeAsSinglePlayer, hooks);
    }

    private static void HookAllByName(
        Assembly assembly,
        string typeName,
        string methodName,
        ILContext.Manipulator manipulator,
        List<IDisposable> hooks)
    {
        Type? type = assembly.GetType(typeName, throwOnError: false);
        if (type is null)
            return;

        foreach (MethodInfo method in type.GetMethods(AnyMethodFlags))
        {
            if (!string.Equals(method.Name, methodName, StringComparison.Ordinal) || method.IsAbstract || method.ContainsGenericParameters)
                continue;
            try
            {
                hooks.Add(new ILHook(method, manipulator, CompatOrder));
            }
            catch (Exception ex)
            {
                Patcher.Log($"Hosting compat skipped {typeName}.{methodName}: {ex.Message}");
            }
        }
    }

    private static void ProjectNetModeAsSinglePlayer(ILContext il)
    {
        var cursor = new ILCursor(il);
        while (cursor.TryGotoNext(
            MoveType.After,
            instr => instr.OpCode == OpCodes.Ldsfld &&
                instr.Operand is FieldReference field &&
                field.DeclaringType.FullName == typeof(Main).FullName &&
                field.Name == nameof(Main.netMode)))
        {
            cursor.EmitDelegate<Func<int, int>>(static value => HostSession.IsHosting ? 0 : value);
        }
    }

    private static void ProjectDedServTrue(ILContext il)
    {
        var cursor = new ILCursor(il);
        while (cursor.TryGotoNext(
            MoveType.After,
            instr => instr.OpCode == OpCodes.Ldsfld &&
                instr.Operand is FieldReference field &&
                field.DeclaringType.FullName == typeof(Main).FullName &&
                field.Name == nameof(Main.dedServ)))
        {
            cursor.EmitDelegate<Func<bool, bool>>(static value => value || HostSession.IsHosting);
        }
    }
}
