using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Mobile;

namespace SDWModFixes;

/// <summary>
/// Coexisting virtual mouse cursor for joystick mode (<see cref="VirtualJoypadEnhancer"/>):
/// - Toggleable on-screen mini cursor button near B;
/// - Left joystick keeps moving the player normally;
/// - Dragging anywhere on open screen moves the Stardew pixel cursor like a trackpad (finger never hides the tip);
/// - Continuously syncs mouse position, hover tooltips, and world cursor tile;
/// - When active, A acts as cursor left-click and B acts as cursor right-click.
/// </summary>
internal static class VirtualCursorController
{
    private const float ToggleDiameter = 74f;
    private const float TrackpadSensitivity = 1.25f;

    private static bool CursorActive;
    private static bool HasCursorPos;
    private static Vector2 CursorUiPos;
    private static int CursorDragTouchId = -1;
    private static Vector2 LastDragTouchPos;
    private static int ToggleTouchId = -1;
    private static bool PrevButtonA;
    private static bool PrevButtonB;

    internal static bool IsActive => CursorActive;

    internal static void Reset(bool disableCursor = false)
    {
        CursorDragTouchId = -1;
        ToggleTouchId = -1;
        PrevButtonA = false;
        PrevButtonB = false;
        if (disableCursor)
            CursorActive = false;
    }

    internal static Vector2 GetToggleCenter(VirtualJoypad joypad)
    {
        float btnBSize = Math.Max(48f, joypad.sizeButtonB);
        Vector2 btnB = new(joypad.buttonB.bounds.X, joypad.buttonB.bounds.Y);
        float x = btnB.X - btnBSize * 0.78f;
        float y = btnB.Y - btnBSize * 0.64f;
        float maxW = Math.Max(320f, joypad.screenWidth);
        float maxH = Math.Max(240f, joypad.screenHeight);
        return new Vector2(
            Math.Clamp(x, ToggleDiameter * 0.7f, maxW - ToggleDiameter * 0.7f),
            Math.Clamp(y, ToggleDiameter * 0.7f, maxH - ToggleDiameter * 0.7f));
    }

    internal static int HandleToggleTouch(TouchCollection touches, float uiScale, VirtualJoypad joypad, bool enabled)
    {
        if (!enabled)
        {
            if (CursorActive)
                Reset(disableCursor: true);
            return -1;
        }

        Vector2 toggleCenter = GetToggleCenter(joypad);
        float hitRadius = ToggleDiameter * 0.72f;

        if (ToggleTouchId != -1)
        {
            bool stillDown = false;
            for (int i = 0; i < touches.Count; i++)
            {
                if (touches[i].Id == ToggleTouchId &&
                    (touches[i].State == TouchLocationState.Pressed || touches[i].State == TouchLocationState.Moved))
                {
                    stillDown = true;
                    break;
                }
            }
            if (!stillDown)
                ToggleTouchId = -1;
            else
                return ToggleTouchId;
        }

        for (int i = 0; i < touches.Count; i++)
        {
            TouchLocation t = touches[i];
            if (t.State != TouchLocationState.Pressed && t.State != TouchLocationState.Moved)
                continue;
            Vector2 pos = new(t.Position.X / uiScale, t.Position.Y / uiScale);
            if (Vector2.Distance(pos, toggleCenter) <= hitRadius)
            {
                ToggleTouchId = t.Id;
                CursorActive = !CursorActive;
                CursorDragTouchId = -1;
                PrevButtonA = false;
                PrevButtonB = false;
                if (CursorActive)
                {
                    CursorUiPos = new Vector2(
                        Math.Max(160f, Game1.uiViewport.Width * 0.5f),
                        Math.Max(120f, Game1.uiViewport.Height * 0.5f));
                    HasCursorPos = true;
                }
                Game1.playSound(CursorActive ? "smallSelect" : "bigDeSelect");
                return t.Id;
            }
        }

        return -1;
    }

