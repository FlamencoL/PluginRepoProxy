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

        // Tie our lifetime to the game: holding a handle avoids being fooled by PID reuse.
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
            _ = parent.WaitForExitAsync().ContinueWith(_ =>
            {
                Log.Write("parent process exited, shutting down");
                cts.Cancel();
                listener.Stop();
            }, TaskScheduler.Default);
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
