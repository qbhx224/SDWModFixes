using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Self-developed Stardew-styled Title Screen Exit button positioned directly above
/// <see cref="TitleMenu.languageButton"/>. Renders with a clean 9-slice of the native
/// <c>Minigames\TitleButtons</c> wooden plaque frame (matching the Title Screen language/about
/// buttons pixel-for-pixel without any speech-bubble artifact), keeps the pixel-art doorway exit
/// glyph, adds 0.12s physical press-down feedback, and opens a native mobile Stardew wooden
/// confirmation dialog before cleanly terminating the isolated <c>:game</c> process back to ReSDW Launcher.
/// </summary>
public sealed class TitleExitButtonPlugin : IMobileFixPlugin
{
    public int ApiVersion => 2;

    private sealed class TitleExitConfig
    {
        public bool Enabled { get; set; } = true;
        public bool ConfirmBeforeExit { get; set; } = true;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    // Native Minigames\TitleButtons languageButton wooden plaque frame (27x25).
    // Outer 9-slice border (L=5, R=5, T=6, B=6) + clean parchment center sample (7,7,13,1)
    // reproduces the exact Title Screen wooden plaque with zero speech-bubble residue and full UI-recolor compatibility.
    private const int PlaqueSrcX = 52;
    private const int PlaqueSrcY = 458;
    private const int PlaqueSrcW = 27;
    private const int PlaqueSrcH = 25;
    private const int PlaqueSliceL = 5;
    private const int PlaqueSliceR = 5;
    private const int PlaqueSliceT = 6;
    private const int PlaqueSliceB = 6;

    private static readonly Rectangle VanillaRedCloseSource = new(337, 494, 12, 12);
    private static readonly Color PressedTint = new(222, 196, 156);
    private const double PressFeedbackSeconds = 0.12;

    private static IMobileFixRegistry Registry = null!;
    private static IMonitor Monitor = null!;
    private static string PluginDir = string.Empty;
    private static TitleExitConfig Config = new();

    private static Rectangle ExitButtonBounds;
    private static Rectangle DialogBoxBounds;
    private static Rectangle DialogCloseBounds;
    private static Rectangle CancelButtonBounds;
    private static Rectangle ConfirmButtonBounds;

    private static bool ConfirmDialogOpen;
    private static bool IsExiting;

    // Physical press-down feedback state (1=ExitTitleBtn, 2=CancelBtn, 3=ConfirmBtn, 4=CloseBtn)
    private static int PressedTarget;
    private static double PressElapsed;
    private static Action? PendingPressAction;

    // Cached reflection handles (Mono .NET 9 ARM64 SGen-safe)
    private static readonly FieldInfo? LanguageButtonField = AccessTools.Field(typeof(TitleMenu), "languageButton");
    private static readonly FieldInfo? IsTransitioningField = AccessTools.Field(typeof(TitleMenu), "isTransitioningButtons");
    private static readonly FieldInfo? TitleInPositionField = AccessTools.Field(typeof(TitleMenu), "titleInPosition");
    private static readonly FieldInfo? TransitioningCharField = AccessTools.Field(typeof(TitleMenu), "transitioningCharacterCreationMenu");
    private static readonly PropertyInfo? HasActiveUserProp = AccessTools.Property(typeof(TitleMenu), "HasActiveUser");

    public void Init(IMobileFixRegistry registry)
    {
        Registry = registry;
        Monitor = registry.Monitor;
        PluginDir = NormalizePluginDataDir(registry.GetPluginDirectory(this), "TitleExitButton");
        Config = LoadConfig(PluginDir);

        registry.RegisterOnCorePatched(ApplyPatches);
        registry.RegisterOnGameUpdating(OnGameUpdating);
        registry.OnLifecycleChanged += OnLifecycleChanged;
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt == AndroidLifecycleEvent.AppResume)
        {
            Config = LoadConfig(PluginDir);
            ConfirmDialogOpen = false;
            ClearPressFeedback();
        }
        else if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
        {
            ConfirmDialogOpen = false;
            ClearPressFeedback();
        }
    }

