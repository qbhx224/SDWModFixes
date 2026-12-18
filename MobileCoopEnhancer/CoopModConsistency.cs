using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using StardewModdingAPI;

namespace SDWModFixes;

internal sealed record LocalModEntry(string Id, string Name, string Version, bool IsClientOnly);

internal sealed record ModDiffItem(string Id, string Name, string HostVersion, string ClientVersion, bool IsMissingOnClient);

internal sealed class ModDiffReport
{
    public long PeerId { get; init; }
    public bool PeerHasSmapi { get; init; }
    public int HostModCount { get; init; }
    public int ClientModCount { get; init; }
    public List<ModDiffItem> MissingRequiredOnClient { get; } = [];
    public List<ModDiffItem> VersionMismatches { get; } = [];
    public int IgnoredClientOnlyDiffs { get; set; }

    public bool HasActionableDiff => MissingRequiredOnClient.Count > 0 || VersionMismatches.Count > 0;

    public string ShortSummary()
    {
        if (!PeerHasSmapi)
            return MissingRequiredOnClient.Count > 0
                ? string.Format(UiText.Pick("原版端 (缺 {0} 个 Mod)", "原版端 (缺 {0} 個 Mod)", "Vanilla (missing: {0})"), MissingRequiredOnClient.Count)
                : UiText.Pick("原版端 · 无需补装 Mod", "原版端 · 無需補裝 Mod", "Vanilla · No mods required");
        if (!HasActionableDiff)
            return UiText.Pick("Mod一致", "Mod一致", "Mods match");
        if (MissingRequiredOnClient.Count > 0 && VersionMismatches.Count > 0)
            return string.Format(UiText.Pick("缺 {0} 个 · {1} 个版本不同", "缺 {0} 個 · {1} 個版本不同", "Missing: {0} · Versions differ: {1}"), MissingRequiredOnClient.Count, VersionMismatches.Count);
        if (MissingRequiredOnClient.Count > 0)
            return string.Format(UiText.Pick("缺 {0} 个必要 Mod", "缺 {0} 個必要 Mod", "Required mods missing: {0}"), MissingRequiredOnClient.Count);
        return string.Format(UiText.Pick("{0} 个 Mod 版本不同", "{0} 個 Mod 版本不同", "Version mismatches: {0}"), VersionMismatches.Count);
    }
}

