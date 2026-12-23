using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.Enums;
using Terraria.GameContent.Achievements;
using Terraria.GameContent.Events;
using Terraria.ID;
using Terraria.Localization;

namespace MobileLauncher.Patches.Hosting;

internal static class HostInteractionPatches
{
    private delegate void OpenOrig(Player self, int x, int y, int chest);
    private delegate void OpenHook(OpenOrig orig, Player self, int x, int y, int chest);
    private delegate void SendOrig(int type, int to, int ignore, NetworkText text, int number, float n2, float n3, float n4, int n5, int n6, int n7);
    private delegate void SendHook(SendOrig orig, int type, int to, int ignore, NetworkText text, int number, float n2, float n3, float n4, int n5, int n6, int n7);
    internal static void Install(Action<MethodInfo, Delegate> install)
    {
        install(HostSession.Method(typeof(Player), "OpenChest", typeof(int), typeof(int), typeof(int)), (OpenHook)OpenChest);
        install(HostSession.Method(typeof(NetMessage), "SendData", typeof(int), typeof(int), typeof(int), typeof(NetworkText), typeof(int),
            typeof(float), typeof(float), typeof(float), typeof(int), typeof(int), typeof(int)), (SendHook)SendData);
    }
    private static void OpenChest(OpenOrig orig, Player self, int x, int y, int chest)
    {
        if (HostSession.IsHosting && self.whoAmI == Main.myPlayer && chest >= 0)
        {
            int usingPlayer = Chest.UsingChest(chest);
            if (usingPlayer >= 0 && usingPlayer != self.whoAmI)
                return;
        }
        orig(self, x, y, chest);
        if (HostSession.IsHosting && self.whoAmI == Main.myPlayer)
            NetMessage.SendData(MessageID.SyncPlayerChestIndex, -1, Main.myPlayer, null, Main.myPlayer, self.chest);
    }
    private static void SendData(SendOrig orig, int type, int to, int ignore, NetworkText text, int number,
        float n2, float n3, float n4, int n5, int n6, int n7)
    {
        // The server retires the source slot after distributing personal loot.
        // Our local player has no receiving client to materialize its copy.
        if (HostSession.IsHosting && type == MessageID.InstancedItem && to == Main.myPlayer)
        {
            if (number < 0 || number >= Main.maxItems)
                return;
            Item source = Main.item[number];
            if (source == null || !source.active || source.IsAir)
                return;
            int slot = Item.NewItem(source.GetSource_FromThis(), source.Center, source, noBroadcast: true);
            if (slot >= 0 && slot < Main.maxItems)
            {
                Item drop = Main.item[slot];
                drop.instanced = true;
                drop.playerIndexTheItemIsReservedFor = to;
                int lockTime = Main.timeItemSlotCannotBeReusedFor[number];
                drop.keepTime = lockTime;
                // Protect the host's personal loot bag from 400-item slot recycling during boss fights.
                Main.timeItemSlotCannotBeReusedFor[slot] = lockTime;
            }
            return;
        }
        // Host's private instanced loot bags live in the shared Main.item[] array;
        // never broadcast their world-item updates/ownership to remote guests.
        if (HostSession.IsHosting && number >= 0 && number < Main.maxItems &&
            Main.item[number] is { instanced: true } &&
            ShouldSuppressInstancedItemBroadcast(type, number, Main.maxItems, isInstanced: true))
            return;
        // TrySyncingMyPlayer ends inventory deltas with this client-to-server
        // acknowledgement. The shared host inventory already is authoritative;
        // guests have no handler for packet 138 and must only receive the deltas.
        if (HostSession.IsHosting && type == MessageID.ClientSyncedInventory)
            return;
        if (HostSession.IsHosting && type == MessageID.SyncPlayerChest && to == -1)
        {
            // Packet 33 is a client request/server UI response, not a broadcast.
            // Reuse the server's committed-name and chest-user packets instead.
            if (n2 != 0f)
            {
                int chest = number >= 0 ? number : Main.clientPlayer.chest;
                if (chest >= 0 && chest < Main.chest.Length && Main.chest[chest] is Chest container)
                    orig(MessageID.ChestName, -1, Main.myPlayer, null, chest, container.x, container.y, 0, 0, 0, 0);
            }
            orig(MessageID.SyncPlayerChestIndex, -1, Main.myPlayer, null, Main.myPlayer, Main.LocalPlayer.chest, 0, 0, 0, 0, 0);
            return;
        }
        // Packet 61 is client-to-server only; guests ignore it and LocalHostSocket drops it.
        // Execute the exact server-side boss/event/license handler locally for the integrated host.
        if (HostSession.IsHosting && type == MessageID.SpawnBossUseLicenseStartEvent)
        {
            HandleSpawnBossUseLicenseStartEvent(number, (int)n2);
            return;
        }
        orig(type, to, ignore, text, number, n2, n3, n4, n5, n6, n7);
    }

    internal static bool ShouldSuppressInstancedItemBroadcast(int messageType, int itemIndex, int maxItems, bool isInstanced) =>
        isInstanced && itemIndex >= 0 && itemIndex < maxItems &&
        messageType is MessageID.SyncItem or MessageID.ItemOwner or MessageID.SyncItemsWithShimmer or MessageID.SyncItemCannotBeTakenByEnemies;