    internal static void UpdateTrackpadAndActions(
        TouchCollection touches,
        float uiScale,
        int joyTouchId,
        int btnATouchId,
        int btnBTouchId,
        int toggleTouchId,
        bool touchingA,
        bool touchingB)
    {
        if (!CursorActive)
            return;

        if (!HasCursorPos)
        {
            CursorUiPos = new Vector2(Game1.uiViewport.Width * 0.5f, Game1.uiViewport.Height * 0.5f);
            HasCursorPos = true;
        }

        // 1. Trackpad-style relative drag on open screen area
        bool foundDrag = false;
        if (CursorDragTouchId != -1)
        {
            for (int i = 0; i < touches.Count; i++)
            {
                TouchLocation t = touches[i];
                if (t.Id == CursorDragTouchId &&
                    (t.State == TouchLocationState.Pressed || t.State == TouchLocationState.Moved))
                {
                    Vector2 pos = new(t.Position.X / uiScale, t.Position.Y / uiScale);
                    Vector2 delta = (pos - LastDragTouchPos) * TrackpadSensitivity;
                    LastDragTouchPos = pos;
                    MoveCursorBy(delta);
                    foundDrag = true;
                    break;
                }
            }
            if (!foundDrag)
                CursorDragTouchId = -1;
        }

        if (!foundDrag)
        {
            for (int i = 0; i < touches.Count; i++)
            {
                TouchLocation t = touches[i];
                if (t.State != TouchLocationState.Pressed && t.State != TouchLocationState.Moved)
                    continue;
                int id = t.Id;
                if (id == joyTouchId || id == btnATouchId || id == btnBTouchId || id == toggleTouchId)
                    continue;

                Vector2 pos = new(t.Position.X / uiScale, t.Position.Y / uiScale);
                CursorDragTouchId = id;
                LastDragTouchPos = pos;
                break;
            }
        }

        // 2. Sync cursor coordinates & hover state into Stardew Valley
        SyncGameMouse();

        // 3. Rising-edge A (Left Click) and B (Right Click) at cursor position
        bool aJustPressed = touchingA && !PrevButtonA;
        bool bJustPressed = touchingB && !PrevButtonB;
        PrevButtonA = touchingA;
        PrevButtonB = touchingB;

        if (aJustPressed)
            PerformCursorLeftClick();
        if (bJustPressed)
            PerformCursorRightClick();
    }

    private static void MoveCursorBy(Vector2 delta)
    {
        float maxW = Math.Max(64f, Game1.uiViewport.Width - 4f);
        float maxH = Math.Max(64f, Game1.uiViewport.Height - 4f);
        CursorUiPos = new Vector2(
            Math.Clamp(CursorUiPos.X + delta.X, 4f, maxW),
            Math.Clamp(CursorUiPos.Y + delta.Y, 4f, maxH));
    }

    private static void SyncGameMouse()
    {
        int ux = (int)MathF.Round(CursorUiPos.X);
        int uy = (int)MathF.Round(CursorUiPos.Y);
        Game1.setMousePosition(ux, uy, ui_scale: true);
        Game1.lastCursorMotionWasMouse = true;

        if (Game1.activeClickableMenu is { } menu)
        {
            menu.performHoverAction(ux, uy);
            return;
        }

        if (Game1.emoteMenu is { } emote)
        {
            emote.performHoverAction(ux, uy);
            return;
        }

        Vector2 world = GetCursorWorldPos();
        Game1.currentCursorTile = new Vector2((int)MathF.Floor(world.X / 64f), (int)MathF.Floor(world.Y / 64f));
    }

    private static Vector2 GetCursorWorldPos()
    {
        float zoom = Math.Max(0.25f, Game1.options?.zoomLevel ?? 1f);
        float uiScale = Math.Max(0.25f, Game1.options?.uiScale ?? 1f);
        float screenX = CursorUiPos.X * uiScale;
        float screenY = CursorUiPos.Y * uiScale;
        return new Vector2(
            Game1.viewport.X + screenX / zoom,
            Game1.viewport.Y + screenY / zoom);
    }

    private static void PerformCursorLeftClick()
    {
        int ux = (int)MathF.Round(CursorUiPos.X);
        int uy = (int)MathF.Round(CursorUiPos.Y);

        if (Game1.activeClickableMenu is { } menu)
        {
            menu.receiveLeftClick(ux, uy, true);
            return;
        }

        if (Game1.emoteMenu is { } emote)
        {
            emote.receiveLeftClick(ux, uy, true);
            return;
        }

        Farmer? who = Game1.player;
        if (who == null || !Game1.player.CanMove)
            return;

        Vector2 world = GetCursorWorldPos();
        FaceTowardWorld(who, world);
        who.lastClick = world;
        Game1.pressUseToolButton();
    }

    private static void PerformCursorRightClick()
    {
        int ux = (int)MathF.Round(CursorUiPos.X);
        int uy = (int)MathF.Round(CursorUiPos.Y);

        if (Game1.activeClickableMenu is { } menu)
        {
            menu.receiveRightClick(ux, uy, true);
            return;
        }

        if (Game1.emoteMenu is { } emote)
        {
            emote.receiveRightClick(ux, uy, true);
            return;
        }

        Farmer? who = Game1.player;
        GameLocation? loc = Game1.currentLocation;
        if (who == null || loc == null)
            return;

        Vector2 world = GetCursorWorldPos();
        FaceTowardWorld(who, world);
        int tileX = (int)MathF.Floor(world.X / 64f);
        int tileY = (int)MathF.Floor(world.Y / 64f);
        var tileLoc = new xTile.Dimensions.Location(tileX, tileY);

        if (loc.checkAction(tileLoc, Game1.viewport, who))
            return;

        KeyboardState kb = Game1.GetKeyboardState();
        MouseState ms = Game1.input.GetMouseState();
        GamePadState gp = Game1.input.GetGamePadState();
        Game1.pressActionButton(kb, ms, gp);
    }