/// <summary>
/// Inspects SMAPI's loaded mod registry via Mono SGen-safe cached reflection, generates a deterministic
/// fingerprint of gameplay/content mods for LAN lobby badges, and evaluates exact Host-vs-Client mod diffs
/// on handshake without false positives from known client-only UI/helper mods.
/// </summary>
internal static class CoopModConsistency
{
    // Well-known pure client-side UI/visual/helper mods that do NOT break multiplayer sync when mismatched.
    private static readonly HashSet<string> ClientOnlyModIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "spacechase0.GenericModConfigMenu",
        "Pathoschild.LookupAnything",
        "Bouhm.NPCMapLocations",
        "Annosz.UiInfoSuite2",
        "cdaragorn.UiInfoSuite",
        "CJBok.CheatsMenu",
        "CJBok.ItemSpawner",
        "CJBok.ShowItemSellPrice",
        "Pathoschild.DebugMode",
        "Pathoschild.CentralStation",
        "Mizzion.UltimateTool",
        "aedenthorn.MobilePhone",
        "SMAPI.ConsoleCommands",
        "SMAPI.SaveBackup"
    };

    private static readonly ConcurrentDictionary<long, ModDiffReport> PeerReports = new();
    private static List<LocalModEntry>? CachedLocalMods;
    private static string CachedFingerprint = string.Empty;

    // Cached reflection handles into SMAPI internal SCore.Instance.GetModRegistry().GetAll()
    private static Type? SCoreType;
    private static PropertyInfo? SCoreInstanceProp;
    private static MethodInfo? GetModRegistryMethod;
    private static MethodInfo? GetAllModsMethod;
    private static PropertyInfo? ManifestProp;
    private static bool ReflectionInitAttempted;

    public static void InvalidateCache()
    {
        CachedLocalMods = null;
        CachedFingerprint = string.Empty;
    }

    public static void ClearPeerReports()
    {
        PeerReports.Clear();
    }

    public static void RecordPeerReport(long peerId, ModDiffReport report)
    {
        PeerReports[peerId] = report;
    }

    public static bool TryGetPeerReport(long peerId, out ModDiffReport? report)
    {
        return PeerReports.TryGetValue(peerId, out report);
    }

    public static void RemovePeerReport(long peerId)
    {
        PeerReports.TryRemove(peerId, out _);
    }

    public static IReadOnlyList<LocalModEntry> GetLocalMods()
    {
        if (CachedLocalMods is not null && CachedLocalMods.Count > 0)
            return CachedLocalMods;

        List<LocalModEntry> result = [];
        try
        {
            EnsureReflection();
            object? core = SCoreInstanceProp?.GetValue(null);
            object? registry = core is not null ? GetModRegistryMethod?.Invoke(core, null) : null;
            if (registry is not null && GetAllModsMethod is not null)
            {
                if (GetAllModsMethod.Invoke(registry, [true, true]) is IEnumerable mods)
                {
                    foreach (object? mod in mods)
                    {
                        if (mod is null)
                            continue;
                        if (ManifestProp?.GetValue(mod) is IManifest manifest && !string.IsNullOrWhiteSpace(manifest.UniqueID))
                        {
                            bool isClientOnly = IsClientOnlyMod(manifest.UniqueID, manifest.Name);
                            result.Add(new LocalModEntry(
                                manifest.UniqueID.Trim(),
                                string.IsNullOrWhiteSpace(manifest.Name) ? manifest.UniqueID.Trim() : manifest.Name.Trim(),
                                manifest.Version?.ToString() ?? "0.0.0",
                                isClientOnly
                            ));
                        }
                    }
                }
            }
        }
        catch
        {
            // Keep safe empty fallback if called before mods finish loading
        }

        if (result.Count > 0)
            CachedLocalMods = result;
        return result;
    }

    public static int GetLocalModCount() => GetLocalMods().Count;

    /// <summary>
    /// Computes a short deterministic fingerprint over all non-client-only local mods
    /// so LAN lobby cards immediately show whether a discovered ReSDW room matches our modpack.
    /// </summary>
    public static string GetLocalModFingerprint()
    {
        if (!string.IsNullOrEmpty(CachedFingerprint))
            return CachedFingerprint;

        IReadOnlyList<LocalModEntry> mods = GetLocalMods();
        List<string> syncedEntries = mods
            .Where(m => !m.IsClientOnly)
            .Select(m => $"{m.Id.ToLowerInvariant()}@{NormalizeMajorMinor(m.Version)}")
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToList();

        if (syncedEntries.Count == 0)
        {
            CachedFingerprint = "VANILLA00000";
            return CachedFingerprint;
        }

        string joined = string.Join('|', syncedEntries);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        CachedFingerprint = Convert.ToHexString(hash)[..12];
        return CachedFingerprint;
    }

    /// <summary>
    /// Compares Host mod list against Client mod list (works from either side).
    /// </summary>
    public static ModDiffReport CompareHostAndClient(
        long peerId,
        bool peerHasSmapi,
        IEnumerable<(string Id, string Name, string Version)> hostMods,
        IEnumerable<(string Id, string Name, string Version)> clientMods)
    {
        Dictionary<string, (string Name, string Version)> hostMap = new(StringComparer.OrdinalIgnoreCase);
        foreach (var m in hostMods)
        {
            if (!string.IsNullOrWhiteSpace(m.Id))
                hostMap[m.Id.Trim()] = (string.IsNullOrWhiteSpace(m.Name) ? m.Id.Trim() : m.Name.Trim(), m.Version ?? "0.0.0");
        }

        Dictionary<string, (string Name, string Version)> clientMap = new(StringComparer.OrdinalIgnoreCase);
        foreach (var m in clientMods)
        {
            if (!string.IsNullOrWhiteSpace(m.Id))
                clientMap[m.Id.Trim()] = (string.IsNullOrWhiteSpace(m.Name) ? m.Id.Trim() : m.Name.Trim(), m.Version ?? "0.0.0");
        }

        ModDiffReport report = new()
        {
            PeerId = peerId,
            PeerHasSmapi = peerHasSmapi,
            HostModCount = hostMap.Count,
            ClientModCount = clientMap.Count
        };

        foreach (var kvp in hostMap)
        {
            string id = kvp.Key;
            string name = kvp.Value.Name;
            string hostVer = kvp.Value.Version;

            if (IsClientOnlyMod(id, name))
            {
                if (!clientMap.ContainsKey(id))
                    report.IgnoredClientOnlyDiffs++;
                continue;
            }

            if (!clientMap.TryGetValue(id, out var clientMod))
            {
                report.MissingRequiredOnClient.Add(new ModDiffItem(id, name, hostVer, "-", IsMissingOnClient: true));
            }
            else if (!AreMajorMinorCompatible(hostVer, clientMod.Version))
            {
                report.VersionMismatches.Add(new ModDiffItem(id, name, hostVer, clientMod.Version, IsMissingOnClient: false));
            }
        }

        report.MissingRequiredOnClient.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        report.VersionMismatches.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return report;
    }

    public static bool IsClientOnlyMod(string uniqueId, string? name = null)
    {
        if (string.IsNullOrWhiteSpace(uniqueId))
            return true;
        if (ClientOnlyModIds.Contains(uniqueId))
            return true;

        string idLower = uniqueId.ToLowerInvariant();
        if (idLower.Contains("recolor") || idLower.Contains("portrait") || idLower.Contains("uiinfo")
            || idLower.Contains("minimap") || idLower.Contains("gmcm") || idLower.Contains("cheatsmenu"))
        {
            return true;
        }

        return false;
    }

    private static string NormalizeMajorMinor(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return "0.0";

        string trimmed = version.Trim();
        string[] parts = trimmed.Split('.');
        if (parts.Length >= 2)
            return $"{parts[0].ToLowerInvariant()}.{parts[1].ToLowerInvariant()}";

        return trimmed.ToLowerInvariant();
    }

    private static bool AreMajorMinorCompatible(string hostVer, string clientVer)
    {
        if (string.Equals(hostVer, clientVer, StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(NormalizeMajorMinor(hostVer), NormalizeMajorMinor(clientVer), StringComparison.Ordinal);
    }

    private static void EnsureReflection()
    {
        if (ReflectionInitAttempted)
            return;
        ReflectionInitAttempted = true;

        Assembly smapiAsm = typeof(IMonitor).Assembly;
        SCoreType = smapiAsm.GetType("StardewModdingAPI.Framework.SCore");
        SCoreInstanceProp = SCoreType?.GetProperty("Instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        GetModRegistryMethod = SCoreType?.GetMethod("GetModRegistry", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Type? modRegType = smapiAsm.GetType("StardewModdingAPI.Framework.ModRegistry");
        GetAllModsMethod = modRegType?.GetMethod("GetAll", [typeof(bool), typeof(bool)]);
        Type? modMetaType = smapiAsm.GetType("StardewModdingAPI.Framework.IModMetadata");
        ManifestProp = modMetaType?.GetProperty("Manifest", BindingFlags.Instance | BindingFlags.Public);
    }
}
