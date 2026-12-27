namespace SDWModFixes;

public sealed class LookupAnythingFixConfig
{
    public bool EnableAimMode { get; set; } = true;
    public bool EnableLongPress { get; set; } = false;
    public int LongPressMs { get; set; } = 450;
    public bool EnableTouchDragScroll { get; set; } = true;
}
