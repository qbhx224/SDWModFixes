using System.Text.Json.Serialization;
using Microsoft.Xna.Framework;
using StardewModdingAPI;

namespace SDWModFixes;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ScreenKeyButtonMode
{
    Tap,
    Hold,
    Toggle
}

/// <summary>
/// Declarative button binding shared between ScreenKeyOverlay runtime and ReSDW Launcher's visual keybind editor.
/// Coordinates are normalized (0.0 .. 1.0) relative to <c>Game1.uiViewport</c> so presets transfer cleanly across devices.
/// </summary>
public sealed class ScreenKeyButtonSpec
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<string> Keys { get; set; } = [];
    public ScreenKeyButtonMode Mode { get; set; } = ScreenKeyButtonMode.Tap;

    /// <summary>Optional SMAPI Mod UniqueID (e.g. "CJBok.CheatsMenu").</summary>
    public string? ModId { get; set; }

    /// <summary>Optional display name of the bound Mod for manager UI clarity.</summary>
    public string? ModName { get; set; }

    /// <summary>
    /// Optional stable hotkey identifier inside the bound Mod (e.g. "OpenMenuKey", "Controls.ToggleMenu",
    /// or GMCM option field key). Used to allow multiple buttons per Mod and live GMCM key-change sync.
    /// </summary>
    public string? BindingKey { get; set; }

    /// <summary>If true and <see cref="ModId"/> is specified, only show this button when the Mod is loaded.</summary>
    public bool OnlyWhenModLoaded { get; set; }

    public float XRatio { get; set; } = 0.11f;
    public float YRatio { get; set; } = 0.30f;
    public int SizePx { get; set; } = 64;
    public string ColorHex { get; set; } = "#243044";
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Shareable virtual-key preset file stored under <c>ModFixes/ScreenKeyOverlay/presets/*.json</c>
/// and encodable as a single-line <c>SDWKEY1:...</c> share code.
/// </summary>
public sealed class ScreenKeyPreset
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "custom";
    public string Name { get; set; } = UiText.Pick("自定义预设", "自訂預設", "Custom preset");
    public string Author { get; set; } = "ReSDW";
    public string Description { get; set; } = string.Empty;
    public List<string> TargetMods { get; set; } = [];
    public List<ScreenKeyButtonSpec> Buttons { get; set; } = [];
    public bool StarterButtonsSeeded { get; set; }
}

/// <summary>
/// Active user configuration stored at <c>ModFixes/ScreenKeyOverlay/config.json</c>.
/// Editable directly by ReSDW Launcher UI and hot-reloaded on AppResume.
/// </summary>
public sealed class ScreenKeyConfig
{
    public int SchemaVersion { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public string ActivePresetId { get; set; } = "profile-default";
    public float Opacity { get; set; } = 0.78f;
    public float GlobalScale { get; set; } = 1.0f;
    public bool StartCollapsed { get; set; } = true;
    public bool AutoCollapseAfterPress { get; set; } = true;
    public bool HideInCutscenes { get; set; } = true;
    public bool HideOnTitleScreen { get; set; } = true;
    public bool HideInGameMenu { get; set; } = true;
    public bool AllowInGameDrag { get; set; } = true;

    /// <summary>Visual shape for virtual buttons: <c>"rounded"</c> (default mobile style) or <c>"circle"</c>.</summary>
    public string ButtonShape { get; set; } = "rounded";

    public float TogglePillXRatio { get; set; } = 0.11f;
    public float TogglePillYRatio { get; set; } = 0.14f;

    /// <summary>Optional user-added or manager-edited buttons merged on top of the active preset (by Id).</summary>
    public List<ScreenKeyButtonSpec> CustomButtons { get; set; } = [];
}

internal sealed class RuntimeKeyButton
{
    public required ScreenKeyButtonSpec Spec { get; init; }
    public required SButton[] ParsedKeys { get; set; }
    public bool IsSmapiCommand { get; init; }
    public required Color BaseColor { get; init; }
    public Rectangle Bounds;
    public bool Visible;
    public bool IsPressed;
    public bool IsToggled;
    public int ActiveTouchId = -1;
}

/// <summary>
/// Runtime-discovered hotkey snapshot written to <c>ModFixes/ScreenKeyOverlay/discovered-hotkeys.json</c>
/// from GMCM's registered <c>SButton</c>/<c>KeybindList</c> options so ReSDW Launcher can display localized
/// option names and live default keys even before a Mod writes <c>config.json</c>.
/// </summary>
public sealed class DiscoveredHotkeyDocument
{
    public int SchemaVersion { get; set; } = 1;
    public DateTime CapturedAtUtc { get; set; }
    public bool GmcmLoaded { get; set; }
    public List<DiscoveredHotkeyEntry> Entries { get; set; } = [];
}

public sealed class DiscoveredHotkeyEntry
{
    public string ModId { get; set; } = string.Empty;
    public string ModName { get; set; } = string.Empty;
    public string BindingKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public List<string> Keys { get; set; } = [];
    public bool IsBound { get; set; }
    public string Source { get; set; } = "gmcm";
}
