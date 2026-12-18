using System.Collections;
using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewModdingAPI.Utilities;

namespace SDWModFixes;

/// <summary>
/// Optional runtime bridge to Generic Mod Config Menu (<c>spacechase0.GenericModConfigMenu</c>).
/// Reads all registered <see cref="SButton"/> and <see cref="KeybindList"/> options across loaded Mods
/// (preserving localized option names and live in-memory values), writes <c>discovered-hotkeys.json</c>
/// for ReSDW Launcher, and hooks <c>SpecificModConfigMenu.SaveConfig()</c> to live-sync virtual button
/// keybindings the instant a player edits them in GMCM.
/// </summary>
internal static class ScreenKeyGmcmBridge
{
    private const string GmcmModId = "spacechase0.GenericModConfigMenu";
    private static Action? OnGmcmSavedCallback;
    private static bool SaveHookInstalled;

    internal static bool IsGmcmLoaded(IMobileFixRegistry registry)
        => registry.GetMod(GmcmModId) is not null;

    internal static void TryHookGmcmSave(IMobileFixRegistry registry, IMonitor monitor, Action onSaved)
    {
        if (SaveHookInstalled)
            return;

        IMod? gmcmMod = registry.GetMod(GmcmModId);
        if (gmcmMod is null)
            return;

        try
        {
            Assembly asm = gmcmMod.GetType().Assembly;
            Type? specificMenuType = asm.GetType("GenericModConfigMenu.Framework.SpecificModConfigMenu");
            MethodInfo? saveConfig = specificMenuType is not null
                ? AccessTools.Method(specificMenuType, "SaveConfig", [typeof(bool)])
                  ?? AccessTools.Method(specificMenuType, "SaveConfig")
                : null;

            if (saveConfig is null)
            {
                monitor.Log("[ScreenKeyOverlay] GMCM loaded but SpecificModConfigMenu.SaveConfig() not found; live GMCM sync skipped.", LogLevel.Trace);
                return;
            }

            OnGmcmSavedCallback = onSaved;
            Harmony harmony = registry.CreateHarmony("SDWModFixes.ScreenKeyOverlay.GMCM");
            harmony.Patch(
                original: saveConfig,
                postfix: new HarmonyMethod(typeof(ScreenKeyGmcmBridge), nameof(Postfix_Gmcm_SaveConfig))
            );
            SaveHookInstalled = true;
            monitor.Log("[ScreenKeyOverlay] Hooked GMCM SaveConfig() for live keybind synchronization.");
        }
        catch (Exception ex)
        {
            monitor.Log($"[ScreenKeyOverlay] Failed hooking GMCM SaveConfig(): {ex.Message}", LogLevel.Warn);
        }
    }

    private static void Postfix_Gmcm_SaveConfig()
    {
        try
        {
            OnGmcmSavedCallback?.Invoke();
        }
        catch
        {
            // Never disrupt GMCM save flow
        }
    }

