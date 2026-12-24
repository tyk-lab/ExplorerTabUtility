using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using ExplorerTabUtility.Managers;

namespace ExplorerTabUtility.Helpers;

internal sealed class DesktopCommandPipe : IDisposable
{
    private const int TimeoutMilliseconds = 1500;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _listener;

    public DesktopCommandPipe(Action<DesktopCommand> receive) : this(GetPipeName(), receive) { }

    internal DesktopCommandPipe(string name, Action<DesktopCommand> receive)
    {
        _listener = Task.Run(() => Listen(name, receive, _stop.Token));
    }

    private static string GetPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return $"{Constants.AppName}.DesktopCommands.{identity.User!.Value}.{process.SessionId}";
    }

    public static bool Forward(DesktopCommand command) => Forward(GetPipeName(), command);

    internal static bool Forward(string name, DesktopCommand command)
    {
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            client.Connect(TimeoutMilliseconds);
            client.WriteByte((byte)command);
            var acknowledgement = new byte[1];
            var read = client.ReadAsync(acknowledgement, 0, 1);
            if (!read.Wait(TimeoutMilliseconds) || read.Result != 1 || acknowledgement[0] != (byte)command)
                return false;

            client.WriteByte(0);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or AggregateException)
        {
            FailureLog.Write(nameof(Forward), ex);
            return false;
        }
    }

    private static NamedPipeServerStream CreateServer(string name)
    {
#if NET
        return new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#else
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        return new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
#endif
    }

    private static async Task Listen(string name, Action<DesktopCommand> receive, CancellationToken stop)
    {
        try
        {
            using var server = CreateServer(name);
            while (!stop.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(stop);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeoutMilliseconds);
                    var input = new byte[1];
                    if (await server.ReadAsync(input, 0, 1, timeout.Token) == 1 &&
                        DesktopCommands.IsValid((DesktopCommand)input[0]))
                    {
                        receive((DesktopCommand)input[0]);
                        await server.WriteAsync(input, 0, 1, timeout.Token);
                        // Let the client consume the reply before Disconnect discards unread data.
                        if (await server.ReadAsync(input, 0, 1, timeout.Token) != 1)
                            continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // A disconnected or idle client does not stop the listener.
                }
                finally
                {
                    server.Disconnect();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            FailureLog.Write(nameof(DesktopCommandPipe), ex);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _ = _listener.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
