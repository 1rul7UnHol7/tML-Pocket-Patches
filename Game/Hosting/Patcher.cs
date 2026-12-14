using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Hosting;

public static class Patcher
{
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);
    private static readonly List<IDisposable> bootstrapHooks = new();
    private static bool defaultIntegrated;

    internal static bool CanStartIntegrated() => bootstrapHooks.Count > 0 && !Main.dedServ;

    internal static void StartIntegrated()
    {
        if (!CanStartIntegrated()) throw new InvalidOperationException(HostSession.UnavailableReason ?? "Integrated hosting is unavailable.");
        HostSession.Load(defaultIntegrated);
        if (!HostSession.IsAvailable) throw new InvalidOperationException(HostSession.UnavailableReason);
        HostMenuPatches.CreateRoom();
    }

    internal static void Log(string message, Exception error = null) =>
        Console.WriteLine($"[MobileServerPatch] {message}{(error == null ? "" : Environment.NewLine + error)}");

    public static int Initialize(IntPtr arg, int sizeBytes)
    {
        if (bootstrapHooks.Count > 0) return 0;
        defaultIntegrated = (Environment.GetEnvironmentVariable("TML_MOBILE_PATCHES") ?? "").Split(',').Contains("mobile-hosting");
        try
        {
            bootstrapHooks.Add(new Hook(HostSession.Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)LoadContent));
            bootstrapHooks.Add(new Hook(HostSession.Method(typeof(ModLoader), "Unload"), (UnloadHook)UnloadMods));
            Log("Lifecycle hooks ready (0.1.0); hosting starts only from the menu or /mobilehost.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Log("Bootstrap installation failed; rolled back.", ex);
            return -1;
        }
    }

    private static void LoadContent(LoadOrig orig, CancellationToken token)
    {
        OnGameThread(HostSession.Unload);
        if (Main.dedServ)
        {
            Log("Dedicated server: integrated host skipped.");
            orig(token);
            return;
        }

        try
        {
            if (defaultIntegrated) OnGameThread(() => HostSession.Load());
            orig(token);
        }
        catch
        {
            OnGameThread(HostSession.Unload);
            throw;
        }
    }

    private static bool UnloadMods(UnloadOrig orig)
    {
        OnGameThread(HostSession.Unload);
        return orig();
    }

    // ModContent.Load runs on a worker while the game loop still calls the methods we patch.
    private static void OnGameThread(Action action)
    {
        if (Main.dedServ || Program.IsMainThread || Main.instance == null)
        {
            action();
            return;
        }

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Main.QueueMainThreadAction(() =>
        {
            try { action(); completed.SetResult(); }
            catch (Exception error) { completed.SetException(error); }
        });
        completed.Task.GetAwaiter().GetResult();
    }

    // Used for rollback and by the real-runtime harness to verify hook ownership.
    internal static void Shutdown()
    {
        try { HostSession.Unload(); }
        finally
        {
            foreach (IDisposable hook in bootstrapHooks.AsEnumerable().Reverse()) hook.Dispose();
            bootstrapHooks.Clear();
        }
    }
}
