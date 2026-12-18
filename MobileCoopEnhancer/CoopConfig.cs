using System.Text.Json;
using StardewModdingAPI;

namespace SDWModFixes;

internal enum ModMismatchPolicy
{
    Warn,
    Strict,
    Ignore
}

internal sealed class CoopConfig
{
    public bool Enabled { get; set; } = true;
    public bool EnableLanDiscovery { get; set; } = true;
    public bool EnableRemoteCoop { get; set; } = true;
    internal RemoteCoopSession? Remote => RemoteCoopSession.Get(Enabled && EnableRemoteCoop);
    internal int EffectiveHostPort => Remote is { Role: "host" } session ? session.Endpoint.Port : ValidatedHostPort;
    public int HostPort { get; set; } = 24642;
    public bool ShowHostBannerOnStart { get; set; } = true;
    public bool AutoFixClientHud { get; set; } = true;
    public string ModMismatchPolicy { get; set; } = "Warn";

    public int ValidatedHostPort => Math.Clamp(HostPort, 1024, 65535);

    public ModMismatchPolicy ParsedMismatchPolicy => ModMismatchPolicy?.Trim().ToLowerInvariant() switch
    {
        "strict" => SDWModFixes.ModMismatchPolicy.Strict,
        "ignore" => SDWModFixes.ModMismatchPolicy.Ignore,
        _ => SDWModFixes.ModMismatchPolicy.Warn
    };
}

internal sealed class SavedRoomEntry
{
    public string Address { get; set; } = string.Empty;
    public string Remark { get; set; } = string.Empty;
    public bool IsFavorite { get; set; }
    public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
}

internal static class CoopRoomStore
{
    private const int MaxNonFavoriteRecents = 10;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    private static readonly object Sync = new();

    public static CoopConfig LoadConfig(string pluginDir, IMonitor monitor)
    {
        CoopConfig defaults = new();
        if (string.IsNullOrWhiteSpace(pluginDir))
            return defaults;

        string path = Path.Combine(pluginDir, "config.json");
        try
        {
            if (!File.Exists(path))
                return defaults;

            CoopConfig? parsed = JsonSerializer.Deserialize<CoopConfig>(File.ReadAllText(path), JsonOptions);
            if (parsed is null)
                return defaults;

            parsed.HostPort = Math.Clamp(parsed.HostPort <= 0 ? 24642 : parsed.HostPort, 1024, 65535);
            return parsed;
        }
        catch (Exception ex)
        {
            monitor.Log($"[MobileCoopEnhancer] Failed to read config.json, using defaults: {ex.Message}", LogLevel.Warn);
            return defaults;
        }
    }

    public static List<SavedRoomEntry> LoadRooms(string pluginDir, IMonitor monitor)
    {
        lock (Sync)
        {
            if (string.IsNullOrWhiteSpace(pluginDir))
                return [];

            string path = Path.Combine(pluginDir, "rooms.json");
            try
            {
                if (!File.Exists(path))
                    return [];

                List<SavedRoomEntry>? list = JsonSerializer.Deserialize<List<SavedRoomEntry>>(File.ReadAllText(path), JsonOptions);
                if (list is null)
                    return [];

                List<SavedRoomEntry> clean = [];
                HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
                foreach (SavedRoomEntry item in list)
                {
                    string normalized = NormalizeAddress(item.Address);
                    if (string.IsNullOrEmpty(normalized) || !seen.Add(normalized))
                        continue;

                    item.Address = normalized;
                    item.Remark = (item.Remark ?? string.Empty).Trim();
                    clean.Add(item);
                }

                SortRooms(clean);
                return clean;
            }
            catch (Exception ex)
            {
                monitor.Log($"[MobileCoopEnhancer] Failed to read rooms.json: {ex.Message}", LogLevel.Warn);
                return [];
            }
        }
    }

    public static void SaveRooms(string pluginDir, List<SavedRoomEntry> rooms, IMonitor monitor)
    {
        lock (Sync)
        {
            if (string.IsNullOrWhiteSpace(pluginDir))
                return;

            try
            {
                Directory.CreateDirectory(pluginDir);
                SortRooms(rooms);
                string path = Path.Combine(pluginDir, "rooms.json");
                File.WriteAllText(path, JsonSerializer.Serialize(rooms, JsonOptions));
            }
            catch (Exception ex)
            {
                monitor.Log($"[MobileCoopEnhancer] Failed to write rooms.json: {ex.Message}", LogLevel.Warn);
            }
        }
    }

    public static void RecordConnection(string pluginDir, List<SavedRoomEntry> rooms, string rawAddress, string? remark, bool? forceFavorite, IMonitor monitor)
    {
        string normalized = NormalizeAddress(rawAddress);
        if (string.IsNullOrEmpty(normalized))
            return;

        SavedRoomEntry? existing = rooms.Find(r => string.Equals(r.Address, normalized, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.LastUsedUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(remark))
                existing.Remark = remark.Trim();
            if (forceFavorite.HasValue)
                existing.IsFavorite = forceFavorite.Value;
        }
        else
        {
            rooms.Add(new SavedRoomEntry
            {
                Address = normalized,
                Remark = (remark ?? string.Empty).Trim(),
                IsFavorite = forceFavorite ?? false,
                LastUsedUtc = DateTime.UtcNow
            });
        }

        // Trim oldest non-favorite recent entries
        List<SavedRoomEntry> nonFavs = rooms.Where(r => !r.IsFavorite).OrderByDescending(r => r.LastUsedUtc).ToList();
        if (nonFavs.Count > MaxNonFavoriteRecents)
        {
            for (int i = MaxNonFavoriteRecents; i < nonFavs.Count; i++)
                rooms.Remove(nonFavs[i]);
        }

        SaveRooms(pluginDir, rooms, monitor);
    }

    public static string NormalizeAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string s = raw.Trim()
            .Replace('：', ':')
            .Replace(" ", string.Empty)
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Replace("\t", string.Empty);

        // Strip accidental protocol prefixes like http:// or sdv://
        int schemeIdx = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
            s = s[(schemeIdx + 3)..];

        int slashIdx = s.IndexOf('/');
        if (slashIdx >= 0)
            s = s[..slashIdx];

        if (string.IsNullOrWhiteSpace(s))
            return string.Empty;

        // Validate optional :port suffix
        int colonIdx = s.LastIndexOf(':');
        if (colonIdx > 0 && colonIdx < s.Length - 1)
        {
            string host = s[..colonIdx];
            string portStr = s[(colonIdx + 1)..];
            if (int.TryParse(portStr, out int port) && port is >= 1 and <= 65535)
                return port == 24642 ? host : $"{host}:{port}";
            return host;
        }

        return s.TrimEnd(':');
    }

    public static (string Host, int Port) SplitHostPort(string address, int defaultPort = 24642)
    {
        string normalized = NormalizeAddress(address);
        if (string.IsNullOrEmpty(normalized))
            return (string.Empty, defaultPort);

        int colonIdx = normalized.LastIndexOf(':');
        if (colonIdx > 0 && colonIdx < normalized.Length - 1
            && int.TryParse(normalized[(colonIdx + 1)..], out int port)
            && port is >= 1 and <= 65535)
        {
            return (normalized[..colonIdx], port);
        }

        return (normalized, defaultPort);
    }

    public static void SortRooms(List<SavedRoomEntry> rooms)
    {
        rooms.Sort((a, b) =>
        {
            int favCmp = b.IsFavorite.CompareTo(a.IsFavorite);
            return favCmp != 0 ? favCmp : b.LastUsedUtc.CompareTo(a.LastUsedUtc);
        });
    }
}
