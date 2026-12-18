using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Native mobile Stardew thick wooden modal for both Hosts and Clients (opened from OptionsPage "房间联机信息").
/// - Host mode: displays active local IPv4 addresses (Wi-Fi LAN / Virtual LAN / Hotspot) with one-tap Copy buttons,
///   and connected farmhand list with live color-coded RTT ping and Mod consistency badges.
/// - Client mode: displays connected Host address with one-tap Copy button, live color-coded RTT ping to Host,
///   Mod consistency summary, and online players list.
/// </summary>
internal sealed class CoopHostInfoMenu : IClickableMenu
{
    private readonly bool _isHost;
    private readonly int _hostPort;
    private readonly ModMismatchPolicy _policy;
    private readonly List<LocalEndpointInfo> _endpoints;
    private readonly string _clientRemoteAddress;
    private readonly CoopPressFeedback _press = new();

    private Rectangle _panel;
    private Rectangle _closeBounds;
    private readonly List<(Rectangle Row, Rectangle CopyBtn, LocalEndpointInfo Endpoint)> _endpointRows = [];
    private Rectangle _clientAddrRow;
    private Rectangle _clientCopyBtn;
    private Rectangle _clientPingCard;
    private Rectangle _peersBox;
    private int _lastW;
    private int _lastH;

    public CoopHostInfoMenu(bool isHost, int hostPort, ModMismatchPolicy policy)
        : base(0, 0, 0, 0, showUpperRightCloseButton: false)
    {
        _isHost = isHost;
        _hostPort = hostPort;
        _policy = policy;
        _endpoints = isHost ? NetworkAddressHelper.GetActiveLocalEndpoints(hostPort) : [];
        _clientRemoteAddress = isHost ? string.Empty : MobileCoopEnhancerPlugin.GetClientRemoteAddress();
        Reflow();
    }

    private void Reflow()
    {
        int vw = Game1.uiViewport.Width;
        int vh = Game1.uiViewport.Height;
        _lastW = vw;
        _lastH = vh;

        int pw = Math.Clamp((int)(vw * 0.68f), 580, 920);
        int ph = Math.Clamp((int)(vh * 0.78f), 430, 660);
        _panel = new Rectangle((vw - pw) / 2, (vh - ph) / 2, pw, ph);
        xPositionOnScreen = _panel.X;
        yPositionOnScreen = _panel.Y;
        width = _panel.Width;
        height = _panel.Height;

        int closeSize = Math.Clamp(Math.Min(vw, vh) / 14, 44, 62);
        _closeBounds = new Rectangle(
            Math.Clamp(_panel.Right - closeSize / 2 - 6, 0, vw - closeSize),
            Math.Clamp(_panel.Y - closeSize / 3 + 4, 0, vh - closeSize),
            closeSize,
            closeSize
        );

        _endpointRows.Clear();
        int padX = 32;
        int curY = _panel.Y + 92;
        int rowW = _panel.Width - padX * 2;
        int rowH = 58;

        if (_isHost)
        {
            int shownEndpoints = Math.Min(3, _endpoints.Count);
            for (int i = 0; i < shownEndpoints; i++)
            {
                Rectangle row = new(_panel.X + padX, curY, rowW, rowH);
                Rectangle copyBtn = new(row.Right - 116, row.Y + 7, 106, row.Height - 14);
                _endpointRows.Add((row, copyBtn, _endpoints[i]));
                curY += rowH + 8;
            }
            if (shownEndpoints == 0)
                curY += 56;
        }
        else
        {
            // Client mode: top live RTT ping card + remote host address row
            _clientPingCard = new Rectangle(_panel.X + padX, curY, rowW, 66);
            curY += _clientPingCard.Height + 10;

            _clientAddrRow = new Rectangle(_panel.X + padX, curY, rowW, rowH);
            _clientCopyBtn = new Rectangle(_clientAddrRow.Right - 116, _clientAddrRow.Y + 7, 106, _clientAddrRow.Height - 14);
            curY += rowH + 8;
        }

        int peersTop = curY + 14;
        int peersH = Math.Max(120, _panel.Bottom - peersTop - 26);
        _peersBox = new Rectangle(_panel.X + padX, peersTop, rowW, peersH);
    }