    internal static bool IsValidSpawnPlayerIndex(int playerIndex, int maxPlayers) =>
        playerIndex >= 0 && playerIndex < maxPlayers;

    internal static void HandleSpawnBossUseLicenseStartEvent(int playerIndex, int actionType)
    {
        if (actionType >= 0 && actionType < NPCID.Sets.MPAllowedEnemies.Length && NPCID.Sets.MPAllowedEnemies[actionType])
        {
            if (IsValidSpawnPlayerIndex(playerIndex, Main.maxPlayers) && Main.player[playerIndex]?.active == true && !NPC.AnyNPCs(actionType))
                NPC.SpawnOnPlayer(playerIndex, actionType);
            return;
        }

        switch (actionType)
        {
            case -4:
                if (!Main.dayTime && !DD2Event.Ongoing)
                {
                    ChatHelper.BroadcastChatMessage(NetworkText.FromKey(Lang.misc[31].Key), new Color(50, 255, 130));
                    Main.startPumpkinMoon();
                    NetMessage.TrySendData(MessageID.WorldData);
                    NetMessage.TrySendData(MessageID.InvasionProgressReport, -1, -1, null, 0, 1f, 2f, 1f);
                }
                break;
            case -5:
                if (!Main.dayTime && !DD2Event.Ongoing)
                {
                    ChatHelper.BroadcastChatMessage(NetworkText.FromKey(Lang.misc[34].Key), new Color(50, 255, 130));
                    Main.startSnowMoon();
                    NetMessage.TrySendData(MessageID.WorldData);
                    NetMessage.TrySendData(MessageID.InvasionProgressReport, -1, -1, null, 0, 1f, 1f, 1f);
                }
                break;
            case -6:
                if (Main.dayTime && !Main.eclipse)
                {
                    string key = Main.remixWorld ? Lang.misc[106].Key : Lang.misc[20].Key;
                    ChatHelper.BroadcastChatMessage(NetworkText.FromKey(key), new Color(50, 255, 130));
                    Main.eclipse = true;
                    NetMessage.TrySendData(MessageID.WorldData);
                }
                break;
            case -7:
                Main.invasionDelay = 0;
                Main.StartInvasion(InvasionID.MartianMadness);
                NetMessage.TrySendData(MessageID.WorldData);
                NetMessage.TrySendData(MessageID.InvasionProgressReport, -1, -1, null, 0, 1f, Main.invasionType + 3);
                break;
            case -8:
                if (NPC.downedGolemBoss && Main.hardMode && !NPC.AnyDanger() && !NPC.AnyoneNearCultists())
                {
                    WorldGen.StartImpendingDoom(720);
                    NetMessage.TrySendData(MessageID.WorldData);
                }
                break;
            case -10:
                if (!Main.dayTime && !Main.bloodMoon)
                {
                    ChatHelper.BroadcastChatMessage(NetworkText.FromKey(Lang.misc[8].Key), new Color(50, 255, 130));
                    Main.bloodMoon = true;
                    if (Main.GetMoonPhase() == MoonPhase.Empty)
                        Main.moonPhase = 5;
                    AchievementsHelper.NotifyProgressionEvent(4);
                    NetMessage.TrySendData(MessageID.WorldData);
                }
                break;
            case -11:
                ChatHelper.BroadcastChatMessage(NetworkText.FromKey("Misc.CombatBookUsed"), new Color(50, 255, 130));
                NPC.combatBookWasUsed = true;
                NetMessage.TrySendData(MessageID.WorldData);
                break;
            case -12:
                NPC.UnlockOrExchangePet(ref NPC.boughtCat, 637, "Misc.LicenseCatUsed", actionType);
                break;
            case -13:
                NPC.UnlockOrExchangePet(ref NPC.boughtDog, 638, "Misc.LicenseDogUsed", actionType);
                break;
            case -14:
                NPC.UnlockOrExchangePet(ref NPC.boughtBunny, 656, "Misc.LicenseBunnyUsed", actionType);
                break;
            case -15:
                NPC.UnlockOrExchangePet(ref NPC.unlockedSlimeBlueSpawn, 670, "Misc.LicenseSlimeUsed", actionType);
                break;
            case -16:
                if (IsValidSpawnPlayerIndex(playerIndex, Main.maxPlayers) && Main.player[playerIndex]?.active == true)
                    NPC.SpawnMechQueen(playerIndex);
                break;
            case -17:
                ChatHelper.BroadcastChatMessage(NetworkText.FromKey("Misc.CombatBookVolumeTwoUsed"), new Color(50, 255, 130));
                NPC.combatBookVolumeTwoWasUsed = true;
                NetMessage.TrySendData(MessageID.WorldData);
                break;
            case -18:
                ChatHelper.BroadcastChatMessage(NetworkText.FromKey("Misc.PeddlersSatchelUsed"), new Color(50, 255, 130));
                NPC.peddlersSatchelWasUsed = true;
                NetMessage.TrySendData(MessageID.WorldData);
                break;
            default:
                if (actionType < 0)
                {
                    int invasionType = actionType > -InvasionID.Count ? -actionType : 1;
                    if (invasionType > 0 && Main.invasionType == 0)
                    {
                        Main.invasionDelay = 0;
                        Main.StartInvasion(invasionType);
                    }
                    NetMessage.TrySendData(MessageID.InvasionProgressReport, -1, -1, null, 0, 1f, Main.invasionType + 3);
                }
                break;
        }
    }
}
