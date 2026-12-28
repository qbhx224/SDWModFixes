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
    private static Harmony? PatchHarmony;
    private static IMonitor Monitor = null!;
    private static volatile bool HasCjbFix;
    private static volatile bool HasLookupFix;
    private static int StardewUiPatched;
    private static PropertyInfo? StardewUiTextProp;
    private static PropertyInfo? StardewUiPlaceholderProp;
    private static PropertyInfo? StardewUiMaxLengthProp;
    private static FieldInfo? StardewUiInterceptorField;
    private static MethodInfo? StardewUiReleaseMethod;
    private static readonly object PatchSync = new();
    private static readonly HashSet<MethodInfo> PatchedDrawOverrides = [];
    private static List<DrawnTextBox> DrawingBoxes = [];
    private static List<DrawnTextBox> VisibleBoxes = [];
    private static PendingTap? PendingPress;
    private static TextResult? PendingTextResult;
    private static StardewUiTextResult? PendingStardewUiResult;
    private static TextBox? StatusBarBox;
    private static int LastExternalKeyboardTick = int.MinValue;
    [ThreadStatic] private static bool OpeningFallbackKeyboard;

    internal static bool ApplyPatches(Harmony harmony, IMonitor monitor)
    {
        PatchHarmony = harmony;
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
            case "StardewUI":
                TryPatchStardewUiTextInput(assembly);
                break;
        }

        TryPatchTextBoxSubclasses(assembly);
    }

    private static void TryPatchTextBoxSubclasses(Assembly assembly)
    {
        if (PatchHarmony is null || assembly.IsDynamic)
            return;

        string? asmName = assembly.GetName().Name;
        if (string.IsNullOrEmpty(asmName)
            || asmName.StartsWith("System", StringComparison.Ordinal)
            || asmName.StartsWith("Microsoft", StringComparison.Ordinal)
            || asmName.StartsWith("Mono", StringComparison.Ordinal)
            || asmName is "mscorlib" or "netstandard" or "StardewValley" or "StardewModdingAPI" or "0Harmony")
            return;

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).ToArray()!;
        }
        catch
        {
            return;
        }

        foreach (Type type in types)
        {
            if (type.IsAbstract || !typeof(TextBox).IsAssignableFrom(type) || type == typeof(TextBox) || type == typeof(ChatTextBox))
                continue;

            MethodInfo? drawMethod = AccessTools.DeclaredMethod(type, nameof(TextBox.Draw), [typeof(SpriteBatch), typeof(bool)]);
            if (drawMethod is null)
                continue;

            lock (PatchSync)
            {
                if (!PatchedDrawOverrides.Add(drawMethod))
                    continue;
            }

            try
            {
                var patch = new MobilePatch(PatchHarmony, Monitor, typeof(TextInputAdapter));
                if (patch.Apply(drawMethod, postfix: nameof(Postfix_TextBoxDraw)))
                    Monitor.Log($"[MobileModUiFix] Patched custom TextBox.Draw on {type.FullName} for Android soft keyboard.", LogLevel.Trace);
            }
            catch (Exception ex)
            {
                Monitor.LogOnce($"[MobileModUiFix] Failed to patch {type.FullName}.Draw: {ex.Message}", LogLevel.Warn);
            }
        }
    }

    private static void TryPatchStardewUiTextInput(Assembly stardewUiAssembly)
    {
        if (PatchHarmony is null || Interlocked.CompareExchange(ref StardewUiPatched, 1, 0) != 0)
            return;

        try
        {
            Type? textInputType = stardewUiAssembly.GetType("StardewUI.Widgets.TextInput", throwOnError: false);
            MethodInfo? captureMethod = textInputType is null
                ? null
                : AccessTools.DeclaredMethod(textInputType, "Capture", [typeof(Vector2)]);
            if (textInputType is null || captureMethod is null)
            {
                Interlocked.Exchange(ref StardewUiPatched, 0);
                return;
            }

            StardewUiTextProp = AccessTools.Property(textInputType, "Text");
            StardewUiPlaceholderProp = AccessTools.Property(textInputType, "Placeholder");
            StardewUiMaxLengthProp = AccessTools.Property(textInputType, "MaxLength");
            StardewUiInterceptorField = AccessTools.Field(textInputType, "textBoxInterceptor");
            StardewUiReleaseMethod = AccessTools.DeclaredMethod(textInputType, "Release", Type.EmptyTypes);

            var patch = new MobilePatch(PatchHarmony, Monitor, typeof(TextInputAdapter));
            if (patch.Apply(captureMethod, prefix: nameof(Prefix_StardewUiTextInputCapture)))
                Monitor.Log("[MobileModUiFix] Patched StardewUI.Widgets.TextInput for Android soft keyboard.", LogLevel.Info);
            else
                Interlocked.Exchange(ref StardewUiPatched, 0);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref StardewUiPatched, 0);
            Monitor.LogOnce($"[MobileModUiFix] Failed to patch StardewUI.Widgets.TextInput: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_StardewUiTextInputCapture(object __instance)
    {
        if (IsKeyboardOpen || IsResetPending)
            return false;

        try
        {
            StardewUiReleaseMethod?.Invoke(__instance, null);
        }
        catch { }

        string currentText = StardewUiTextProp?.GetValue(__instance) as string ?? "";
        string placeholder = StardewUiPlaceholderProp?.GetValue(__instance) as string ?? "";
        TextBox? interceptor = StardewUiInterceptorField?.GetValue(__instance) as TextBox;
        var targetRef = new WeakReference<object>(__instance);

        OpeningFallbackKeyboard = true;
        try
        {
            Task<string> task = KeyboardInput.Show(placeholder, "", currentText, false);
            if (interceptor is not null)
                StatusBarBox = interceptor;
            _ = task.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully && completed.Result is { } value)
                    Interlocked.Exchange(ref PendingStardewUiResult, new StardewUiTextResult(targetRef, value));
                else if (completed.Exception is { } error)
                    Monitor.LogOnce($"[MobileModUiFix] StardewUI keyboard failed: {error.GetBaseException().Message}", LogLevel.Warn);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Couldn't open Android keyboard for StardewUI: {ex.Message}", LogLevel.Warn);
        }
        finally
        {
            OpeningFallbackKeyboard = false;
        }

        return false;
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

    internal static bool IsPointInVisibleBox(Vector2 point)
    {
        if (VisibleBoxes.Count == 0 || GetFrontMenu() is not { } menu || SkipMenu(menu))
            return false;

        for (int i = VisibleBoxes.Count - 1; i >= 0; i--)
        {
            DrawnTextBox drawn = VisibleBoxes[i];
            if (drawn.ScreenBounds.Contains((int)point.X, (int)point.Y)
                && drawn.Menu.TryGetTarget(out IClickableMenu? drawnMenu) && ReferenceEquals(drawnMenu, menu)
                && drawn.Box.TryGetTarget(out _))
                return true;
        }

        return false;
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
        if (result is not null && result.Box.TryGetTarget(out TextBox? box))
        {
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

        StardewUiTextResult? uiResult = Interlocked.Exchange(ref PendingStardewUiResult, null);
        if (uiResult is not null && uiResult.Input.TryGetTarget(out object? uiInput))
        {
            try
            {
                string value = uiResult.Value;
                if (StardewUiMaxLengthProp?.GetValue(uiInput) is int maxLen && maxLen > 0 && value.Length > maxLen)
                    value = value[..maxLen];
                StardewUiTextProp?.SetValue(uiInput, value);
                StardewUiReleaseMethod?.Invoke(uiInput, null);
            }
            catch (Exception ex)
            {
                Monitor.LogOnce($"[MobileModUiFix] Couldn't apply StardewUI keyboard input: {ex.Message}", LogLevel.Warn);
            }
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
        Interlocked.Exchange(ref PendingStardewUiResult, null);
        StatusBarBox = null;
        DrawingBoxes.Clear();
        VisibleBoxes.Clear();
    }

    private readonly record struct DrawnTextBox(WeakReference<TextBox> Box, Rectangle ScreenBounds, WeakReference<IClickableMenu> Menu);
    private sealed record PendingTap(WeakReference<TextBox> Box, WeakReference<IClickableMenu> Menu, int PressedTick);
    private sealed record TextResult(WeakReference<TextBox> Box, string Value);
    private sealed record StardewUiTextResult(WeakReference<object> Input, string Value);
}
