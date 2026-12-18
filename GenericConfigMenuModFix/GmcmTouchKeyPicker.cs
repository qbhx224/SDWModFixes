using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Stardew-styled touchscreen keybind picker replacing GMCM's keyboard-only <c>KeybindOverlay</c> on Android.
/// Supports single-key (<see cref="SButton"/>) and multi-key combo (<see cref="KeybindList"/>) options,
/// 3 touch-friendly key tabs (A-Z, F1-F12, Digits/Common), optional Ctrl/Shift/Alt modifiers,
/// Clear/Cancel/OK actions, and live capture if a physical Bluetooth keyboard is attached.
/// </summary>
internal sealed class GmcmTouchKeyPicker
{
    private readonly record struct KeyChoice(SButton Button, string Label);

    private static readonly KeyChoice[] LetterKeys =
    [
        new(SButton.A, "A"), new(SButton.B, "B"), new(SButton.C, "C"), new(SButton.D, "D"),
        new(SButton.E, "E"), new(SButton.F, "F"), new(SButton.G, "G"), new(SButton.H, "H"),
        new(SButton.I, "I"), new(SButton.J, "J"), new(SButton.K, "K"), new(SButton.L, "L"),
        new(SButton.M, "M"), new(SButton.N, "N"), new(SButton.O, "O"), new(SButton.P, "P"),
        new(SButton.Q, "Q"), new(SButton.R, "R"), new(SButton.S, "S"), new(SButton.T, "T"),
        new(SButton.U, "U"), new(SButton.V, "V"), new(SButton.W, "W"), new(SButton.X, "X"),
        new(SButton.Y, "Y"), new(SButton.Z, "Z")
    ];

    private static readonly KeyChoice[] FunctionKeys =
    [
        new(SButton.F1, "F1"), new(SButton.F2, "F2"), new(SButton.F3, "F3"), new(SButton.F4, "F4"),
        new(SButton.F5, "F5"), new(SButton.F6, "F6"), new(SButton.F7, "F7"), new(SButton.F8, "F8"),
        new(SButton.F9, "F9"), new(SButton.F10, "F10"), new(SButton.F11, "F11"), new(SButton.F12, "F12")
    ];

    private static readonly KeyChoice[] CommonKeys =
    [
        new(SButton.D1, "1"), new(SButton.D2, "2"), new(SButton.D3, "3"), new(SButton.D4, "4"),
        new(SButton.D5, "5"), new(SButton.D6, "6"), new(SButton.D7, "7"), new(SButton.D8, "8"),
        new(SButton.D9, "9"), new(SButton.D0, "0"),
        new(SButton.Tab, "Tab"), new(SButton.Space, UiText.Pick("空格", "空白鍵", "Space")), new(SButton.Back, UiText.Pick("退格", "退格鍵", "Back")), new(SButton.Enter, UiText.Pick("回车", "Enter", "Enter")),
        new(SButton.OemTilde, "~"), new(SButton.OemMinus, "-"), new(SButton.OemPlus, "+"),
        new(SButton.Insert, "Ins"), new(SButton.Delete, "Del"), new(SButton.Home, "Home"),
        new(SButton.End, "End"), new(SButton.PageUp, "PgUp"), new(SButton.PageDown, "PgDn"),
        new(SButton.LeftShift, "Shift")
    ];

    private static readonly Color PanelBgTint = Color.White;
    private static readonly Color CardBg = new(253, 245, 229);
    private static readonly Color CardSelectedBg = new(206, 242, 198);
    private static readonly Color TabActiveBg = new(255, 232, 178);
    private static readonly Color ModActiveBg = new(255, 224, 168);
    private static readonly Color WarmInk = new(102, 52, 22);
    private static readonly Color MutedInk = new(138, 86, 52);
    private static readonly Color GreenInk = new(28, 108, 44);
    private static readonly Color RedInk = new(166, 38, 32);

    private readonly string _optionName;
    private readonly bool _singleButtonOnly;
    private readonly Action<List<Keybind>> _commitAndClose;
    private readonly Action _cancelAndClose;

    private int _activeTab; // 0=Letters, 1=F1-F12, 2=Digits/Common
    private bool _modCtrl;
    private bool _modShift;
    private bool _modAlt;
    private SButton _selectedKey = SButton.None;

