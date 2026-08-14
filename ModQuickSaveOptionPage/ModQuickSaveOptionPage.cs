using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley.Menus;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>QuickSave 安卓修复：选项页插入快存按钮（插件化后自行补丁 OptionsPage 构造函数）。</summary>
public sealed class ModQuickSaveOptionPage : IMobileFixPlugin
{
    static string QuickSaveButtonText = "Quick Save";
    static string LoadQuickSaveButtonText = "Load Last Quick Save";
    static bool m_isQuickSaveModAvailable = false;
    static Assembly modAssembly;
    static Type MainType;
    static MethodInfo TrySaveMethod;
    static MethodInfo TryLoadMethod;
    static IMonitor Monitor;

    public int ApiVersion => 1;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.QuickSave, (asm) =>
        {
            m_isQuickSaveModAvailable = true;
            modAssembly = asm;
            MainType = modAssembly.GetType("QuickSave.Lib.Main");
            TrySaveMethod = AccessTools.Method(MainType, "TrySave");
            TryLoadMethod = AccessTools.Method(MainType, "TryLoad");
        });

        //原由 SMAPI 核心 OptionsPageFacade 调用 SetupOptionPage，插件化后自行补丁构造函数
        var harmony = new Harmony("SDWModFixes.ModQuickSaveOptionPage");
        harmony.Patch(
            original: AccessTools.Constructor(typeof(OptionsPage),
                [typeof(int), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float)]),
            postfix: new(typeof(ModQuickSaveOptionPage), nameof(Postfix_OptionsPage_Ctor))
        );
    }

    static void Postfix_OptionsPage_Ctor(OptionsPage __instance, ref List<OptionsElement> ___options)
    {
        SetupOptionPage(__instance, ref ___options);
    }

    static OptionsPage m_optionPage;
    static void SetupOptionPage(OptionsPage page, ref List<OptionsElement> options)
    {
        if (!m_isQuickSaveModAvailable)
            return;

        m_optionPage = page;
        var btnQuickSave = new OptionsButton(QuickSaveButtonText, OnClickQuickSave);
        var btnLoadQuickSave = new OptionsButton(LoadQuickSaveButtonText, OnClickLoadQuickSave);
        options.Insert(2, btnQuickSave);
        options.Insert(3, btnLoadQuickSave);
    }

    static void TryCloseMenu()
    {
        if (m_optionPage == null)
            return;

        var OnTapCloseButtonMethod = AccessTools.Method(m_optionPage.GetType(), "OnTapCloseButton");
        OnTapCloseButtonMethod.Invoke(m_optionPage, []);
    }

    static void OnClickQuickSave()
    {
        try
        {
            TrySaveMethod.Invoke(null, null);
            TryCloseMenu();
        }
        catch (Exception ex)
        {
            Monitor.Log($"Error invoking QuickSave TrySave(): {ex}", LogLevel.Error);
        }
    }

    static void OnClickLoadQuickSave()
    {
        try
        {
            TryLoadMethod.Invoke(null, null);
            TryCloseMenu();
        }
        catch (Exception ex)
        {
            Monitor.Log($"Error invoking QuickSave TryLoad(): {ex}", LogLevel.Error);
        }
    }
}
