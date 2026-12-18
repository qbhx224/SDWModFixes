using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Network;

namespace SDWModFixes;

/// <summary>
/// Unified single-screen Stardew wooden Co-op Lobby rendered seamlessly inside <see cref="CoopGameMenu"/>
/// when the player is on the Join tab (<c>!menu.isHostMenu</c>).
/// Matches the native Host tab's exact outer bounds (flush beneath the active tab with zero gap),
/// uses native Stardew wide parchment slot cards (<c>mouseCursors 384,396,15,15</c>) with Farm icons,
/// high-contrast dialogueFont headers, crisp right-aligned status pills, and native pixel-art Star/Close buttons.
/// </summary>
internal sealed class CoopLobbyController
{
    private readonly Func<CoopConfig> _getConfig;
    private readonly Func<string> _getPluginDir;
    private readonly IMonitor _monitor;
    private readonly LanDiscoveryScanner _scanner = new();
    private LanDiscoveryScanner? _remoteScanner;
    private RemoteCoopSession? _remote;
    private DiscoveredLanRoom? _farm;
    private Rectangle _remoteCard;
    private readonly CoopPressFeedback _press = new();

    private static readonly MethodInfo? SetMenuMethod = AccessTools.Method(typeof(CoopGameMenu), "setMenu", [typeof(IClickableMenu)]);

    private List<SavedRoomEntry> _savedRooms = [];
    private List<DiscoveredLanRoom> _lanRooms = [];

    private Rectangle _container;
    private Rectangle _inputBtn;
    private Rectangle _pasteJoinBtn;
    private Rectangle _refreshBtn;
    private Rectangle _lanPanel;
    private Rectangle _savedPanel;
    private Rectangle _lanListArea;
    private Rectangle _savedListArea;

    private readonly List<(Rectangle Card, DiscoveredLanRoom Room)> _lanCards = [];
    private readonly List<(Rectangle Card, Rectangle StarBtn, Rectangle DelBtn, SavedRoomEntry Room)> _savedCards = [];

    private int _lanScroll;
    private int _savedScroll;
    private bool _draggingLan;
    private bool _draggingSaved;
    private int _dragStartY;
    private int _dragStartScroll;
    private bool _dragMoved;

    private bool _scannerActive;
    private int _lastW;
    private int _lastH;

    public CoopLobbyController(Func<CoopConfig> getConfig, Func<string> getPluginDir, IMonitor monitor)
    {
        _getConfig = getConfig;
        _getPluginDir = getPluginDir;
        _monitor = monitor;
    }

    public void ReloadSavedRooms()
    {
        _savedRooms = CoopRoomStore.LoadRooms(_getPluginDir(), _monitor);
    }

    public void OnLeaveLobby()
    {
        _press.Clear();
        StopRemote();
        _draggingLan = false;
        _draggingSaved = false;
        if (_scannerActive)
        {
            _scanner.Stop();
            _lanRooms.Clear();
            _scannerActive = false;
        }
    }

    private void StopRemote()
    {
        _remoteScanner?.Dispose();
        _remoteScanner = null;
        _remote = null;
        _farm = null;
    }

    private void UpdateRemote(RemoteCoopSession? session)
    {
        if (session is not { Role: "guest" })
        {
            StopRemote();
            return;
        }
        if (_remote?.SessionId != session.SessionId || !_remote.Endpoint.Equals(session.Endpoint))
        {
            StopRemote();
            _remoteScanner = new LanDiscoveryScanner(session.Endpoint);
            _remoteScanner.StartOrRefresh(session.Endpoint.Port, _monitor);
        }
        _remote = session;
        _remoteScanner!.Poll(session.Endpoint.Port, _monitor);
        _farm = _remoteScanner.GetSnapshot().FirstOrDefault();
    }

    private void EnsureScannerStarted()
    {
        CoopConfig cfg = _getConfig();
        if (!cfg.EnableLanDiscovery)
            return;

        if (!_scannerActive)
        {
            _scannerActive = true;
            _scanner.StartOrRefresh(cfg.ValidatedHostPort, _monitor);
        }
    }