    public override void update(GameTime time)
    {
        if (_lastW != Game1.uiViewport.Width || _lastH != Game1.uiViewport.Height)
            Reflow();
        _press.Advance(time.ElapsedGameTime.TotalSeconds);
        base.update(time);
    }

    public override void receiveLeftClick(int x, int y, bool playSound = true)
    {
        if (_press.IsPressed)
            return;

        if (_closeBounds.Contains(x, y) || !_panel.Contains(x, y))
        {
            if (_press.Start("close", () => exitThisMenu(playSound: false)))
                Game1.playSound("bigDeSelect");
            return;
        }

        if (_isHost)
        {
            for (int i = 0; i < _endpointRows.Count; i++)
            {
                var entry = _endpointRows[i];
                if (entry.CopyBtn.Contains(x, y))
                {
                    string copyAddr = entry.Endpoint.DisplayAddress;
                    if (_press.Start($"copy:{i}", () =>
                    {
                        bool ok = NetworkAddressHelper.TryCopyToClipboard(copyAddr);
                        CoopUiStyle.ShowToast(ok ? UiText.Pick("已复制房间地址", "已複製房間位址", "Farm address copied") : UiText.Pick("复制失败", "複製失敗", "Copy failed"), copyAddr, 2.6, isWarning: !ok);
                    }))
                    {
                        Game1.playSound("coin");
                    }
                    return;
                }
            }
        }
        else if (!string.IsNullOrEmpty(_clientRemoteAddress) && _clientCopyBtn.Contains(x, y))
        {
            string copyAddr = _clientRemoteAddress;
            if (_press.Start("copy:client", () =>
            {
                bool ok = NetworkAddressHelper.TryCopyToClipboard(copyAddr);
                CoopUiStyle.ShowToast(ok ? UiText.Pick("已复制房主地址", "已複製房主位址", "Host address copied") : UiText.Pick("复制失败", "複製失敗", "Copy failed"), copyAddr, 2.6, isWarning: !ok);
            }))
            {
                Game1.playSound("coin");
            }
        }
    }

    private static (string Label, string Fallback, Color Ink, Color PillBg) FormatPingBadge(int rttMs)
    {
        if (rttMs <= 0)
            return (UiText.Pick("测速中…", "測速中…", "Testing…"), "Measuring...", CoopUiStyle.MutedWoodInk, new Color(238, 228, 208));
        if (rttMs < 80)
            return (string.Format(UiText.Pick("{0}ms · 流畅", "{0}ms · 流暢", "{0} ms · Good"), rttMs), $"{rttMs}ms Good", CoopUiStyle.SuccessGreenInk, new Color(206, 242, 198));
        if (rttMs <= 150)
            return (string.Format(UiText.Pick("{0}ms · 一般", "{0}ms · 一般", "{0} ms · Fair"), rttMs), $"{rttMs}ms Fair", CoopUiStyle.WarnAmberInk, new Color(255, 232, 184));
        return (string.Format(UiText.Pick("{0}ms · 偏高", "{0}ms · 偏高", "{0} ms · High"), rttMs), $"{rttMs}ms High", CoopUiStyle.DangerRedInk, new Color(248, 206, 200));
    }

    private static (string Text, Color Ink) FormatInlinePing(int rttMs)
    {
        if (rttMs <= 0)
            return (UiText.Pick("测速中", "測速中", "Testing"), CoopUiStyle.MutedWoodInk);
        if (rttMs < 80)
            return ($"Ping {rttMs}ms", CoopUiStyle.SuccessGreenInk);
        if (rttMs <= 150)
            return ($"Ping {rttMs}ms", CoopUiStyle.WarnAmberInk);
        return ($"Ping {rttMs}ms", CoopUiStyle.DangerRedInk);
    }