    internal static bool TryCollectFromGmcm(IMobileFixRegistry registry, IMonitor monitor, out DiscoveredHotkeyDocument doc)
    {
        doc = new()
        {
            SchemaVersion = 1,
            CapturedAtUtc = DateTime.UtcNow,
            GmcmLoaded = false,
            Entries = []
        };

        IMod? gmcmMod = registry.GetMod(GmcmModId);
        if (gmcmMod is null)
            return false;

        doc.GmcmLoaded = true;

        try
        {
            FieldInfo? cfgMgrField = AccessTools.Field(gmcmMod.GetType(), "ConfigManager");
            object? cfgMgr = cfgMgrField?.GetValue(gmcmMod);
            MethodInfo? getAllMethod = cfgMgr is not null ? AccessTools.Method(cfgMgr.GetType(), "GetAll", Type.EmptyTypes) : null;
            if (cfgMgr is null || getAllMethod?.Invoke(cfgMgr, null) is not IEnumerable allConfigs)
            {
                monitor.Log("[ScreenKeyOverlay] GMCM ConfigManager.GetAll() unavailable; keeping previous discovered hotkeys.", LogLevel.Warn);
                return false;
            }

            foreach (object? modConfig in allConfigs)
            {
                if (modConfig is null)
                    continue;

                object? manifest = AccessTools.Property(modConfig.GetType(), "ModManifest")?.GetValue(modConfig);
                if (manifest is null)
                    continue;

                string modId = (AccessTools.Property(manifest.GetType(), "UniqueID")?.GetValue(manifest) as string)?.Trim() ?? string.Empty;
                string modName = (AccessTools.Property(manifest.GetType(), "Name")?.GetValue(manifest) as string)?.Trim() ?? modId;
                if (string.IsNullOrEmpty(modId))
                    continue;

                MethodInfo? getAllOpts = AccessTools.Method(modConfig.GetType(), "GetAllOptions", Type.EmptyTypes);
                if (getAllOpts?.Invoke(modConfig, null) is not IEnumerable options)
                    continue;

                int keybindOrdinal = 0;
                foreach (object? opt in options)
                {
                    if (opt is null)
                        continue;

                    Type optType = opt.GetType();
                    if (!optType.IsGenericType)
                        continue;

                    Type? valueType = AccessTools.Property(optType, "Type")?.GetValue(opt) as Type;
                    if (valueType != typeof(SButton) && valueType != typeof(KeybindList))
                        continue;

                    string rawFieldId = AccessTools.Property(optType, "FieldId")?.GetValue(opt) as string ?? string.Empty;
                    Func<string>? nameFn = AccessTools.Property(optType, "Name")?.GetValue(opt) as Func<string>;
                    string displayName = string.Empty;
                    try { displayName = (nameFn?.Invoke() ?? string.Empty).Trim(); } catch { }

                    // Call live GetValue() delegate directly from the mod's in-memory config
                    object? liveVal = null;
                    try
                    {
                        FieldInfo? getValField = AccessTools.Field(optType, "GetValue");
                        if (getValField?.GetValue(opt) is Delegate del)
                            liveVal = del.DynamicInvoke();
                        else
                            liveVal = AccessTools.Property(optType, "Value")?.GetValue(opt);
                    }
                    catch { }

                    List<string> keys = ExtractPreferredKeys(liveVal);
                    string bindingKey = BuildStableBindingKey(rawFieldId, displayName, keybindOrdinal);
                    keybindOrdinal++;

                    if (string.IsNullOrWhiteSpace(displayName))
                        displayName = IsRandomGuidHex(rawFieldId) ? string.Format(UiText.Pick("按键 {0}", "按鍵 {0}", "Key {0}"), keybindOrdinal) : rawFieldId;

                    doc.Entries.Add(new DiscoveredHotkeyEntry
                    {
                        ModId = modId,
                        ModName = modName,
                        BindingKey = bindingKey,
                        DisplayName = displayName,
                        Keys = keys,
                        IsBound = keys.Count > 0,
                        Source = "gmcm"
                    });
                }
            }
        }
        catch (Exception ex)
        {
            monitor.Log($"[ScreenKeyOverlay] Failed reading GMCM registered keybinds (keeping previous snapshot): {ex.Message}", LogLevel.Warn);
            return false;
        }

        return true;
    }

    internal static int SyncButtonsWithGmcm(List<RuntimeKeyButton> buttons, DiscoveredHotkeyDocument doc, IMonitor monitor)
    {
        if (!doc.GmcmLoaded || doc.Entries.Count == 0 || buttons.Count == 0)
            return 0;

        Dictionary<string, List<DiscoveredHotkeyEntry>> byMod = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < doc.Entries.Count; i++)
        {
            DiscoveredHotkeyEntry e = doc.Entries[i];
            if (!byMod.TryGetValue(e.ModId, out List<DiscoveredHotkeyEntry>? list))
            {
                list = [];
                byMod[e.ModId] = list;
            }
            list.Add(e);
        }

