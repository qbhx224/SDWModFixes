using System.Collections;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewValley.Menus;
using static SDWModFixes.MobileModUiFixPlugin;

namespace SDWModFixes;

/// <summary>
/// Adds vertical touch-swipe scrolling for PC mod menus that only implement <see cref="IClickableMenu.receiveScrollWheelAction"/>
/// (such as Alternative Textures' CatalogueMenu, PaintBucketMenu, and SprayCanMenu).
/// </summary>
internal static class TouchScrollAdapter
{
    private const int StepPixels = 48;
    private const string AtCatalogueMenu = "AlternativeTextures.Framework.UI.CatalogueMenu";
    private const string AtPaintBucketMenu = "AlternativeTextures.Framework.UI.PaintBucketMenu";
    private const string AtSprayCanMenu = "AlternativeTextures.Framework.UI.SprayCanMenu";

    private static readonly DeferredTouch Touch = new();
    private static IMonitor Monitor = null!;
    private static IClickableMenu? ActiveMenu;
    private static float AnchorY;
    private static bool Dragged;

    // Cached reflection for Alternative Textures CatalogueMenu safety & dropdown guard
    private static Type? CachedCatalogueType;
    private static FieldInfo? CatalogueFilterField;
    private static PropertyInfo? FilterIsClickedProp;
    private static FieldInfo? CatalogueShowingTexturesField;
    private static FieldInfo? CatalogueDisplayedObjectsField;
    private static FieldInfo? CatalogueObjectIndexField;

    internal static void Init(IMonitor monitor) => Monitor = monitor;

    private static bool IsScrollTarget(IClickableMenu menu)
    {
        string? name = menu.GetType().FullName;
        return name is AtCatalogueMenu or AtPaintBucketMenu or AtSprayCanMenu;
    }

    internal static bool HandleTouch(ref TouchCollection touches)
    {
        if (Touch.DeliverRelease(ref touches))
            return true;

        if (Touch.TryRead(touches, out TouchLocation touch))
        {
            UpdateSwipe(ref touches, touch);
            return true;
        }

        ActiveMenu = null;
        if (IsKeyboardOpen
            || !DeferredTouch.TryGetSinglePress(touches, out touch)
            || GetFrontMenu() is not { } menu
            || !IsScrollTarget(menu))
            return false;

        Vector2 position = DeferredTouch.ToMenuPosition(touch.Position);
        if (TextInputAdapter.IsPointInVisibleBox(position) || IsCatalogueDropdownOpen(menu))
            return false;

        Vector2 logicalPosition = MapScreenToMenuLogical(menu, position);
        Rectangle menuBounds = new(menu.xPositionOnScreen, menu.yPositionOnScreen, menu.width, menu.height);
        if (!menuBounds.Contains((int)logicalPosition.X, (int)logicalPosition.Y))
            return false;

        ActiveMenu = menu;
        AnchorY = position.Y;
        Dragged = false;
        Touch.Start(touch);
        Touch.Consume(ref touches, touch);
        return true;
    }

    private static bool AutoFitMapperResolved;
    private static System.Reflection.MethodInfo? AutoFitMapMethod;

    private static Vector2 MapScreenToMenuLogical(IClickableMenu menu, Vector2 screenPosition)
    {
        try
        {
            if (!AutoFitMapperResolved)
            {
                AutoFitMapperResolved = true;
                Type? autoFitType = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => a.GetType("SDWModFixes.MenuAutoFitPlugin", throwOnError: false))
                    .FirstOrDefault(t => t is not null);
                AutoFitMapMethod = autoFitType?.GetMethod(
                    "TryMapScreenToLogical",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            }

            if (AutoFitMapMethod is not null)
            {
                object?[] args = [menu, screenPosition, default(Vector2)];
                if (AutoFitMapMethod.Invoke(null, args) is true && args[2] is Vector2 mapped)
                    return mapped;
            }
        }
        catch { }

        return screenPosition;
    }

