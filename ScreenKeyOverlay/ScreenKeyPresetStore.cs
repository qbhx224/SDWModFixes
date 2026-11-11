using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;

namespace SDWModFixes;

/// <summary>
/// Manages persistent config, built-in starter presets, and shareable <c>SDWKEY1:</c> preset codes
/// under <c>ModFixes/ScreenKeyOverlay/</c>.
/// </summary>
internal static class ScreenKeyPresetStore
{
    public const string ShareCodePrefix = "SDWKEY1:";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    internal static void EnsureSeeded(string pluginDir, IMonitor monitor)
    {
        if (string.IsNullOrWhiteSpace(pluginDir))
            return;

        try
        {
            Directory.CreateDirectory(pluginDir);
            string presetsDir = Path.Combine(pluginDir, "presets");
            Directory.CreateDirectory(presetsDir);

            foreach (ScreenKeyPreset preset in CreateBuiltInPresets())
            {
                string path = Path.Combine(presetsDir, preset.Id + ".json");
                if (!File.Exists(path))
                    WriteJsonAtomic(path, preset);
            }

            string configPath = Path.Combine(pluginDir, "config.json");
            if (!File.Exists(configPath))
                WriteJsonAtomic(configPath, new ScreenKeyConfig());
        }
        catch (Exception ex)
        {
            monitor.Log($"[ScreenKeyOverlay] Failed seeding default presets: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static ScreenKeyConfig LoadConfig(string pluginDir, IMonitor monitor)
    {
        ScreenKeyConfig defaults = new();
        if (string.IsNullOrWhiteSpace(pluginDir))
            return defaults;

        string path = Path.Combine(pluginDir, "config.json");
        try
        {
            if (!File.Exists(path))
                return defaults;

            ScreenKeyConfig? cfg = JsonSerializer.Deserialize<ScreenKeyConfig>(File.ReadAllText(path), JsonOptions);
            if (cfg is null)
                return defaults;

            cfg.Opacity = Math.Clamp(cfg.Opacity, 0.25f, 1.0f);
            cfg.GlobalScale = Math.Clamp(cfg.GlobalScale, 0.6f, 1.6f);
            cfg.TogglePillXRatio = Math.Clamp(cfg.TogglePillXRatio, 0.01f, 0.95f);
            cfg.TogglePillYRatio = Math.Clamp(cfg.TogglePillYRatio, 0.02f, 0.92f);
            cfg.ActivePresetId = string.IsNullOrWhiteSpace(cfg.ActivePresetId)
                || string.Equals(cfg.ActivePresetId.Trim(), "cjb-minimal", StringComparison.OrdinalIgnoreCase)
                ? "default-smart"
                : cfg.ActivePresetId.Trim();
            cfg.ButtonShape = string.Equals(cfg.ButtonShape, "circle", StringComparison.OrdinalIgnoreCase) ? "circle" : "rounded";
            cfg.CustomButtons ??= [];
            return cfg;
        }
        catch (Exception ex)
        {
            monitor.Log($"[ScreenKeyOverlay] Failed reading config.json: {ex.Message}", LogLevel.Warn);
            return defaults;
        }
    }

    internal static void SaveConfig(string pluginDir, ScreenKeyConfig config, IMonitor monitor)
    {
        if (string.IsNullOrWhiteSpace(pluginDir))
            return;

        try
        {
            WriteJsonAtomic(Path.Combine(pluginDir, "config.json"), config);
        }
        catch (Exception ex)
        {
            monitor.Log($"[ScreenKeyOverlay] Failed saving config.json: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static ScreenKeyPreset LoadPreset(string pluginDir, string presetId, IMonitor monitor)
    {
        if (!string.IsNullOrWhiteSpace(pluginDir))
        {
            string safeId = Path.GetFileNameWithoutExtension(presetId);
            string path = Path.Combine(pluginDir, "presets", safeId + ".json");
            if (File.Exists(path))
            {
                try
                {
                    ScreenKeyPreset? loaded = JsonSerializer.Deserialize<ScreenKeyPreset>(File.ReadAllText(path), JsonOptions);
                    if (loaded is not null)
                    {
                        loaded.Buttons ??= [];
                        loaded.TargetMods ??= [];
                        return loaded;
                    }
                }
                catch (Exception ex)
                {
                    monitor.Log($"[ScreenKeyOverlay] Failed parsing preset '{safeId}': {ex.Message}", LogLevel.Warn);
                }
            }
        }

        return CreateBuiltInPresets().FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase))
            ?? CreateBuiltInPresets()[0];
    }

    internal static void SavePreset(string pluginDir, ScreenKeyPreset preset, IMonitor monitor)
    {
        if (string.IsNullOrWhiteSpace(pluginDir) || string.IsNullOrWhiteSpace(preset.Id))
            return;

        try
        {
            string safeId = Path.GetFileNameWithoutExtension(preset.Id);
            string presetsDir = Path.Combine(pluginDir, "presets");
            Directory.CreateDirectory(presetsDir);
            WriteJsonAtomic(Path.Combine(presetsDir, safeId + ".json"), preset);
        }
        catch (Exception ex)
        {
            monitor.Log($"[ScreenKeyOverlay] Failed saving preset '{preset.Id}': {ex.Message}", LogLevel.Warn);
        }
    }

    /// <summary>Encode a preset into a compact single-line <c>SDWKEY1:</c> share code.</summary>
    public static string EncodeShareCode(ScreenKeyPreset preset)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(preset, CompactJsonOptions));
        using MemoryStream ms = new();
        using (DeflateStream ds = new(ms, CompressionLevel.Optimal, leaveOpen: true))
            ds.Write(jsonBytes, 0, jsonBytes.Length);

        string base64Url = Convert.ToBase64String(ms.ToArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return ShareCodePrefix + base64Url;
    }

    /// <summary>Decode a <c>SDWKEY1:</c> share code back into a <see cref="ScreenKeyPreset"/>.</summary>
    public static bool TryDecodeShareCode(string shareCode, out ScreenKeyPreset? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(shareCode))
            return false;

        string trimmed = shareCode.Trim();
        if (!trimmed.StartsWith(ShareCodePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            string payload = trimmed[ShareCodePrefix.Length..]
                .Replace('-', '+')
                .Replace('_', '/');
            int pad = (4 - (payload.Length % 4)) % 4;
            if (pad > 0)
                payload += new string('=', pad);

            byte[] compressed = Convert.FromBase64String(payload);
            using MemoryStream input = new(compressed);
            using DeflateStream ds = new(input, CompressionMode.Decompress);
            using MemoryStream output = new();
            ds.CopyTo(output);

            preset = JsonSerializer.Deserialize<ScreenKeyPreset>(Encoding.UTF8.GetString(output.ToArray()), JsonOptions);
            return preset is not null && preset.Buttons is not null;
        }
        catch
        {
            preset = null;
            return false;
        }
    }

    internal static SButton[] ParseKeys(IEnumerable<string> keyNames)
    {
        List<SButton> parsed = [];
        foreach (string raw in keyNames)
        {
            if (Enum.TryParse(raw?.Trim(), ignoreCase: true, out SButton btn) && btn != SButton.None)
                parsed.Add(btn);
        }
        return parsed.ToArray();
    }

    internal static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback;

        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6
            && byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r)
            && byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g)
            && byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return new Color(r, g, b);
        }

