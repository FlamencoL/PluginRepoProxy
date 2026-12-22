using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PluginRepoProxy.Relay;

/// <summary>
/// Usage: PluginRepoProxy.Relay.exe --port 47891 [--parent PID] [--log PATH]
///
/// Exit codes: 0 normal, 1 bad arguments, 2 port unavailable, 3 parent process already gone.
/// </summary>
internal static class Program
{
    public const string Name = "PluginRepoProxy.Relay";

    public static string Version { get; } =
        typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

    private static async Task<int> Main(string[] args)
    {
        if (!TryParseArgs(args, out var port, out var parentPid, out var logPath))
            return 1;

        Log.Init(logPath);
        Log.Write($"{Name} {Version} starting, pid={Environment.ProcessId}, port={port}, parent={parentPid?.ToString() ?? "-"}");

        using var cts = new CancellationTokenSource();

        // Tie our lifetime to the game (see WaitForParentExitAsync).
        Process? parent = null;
        if (parentPid is { } pid)
        {
            try
            {
                parent = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                Log.Write($"parent process {pid} not found, exiting");
                return 3;
            }
        }

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Server.ExclusiveAddressUse = true;
        try
        {
            listener.Start(backlog: 64);
        }
        catch (SocketException ex)
        {
            Log.Write($"cannot listen on 127.0.0.1:{port}: {ex.SocketErrorCode} {ex.Message}");
            return 2;
        }

        if (parent != null)
        {
            _ = Task.Run(async () =>
            {
                await WaitForParentExitAsync(parent);
                Log.Write("parent process exited, shutting down");
                cts.Cancel();
                listener.Stop();
            });
        }

        Log.Write($"listening on 127.0.0.1:{port}");
        var server = new RelayServer(cts.Token);

        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                Log.Write($"accept failed: {ex.SocketErrorCode}");
                continue;
            }

            _ = server.HandleAsync(client);
        }

        Log.Write("stopped");
        return 0;
    }

    /// <summary>
    /// Waits for the game to exit. Opening the game's process handle can be denied (game running as
    /// administrator while we are not, or security software protecting it), and .NET then reports
    /// the process as exited at once, or throws. Neither is trusted: after the wait ends the process
    /// list is checked, which needs no handle, and if the game is still there we poll it instead.
    /// The process name is compared too, so a reused PID is not mistaken for the game.
    /// </summary>
    private static async Task WaitForParentExitAsync(Process parent)
    {
        var pid = parent.Id;
        string name;
        try
        {
            name = parent.ProcessName;
        }
        catch (InvalidOperationException)
        {
            return; // already gone
        }

        try
        {
            await parent.WaitForExitAsync();
        }
        catch (Exception ex)
        {
            Log.Write($"cannot wait on parent process {pid}: {ex.GetType().Name}: {ex.Message}");
        }

        if (!IsRunning(pid, name))
            return;

        Log.Write($"parent process {pid} still running but its handle cannot be waited on; checking every 5 s instead");
        while (IsRunning(pid, name))
            await Task.Delay(TimeSpan.FromSeconds(5));
    }

    private static bool IsRunning(int pid, string name)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false; // no process with that id
        }
        catch (InvalidOperationException)
        {
            return false; // exited between lookup and name read
        }
    }

    private static bool TryParseArgs(string[] args, out int port, out int? parentPid, out string? logPath)
    {
        port = 0;
        parentPid = null;
        logPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--port" when int.TryParse(value, out var p) && p is > 0 and < 65536:
                    port = p;
                    i++;
                    break;
                case "--parent" when int.TryParse(value, out var pp) && pp > 0:
                    parentPid = pp;
                    i++;
                    break;
                case "--log" when !string.IsNullOrWhiteSpace(value):
                    logPath = value;
                    i++;
                    break;
                default:
                    return false;
            }
        }

        return port != 0;
    }
}