    public override void draw(SpriteBatch b)
    {
        int vw = Game1.uiViewport.Width;
        int vh = Game1.uiViewport.Height;
        if (Game1.staminaRect is not null)
            b.Draw(Game1.staminaRect, new Rectangle(0, 0, vw, vh), Color.Black * 0.56f);

        CoopUiStyle.DrawMobilePanel(b, _panel);

        SpriteFont? titleFont = Game1.dialogueFont ?? Game1.smallFont;
        SpriteFont? bodyFont = Game1.smallFont ?? Game1.dialogueFont;
        if (titleFont is null || bodyFont is null)
            return;

        string policyLabel = _policy switch
        {
            ModMismatchPolicy.Strict => UiText.Pick("严格校验", "嚴格檢查", "Strict"),
            ModMismatchPolicy.Ignore => UiText.Pick("关闭校验", "關閉檢查", "Off"),
            _ => UiText.Pick("差异提醒", "差異提醒", "Warn")
        };

        int clientPingMs = _isHost ? 0 : MobileCoopEnhancerPlugin.GetClientPingToHostMs();

        if (_isHost)
        {
            string headerText = string.Format(UiText.Pick("房间联机信息 · 端口 {0}", "房間連線資訊 · 連接埠 {0}", "Co-op info · Port {0}"), _hostPort);
            CoopUiStyle.DrawLeftText(b, titleFont, CoopUiStyle.ResolveLabel(titleFont, headerText, $"Host Info :{_hostPort}"), new Rectangle(_panel.X + 34, _panel.Y + 24, _panel.Width - 220, 40), Color.SaddleBrown, 0.88f);
            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, string.Format(UiText.Pick("房主 (本机) · Mod策略: {0} · 本机 {1} Mod", "房主 (本機) · Mod策略: {0} · 本機 {1} Mod", "Host (you) · Mod check: {0} · Local mods: {1}"), policyLabel, CoopModConsistency.GetLocalModCount()), $"Host · Mods: {CoopModConsistency.GetLocalModCount()}"), new Rectangle(_panel.X + 34, _panel.Y + 62, _panel.Width - 68, 24), CoopUiStyle.MutedWoodInk, 0.68f);