    private int _lastW;
    private int _lastH;
    private Rectangle _panel;
    private Rectangle _previewPill;
    private readonly Rectangle[] _tabRects = new Rectangle[3];
    private readonly Rectangle[] _modRects = new Rectangle[3];
    private readonly List<(Rectangle Rect, KeyChoice Choice)> _gridItems = [];
    private Rectangle _clearBtn;
    private Rectangle _cancelBtn;
    private Rectangle _okBtn;

    public GmcmTouchKeyPicker(
        Keybind[]? initialKeybinds,
        bool singleButtonOnly,
        string? optionName,
        Action<List<Keybind>> commitAndClose,
        Action cancelAndClose)
    {
        _optionName = string.IsNullOrWhiteSpace(optionName) ? UiText.Pick("快捷键", "快速鍵", "Hotkey") : optionName.Trim();
        _singleButtonOnly = singleButtonOnly;
        _commitAndClose = commitAndClose;
        _cancelAndClose = cancelAndClose;

        LoadInitialSelection(initialKeybinds);
        Reflow();
    }

    private void LoadInitialSelection(Keybind[]? keybinds)
    {
        if (keybinds is null || keybinds.Length == 0)
            return;

        // Pick first bound keybind to initialize picker state
        foreach (Keybind kb in keybinds)
        {
            if (kb is null || !kb.IsBound || kb.Buttons is null || kb.Buttons.Length == 0)
                continue;

            foreach (SButton b in kb.Buttons)
            {
                if (b == SButton.None)
                    continue;

                if (!_singleButtonOnly && b is SButton.LeftControl or SButton.RightControl)
                    _modCtrl = true;
                else if (!_singleButtonOnly && b is SButton.LeftShift or SButton.RightShift && kb.Buttons.Length > 1)
                    _modShift = true;
                else if (!_singleButtonOnly && b is SButton.LeftAlt or SButton.RightAlt)
                    _modAlt = true;
                else if (_selectedKey == SButton.None)
                    _selectedKey = b;
            }
            break;
        }

        // Auto-select matching tab for initial key
        if (_selectedKey != SButton.None)
        {
            if (Array.Exists(FunctionKeys, k => k.Button == _selectedKey))
                _activeTab = 1;
            else if (Array.Exists(CommonKeys, k => k.Button == _selectedKey))
                _activeTab = 2;
            else
                _activeTab = 0;
        }
    }

    private KeyChoice[] CurrentTabChoices => _activeTab switch
    {
        1 => FunctionKeys,
        2 => CommonKeys,
        _ => LetterKeys
    };

    private SButton[] BuildSelectedButtons()
    {
        List<SButton> list = new(4);
        if (!_singleButtonOnly)
        {
            if (_modCtrl && _selectedKey is not (SButton.LeftControl or SButton.RightControl))
                list.Add(SButton.LeftControl);
            if (_modShift && _selectedKey is not (SButton.LeftShift or SButton.RightShift))
                list.Add(SButton.LeftShift);
            if (_modAlt && _selectedKey is not (SButton.LeftAlt or SButton.RightAlt))
                list.Add(SButton.LeftAlt);
        }

        if (_selectedKey != SButton.None)
            list.Add(_selectedKey);

        if (_singleButtonOnly && list.Count > 1)
            return [list[^1]];

        return list.ToArray();
    }

    private string FormatSelectionPreview()
    {
        SButton[] buttons = BuildSelectedButtons();
        if (buttons.Length == 0)
            return UiText.Pick("(无)", "(無)", "(None)");

        string[] parts = new string[buttons.Length];
        for (int i = 0; i < buttons.Length; i++)
        {
            parts[i] = buttons[i] switch
            {
                SButton.LeftControl or SButton.RightControl => "Ctrl",
                SButton.LeftShift or SButton.RightShift => "Shift",
                SButton.LeftAlt or SButton.RightAlt => "Alt",
                _ => buttons[i].ToString()
            };
        }
        return string.Join(" + ", parts);
    }

