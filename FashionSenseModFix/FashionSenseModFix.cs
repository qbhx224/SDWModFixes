using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>Fashion Sense 安卓捏脸界面、滑块数字和套装命名修复。</summary>
public sealed class FashionSenseModFix : IMobileFixPlugin
{
    private static IMonitor Monitor = null!;
    private static FieldInfo? SliderInput;
    private static FieldInfo? NameTextBox;
    private static FieldInfo? NameCallbackMenu;
    private static MethodInfo? EvaluateName;
    private static readonly ConditionalWeakTable<object, StrongBox<string>> ObservedNames = new();

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.FashionSense, assembly => OnAsmLoaded(assembly, registry.CreateHarmony("SDWModFixes.FashionSenseModFix")));
    }

    private static void OnAsmLoaded(Assembly assembly, Harmony harmony)
    {
        Monitor.Log("[ModFixPlugin] start FashionSense ModFix");
        try
        {
            if (assembly.GetType("FashionSense.Framework.Patches.Menus.CharacterCustomizationPatch") is { } customization
                && AccessTools.Method(customization, "Apply") is { } apply)
            {
                harmony.Patch(apply, prefix: new HarmonyMethod(typeof(FashionSenseModFix), nameof(Prefix_Apply)));
            }

            if (assembly.GetType("FashionSense.Framework.UI.Components.SimpleSlider") is { } slider
                && slider.FirstConstructor(static _ => true) is { } constructor)
            {
                SliderInput = AccessTools.Field(slider, "input");
                if (SliderInput is not null)
                    harmony.Patch(constructor, postfix: new HarmonyMethod(typeof(FashionSenseModFix), nameof(Postfix_SliderConstructor)));
            }

            Monitor.Log("[ModFixPlugin] successfully FashionSense ModFix");
        }
        catch (Exception ex)
        {
            Monitor.Log(ex.ToString(), LogLevel.Error);
        }

        PatchNameMenu(assembly, harmony);
    }

    private static bool Prefix_Apply()
    {
        Monitor.Log("start prefix Apply(harmony)");
        Monitor.Log("done prefix Apply(harmony)");

        return false;
    }

    private static void Postfix_SliderConstructor(object __instance)
    {
        if (SliderInput?.GetValue(__instance) is TextBox input)
        {
            input.drawBackground = false;
            input.Y -= 12;
        }
    }

    private static void PatchNameMenu(Assembly assembly, Harmony harmony)
    {
        if (assembly.GetType("FashionSense.Framework.UI.NameMenu") is not { } nameMenu
            || AccessTools.Field(nameMenu, "_textBox") is not { } textBox
            || AccessTools.DeclaredMethod(nameMenu, "EvaluateName", Type.EmptyTypes) is not { } evaluate)
            return;

        NameTextBox = textBox;
        NameCallbackMenu = AccessTools.Field(nameMenu, "_callbackMenu");
        EvaluateName = evaluate;
        try
        {
            if (AccessTools.DeclaredMethod(nameMenu, nameof(IClickableMenu.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)]) is { } click)
                harmony.Patch(click, prefix: new HarmonyMethod(typeof(FashionSenseModFix), nameof(Prefix_NameMenuClick)));
            if (AccessTools.DeclaredMethod(nameMenu, nameof(IClickableMenu.draw), [typeof(SpriteBatch)]) is { } draw)
                harmony.Patch(draw,
                    prefix: new HarmonyMethod(typeof(FashionSenseModFix), nameof(Prefix_NameMenuDraw)),
                    postfix: new HarmonyMethod(typeof(FashionSenseModFix), nameof(Postfix_NameMenuDraw)));
        }
        catch (Exception ex)
        {
            Monitor.Log($"[FashionSenseModFix] Couldn't patch NameMenu: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_NameMenuClick(IClickableMenu __instance, int __0, int __1)
    {
        RefreshName(__instance, force: true);
        if (__instance.upperRightCloseButton?.containsPoint(__0, __1) != true || !__instance.readyToClose()
            || NameCallbackMenu?.GetValue(__instance) is not IClickableMenu callbackMenu)
            return true;

        if (Game1.keyboardDispatcher is { Subscriber: TextBox box } dispatcher && ReferenceEquals(NameTextBox?.GetValue(__instance), box))
        {
            box.Selected = false;
            dispatcher.Subscriber = null;
        }

        Game1.activeClickableMenu = callbackMenu;
        __instance.exitThisMenu(true);
        return false;
    }

    private static void Prefix_NameMenuDraw(object __instance) => RefreshName(__instance, force: false);

    private static void Postfix_NameMenuDraw(IClickableMenu __instance, SpriteBatch __0)
    {
        if (__instance.upperRightCloseButton is not { } closeButton)
            return;

        int x = Math.Max(8, Game1.uiViewport.Width - 68 - Math.Max(Game1.xEdge, 12));
        closeButton.bounds = new Rectangle(x, 12, 68, 68);
        closeButton.draw(__0);
    }

    private static void RefreshName(object menu, bool force)
    {
        if (NameTextBox?.GetValue(menu) is not TextBox textBox || EvaluateName is not { } evaluate)
            return;

        StrongBox<string> lastName = ObservedNames.GetOrCreateValue(menu);
        string text = textBox.Text;
        if (!force && string.Equals(lastName.Value, text, StringComparison.Ordinal))
            return;

        lastName.Value = text;
        try
        {
            evaluate.Invoke(menu, null);
        }
        catch (TargetInvocationException ex)
        {
            Monitor.LogOnce($"[FashionSenseModFix] Couldn't refresh the outfit name: {ex.InnerException?.Message ?? ex.Message}", LogLevel.Warn);
        }
    }
}