            if (_endpointRows.Count == 0)
            {
                CoopUiStyle.DrawCenteredText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, UiText.Pick("未检测到活跃的局域网 IPv4 地址，请检查 Wi-Fi 或热点连接", "未偵測到活躍的區域網路 IPv4 位址，請檢查 Wi-Fi 或熱點連線", "No active IPv4 address. Check Wi-Fi or hotspot."), "No active IPv4 address found"), new Rectangle(_panel.X + 32, _panel.Y + 96, _panel.Width - 64, 48), CoopUiStyle.WarnAmberInk, 0.72f);
            }
            else
            {
                for (int i = 0; i < _endpointRows.Count; i++)
                {
                    var (row, copyBtn, ep) = _endpointRows[i];
                    CoopUiStyle.DrawNativeCard(b, row, new Color(254, 248, 236), pressed: false, borderScale: 3f, drawShadow: false);
                    string tag = CoopUiStyle.ResolveLabel(bodyFont, $"[{ep.CategoryLabel}]", "[LAN]");
                    CoopUiStyle.DrawLeftText(b, bodyFont, $"{tag}  {ep.DisplayAddress}", new Rectangle(row.X + 22, row.Y + 10, copyBtn.X - row.X - 32, row.Height - 20), Color.SaddleBrown, 0.84f);
                    CoopUiStyle.DrawNativeLabeledButton(b, bodyFont, copyBtn, UiText.Pick("复制", "複製", "Copy"), "Copy", new Color(214, 245, 206), CoopUiStyle.SuccessGreenInk, _press.PressedKey == $"copy:{i}", 0.82f);
                }
            }
        }
        else
        {
            string hostName = CoopUiStyle.SanitizeForFont(bodyFont, Game1.MasterPlayer?.Name ?? Game1.client?.serverName ?? UiText.Pick("房主", "房主", "Host"), "Host");
            CoopUiStyle.DrawLeftText(b, titleFont, CoopUiStyle.ResolveLabel(titleFont, UiText.Pick("房间联机信息 · 客机连接", "房間連線資訊 · 用戶端連線", "Co-op info · Guest"), "Co-op Info (Client)"), new Rectangle(_panel.X + 34, _panel.Y + 24, _panel.Width - 220, 40), Color.SaddleBrown, 0.88f);
            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, string.Format(UiText.Pick("房主: {0} · Mod策略: {1} · 本机 {2} Mod", "房主: {0} · Mod策略: {1} · 本機 {2} Mod", "Host: {0} · Mod check: {1} · Local mods: {2}"), hostName, policyLabel, CoopModConsistency.GetLocalModCount()), $"Host: {hostName} · Mods: {CoopModConsistency.GetLocalModCount()}"), new Rectangle(_panel.X + 34, _panel.Y + 62, _panel.Width - 68, 24), CoopUiStyle.MutedWoodInk, 0.68f);

            // Live RTT Ping card
            CoopUiStyle.DrawNativeCard(b, _clientPingCard, new Color(254, 248, 236), pressed: false, borderScale: 3f, drawShadow: false);
            var (pingLabel, pingFallback, pingInk, pingBg) = FormatPingBadge(clientPingMs);
            int pillW = Math.Clamp(_clientPingCard.Width / 3, 180, 260);
            Rectangle pingPill = new(_clientPingCard.Right - pillW - 16, _clientPingCard.Y + 13, pillW, _clientPingCard.Height - 26);

            string modLine = UiText.Pick("往返延迟 (RTT) 每 5 秒自动刷新", "往返延遲 (RTT) 每 5 秒自動重新整理", "Ping updates every 5 seconds");
            Color modLineInk = CoopUiStyle.MutedWoodInk;
            long hostId = Game1.MasterPlayer?.UniqueMultiplayerID ?? 0;
            if (hostId != 0 && CoopModConsistency.TryGetPeerReport(hostId, out ModDiffReport? hostRep) && hostRep is not null)
            {
                modLine = string.Format(UiText.Pick("{0} · 往返延迟每 5 秒刷新", "{0} · 往返延遲每 5 秒重新整理", "{0} · Ping updates every 5 seconds"), hostRep.ShortSummary());
                modLineInk = hostRep.HasActionableDiff ? CoopUiStyle.WarnAmberInk : CoopUiStyle.SuccessGreenInk;
            }

            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, UiText.Pick("当前到房主实时延迟", "目前到房主即時延遲", "Ping to host"), "Live Ping to Host"), new Rectangle(_clientPingCard.X + 22, _clientPingCard.Y + 10, pingPill.X - _clientPingCard.X - 30, 26), Color.SaddleBrown, 0.82f);
            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, modLine, "RTT refreshes every 5s"), new Rectangle(_clientPingCard.X + 22, _clientPingCard.Y + 36, pingPill.X - _clientPingCard.X - 30, 22), modLineInk, 0.64f);
            CoopUiStyle.DrawPillBadge(b, bodyFont, pingPill, pingLabel, pingFallback, pingBg, pingInk);

            // Remote Host address row
            CoopUiStyle.DrawNativeCard(b, _clientAddrRow, new Color(254, 248, 236), pressed: false, borderScale: 3f, drawShadow: false);
            string addrDisplay = string.IsNullOrEmpty(_clientRemoteAddress) ? UiText.Pick("已连接房主", "已連線房主", "Connected to host") : _clientRemoteAddress;
            string addrTag = CoopUiStyle.ResolveLabel(bodyFont, UiText.Pick("[房主地址]", "[房主位址]", "[Host address]"), "[Host]");
            int addrMaxW = string.IsNullOrEmpty(_clientRemoteAddress) ? (_clientAddrRow.Width - 44) : (_clientCopyBtn.X - _clientAddrRow.X - 32);
            CoopUiStyle.DrawLeftText(b, bodyFont, $"{addrTag}  {addrDisplay}", new Rectangle(_clientAddrRow.X + 22, _clientAddrRow.Y + 10, addrMaxW, _clientAddrRow.Height - 20), Color.SaddleBrown, 0.82f);
            if (!string.IsNullOrEmpty(_clientRemoteAddress))
                CoopUiStyle.DrawNativeLabeledButton(b, bodyFont, _clientCopyBtn, UiText.Pick("复制", "複製", "Copy"), "Copy", new Color(214, 245, 206), CoopUiStyle.SuccessGreenInk, _press.PressedKey == "copy:client", 0.82f);
        }

        // Connected players panel
        CoopUiStyle.DrawSoftRecessedPanel(b, _peersBox);
        var onlineFarmers = Game1.getOnlineFarmers()?.ToList() ?? [];
        int maxPlayers = Math.Max(onlineFarmers.Count, MobileCoopEnhancerPlugin.GetMultiplayer()?.playerLimit ?? 4);
        CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, string.Format(UiText.Pick("当前在线玩家 ({0}/{1})", "目前在線玩家 ({0}/{1})", "Players ({0}/{1})"), onlineFarmers.Count, maxPlayers), $"Players ({onlineFarmers.Count}/{maxPlayers})"), new Rectangle(_peersBox.X + 20, _peersBox.Y + 12, _peersBox.Width - 40, 28), Color.SaddleBrown, 0.78f);

        int py = _peersBox.Y + 46;
        int rowHeight = 36;
        int shown = 0;
        long localPlayerId = Game1.player?.UniqueMultiplayerID ?? 0;
        long masterPlayerId = Game1.MasterPlayer?.UniqueMultiplayerID ?? 0;

        for (int i = 0; i < onlineFarmers.Count && py + rowHeight <= _peersBox.Bottom - 10; i++)
        {
            Farmer f = onlineFarmers[i];
            bool isMaster = f.UniqueMultiplayerID == masterPlayerId;
            bool isSelf = f.UniqueMultiplayerID == localPlayerId;
            string name = CoopUiStyle.SanitizeForFont(bodyFont, string.IsNullOrWhiteSpace(f.Name) ? string.Format(UiText.Pick("玩家{0}", "玩家{0}", "Player {0}"), i + 1) : f.Name, $"Player {i + 1}");

            string status;
            Color statusColor;
            if (_isHost)
            {
                if (isMaster)
                {
                    status = UiText.Pick("房主 (本机)", "房主 (本機)", "Host (you)");
                    statusColor = CoopUiStyle.SuccessGreenInk;
                }
                else
                {
                    int pingMs = MobileCoopEnhancerPlugin.GetHostPingToClientMs(f.UniqueMultiplayerID);
                    var (pingText, pingColor) = FormatInlinePing(pingMs);

                    if (CoopModConsistency.TryGetPeerReport(f.UniqueMultiplayerID, out ModDiffReport? rep) && rep is not null)
                    {
                        status = $"{pingText} · {rep.ShortSummary()}";
                        statusColor = rep.HasActionableDiff ? CoopUiStyle.WarnAmberInk : pingColor;
                    }
                    else
                    {
                        status = pingText;
                        statusColor = pingColor;
                    }
                }
            }
            else
            {
                if (isMaster)
                {
                    var (pingText, pingColor) = FormatInlinePing(clientPingMs);
                    status = string.Format(UiText.Pick("房主 · {0}", "房主 · {0}", "Host · {0}"), pingText);
                    statusColor = pingColor;
                }
                else if (isSelf)
                {
                    status = UiText.Pick("本机 (客机)", "本機 (用戶端)", "Guest (you)");
                    statusColor = CoopUiStyle.SuccessGreenInk;
                }
                else
                {
                    status = UiText.Pick("在线农夫", "在線農夫", "Online");
                    statusColor = CoopUiStyle.MutedWoodInk;
                }
            }

            CoopUiStyle.DrawLeftText(b, bodyFont, $"• {name}", new Rectangle(_peersBox.X + 24, py, (_peersBox.Width - 56) / 2, rowHeight), Color.SaddleBrown, 0.74f);
            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, status, "Online"), new Rectangle(_peersBox.X + 24 + (_peersBox.Width - 56) / 2, py, (_peersBox.Width - 56) / 2, rowHeight), statusColor, 0.70f);
            py += rowHeight;
            shown++;
        }

        if (shown == 0)
            CoopUiStyle.DrawCenteredText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, UiText.Pick("等待好友加入房间…", "等待好友加入房間…", "Waiting for friends…"), "Waiting for players..."), new Rectangle(_peersBox.X + 20, _peersBox.Y + 54, _peersBox.Width - 40, 40), CoopUiStyle.MutedWoodInk, 0.74f);

        CoopUiStyle.DrawCloseButton(b, _closeBounds, _press.PressedKey == "close");
        CoopUiStyle.DrawActiveToast(b);
    }
}

