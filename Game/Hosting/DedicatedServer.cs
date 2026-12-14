using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using MobileLauncher.Bootstrap.Compatibility;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Localization;

namespace MobileLauncher.Patches.Hosting;

internal static class DedicatedServer
{
    private static readonly FieldInfo LocalServer = typeof(Main).GetField("tServer",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingFieldException(typeof(Main).FullName, "tServer");

    [DllImport("main", EntryPoint = "tml_pocket_bridge_start_dedicated_server")]
    private static extern int StartService([MarshalAs(UnmanagedType.LPUTF8Str)] string arguments);

    // tML's cancellable waiting screen, before the TCP client owns the menu.
    private const int WaitingMenu = 882;
    private static string pendingStartup;
    private static string StartupFile(string id) =>
        Path.Combine(Environment.GetEnvironmentVariable("TML_ANDROID_CACHE")!, "host-" + id);

    private delegate void Submit(Action<Main> original, Main self);

    internal static IDisposable Install() =>
        new Hook(HostSession.Method(typeof(Main), "OnSubmitServerPassword"), (Submit)((_, _) => StartRoom()));

    internal static void StartRoom()
    {
        try
        {
            if (pendingStartup != null && Main.menuMode == WaitingMenu) return;
            var args = new List<string> {
                "-server", "-autoshutdown", "-noupnp", "-password", Main.ConvertToSafeArgument(Netplay.ServerPassword ?? ""),
                "-lang", Language.ActiveCulture.LegacyId.ToString(CultureInfo.InvariantCulture),
                Main.ActiveWorldFileData.IsCloudSave ? "-cloudworld" : "-world", Main.worldPathName,
                "-worldrollbackstokeep", Main.WorldRollingBackupsCountToKeep.ToString(CultureInfo.InvariantCulture),
                "-port", Netplay.ListenPort.ToString(CultureInfo.InvariantCulture),
                "-modpath", Program.LaunchParameters.GetValueOrDefault("-modpath") ?? Path.Combine(Main.SavePath, "Mods")
            };
            foreach (var option in new[] { "-tmlsavedirectory", "-savedirectory", "-loadlib" })
                if (Program.LaunchParameters.TryGetValue(option, out var value)) args.AddRange([option, value]);

            if (AppContext.GetData("tMLPocket.HostMaxPlayers") is int limit)
                args.AddRange(["-maxplayers", limit.ToString(CultureInfo.InvariantCulture)]);
            string id = Guid.NewGuid().ToString("N");
            string request = JsonSerializer.Serialize(new { id, args });
            File.WriteAllBytes(StartupFile(id), []);
            pendingStartup = id;
            Main.statusText = Lang.menu[8].Value;
            Main.menuMode = WaitingMenu;
            _ = AwaitListener(id, request);
        }
        catch (Exception error)
        {
            Patcher.Log("Dedicated server launch failed.", error);
            Utils.ShowFancyErrorMessage(error.Message, 0);
        }
    }

    private static async Task AwaitListener(string id, string request)
    {
        string path = StartupFile(id);
        bool connected = false;
        Process server = null;
        try
        {
            var elapsed = Stopwatch.StartNew();
            string stage = Lang.menu[8].Value;
            int pid = await Task.Run(() => StartService(request)).ConfigureAwait(false);
            if (pid <= 0) throw new InvalidOperationException(HostSession.Localize("无法启动服务器。若刚刚关闭房间，请稍后重试。", "Failed to start server. If you just closed a room, wait a moment and try again."));
            server = Process.GetProcessById(pid);
            while (true)
            {
                var signal = File.ReadAllBytes(path);
                if (signal.Length > 0 && signal[0] == 0)
                    throw new IOException(HostSession.Localize("服务器无法监听所选端口，请更换端口后重试。", "Server could not listen on the selected port. Try a different port."));
                if (server.HasExited) throw new IOException(HostSession.Localize("服务器在连接前退出，请查看 dotnet-server.log。", "Server exited before connecting. Check dotnet-server.log."));
                if (signal.Length == 0 && File.Exists(path + ".progress"))
                    stage = File.ReadAllText(path + ".progress");
                if (elapsed.Elapsed >= TimeSpan.FromMinutes(5))
                    throw new TimeoutException(HostSession.Localize("等待服务器监听超时，请检查世界、已启用的模组及 dotnet-server.log。", "Timed out waiting for server startup. Check the world, enabled mods, and dotnet-server.log."));
                bool waiting = await Main.RunOnMainThread(() => {
                    if (pendingStartup != id || !Main.gameMenu || Main.menuMode != WaitingMenu) return false;
                    if (signal.Length == 0)
                    {
                        Main.statusText = $"{stage} ({(int)elapsed.Elapsed.TotalSeconds}s)";
                        return true;
                    }
                    try
                    {
                        LocalServer.SetValue(null, server);
                        Netplay.SetRemoteIP("127.0.0.1");
                        Main.autoPass = true;
                        Main.menuMode = 14;
                        Netplay.StartTcpClient();
                        connected = true;
                    }
                    catch (Exception error)
                    {
                        LocalServer.SetValue(null, null);
                        Patcher.Log("Could not start local client.", error);
                        Utils.ShowFancyErrorMessage(error.Message, 0);
                    }
                    return false;
                }).ConfigureAwait(false);
                if (!waiting) break;
                await Task.Delay(350).ConfigureAwait(false);
            }
            if (connected)
            {
                // tML owns cancellation and mod/password prompts after the handoff.
                while (!server.HasExited)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (await Main.RunOnMainThread(() => !Main.gameMenu || LocalServer.GetValue(null) != server))
                        return;
                }
                await Main.RunOnMainThread(() => {
                    if (LocalServer.GetValue(null) != server || !Main.gameMenu || Main.menuMode != 14) return;
                    LocalServer.SetValue(null, null);
                    Netplay.Disconnect = true;
                    Utils.ShowFancyErrorMessage(HostSession.Localize("连接世界前服务器已退出，请查看 dotnet-server.log。", "Server exited before entering the world. Check dotnet-server.log."), 0);
                });
            }
        }
        catch (Exception error)
        {
            Patcher.Log("Dedicated server startup failed.", error);
            await Main.RunOnMainThread(() => {
                if (pendingStartup == id && Main.gameMenu && Main.menuMode == WaitingMenu)
                    Utils.ShowFancyErrorMessage(error.Message, 0);
            });
        }
        finally
        {
            if (!connected) File.Delete(path);
            File.Delete(path + ".progress");
            Main.QueueMainThreadAction(() => { if (pendingStartup == id) pendingStartup = null; });
        }
    }

