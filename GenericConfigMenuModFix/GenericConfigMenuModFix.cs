using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Mobile;
using StardewModdingAPI.Utilities;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>
/// GenericModConfigMenu 安卓修复：
/// 1. OnRendered 只在 Overlays 阶段执行，修复配置界面被遮挡或点击错层；
/// 2. 解除 SpecificModConfigMenu 在 Android 上隐藏按键绑定（SButton / KeybindList）的限制；
/// 3. 接管 KeybindOverlay，在触屏上提供原生星露谷木框选键面板（同时兼容实体键盘录入）。
/// </summary>
public sealed class GenericConfigMenuModFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    static IMobileFixRegistry Registry = null!;
    static MethodInfo? ModEntry_OnRendered_MethodInfo;

    // Active touch picker attached to GMCM's currently open KeybindOverlay instance
    static object? ActiveOverlayInstance;
    static GmcmTouchKeyPicker? ActiveTouchPicker;
    static FieldInfo? KeybindOverlayKeybindsField;
    static MethodInfo? KeybindOverlayExitMethod;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        Registry = registry;
        registry.RegisterOnModLoaded(DllNames.GenericModConfigMenu, OnModLoaded);
        registry.OnLifecycleChanged += evt =>
        {
            if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
            {
                ActiveOverlayInstance = null;
                ActiveTouchPicker = null;
            }
        };
    }

    static void OnModLoaded(Assembly asm)
    {
        Monitor.Log("[ModFixPlugin] Start GenericModConfigFix");

        var harmony = Registry.CreateHarmony("SDWModFixes.GenericConfigMenuModFix");

        // 1. Render-step redirect to Overlays
        try
        {
            var modEntry = asm.GetType("GenericModConfigMenu.Mod");
            ModEntry_OnRendered_MethodInfo = modEntry is not null ? AccessTools.Method(modEntry, "OnRendered") : null;
            if (ModEntry_OnRendered_MethodInfo is not null)
            {
                harmony.Patch(
                    original: ModEntry_OnRendered_MethodInfo,
                    prefix: new(typeof(GenericConfigMenuModFix), nameof(ModEntry_OnRendered))
                );
                Registry.OnRenderedStep += SCore_OnRenderedStepEvent;
                Monitor.Log("Patch ModEntry.OnRendered()");
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[GenericConfigMenuModFix] Failed patching OnRendered: {ex.Message}", LogLevel.Error);
        }

        // 2. Unlock SButton / KeybindList rows in SpecificModConfigMenu on Android
        try
        {
            Type? specificMenuType = asm.GetType("GenericModConfigMenu.Framework.SpecificModConfigMenu");
            if (specificMenuType is not null)
            {
                int patchedCtors = 0;
                foreach (ConstructorInfo ctor in specificMenuType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    harmony.Patch(
                        original: ctor,
                        transpiler: new HarmonyMethod(typeof(GenericConfigMenuModFix), nameof(Transpile_SpecificModConfigMenu_UnlockKeybinds))
                    );
                    patchedCtors++;
                }
                Monitor.Log($"[GenericConfigMenuModFix] Patched {patchedCtors} SpecificModConfigMenu constructor(s) to show keybind options on Android.");
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[GenericConfigMenuModFix] Failed unlocking Android keybinds in GMCM: {ex.Message}", LogLevel.Warn);
        }

        // 3. Replace KeybindOverlay interaction with touch-friendly Stardew key picker
        try
        {
            Type? overlayType = asm.GetType("GenericModConfigMenu.Framework.Overlays.KeybindOverlay");
            if (overlayType is not null)
            {
                KeybindOverlayKeybindsField = AccessTools.Field(overlayType, "Keybinds");
                KeybindOverlayExitMethod = AccessTools.Method(overlayType, "Exit", [typeof(bool)])
                    ?? AccessTools.Method(overlayType, "Exit");

                ConstructorInfo? overlayCtor = overlayType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault();
                MethodInfo? overlayDraw = AccessTools.Method(overlayType, "Draw", [typeof(SpriteBatch)]);
                MethodInfo? overlayClick = AccessTools.Method(overlayType, "OnLeftClick", [typeof(int), typeof(int)]);
                MethodInfo? overlayBtns = AccessTools.Method(overlayType, "OnButtonsChanged", [typeof(ButtonsChangedEventArgs)]);

                if (overlayCtor is not null && overlayDraw is not null && overlayClick is not null && KeybindOverlayKeybindsField is not null && KeybindOverlayExitMethod is not null)
                {
                    harmony.Patch(overlayCtor, postfix: new HarmonyMethod(typeof(GenericConfigMenuModFix), nameof(Postfix_KeybindOverlay_Ctor)));
                    harmony.Patch(overlayDraw, prefix: new HarmonyMethod(typeof(GenericConfigMenuModFix), nameof(Prefix_KeybindOverlay_Draw)));
                    harmony.Patch(overlayClick, prefix: new HarmonyMethod(typeof(GenericConfigMenuModFix), nameof(Prefix_KeybindOverlay_OnLeftClick)));
                    if (overlayBtns is not null)
                        harmony.Patch(overlayBtns, prefix: new HarmonyMethod(typeof(GenericConfigMenuModFix), nameof(Prefix_KeybindOverlay_OnButtonsChanged)));

                    Monitor.Log("[GenericConfigMenuModFix] Installed Stardew touchscreen keybind picker for GMCM KeybindOverlay.");
                }
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[GenericConfigMenuModFix] Failed hooking KeybindOverlay: {ex.Message}", LogLevel.Warn);
        }

        Monitor.Log("[ModFixPlugin] Done GenericModConfigFix");
    }

    private static void SCore_OnRenderedStepEvent(MobileRenderStep step)
    {
        if (Registry.CurrentRenderedStep == MobileRenderStep.Overlays && ModEntry_OnRendered_MethodInfo is not null)
        {
            IMod? mod = Registry.GetMod("spacechase0.GenericModConfigMenu");
            if (mod != null)
                ModEntry_OnRendered_MethodInfo.Invoke(mod, [null, new RenderedEventArgs()]);
        }
    }

    static bool ModEntry_OnRendered(object sender, RenderedEventArgs e)
    {
        return Registry.CurrentRenderedStep == MobileRenderStep.Overlays;
    }

    /// <summary>
    /// Replaces <c>Constants.TargetPlatform == GamePlatform.Android</c> checks inside SpecificModConfigMenu
    /// ONLY when the branch creates a <c>SpaceShared.UI.Label</c> (i.e. <c>SButton</c> / <c>KeybindList</c> options),
    /// leaving Textbox/Intbox/Floatbox handling untouched.
    /// </summary>
    static IEnumerable<CodeInstruction> Transpile_SpecificModConfigMenu_UnlockKeybinds(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = new(instructions);
        MethodInfo? targetPlatformGetter = AccessTools.PropertyGetter(typeof(Constants), nameof(Constants.TargetPlatform));
        if (targetPlatformGetter is null)
            return code;

        int unlocked = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].Calls(targetPlatformGetter))
            {
                bool createsLabel = false;
                int limit = Math.Min(code.Count, i + 10);
                for (int j = i + 1; j < limit; j++)
                {
                    if (code[j].opcode == OpCodes.Newobj
                        && code[j].operand is ConstructorInfo ctor
                        && ctor.DeclaringType?.FullName == "SpaceShared.UI.Label")
                    {
                        createsLabel = true;
                        break;
                    }
                }

                if (createsLabel)
                {
                    code[i] = new CodeInstruction(OpCodes.Ldc_I4_1).WithLabels(code[i].labels);
                    unlocked++;
                }
            }
        }

        if (unlocked > 0)
            Monitor.Log($"[GenericConfigMenuModFix] Unlocked {unlocked} Android keybind UI branch(es) in SpecificModConfigMenu.", LogLevel.Trace);

        return code;
    }

    static void Postfix_KeybindOverlay_Ctor(object __instance, Keybind[] __0, bool __1, string __2)
    {
        ActiveOverlayInstance = __instance;
        ActiveTouchPicker = new GmcmTouchKeyPicker(
            initialKeybinds: __0,
            singleButtonOnly: __1,
            optionName: __2,
            commitAndClose: selected =>
            {
                try
                {
                    if (KeybindOverlayKeybindsField?.GetValue(__instance) is List<Keybind> list)
                    {
                        list.Clear();
                        list.AddRange(selected);
                    }
                    KeybindOverlayExitMethod?.Invoke(__instance, [true]);
                }
                catch (Exception ex)
                {
                    Monitor.Log($"[GenericConfigMenuModFix] Failed committing touch keybind: {ex.Message}", LogLevel.Warn);
                }
                finally
                {
                    if (ReferenceEquals(ActiveOverlayInstance, __instance))
                    {
                        ActiveOverlayInstance = null;
                        ActiveTouchPicker = null;
                    }
                }
            },
            cancelAndClose: () =>
            {
                try
                {
                    KeybindOverlayExitMethod?.Invoke(__instance, [false]);
                }
                catch { }
                finally
                {
                    if (ReferenceEquals(ActiveOverlayInstance, __instance))
                    {
                        ActiveOverlayInstance = null;
                        ActiveTouchPicker = null;
                    }
                }
            }
        );
    }

    static bool Prefix_KeybindOverlay_Draw(object __instance, SpriteBatch __0)
    {
        if (ReferenceEquals(ActiveOverlayInstance, __instance) && ActiveTouchPicker is not null && __0 is not null)
        {
            ActiveTouchPicker.Draw(__0);
            return false;
        }
        return true;
    }

    static bool Prefix_KeybindOverlay_OnLeftClick(object __instance, int __0, int __1)
    {
        if (ReferenceEquals(ActiveOverlayInstance, __instance) && ActiveTouchPicker is not null)
        {
            ActiveTouchPicker.OnLeftClick(__0, __1);
            return false;
        }
        return true;
    }

    static bool Prefix_KeybindOverlay_OnButtonsChanged(object __instance, ButtonsChangedEventArgs __0)
    {
        if (ReferenceEquals(ActiveOverlayInstance, __instance) && ActiveTouchPicker is not null && __0 is not null)
        {
            ActiveTouchPicker.OnButtonsChanged(__0);
            return false;
        }
        return true;
    }
}
