using System;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

/// <summary>
/// Guards FargowiltasSouls.Core.ModPlayers.FargoSoulsPlayer.SyncLocalMousePosition against
/// out-of-range player/packet indices during multiplayer join/sync on mobile clients.
/// </summary>
internal sealed class FargoMultiplayerGuard : MobileSystem
{
    private delegate void SyncLocalMouseOrig(object self, int toWho, int fromWho);
    private Hook syncMouseHook;
    private static bool loggedGuard;

    public override void PostSetupContent()
    {
        if (Main.dedServ || syncMouseHook != null || !ModLoader.TryGetMod("FargowiltasSouls", out var mod) || mod.Code == null)
            return;

        MethodInfo target = mod.Code
            .GetType("FargowiltasSouls.Core.ModPlayers.FargoSoulsPlayer")
            ?.GetMethod("SyncLocalMousePosition", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.DeclaredOnly, null, new[] { typeof(int), typeof(int) }, null);
        if (target == null || target.ReturnType != typeof(void) || target.ContainsGenericParameters) return;

        try
        {
            syncMouseHook = target.IsStatic
                ? new Hook(target, (Action<Action<int, int>, int, int>)GuardedStaticSync)
                : new Hook(target, (Action<SyncLocalMouseOrig, object, int, int>)GuardedSyncLocalMousePosition);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FargoMultiplayerGuard] Could not hook SyncLocalMousePosition: {ex.Message}");
        }
    }

    public override void Unload()
    {
        syncMouseHook?.Dispose();
        syncMouseHook = null;
        loggedGuard = false;
    }

    // Returnal's static sender indexes Main.player[fromWho] even when SyncPlayer passed
    // the broadcast sentinel. A missing sender is not a player slot. Never guess its identity.
    internal static bool ValidStaticSender(int fromWho, int slots) =>
        (uint)fromWho < Main.maxPlayers && fromWho < slots;

    private static void GuardedStaticSync(Action<int, int> orig, int toWho, int fromWho)
    {
        if (Main.netMode == 1 && !Main.gameMenu &&
            (!ValidStaticSender(fromWho, Main.player?.Length ?? 0) || Main.player[fromWho] == null)) return;
        orig(toWho, fromWho);
    }

    private static void GuardedSyncLocalMousePosition(SyncLocalMouseOrig orig, object self, int toWho, int fromWho)
    {
        if (self is ModPlayer modPlayer)
        {
            Player player = modPlayer.Player;
            if (player == null || player.whoAmI < 0 || player.whoAmI >= Main.maxPlayers)
                return;
        }
        if (toWho < -1 || toWho >= Main.maxPlayers || fromWho < -1 || fromWho >= Main.maxPlayers)
            return;

        try
        {
            orig(self, toWho, fromWho);
        }
        catch (IndexOutOfRangeException)
        {
            if (!loggedGuard)
            {
                loggedGuard = true;
                Console.WriteLine($"[FargoMultiplayerGuard] Ignored out-of-range SyncLocalMousePosition(toWho={toWho}, fromWho={fromWho}).");
            }
        }
    }
}
