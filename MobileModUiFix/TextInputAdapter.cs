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

internal static class TextInputAdapter
{
    private const int TouchMargin = 4;
    private const int MinimumTextBoxHeight = 48;
    private static readonly FieldInfo? SpriteEffectField = AccessTools.Field(typeof(SpriteBatch), "_spriteEffect");
    private static readonly PropertyInfo? TransformMatrixProperty = SpriteEffectField is { } effectField
        ? AccessTools.Property(effectField.FieldType, "TransformMatrix")
        : null;
    private static readonly FieldInfo? GlobalMatrixField = AccessTools.Field(typeof(SpriteBatch), "globalMatrix");
    private static IMonitor Monitor = null!;
    private static volatile bool HasCjbFix;
    private static volatile bool HasLookupFix;
    private static List<DrawnTextBox> DrawingBoxes = [];
    private static List<DrawnTextBox> VisibleBoxes = [];
    private static PendingTap? PendingPress;
    private static TextResult? PendingTextResult;
    private static TextBox? StatusBarBox;
    private static int LastExternalKeyboardTick = int.MinValue;
    [ThreadStatic] private static bool OpeningFallbackKeyboard;

    internal static bool ApplyPatches(Harmony harmony, IMonitor monitor)
    {
        Monitor = monitor;
        var patch = new MobilePatch(harmony, monitor, typeof(TextInputAdapter));
        patch.Apply(AccessTools.DeclaredMethod(typeof(TextBox), "ShowAndroidKeyboard", Type.EmptyTypes), prefix: nameof(Prefix_ExternalKeyboard));
        if (!patch.Apply(AccessTools.DeclaredMethod(typeof(KeyboardInput), nameof(KeyboardInput.Show),
                [typeof(string), typeof(string), typeof(string), typeof(bool)]), prefix: nameof(Prefix_ExternalKeyboard)))
            return false;

        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => RecordDedicatedFix(args.LoadedAssembly);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            RecordDedicatedFix(assembly);

        return patch.Apply(AccessTools.DeclaredMethod(typeof(TextBox), nameof(TextBox.Draw), [typeof(SpriteBatch), typeof(bool)]),
            postfix: nameof(Postfix_TextBoxDraw));
    }

    private static void RecordDedicatedFix(Assembly assembly)
    {
        switch (assembly.GetName().Name)
        {
            case "CjbItemSpawnerFix":
                HasCjbFix = true;
                break;
            case "LookupAnythingFix":
                HasLookupFix = true;
                break;
        }
    }

    internal static void BeginFrame() => DrawingBoxes.Clear();

    internal static void EndFrame(bool completed)
    {
        if (completed)
            (DrawingBoxes, VisibleBoxes) = (VisibleBoxes, DrawingBoxes);
        else
            VisibleBoxes.Clear();
    }

    private static void Postfix_TextBoxDraw(TextBox __instance, SpriteBatch __0)
    {
        if (!IsDrawingFrame || IsKeyboardOpen || __instance is ChatTextBox || __instance.Width <= 0
            || GetFrontMenu() is not { } menu || SkipMenu(menu))
            return;

        Vector2 topLeft = new(__instance.X, __instance.Y);
        Vector2 bottomRight = topLeft + new Vector2(__instance.Width, Math.Max(__instance.Height, MinimumTextBoxHeight));
        object? effect = SpriteEffectField?.GetValue(__0);
        object? transform = effect is null ? null : TransformMatrixProperty?.GetValue(effect);
        if ((transform ?? GlobalMatrixField?.GetValue(null)) is Matrix matrix)
        {
            topLeft = Vector2.Transform(topLeft, matrix);
            bottomRight = Vector2.Transform(bottomRight, matrix);
        }
        if (!float.IsFinite(topLeft.X) || !float.IsFinite(topLeft.Y) || !float.IsFinite(bottomRight.X) || !float.IsFinite(bottomRight.Y))
            return;

        Viewport drawViewport = __0.GraphicsDevice.Viewport;
        if (drawViewport.Width <= 0 || drawViewport.Height <= 0
            || Game1.uiViewport.Width <= 0 || Game1.uiViewport.Height <= 0)
            return;

        float scaleX = (float)Game1.uiViewport.Width / drawViewport.Width;
        float scaleY = (float)Game1.uiViewport.Height / drawViewport.Height;
        int left = (int)MathF.Floor((Math.Min(topLeft.X, bottomRight.X) - drawViewport.X) * scaleX) - TouchMargin;
        int top = (int)MathF.Floor((Math.Min(topLeft.Y, bottomRight.Y) - drawViewport.Y) * scaleY) - TouchMargin;
        int right = (int)MathF.Ceiling((Math.Max(topLeft.X, bottomRight.X) - drawViewport.X) * scaleX) + TouchMargin;
        int bottom = (int)MathF.Ceiling((Math.Max(topLeft.Y, bottomRight.Y) - drawViewport.Y) * scaleY) + TouchMargin;
        Rectangle bounds = new(left, top, right - left, bottom - top);

        int existing = FindBox(DrawingBoxes, __instance, menu);
        if (existing >= 0)
        {
            DrawnTextBox drawn = DrawingBoxes[existing];
            DrawingBoxes.RemoveAt(existing);
            DrawingBoxes.Add(drawn with { ScreenBounds = bounds });
            return;
        }

        int previous = FindBox(VisibleBoxes, __instance, menu);
        DrawingBoxes.Add(previous >= 0
            ? VisibleBoxes[previous] with { ScreenBounds = bounds }
            : new DrawnTextBox(new WeakReference<TextBox>(__instance), bounds, new WeakReference<IClickableMenu>(menu)));
    }