    private void UpdateLayout(CoopGameMenu menu)
    {
        int vw = Game1.uiViewport.Width;
        int vh = Game1.uiViewport.Height;
        if (vw <= 0 || vh <= 0)
            return;

        _lastW = vw;
        _lastH = vh;

        // Align outer wooden panel seamlessly flush underneath CoopMenu's top Host/Join tab bar
        int edgeX = Math.Max(8, Game1.xEdge);
        int topY = Math.Max(64, GameMenu.tabHeight + 2);
        int bottomPad = 8;

        _container = new Rectangle(edgeX, topY, Math.Max(420, vw - edgeX * 2), Math.Max(280, vh - topY - bottomPad));

        // Top action bar inside container (spacious, easy-to-tap Stardew wooden buttons)
        int padX = 28;
        int barY = _container.Y + 22;
        bool compact = _remote != null && _container.Height < 380;
        int barH = compact ? 44 : 66;
        if (_remote != null)
        {
            _remoteCard = new Rectangle(_container.X + padX, barY, _container.Width - 2 * padX, compact ? 54 : 74);
            barY = _remoteCard.Bottom + 8;
        }
        int btnGap = 16;
        int barInnerW = _container.Width - padX * 2;
        int btnW = (barInnerW - btnGap * 2) / 3;

        _inputBtn = new Rectangle(_container.X + padX, barY, btnW, barH);
        _pasteJoinBtn = new Rectangle(_inputBtn.Right + btnGap, barY, btnW, barH);
        _refreshBtn = new Rectangle(_pasteJoinBtn.Right + btnGap, barY, barInnerW - btnW * 2 - btnGap * 2, barH);

        // Two-column recessed split (Left 55%: Nearby LAN, Right 45%: Favorites & Recents)
        int colsTop = barY + barH + (compact ? 8 : 16);
        int colsH = Math.Max(132, _container.Bottom - colsTop - 20);
        int colGap = 18;
        int leftW = (barInnerW - colGap) * 55 / 100;
        int rightW = barInnerW - colGap - leftW;

        _lanPanel = new Rectangle(_container.X + padX, colsTop, leftW, colsH);
        _savedPanel = new Rectangle(_lanPanel.Right + colGap, colsTop, rightW, colsH);

        const int headerH = 54;
        _lanListArea = new Rectangle(_lanPanel.X + 14, _lanPanel.Y + headerH, _lanPanel.Width - 28, Math.Max(80, _lanPanel.Height - headerH - 12));
        _savedListArea = new Rectangle(_savedPanel.X + 14, _savedPanel.Y + headerH, _savedPanel.Width - 28, Math.Max(80, _savedPanel.Height - headerH - 12));

        RebuildCardBounds();
    }

    private void RebuildCardBounds()
    {
        _lanCards.Clear();
        int lanCardH = Math.Min(112, _lanListArea.Height);
        const int cardGap = 12;
        int lanMaxScroll = Math.Max(0, _lanRooms.Count * (lanCardH + cardGap) - _lanListArea.Height);
        _lanScroll = Math.Clamp(_lanScroll, 0, lanMaxScroll);

        int y = _lanListArea.Y - _lanScroll;
        for (int i = 0; i < _lanRooms.Count; i++)
        {
            Rectangle card = new(_lanListArea.X, y, _lanListArea.Width, lanCardH);
            if (card.Bottom >= _lanListArea.Y && card.Y <= _lanListArea.Bottom)
                _lanCards.Add((card, _lanRooms[i]));
            y += lanCardH + cardGap;
        }

        _savedCards.Clear();
        int savedCardH = Math.Min(92, _savedListArea.Height);
        int savedMaxScroll = Math.Max(0, _savedRooms.Count * (savedCardH + cardGap) - _savedListArea.Height);
        _savedScroll = Math.Clamp(_savedScroll, 0, savedMaxScroll);

        y = _savedListArea.Y - _savedScroll;
        for (int i = 0; i < _savedRooms.Count; i++)
        {
            Rectangle card = new(_savedListArea.X, y, _savedListArea.Width, savedCardH);
            if (card.Bottom >= _savedListArea.Y && card.Y <= _savedListArea.Bottom)
            {
                int actionSize = 48;
                int actionY = card.Y + (card.Height - actionSize) / 2;
                Rectangle delBtn = new(card.Right - actionSize - 16, actionY, actionSize, actionSize);
                Rectangle starBtn = new(delBtn.X - actionSize - 10, actionY, actionSize, actionSize);
                _savedCards.Add((card, starBtn, delBtn, _savedRooms[i]));
            }
            y += savedCardH + cardGap;
        }
    }

    public void Update(CoopGameMenu menu, GameTime time)
    {
        _press.Advance(time.ElapsedGameTime.TotalSeconds);

        if (menu.isHostMenu)
        {
            StopRemote();
            return;
        }

        UpdateRemote(_getConfig().Remote);
        if (_lastW != Game1.uiViewport.Width || _lastH != Game1.uiViewport.Height || _container.Width <= 0)
            UpdateLayout(menu);

        CoopConfig cfg = _getConfig();
        if (cfg.EnableLanDiscovery)
        {
            EnsureScannerStarted();
            _scanner.Poll(cfg.ValidatedHostPort, _monitor);
            _lanRooms = _scanner.GetSnapshot();
            RebuildCardBounds();
        }
        else if (_lanRooms.Count > 0)
        {
            _lanRooms.Clear();
            RebuildCardBounds();
        }
    }