    private void Reflow()
    {
        int vw = Math.Max(320, Game1.uiViewport.Width);
        int vh = Math.Max(240, Game1.uiViewport.Height);
        _lastW = vw;
        _lastH = vh;

        int pw = Math.Clamp((int)(vw * 0.80f), 640, 1020);
        int ph = Math.Clamp((int)(vh * 0.86f), 450, 620);
        _panel = new Rectangle((vw - pw) / 2, (vh - ph) / 2, pw, ph);

        int padX = 28;
        int innerW = _panel.Width - padX * 2;
        int pillW = Math.Clamp(innerW / 3, 180, 280);
        _previewPill = new Rectangle(_panel.Right - padX - pillW, _panel.Y + 20, pillW, 44);

        // Tabs & optional modifier toggles row
        int ctrlY = _panel.Y + 76;
        int ctrlH = 44;
        int modAreaW = _singleButtonOnly ? 0 : Math.Clamp(innerW / 3, 210, 270);
        int tabAreaW = _singleButtonOnly ? innerW : (innerW - modAreaW - 14);
        int tabGap = 8;
        int tabW = (tabAreaW - tabGap * 2) / 3;
        for (int i = 0; i < 3; i++)
            _tabRects[i] = new Rectangle(_panel.X + padX + i * (tabW + tabGap), ctrlY, tabW, ctrlH);

        if (!_singleButtonOnly)
        {
            int modStartX = _panel.X + padX + tabAreaW + 14;
            int modGap = 6;
            int modW = (modAreaW - modGap * 2) / 3;
            for (int i = 0; i < 3; i++)
                _modRects[i] = new Rectangle(modStartX + i * (modW + modGap), ctrlY, modW, ctrlH);
        }
        else
        {
            for (int i = 0; i < 3; i++)
                _modRects[i] = Rectangle.Empty;
        }

        // Key grid
        int gridTop = ctrlY + ctrlH + 14;
        int bottomAreaH = 74;
        int gridH = Math.Max(160, _panel.Bottom - gridTop - bottomAreaH - 10);
        RebuildGridLayout(_panel.X + padX, gridTop, innerW, gridH);

        // Bottom buttons: Clear | Cancel | OK
        int btnY = _panel.Bottom - bottomAreaH + 8;
        int btnH = 52;
        int btnGap = 16;
        int clearW = Math.Clamp(innerW / 4, 130, 190);
        int actW = Math.Clamp((innerW - clearW - btnGap * 2) / 2, 140, 220);
        _clearBtn = new Rectangle(_panel.X + padX, btnY, clearW, btnH);
        _okBtn = new Rectangle(_panel.Right - padX - actW, btnY, actW, btnH);
        _cancelBtn = new Rectangle(_okBtn.X - btnGap - actW, btnY, actW, btnH);
    }

    private void RebuildGridLayout(int gx, int gy, int gw, int gh)
    {
        _gridItems.Clear();
        KeyChoice[] choices = CurrentTabChoices;
        int cols = _activeTab switch
        {
            0 => 7,
            1 => 6,
            _ => 6
        };
        int rows = (choices.Length + cols - 1) / cols;
        int gapX = 8;
        int gapY = 8;
        int cellW = Math.Max(48, (gw - gapX * (cols - 1)) / cols);
        int cellH = Math.Clamp((gh - gapY * (rows - 1)) / Math.Max(1, rows), 42, 74);

        int totalH = rows * cellH + (rows - 1) * gapY;
        int startY = gy + Math.Max(0, (gh - totalH) / 2);

        for (int i = 0; i < choices.Length; i++)
        {
            int r = i / cols;
            int c = i % cols;
            int x = gx + c * (cellW + gapX);
            int y = startY + r * (cellH + gapY);
            _gridItems.Add((new Rectangle(x, y, cellW, cellH), choices[i]));
        }
    }

