using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.Net.Sockets;

namespace MobileLauncher.Patches.Hosting;

internal static class HostSession
{
    private enum SessionState { Idle, Starting, Playing, Stopping }
    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);
    private delegate void SectionOrig(int playerIndex, Vector2 position, int fluff);
    private delegate void SectionHook(SectionOrig orig, int playerIndex, Vector2 position, int fluff);
    private static readonly List<IDisposable> hooks = new();
    // These projections use offsets from the original tML body. Apply them before
    // other IL edits move those reads, including when hosting is enabled mid-session.
    private static readonly DetourConfig roleReadOrder = new("app.com.tmlpocket.host.roles", priority: int.MaxValue);
    private static readonly FieldInfo NetworkMods = typeof(ModNet).GetField("netMods", BindingFlags.NonPublic | BindingFlags.Static);
    private static readonly FieldInfo ModNetworkID = typeof(Mod).GetField("netID", BindingFlags.NonPublic | BindingFlags.Instance);
    private static int nextILHookPriority = int.MaxValue;
    private static Action<RemoteClient, string> terminate;
    private static SessionState state;
    private static HostTransport transport;
    private static Snapshot snapshot;
    private static Action restoreBossChecklistRecords;
    private static Action restoreModCompat;
    private static int hostSlot;
    private static bool clientsInitialized;
    private static bool broadcasting;
    private static int syncFrame;
    private static Vector2 lastPosition;
    private static Vector2 lastVelocity;
    internal static string UnavailableReason { get; private set; }
    internal static string LastError { get; private set; }
    internal static bool IsHosting => state is SessionState.Starting or SessionState.Playing;
    internal static bool IsAvailable => UnavailableReason == null;
    internal static string Localize(string zh, string en) =>
        string.Equals(Language.ActiveCulture?.CultureInfo?.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase) ? zh : en;
    internal static string ConnectionHint()
    {
        string address = GetLocalIpv4Addresses();
        return Localize(
            $"房间已创建。加入地址：{(address.Length == 0 ? "本机局域网 IP" : address)}，端口 {Netplay.ListenPort}。",
            $"Room opened. Join address: {(address.Length == 0 ? "device LAN IP" : address)}, port {Netplay.ListenPort}.");
    }

    internal static string GetLocalIpv4Addresses()
    {
        var candidates = new List<(int Priority, string Address)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                int priority = nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet ? 0 : 1;
                foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
                {
                    IPAddress ip = uni.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
                        continue;
                    byte[] bytes = ip.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                        continue; // Skip APIPA link-local addresses.
                    string text = ip.ToString();
                    if (seen.Add(text))
                        candidates.Add((priority, text));
                }
            }
        }
        catch { }

        if (candidates.Count == 0)
        {
            try
            {
                foreach (IPAddress ip in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                    {
                        string text = ip.ToString();
                        if (seen.Add(text))
                            candidates.Add((2, text));
                    }
                }
            }
            catch { }
        }

        return string.Join(" / ", candidates.OrderBy(c => c.Priority).Select(c => c.Address));
    }

    internal static void Load(bool installMenuAndCommand = true)
    {
        if (hooks.Count > 0 && IsAvailable) return;
        if (!IsAvailable) DisposeHooks(); // Remove the error-only entry hooks before retrying.
        UnavailableReason = null;
        if (Main.dedServ)
            return;
        try
        {
            terminate = (Action<RemoteClient, string>)Method(typeof(RemoteClient), "SetPendingTermination", typeof(string))
                .CreateDelegate(typeof(Action<RemoteClient, string>));
            HostVisualPatches.Install(AddRoleHook);
            HostPlayerPatches.Install(AddRoleHook, AddILHook);
            HostNetworkPatches.Install(AddILHook);
            HostChatPatches.Install(AddHook);
            HostNetModulePatches.Install(AddHook, AddILHook);
            HostInteractionPatches.Install(AddHook);
            HostMenuPatches.Install(AddHook);
            if (installMenuAndCommand) {
                HostMenuPatches.InstallEntry(AddHook);
                HostCommandPatch.Install(AddHook);
            }
            AddHook(Method(typeof(Netplay), "UpdateInMainThread"), (VoidHook)UpdateNetwork);
            AddHook(Method(typeof(RemoteClient), "CheckSection", typeof(int), typeof(Vector2), typeof(int)), (SectionHook)CheckSection);
            Patcher.Log($"Integrated hosting ready; tML MVID={typeof(Main).Module.ModuleVersionId}, hooks={hooks.Count}.");
        }
        catch (Exception ex)
        {
            DisposeHooks();
            UnavailableReason = ex.Message;
            Patcher.Log("Integrated hosting disabled; hook installation was rolled back.", ex);
            if (!installMenuAndCommand) return;
            try
            {
                HostMenuPatches.InstallEntry(AddHook);
                HostCommandPatch.Install(AddHook);
            }
            catch (Exception fallbackError)
            {
                DisposeHooks();
                Patcher.Log("Could not install the hosting availability messages.", fallbackError);
            }
        }
    }

    internal static MethodInfo Method(Type type, string name, params Type[] arguments) =>
        type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance,
            null, arguments, null) ?? throw new MissingMethodException(type.FullName, name);
    // A mod can replace a role read or insert instructions with duplicate offsets.
    // Resolve all sites before writing any IL for this method.
    internal static bool TryFindRoleReads(ILContext il, (int Offset, int Role)[] sites, out Instruction[] reads)
    {
        reads = new Instruction[sites.Length];
        for (int i = 0; i < sites.Length; i++) {
            int offset = sites[i].Offset;
            var matches = il.Body.Instructions.Where(instruction => instruction.Offset == offset &&
                instruction.MatchLdsfld<Main>(nameof(Main.netMode))).Take(2).ToArray();
            if (matches.Length != 1) {
                Patcher.Log($"Skipping changed hosting adaptation: {il.Method.FullName} at IL_{offset:x4}.");
                return false;
            }
            reads[i] = matches[0];
        }
        return true;
    }
    private static void AddHook(MethodInfo target, Delegate hook) => hooks.Add(new Hook(target, hook));
    private static void AddILHook(MethodInfo target, ILContext.Manipulator patch)
    {
        // Strictly decreasing high priorities preserve registration order across multi-hook targets
        // (e.g. PatchReads before BroadcastStoredFields) while still running before no-config perf/mod ILHooks.
        int priority = nextILHookPriority--;
        hooks.Add(new ILHook(target, patch, new DetourConfig($"app.com.tmlpocket.hosting.il.{priority}", priority: priority)));
    }
    private static void AddRoleHook(MethodInfo target, ILContext.Manipulator patch) => hooks.Add(new ILHook(target, patch, roleReadOrder));
    private static void DisposeHooks()
    {
        foreach (IDisposable hook in hooks.AsEnumerable().Reverse())
            hook.Dispose();
        hooks.Clear();
    }

    internal static void Unload()
    {
        try { Shutdown(save: true); }
        finally
        {
            DisposeHooks();
            HostMenuPatches.Reset();
            UnavailableReason = null;
        }
    }

    internal static bool StartFromCurrentWorld(string password = "", int port = 7777, int? maxPlayers = null)
    {
        LastError = null;
        if (!IsAvailable || state != SessionState.Idle || Main.dedServ || Main.gameMenu ||
            Main.netMode != NetmodeID.SinglePlayer || Main.ActiveWorldFileData == null || Main.ActivePlayerFileData == null)
        {
            LastError = UnavailableReason ?? Localize("请先进入单人世界，或从多人游戏的创建房间入口启动。", "Enter a singleplayer world first, or launch from Multiplayer Host & Play.");
            return false;
        }
        if (port < 1 || port > ushort.MaxValue || Main.myPlayer < 0 || Main.myPlayer >= 255)
        {
            LastError = Localize("端口或本地玩家编号无效。", "Invalid port or local player slot.");
            return false;
        }

        snapshot = new Snapshot();
        hostSlot = Main.myPlayer;
        state = SessionState.Starting;
        try
        {
            // Bind before changing any world/player state; no half-started room on a busy port.
            transport = new HostTransport(port);
            Netplay.ListenPort = port;
            if (maxPlayers.HasValue) Main.maxNetPlayers = Math.Clamp(maxPlayers.Value, 1, 255);
            Netplay.ServerPassword = password ?? string.Empty;
            Netplay.ServerIP = IPAddress.Any;
            Netplay.UseUPNP = false;
            Netplay.Disconnect = false;
            Netplay.IsListening = true;
            Netplay.HasClients = false;
            int activeLimit = Math.Clamp(Main.maxNetPlayers, 1, 255);
            PrepareHostSlots(ref NetMessage.buffer, ref Netplay.Clients, hostSlot, activeLimit);
            clientsInitialized = true;
            RemoteClient hostClient = Netplay.Clients[hostSlot];
            hostClient.Socket = new LocalHostSocket(transport.CompleteSend);
            hostClient.State = 10;
            hostClient.IsActive = true; // Include the local host in join/name identity checks.
            hostClient.Name = Main.LocalPlayer.name;
            hostClient.IsAnnouncementCompleted = true;
            FillHostSections();
            Main.LocalPlayer.active = true;
            Array.Clear(Main.countsAsHostForGameplay);
            Main.countsAsHostForGameplay[hostSlot] = true;
            Main.clientPlayer = Main.LocalPlayer.clientClone();
            restoreBossChecklistRecords = BossChecklistHostRecords.Open();
            restoreModCompat = HostModCompat.Open();
            syncFrame = 0;
            lastPosition = Main.LocalPlayer.position;
            lastVelocity = Main.LocalPlayer.velocity;
            Main.netMode = NetmodeID.Server;
            Method(typeof(ModNet), "AssignNetIDs").Invoke(null, null);
            broadcasting = true;
            Netplay.StartBroadCasting();
            state = SessionState.Playing;
            Patcher.Log($"Integrated room opened on TCP {port}; host player {hostSlot}; one shared world.");
            return true;
        }
        catch (Exception ex)
        {
            LastError = Localize($"创建房间失败：{ex.GetBaseException().Message}", $"Failed to open room: {ex.GetBaseException().Message}");
            Patcher.Log("Integrated host startup failed.", ex);
            Shutdown(save: false);
            return false;
        }
    }

    internal static void Shutdown(bool save)
    {
        if (state is SessionState.Idle or SessionState.Stopping)
            return;
        state = SessionState.Stopping;
        Netplay.Disconnect = true;
        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception ex) { Patcher.Log("Error while closing room resource.", ex); }
        }
        try
        {
            Cleanup(() => transport?.Dispose());
            if (broadcasting)
            {
                Cleanup(Netplay.StopBroadCasting);
                broadcasting = false;
            }
            if (clientsInitialized && Netplay.Clients != null)
            {
                for (int i = 0; i < Netplay.Clients.Length; i++)
                {
                    RemoteClient client = Netplay.Clients[i];
                    if (client == null || i == hostSlot)
                        continue;
                    Cleanup(() => client.Socket?.Close());
                    ReleasePeerReadBuffer(client);
                    if (Main.player[i].active)
                    {
                        Main.player[i].active = false;
                        int disconnected = i;
                        Cleanup(() => Player.Hooks.PlayerDisconnect(disconnected));
                    }
                }
            }
            Cleanup(() => transport?.DrainCompletions());
        }
        finally
        {
            transport = null;
            Cleanup(() => restoreModCompat?.Invoke());
            restoreModCompat = null;
            Cleanup(() => restoreBossChecklistRecords?.Invoke());
            restoreBossChecklistRecords = null;
            snapshot.Restore(hostSlot, clientsInitialized);
            clientsInitialized = false;
            snapshot = null;
            state = SessionState.Idle;
        }
        Patcher.Log($"Room closed; singleplayer state restored; save={save}.");
        if (save)
        {
            Player.SavePlayer(Main.ActivePlayerFileData);
            WorldFile.SaveWorld();
        }
    }

    private static void UpdateNetwork(VoidOrig orig)
    {
        if (!IsHosting) { orig(); return; }
        if (Main.gameMenu)
            return;
        try
        {
            transport.DrainCompletions();
            while (transport.TryAccept(out ISocket socket))
            {
                int slot = -1;
                for (int i = 0; i < Math.Min(255, Main.maxNetPlayers); i++)
                    if (i != hostSlot && !Netplay.Clients[i].IsConnected() && !Netplay.Clients[i].IsActive && !Netplay.Clients[i].PendingTermination) { slot = i; break; }
                if (slot < 0) { socket.Close(); continue; }
                AttachAcceptedPeer(NetMessage.buffer, Netplay.Clients, slot, socket);
            }
            int connected = 0;
            for (int i = 0; i < 256; i++)
            {
                if (i == hostSlot)
                    continue;
                RemoteClient client = Netplay.Clients[i];
                if (client.PendingTermination)
                {
                    // There is no parser worker to wait for; this game thread owns
                    // both parsing and cleanup, including failed reads with no bytes.
                    client.PendingTerminationApproved = true;
                    {
                        client.State = 0;
                        NetMessage.SyncDisconnectedPlayer(i);
                        client.Reset();
                        ReleasePeerReadBuffer(client);
                        NetMessage.buffer[i]?.Reset();
                        Main.countsAsHostForGameplay[i] = false;
                    }
                    continue;
                }
                else if (client.IsConnected())
                {
                    try
                    {
                        client.Update();
                        connected++;
                    }
                    catch (Exception peerEx)
                    {
                        Patcher.Log($"Peer {i} update failed; disconnecting peer.", peerEx);
                        terminate(client, "Connection error");
                        client.PendingTerminationApproved = true;
                        NetMessage.buffer[i]?.Reset();
                        continue;
                    }
                }
                else if (client.IsActive)
                {
                    terminate(client, "Connection lost");
                    client.PendingTerminationApproved = true;
                    continue;
                }
                else if (client.Socket != null || client.ReadBuffer != null || client.State != 0)
                {
                    // Peer disconnected before completing handshake (IsActive is still false);
                    // reclaim its socket and 64 KiB read buffer immediately.
                    try { client.Socket?.Close(); } catch { }
                    client.State = 0;
                    client.Reset();
                    ReleasePeerReadBuffer(client);
                    NetMessage.buffer[i]?.Reset();
                    Main.countsAsHostForGameplay[i] = false;
                    continue;
                }
                if (NetMessage.buffer[i]?.checkBytes == true)
                {
                    try
                    {
                        NetMessage.CheckBytes(i);
                    }
                    catch (Exception packetEx)
                    {
                        Patcher.Log($"Peer {i} packet processing failed; disconnecting peer.", packetEx);
                        terminate(client, "Packet error");
                        client.PendingTerminationApproved = true;
                        NetMessage.buffer[i]?.Reset();
                    }
                }
            }
            Netplay.HasClients = connected > 0;
            syncFrame++;
            Player host = Main.LocalPlayer;
            if (syncFrame % 120 == 0 || (syncFrame % 3 == 0 && (host.position != lastPosition || host.velocity != lastVelocity)))
            {
                NetMessage.SendData(MessageID.PlayerControls, -1, hostSlot, null, hostSlot);
                lastPosition = host.position;
                lastVelocity = host.velocity;
            }
            // Server Update leaves reservations of active players alone. Run the
            // client owner reassessment only for the integrated local player.
            for (int i = 0; i < Main.maxItems; i++)
                if (Main.item[i].active && Main.item[i].playerIndexTheItemIsReservedFor == hostSlot)
                    Main.item[i].FindOwner(i);
        }
        catch (Exception ex)
        {
            Patcher.Log("Room networking failed; returning to singleplayer.", ex);
            Shutdown(save: false);
            Main.NewText(Localize($"房间已关闭：{ex.GetBaseException().Message}", $"Room closed: {ex.GetBaseException().Message}"), Color.OrangeRed);
        }
    }

    internal static void PrepareHostSlots(
        ref MessageBuffer[] buffers,
        ref RemoteClient[] clients,
        int hostSlotIndex,
        int maxPlayerSlots,
        Action<RemoteClient> resetClient = null)
    {
        Action<RemoteClient> doReset = resetClient ?? (static c => c.Reset());
        int activeLimit = Math.Clamp(maxPlayerSlots, 1, 255);
        if (buffers == null || buffers.Length < 257)
            buffers = new MessageBuffer[257];
        for (int i = 0; i < 257; i++)
        {
            bool needed = i < activeLimit || i == hostSlotIndex || i == 256;
            MessageBuffer existing = buffers[i];
            if (existing != null)
            {
                existing.whoAmI = i;
                if (needed || IsBufferDirty(existing))
                    existing.Reset();
            }
            else if (needed)
            {
                buffers[i] = new MessageBuffer { whoAmI = i };
            }
        }

        if (clients == null || clients.Length < 256)
            clients = new RemoteClient[256];
        for (int i = 0; i < 256; i++)
        {
            // Id must precede Reset; otherwise every Reset replaces player zero.
            RemoteClient client = clients[i] ??= new RemoteClient();
            client.Id = i;
            client.ReadBuffer = null;
            if (i != hostSlotIndex)
            {
                bool hasState = client.IsActive || client.State != 0 || client.PendingTermination || client.Socket != null;
                if (buffers[i] != null || hasState)
                {
                    buffers[i] ??= new MessageBuffer { whoAmI = i };
                    doReset(client);
                }
                ReleasePeerReadBuffer(client);
            }
        }
    }

    internal static void AttachAcceptedPeer(
        MessageBuffer[] buffers,
        RemoteClient[] clients,
        int slot,
        ISocket socket,
        Action<RemoteClient> resetClient = null)
    {
        MessageBuffer buf = buffers[slot] ??= new MessageBuffer { whoAmI = slot };
        buf.whoAmI = slot;
        RemoteClient peer = clients[slot];
        (resetClient ?? (static c => c.Reset()))(peer);
        peer.ReadBuffer = new byte[ushort.MaxValue];
        peer.Socket = socket;
    }

    internal static void ReleasePeerReadBuffer(RemoteClient client)
    {
        if (client == null)
            return;
        client.ReadBuffer = null;
        client.Socket = null;
    }

    private static bool IsBufferDirty(MessageBuffer buffer) =>
        buffer.totalData != 0 || buffer.checkBytes || buffer.writeLocked || buffer.broadcast;

    private static void FillHostSections()
    {
        bool[,] sections = Netplay.Clients[hostSlot].TileSections;
        for (int x = 0; x < sections.GetLength(0); x++)
            for (int y = 0; y < sections.GetLength(1); y++)
                sections[x, y] = true;
    }
    private static void CheckSection(SectionOrig orig, int playerIndex, Vector2 position, int fluff)
    {
        if (IsHosting && playerIndex == hostSlot) { FillHostSections(); return; }
        orig(playerIndex, position, fluff);
    }

    private sealed class Snapshot
    {
        private readonly Player[] players = (Player[])Main.player.Clone();
        private readonly Player clientPlayer = Main.clientPlayer;
        private readonly int localPlayer = Main.myPlayer;
        private readonly int mode = Main.netMode;
        private readonly int playerLimit = Main.maxNetPlayers;
        private readonly bool dedicated = Main.dedServ;
        private readonly bool disconnect = Netplay.Disconnect;
        private readonly bool listening = Netplay.IsListening;
        private readonly bool hasClients = Netplay.HasClients;
        private readonly bool upnp = Netplay.UseUPNP;
        private readonly int port = Netplay.ListenPort;
        private readonly string password = Netplay.ServerPassword;
        private readonly IPAddress ip = Netplay.ServerIP;
        private readonly bool[] hostFlags = (bool[])Main.countsAsHostForGameplay.Clone();
        private readonly object netMods = NetworkMods.GetValue(null);
        private readonly (Mod Mod, object ID)[] modIDs = ModLoader.Mods.Select(mod => (mod, ModNetworkID.GetValue(mod))).ToArray();
        internal void Restore(int hostSlotIndex, bool resetClients)
        {
            if (resetClients && Netplay.Clients != null)
            {
                for (int i = 0; i < Netplay.Clients.Length; i++)
                {
                    RemoteClient client = Netplay.Clients[i];
                    if (client == null)
                        continue;
                    if (i == hostSlotIndex || client.IsActive || client.State != 0 || client.PendingTermination || client.Socket != null || client.ReadBuffer != null)
                    {
                        client.Socket = null;
                        client.ReadBuffer = null;
                        client.IsActive = false;
                        client.State = 0;
                        client.PendingTerminationApproved = false;
                    }
                }
            }
            if (NetMessage.buffer != null)
            {
                for (int i = 0; i < NetMessage.buffer.Length; i++)
                {
                    MessageBuffer buf = NetMessage.buffer[i];
                    if (buf != null && IsBufferDirty(buf))
                        buf.Reset();
                }
            }
            Array.Copy(players, Main.player, players.Length);
            Main.clientPlayer = clientPlayer;
            Main.myPlayer = localPlayer;
            Main.netMode = mode;
            Main.maxNetPlayers = playerLimit;
            Main.dedServ = dedicated;
            Netplay.Disconnect = disconnect;
            Netplay.IsListening = listening;
            Netplay.HasClients = hasClients;
            Netplay.UseUPNP = upnp;
            Netplay.ListenPort = port;
            Netplay.ServerPassword = password;
            Netplay.ServerIP = ip;
            Array.Copy(hostFlags, Main.countsAsHostForGameplay, hostFlags.Length);
            NetworkMods.SetValue(null, netMods);
            foreach (var (mod, id) in modIDs)
                ModNetworkID.SetValue(mod, id);
        }
    }
}