    private static void UpdateSwipe(ref TouchCollection touches, TouchLocation touch)
    {
        IClickableMenu? menu = ActiveMenu;
        if (menu is null || !ReferenceEquals(menu, GetFrontMenu()) || IsKeyboardOpen || IsCatalogueDropdownOpen(menu))
        {
            ActiveMenu = null;
            Touch.Consume(ref touches, touch);
            return;
        }

        Vector2 position = DeferredTouch.ToMenuPosition(touch.Position);
        float distance = AnchorY - position.Y;
        int steps = (int)(distance / StepPixels);
        if (steps != 0)
        {
            Dragged = true;
            AnchorY -= steps * StepPixels;
            // Swiping finger up (distance > 0) scrolls content down -> negative scroll wheel delta.
            int wheelDelta = steps > 0 ? -120 : 120;
            int count = Math.Abs(steps);
            for (int i = 0; i < count; i++)
            {
                try
                {
                    if (!CanScrollCatalogue(menu))
                        break;
                    menu.receiveScrollWheelAction(wheelDelta);
                    ClampCatalogueObjectIndex(menu);
                }
                catch (Exception ex)
                {
                    Monitor.LogOnce($"[MobileModUiFix] Touch scroll failed in {menu.GetType().FullName}: {ex.Message}", LogLevel.Warn);
                    break;
                }
            }
        }

        if (touch.State == TouchLocationState.Released && !Dragged)
        {
            Vector2 origin = DeferredTouch.ToMenuPosition(Touch.Origin);
            if (Vector2.DistanceSquared(origin, position) < StepPixels * StepPixels)
            {
                Touch.Replay(ref touches, touch);
                return;
            }
        }

        Touch.Consume(ref touches, touch);
    }

    private static void EnsureCatalogueFields(IClickableMenu menu)
    {
        Type type = menu.GetType();
        if (CachedCatalogueType == type)
            return;

        CachedCatalogueType = type;
        CatalogueFilterField = AccessTools.Field(type, "_searchFilterOptions");
        FilterIsClickedProp = CatalogueFilterField is { } f ? AccessTools.Property(f.FieldType, "IsClicked") : null;
        CatalogueShowingTexturesField = AccessTools.Field(type, "_isDisplayingAlternativeTextures");
        CatalogueDisplayedObjectsField = AccessTools.Field(type, "_currentlyDisplayedObjects");
        CatalogueObjectIndexField = AccessTools.Field(type, "_currentObjectIndex");
    }

    private static bool IsCatalogueDropdownOpen(IClickableMenu menu)
    {
        if (menu.GetType().FullName != AtCatalogueMenu)
            return false;
        EnsureCatalogueFields(menu);
        object? dropdown = CatalogueFilterField?.GetValue(menu);
        return dropdown is not null && FilterIsClickedProp?.GetValue(dropdown) is true;
    }

    private static bool CanScrollCatalogue(IClickableMenu menu)
    {
        if (menu.GetType().FullName != AtCatalogueMenu)
            return true;
        EnsureCatalogueFields(menu);
        if (CatalogueShowingTexturesField?.GetValue(menu) is true)
            return true;
        // CatalogueMenu.receiveScrollWheelAction computes Math.Min(_currentObjectIndex, Count - 5),
        // which goes negative when Count < 5; skip scrolling when all objects already fit on screen.
        if (CatalogueDisplayedObjectsField?.GetValue(menu) is ICollection objects && objects.Count <= 5)
            return false;
        return true;
    }

    private static void ClampCatalogueObjectIndex(IClickableMenu menu)
    {
        if (menu.GetType().FullName != AtCatalogueMenu || CatalogueObjectIndexField is null)
            return;
        if (CatalogueObjectIndexField.GetValue(menu) is int idx && idx < 0)
            CatalogueObjectIndexField.SetValue(menu, 0);
    }

    internal static void Reset()
    {
        Touch.Reset();
        ActiveMenu = null;
        Dragged = false;
    }
}