    public void OnLeftClick(int x, int y)
    {
        if (_lastW != Game1.uiViewport.Width || _lastH != Game1.uiViewport.Height)
            Reflow();

        // Tap outside panel -> cancel cleanly
        if (!_panel.Contains(x, y))
        {
            Game1.playSound("bigDeSelect");
            _cancelAndClose();
            return;
        }

        // Category tabs
        for (int i = 0; i < _tabRects.Length; i++)
        {
            if (_tabRects[i].Contains(x, y))
            {
                if (_activeTab != i)
                {
                    _activeTab = i;
                    Game1.playSound("shwip");
                    Reflow();
                }
                return;
            }
        }

        // Modifier toggles
        if (!_singleButtonOnly)
        {
            if (_modRects[0].Contains(x, y))
            {
                _modCtrl = !_modCtrl;
                Game1.playSound("drumkit6");
                return;
            }
            if (_modRects[1].Contains(x, y))
            {
                _modShift = !_modShift;
                Game1.playSound("drumkit6");
                return;
            }
            if (_modRects[2].Contains(x, y))
            {
                _modAlt = !_modAlt;
                Game1.playSound("drumkit6");
                return;
            }
        }

        // Grid keys
        for (int i = 0; i < _gridItems.Count; i++)
        {
            if (_gridItems[i].Rect.Contains(x, y))
            {
                _selectedKey = _gridItems[i].Choice.Button;
                Game1.playSound("smallSelect");
                return;
            }
        }

        // Clear
        if (_clearBtn.Contains(x, y))
        {
            _selectedKey = SButton.None;
            _modCtrl = _modShift = _modAlt = false;
            Game1.playSound("trashcan");
            return;
        }

        // Cancel
        if (_cancelBtn.Contains(x, y))
        {
            Game1.playSound("bigDeSelect");
            _cancelAndClose();
            return;
        }

        // OK
        if (_okBtn.Contains(x, y))
        {
            Game1.playSound("coin");
            SButton[] selected = BuildSelectedButtons();
            List<Keybind> result = [];
            if (selected.Length > 0)
                result.Add(new Keybind(selected));
            _commitAndClose(result);
        }
    }

    public void OnButtonsChanged(ButtonsChangedEventArgs e)
    {
        if (e.Released.Contains(SButton.Escape))
        {
            Game1.playSound("bigDeSelect");
            _cancelAndClose();
            return;
        }

        // Also support physical Bluetooth keyboard / controller capture if attached
        foreach (SButton pressed in e.Pressed)
        {
            if (pressed is SButton.None or SButton.Escape
                or SButton.MouseLeft or SButton.MouseRight or SButton.MouseMiddle
                or SButton.MouseX1 or SButton.MouseX2)
                continue;

            if (!_singleButtonOnly && pressed is SButton.LeftControl or SButton.RightControl)
            {
                _modCtrl = true;
                continue;
            }
            if (!_singleButtonOnly && pressed is SButton.LeftShift or SButton.RightShift)
            {
                _modShift = true;
                continue;
            }
            if (!_singleButtonOnly && pressed is SButton.LeftAlt or SButton.RightAlt)
            {
                _modAlt = true;
                continue;
            }

            _selectedKey = pressed;
            Game1.playSound("smallSelect");
            break;
        }
    }

