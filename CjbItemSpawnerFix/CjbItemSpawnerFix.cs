using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

public sealed class CjbItemSpawnerFix : IMobileFixPlugin
{
    private const string ItemMenuName = "CJBItemSpawner.Framework.ItemMenu";
    private const int RowSwipePixels = 48;
    private static readonly MethodInfo? ShowKeyboard = AccessTools.Method(typeof(TextBox), "ShowAndroidKeyboard", Type.EmptyTypes);
    private static readonly MethodInfo? HideStatusBar = AccessTools.Method(typeof(TextBox), "HideStatusBar", Type.EmptyTypes);
    private static readonly DeferredTouch Touch = new();
    private static IMonitor Monitor = null!;
    private static FieldInfo? UpArrow;
    private static FieldInfo? DownArrow;
    private static FieldInfo? SearchBox;
    private static FieldInfo? ExplicitSearchSelection;
    private static FieldInfo? CategoryDropdown;
    private static MethodInfo? IsDropdownExpanded;
    private static MethodInfo? CanScrollUp;
    private static MethodInfo? CanScrollDown;
    private static MethodInfo? ScrollView;
    private static ItemGrabMenu? SwipeMenu;
    private static float PageAnchorY;
    private static bool Dragged;
    private static int ResetTouch;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        var patch = new MobilePatch(registry.CreateHarmony("SDWModFixes.CjbItemSpawnerFix"), Monitor, typeof(CjbItemSpawnerFix));
        registry.RegisterOnModLoaded(DllNames.CjbItemSpawner, asm => OnModLoaded(asm, patch));
        registry.OnLifecycleChanged += OnLifecycleChanged;
    }

    private static void OnModLoaded(Assembly asm, MobilePatch patch)
    {
        if (asm.GetType(ItemMenuName) is not { } menuType)
            return;

        UpArrow = AccessTools.Field(menuType, "UpArrow");
        DownArrow = AccessTools.Field(menuType, "DownArrow");
        SearchBox = AccessTools.Field(menuType, "SearchBox");
        ExplicitSearchSelection = AccessTools.Field(menuType, "IsSearchBoxSelectedExplicitly");
        CategoryDropdown = AccessTools.Field(menuType, "CategoryDropdown");
        IsDropdownExpanded = CategoryDropdown is { } dropdown ? AccessTools.PropertyGetter(dropdown.FieldType, "IsExpanded") : null;
        CanScrollUp = AccessTools.PropertyGetter(menuType, "CanScrollUp");
        CanScrollDown = AccessTools.PropertyGetter(menuType, "CanScrollDown");
        ScrollView = AccessTools.Method(menuType, "ScrollView", [typeof(int), typeof(bool)]);

        foreach (ConstructorInfo constructor in AccessTools.GetDeclaredConstructors(typeof(ItemGrabMenu)))
        {
            ParameterInfo[] parameters = constructor.GetParameters();
            if (!parameters.Any(parameter => parameter.Name == "storageCapacity" && parameter.ParameterType == typeof(int)))
                continue;
            bool hasRows = parameters.Any(parameter => parameter.Name == "numRows" && parameter.ParameterType == typeof(int));
            patch.Apply(constructor, prefix: hasRows ? nameof(Prefix_InventoryWithRows) : nameof(Prefix_Inventory));
        }

        patch.Apply(AccessTools.DeclaredMethod(menuType, "InitializeComponents", Type.EmptyTypes), postfix: nameof(Postfix_InitializeComponents));
        patch.Apply(AccessTools.DeclaredMethod(menuType, nameof(IClickableMenu.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)]),
            prefix: nameof(Prefix_ReceiveLeftClick));
        patch.Apply(AccessTools.DeclaredMethod(menuType, nameof(IClickableMenu.draw), [typeof(SpriteBatch)]), postfix: nameof(Postfix_Draw));
        patch.Apply(AccessTools.DeclaredMethod(menuType, "SelectSearchBox", [typeof(bool)]), postfix: nameof(Postfix_SelectSearchBox));
        patch.Apply(AccessTools.DeclaredMethod(menuType, "DeselectSearchBox", [typeof(bool)]), postfix: nameof(Postfix_DeselectSearchBox));
        if (ExplicitSearchSelection is not null)
        {
            patch.Apply(AccessTools.DeclaredMethod(menuType, nameof(IClickableMenu.performHoverAction), [typeof(int), typeof(int)]),
                prefix: nameof(Prefix_Hover), finalizer: nameof(Finalizer_Hover));
        }
        if (ScrollView is not null)
            patch.Apply(AccessTools.Method(typeof(TouchPanel), nameof(TouchPanel.GetState), Type.EmptyTypes), postfix: nameof(Postfix_GetTouchState));
    }

    private static bool IsItemMenu(object? menu) => menu?.GetType().FullName == ItemMenuName;

    private static void Prefix_Inventory(ItemGrabMenu __instance, ref int storageCapacity)
    {
        if (IsItemMenu(__instance))
            storageCapacity = 36;
    }

    private static void Prefix_InventoryWithRows(ItemGrabMenu __instance, ref int storageCapacity, ref int numRows)
    {
        if (IsItemMenu(__instance))
        {
            storageCapacity = 36;
            numRows = 3;
        }
    }

    private static void Postfix_InitializeComponents(ItemGrabMenu __instance)
    {
        EnsureTrashCan(__instance);
        if (__instance.ItemsToGrabMenu is not { } items)
            return;

        int? trashCenterX = __instance.inventory?.trashCan?.bounds.Center.X;
        int fallbackX = items.xPositionOnScreen + items.width + 8;
        int centerY = items.inventory is { Count: > 23 } slots && slots[23] is { } slot
            ? slot.bounds.Center.Y
            : items.yPositionOnScreen + items.height / 2;

        PositionArrow(UpArrow?.GetValue(__instance) as ClickableTextureComponent, trashCenterX, fallbackX, centerY - 60);
        PositionArrow(DownArrow?.GetValue(__instance) as ClickableTextureComponent, trashCenterX, fallbackX, centerY + 60);
    }

    private static void Prefix_ReceiveLeftClick(ItemGrabMenu __instance) => EnsureTrashCan(__instance);

    private static void EnsureTrashCan(ItemGrabMenu menu)
    {
        // Keep base.trashCan non-null with empty bounds so CJB's PC-only TrashHeldItem() is never triggered on Android
        // (Android's native InventoryMenu.trashCan already handles dragging/tapping items into the trash can cleanly,
        // and avoids MenuWithInventoryCompat.heldItem type confusion on ItemGrabMenu subclasses).
        // Unconditionally zero bounds even if SMAPI's MenuWithInventoryCompat.EnsureTrashCanInitialized populated it.
        if (menu.trashCan is null)
            menu.trashCan = new ClickableTextureComponent(Rectangle.Empty, Game1.mouseCursors, Rectangle.Empty, 1f);
        else
            menu.trashCan.bounds = Rectangle.Empty;
    }

    private static void PositionArrow(ClickableTextureComponent? arrow, int? trashCenterX, int fallbackX, int centerY)
    {
        if (arrow is null)
            return;

        int x = trashCenterX.HasValue ? trashCenterX.Value - arrow.bounds.Width / 2 : fallbackX;
        arrow.bounds.X = Math.Clamp(x, 0, Math.Max(0, Game1.uiViewport.Width - arrow.bounds.Width - 8));
        arrow.bounds.Y = Math.Clamp(centerY - arrow.bounds.Height / 2, 0, Math.Max(0, Game1.uiViewport.Height - arrow.bounds.Height));
    }

    private static bool DropdownIsOpen(object menu)
        => CategoryDropdown?.GetValue(menu) is { } dropdown && IsDropdownExpanded?.Invoke(dropdown, null) is true;

    private static void Postfix_Draw(ItemGrabMenu __instance, SpriteBatch __0)
    {
        if (DropdownIsOpen(__instance))
            return;

        if (CanScrollUp?.Invoke(__instance, null) is true && UpArrow?.GetValue(__instance) is ClickableTextureComponent up)
            up.draw(__0);
        if (CanScrollDown?.Invoke(__instance, null) is true && DownArrow?.GetValue(__instance) is ClickableTextureComponent down)
            down.draw(__0);
    }

    private static void Postfix_SelectSearchBox(object __instance, bool __0)
    {
        if (__0 && !KeyboardInput.IsVisible && SearchBox?.GetValue(__instance) is TextBox search)
            InvokeTextBoxMethod(ShowKeyboard, search);
    }

    private static void Postfix_DeselectSearchBox(object __instance)
    {
        if (SearchBox?.GetValue(__instance) is TextBox search)
            InvokeTextBoxMethod(HideStatusBar, search);
    }

    private static void InvokeTextBoxMethod(MethodInfo? method, TextBox search)
    {
        try
        {
            method?.Invoke(search, null);
        }
        catch (TargetInvocationException ex)
        {
            Monitor.LogOnce($"[CjbItemSpawnerFix] {method?.Name} failed: {ex.InnerException?.Message ?? ex.Message}", LogLevel.Warn);
        }
    }

    private static void Prefix_Hover(object __instance, out bool __state)
    {
        __state = ExplicitSearchSelection?.GetValue(__instance) is false;
        if (__state)
            ExplicitSearchSelection?.SetValue(__instance, true);
    }

    private static void Finalizer_Hover(object __instance, bool __state)
    {
        if (__state)
            ExplicitSearchSelection?.SetValue(__instance, false);
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
            Interlocked.Exchange(ref ResetTouch, 1);
    }

    [HarmonyAfter(["SDWModFixes.ScreenKeyOverlay", "SDWModFixes.LookupAnythingFix"])]
    private static void Postfix_GetTouchState(ref TouchCollection __result)
    {
        if (Interlocked.Exchange(ref ResetTouch, 0) != 0)
        {
            Touch.Reset();
            SwipeMenu = null;
        }

        if (Touch.DeliverRelease(ref __result))
            return;

        if (Touch.TryRead(__result, out TouchLocation touch))
        {
            UpdateSwipe(ref __result, touch);
            return;
        }
        SwipeMenu = null;

        if (!DeferredTouch.TryGetSinglePress(__result, out touch)
            || DeferredTouch.FrontMenu() is not ItemGrabMenu menu
            || !IsItemMenu(menu)
            || menu.heldItem is not null
            || menu.ItemsToGrabMenu?.inventory is not { } slots
            || DropdownIsOpen(menu))
            return;

        Vector2 position = DeferredTouch.ToMenuPosition(touch.Position);
        if (!slots.Any(slot => slot?.bounds.Contains((int)position.X, (int)position.Y) == true)
            || IsOverArrow(menu, UpArrow, position)
            || IsOverArrow(menu, DownArrow, position))
            return;

        SwipeMenu = menu;
        PageAnchorY = position.Y;
        Dragged = false;
        Touch.Start(touch);
        Touch.Consume(ref __result, touch);
    }

    private static void UpdateSwipe(ref TouchCollection touches, TouchLocation touch)
    {
        ItemGrabMenu? menu = SwipeMenu;
        if (menu is null || !ReferenceEquals(menu, DeferredTouch.FrontMenu()) || menu.heldItem is not null || DropdownIsOpen(menu))
        {
            SwipeMenu = null;
            Touch.Consume(ref touches, touch);
            return;
        }

        Vector2 position = DeferredTouch.ToMenuPosition(touch.Position);
        float distance = PageAnchorY - position.Y;
        int rows = (int)(distance / RowSwipePixels);
        if (rows != 0)
        {
            Dragged = true;
            PageAnchorY -= rows * RowSwipePixels;
            try
            {
                int direction = Math.Sign(rows);
                object[] arguments = [direction, true];
                for (int row = 0; row < Math.Abs(rows); row++)
                {
                    MethodInfo? canScroll = direction > 0 ? CanScrollDown : CanScrollUp;
                    if (canScroll?.Invoke(menu, null) is false)
                        break;
                    ScrollView?.Invoke(menu, arguments);
                }
            }
            catch (TargetInvocationException ex)
            {
                Monitor.LogOnce($"[CjbItemSpawnerFix] Touch scrolling failed: {ex.InnerException?.Message ?? ex.Message}", LogLevel.Warn);
            }
        }

        if (touch.State == TouchLocationState.Released && !Dragged)
        {
            Vector2 origin = DeferredTouch.ToMenuPosition(Touch.Origin);
            if (Vector2.DistanceSquared(origin, position) < RowSwipePixels * RowSwipePixels)
            {
                Touch.Replay(ref touches, touch);
                return;
            }
        }

        Touch.Consume(ref touches, touch);
    }

    private static bool IsOverArrow(ItemGrabMenu menu, FieldInfo? field, Vector2 pos)
        => field?.GetValue(menu) is ClickableComponent arrow && arrow.bounds.Contains((int)pos.X, (int)pos.Y);
}
