using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley.Menus;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>FashionSense 安卓修复：CharacterCustomization.Apply 拦截 + SimpleSlider 数字输入框对齐修正。</summary>
public sealed class FashionSenseModFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    // cache type
    static Type CharacterCustomizationPatch_Type;
    static Type SimpleSlider_Type;

    public int ApiVersion => 1;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.FashionSense, OnAsmLoaded);
    }

    static void OnAsmLoaded(Assembly assembly)
    {
        Monitor.Log("[ModFixPlugin] start FashionSense ModFix");
        try
        {
            var harmony = new Harmony("SDWModFixes.FashionSenseModFix");

            CharacterCustomizationPatch_Type = assembly.GetType("FashionSense.Framework.Patches.Menus.CharacterCustomizationPatch");
            SimpleSlider_Type = assembly.GetType("FashionSense.Framework.UI.Components.SimpleSlider");

            {
                var Apply_Method = AccessTools.Method(CharacterCustomizationPatch_Type, "Apply");
                harmony.Patch(Apply_Method, prefix: AccessTools.Method(typeof(FashionSenseModFix), nameof(Prefix_Apply)));
            }

            {
                var SimpleSlider_Ctor = SimpleSlider_Type.FirstConstructor((m) => true);
                harmony.Patch(SimpleSlider_Ctor,
                    postfix: AccessTools.Method(typeof(FashionSenseModFix), nameof(SimpleSlider_Ctor_Postfix)));
            }

            Monitor.Log("[ModFixPlugin] successfully FashionSense ModFix");
        }
        catch (Exception ex)
        {
            Monitor.Log(ex.ToString(), LogLevel.Error);
        }
    }

    static bool Prefix_Apply(Harmony harmony)
    {
        Monitor.Log("start prefix Apply(harmony)");
        Monitor.Log("done prefix Apply(harmony)");

        return false;
    }

    static FieldInfo input_fieldInfo;
    static void SimpleSlider_Ctor_Postfix(object __instance, Rectangle bounds, int min, int max)
    {
        if (input_fieldInfo == null)
            input_fieldInfo = AccessTools.Field(SimpleSlider_Type, "input");

        var inputTextbox = input_fieldInfo.GetValue(__instance) as TextBox;
        inputTextbox.drawBackground = false;
        inputTextbox.Y -= 12; // fix text number align to center
    }
}
