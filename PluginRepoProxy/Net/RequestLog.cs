using System;
using System.Collections.Generic;

namespace PluginRepoProxy.Net;

public enum Route
{
    /// <summary>Not a whitelisted host, or plugin disabled: original path (through the accelerator).</summary>
    Direct,

    /// <summary>Sent through the proxy.</summary>
    Proxy,

    /// <summary>Proxy failed, retried on the direct path.</summary>
    Fallback,

    /// <summary>Another plugin's request, sent to our exit via the default proxy.</summary>
    OtherProxy,

    /// <summary>Another plugin's request that asked our default proxy and was left on its original path.</summary>
    OtherDirect,
}

public sealed record RequestLogEntry(
    DateTime Time,
    string Method,
    string Url,
    Route Route,
    int Status,
    long ElapsedMs,
    string? Error);

/// <summary>Small thread-safe ring buffer for the UI.</summary>
public sealed class RequestLog
{
    private const int Capacity = 200;
    private readonly LinkedList<RequestLogEntry> entries = new();
    private readonly object gate = new();

    public void Add(RequestLogEntry entry)
    {
        lock (gate)
        {
            entries.AddFirst(entry);
            while (entries.Count > Capacity)
                entries.RemoveLast();
        }
    }

    public RequestLogEntry[] Snapshot()
    {
        lock (gate)
        {
            var arr = new RequestLogEntry[entries.Count];
            entries.CopyTo(arr, 0);
            return arr;
        }
    }

    public void Clear()
    {
        lock (gate)
            entries.Clear();
    }
}
