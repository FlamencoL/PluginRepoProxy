using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;

namespace PluginRepoProxy.Relay;

public enum RelayState
{
    Stopped,
    Starting,
    Running,
    Failed,
}

/// <summary>
/// Starts, health-checks and stops the bundled relay process (relay\PluginRepoProxy.Relay.exe).
///
/// The relay must not run inside the game process: the accelerator captures connections per
/// process. Launching it directly makes it a child of the game, which some accelerators also
/// capture, so by default it is started through WMI (Win32_Process.Create), giving it a parent
/// outside the game's process tree.
/// </summary>
internal sealed class RelayManager : IDisposable
{
    public const string ProcessName = "PluginRepoProxy.Relay";

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AliveCheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(6);

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly string exePath;
    private readonly string expectedVersion;
    private readonly HttpClient health;

    private Task? startTask;
    private DateTime nextAttempt = DateTime.MinValue;
    private DateTime nextAliveCheck = DateTime.MinValue;

    public RelayManager(Configuration config, string pluginDirectory, string configDirectory, IPluginLog log)
    {
        this.config = config;
        this.log = log;
        exePath = Path.Combine(pluginDirectory, "relay", ProcessName + ".exe");
        LogPath = Path.Combine(configDirectory, "relay.log");
        expectedVersion = typeof(RelayManager).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

        health = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(1),
        })
        {
            Timeout = TimeSpan.FromSeconds(2),
        };
    }

    public RelayState State { get; private set; } = RelayState.Stopped;

    public bool IsRunning => State == RelayState.Running;

    public int? Pid { get; private set; }

    public int? Port { get; private set; }

    public RelayLaunchMode? LaunchedWith { get; private set; }

    /// <summary>True if we adopted a relay that was already running (e.g. after a plugin reload).</summary>
    public bool Adopted { get; private set; }

    public string? LastError { get; private set; }

    public string LogPath { get; }

    /// <summary>Called every framework tick. Starts or stops the relay as needed, off the main thread.</summary>
    public void Tick(bool wanted)
    {
        if (startTask is { IsCompleted: false })
            return;

        if (!wanted)
        {
            if (State != RelayState.Stopped)
                Stop();
            return;
        }

        var now = DateTime.UtcNow;

        if (State == RelayState.Running)
        {
            // Settings changed under a running relay: restart it with the new ones.
            if (Port != config.RelayPort || LaunchedWith is { } m && !Adopted && m != config.RelayLaunch)
            {
                Stop();
                nextAttempt = DateTime.MinValue;
                return;
            }

            if (now >= nextAliveCheck)
            {
                nextAliveCheck = now + AliveCheckInterval;
                if (Pid is not { } pid || !IsRelayProcess(pid))
                {
                    log.Warning("[PluginRepoProxy] 中转程序已退出，准备重新启动");
                    State = RelayState.Failed;
                    LastError = "中转程序已退出";
                    Pid = null;
                    nextAttempt = now;
                }
            }

            return;
        }

        if (now < nextAttempt)
            return;

        startTask = Task.Run(StartAsync);
    }

    /// <summary>Stops the relay and starts it again on the next tick.</summary>
    public void Restart()
    {
        if (startTask is { IsCompleted: false })
            return;
        Stop();
        nextAttempt = DateTime.MinValue;
    }

    public void Stop()
    {
        if (Pid is { } pid)
        {
            KillRelay(pid);
            log.Information($"[PluginRepoProxy] 已停止中转程序 (pid {pid})");
        }

        Pid = null;
        Port = null;
        LaunchedWith = null;
        Adopted = false;
        State = RelayState.Stopped;
    }

    public void Dispose()
    {
        try
        {
            startTask?.Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // start failures are already recorded
        }

        Stop();
        health.Dispose();
    }

    private async Task StartAsync()
    {
        State = RelayState.Starting;
        var port = config.RelayPort;
        var mode = config.RelayLaunch;

        try
        {
            // A relay may survive a plugin reload: reuse it if it is ours and current.
            var existing = await QueryHealthAsync(port);
            if (existing is { } e)
            {
                if (e.Version == expectedVersion)
                {
                    SetRunning(e.Pid, port, launchedWith: null, adopted: true);
                    log.Information($"[PluginRepoProxy] 复用已在运行的中转程序 (pid {e.Pid}, 端口 {port})");
                    return;
                }

                log.Information($"[PluginRepoProxy] 停止旧版本中转程序 {e.Version} (pid {e.Pid})");
                KillRelay(e.Pid);
                await Task.Delay(500);
            }

            if (!File.Exists(exePath))
                throw new FileNotFoundException($"找不到中转程序：{exePath}。插件包可能不完整。");

            var args = $"--port {port} --parent {Environment.ProcessId} --log \"{LogPath}\"";
            var launchedPid = mode == RelayLaunchMode.ViaSystem
                ? await LaunchViaWmiAsync(args)
                : LaunchDirect(args);

            var deadline = DateTime.UtcNow + StartupWait;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(150);

                if (await QueryHealthAsync(port) is { } h)
                {
                    SetRunning(h.Pid, port, mode, adopted: false);
                    log.Information($"[PluginRepoProxy] 中转程序已启动 (pid {h.Pid}, 端口 {port}, 方式 {mode})");
                    return;
                }

                if (!IsRelayProcess(launchedPid))
                    throw new InvalidOperationException($"中转程序启动后立即退出（端口 {port} 可能被占用），详见 {LogPath}");
            }

            KillRelay(launchedPid);
            throw new TimeoutException($"中转程序启动后 {StartupWait.TotalSeconds:0} 秒内没有响应");
        }
        catch (Exception ex)
        {
            State = RelayState.Failed;
            LastError = ex.Message;
            nextAttempt = DateTime.UtcNow + RetryDelay;
            log.Warning($"[PluginRepoProxy] 启动中转程序失败：{ex.Message}");
        }
    }

    private void SetRunning(int pid, int port, RelayLaunchMode? launchedWith, bool adopted)
    {
        Pid = pid;
        Port = port;
        LaunchedWith = launchedWith;
        Adopted = adopted;
        LastError = null;
        nextAliveCheck = DateTime.UtcNow + AliveCheckInterval;
        State = RelayState.Running;
    }

    private int LaunchDirect(string args)
    {
        var psi = new ProcessStartInfo(exePath, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回空");
        return process.Id;
    }

    /// <summary>
    /// Asks WMI to create the process. The new process's parent is the WMI provider host, not the
    /// game. PowerShell is used as the WMI client to avoid COM interop in the plugin.
    /// </summary>
    private async Task<int> LaunchViaWmiAsync(string args)
    {
        var commandLine = $"\"{exePath}\" {args}";
        var script =
            "$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ " +
            "CommandLine = $env:PRP_CMD; CurrentDirectory = $env:PRP_DIR }; " +
            "Write-Output (\"{0} {1}\" -f $r.ReturnValue, $r.ProcessId)";

        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["PRP_CMD"] = commandLine;
        psi.Environment["PRP_DIR"] = Path.GetDirectoryName(exePath)!;

        using var ps = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 powershell.exe");
        var stdout = ps.StandardOutput.ReadToEndAsync();
        var stderr = ps.StandardError.ReadToEndAsync();

        var exited = ps.WaitForExitAsync();
        if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(20))) != exited)
        {
            try { ps.Kill(); } catch { /* already gone */ }
            throw new TimeoutException("通过 WMI 启动中转程序超时");
        }

        var output = (await stdout).Trim();
        var parts = output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0] == "0" && int.TryParse(parts[1], out var pid))
            return pid;

        var err = (await stderr).Trim();
        throw new InvalidOperationException($"WMI 启动失败：{(output.Length > 0 ? output : err)}");
    }

    private async Task<(string Version, int Pid)?> QueryHealthAsync(int port)
    {
        try
        {
            using var response = await health.GetAsync($"http://127.0.0.1:{port}/__prp/health");
            if (!response.IsSuccessStatusCode)
                return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if (root.GetProperty("name").GetString() != ProcessName)
                return null;

            return (root.GetProperty("version").GetString() ?? string.Empty, root.GetProperty("pid").GetInt32());
        }
        catch
        {
            return null;
        }
    }

    private static bool IsRelayProcess(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void KillRelay(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            // Guard against PID reuse: only ever kill our own relay.
            if (p.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase))
                p.Kill();
        }
        catch
        {
            // already gone
        }
    }
}