        return fallback;
    }

    private static ScreenKeyPreset[] CreateBuiltInPresets()
    {
        return
        [
            new ScreenKeyPreset
            {
                SchemaVersion = 1,
                Id = "default-smart",
                Name = "智能识别预设",
                Author = "ReSDW",
                Description = "自动识别你已安装的常用模组并显示对应按键，未安装的会自动隐藏。",
                TargetMods =
                [
                    "CJBok.CheatsMenu",
                    "CJBok.ItemSpawner",
                    "Pathoschild.LookupAnything",
                    "Pathoschild.Automate"
                ],
                Buttons =
                [
                    new ScreenKeyButtonSpec
                    {
                        Id = "cjb-cheats",
                        Label = "作弊",
                        Keys = ["P"],
                        Mode = ScreenKeyButtonMode.Tap,
                        ModId = "CJBok.CheatsMenu",
                        ModName = "CJB Cheats Menu",
                        OnlyWhenModLoaded = true,
                        XRatio = 0.11f,
                        YRatio = 0.28f,
                        SizePx = 64,
                        ColorHex = "#335C81"
                    },
                    new ScreenKeyButtonSpec
                    {
                        Id = "cjb-items",
                        Label = "物品",
                        Keys = ["I"],
                        Mode = ScreenKeyButtonMode.Tap,
                        ModId = "CJBok.ItemSpawner",
                        ModName = "CJB Item Spawner",
                        OnlyWhenModLoaded = true,
                        XRatio = 0.11f,
                        YRatio = 0.41f,
                        SizePx = 64,
                        ColorHex = "#4F6D7A"
                    },
                    new ScreenKeyButtonSpec
                    {
                        Id = "lookup",
                        Label = "查物",
                        Keys = ["F1"],
                        Mode = ScreenKeyButtonMode.Tap,
                        ModId = "Pathoschild.LookupAnything",
                        ModName = "Lookup Anything",
                        OnlyWhenModLoaded = true,
                        XRatio = 0.11f,
                        YRatio = 0.54f,
                        SizePx = 64,
                        ColorHex = "#2E6F5E"
                    },
                    new ScreenKeyButtonSpec
                    {
                        Id = "automate",
                        Label = "自动",
                        Keys = ["U"],
                        Mode = ScreenKeyButtonMode.Tap,
                        ModId = "Pathoschild.Automate",
                        ModName = "Automate",
                        OnlyWhenModLoaded = true,
                        XRatio = 0.11f,
                        YRatio = 0.67f,
                        SizePx = 64,
                        ColorHex = "#5B5EA6"
                    }
                ]
            },
            new ScreenKeyPreset
            {
                SchemaVersion = 1,
                Id = "pc-utility",
                Name = "通用功能键",
                Author = "ReSDW",
                Description = "提供常用的 Shift（锁定）、Ctrl（按住）、Tab、F1 通用键位。",
                TargetMods = [],
                Buttons =
                [
                    new ScreenKeyButtonSpec { Id = "key-shift", Label = "Shift", Keys = ["LeftShift"], Mode = ScreenKeyButtonMode.Toggle, XRatio = 0.11f, YRatio = 0.28f, SizePx = 64, ColorHex = "#4A586E" },
                    new ScreenKeyButtonSpec { Id = "key-ctrl", Label = "Ctrl", Keys = ["LeftControl"], Mode = ScreenKeyButtonMode.Hold, XRatio = 0.11f, YRatio = 0.41f, SizePx = 64, ColorHex = "#4A586E" },
                    new ScreenKeyButtonSpec { Id = "key-tab", Label = "Tab", Keys = ["Tab"], Mode = ScreenKeyButtonMode.Tap, XRatio = 0.11f, YRatio = 0.54f, SizePx = 64, ColorHex = "#4A586E" },
                    new ScreenKeyButtonSpec { Id = "key-f1", Label = "F1", Keys = ["F1"], Mode = ScreenKeyButtonMode.Tap, XRatio = 0.11f, YRatio = 0.67f, SizePx = 64, ColorHex = "#4A586E" }
                ]
            }
        ];
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
