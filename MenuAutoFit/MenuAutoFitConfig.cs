using System.Text.Json;
using StardewModdingAPI;

namespace SDWModFixes;

/// <summary>User-editable configuration loaded from <c>ModFixes/MenuAutoFit/config.json</c>.</summary>
public sealed class MenuAutoFitConfig
{
    internal const string CjbItemMenuType = "CJBItemSpawner.Framework.ItemMenu";

    public bool Enabled { get; set; } = true;
    public int MarginPx { get; set; } = 12;
    public float MinScale { get; set; } = 0.45f;
    public float MaxScale { get; set; } = 1.0f;
    public bool AutoFitDialogueBoxes { get; set; } = true;
    public bool ExpandBackdropRects { get; set; } = true;
    public bool RespectDisplayCutout { get; set; } = true;
    public List<string> ExcludedAssemblies { get; set; } = ["StardewValley", "Stardew Valley", "VirtualKeyboard"];
    public List<string> ExcludedMenuTypes { get; set; } = ["SpaceCore.Interface.NewSkillsPage", CjbItemMenuType];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    internal static MenuAutoFitConfig Load(string? pluginDir, IMonitor monitor)
    {
        MenuAutoFitConfig defaults = new();
        if (string.IsNullOrWhiteSpace(pluginDir))
            return defaults;

        string path = Path.Combine(pluginDir, "config.json");
        try
        {
            if (!File.Exists(path))
                return defaults;

            string json = File.ReadAllText(path);
            MenuAutoFitConfig? parsed = JsonSerializer.Deserialize<MenuAutoFitConfig>(json, JsonOptions);
            if (parsed is null)
                return defaults;

            parsed.MarginPx = Math.Clamp(parsed.MarginPx, 0, 128);
            parsed.MinScale = Math.Clamp(parsed.MinScale, 0.25f, 1.0f);
            parsed.MaxScale = Math.Clamp(parsed.MaxScale, parsed.MinScale, 2.0f);
            parsed.ExcludedAssemblies ??= defaults.ExcludedAssemblies;
            parsed.ExcludedMenuTypes ??= defaults.ExcludedMenuTypes;
            return parsed;
        }
        catch (Exception ex)
        {
            monitor.Log($"[MenuAutoFit] Failed to read config.json, using defaults: {ex.Message}", LogLevel.Warn);
            return defaults;
        }
    }
}