    private static void FaceTowardWorld(Farmer who, Vector2 world)
    {
        Vector2 delta = world - who.getStandingPosition();
        if (delta.LengthSquared() < 4f)
            return;
        int dir = MathF.Abs(delta.X) >= MathF.Abs(delta.Y)
            ? (delta.X >= 0f ? 1 : 3)
            : (delta.Y >= 0f ? 2 : 0);
        who.FacingDirection = dir;
    }

    internal static void DrawToggleButton(SpriteBatch b, VirtualJoypad joypad, Texture2D? btnTex, float baseOpacity, bool enabled)
    {
        if (!enabled || btnTex == null || Game1.mouseCursors == null)
            return;

        Vector2 center = GetToggleCenter(joypad);
        float alpha = Math.Clamp(baseOpacity * (CursorActive ? 1.25f : 0.78f), 0f, 0.96f);
        float scale = ToggleDiameter / btnTex.Width;
        Vector2 origin = new(btnTex.Width * 0.5f, btnTex.Height * 0.5f);

        Color tint = CursorActive ? new Color(255, 224, 128) : Color.White;
        b.Draw(btnTex, center, null, tint * alpha, 0f, origin, scale, SpriteEffects.None, 0.001f);

        // Crop the actual arrow pixels (10x12 inside the 16x16 cell) and center geometrically
        Rectangle cursorSrc = new(0, 0, 10, 12);
        Vector2 iconOrigin = new(5f, 6f);
        const float iconScale = 3.1f;
        float iconAlpha = Math.Clamp(alpha * 1.35f, 0.72f, 1f);
        b.Draw(
            Game1.mouseCursors,
            center + new Vector2(2f, 2f),
            cursorSrc,
            Color.Black * (iconAlpha * 0.45f),
            0f,
            iconOrigin,
            iconScale,
            SpriteEffects.None,
            0.0011f);
        b.Draw(
            Game1.mouseCursors,
            center,
            cursorSrc,
            (CursorActive ? new Color(255, 232, 130) : Color.White) * iconAlpha,
            0f,
            iconOrigin,
            iconScale,
            SpriteEffects.None,
            0.0012f);
    }

    internal static void DrawCursorWithBatch(SpriteBatch b)
    {
        if (!CursorActive || !HasCursorPos || Game1.mouseCursors == null)
            return;
        if (!ContextIsGameplayReady())
            return;

        // 1. Highlight target world tile when no menu is open
        if (Game1.activeClickableMenu == null && Game1.emoteMenu == null && Game1.currentLocation != null)
        {
            Vector2 world = GetCursorWorldPos();
            int tileX = (int)MathF.Floor(world.X / 64f);
            int tileY = (int)MathF.Floor(world.Y / 64f);
            float zoom = Math.Max(0.25f, Game1.options?.zoomLevel ?? 1f);
            float uiScale = Math.Max(0.25f, Game1.options?.uiScale ?? 1f);
            float tileScreenX = (tileX * 64f - Game1.viewport.X) * zoom / uiScale;
            float tileScreenY = (tileY * 64f - Game1.viewport.Y) * zoom / uiScale;
            float tileSizeUi = 64f * zoom / uiScale;

            b.Draw(
                Game1.mouseCursors,
                new Rectangle((int)MathF.Round(tileScreenX), (int)MathF.Round(tileScreenY), (int)MathF.Round(tileSizeUi), (int)MathF.Round(tileSizeUi)),
                new Rectangle(194, 388, 16, 16),
                new Color(255, 232, 130) * 0.72f,
                0f,
                Vector2.Zero,
                SpriteEffects.None,
                0.98f);
        }

        // 2. Draw crisp native Stardew Valley pixel mouse cursor
        Rectangle src = new(0, 0, 16, 16);
        b.Draw(
            Game1.mouseCursors,
            CursorUiPos + new Vector2(3f, 3f),
            src,
            Color.Black * 0.35f,
            0f,
            Vector2.Zero,
            3.5f,
            SpriteEffects.None,
            0.998f);
        b.Draw(
            Game1.mouseCursors,
            CursorUiPos,
            src,
            Color.White,
            0f,
            Vector2.Zero,
            3.5f,
            SpriteEffects.None,
            0.999f);
    }

    internal static void DrawCursorOverlay()
    {
        if (Game1.spriteBatch == null)
            return;
        DrawCursorWithBatch(Game1.spriteBatch);
    }

    private static bool ContextIsGameplayReady()
    {
        return Game1.game1 != null && Game1.player != null && Game1.currentLocation != null && !Game1.eventUp;
    }
}