        int updated = 0;
        for (int i = 0; i < buttons.Count; i++)
        {
            RuntimeKeyButton btn = buttons[i];
            string? modId = btn.Spec.ModId;
            if (string.IsNullOrWhiteSpace(modId) || !byMod.TryGetValue(modId, out List<DiscoveredHotkeyEntry>? candidates))
                continue;

            DiscoveredHotkeyEntry? matched = FindMatchingEntry(btn.Spec, candidates);
            if (matched is null)
                continue;

            if (!matched.IsBound || matched.Keys.Count == 0)
            {
                if (btn.ParsedKeys.Length > 0)
                {
                    btn.ParsedKeys = [];
                    btn.Visible = false;
                    updated++;
                }
                continue;
            }

            SButton[] newParsed = ScreenKeyPresetStore.ParseKeys(matched.Keys);
            if (newParsed.Length == 0)
                continue;

            if (!KeysEqual(btn.ParsedKeys, newParsed))
            {
                string oldDesc = string.Join("+", btn.Spec.Keys);
                string newDesc = string.Join("+", matched.Keys);
                btn.Spec.Keys = [.. matched.Keys];
                btn.ParsedKeys = newParsed;
                if (string.IsNullOrWhiteSpace(btn.Spec.BindingKey))
                    btn.Spec.BindingKey = matched.BindingKey;
                updated++;
                monitor.Log($"[ScreenKeyOverlay] Synced '{btn.Spec.Label}' ({modId}) keybind from GMCM: {oldDesc} -> {newDesc}.", LogLevel.Info);
            }
        }

        return updated;
    }

    private static DiscoveredHotkeyEntry? FindMatchingEntry(ScreenKeyButtonSpec spec, List<DiscoveredHotkeyEntry> candidates)
    {
        if (!string.IsNullOrWhiteSpace(spec.BindingKey))
        {
            string bk = spec.BindingKey.Trim();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (string.Equals(candidates[i].BindingKey, bk, StringComparison.OrdinalIgnoreCase))
                    return candidates[i];
            }
            // Also match leaf property name (e.g. "Controls.OpenMenuKey" vs "OpenMenuKey")
            int dot = bk.LastIndexOf('.');
            if (dot >= 0 && dot < bk.Length - 1)
            {
                string leaf = bk[(dot + 1)..];
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (string.Equals(candidates[i].BindingKey, leaf, StringComparison.OrdinalIgnoreCase))
                        return candidates[i];
                }
            }
        }

        // Fallback when button has no explicit BindingKey: match exact display name or unique single-keybind mod
        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            string lbl = spec.Label.Trim();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (string.Equals(candidates[i].DisplayName, lbl, StringComparison.OrdinalIgnoreCase))
                    return candidates[i];
            }
        }

        if (candidates.Count == 1)
            return candidates[0];

        return null;
    }

    private static List<string> ExtractPreferredKeys(object? liveValue)
    {
        if (liveValue is SButton single)
        {
            return IsUsableHotkeyButton(single) ? [single.ToString()] : [];
        }

        if (liveValue is KeybindList kbl && kbl.IsBound)
        {
            List<string>? fallbackController = null;
            foreach (Keybind kb in kbl.Keybinds)
            {
                if (!kb.IsBound || kb.Buttons is null || kb.Buttons.Length == 0)
                    continue;

                bool allUsable = true;
                bool allKeyboard = true;
                List<string> names = new(kb.Buttons.Length);
                for (int i = 0; i < kb.Buttons.Length; i++)
                {
                    SButton b = kb.Buttons[i];
                    if (!IsUsableHotkeyButton(b))
                    {
                        allUsable = false;
                        break;
                    }
                    if (!b.TryGetKeyboard(out _))
                        allKeyboard = false;
                    names.Add(b.ToString());
                }

                if (!allUsable || names.Count == 0)
                    continue;

                if (allKeyboard)
                    return names;
                fallbackController ??= names;
            }

            if (fallbackController is not null)
                return fallbackController;
        }

        return [];
    }

    private static bool IsUsableHotkeyButton(SButton button)
    {
        return button is not (SButton.None
            or SButton.MouseLeft
            or SButton.MouseRight
            or SButton.MouseMiddle
            or SButton.MouseX1
            or SButton.MouseX2);
    }

    private static string BuildStableBindingKey(string rawFieldId, string displayName, int ordinal)
    {
        string trimmed = rawFieldId.Trim();
        if (!string.IsNullOrEmpty(trimmed) && !IsRandomGuidHex(trimmed))
            return trimmed;

        string cleanName = string.IsNullOrWhiteSpace(displayName) ? $"key{ordinal}" : displayName.Trim();
        return $"gmcm:{ordinal}:{cleanName}";
    }

    private static bool IsRandomGuidHex(string s)
    {
        if (s.Length != 32)
            return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex)
                return false;
        }
        return true;
    }

    private static bool KeysEqual(SButton[] a, SButton[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }
}
