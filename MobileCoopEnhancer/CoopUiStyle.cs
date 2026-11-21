using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Unified Stardew Valley Mobile wooden plaque &amp; parchment UI primitives for MobileCoopEnhancer.
/// Reuses the exact 9-slice <c>Minigames\TitleButtons</c> wooden plaque frame (zero speech-bubble residue,
/// automatic UI-recolor compatibility), native mobile thick wooden panels, and 0.12s press-down feedback.
/// </summary>
internal static class CoopUiStyle
{
    private const int PlaqueSrcX = 52;
    private const int PlaqueSrcY = 458;
    private const int PlaqueSrcW = 27;
    private const int PlaqueSrcH = 25;
    private const int PlaqueSliceL = 5;
    private const int PlaqueSliceR = 5;
    private const int PlaqueSliceT = 6;
    private const int PlaqueSliceB = 6;

    public static readonly Rectangle VanillaSaveCardSource = new(384, 396, 15, 15);
    public static readonly Rectangle VanillaRedCloseSource = new(337, 494, 12, 12);
    public static readonly Rectangle VanillaGoldStarSource = new(294, 392, 16, 16);
    public static readonly Rectangle VanillaDimStarSource = new(310, 392, 16, 16);
    public static readonly Rectangle VanillaFarmIconSource = new(0, 324, 22, 20);
    public static readonly Color PressedTint = new(222, 196, 156);
    public static readonly Color WarmWoodInk = new(143, 72, 44);
    public static readonly Color MutedWoodInk = new(118, 76, 46);
    public static readonly Color SuccessGreenInk = new(34, 118, 44);
    public static readonly Color WarnAmberInk = new(168, 84, 14);
    public static readonly Color DangerRedInk = new(156, 36, 30);

    private static Texture2D? CachedTitleButtonsTexture;
    private static bool TitleButtonsLoadFailed;

    // Transient parchment toast banner (rendered in Overlays or top of active menus)
    private static string ToastTitle = string.Empty;
    private static string ToastSubtitle = string.Empty;
    private static long ToastStartTicks;
    private static double ToastDurationSec;
    private static bool ToastIsWarning;

    public static void ResetTextureCache()
    {
        TitleButtonsLoadFailed = false;
    }

    public static Texture2D? GetTitleButtonsTexture()
    {
        if (CachedTitleButtonsTexture is not null && !CachedTitleButtonsTexture.IsDisposed)
            return CachedTitleButtonsTexture;
        if (TitleButtonsLoadFailed)
            return null;

        try
        {
            CachedTitleButtonsTexture = Game1.content?.Load<Texture2D>("Minigames\\TitleButtons");
            return CachedTitleButtonsTexture;
        }
        catch
        {
            TitleButtonsLoadFailed = true;
            return null;
        }
    }

    public static void DrawMobilePanel(SpriteBatch sb, Rectangle rect, Color? tint = null)
    {
        IClickableMenu.drawTextureBox(sb, rect.X, rect.Y, rect.Width, rect.Height, tint ?? Color.White);
    }

    /// <summary>
    /// Draws a wide Stardew parchment card using the exact native Save/Co-op slot texture
    /// (<c>Game1.mouseCursors (384,396,15,15)</c>), eliminating horizontal stretching artifacts on wide cards.
    /// </summary>
    public static Rectangle DrawNativeCard(SpriteBatch sb, Rectangle rect, Color tint, bool pressed = false, float borderScale = 3.5f, bool drawShadow = true)
    {
        Rectangle drawRect = rect;
        if (pressed)
        {
            drawRect.Y += 3;
            drawRect.Height = Math.Max(1, drawRect.Height - 3);
        }

        Color effectiveTint = pressed
            ? (tint == Color.White ? PressedTint : tint * 0.84f)
            : tint;

        IClickableMenu.drawTextureBox(
            sb,
            Game1.mouseCursors,
            VanillaSaveCardSource,
            drawRect.X,
            drawRect.Y,
            drawRect.Width,
            drawRect.Height,
            effectiveTint,
            scale: borderScale,
            drawShadow: drawShadow
        );

        int padX = Math.Clamp((int)MathF.Round(5f * borderScale), 10, Math.Max(10, drawRect.Width / 6));
        int padY = Math.Clamp((int)MathF.Round(4f * borderScale), 8, Math.Max(8, drawRect.Height / 5));
        return new Rectangle(
            drawRect.X + padX,
            drawRect.Y + padY,
            Math.Max(1, drawRect.Width - padX * 2),
            Math.Max(1, drawRect.Height - padY * 2)
        );
    }