    public void Draw(SpriteBatch b)
    {
        if (_lastW != Game1.uiViewport.Width || _lastH != Game1.uiViewport.Height)
            Reflow();

        int vw = Game1.uiViewport.Width;
        int vh = Game1.uiViewport.Height;
        if (Game1.staminaRect is not null)
            b.Draw(Game1.staminaRect, new Rectangle(0, 0, vw, vh), Color.Black * 0.72f);

        IClickableMenu.drawTextureBox(b, _panel.X, _panel.Y, _panel.Width, _panel.Height, PanelBgTint);

        SpriteFont? titleFont = Game1.dialogueFont ?? Game1.smallFont;
        SpriteFont? bodyFont = Game1.smallFont ?? Game1.dialogueFont;
        if (titleFont is null || bodyFont is null)
            return;

        // Header title + live key preview pill
        string titleText = ResolveLabel(titleFont, string.Format(UiText.Pick("选择按键：{0}", "選擇按鍵：{0}", "Choose key: {0}"), _optionName), $"Key: {_optionName}");
        DrawLeftText(b, titleFont, titleText, new Rectangle(_panel.X + 28, _panel.Y + 20, _previewPill.X - _panel.X - 40, 44), WarmInk, 0.86f);

        string preview = FormatSelectionPreview();
        bool hasKey = _selectedKey != SButton.None || (!_singleButtonOnly && (_modCtrl || _modShift || _modAlt));
        DrawFlatButton(b, bodyFont, _previewPill, ResolveLabel(bodyFont, string.Format(UiText.Pick("当前: {0}", "目前: {0}", "Current: {0}"), preview), preview), hasKey ? CardSelectedBg : CardBg, hasKey ? GreenInk : MutedInk, 0.80f);

        // Tabs
        string[] tabLabels = [UiText.Pick("字母 A-Z", "字母 A-Z", "Letters A-Z"), UiText.Pick("功能 F1-F12", "功能 F1-F12", "F1-F12"), UiText.Pick("数字与常用", "數字與常用", "More keys")];
        string[] tabFallbacks = ["A-Z", "F1-F12", "0-9 & Keys"];
        for (int i = 0; i < 3; i++)
        {
            bool active = _activeTab == i;
            DrawFlatButton(b, bodyFont, _tabRects[i], ResolveLabel(bodyFont, tabLabels[i], tabFallbacks[i]), active ? TabActiveBg : CardBg, active ? WarmInk : MutedInk, 0.76f);
        }

        // Modifiers
        if (!_singleButtonOnly)
        {
            DrawFlatButton(b, bodyFont, _modRects[0], "Ctrl", _modCtrl ? ModActiveBg : CardBg, _modCtrl ? WarmInk : MutedInk, 0.74f);
            DrawFlatButton(b, bodyFont, _modRects[1], "Shift", _modShift ? ModActiveBg : CardBg, _modShift ? WarmInk : MutedInk, 0.74f);
            DrawFlatButton(b, bodyFont, _modRects[2], "Alt", _modAlt ? ModActiveBg : CardBg, _modAlt ? WarmInk : MutedInk, 0.74f);
        }

        // Key grid
        for (int i = 0; i < _gridItems.Count; i++)
        {
            var (rect, choice) = _gridItems[i];
            bool selected = _selectedKey == choice.Button;
            string lbl = ResolveLabel(bodyFont, choice.Label, choice.Button.ToString());
            DrawFlatButton(b, bodyFont, rect, lbl, selected ? CardSelectedBg : CardBg, selected ? GreenInk : WarmInk, 0.82f);
        }

        // Bottom actions
        DrawFlatButton(b, bodyFont, _clearBtn, ResolveLabel(bodyFont, UiText.Pick("清空绑定", "解除綁定", "Clear"), "Clear"), new Color(255, 224, 210), RedInk, 0.82f);
        DrawFlatButton(b, bodyFont, _cancelBtn, ResolveLabel(bodyFont, UiText.Pick("取消", "取消", "Cancel"), "Cancel"), CardBg, WarmInk, 0.84f);
        DrawFlatButton(b, bodyFont, _okBtn, ResolveLabel(bodyFont, UiText.Pick("确定", "確定", "OK"), "OK"), CardSelectedBg, GreenInk, 0.86f);
    }

    private static void DrawFlatButton(SpriteBatch b, SpriteFont font, Rectangle rect, string text, Color fill, Color ink, float maxScale)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        if (Game1.staminaRect is not null)
        {
            Color border = new(133, 74, 34);
            b.Draw(Game1.staminaRect, rect, border);
            if (rect.Width > 6 && rect.Height > 6)
                b.Draw(Game1.staminaRect, new Rectangle(rect.X + 3, rect.Y + 3, rect.Width - 6, rect.Height - 6), fill);
        }

        Vector2 size = font.MeasureString(text);
        float scale = Math.Clamp(
            MathF.Min((rect.Width - 12f) / MathF.Max(1f, size.X), (rect.Height - 8f) / MathF.Max(1f, size.Y)),
            0.48f,
            maxScale
        );
        Vector2 pos = new(
            rect.X + (rect.Width - size.X * scale) * 0.5f,
            rect.Y + (rect.Height - size.Y * scale) * 0.5f
        );
        b.DrawString(font, text, pos, ink, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
    }

    private static void DrawLeftText(SpriteBatch b, SpriteFont font, string text, Rectangle rect, Color ink, float maxScale)
    {
        if (rect.Width <= 4 || rect.Height <= 4 || string.IsNullOrEmpty(text))
            return;

        Vector2 size = font.MeasureString(text);
        float scale = Math.Clamp(
            MathF.Min(rect.Width / MathF.Max(1f, size.X), rect.Height / MathF.Max(1f, size.Y)),
            0.48f,
            maxScale
        );
        Vector2 pos = new(rect.X, rect.Y + (rect.Height - size.Y * scale) * 0.5f);
        b.DrawString(font, text, pos, ink, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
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
            if (ch is '\r' or '\n')
                continue;
            if (!chars.Contains(ch))
                return false;
        }
        return true;
    }
}
