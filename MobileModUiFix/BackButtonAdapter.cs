using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using static SDWModFixes.MobileModUiFixPlugin;

namespace SDWModFixes;

internal static class BackButtonAdapter
{
    private const int ButtonSize = 68;
    private const int TopMargin = 12;
    private const int HitMargin = 8;
    private const int ReleaseMargin = 16;
    private const int SecondTapWindowMs = 3000;
    private static readonly Rectangle CloseSprite = new(62, 0, 17, 17);
    private static readonly Dictionary<Type, FieldInfo[]> CloseFields = new();
    private static readonly DeferredTouch Touch = new();
    private static IMonitor Monitor = null!;
    private static IClickableMenu? NativeCloseDrawnFor;
    private static DrawnButton? VisibleButton;
    private static IClickableMenu? PressedMenu;
    private static IClickableMenu? PendingCloseMenu;
    private static WeakReference<IClickableMenu>? LastUnchangedMenu;
    private static long LastUnchangedTick;

    internal static bool ApplyPatches(Harmony harmony, IMonitor monitor)
    {
        Monitor = monitor;
        var patch = new MobilePatch(harmony, monitor, typeof(BackButtonAdapter));
        Type component = typeof(ClickableTextureComponent);
        return patch.Apply(AccessTools.DeclaredMethod(component, nameof(ClickableTextureComponent.draw), [typeof(SpriteBatch)]),
                postfix: nameof(Postfix_ComponentDraw))
            && patch.Apply(AccessTools.DeclaredMethod(component, nameof(ClickableTextureComponent.draw),
                    [typeof(SpriteBatch), typeof(Color), typeof(float), typeof(int), typeof(int), typeof(int)]),
                postfix: nameof(Postfix_ComponentDraw));
    }

    internal static void BeginFrame()
    {
        NativeCloseDrawnFor = null;
        VisibleButton = null;
    }

    private static bool IsSupportedMenu(IClickableMenu menu)
    {
        Type menuType = menu.GetType();
        if (menuType.Assembly == typeof(IClickableMenu).Assembly)
            return false;
        if (string.Equals(menuType.Assembly.GetName().Name, "MobileCoopEnhancer", StringComparison.OrdinalIgnoreCase))
            return false;
        return menu is not (DialogueBox or BobberBar or TitleMenu or LoadGameMenu or CharacterCustomization
            or ItemGrabMenu or ShopMenu or GameMenu or Billboard or SpecialOrdersBoard or MineElevatorMenu or MenuWithInventory);
    }

    private static void Postfix_ComponentDraw(ClickableTextureComponent __instance)
    {
        if (!IsDrawingFrame || !__instance.visible || __instance.bounds.Width <= 0 || __instance.bounds.Height <= 0
            || GetFrontMenu() is not { } menu || ReferenceEquals(NativeCloseDrawnFor, menu) || !IsSupportedMenu(menu))
            return;

        if (ReferenceEquals(menu.upperRightCloseButton, __instance))
        {
            NativeCloseDrawnFor = menu;
            return;
        }

        foreach (FieldInfo field in GetCloseFields(menu.GetType()))
        {
            if (ReferenceEquals(field.GetValue(menu), __instance))
            {
                NativeCloseDrawnFor = menu;
                return;
            }
        }
    }