    public static void DrawNativeLabeledButton(SpriteBatch sb, SpriteFont font, Rectangle rect, string label, string fallback, Color tint, Color ink, bool pressed, float maxScale = 0.92f)
    {
        Rectangle inner = DrawNativeCard(sb, rect, tint, pressed, borderScale: 3f, drawShadow: true);
        DrawCenteredText(sb, font, ResolveLabel(font, label, fallback), inner, ink, maxScale);
    }

    public static void DrawPillBadge(SpriteBatch sb, SpriteFont font, Rectangle rect, string label, string fallback, Color bgTint, Color ink)
    {
        IClickableMenu.drawTextureBox(
            sb,
            Game1.mouseCursors,
            VanillaSaveCardSource,
            rect.X, rect.Y, rect.Width, rect.Height,
            bgTint,
            scale: 2f,
            drawShadow: false
        );
        Rectangle inner = new(rect.X + 8, rect.Y + 4, Math.Max(1, rect.Width - 16), Math.Max(1, rect.Height - 8));
        DrawCenteredText(sb, font, ResolveLabel(font, label, fallback), inner, ink, 0.72f);
    }

    public static void DrawSoftRecessedPanel(SpriteBatch sb, Rectangle rect)
    {
        if (Game1.staminaRect is null)
            return;

        // Warm subtle recessed parchment column without heavy nested wooden borders
        sb.Draw(Game1.staminaRect, rect, new Color(165, 102, 48) * 0.16f);

        const int bw = 2;
        Color border = new Color(138, 78, 36) * 0.42f;
        sb.Draw(Game1.staminaRect, new Rectangle(rect.X, rect.Y, rect.Width, bw), border);
        sb.Draw(Game1.staminaRect, new Rectangle(rect.X, rect.Bottom - bw, rect.Width, bw), border);
        sb.Draw(Game1.staminaRect, new Rectangle(rect.X, rect.Y, bw, rect.Height), border);
        sb.Draw(Game1.staminaRect, new Rectangle(rect.Right - bw, rect.Y, bw, rect.Height), border);
    }

    public static Rectangle DrawTitlePlaqueButton(SpriteBatch sb, Rectangle rect, Color tint, bool pressed = false)
    {
        Rectangle drawRect = rect;
        if (pressed)
        {
            drawRect.Y += 3;
            drawRect.Height = Math.Max(1, drawRect.Height - 3);
        }

        Color effectiveTint = pressed
            ? (tint == Color.White ? PressedTint : tint * 0.82f)
            : tint;

        Texture2D? tex = GetTitleButtonsTexture();
        if (tex is null || tex.IsDisposed)
        {
            IClickableMenu.drawTextureBox(sb, drawRect.X, drawRect.Y, drawRect.Width, drawRect.Height, effectiveTint);
            int pad = Math.Max(8, Math.Min(drawRect.Width, drawRect.Height) / 6);
            return new Rectangle(drawRect.X + pad, drawRect.Y + pad, Math.Max(1, drawRect.Width - pad * 2), Math.Max(1, drawRect.Height - pad * 2));
        }

        float px = MathF.Min(drawRect.Width / (float)PlaqueSrcW, drawRect.Height / (float)PlaqueSrcH);
        int dL = Math.Clamp((int)MathF.Round(PlaqueSliceL * px), 5, Math.Max(5, drawRect.Width / 3));
        int dR = Math.Clamp((int)MathF.Round(PlaqueSliceR * px), 5, Math.Max(5, drawRect.Width / 3));
        int dT = Math.Clamp((int)MathF.Round(PlaqueSliceT * px), 6, Math.Max(6, drawRect.Height / 3));
        int dB = Math.Clamp((int)MathF.Round(PlaqueSliceB * px), 6, Math.Max(6, drawRect.Height / 3));
        int dMW = Math.Max(1, drawRect.Width - dL - dR);
        int dMH = Math.Max(1, drawRect.Height - dT - dB);

        const int sMW = PlaqueSrcW - PlaqueSliceL - PlaqueSliceR;
        const int sMH = PlaqueSrcH - PlaqueSliceT - PlaqueSliceB;

        sb.Draw(tex, new Rectangle(drawRect.X, drawRect.Y, dL, dT), new Rectangle(PlaqueSrcX, PlaqueSrcY, PlaqueSliceL, PlaqueSliceT), effectiveTint);
        sb.Draw(tex, new Rectangle(drawRect.X + dL, drawRect.Y, dMW, dT), new Rectangle(PlaqueSrcX + PlaqueSliceL, PlaqueSrcY, sMW, PlaqueSliceT), effectiveTint);
        sb.Draw(tex, new Rectangle(drawRect.X + dL + dMW, drawRect.Y, dR, dT), new Rectangle(PlaqueSrcX + PlaqueSrcW - PlaqueSliceR, PlaqueSrcY, PlaqueSliceR, PlaqueSliceT), effectiveTint);

        sb.Draw(tex, new Rectangle(drawRect.X, drawRect.Y + dT, dL, dMH), new Rectangle(PlaqueSrcX, PlaqueSrcY + PlaqueSliceT, PlaqueSliceL, sMH), effectiveTint);
        sb.Draw(tex, new Rectangle(drawRect.X + dL, drawRect.Y + dT, dMW, dMH), new Rectangle(PlaqueSrcX + 7, PlaqueSrcY + 7, 13, 1), effectiveTint);
        sb.Draw(tex, new Rectangle(drawRect.X + dL + dMW, drawRect.Y + dT, dR, dMH), new Rectangle(PlaqueSrcX + PlaqueSrcW - PlaqueSliceR, PlaqueSrcY + PlaqueSliceT, PlaqueSliceR, sMH), effectiveTint);

        sb.Draw(tex, new Rectangle(drawRect.X, drawRect.Y + dT + dMH, dL, dB), new Rectangle(PlaqueSrcX, PlaqueSrcY + PlaqueSrcH - PlaqueSliceB, PlaqueSliceL, PlaqueSliceB), effectiveTint);
        sb.Draw(tex, new Rectangle(drawRect.X + dL, drawRect.Y + dT + dMH, dMW, dB), new Rectangle(PlaqueSrcX + PlaqueSliceL, PlaqueSrcY + PlaqueSrcH - PlaqueSliceB, sMW, PlaqueSliceB), effectiveTint);
        sb.Draw(tex, new Rectangle(drawRect.X + dL + dMW, drawRect.Y + dT + dMH, dR, dB), new Rectangle(PlaqueSrcX + PlaqueSrcW - PlaqueSliceR, PlaqueSrcY + PlaqueSrcH - PlaqueSliceB, PlaqueSliceR, PlaqueSliceB), effectiveTint);

        return new Rectangle(drawRect.X + dL, drawRect.Y + dT, dMW, dMH);
    }

