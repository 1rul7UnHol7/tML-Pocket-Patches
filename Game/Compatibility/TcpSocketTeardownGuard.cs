using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using MonoMod.RuntimeDetour;
using Terraria.Net.Sockets;

namespace MobileLauncher.Patches.Compatibility;

/// <summary>
/// Prevents unobserved <see cref="Task"/> exceptions and warning spam when Android suspends or aborts
/// a <see cref="TcpSocket"/> connection during backgrounding or network teardown.
/// </summary>
internal static class TcpSocketTeardownGuard
{
    private delegate void AsyncSendOrig(TcpSocket self, byte[] data, int offset, int size, SocketSendCallback callback, object state);
    private delegate void AsyncSendHook(AsyncSendOrig orig, TcpSocket self, byte[] data, int offset, int size, SocketSendCallback callback, object state);
    private delegate void SendCallbackOrig(TcpSocket self, IAsyncResult result);
    private delegate void SendCallbackHook(SendCallbackOrig orig, TcpSocket self, IAsyncResult result);

    private static readonly FieldInfo? ConnectionField =
        typeof(TcpSocket).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static void Install(List<IDisposable> hooks)
    {
        EventHandler<UnobservedTaskExceptionEventArgs> unobservedHandler = OnUnobservedTaskException;
        TaskScheduler.UnobservedTaskException += unobservedHandler;
        hooks.Add(new Performance.PerfFixes.AssetMemoryPatch.CallbackDisposable(
            () => TaskScheduler.UnobservedTaskException -= unobservedHandler));

        try
        {
            MethodInfo? asyncSend = FindExplicitInterfaceMethod(typeof(TcpSocket), typeof(ISocket), nameof(ISocket.AsyncSend));
            if (asyncSend is not null)
            {
                hooks.Add(new Hook(
                    asyncSend,
                    (AsyncSendHook)OnAsyncSend,
                    new DetourConfig("app.com.tmlpocket.compat.tcpsocket.asyncsend", priority: 900)));
            }

            MethodInfo? sendCallback = typeof(TcpSocket).GetMethod(
                "SendCallback",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(IAsyncResult) },
                null);
            if (sendCallback is not null)
            {
                hooks.Add(new Hook(
                    sendCallback,
                    (SendCallbackHook)OnSendCallback,
                    new DetourConfig("app.com.tmlpocket.compat.tcpsocket.sendcallback", priority: 900)));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePatches] TcpSocket teardown guard hook skipped: {ex.Message}");
        }
    }

    internal static bool IsExpectedSocketTeardownException(Exception? exception)
    {
        if (exception is null)
        {
            return false;
        }

        if (exception is AggregateException aggregate)
        {
            AggregateException flattened = aggregate.Flatten();
            if (flattened.InnerExceptions.Count == 0)
            {
                return false;
            }

            foreach (Exception inner in flattened.InnerExceptions)
            {
                if (!IsExpectedSocketTeardownLeaf(inner))
                {
                    return false;
                }
            }

            return true;
        }

        return IsExpectedSocketTeardownLeaf(exception);
    }

    private static bool IsExpectedSocketTeardownLeaf(Exception exception) =>
        exception is SocketException or ObjectDisposedException ||
        (exception is IOException io && io.InnerException is SocketException or ObjectDisposedException);

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        if (IsExpectedSocketTeardownException(e.Exception))
        {
            e.SetObserved();
        }
    }

    private static void OnAsyncSend(
        AsyncSendOrig orig,
        TcpSocket self,
        byte[] data,
        int offset,
        int size,
        SocketSendCallback callback,
        object state)
    {
        if (!IsSocketConnected(self))
        {
            return;
        }

        try
        {
            orig(self, data, offset, size, callback, state);
        }
        catch (Exception ex) when (IsExpectedSocketTeardownException(ex))
        {
            SafeClose(self);
        }
    }

    private static void OnSendCallback(SendCallbackOrig orig, TcpSocket self, IAsyncResult result)
    {
        bool wasConnected = IsSocketConnected(self);
        orig(self, result);
        if (!wasConnected)
        {
            // Stock TcpSocket.SendCallback skips EndWrite when !_connection.Connected,
            // leaving Stream.BeginWrite's backing Task faulted and unobserved until finalization.
            ObserveAsyncResult(result);
        }
    }

    internal static void ObserveAsyncResult(IAsyncResult? result)
    {
        if (result is null)
        {
            return;
        }

        if (result is Task task)
        {
            if (task.IsFaulted)
            {
                _ = task.Exception;
            }
            return;
        }

        try
        {
            TaskToAsyncResult.End(result);
        }
        catch
        {
            // Observing a faulted or already-ended IAsyncResult is expected during teardown.
        }
    }

    private static bool IsSocketConnected(TcpSocket socket)
    {
        try
        {
            if (ConnectionField?.GetValue(socket) is TcpClient client)
            {
                return client.Connected;
            }

            return ((ISocket)socket).IsConnected();
        }
        catch
        {
            return false;
        }
    }

    private static void SafeClose(TcpSocket socket)
    {
        try
        {
            ((ISocket)socket).Close();
        }
        catch
        {
        }
    }

    private static MethodInfo? FindExplicitInterfaceMethod(Type targetType, Type interfaceType, string methodName)
    {
        InterfaceMapping map = targetType.GetInterfaceMap(interfaceType);
        for (int i = 0; i < map.InterfaceMethods.Length; i++)
        {
            if (map.InterfaceMethods[i].Name == methodName)
            {
                return map.TargetMethods[i];
            }
        }

        return null;
    }
}