/// <summary>
/// Stardew wooden modal shown to a joining Client when Host vs Client required/content mods differ.
/// Lists missing mods and version mismatches clearly (with pagination) and lets the player choose
/// "继续游玩" or "退出房间".
/// </summary>
internal sealed class ModMismatchMenu : IClickableMenu
{
    private readonly ModDiffReport _report;
    private readonly List<ModDiffItem> _allItems;
    private readonly Action _onContinue;
    private readonly Action _onLeave;
    private readonly CoopPressFeedback _press = new();

    private const int ItemsPerPage = 5;
    private int _page;

    private Rectangle _panel;
    private Rectangle _listBox;
    private Rectangle _prevBtn;
    private Rectangle _nextBtn;
    private Rectangle _leaveBtn;
    private Rectangle _continueBtn;
    private int _lastW;
    private int _lastH;

    public ModMismatchMenu(ModDiffReport report, Action onContinue, Action onLeave)
        : base(0, 0, 0, 0, showUpperRightCloseButton: false)
    {
        _report = report;
        _onContinue = onContinue;
        _onLeave = onLeave;
        _allItems = [.. report.MissingRequiredOnClient, .. report.VersionMismatches];
        Reflow();
    }

    private int TotalPages => Math.Max(1, (_allItems.Count + ItemsPerPage - 1) / ItemsPerPage);