    internal static void InstallLoadProgress(List<IDisposable> hooks)
    {
        string id = Environment.GetEnvironmentVariable("TML_SERVER_STARTUP_ID");
        if (!Guid.TryParseExact(id, "N", out _)) return;
        string path = StartupFile(id);
        var method = typeof(Main).Assembly.GetType("Terraria.ModLoader.UI.UILoadMods")?
            .GetMethod("SetProgressText", BindingFlags.NonPublic | BindingFlags.Instance, null,
                [typeof(string), typeof(string)], null);
        if (method == null) return;
        try
        {
            hooks.Add(new RuntimeMethodHook(method, (args, next) =>
            {
                var result = next();
                try
                {
                    if (new FileInfo(path) is { Exists: true, Length: 0 } && args[1] is string text)
                    {
                        string message = text.ReplaceLineEndings(" ");
                        File.WriteAllText(path + ".progress.tmp", message);
                        File.Move(path + ".progress.tmp", path + ".progress", overwrite: true);
                        if (!File.Exists(path)) File.Delete(path + ".progress");
                    }
                }
                catch (IOException) { /* Progress is advisory. */ }
                return result;
            }));
        }
        catch (Exception error) { Patcher.Log("Server loading progress unavailable.", error); }
    }

    internal static IDisposable InstallServerListener()
    {
        string id = Environment.GetEnvironmentVariable("TML_SERVER_STARTUP_ID");
        string path = Guid.TryParseExact(id, "N", out _) ? StartupFile(id) : null;
        _ = WatchOwner(path);
        bool published = false;
        return new Hook(HostSession.Method(typeof(Netplay), "StartListening"),
            (Func<Func<bool>, bool>)(original => {
                bool listening = original();
                if (path != null && !published)
                {
                    try
                    {
                        using var signal = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                        signal.WriteByte(listening ? (byte)1 : (byte)0);
                        published = true;
                    }
                    catch (FileNotFoundException) { Netplay.Disconnect = true; }
                }
                return listening;
            }));
    }

    private static async Task WatchOwner(string path)
    {
        while (true)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            if (Netplay.HasClients) path = null; // A connected room follows tML's normal disconnect lifecycle.
            if (Environment.GetEnvironmentVariable("TML_SERVER_OWNER_EXITED") == "1" ||
                (path != null && !File.Exists(path)))
                Netplay.Disconnect = true;
        }
    }
}