    private static int FindBox(List<DrawnTextBox> boxes, TextBox box, IClickableMenu menu)
    {
        for (int i = boxes.Count - 1; i >= 0; i--)
        {
            DrawnTextBox candidate = boxes[i];
            if (candidate.Box.TryGetTarget(out TextBox? candidateBox) && ReferenceEquals(candidateBox, box)
                && candidate.Menu.TryGetTarget(out IClickableMenu? candidateMenu) && ReferenceEquals(candidateMenu, menu))
                return i;
        }

        return -1;
    }

    private static bool SkipMenu(IClickableMenu menu)
    {
        if (menu is NamingMenu or AnimalQueryMenu or NumberSelectionMenu or PurchaseAnimalsMenu
            or MobileCustomizer or MobileFarmChooser or OptionsPage or CharacterCustomization)
            return true;

        string? name = menu.GetType().FullName;
        return (HasCjbFix && name == "CJBItemSpawner.Framework.ItemMenu")
            || (HasLookupFix && name == "Pathoschild.Stardew.LookupAnything.Components.SearchMenu");
    }

    private static void Prefix_ExternalKeyboard()
    {
        if (OpeningFallbackKeyboard)
            return;

        Volatile.Write(ref LastExternalKeyboardTick, Game1.ticks);
        Interlocked.Exchange(ref PendingPress, null);
    }

    internal static void ObserveTouch(TouchCollection touches)
    {
        if (!DeferredTouch.TryGetSinglePress(touches, out TouchLocation contact) || IsKeyboardOpen
            || VisibleBoxes.Count == 0 || GetFrontMenu() is not { } menu || SkipMenu(menu))
            return;

        Vector2 touch = DeferredTouch.ToMenuPosition(contact.Position);

        int pressedTick = Game1.ticks;
        Interlocked.Exchange(ref PendingPress, null);
        for (int i = VisibleBoxes.Count - 1; i >= 0; i--)
        {
            DrawnTextBox drawn = VisibleBoxes[i];
            if (drawn.ScreenBounds.Contains((int)touch.X, (int)touch.Y)
                && drawn.Menu.TryGetTarget(out IClickableMenu? drawnMenu) && ReferenceEquals(drawnMenu, menu)
                && drawn.Box.TryGetTarget(out _))
            {
                Interlocked.Exchange(ref PendingPress, new PendingTap(drawn.Box, drawn.Menu, pressedTick));
                return;
            }
        }
    }

    internal static void Update()
    {
        ApplyTextResult();
        RestoreStatusBar();

        PendingTap? pending = Volatile.Read(ref PendingPress);
        if (pending is null || Game1.ticks <= pending.PressedTick
            || !ReferenceEquals(Interlocked.CompareExchange(ref PendingPress, null, pending), pending))
            return;

        if (!IsKeyboardOpen && !IsResetPending
            && Volatile.Read(ref LastExternalKeyboardTick) < pending.PressedTick
            && pending.Menu.TryGetTarget(out IClickableMenu? menu) && ReferenceEquals(menu, GetFrontMenu()) && !SkipMenu(menu)
            && pending.Box.TryGetTarget(out TextBox? box) && FindBox(VisibleBoxes, box, menu) >= 0)
        {
            OpenKeyboard(box, pending.Box);
        }
    }

    private static void ApplyTextResult()
    {
        TextResult? result = Interlocked.Exchange(ref PendingTextResult, null);
        if (result is null || !result.Box.TryGetTarget(out TextBox? box))
            return;

        try
        {
            box.Text = box.numbersOnly ? new string(result.Value.Where(char.IsDigit).ToArray()) : result.Value;
            box.Selected = false;
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Couldn't apply keyboard input: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void RestoreStatusBar()
    {
        if (StatusBarBox is not { } box || IsKeyboardOpen)
            return;

        StatusBarBox = null;
        try
        {
            box.HideStatusBar();
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Couldn't restore fullscreen after text entry: {ex.Message}", LogLevel.Debug);
        }
    }

    private static void OpenKeyboard(TextBox box, WeakReference<TextBox> target)
    {
        OpeningFallbackKeyboard = true;
        try
        {
            Task<string> task = KeyboardInput.Show(box.TitleText ?? "", "", box.Text ?? "", box.PasswordBox);
            StatusBarBox = box;
            _ = task.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully && completed.Result is { } value)
                    Interlocked.Exchange(ref PendingTextResult, new TextResult(target, value));
                else if (completed.Exception is { } error)
                    Monitor.LogOnce($"[MobileModUiFix] Android keyboard failed: {error.GetBaseException().Message}", LogLevel.Warn);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Couldn't open Android keyboard: {ex.Message}", LogLevel.Warn);
        }
        finally
        {
            OpeningFallbackKeyboard = false;
        }
    }

    internal static void Reset()
    {
        Interlocked.Exchange(ref PendingPress, null);
        StatusBarBox = null;
        DrawingBoxes.Clear();
        VisibleBoxes.Clear();
    }

    private readonly record struct DrawnTextBox(WeakReference<TextBox> Box, Rectangle ScreenBounds, WeakReference<IClickableMenu> Menu);
    private sealed record PendingTap(WeakReference<TextBox> Box, WeakReference<IClickableMenu> Menu, int PressedTick);
    private sealed record TextResult(WeakReference<TextBox> Box, string Value);
}