    private static bool OnGameUpdating(GameTime gameTime)
    {
        if (PendingPressAction is not null)
        {
            PressElapsed += Math.Max(0.0, gameTime.ElapsedGameTime.TotalSeconds);
            if (PressElapsed >= PressFeedbackSeconds)
            {
                Action action = PendingPressAction;
                ClearPressFeedback();
                action();
            }
        }
        return false;
    }

    private static bool StartPressFeedback(int target, Action action)
    {
        if (PendingPressAction is not null)
            return false;

        PressedTarget = target;
        PressElapsed = 0.0;
        PendingPressAction = action;
        return true;
    }

    private static void ClearPressFeedback()
    {
        PressedTarget = 0;
        PressElapsed = 0.0;
        PendingPressAction = null;
    }

    private static void ApplyPatches(Harmony _)
    {
        try
        {
            Harmony harmony = Registry.CreateHarmony("SDWModFixes.TitleExitButton");

            MethodInfo? setUpIcons = AccessTools.Method(typeof(TitleMenu), nameof(TitleMenu.setUpIcons));
            if (setUpIcons is not null)
            {
                harmony.Patch(
                    original: setUpIcons,
                    postfix: new HarmonyMethod(typeof(TitleExitButtonPlugin), nameof(Postfix_TitleMenu_SetUpIcons))
                );
            }

            MethodInfo? draw = AccessTools.Method(typeof(TitleMenu), nameof(TitleMenu.draw), [typeof(SpriteBatch)]);
            if (draw is not null)
            {
                harmony.Patch(
                    original: draw,
                    postfix: new HarmonyMethod(typeof(TitleExitButtonPlugin), nameof(Postfix_TitleMenu_Draw))
                );
            }

            MethodInfo? receiveLeftClick = AccessTools.Method(typeof(TitleMenu), nameof(TitleMenu.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)]);
            if (receiveLeftClick is not null)
            {
                harmony.Patch(
                    original: receiveLeftClick,
                    prefix: new HarmonyMethod(typeof(TitleExitButtonPlugin), nameof(Prefix_TitleMenu_ReceiveLeftClick))
                );
            }

            MethodInfo? backPressed = AccessTools.Method(typeof(TitleMenu), "backButtonPressed");
            if (backPressed is not null)
            {
                harmony.Patch(
                    original: backPressed,
                    prefix: new HarmonyMethod(typeof(TitleExitButtonPlugin), nameof(Prefix_TitleMenu_BackButtonPressed))
                );
            }

            Monitor.Log($"[TitleExitButton] Active (enabled={Config.Enabled}, confirmBeforeExit={Config.ConfirmBeforeExit}, style='title-plaque').");
        }
        catch (Exception ex)
        {
            Monitor.Log($"[TitleExitButton] Patch initialization failed: {ex}", LogLevel.Error);
        }
    }

    private static void Postfix_TitleMenu_SetUpIcons(TitleMenu __instance)
    {
        UpdateButtonBounds(__instance);
    }

    private static bool IsExitButtonVisible(TitleMenu menu)
    {
        if (!Config.Enabled || IsExiting)
            return false;
        if (TitleMenu.subMenu is not null)
            return false;
        if (IsTransitioningField?.GetValue(menu) is true)
            return false;
        if (TitleInPositionField?.GetValue(menu) is false)
            return false;
        if (TransitioningCharField?.GetValue(menu) is true)
            return false;
        if (HasActiveUserProp?.GetValue(menu) is false)
            return false;

        return true;
    }

    private static void UpdateButtonBounds(TitleMenu menu)
    {
        if (LanguageButtonField?.GetValue(menu) is not ClickableTextureComponent langBtn || langBtn.bounds.Width <= 0 || langBtn.bounds.Height <= 0)
            return;

        int viewW = menu.width > 0 ? menu.width : Game1.uiViewport.Width;
        int viewH = menu.height > 0 ? menu.height : Game1.uiViewport.Height;
        if (viewW <= 0 || viewH <= 0)
            return;

        // Square plaque centered horizontally over languageButton, with viewport-safe wrap fallback
        Rectangle lang = langBtn.bounds;
        int size = Math.Max(40, Math.Min(lang.Width, lang.Height));
        size = Math.Min(size, Math.Max(40, Math.Min(viewW, viewH) / 5));
        int maxX = Math.Max(8, viewW - size - 8);
        int maxY = Math.Max(8, viewH - size - 8);
        int x = Math.Clamp(lang.X + (lang.Width - size) / 2, 8, maxX);
        int gap = Math.Max(6, size / 5);
        int y = lang.Y - size - gap;
        if (y < 8)
        {
            y = Math.Clamp(lang.Y, 8, maxY);
            x = Math.Clamp(lang.X - size - gap, 8, maxX);
        }
        ExitButtonBounds = new Rectangle(x, Math.Clamp(y, 8, maxY), size, size);

        // Centered native mobile Stardew wooden confirmation dialog
        int dlgW = Math.Clamp((int)(viewW * 0.44f), 430, 640);
        int dlgH = 268;
        int dlgX = (viewW - dlgW) / 2;
        int dlgY = (viewH - dlgH) / 2;
        DialogBoxBounds = new Rectangle(dlgX, dlgY, dlgW, dlgH);

        int closeSize = Math.Clamp(Math.Min(viewW, viewH) / 14, 42, 60);
        DialogCloseBounds = new Rectangle(
            Math.Clamp(dlgX + dlgW - closeSize / 2 - 4, 0, viewW - closeSize),
            Math.Clamp(dlgY - closeSize / 3 + 4, 0, viewH - closeSize),
            closeSize,
            closeSize
        );

        int btnGap = 24;
        int btnW = (dlgW - 76 - btnGap) / 2;
        int btnH = 74;
        int btnY = dlgY + dlgH - btnH - 28;
        CancelButtonBounds = new Rectangle(dlgX + 38, btnY, btnW, btnH);
        ConfirmButtonBounds = new Rectangle(dlgX + 38 + btnW + btnGap, btnY, btnW, btnH);
    }

    private static bool Prefix_TitleMenu_BackButtonPressed()
    {
        if (!ConfirmDialogOpen)
            return true;

        ClearPressFeedback();
        ConfirmDialogOpen = false;
        Game1.playSound("cancel");
        return false;
    }

    private static bool Prefix_TitleMenu_ReceiveLeftClick(TitleMenu __instance, int __0, int __1)
    {
        if (!IsExitButtonVisible(__instance))
        {
            ConfirmDialogOpen = false;
            ClearPressFeedback();
            return true;
        }

        UpdateButtonBounds(__instance);

        if (PendingPressAction is not null)
            return false;

        if (ConfirmDialogOpen)
        {
            if (ConfirmButtonBounds.Contains(__0, __1))
            {
                if (StartPressFeedback(3, () =>
                {
                    ConfirmDialogOpen = false;
                    ExecuteCleanExit();
                }))
                {
                    Game1.playSound("smallSelect");
                }
            }
            else if (DialogCloseBounds.Contains(__0, __1))
            {
                if (StartPressFeedback(4, () => ConfirmDialogOpen = false))
                    Game1.playSound("bigDeSelect");
            }
            else if (CancelButtonBounds.Contains(__0, __1))
            {
                if (StartPressFeedback(2, () => ConfirmDialogOpen = false))
                    Game1.playSound("cancel");
            }
            else if (!DialogBoxBounds.Contains(__0, __1))
            {
                ConfirmDialogOpen = false;
                Game1.playSound("cancel");
            }
            return false; // Modal dialog captures all taps while open
        }

        if (ExitButtonBounds.Contains(__0, __1))
        {
            if (StartPressFeedback(1, () =>
            {
                if (Config.ConfirmBeforeExit)
                    ConfirmDialogOpen = true;
                else
                    ExecuteCleanExit();
            }))
            {
                Game1.playSound("smallSelect");
            }
            return false;
        }

        return true;
    }

    private static void Postfix_TitleMenu_Draw(TitleMenu __instance, SpriteBatch __0)
    {
        if (!IsExitButtonVisible(__instance) || __0 is null)
            return;

        UpdateButtonBounds(__instance);
        if (ExitButtonBounds.Width <= 0)
            return;

        try
        {
            // 1. Draw Title Screen wooden plaque Exit button (exact TitleButtons frame + clean center + doorway glyph)
            bool pressed = PressedTarget == 1;
            Rectangle drawRect = ExitButtonBounds;
            if (pressed)
            {
                drawRect.Y += 3;
                drawRect.Height = Math.Max(1, drawRect.Height - 3);
            }

            Texture2D? titleTex = (LanguageButtonField?.GetValue(__instance) as ClickableTextureComponent)?.texture;
            Color plaqueTint = pressed ? PressedTint : Color.White;
            Rectangle innerRect = DrawTitlePlaqueBox(__0, titleTex, drawRect, plaqueTint);

            if (Game1.staminaRect is not null)
                DrawExitDoorGlyph(__0, Game1.staminaRect, innerRect);

            // 2. Draw native mobile Stardew wooden confirmation dialog when active
            if (ConfirmDialogOpen)
                DrawConfirmationDialog(__0, __instance, titleTex);
        }
        catch
        {
            // Never disrupt TitleMenu render loop
        }
    }

    /// <summary>
    /// Draws a clean 9-slice of <c>Minigames\TitleButtons</c>'s languageButton wooden plaque
    /// without the speech bubble inside, returning the inner content rectangle.
    /// </summary>
    private static Rectangle DrawTitlePlaqueBox(SpriteBatch sb, Texture2D? titleButtonsTex, Rectangle rect, Color tint)
    {
        if (titleButtonsTex is null || titleButtonsTex.IsDisposed)
        {
            IClickableMenu.drawTextureBox(sb, rect.X, rect.Y, rect.Width, rect.Height, tint);
            int pad = Math.Max(8, Math.Min(rect.Width, rect.Height) / 6);
            return new Rectangle(rect.X + pad, rect.Y + pad, Math.Max(1, rect.Width - pad * 2), Math.Max(1, rect.Height - pad * 2));
        }

        float px = MathF.Min(rect.Width / (float)PlaqueSrcW, rect.Height / (float)PlaqueSrcH);
        int dL = Math.Clamp((int)MathF.Round(PlaqueSliceL * px), 5, Math.Max(5, rect.Width / 3));
        int dR = Math.Clamp((int)MathF.Round(PlaqueSliceR * px), 5, Math.Max(5, rect.Width / 3));
        int dT = Math.Clamp((int)MathF.Round(PlaqueSliceT * px), 6, Math.Max(6, rect.Height / 3));
        int dB = Math.Clamp((int)MathF.Round(PlaqueSliceB * px), 6, Math.Max(6, rect.Height / 3));
        int dMW = Math.Max(1, rect.Width - dL - dR);
        int dMH = Math.Max(1, rect.Height - dT - dB);

        const int sMW = PlaqueSrcW - PlaqueSliceL - PlaqueSliceR;
        const int sMH = PlaqueSrcH - PlaqueSliceT - PlaqueSliceB;

        // Top row
        sb.Draw(titleButtonsTex, new Rectangle(rect.X, rect.Y, dL, dT), new Rectangle(PlaqueSrcX, PlaqueSrcY, PlaqueSliceL, PlaqueSliceT), tint);
        sb.Draw(titleButtonsTex, new Rectangle(rect.X + dL, rect.Y, dMW, dT), new Rectangle(PlaqueSrcX + PlaqueSliceL, PlaqueSrcY, sMW, PlaqueSliceT), tint);
        sb.Draw(titleButtonsTex, new Rectangle(rect.X + dL + dMW, rect.Y, dR, dT), new Rectangle(PlaqueSrcX + PlaqueSrcW - PlaqueSliceR, PlaqueSrcY, PlaqueSliceR, PlaqueSliceT), tint);

        // Middle row (center samples pure clean interior parchment strip at offset +7,+7)
        sb.Draw(titleButtonsTex, new Rectangle(rect.X, rect.Y + dT, dL, dMH), new Rectangle(PlaqueSrcX, PlaqueSrcY + PlaqueSliceT, PlaqueSliceL, sMH), tint);
        sb.Draw(titleButtonsTex, new Rectangle(rect.X + dL, rect.Y + dT, dMW, dMH), new Rectangle(PlaqueSrcX + 7, PlaqueSrcY + 7, 13, 1), tint);
        sb.Draw(titleButtonsTex, new Rectangle(rect.X + dL + dMW, rect.Y + dT, dR, dMH), new Rectangle(PlaqueSrcX + PlaqueSrcW - PlaqueSliceR, PlaqueSrcY + PlaqueSliceT, PlaqueSliceR, sMH), tint);

        // Bottom row
        sb.Draw(titleButtonsTex, new Rectangle(rect.X, rect.Y + dT + dMH, dL, dB), new Rectangle(PlaqueSrcX, PlaqueSrcY + PlaqueSrcH - PlaqueSliceB, PlaqueSliceL, PlaqueSliceB), tint);
        sb.Draw(titleButtonsTex, new Rectangle(rect.X + dL, rect.Y + dT + dMH, dMW, dB), new Rectangle(PlaqueSrcX + PlaqueSliceL, PlaqueSrcY + PlaqueSrcH - PlaqueSliceB, sMW, PlaqueSliceB), tint);
        sb.Draw(titleButtonsTex, new Rectangle(rect.X + dL + dMW, rect.Y + dT + dMH, dR, dB), new Rectangle(PlaqueSrcX + PlaqueSrcW - PlaqueSliceR, PlaqueSrcY + PlaqueSrcH - PlaqueSliceB, PlaqueSliceR, PlaqueSliceB), tint);

        return new Rectangle(rect.X + dL, rect.Y + dT, dMW, dMH);
    }

    private static void DrawExitDoorGlyph(SpriteBatch sb, Texture2D pixel, Rectangle innerRect)
    {
        // Pixel-art wooden exit doorway + outward arrow centered neatly inside the plaque interior
        int minSide = Math.Min(innerRect.Width, innerRect.Height);
        int u = Math.Max(2, (minSide * 72 / 100) / 9);
        int iconW = u * 9;
        int iconH = u * 9;
        int x0 = innerRect.X + (innerRect.Width - iconW) / 2;
        int y0 = innerRect.Y + (innerRect.Height - iconH) / 2;

        Color doorInk = new(143, 52, 40);
        Color shadow = new Color(255, 240, 215) * 0.55f;

        DrawDoorPrimitives(sb, pixel, x0 + 1, y0 + 1, u, shadow);
        DrawDoorPrimitives(sb, pixel, x0, y0, u, doorInk);
    }

    private static void DrawDoorPrimitives(SpriteBatch sb, Texture2D pixel, int x0, int y0, int u, Color c)
    {
        // Left U-shaped door frame
        sb.Draw(pixel, new Rectangle(x0, y0, u * 5, u), c);            // top bar
        sb.Draw(pixel, new Rectangle(x0, y0 + u * 8, u * 5, u), c);    // bottom bar
        sb.Draw(pixel, new Rectangle(x0, y0, u, u * 9), c);            // left jamb
        sb.Draw(pixel, new Rectangle(x0 + u * 4, y0, u, u * 2), c);    // upper right jamb stub
        sb.Draw(pixel, new Rectangle(x0 + u * 4, y0 + u * 7, u, u * 2), c); // lower right jamb stub

        // Outward exit arrow pointing right
        sb.Draw(pixel, new Rectangle(x0 + u * 3, y0 + u * 4, u * 5, u), c); // arrow shaft
        sb.Draw(pixel, new Rectangle(x0 + u * 6, y0 + u * 2, u, u * 5), c); // arrow head base
        sb.Draw(pixel, new Rectangle(x0 + u * 7, y0 + u * 3, u, u * 3), c); // arrow head mid
        sb.Draw(pixel, new Rectangle(x0 + u * 8, y0 + u * 4, u, u), c);     // arrow tip
    }

    private static void DrawConfirmationDialog(SpriteBatch sb, TitleMenu menu, Texture2D? titleTex)
    {
        int viewW = menu.width > 0 ? menu.width : Game1.uiViewport.Width;
        int viewH = menu.height > 0 ? menu.height : Game1.uiViewport.Height;

        if (Game1.staminaRect is not null)
            sb.Draw(Game1.staminaRect, new Rectangle(0, 0, viewW, viewH), Color.Black * 0.56f);

        // Native mobile thick wooden panel (Game1.mobileSpriteSheet 95,131,34,34)
        IClickableMenu.drawTextureBox(sb, DialogBoxBounds.X, DialogBoxBounds.Y, DialogBoxBounds.Width, DialogBoxBounds.Height, Color.White);

        SpriteFont? titleFont = Game1.dialogueFont ?? Game1.smallFont;
        SpriteFont? bodyFont = Game1.smallFont ?? Game1.dialogueFont;
        if (titleFont is null || bodyFont is null)
            return;

        string title = ResolveLabel(titleFont, UiText.Pick("确认退出游戏？", "確認離開遊戲？", "Exit game?"), "Exit Game?");
        string subtitle = ResolveLabel(bodyFont, UiText.Pick("将安全关闭游戏并返回启动器", "將安全關閉遊戲並返回啟動器", "Close the game and return to the launcher"), "Close the game and return to launcher");

        Vector2 titleSize = titleFont.MeasureString(title);
        float titleScale = Math.Clamp((DialogBoxBounds.Width - 72f) / MathF.Max(1f, titleSize.X), 0.55f, 0.94f);
        Vector2 titlePos = new(
            DialogBoxBounds.X + (DialogBoxBounds.Width - titleSize.X * titleScale) * 0.5f,
            DialogBoxBounds.Y + 38f
        );
        sb.DrawString(titleFont, title, titlePos, Color.SaddleBrown, 0f, Vector2.Zero, titleScale, SpriteEffects.None, 1f);

        Vector2 subSize = bodyFont.MeasureString(subtitle);
        float subScale = Math.Clamp((DialogBoxBounds.Width - 72f) / MathF.Max(1f, subSize.X), 0.52f, 0.88f);
        Vector2 subPos = new(
            DialogBoxBounds.X + (DialogBoxBounds.Width - subSize.X * subScale) * 0.5f,
            titlePos.Y + titleSize.Y * titleScale + 14f
        );
        sb.DrawString(bodyFont, subtitle, subPos, new Color(143, 72, 44), 0f, Vector2.Zero, subScale, SpriteEffects.None, 1f);

        DrawDialogButton(sb, bodyFont, titleTex, CancelButtonBounds, Color.White, ResolveLabel(bodyFont, UiText.Pick("取消", "取消", "Cancel"), "Cancel"), Color.SaddleBrown, PressedTarget == 2);
        DrawDialogButton(sb, bodyFont, titleTex, ConfirmButtonBounds, new Color(245, 178, 168), ResolveLabel(bodyFont, UiText.Pick("退出游戏", "離開遊戲", "Exit"), "Exit"), Color.DarkRed, PressedTarget == 3);

        // Native Stardew red X close button at top-right corner
        Rectangle closeRect = DialogCloseBounds;
        bool closePressed = PressedTarget == 4;
        if (closePressed)
            closeRect.Y += 4;
        sb.Draw(Game1.mouseCursors, closeRect, VanillaRedCloseSource, closePressed ? PressedTint : Color.White);
    }

    private static void DrawDialogButton(SpriteBatch sb, SpriteFont font, Texture2D? titleTex, Rectangle rect, Color tint, string text, Color ink, bool pressed)
    {
        Rectangle drawRect = rect;
        if (pressed)
        {
            drawRect.Y += 4;
            drawRect.Height = Math.Max(1, drawRect.Height - 4);
        }

        Color effectiveTint = pressed
            ? (tint == Color.White ? PressedTint : tint * 0.82f)
            : tint;

        Rectangle inner = DrawTitlePlaqueBox(sb, titleTex, drawRect, effectiveTint);

        Vector2 size = font.MeasureString(text);
        float scale = Math.Clamp(MathF.Min((inner.Width - 14f) / MathF.Max(1f, size.X), (inner.Height - 8f) / MathF.Max(1f, size.Y)), 0.52f, 1.0f);
        Vector2 pos = new(
            inner.X + (inner.Width - size.X * scale) * 0.5f,
            inner.Y + (inner.Height - size.Y * scale) * 0.5f
        );
        sb.DrawString(font, text, pos, ink, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
    }

    private static void ExecuteCleanExit()
    {
        if (IsExiting)
            return;
        IsExiting = true;

        try
        {
            Monitor.Log("[TitleExitButton] User requested clean exit from TitleMenu.", LogLevel.Info);
            Game1.playSound("bigDeSelect");

            // Marshal onto Android UI thread, finish & remove the :game task cleanly back to ReSDW Launcher,
            // and guarantee :game process termination shortly after handoff so Android 14-17 / HyperOS never
            // reuses a half-destroyed :game process (which causes a white/black screen on the next launch).
            Type? mainActivityType = typeof(Game1).Assembly.GetType("StardewValley.MainActivity");
            object? activityObj = mainActivityType?.GetField("instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
            if (activityObj is Android.App.Activity androidActivity)
            {
                androidActivity.RunOnUiThread(() =>
                {
                    try
                    {
                        androidActivity.FinishAndRemoveTask();
                    }
                    catch
                    {
                        try { androidActivity.Finish(); } catch { }
                    }

                    try
                    {
                        var looper = Android.OS.Looper.MainLooper;
                        if (looper is not null)
                        {
                            var handler = new Android.OS.Handler(looper);
                            handler.PostDelayed(() =>
                            {
                                try { Android.OS.Process.KillProcess(Android.OS.Process.MyPid()); } catch { }
                            }, 220);
                            return;
                        }
                    }
                    catch { }

                    try { Android.OS.Process.KillProcess(Android.OS.Process.MyPid()); } catch { }
                });
                return;
            }

            MethodInfo? finishMethod = activityObj?.GetType().GetMethod("Finish", Type.EmptyTypes);
            if (activityObj is not null && finishMethod is not null)
            {
                finishMethod.Invoke(activityObj, null);
                return;
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[TitleExitButton] Clean Activity.Finish failed, falling back to Game1.quit: {ex.Message}", LogLevel.Warn);
        }

        Game1.quit = true;
    }

    private static TitleExitConfig LoadConfig(string pluginDir)
    {
        TitleExitConfig defaults = new();
        if (string.IsNullOrWhiteSpace(pluginDir))
            return defaults;

        string path = Path.Combine(pluginDir, "config.json");
        try
        {
            if (!File.Exists(path))
                return defaults;

            string json = File.ReadAllText(path);
            TitleExitConfig? parsed = JsonSerializer.Deserialize<TitleExitConfig>(json, JsonOptions);
            return parsed ?? defaults;
        }
        catch (Exception ex)
        {
            Monitor.Log($"[TitleExitButton] Failed to read config.json, using defaults: {ex.Message}", LogLevel.Warn);
            return defaults;
        }
    }

    private static string ResolveLabel(SpriteFont font, string preferred, string fallback)
    {
        if (CanRender(font, preferred))
            return preferred;
        if (CanRender(font, fallback))
            return fallback;
        return fallback;
    }

    private static bool CanRender(SpriteFont font, string text)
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

    private static string NormalizePluginDataDir(string? rawDir, string canonicalFolderName)
    {
        if (string.IsNullOrWhiteSpace(rawDir))
            return string.Empty;

        string trimmed = rawDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(Path.GetFileName(trimmed), "ModFixes", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(trimmed, canonicalFolderName);

        return trimmed;
    }
}