    public bool ReceiveLeftClick(CoopGameMenu menu, int x, int y)
    {
        if (menu.isHostMenu)
            return false;

        UpdateLayout(menu);

        // Let top tab bar & close button pass through to CoopMenu!
        if (y < _container.Y)
            return false;

        if (_press.IsPressed)
            return true;

        if (_remote is { } session && _remoteCard.Contains(x, y))
        {
            if (_farm is not { } farm) return true;
            if (!farm.ProtocolCompatible)
            {
                CoopUiStyle.ShowToast(UiText.Pick("游戏版本不兼容", "遊戲版本不相容", "Incompatible game versions"),
                    farm.ProtocolVersion, 3.4, isWarning: true);
                return true;
            }
            if (_press.Start("remote", () =>
            {
                if (_getConfig().Remote?.SessionId == session.SessionId)
                    ConnectToAddress(menu, session.Endpoint.ToString(), null, null, remote: true);
            }))
                Game1.playSound("smallSelect");
            return true;
        }

        if (_inputBtn.Contains(x, y))
        {
            if (_press.Start("input", () => OpenManualAddressInput(menu, string.Empty)))
                Game1.playSound("smallSelect");
            return true;
        }

        if (_pasteJoinBtn.Contains(x, y))
        {
            if (_press.Start("paste", () => TryQuickJoinFromClipboard(menu)))
                Game1.playSound("smallSelect");
            return true;
        }

        if (_refreshBtn.Contains(x, y))
        {
            if (_press.Start("refresh", () =>
            {
                CoopConfig cfg = _getConfig();
                if (!cfg.EnableLanDiscovery)
                {
                    CoopUiStyle.ShowToast(UiText.Pick("局域网扫描已关闭", "區域網路掃描已關閉", "LAN discovery off"), UiText.Pick("可在启动器插件配置中开启", "可在啟動器插件設定中開啟", "Enable it in the launcher plugin settings"), 2.6, isWarning: true);
                    return;
                }
                _scannerActive = true;
                _scanner.StartOrRefresh(cfg.ValidatedHostPort, _monitor);
                CoopUiStyle.ShowToast(UiText.Pick("正在刷新局域网房间", "正在重新整理區域網路房間", "Refreshing LAN farms"), string.Format(UiText.Pick("扫描 UDP 端口 {0}", "掃描 UDP 連接埠 {0}", "Scanning UDP port {0}"), CoopLanProtocol.DefaultPort) + (cfg.ValidatedHostPort != CoopLanProtocol.DefaultPort ? $" / {cfg.ValidatedHostPort}" : ""), 2.0);
            }))
            {
                Game1.playSound("smallSelect");
            }
            return true;
        }

        if (_lanListArea.Contains(x, y))
        {
            _draggingLan = true;
            _dragStartY = y;
            _dragStartScroll = _lanScroll;
            _dragMoved = false;
            return true;
        }

        if (_savedListArea.Contains(x, y))
        {
            _draggingSaved = true;
            _dragStartY = y;
            _dragStartScroll = _savedScroll;
            _dragMoved = false;
            return true;
        }

        return true;
    }

    public bool LeftClickHeld(CoopGameMenu menu, int x, int y)
    {
        if (menu.isHostMenu)
            return false;

        if (_draggingLan)
        {
            int delta = y - _dragStartY;
            if (Math.Abs(delta) > 10)
            {
                _dragMoved = true;
                _lanScroll = Math.Max(0, _dragStartScroll - delta);
                RebuildCardBounds();
            }
            return true;
        }

        if (_draggingSaved)
        {
            int delta = y - _dragStartY;
            if (Math.Abs(delta) > 10)
            {
                _dragMoved = true;
                _savedScroll = Math.Max(0, _dragStartScroll - delta);
                RebuildCardBounds();
            }
            return true;
        }

        return false;
    }

