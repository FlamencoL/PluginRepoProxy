using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PluginRepoProxy.Net;

/// <summary>
/// Machine translations of the main repo's plugin descriptions, maintained by the scheduled
/// translate workflow in this repo (scripts/translate.py). Downloaded through our own route and
/// cached on disk, so a cached copy is available right away on the next start.
/// </summary>
public sealed class Translations
{
    public const string SourceUrl =
        "https://raw.githubusercontent.com/FlamencoL/PluginRepoProxy/main/translations.json";

    private const string Separator = "\n\n—— 原文 ——\n";

    private readonly string cachePath;
    private volatile Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private string? rawJson;

    public Translations(string configDirectory)
    {
        cachePath = Path.Combine(configDirectory, "translations.json");
    }

    public int Count => entries.Count;

    public DateTime? LoadedAt { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Loads the on-disk copy, if any.</summary>
    public void LoadCache()
    {
        try
        {
            if (!File.Exists(cachePath))
                return;
            var json = File.ReadAllText(cachePath);
            entries = Parse(json);
            rawJson = json;
            LoadedAt = File.GetLastWriteTime(cachePath);
        }
        catch (Exception ex)
        {
            LastError = "读取缓存失败：" + ex.Message;
        }
    }

    /// <summary>Downloads the latest file. Returns true if the content changed.</summary>
    public async Task<bool> RefreshAsync(HttpMessageHandler handler, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
            var json = await client.GetStringAsync(SourceUrl, ct).ConfigureAwait(false);
            LastError = null;
            LoadedAt = DateTime.Now;
            if (json == rawJson)
                return false;

            entries = Parse(json);
            rawJson = json;
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await File.WriteAllTextAsync(cachePath, json, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LastError = "下载失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Rewrites a pluginmaster JSON array. A field is replaced only when its text still equals the
    /// original the translation was made from, so a changed description is never shown with a
    /// stale translation. Returns null if nothing was changed.
    /// </summary>
    public string? Apply(string pluginMasterJson)
    {
        var map = entries;
        if (map.Count == 0)
            return null;

        if (JsonNode.Parse(pluginMasterJson) is not JsonArray plugins)
            return null;

        var changed = false;
        foreach (var node in plugins)
        {
            if (node is not JsonObject plugin ||
                plugin["InternalName"]?.GetValueKind() != JsonValueKind.String ||
                !map.TryGetValue(plugin["InternalName"]!.GetValue<string>(), out var entry))
                continue;

            if (Matches(plugin, "Punchline", entry.Punchline))
            {
                plugin["Punchline"] = entry.Punchline!.Translated;
                changed = true;
            }

            if (Matches(plugin, "Description", entry.Description))
            {
                plugin["Description"] = entry.Description!.Translated + Separator + entry.Description.Original;
                changed = true;
            }
        }

        return changed ? plugins.ToJsonString() : null;
    }

    private static bool Matches(JsonObject plugin, string field, Pair? pair)
    {
        if (pair is not { Original: { Length: > 0 } original, Translated: { Length: > 0 } } ||
            plugin[field]?.GetValueKind() != JsonValueKind.String)
            return false;

        return Normalize(plugin[field]!.GetValue<string>()) == original;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();

    private static Dictionary<string, Entry> Parse(string json)
    {
        var parsed = JsonSerializer.Deserialize<Dictionary<string, Entry>>(json);
        return parsed == null
            ? new Dictionary<string, Entry>(StringComparer.Ordinal)
            : new Dictionary<string, Entry>(parsed, StringComparer.Ordinal);
    }

    public sealed class Entry
    {
        public Pair? Punchline { get; set; }
        public Pair? Description { get; set; }
    }

    public sealed class Pair
    {
        public string? Original { get; set; }
        public string? Translated { get; set; }
    }
}
