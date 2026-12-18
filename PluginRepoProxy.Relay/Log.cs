using System.Text;

namespace PluginRepoProxy.Relay;

/// <summary>Minimal append-only file log. Silently does nothing if no path was given.</summary>
internal static class Log
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();
    private static string? path;

    public static void Init(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // Start fresh when the log grows too large.
            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxBytes)
                File.Delete(logPath);

            path = logPath;
        }
        catch
        {
            path = null;
        }
    }

    public static void Write(string message)
    {
        var p = path;
        if (p == null)
            return;

        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                File.AppendAllText(p, line, Encoding.UTF8);
            }
            catch
            {
                // logging must never take the relay down
            }
        }
    }
}