    private void Reflow()
    {
        int vw = Game1.uiViewport.Width;
        int vh = Game1.uiViewport.Height;
        _lastW = vw;
        _lastH = vh;

        int pw = Math.Clamp((int)(vw * 0.64f), 560, 860);
        int ph = Math.Clamp((int)(vh * 0.78f), 430, 620);
        _panel = new Rectangle((vw - pw) / 2, (vh - ph) / 2, pw, ph);
        xPositionOnScreen = _panel.X;
        yPositionOnScreen = _panel.Y;
        width = _panel.Width;
        height = _panel.Height;

        int padX = 32;
        int listTop = _panel.Y + 114;
        int bottomAreaH = 104;
        _listBox = new Rectangle(_panel.X + padX, listTop, _panel.Width - padX * 2, Math.Max(140, _panel.Bottom - listTop - bottomAreaH));

        int btnY = _panel.Bottom - 84;
        int btnH = 60;
        int btnW = Math.Clamp((_panel.Width - padX * 2 - 28) / 2, 180, 280);
        int totalBtnW = btnW * 2 + 28;
        int startX = _panel.X + (_panel.Width - totalBtnW) / 2;
        _leaveBtn = new Rectangle(startX, btnY, btnW, btnH);
        _continueBtn = new Rectangle(startX + btnW + 28, btnY, btnW, btnH);

        _prevBtn = new Rectangle(_listBox.Right - 186, _listBox.Bottom - 44, 84, 36);
        _nextBtn = new Rectangle(_listBox.Right - 94, _listBox.Bottom - 44, 84, 36);
    }

    public override void update(GameTime time)
    {
        if (_lastW != Game1.uiViewport.Width || _lastH != Game1.uiViewport.Height)
            Reflow();
        _press.Advance(time.ElapsedGameTime.TotalSeconds);
        base.update(time);
    }

    public override void receiveLeftClick(int x, int y, bool playSound = true)
    {
        if (_press.IsPressed)
            return;

        if (TotalPages > 1 && _prevBtn.Contains(x, y) && _page > 0)
        {
            if (_press.Start("prev", () => _page = Math.Max(0, _page - 1)))
                Game1.playSound("shwip");
            return;
        }
        if (TotalPages > 1 && _nextBtn.Contains(x, y) && _page < TotalPages - 1)
        {
            if (_press.Start("next", () => _page = Math.Min(TotalPages - 1, _page + 1)))
                Game1.playSound("shwip");
            return;
        }

        if (_leaveBtn.Contains(x, y))
        {
            if (_press.Start("leave", () =>
            {
                exitThisMenu(playSound: false);
                _onLeave();
            }))
            {
                Game1.playSound("bigDeSelect");
            }
            return;
        }

        if (_continueBtn.Contains(x, y))
        {
            if (_press.Start("continue", () =>
            {
                exitThisMenu(playSound: false);
                _onContinue();
            }))
            {
                Game1.playSound("smallSelect");
            }
        }
    }

