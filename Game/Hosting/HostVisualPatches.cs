using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.Cil;
using Terraria;
using Terraria.DataStructures;

namespace MobileLauncher.Patches.Hosting;

internal static class HostVisualPatches
{
    internal static void Install(Action<MethodInfo, ILContext.Manipulator> install)
    {
        // Each offset identifies an audited read in the supported tModLoader assembly.
        // Project the value on the evaluation stack; never change the shared field.
        InstallMethod(install, "DoUpdate",
            (0x0920, 0), (0x0936, 0), // Respect menu/loading gates on the graphical host.
            (0x094a, 0), // Let rendering interpolate the local rain opacity.
            (0x0963, 1), // Broadcast changes to the host's player through the server serializer.
            (0x0a90, 0), (0x0ab5, 0), (0x0ba5, 0));
        InstallMethod(install, "DoUpdateInWorld",
            (0x00a3, 0), (0x0540, 0), (0x058b, 0));
        InstallMethod(install, "DoDraw",
            (0x0a95, 0), (0x0b56, 0), (0x0c15, 0),
            (0x0cc1, 0), (0x0e99, 0), (0x1260, 0));
        InstallMethod(install, "DoDraw_UpdateCameraPosition", (0x0029, 0));
        InstallMethod(install, "DrawStarsInBackground", (0x0000, 0));
        InstallMethod(install, "UpdateAtmosphereTransparencyToSkyColor", (0x0082, 0));
        InstallMethod(install, "DoUpdate_AutoSave", (0x0092, 0));
        InstallMethod(install, "DoUpdate_HandleChat", (0x01db, 0));
        InstallMethod(install, "DrawInventory", (0x09e2, 1), (0x0b30, 1), (0x10a6, 1));
        InstallMethod(install, "SubmitSignText", (0x0037, 1));
        InstallMethod(install, "GUIChatDrawInner", (0x1933, 0));
        InstallMethod(install, "get_ShouldPVPDraw", (0x0000, 1));

        // These factories discard local effects on a headless server. An integrated
        // host has a camera and draws the same combat text and particles as a client.
        install(HostSession.Method(typeof(CombatText), nameof(CombatText.NewText), typeof(Rectangle),
            typeof(Color), typeof(string), typeof(bool), typeof(bool)), il => ProjectReads(il, new[] { (0x0000, 0) }));
        install(HostSession.Method(typeof(Dust), nameof(Dust.NewDust), typeof(Vector2), typeof(int),
            typeof(int), typeof(int), typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float)),
            il => ProjectReads(il, new[] { (0x0049, 0) }));
        install(HostSession.Method(typeof(Gore), nameof(Gore.NewGore), typeof(IEntitySource), typeof(Vector2),
            typeof(Vector2), typeof(int), typeof(float)), il => ProjectReads(il, new[] { (0x0000, 0) }));
        install(HostSession.Method(typeof(Gore), nameof(Gore.Update)), il => ProjectReads(il, new[] { (0x0000, 0) }));
        install(HostSession.Method(typeof(Lighting), nameof(Lighting.AddLight), typeof(int), typeof(int),
            typeof(float), typeof(float), typeof(float)), il => ProjectReads(il, new[] { (0x0007, 0) }));
        install(HostSession.Method(typeof(PopupText), nameof(PopupText.NewText), typeof(PopupTextContext),
            typeof(Item), typeof(int), typeof(bool), typeof(bool)), il => ProjectReads(il, new[] { (0x001b, 0) }));
    }

    private static void InstallMethod(Action<MethodInfo, ILContext.Manipulator> install,
        string methodName, params (int Offset, int Role)[] projections)
    {
        MethodInfo method = typeof(Main).GetMethod(methodName,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
            ?? throw new MissingMethodException(typeof(Main).FullName, methodName);
        install(method, il => ProjectReads(il, projections));
    }

    private static void ProjectReads(ILContext il, (int Offset, int Role)[] projections)
    {
        if (!HostSession.TryFindRoleReads(il, projections, out var reads)) return;
        var cursor = new ILCursor(il);
        for (int index = 0; index < projections.Length; index++)
        {
            int desiredRole = projections[index].Role;
            cursor.Goto(reads[index], MoveType.After);
            cursor.EmitDelegate<Func<int, int>>(value => HostSession.IsHosting ? desiredRole : value);
        }
    }
}
