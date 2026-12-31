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

namespace SDWModFixes;

/// <summary>
/// Enables touch-friendly emote customization on Android's <see cref="EmoteMenu"/>:
/// - Short tap on an emote sends it as usual;
/// - Long-press (>= 450ms) on an emote acts like PC right-click and opens <see cref="EmoteSelector"/>.
/// </summary>
internal static class EmoteMenuAdapter
{
    private const long LongPressMs = 450;
    private const long ProgressShowDelayMs = 120;

    private static readonly FieldInfo? EmoteButtonsField = AccessTools.Field(typeof(EmoteMenu), "_emoteButtons");
    private static readonly FieldInfo? SelectedEmoteField = AccessTools.Field(typeof(EmoteMenu), "_selectedEmote");
    private static readonly FieldInfo? SelectedIndexField = AccessTools.Field(typeof(EmoteMenu), "_selectedIndex");

    private static EmoteMenu? HoldingMenu;
    private static int HoldingIndex = -1;
    private static long HoldStartTickMs;

    internal static bool ApplyPatches(Harmony harmony, IMonitor monitor)
    {
        if (EmoteButtonsField is null || SelectedEmoteField is null || SelectedIndexField is null)
            return false;

        var patch = new MobilePatch(harmony, monitor, typeof(EmoteMenuAdapter));
        bool ok = true;
        ok &= patch.Apply(
            AccessTools.DeclaredMethod(typeof(EmoteMenu), nameof(EmoteMenu.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)]),
            prefix: nameof(Prefix_ReceiveLeftClick));
        ok &= patch.Apply(
            AccessTools.DeclaredMethod(typeof(EmoteMenu), nameof(EmoteMenu.update), [typeof(GameTime)]),
            postfix: nameof(Postfix_Update));
        ok &= patch.Apply(
            AccessTools.DeclaredMethod(typeof(EmoteMenu), nameof(EmoteMenu.draw), [typeof(SpriteBatch)]),
            postfix: nameof(Postfix_Draw));
        ok &= patch.Apply(
            AccessTools.DeclaredConstructor(typeof(EmoteSelector), [typeof(int), typeof(string)]),
            postfix: nameof(Postfix_EmoteSelectorCtor));
        return ok;
    }

    private static void Postfix_EmoteSelectorCtor(EmoteSelector __instance)
    {
        int viewH = Game1.uiViewport.Height;
        int viewW = Game1.uiViewport.Width;
        if (viewH <= 0 || viewW <= 0)
            return;

        int maxH = Math.Max(420, viewH - 24);
        if (__instance.height > maxH)
            __instance.height = maxH;

        __instance.xPositionOnScreen = (viewW - __instance.width) / 2;
        __instance.yPositionOnScreen = (viewH - __instance.height) / 2;

        // Keep top row clear of drawDialogueBox's wooden top frame while fitting all emotes in 3 columns.
        int topPad = IClickableMenu.borderWidth + IClickableMenu.spaceToClearTopBorder + 16;
        int bottomPad = IClickableMenu.borderWidth + 16;
        int scrollH = Math.Max(260, __instance.height - topPad - bottomPad);
        __instance.scrollView = new Rectangle(
            __instance.xPositionOnScreen + 64,
            __instance.yPositionOnScreen + topPad,
            __instance.width - 128,
            scrollH);

        // Guarantee all emotes fit inside 3 columns even on very short viewports.
        if (__instance.emoteButtons != null && __instance.emoteButtons.Count > 0)
        {
            int rowsPerCol = Math.Max(1, (__instance.emoteButtons.Count + 2) / 3);
            int maxRowH = Math.Max(48, (scrollH - 8) / rowsPerCol);
            if (maxRowH < 68)
            {
                for (int i = 0; i < __instance.emoteButtons.Count; i++)
                    __instance.emoteButtons[i].bounds.Height = maxRowH;
            }
        }

        __instance.RepositionScrollElements();

        if (__instance.okButton != null)
        {
            __instance.okButton.bounds.X = __instance.xPositionOnScreen + __instance.width - IClickableMenu.borderWidth - 72;
            __instance.okButton.bounds.Y = __instance.yPositionOnScreen + __instance.height - IClickableMenu.borderWidth - 72;
        }
    }

    internal static void Reset()
    {
        HoldingMenu = null;
        HoldingIndex = -1;
        HoldStartTickMs = 0;
    }

    private static bool Prefix_ReceiveLeftClick(EmoteMenu __instance, int x, int y)
    {
        if (__instance.gamepadMode)
            return true;

        var buttons = EmoteButtonsField?.GetValue(__instance) as List<ClickableTextureComponent>;
        if (buttons is null || __instance.emotes is null)
            return true;

        int wx = (int)Utility.ModifyCoordinateFromUIScale(x);
        int wy = (int)Utility.ModifyCoordinateFromUIScale(y);

        int hit = -1;
        for (int i = 0; i < buttons.Count && i < __instance.emotes.Count; i++)
        {
            if (buttons[i].containsPoint(wx, wy))
            {
                hit = i;
                break;
            }
        }

        if (hit < 0)
        {
            Reset();
            return true;
        }

        // Start tracking short-tap vs long-press on this emote slot.
        HoldingMenu = __instance;
        HoldingIndex = hit;
        HoldStartTickMs = Environment.TickCount64;
        SelectedEmoteField?.SetValue(__instance, __instance.emotes[hit]);
        SelectedIndexField?.SetValue(__instance, hit);
        return false;
    }

    private static void Postfix_Update(EmoteMenu __instance)
    {
        if (!ReferenceEquals(HoldingMenu, __instance))
            return;

        if (Game1.emoteMenu is null || !ReferenceEquals(Game1.emoteMenu, __instance))
        {
            Reset();
            return;
        }

        int idx = HoldingIndex;
        if (__instance.emotes is null || idx < 0 || idx >= __instance.emotes.Count)
        {
            Reset();
            return;
        }

        bool pressed = IsPointerDown();
        long elapsed = Environment.TickCount64 - HoldStartTickMs;

        if (pressed)
        {
            if (elapsed >= LongPressMs)
            {
                string emoteId = __instance.emotes[idx];
                Reset();
                if (Game1.activeClickableMenu is null)
                {
                    Game1.activeClickableMenu = new EmoteSelector(idx, emoteId);
                    __instance.exitThisMenuNoSound();
                }
            }
            return;
        }

        // Released before long-press threshold -> send the tapped emote as usual.
        string tappedEmote = __instance.emotes[idx];
        Reset();
        SelectedEmoteField?.SetValue(__instance, tappedEmote);
        SelectedIndexField?.SetValue(__instance, idx);
        __instance.ConfirmSelection();
    }

    private static void Postfix_Draw(EmoteMenu __instance, SpriteBatch b)
    {
        if (!ReferenceEquals(HoldingMenu, __instance))
            return;

        long elapsed = Environment.TickCount64 - HoldStartTickMs;
        if (elapsed < ProgressShowDelayMs)
            return;

        var buttons = EmoteButtonsField?.GetValue(__instance) as List<ClickableTextureComponent>;
        if (buttons is null || HoldingIndex < 0 || HoldingIndex >= buttons.Count)
            return;

        float progress = Math.Clamp((float)(elapsed - ProgressShowDelayMs) / (LongPressMs - ProgressShowDelayMs), 0f, 1f);
        Rectangle bounds = buttons[HoldingIndex].bounds;
        int barW = Math.Max(44, bounds.Width - 12);
        int barH = 8;
        int barX = bounds.Center.X - barW / 2;
        int barY = bounds.Bottom + 4;

        Game1.StartWorldDrawInUI(b);
        b.Draw(Game1.staminaRect, new Rectangle(barX - 2, barY - 2, barW + 4, barH + 4), Color.Black * 0.72f);
        b.Draw(Game1.staminaRect, new Rectangle(barX, barY, barW, barH), new Color(60, 48, 36) * 0.85f);
        int fillW = Math.Max(2, (int)MathF.Round(barW * progress));
        b.Draw(Game1.staminaRect, new Rectangle(barX, barY, fillW, barH), new Color(255, 208, 72));
        Game1.EndWorldDrawInUI(b);
    }

    private static bool IsPointerDown()
    {
        if (Game1.input.GetMouseState().LeftButton == ButtonState.Pressed)
            return true;

        TouchCollection touches = TouchPanel.GetState();
        for (int i = 0; i < touches.Count; i++)
        {
            if (touches[i].State is TouchLocationState.Pressed or TouchLocationState.Moved)
                return true;
        }
        return false;
    }
}