    public override void draw(SpriteBatch b)
    {
        int vw = Game1.uiViewport.Width;
        int vh = Game1.uiViewport.Height;
        if (Game1.staminaRect is not null)
            b.Draw(Game1.staminaRect, new Rectangle(0, 0, vw, vh), Color.Black * 0.60f);

        CoopUiStyle.DrawMobilePanel(b, _panel);

        SpriteFont? titleFont = Game1.dialogueFont ?? Game1.smallFont;
        SpriteFont? bodyFont = Game1.smallFont ?? Game1.dialogueFont;
        if (titleFont is null || bodyFont is null)
            return;

        CoopUiStyle.DrawCenteredText(b, titleFont, CoopUiStyle.ResolveLabel(titleFont, UiText.Pick("检测到主客机 Mod 存在差异", "偵測到主用戶端 Mod 存在差異", "Host and guest mods differ"), "Mod Mismatch Detected"), new Rectangle(_panel.X + 28, _panel.Y + 22, _panel.Width - 56, 40), CoopUiStyle.DangerRedInk, 0.90f);

        string summary = string.Format(UiText.Pick("缺失必要 Mod: {0} 个 · 版本不同: {1} 个（已自动忽略纯视觉/辅助类 Mod）", "缺失必要 Mod: {0} 個 · 版本不同: {1} 個（已自動忽略純視覺/輔助類 Mod）", "Missing: {0} · Version mismatches: {1} (cosmetic and utility mods ignored)"), _report.MissingRequiredOnClient.Count, _report.VersionMismatches.Count);
        CoopUiStyle.DrawCenteredText(b, bodyFont, CoopUiStyle.ResolveLabel(bodyFont, summary, $"Missing: {_report.MissingRequiredOnClient.Count}  Version diff: {_report.VersionMismatches.Count}"), new Rectangle(_panel.X + 28, _panel.Y + 68, _panel.Width - 56, 32), CoopUiStyle.WarmWoodInk, 0.68f);

        CoopUiStyle.DrawSoftRecessedPanel(b, _listBox);

        int start = _page * ItemsPerPage;
        int end = Math.Min(_allItems.Count, start + ItemsPerPage);
        int rowH = Math.Max(34, (_listBox.Height - (TotalPages > 1 ? 62 : 24)) / ItemsPerPage);
        int ry = _listBox.Y + 14;

        for (int i = start; i < end; i++)
        {
            ModDiffItem item = _allItems[i];
            string badge = item.IsMissingOnClient ? UiText.Pick("[缺失]", "[缺失]", "[Missing]") : UiText.Pick("[版本]", "[版本]", "[Version]");
            string detail = item.IsMissingOnClient
                ? string.Format(UiText.Pick("{0} {1} (房主 v{2})", "{0} {1} (房主 v{2})", "{0} {1} (host v{2})"), badge, item.Name, item.HostVersion)
                : string.Format(UiText.Pick("{0} {1} (房主 v{2} / 本机 v{3})", "{0} {1} (房主 v{2} / 本機 v{3})", "{0} {1} (host v{2} / local v{3})"), badge, item.Name, item.HostVersion, item.ClientVersion);
            Color ink = item.IsMissingOnClient ? CoopUiStyle.DangerRedInk : CoopUiStyle.WarnAmberInk;
            CoopUiStyle.DrawLeftText(b, bodyFont, CoopUiStyle.SanitizeForFont(bodyFont, detail, item.Id), new Rectangle(_listBox.X + 20, ry, _listBox.Width - 40, rowH), ink, 0.76f);
            ry += rowH;
        }

        if (TotalPages > 1)
        {
            CoopUiStyle.DrawLeftText(b, bodyFont, $"{_page + 1} / {TotalPages}", new Rectangle(_listBox.X + 22, _listBox.Bottom - 40, 100, 30), CoopUiStyle.MutedWoodInk, 0.72f);
            CoopUiStyle.DrawNativeLabeledButton(b, bodyFont, _prevBtn, UiText.Pick("上一页", "上一頁", "Previous"), "Prev", _page > 0 ? Color.White : Color.Gray * 0.6f, Color.SaddleBrown, _press.PressedKey == "prev", 0.72f);
            CoopUiStyle.DrawNativeLabeledButton(b, bodyFont, _nextBtn, UiText.Pick("下一页", "下一頁", "Next"), "Next", _page < TotalPages - 1 ? Color.White : Color.Gray * 0.6f, Color.SaddleBrown, _press.PressedKey == "next", 0.72f);
        }

        CoopUiStyle.DrawNativeLabeledButton(b, titleFont, _leaveBtn, UiText.Pick("退出房间", "離開房間", "Leave"), "Leave", new Color(248, 192, 182), CoopUiStyle.DangerRedInk, _press.PressedKey == "leave", 0.84f);
        CoopUiStyle.DrawNativeLabeledButton(b, titleFont, _continueBtn, UiText.Pick("继续游玩", "繼續遊玩", "Continue"), "Continue", Color.White, Color.SaddleBrown, _press.PressedKey == "continue", 0.84f);
    }
}