    public bool ReleaseLeftClick(CoopGameMenu menu, int x, int y)
    {
        if (menu.isHostMenu)
            return false;

        bool wasLan = _draggingLan;
        bool wasSaved = _draggingSaved;
        bool moved = _dragMoved;
        _draggingLan = false;
        _draggingSaved = false;
        _dragMoved = false;

        if (moved || _press.IsPressed)
            return wasLan || wasSaved;

        if (wasLan)
        {
            for (int i = 0; i < _lanCards.Count; i++)
            {
                var (card, room) = _lanCards[i];
                if (card.Contains(x, y))
                {
                    if (!room.ProtocolCompatible)
                    {
                        CoopUiStyle.ShowToast(UiText.Pick("游戏版本不兼容", "遊戲版本不相容", "Incompatible game versions"), string.Format(UiText.Pick("房主协议 {0} ≠ 本机 {1}", "房主協議 {0} ≠ 本機 {1}", "Host protocol {0} ≠ local {1}"), room.ProtocolVersion, Multiplayer.protocolVersion), 3.4, isWarning: true);
                        Game1.playSound("cancel");
                        return true;
                    }

                    string remark = string.IsNullOrEmpty(room.HostName) ? room.FarmName : $"{room.FarmName} ({room.HostName})";
                    if (_press.Start($"lan:{i}", () => ConnectToAddress(menu, room.Address, remark, forceFavorite: null)))
                        Game1.playSound("smallSelect");
                    return true;
                }
            }
            return true;
        }

        if (wasSaved)
        {
            for (int i = 0; i < _savedCards.Count; i++)
            {
                var (card, starBtn, delBtn, entry) = _savedCards[i];
                if (delBtn.Contains(x, y))
                {
                    if (_press.Start($"del:{i}", () =>
                    {
                        _savedRooms.Remove(entry);
                        CoopRoomStore.SaveRooms(_getPluginDir(), _savedRooms, _monitor);
                        RebuildCardBounds();
                    }))
                    {
                        Game1.playSound("trashcan");
                    }
                    return true;
                }

                if (starBtn.Contains(x, y))
                {
                    if (_press.Start($"star:{i}", () =>
                    {
                        entry.IsFavorite = !entry.IsFavorite;
                        CoopRoomStore.SaveRooms(_getPluginDir(), _savedRooms, _monitor);
                        RebuildCardBounds();
                        CoopUiStyle.ShowToast(entry.IsFavorite ? UiText.Pick("已加入收藏", "已加入收藏", "Added to favorites") : UiText.Pick("已取消收藏", "已取消收藏", "Removed from favorites"), entry.Address, 1.8);
                    }))
                    {
                        Game1.playSound("coin");
                    }
                    return true;
                }

                if (card.Contains(x, y))
                {
                    if (_press.Start($"saved:{i}", () => ConnectToAddress(menu, entry.Address, entry.Remark, forceFavorite: null)))
                        Game1.playSound("smallSelect");
                    return true;
                }
            }
            return true;
        }

        return false;
    }

    public void Draw(CoopGameMenu menu, SpriteBatch b)
    {
        if (menu.isHostMenu)
        {
            DrawHostPortBadge(b);
            CoopUiStyle.DrawActiveToast(b);
            return;
        }

        UpdateLayout(menu);

        SpriteFont? titleFont = Game1.dialogueFont ?? Game1.smallFont;
        SpriteFont? bodyFont = Game1.smallFont ?? Game1.dialogueFont;
        if (titleFont is null || bodyFont is null)
            return;

        // Main outer wooden frame (flush with native CoopMenu tabs!)
        CoopUiStyle.DrawMobilePanel(b, _container);

        if (_remote is { } session)
            DrawRemoteCard(b, bodyFont, session);

        // Top action bar: crisp Stardew wide wooden buttons (matches Host tab visual language)
        CoopUiStyle.DrawNativeLabeledButton(b, titleFont, _inputBtn, UiText.Pick("输入 IP / 域名", "輸入 IP / 域名", "IP or domain"), "Enter Address", Color.White, Color.SaddleBrown, _press.PressedKey == "input", 0.84f);
        CoopUiStyle.DrawNativeLabeledButton(b, titleFont, _pasteJoinBtn, UiText.Pick("粘贴剪贴板直连", "貼上剪貼簿直連", "Paste and join"), "Paste & Join", new Color(218, 246, 208), CoopUiStyle.SuccessGreenInk, _press.PressedKey == "paste", 0.84f);
        string refreshText = _scanner.IsScanning ? UiText.Pick("扫描局域网中…", "掃描區域網路中…", "Scanning…") : UiText.Pick("刷新局域网", "重新整理區域網路", "Refresh LAN");
        CoopUiStyle.DrawNativeLabeledButton(b, titleFont, _refreshBtn, refreshText, "Refresh LAN", Color.White, Color.SaddleBrown, _press.PressedKey == "refresh", 0.84f);

        // Left column: Recessed soft parchment + large dialogueFont header + accent divider
        CoopUiStyle.DrawSoftRecessedPanel(b, _lanPanel);
        DrawColumnHeader(b, titleFont, _lanPanel, string.Format(UiText.Pick("附近局域网 ({0})", "附近區域網路 ({0})", "Nearby farms ({0})"), _lanRooms.Count), $"Nearby LAN ({_lanRooms.Count})");
        DrawLanRoomsList(b, titleFont, bodyFont);

        // Right column: Favorites & Recent direct-connect rooms
        CoopUiStyle.DrawSoftRecessedPanel(b, _savedPanel);
        DrawColumnHeader(b, titleFont, _savedPanel, string.Format(UiText.Pick("收藏 & 最近直连 ({0})", "收藏 & 最近直連 ({0})", "Favorites & recent ({0})"), _savedRooms.Count), $"Saved & Recent ({_savedRooms.Count})");
        DrawSavedRoomsList(b, titleFont, bodyFont);

        CoopUiStyle.DrawActiveToast(b);
    }

