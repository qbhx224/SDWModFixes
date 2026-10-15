using Microsoft.Xna.Framework;

namespace SDWModFixes;

/// <summary>Immutable 2D uniform scale + translation mapping between logical PC menu space and screen UI space.</summary>
internal readonly struct AutoFitLayout
{
    public readonly float Scale;
    public readonly Vector2 Offset;

    public bool IsIdentity => MathF.Abs(this.Scale - 1f) < 0.002f
        && MathF.Abs(this.Offset.X) < 0.5f
        && MathF.Abs(this.Offset.Y) < 0.5f;

    public AutoFitLayout(float scale, Vector2 offset)
    {
        this.Scale = scale;
        this.Offset = offset;
    }

    /// <summary>
    /// Compute an auto-fit layout if <paramref name="menuBounds"/> overflows or sits outside <paramref name="viewport"/>.
    /// Returns <c>false</c> when the menu already fits cleanly within the viewport.
    /// </summary>
    public static bool TryCompute(Rectangle menuBounds, Rectangle viewport, float minScale, float maxScale, out AutoFitLayout layout)
    {
        layout = default;
        if (menuBounds.Width <= 0 || menuBounds.Height <= 0 || viewport.Width <= 32 || viewport.Height <= 32)
            return false;

        // Already fully inside safe viewport -> no transform needed.
        if (menuBounds.Left >= viewport.Left
            && menuBounds.Top >= viewport.Top
            && menuBounds.Right <= viewport.Right
            && menuBounds.Bottom <= viewport.Bottom)
            return false;

        float scaleX = (float)viewport.Width / menuBounds.Width;
        float scaleY = (float)viewport.Height / menuBounds.Height;
        float scale = Math.Clamp(MathF.Min(1f, MathF.Min(scaleX, scaleY)), minScale, maxScale);

        float scaledWidth = menuBounds.Width * scale;
        float scaledHeight = menuBounds.Height * scale;

        float targetLeft = viewport.Left + (viewport.Width - scaledWidth) * 0.5f;
        float targetTop = viewport.Top + (viewport.Height - scaledHeight) * 0.5f;

        Vector2 offset = new(
            targetLeft - menuBounds.Left * scale,
            targetTop - menuBounds.Top * scale
        );

        layout = new AutoFitLayout(scale, offset);
        return !layout.IsIdentity;
    }

    public Vector2 ScreenToLogical(float screenX, float screenY)
    {
        return new Vector2(
            (screenX - this.Offset.X) / this.Scale,
            (screenY - this.Offset.Y) / this.Scale
        );
    }

    public Matrix CreateMatrix()
    {
        return Matrix.CreateScale(this.Scale, this.Scale, 1f)
            * Matrix.CreateTranslation(this.Offset.X, this.Offset.Y, 0f);
    }

    /// <summary>
    /// If <paramref name="drawRect"/> appears to be a full-screen dim/fade backdrop drawn inside a scaled menu,
    /// inversely projects the full screen bounds into logical menu space so the dimmed backdrop covers 100% of
    /// the screen without leaving uncovered borders around the scaled menu.
    /// </summary>
    public bool TryExpandBackdrop(Rectangle drawRect, Rectangle uiViewport, Rectangle deviceViewport, out Rectangle expandedRect)
    {
        expandedRect = drawRect;
        if (this.IsIdentity || this.Scale <= 0.01f || drawRect.Width <= 0 || drawRect.Height <= 0)
            return false;

        int refW = Math.Max(uiViewport.Width, 1);
        int refH = Math.Max(uiViewport.Height, 1);

        // Treat as a full-screen backdrop if it starts near/outside origin and covers >= 75% of the UI viewport.
        bool coversViewport = drawRect.X <= 8
            && drawRect.Y <= 8
            && drawRect.Right >= (int)(refW * 0.75f)
            && drawRect.Bottom >= (int)(refH * 0.75f);
        if (!coversViewport)
            return false;

        int coverW = Math.Max(uiViewport.Width, deviceViewport.Width);
        int coverH = Math.Max(uiViewport.Height, deviceViewport.Height);

        Vector2 topLeft = this.ScreenToLogical(-32f, -32f);
        Vector2 bottomRight = this.ScreenToLogical(coverW + 32f, coverH + 32f);

        int x = (int)MathF.Floor(topLeft.X);
        int y = (int)MathF.Floor(topLeft.Y);
        int w = (int)MathF.Ceiling(bottomRight.X - x);
        int h = (int)MathF.Ceiling(bottomRight.Y - y);
        if (w <= 0 || h <= 0)
            return false;

        expandedRect = new Rectangle(x, y, w, h);
        return true;
    }
}
