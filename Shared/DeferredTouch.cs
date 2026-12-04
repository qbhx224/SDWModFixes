using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input.Touch;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes.Shared;

/// <summary>Defers a touch until it can be classified without sending a premature mouse click.</summary>
internal sealed class DeferredTouch
{
    private TouchLocation? press;
    private TouchLocation? queuedRelease;

    public Vector2 Origin => this.press.GetValueOrDefault().Position;

    public static bool TryGetSinglePress(TouchCollection touches, out TouchLocation touch)
    {
        touch = touches.Count == 1 ? touches[0] : default;
        return touch.State == TouchLocationState.Pressed;
    }

    public void Start(TouchLocation touch) => this.press = touch;

    public bool TryRead(TouchCollection touches, out TouchLocation touch)
    {
        if (this.press is { } start)
        {
            for (int i = 0; i < touches.Count; i++)
            {
                if (touches[i].Id == start.Id)
                {
                    touch = touches[i];
                    return true;
                }
            }
        }

        this.press = null;
        touch = default;
        return false;
    }

    public void Consume(ref TouchCollection touches, TouchLocation touch)
    {
        Forward(ref touches, touch.Id, first: null);
        if (touch.State == TouchLocationState.Released)
            this.press = null;
    }

    public void Replay(ref TouchCollection touches, TouchLocation touch)
    {
        TouchLocation start = this.press.GetValueOrDefault();
        this.press = null;
        if (touch.State == TouchLocationState.Released)
        {
            // InputState derives mouse edges from separate polls.
            Forward(ref touches, touch.Id, start);
            this.queuedRelease = new TouchLocation(touch.Id, TouchLocationState.Released, start.Position);
        }
        else
        {
            Forward(ref touches, touch.Id, new TouchLocation(touch.Id, TouchLocationState.Pressed, touch.Position));
        }
    }

    public bool DeliverRelease(ref TouchCollection touches)
    {
        if (this.queuedRelease is not { } release)
            return false;

        this.queuedRelease = null;
        Forward(ref touches, release.Id, release);
        return true;
    }

    public void Reset()
    {
        this.press = null;
        this.queuedRelease = null;
    }

    public static IClickableMenu? FrontMenu()
    {
        IClickableMenu? menu = Game1.activeClickableMenu;
        while (menu?.GetChildMenu() is { } child)
            menu = child;
        return menu;
    }

    public static Vector2 ToMenuPosition(Vector2 touch)
    {
        Viewport display = Game1.graphics.GraphicsDevice.Viewport;
        int displayWidth = TouchPanel.DisplayWidth > 0 ? TouchPanel.DisplayWidth : display.Width;
        int displayHeight = TouchPanel.DisplayHeight > 0 ? TouchPanel.DisplayHeight : display.Height;
        if (displayWidth <= 0 || displayHeight <= 0)
            return touch / Math.Max(0.1f, Game1.options.uiScale);

        return new Vector2(touch.X * Game1.uiViewport.Width / displayWidth, touch.Y * Game1.uiViewport.Height / displayHeight);
    }

    private static void Forward(ref TouchCollection touches, int replacedId, TouchLocation? first)
    {
        if (touches.Count == 1 && touches[0].Id == replacedId)
        {
            touches = first is { } only ? new TouchCollection([only]) : default;
            return;
        }

        var forwarded = new List<TouchLocation>(touches.Count + 1);
        if (first is { } added)
            forwarded.Add(added);
        for (int i = 0; i < touches.Count; i++)
        {
            if (touches[i].Id != replacedId)
                forwarded.Add(touches[i]);
        }

        touches = forwarded.Count == 0 ? default : new TouchCollection(forwarded.ToArray());
    }
}