    private void DrawRemoteCard(SpriteBatch b, SpriteFont font, RemoteCoopSession session)
    {
        Rectangle inner = CoopUiStyle.DrawNativeCard(b, _remoteCard, new Color(219, 245, 230),
            _press.PressedKey == "remote", borderScale: 2.5f);
        string mode = session.Transport switch
        {
            "p2p" => UiText.Pick("P2P 直连", "P2P 直連", "P2P Direct"),
            "relay" => UiText.Pick("中继", "中繼", "Relayed"),
            _ => UiText.Pick("连接中", "連線中", "Connecting")
        };
        if (session.RttMs is int ms) mode += $" · {ms} ms";
        string room = UiText.Pick("异地房间", "遠端房間", "Remote room") + " " + session.RoomDisplayCode;
        string action = _farm == null
            ? UiText.Pick("等待房主开启农场", "等待房主開啟農場", "Waiting for farm")
            : UiText.Pick("点击加入", "點選加入", "Tap to join") + " " + _farm.FarmName;
        string local = CoopModConsistency.GetLocalModFingerprint();
        bool known = _farm is { IsReSdwHost: true, ModFingerprint.Length: 12 } && local.Length > 0;
        bool match = known && string.Equals(_farm!.ModFingerprint, local, StringComparison.OrdinalIgnoreCase);
        string badge = !known ? UiText.Pick("Mod 指纹未知", "Mod 指紋未知", "Mods unknown")
            : match ? UiText.Pick("Mod 指纹一致", "Mod 指紋一致", "Mods match")
            : UiText.Pick("Mod 指纹不一致", "Mod 指紋不一致", "Mods differ");
        int w = inner.Width / 3;
        var left = new Rectangle(inner.X, inner.Y, w, inner.Height);
        var middle = new Rectangle(inner.X + w, inner.Y, w, inner.Height);
        var right = new Rectangle(inner.Right - w, inner.Y, w, inner.Height);
        left.Height /= 2;
        CoopUiStyle.DrawCenteredText(b, font, CoopUiStyle.ResolveLabel(font, room, session.RoomDisplayCode), left, Color.SaddleBrown);
        left.Y += left.Height;
        CoopUiStyle.DrawCenteredText(b, font, CoopUiStyle.SanitizeForFont(font, mode, session.Transport ?? "..."), left, CoopUiStyle.MutedWoodInk);
        string label = CoopUiStyle.SanitizeForFont(font, action, session.RoomDisplayCode);
        CoopUiStyle.DrawCenteredText(b, font, CoopUiStyle.TruncateToFit(font, label, w - 8, 0.5f), middle, CoopUiStyle.SuccessGreenInk, 0.82f);
        CoopUiStyle.DrawPillBadge(b, font, right, badge, "Mods", Color.White,
            !known ? CoopUiStyle.MutedWoodInk : match ? CoopUiStyle.SuccessGreenInk : CoopUiStyle.WarnAmberInk);
    }

    private static void DrawColumnHeader(SpriteBatch b, SpriteFont titleFont, Rectangle panel, string label, string fallback)
    {
        Rectangle headerRect = new(panel.X + 18, panel.Y + 10, panel.Width - 36, 36);
        CoopUiStyle.DrawLeftText(b, titleFont, CoopUiStyle.ResolveLabel(titleFont, label, fallback), headerRect, Color.SaddleBrown, 0.82f);

        if (Game1.staminaRect is not null)
            b.Draw(Game1.staminaRect, new Rectangle(panel.X + 14, panel.Y + 48, panel.Width - 28, 2), new Color(138, 78, 36) * 0.35f);
    }