    public static void DrawPlaqueLabeledButton(SpriteBatch sb, SpriteFont font, Rectangle rect, string label, string fallback, Color tint, Color ink, bool pressed, float maxScale = 0.85f)
    {
        Rectangle inner = DrawTitlePlaqueButton(sb, rect, tint, pressed);
        DrawCenteredText(sb, font, ResolveLabel(font, label, fallback), inner, ink, maxScale);
    }

    public static void DrawCloseButton(SpriteBatch sb, Rectangle rect, bool pressed)
    {
        Rectangle drawRect = rect;
        if (pressed)
            drawRect.Y += 4;
        sb.Draw(Game1.mouseCursors, drawRect, VanillaRedCloseSource, pressed ? PressedTint : Color.White);
    }

    public static void DrawCenteredText(SpriteBatch sb, SpriteFont font, string text, Rectangle bounds, Color color, float maxScale = 0.9f)
    {
        if (string.IsNullOrEmpty(text))
            return;

        Vector2 size = font.MeasureString(text);
        float scale = Math.Clamp(
            MathF.Min((bounds.Width - 8f) / MathF.Max(1f, size.X), (bounds.Height - 4f) / MathF.Max(1f, size.Y)),
            0.34f,
            maxScale
        );
        Vector2 pos = new(
            bounds.X + (bounds.Width - size.X * scale) * 0.5f,
            bounds.Y + (bounds.Height - size.Y * scale) * 0.5f
        );
        sb.DrawString(font, text, pos, color, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
    }

    public static void DrawLeftText(SpriteBatch sb, SpriteFont font, string text, Rectangle bounds, Color color, float maxScale = 0.85f)
    {
        if (string.IsNullOrEmpty(text))
            return;

        string fitted = TruncateToFit(font, text, bounds.Width, maxScale);
        Vector2 size = font.MeasureString(fitted);
        float scale = Math.Clamp(
            MathF.Min(bounds.Width / MathF.Max(1f, size.X), bounds.Height / MathF.Max(1f, size.Y)),
            0.34f,
            maxScale
        );
        Vector2 pos = new(bounds.X, bounds.Y + (bounds.Height - size.Y * scale) * 0.5f);
        sb.DrawString(font, fitted, pos, color, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
    }

    public static string TruncateToFit(SpriteFont font, string text, float maxWidth, float scale)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 20f)
            return text;

        if (font.MeasureString(text).X * scale <= maxWidth)
            return text;

        string ellipsis = "...";
        int len = text.Length;
        while (len > 1)
        {
            len--;
            string candidate = text[..len] + ellipsis;
            if (font.MeasureString(candidate).X * scale <= maxWidth)
                return candidate;
        }
        return text[..1];
    }

