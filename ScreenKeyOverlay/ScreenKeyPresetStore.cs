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
    public const string SmapiCommandKeyToken = "SMAPI_COMMAND";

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

    public const string DefaultPresetId = "profile-default";
    private static readonly string[] ObsoletePresetIds = ["default-smart", "pc-utility", "profile-vanilla"];

    internal static void EnsureSeeded(string pluginDir, IMonitor monitor)
    {
        if (string.IsNullOrWhiteSpace(pluginDir))
            return;

        try
        {
            Directory.CreateDirectory(pluginDir);
            string presetsDir = Path.Combine(pluginDir, "presets");
            Directory.CreateDirectory(presetsDir);

            // Remove deprecated legacy presets and vanilla (no-mod) preset if present.
            foreach (string obsolete in ObsoletePresetIds)
            {
                string obsoletePath = Path.Combine(presetsDir, obsolete + ".json");
                if (File.Exists(obsoletePath))
                {
                    try { File.Delete(obsoletePath); } catch { }
                }
            }

            string defaultPath = Path.Combine(presetsDir, DefaultPresetId + ".json");
            if (!File.Exists(defaultPath) && !Directory.EnumerateFiles(presetsDir, "*.json").Any())
                WriteJsonAtomic(defaultPath, CreateDefaultProfilePreset());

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
            string rawActive = cfg.ActivePresetId?.Trim() ?? string.Empty;
            cfg.ActivePresetId = string.IsNullOrWhiteSpace(rawActive)
                || string.Equals(rawActive, "cjb-minimal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawActive, "default-smart", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawActive, "pc-utility", StringComparison.OrdinalIgnoreCase)
                ? DefaultPresetId
                : rawActive;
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
        if (string.Equals(presetId?.Trim(), "profile-vanilla", StringComparison.OrdinalIgnoreCase))
        {
            return new ScreenKeyPreset
            {
                SchemaVersion = 1,
                Id = "profile-vanilla",
                Name = UiText.Pick("原版无模组", "原版無模組", "Vanilla"),
                Buttons = []
            };
        }

        if (!string.IsNullOrWhiteSpace(pluginDir) && !string.IsNullOrWhiteSpace(presetId))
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
                        if (!loaded.StarterButtonsSeeded && loaded.Buttons.Count == 0)
                        {
                            loaded.Buttons = CreateStarterButtons();
                            loaded.StarterButtonsSeeded = true;
                            WriteJsonAtomic(path, loaded);
                        }
                        return loaded;
                    }
                }
                catch (Exception ex)
                {
                    monitor.Log($"[ScreenKeyOverlay] Failed parsing preset '{safeId}': {ex.Message}", LogLevel.Warn);
                }
            }
        }

        return CreateDefaultProfilePreset();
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

    internal static void SaveDiscoveredHotkeys(string pluginDir, DiscoveredHotkeyDocument doc, IMonitor monitor)
    {
        if (string.IsNullOrWhiteSpace(pluginDir))
            return;

        try
        {
            Directory.CreateDirectory(pluginDir);
            WriteJsonAtomic(Path.Combine(pluginDir, "discovered-hotkeys.json"), doc);
        }
        catch (Exception ex)
        {
            monitor.Log($"[ScreenKeyOverlay] Failed saving discovered-hotkeys.json: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static bool IsSmapiCommandButton(IEnumerable<string>? keyNames)
    {
        if (keyNames is null)
            return false;
        foreach (string raw in keyNames)
        {
            if (string.Equals(raw?.Trim(), SmapiCommandKeyToken, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static List<ScreenKeyButtonSpec> CreateStarterButtons() =>
    [
        new ScreenKeyButtonSpec
        {
            Id = "builtin-emote",
            Label = UiText.Pick("表情", "表情", "Emote"),
            Keys = ["Y"],
            Mode = ScreenKeyButtonMode.Tap,
            OnlyWhenModLoaded = false,
            XRatio = 0.11f,
            YRatio = 0.27f,
            SizePx = 64,
            ColorHex = "#3D6B5E",
            Enabled = true
        },
        new ScreenKeyButtonSpec
        {
            Id = "builtin-smapi-cmd",
            Label = UiText.Pick("命令", "指令", "Command"),
            Keys = [SmapiCommandKeyToken],
            Mode = ScreenKeyButtonMode.Tap,
            OnlyWhenModLoaded = false,
            XRatio = 0.20f,
            YRatio = 0.27f,
            SizePx = 64,
            ColorHex = "#4A586E",
            Enabled = true
        }
    ];

    private static ScreenKeyPreset CreateDefaultProfilePreset() =>
        new()
        {
            SchemaVersion = 1,
            Id = DefaultPresetId,
            Name = UiText.Pick("默认方案（全部模组）", "預設方案（全部模組）", "Default (all mods)"),
            Author = "ReSDW",
            Description = UiText.Pick("默认内置「表情」与「SMAPI 命令」按钮；可在启动器「屏幕快捷键」页一键扫描已安装模组的快捷键并按需勾选添加。", "預設內建「表情」與「SMAPI 指令」按鈕；可在啟動器「螢幕快速鍵」頁一鍵掃描已安裝模組的快速鍵並按需勾選添加。", "Includes Emote and SMAPI Command. Scan installed mod shortcuts in the launcher’s On-screen Keys page to add more."),
            TargetMods = [],
            Buttons = CreateStarterButtons(),
            StarterButtonsSeeded = true
        };

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