    private void DrawLanRoomsList(SpriteBatch b, SpriteFont titleFont, SpriteFont bodyFont)
    {
        CoopConfig cfg = _getConfig();
        if (!cfg.EnableLanDiscovery)
        {
            CoopUiStyle.DrawCenteredText(b, titleFont, CoopUiStyle.ResolveLabel(titleFont, UiText.Pick("局域网自动扫描已关闭", "區域網路自動掃描已關閉", "LAN discovery is off"), "LAN Discovery Disabled"), _lanListArea, CoopUiStyle.MutedWoodInk, 0.78f);
            return;
        }

        if (!string.IsNullOrEmpty(_scanner.StatusError) && _lanRooms.Count == 0)
        {
            CoopUiStyle.DrawCenteredText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, _scanner.StatusError, "LAN scan unavailable"), _lanListArea, CoopUiStyle.WarnAmberInk, 0.78f);
            return;
        }

        if (_lanRooms.Count == 0)
        {
            string emptyMsg = _scanner.IsScanning
                ? UiText.Pick("正在搜索同局域网的 ReSDW 与 PC 农场…", "正在搜尋同區域網路的 ReSDW 與 PC 農場…", "Looking for ReSDW and PC farms…")
                : UiText.Pick("暂未发现附近局域网房间\n可点上方「输入 IP / 域名」直连", "暫未發現附近區域網路房間\n可點上方「輸入 IP / 域名」直連", "No nearby farms found\nEnter an IP or domain to join");
            CoopUiStyle.DrawCenteredText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, emptyMsg, "No LAN farms found"), _lanListArea, CoopUiStyle.MutedWoodInk, 0.80f);
            return;
        }

        string localFp = CoopModConsistency.GetLocalModFingerprint();
        int localMods = CoopModConsistency.GetLocalModCount();

        for (int i = 0; i < _lanCards.Count; i++)
        {
            var (card, room) = _lanCards[i];
            if (card.Y < _lanListArea.Y - 4 || card.Bottom > _lanListArea.Bottom + 4)
                continue;

            bool pressed = _press.PressedKey == $"lan:{i}";
            Color cardTint = room.ProtocolCompatible ? Color.White : new Color(246, 220, 214);
            Rectangle inner = CoopUiStyle.DrawNativeCard(b, card, cardTint, pressed, borderScale: 3.5f);

            // Left native Stardew Farm icon
            int iconW = 52;
            int iconH = 48;
            Rectangle iconRect = new(inner.X + 4, inner.Y + (inner.Height - iconH) / 2, iconW, iconH);
            b.Draw(Game1.mouseCursors, iconRect, CoopUiStyle.VanillaFarmIconSource, room.ProtocolCompatible ? Color.White : Color.White * 0.75f);

            int textX = iconRect.Right + 14;
            int textTotalW = Math.Max(80, inner.Right - textX - 4);

            // Status pill badge (right-aligned top row)
            string badgeText;
            Color badgeBg;
            Color badgeInk;
            if (!room.ProtocolCompatible)
            {
                badgeText = UiText.Pick("版本不符", "版本不符", "Version mismatch");
                badgeBg = new Color(252, 200, 192);
                badgeInk = CoopUiStyle.DangerRedInk;
            }
            else if (room.IsReSdwHost)
            {
                bool fpMatch = string.Equals(room.ModFingerprint, localFp, StringComparison.OrdinalIgnoreCase);
                badgeText = fpMatch ? string.Format(UiText.Pick("Mod一致 · {0}ms", "Mod一致 · {0}ms", "Mods match · {0} ms"), room.PingMs) : string.Format(UiText.Pick("Mod有差异 · {0}ms", "Mod有差異 · {0}ms", "Mods differ · {0} ms"), room.PingMs);
                badgeBg = fpMatch ? new Color(206, 242, 198) : new Color(255, 226, 172);
                badgeInk = fpMatch ? CoopUiStyle.SuccessGreenInk : CoopUiStyle.WarnAmberInk;
            }
            else
            {
                badgeText = localMods == 0 ? string.Format(UiText.Pick("原版PC · {0}ms", "原版PC · {0}ms", "Vanilla PC · {0} ms"), room.PingMs) : string.Format(UiText.Pick("PC/原版 · {0}ms", "PC/原版 · {0}ms", "PC/Vanilla · {0} ms"), room.PingMs);
                badgeBg = new Color(238, 228, 208);
                badgeInk = CoopUiStyle.WarmWoodInk;
            }

            int pillW = Math.Clamp(textTotalW * 38 / 100, 148, 226);
            int pillH = 38;
            Rectangle pillRect = new(inner.Right - pillW - 4, inner.Y + 2, pillW, pillH);
            CoopUiStyle.DrawPillBadge(b, bodyFont, pillRect, badgeText, $"{room.PingMs}ms", badgeBg, badgeInk);

            // Top-left: Large Farm Name + Host Name
            string title = string.IsNullOrEmpty(room.HostName) ? room.FarmName : $"{room.FarmName} · {room.HostName}";
            Rectangle titleRect = new(textX, inner.Y + 2, Math.Max(60, pillRect.X - textX - 10), 40);
            CoopUiStyle.DrawLeftText(b, titleFont, CoopUiStyle.SanitizeForFont(titleFont, title, room.Address), titleRect, Color.SaddleBrown, 0.84f);

            // Bottom row: Address + Players + Season/Day + Mod Count
            string meta = room.IsReSdwHost
                ? string.Format(UiText.Pick("{0}  ·  {1}/{2}人  ·  {3}  ·  {4} Mod", "{0}  ·  {1}/{2}人  ·  {3}  ·  {4} Mod", "{0}  ·  {1}/{2} players  ·  {3}  ·  Mods: {4}"), room.Address, room.OnlinePlayers, room.MaxPlayers, room.SeasonDay, room.ModCount)
                : string.Format(UiText.Pick("{0}  ·  标准协议 {1}", "{0}  ·  標準協議 {1}", "{0}  ·  Protocol {1}"), room.Address, room.ProtocolVersion);
            Rectangle metaRect = new(textX, inner.Y + inner.Height / 2 + 6, textTotalW, inner.Height / 2 - 8);
            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.SanitizeForFont(bodyFont, meta, room.Address), metaRect, CoopUiStyle.MutedWoodInk, 0.76f);
        }
    }

    private void DrawSavedRoomsList(SpriteBatch b, SpriteFont titleFont, SpriteFont bodyFont)
    {
        if (_savedRooms.Count == 0)
        {
            CoopUiStyle.DrawCenteredText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, UiText.Pick("暂无历史或收藏房间\n点击左上角输入 IP/域名 或粘贴直连", "目前沒有歷史或收藏房間\n點選左上角輸入 IP/域名 或貼上直連", "No saved farms yet\nEnter or paste an address to join"), "No saved rooms yet"), _savedListArea, CoopUiStyle.MutedWoodInk, 0.78f);
            return;
        }

        for (int i = 0; i < _savedCards.Count; i++)
        {
            var (card, starBtn, delBtn, entry) = _savedCards[i];
            if (card.Y < _savedListArea.Y - 4 || card.Bottom > _savedListArea.Bottom + 4)
                continue;

            bool cardPressed = _press.PressedKey == $"saved:{i}";
            Color cardTint = entry.IsFavorite ? new Color(255, 246, 214) : Color.White;
            Rectangle inner = CoopUiStyle.DrawNativeCard(b, card, cardTint, cardPressed, borderScale: 3.5f);

            int textRight = starBtn.X - 10;
            int textW = Math.Max(60, textRight - (inner.X + 4));

            string primary = string.IsNullOrWhiteSpace(entry.Remark) ? entry.Address : entry.Remark;
            string secondary = string.IsNullOrWhiteSpace(entry.Remark)
                ? (entry.IsFavorite ? UiText.Pick("已收藏直连", "已收藏直連", "Favorite") : UiText.Pick("最近连接", "最近連線", "Recent"))
                : entry.Address;

            Rectangle pRect = new(inner.X + 4, inner.Y + 2, textW, inner.Height / 2);
            Rectangle sRect = new(inner.X + 4, inner.Y + inner.Height / 2 + 2, textW, inner.Height / 2 - 4);
            CoopUiStyle.DrawLeftText(b, titleFont, CoopUiStyle.SanitizeForFont(titleFont, primary, entry.Address), pRect, Color.SaddleBrown, 0.80f);
            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.SanitizeForFont(bodyFont, secondary, entry.Address), sRect, CoopUiStyle.MutedWoodInk, 0.74f);

            // Native Stardew pixel-art Gold/Dim Star button (zero missing-glyph fallback!)
            bool starPressed = _press.PressedKey == $"star:{i}";
            Rectangle starDraw = starBtn;
            if (starPressed)
                starDraw.Y += 3;
            Rectangle starIconRect = new(starDraw.X + 4, starDraw.Y + 4, starDraw.Width - 8, starDraw.Height - 8);
            Rectangle starSrc = entry.IsFavorite ? CoopUiStyle.VanillaGoldStarSource : CoopUiStyle.VanillaDimStarSource;
            Color starTint = entry.IsFavorite
                ? (starPressed ? CoopUiStyle.PressedTint : Color.White)
                : (starPressed ? CoopUiStyle.PressedTint : Color.White * 0.55f);
            b.Draw(Game1.mouseCursors, starIconRect, starSrc, starTint);

            // Native Stardew Red X delete button
            bool delPressed = _press.PressedKey == $"del:{i}";
            Rectangle delDraw = delBtn;
            if (delPressed)
                delDraw.Y += 3;
            Rectangle delIconRect = new(delDraw.X + 5, delDraw.Y + 5, delDraw.Width - 10, delDraw.Height - 10);
            b.Draw(Game1.mouseCursors, delIconRect, CoopUiStyle.VanillaRedCloseSource, delPressed ? CoopUiStyle.PressedTint : Color.White);
        }
    }

    private void DrawHostPortBadge(SpriteBatch b)
    {
        SpriteFont? font = Game1.smallFont ?? Game1.dialogueFont;
        if (font is null)
            return;

        CoopConfig cfg = _getConfig();
        int vw = Game1.uiViewport.Width;
        int vh = Game1.uiViewport.Height;
        string text = string.Format(UiText.Pick("开房端口: {0}", "開房連接埠: {0}", "Host port: {0}"), cfg.EffectiveHostPort);
        Rectangle pill = new(vw - Math.Max(20, Game1.xEdge) - 248, vh - 68, 232, 50);
        CoopUiStyle.DrawNativeLabeledButton(b, font, pill, text, $"Port: {cfg.EffectiveHostPort}", new Color(252, 242, 222), CoopUiStyle.WarmWoodInk, pressed: false, 0.80f);
    }

    private void OpenManualAddressInput(CoopGameMenu menu, string defaultText)
    {
        string title = CoopUiStyle.ResolveLabel(Game1.dialogueFont ?? Game1.smallFont, UiText.Pick("输入 IP:端口 或 域名（支持粘贴）", "輸入 IP:連接埠 或 域名（支援貼上）", "Enter or paste IP:port or domain"), "Enter IP:Port or Domain");
        TitleTextInputMenu input = new(title, raw =>
        {
            string normalized = CoopRoomStore.NormalizeAddress(raw);
            if (string.IsNullOrEmpty(normalized))
                normalized = "localhost";

            ConnectToAddress(menu, normalized, remark: null, forceFavorite: null);
        }, defaultText, "resdw_join_menu", filterInput: false);

        input.initializeUpperRightCloseButton();
        SetMenu(menu, input);
    }

    private void TryQuickJoinFromClipboard(CoopGameMenu menu)
    {
        string raw = NetworkAddressHelper.TryReadFromClipboard();
        string normalized = CoopRoomStore.NormalizeAddress(raw);
        if (string.IsNullOrEmpty(normalized) || normalized.Length > 120)
        {
            CoopUiStyle.ShowToast(UiText.Pick("剪贴板暂无有效地址", "剪貼簿目前沒有有效位址", "No valid address on clipboard"), UiText.Pick("已为你打开手动输入框", "已為你開啟手動輸入框", "Enter the address manually"), 2.4, isWarning: true);
            OpenManualAddressInput(menu, string.Empty);
            return;
        }

        CoopUiStyle.ShowToast(UiText.Pick("正在直连剪贴板地址", "正在直連剪貼簿位址", "Joining via clipboard"), normalized, 2.2);
        ConnectToAddress(menu, normalized, remark: null, forceFavorite: null);
    }

    private void ConnectToAddress(CoopGameMenu menu, string rawAddress, string? remark, bool? forceFavorite, bool remote = false)
    {
        string normalized = CoopRoomStore.NormalizeAddress(rawAddress);
        if (string.IsNullOrEmpty(normalized))
            return;

        if (!remote)
            CoopRoomStore.RecordConnection(_getPluginDir(), _savedRooms, normalized, remark, forceFavorite, _monitor);
        OnLeaveLobby();

        try
        {
            _monitor.Log($"[MobileCoopEnhancer] Connecting to server '{normalized}'...", LogLevel.Info);
            Multiplayer? mp = MobileCoopEnhancerPlugin.GetMultiplayer();
            if (mp is null)
                throw new InvalidOperationException("Game1.multiplayer is unavailable.");
            Client client = mp.InitClient(new LidgrenClient(normalized));
            SetMenu(menu, new FarmhandMenu(client));
        }
        catch (Exception ex)
        {
            _monitor.Log($"[MobileCoopEnhancer] Failed to initiate connection to '{normalized}': {ex.Message}", LogLevel.Error);
            CoopUiStyle.ShowToast(UiText.Pick("连接初始化失败", "無法建立連線", "Could not start connection"), ex.Message, 3.2, isWarning: true);
        }
    }

    private static void SetMenu(CoopGameMenu owner, IClickableMenu next)
    {
        if (SetMenuMethod is not null)
            SetMenuMethod.Invoke(owner, [next]);
        else
            TitleMenu.subMenu = next;
    }
}
