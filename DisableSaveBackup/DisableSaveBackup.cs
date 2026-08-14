using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>禁用游戏内置存档备份（SaveBackup），引导使用 QuickSave 快存，避免安卓上备份流程卡顿。</summary>
public sealed class DisableSaveBackup : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    static bool isApplyPatched = false;

    public int ApiVersion => 1;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.SpaceCore, OnModLoaded);
        registry.RegisterOnModLoaded(DllNames.FarmTypeManager, OnModLoaded);
    }

    static void OnModLoaded(Assembly assembly)
    {
        ApplyPatch();
    }

    static void ApplyPatch()
    {
        if (isApplyPatched)
            return;

        isApplyPatched = true;
        try
        {
            Monitor.Log("[ModFixPlugin] Start DisableQuickSave Fix..");

            var harmony = new Harmony("SDWModFixes.DisableSaveBackup");

            var OptionPageCtor = AccessTools.Constructor(OptionsPageType, [
                typeof(int),
                    typeof(int),
                    typeof(int),
                    typeof(int),
                    typeof(float),
                    typeof(float),
                ]);
            harmony.Patch(
                original: OptionPageCtor,
                postfix: new(typeof(DisableSaveBackup), nameof(Postfix_OptionsPage_Ctor)));

            var saveWholeBackup = typeof(Game1).GetMethod(nameof(Game1.saveWholeBackup));
            harmony.Patch(
                original: saveWholeBackup,
                prefix: new(typeof(DisableSaveBackup), nameof(Prefix_saveWholeBackup))
            );
            Monitor.Log("Disable Game1.saveWholeBackup");

            //Disable this, caller from SMAPIActivity.OnPause();
            harmony.Patch(
                original: AccessTools.Method(typeof(Game1), nameof(Game1.emergencyBackup)),
                prefix: new(typeof(DisableSaveBackup), nameof(Prefix_emergencyBackup))
            );
            Monitor.Log("Disable Game1.emergencyBackup()");
        }
        catch (Exception ex)
        {
            Monitor.Log(ex.ToString(), LogLevel.Error);
        }
    }

    static Type OptionsPageType = typeof(OptionsPage);
    static FieldInfo optionsFieldInfo = OptionsPageType.GetField("options",
        BindingFlags.Instance | BindingFlags.NonPublic);

    static Type OptionsButtonType = typeof(OptionsButton);
    static FieldInfo btnLabelFieldInfo = OptionsButtonType.GetField("_label",
        BindingFlags.Instance | BindingFlags.NonPublic);
    static FieldInfo btnPaddingYField = OptionsButtonType.GetField("paddingY",
        BindingFlags.Instance | BindingFlags.NonPublic);

    const string DisableQuickSaveButtonText = "Disable SaveBackup By SMAPI Android! \n Please Use Mod QuickSave!";

    static void Postfix_OptionsPage_Ctor(OptionsPage __instance,
        ref List<OptionsElement> ___options,
        int x, int y, int width, int height, float widthMod = 1f, float heightMod = 1f)
    {
        try
        {
            var saveBackupString = Game1.content.LoadString("Strings\\UI:save_backup");
            var btn = ___options.Find(e =>
            {
                if (e is OptionsButton btn)
                    return btn.label.Equals(saveBackupString, StringComparison.OrdinalIgnoreCase);
                return false;
            }) as OptionsButton;
            if (btn is null)
                return;

            btnLabelFieldInfo.SetValue(btn, DisableQuickSaveButtonText);
            int paddingY = (int)btnPaddingYField.GetValue(btn);
            btn.enabled = false;

            int num = (int)Game1.dialogueFont.MeasureString(DisableQuickSaveButtonText).X + 64;
            int num2 = (int)Game1.dialogueFont.MeasureString(DisableQuickSaveButtonText).Y + paddingY * 2;
            btn.bounds = new Rectangle(btn.bounds.X, btn.bounds.Y, num, num2);
            btn.button = new ClickableComponent(btn.bounds, "OptionsButton_" + DisableQuickSaveButtonText);
        }
        catch (Exception ex)
        {
            Monitor.Log(ex.ToString(), LogLevel.Warn);
        }
    }

    static bool Prefix_saveWholeBackup()
    {
        Monitor.Log("bypass saveWholeBackup()");
        return false;
    }

    static bool Prefix_emergencyBackup()
    {
        Monitor.Log("bypass Game1.emergencyBackup()");
        return false;
    }
}