    public static string ResolveLabel(SpriteFont font, string preferred, string fallback)
    {
        if (CanRender(font, preferred))
            return preferred;
        if (CanRender(font, fallback))
            return fallback;
        return fallback;
    }

    public static string SanitizeForFont(SpriteFont font, string? text, string fallback = "")
    {
        if (string.IsNullOrEmpty(text))
            return fallback;
        if (CanRender(font, text))
            return text;

        var chars = font.Characters;
        char[] buf = new char[text.Length];
        int n = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' || c == '\n' || chars.Contains(c))
                buf[n++] = c;
        }
        return n > 0 ? new string(buf, 0, n) : fallback;
    }

    public static bool CanRender(SpriteFont font, string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var chars = font.Characters;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r' || ch == '\n')
                continue;
            if (!chars.Contains(ch))
                return false;
        }
        return true;
    }

    public static void ShowToast(string title, string subtitle, double durationSeconds = 4.2, bool isWarning = false)
    {
        ToastTitle = title;
        ToastSubtitle = subtitle;
        ToastDurationSec = durationSeconds;
        ToastIsWarning = isWarning;
        ToastStartTicks = Stopwatch.GetTimestamp();
    }

    public static void DrawActiveToast(SpriteBatch sb)
    {
        if (ToastStartTicks == 0 || string.IsNullOrEmpty(ToastTitle))
            return;

        double elapsed = (Stopwatch.GetTimestamp() - ToastStartTicks) / (double)Stopwatch.Frequency;
        if (elapsed >= ToastDurationSec)
        {
            ToastStartTicks = 0;
            ToastTitle = string.Empty;
            ToastSubtitle = string.Empty;
            return;
        }

        SpriteFont? font = Game1.smallFont ?? Game1.dialogueFont;
        int viewW = Game1.uiViewport.Width;
        if (font is null || viewW <= 0)
            return;

        float alpha = 1f;
        if (elapsed < 0.22)
            alpha = (float)(elapsed / 0.22);
        else if (elapsed > ToastDurationSec - 0.45)
            alpha = (float)Math.Clamp((ToastDurationSec - elapsed) / 0.45, 0.0, 1.0);

        string title = SanitizeForFont(font, ToastTitle, "Co-op");
        string sub = SanitizeForFont(font, ToastSubtitle, "");

        int boxW = Math.Clamp((int)(viewW * 0.48f), 420, 680);
        int boxH = string.IsNullOrEmpty(sub) ? 74 : 98;
        int slideY = (int)((1f - alpha) * -18f);
        Rectangle box = new((viewW - boxW) / 2, 18 + slideY, boxW, boxH);

        Color panelTint = (ToastIsWarning ? new Color(255, 224, 198) : Color.White) * alpha;
        DrawMobilePanel(sb, box, panelTint);

        Rectangle titleRect = new(box.X + 24, box.Y + (string.IsNullOrEmpty(sub) ? 18 : 16), box.Width - 48, 32);
        DrawCenteredText(sb, font, title, titleRect, (ToastIsWarning ? DangerRedInk : Color.SaddleBrown) * alpha, 0.92f);

        if (!string.IsNullOrEmpty(sub))
        {
            Rectangle subRect = new(box.X + 24, box.Y + 52, box.Width - 48, 28);
            DrawCenteredText(sb, font, sub, subRect, WarmWoodInk * alpha, 0.76f);
        }
    }
}

internal sealed class CoopPressFeedback
{
    private const double DurationSeconds = 0.12;
    private double _elapsed;
    private Action? _pendingAction;

    public string PressedKey { get; private set; } = string.Empty;
    public bool IsPressed => _pendingAction is not null;

    public bool Start(string key, Action action)
    {
        if (IsPressed)
            return false;

        PressedKey = key;
        _elapsed = 0.0;
        _pendingAction = action;
        return true;
    }

    public void Advance(double elapsedSeconds)
    {
        if (_pendingAction is null)
            return;

        _elapsed += Math.Max(0.0, elapsedSeconds);
        if (_elapsed < DurationSeconds)
            return;

        Action action = _pendingAction;
        Clear();
        action();
    }

    public void Clear()
    {
        PressedKey = string.Empty;
        _elapsed = 0.0;
        _pendingAction = null;
    }
}