    private static FieldInfo[] GetCloseFields(Type type)
    {
        if (CloseFields.TryGetValue(type, out FieldInfo[]? cached))
            return cached;

        var fields = new List<FieldInfo>();
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (Type? current = type; current is not null && current != typeof(IClickableMenu); current = current.BaseType)
        {
            foreach (FieldInfo field in current.GetFields(Flags))
            {
                string name = field.Name.TrimStart('_');
                if ((name.Equals("upperRightCloseButton", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("closeButton", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("exitButton", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("cancelButton", StringComparison.OrdinalIgnoreCase))
                    && typeof(ClickableTextureComponent).IsAssignableFrom(field.FieldType))
                {
                    fields.Add(field);
                }
            }
        }

        FieldInfo[] result = fields.ToArray();
        CloseFields.Add(type, result);
        return result;
    }

    internal static void DrawOverlay()
    {
        VisibleButton = null;
        if (IsKeyboardOpen || GetFrontMenu() is not { } menu || ReferenceEquals(NativeCloseDrawnFor, menu) || !IsSupportedMenu(menu)
            || Game1.mobileSpriteSheet is not { } texture || Game1.spriteBatch is not { } batch || Game1.uiViewport.Width <= 120)
            return;

        try
        {
            if (!menu.readyToClose())
                return;

            int marginRight = Math.Max(Game1.xEdge, 12);
            int x = Math.Max(8, Game1.uiViewport.Width - ButtonSize - marginRight);
            var bounds = new Rectangle(x, TopMargin, ButtonSize, ButtonSize);
            var shadow = new Rectangle(x + 2, TopMargin + 2, ButtonSize, ButtonSize);
            batch.Draw(texture, shadow, CloseSprite, Color.Black * 0.28f);
            batch.Draw(texture, bounds, CloseSprite, Color.White);

            var hitbox = new Rectangle(x - HitMargin, Math.Max(0, TopMargin - HitMargin),
                ButtonSize + 2 * HitMargin, ButtonSize + 2 * HitMargin);
            VisibleButton = new DrawnButton(menu, hitbox);
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Couldn't draw the back button for {menu.GetType().FullName}: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static bool HandleTouch(ref TouchCollection touches)
    {
        if (Touch.TryRead(touches, out TouchLocation touch))
        {
            if (touch.State == TouchLocationState.Released)
            {
                if (!IsKeyboardOpen && VisibleButton is { } shown
                    && ReferenceEquals(PressedMenu, shown.Menu) && ReferenceEquals(shown.Menu, GetFrontMenu()))
                {
                    Rectangle releaseBounds = shown.Hitbox;
                    releaseBounds.Inflate(ReleaseMargin, ReleaseMargin);
                    if (Hits(releaseBounds, touch))
                        PendingCloseMenu = shown.Menu;
                }
                PressedMenu = null;
            }

            Touch.Consume(ref touches, touch);
            return true;
        }

        PressedMenu = null;
        if (IsKeyboardOpen || VisibleButton is not { } button || !DeferredTouch.TryGetSinglePress(touches, out touch)
            || !ReferenceEquals(button.Menu, GetFrontMenu()) || !Hits(button.Hitbox, touch))
            return false;

        PressedMenu = button.Menu;
        Touch.Start(touch);
        Touch.Consume(ref touches, touch);
        return true;
    }

    private static bool Hits(Rectangle bounds, TouchLocation touch)
    {
        Vector2 position = DeferredTouch.ToMenuPosition(touch.Position);
        return bounds.Contains((int)position.X, (int)position.Y);
    }

    internal static void Update()
    {
        if (PendingCloseMenu is not { } menu)
            return;

        PendingCloseMenu = null;
        try
        {
            if (IsResetPending || IsKeyboardOpen || !ReferenceEquals(menu, GetFrontMenu()) || !menu.readyToClose())
                return;

            if (Game1.keyboardDispatcher is { Subscriber: { } subscriber } dispatcher)
            {
                if (subscriber is TextBox box)
                    box.Selected = false;
                dispatcher.Subscriber = null;
            }

            MethodInfo? handler = AccessTools.Method(menu.GetType(), nameof(IClickableMenu.receiveKeyPress), [typeof(Keys)]);
            if (handler is null || handler.DeclaringType == typeof(IClickableMenu))
            {
                LastUnchangedMenu = null;
                menu.exitThisMenu(true);
                return;
            }

            try
            {
                menu.receiveKeyPress(Keys.Escape);
            }
            catch (Exception ex)
            {
                Monitor.LogOnce($"[MobileModUiFix] Escape failed in {menu.GetType().FullName}: {ex.Message}", LogLevel.Warn);
            }

            if (!ReferenceEquals(menu, GetFrontMenu()))
            {
                LastUnchangedMenu = null;
                return;
            }

            long now = Environment.TickCount64;
            if (LastUnchangedMenu?.TryGetTarget(out IClickableMenu? previous) == true && ReferenceEquals(previous, menu)
                && now - LastUnchangedTick <= SecondTapWindowMs && menu.readyToClose() && !IsKeyboardOpen)
            {
                LastUnchangedMenu = null;
                menu.exitThisMenu(true);
                return;
            }

            LastUnchangedMenu = new WeakReference<IClickableMenu>(menu);
            LastUnchangedTick = now;
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Couldn't close {menu.GetType().FullName}: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static void Reset()
    {
        BeginFrame();
        Touch.Reset();
        PressedMenu = null;
        PendingCloseMenu = null;
        LastUnchangedMenu = null;
    }

    private readonly record struct DrawnButton(IClickableMenu Menu, Rectangle Hitbox);
}
