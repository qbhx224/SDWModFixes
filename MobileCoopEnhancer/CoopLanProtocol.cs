using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lidgren.Network;
using StardewModdingAPI;
using StardewValley;

namespace SDWModFixes;

internal sealed class DiscoveredLanRoom
{
    public string Address { get; init; } = string.Empty;
    public string FarmName { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public int OnlinePlayers { get; set; }
    public int MaxPlayers { get; set; }
    public string SeasonDay { get; set; } = string.Empty;
    public int ModCount { get; set; }
    public string ModFingerprint { get; set; } = string.Empty;
    public string ProtocolVersion { get; set; } = string.Empty;
    public bool ProtocolCompatible { get; set; }
    public bool IsReSdwHost { get; set; }
    public int PingMs { get; set; }
    public long LastSeenTicks { get; set; }
}

internal enum EndpointKind { Wifi, Virtual, Hotspot, Lan, Other }

internal sealed record LocalEndpointInfo(string Ip, int Port, EndpointKind Kind)
{
    public string CategoryLabel => Kind switch
    {
        EndpointKind.Wifi => UiText.Pick("Wi-Fi 局域网", "Wi-Fi 區域網路", "Wi-Fi LAN"),
        EndpointKind.Virtual => UiText.Pick("虚拟局域网", "虛擬區域網路", "Virtual LAN"),
        EndpointKind.Hotspot => UiText.Pick("手机热点", "手機熱點", "Hotspot"),
        EndpointKind.Lan => UiText.Pick("局域网 / 组网", "區域網路 / 虛擬網路", "LAN / VPN"),
        _ => UiText.Pick("本机网络", "本機網路", "Local network")
    };

    public string DisplayAddress => Port == 24642 ? Ip : $"{Ip}:{Port}";
}

/// <summary>
/// Self-developed <c>ReSDW.Coop.1</c> LAN discovery codec (100% backwards-compatible with vanilla PC/Android
/// Stardew <c>LidgrenServer.sendVersionInfo</c>), background Lidgren UDP scanner, Android IPv4 enumerator,
/// and Android native clipboard bridge.
/// </summary>
internal static class CoopLanProtocol
{
    public const string Marker = "ReSDW.Coop.1";
    public const int DefaultPort = 24642;

    public static void WriteRichDiscoveryMetadata(NetOutgoingMessage msg)
    {
        try
        {
            string farmName = CleanText(Game1.MasterPlayer?.farmName?.Value, 40);
            if (string.IsNullOrEmpty(farmName))
                farmName = "星露农场";

            string hostName = CleanText(Game1.MasterPlayer?.Name, 32);
            int onlinePlayers = Math.Max(1, Game1.getOnlineFarmers()?.Count ?? 1);
            int maxPlayers = Math.Max(onlinePlayers, MobileCoopEnhancerPlugin.GetMultiplayer()?.playerLimit ?? 4);
            string seasonDay = FormatCurrentSeasonDay();
            int modCount = CoopModConsistency.GetLocalModCount();
            string fingerprint = CoopModConsistency.GetLocalModFingerprint();

            msg.Write(Marker);
            msg.Write(farmName);
            msg.Write(hostName);
            msg.Write(onlinePlayers);
            msg.Write(maxPlayers);
            msg.Write(seasonDay);
            msg.Write(modCount);
            msg.Write(fingerprint);
        }
        catch
        {
            // Never disrupt vanilla discovery response
        }
    }

    public static bool TryDecodeDiscoveryResponse(NetIncomingMessage msg, int rttMs, out DiscoveredLanRoom? room)
    {
        room = null;
        if (msg.SenderEndPoint is null)
            return false;

        try
        {
            string protocol = msg.ReadString();
            string appTag = msg.ReadString();
            if (string.IsNullOrWhiteSpace(protocol))
                return false;

            string ip = msg.SenderEndPoint.Address.ToString();
            int port = msg.SenderEndPoint.Port;
            string addr = port == DefaultPort ? ip : $"{ip}:{port}";

            bool isReSdw = false;
            string farmName = string.Equals(appTag, "StardewValley", StringComparison.OrdinalIgnoreCase)
                ? UiText.Pick("局域网农场 (PC/原版)", "區域網路農場 (PC/原版)", "LAN Farm (PC/Vanilla)")
                : CleanText(appTag, 40);
            string hostName = string.Empty;
            int online = 0;
            int max = 0;
            string seasonDay = string.Empty;
            int modCount = -1;
            string modFp = string.Empty;

            // Only decode our own ReSDW.Coop.1 rich metadata; ignore any third-party proprietary trailers
            if (msg.PositionInBytes < msg.LengthBytes)
            {
                try
                {
                    string marker = msg.ReadString();
                    if (string.Equals(marker, Marker, StringComparison.Ordinal))
                    {
                        isReSdw = true;
                        string decodedFarm = CleanText(msg.ReadString(), 40);
                        farmName = string.IsNullOrEmpty(decodedFarm) ? UiText.Pick("星露农场", "星露農場", "Stardew Farm") : decodedFarm;
                        hostName = CleanText(msg.ReadString(), 32);
                        online = Math.Clamp(msg.ReadInt32(), 1, 64);
                        max = Math.Clamp(msg.ReadInt32(), online, 64);
                        seasonDay = CleanText(msg.ReadString(), 32);
                        modCount = Math.Max(0, msg.ReadInt32());
                        modFp = CleanText(msg.ReadString(), 24);
                    }
                }
                catch
                {
                    // Treat truncated/non-ReSDW trailer gracefully as standard vanilla Stardew host
                    isReSdw = false;
                }
            }

            room = new DiscoveredLanRoom
            {
                Address = addr,
                FarmName = string.IsNullOrEmpty(farmName) ? UiText.Pick("局域网农场", "區域網路農場", "LAN Farm") : farmName,
                HostName = hostName,
                OnlinePlayers = online,
                MaxPlayers = max,
                SeasonDay = DisplaySeasonDay(seasonDay),
                ModCount = modCount,
                ModFingerprint = modFp,
                ProtocolVersion = protocol,
                ProtocolCompatible = string.Equals(protocol, Multiplayer.protocolVersion, StringComparison.OrdinalIgnoreCase),
                IsReSdwHost = isReSdw,
                PingMs = Math.Clamp(rttMs, 1, 999),
                LastSeenTicks = Stopwatch.GetTimestamp()
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Keep the original LAN payload compatible with older clients. Translate
    // only a recognized built-in date, never a player-supplied farm name.
    private static string DisplaySeasonDay(string value)
    {
        if (!UiText.IsEnglish || value.Length == 0) return value;
        var match = System.Text.RegularExpressions.Regex.Match(value, @"^([春夏秋冬])(\d+)日 第(\d+)年$");
        if (!match.Success) return value;
        string season = value[0] switch { '春' => "Spring", '夏' => "Summer", '秋' => "Fall", _ => "Winter" };
        return $"{season} {match.Groups[2].Value}, Year {match.Groups[3].Value}";
    }

    private static string FormatCurrentSeasonDay()
    {
        try
        {
            string season = Game1.currentSeason?.ToLowerInvariant() switch
            {
                "spring" => "春",
                "summer" => "夏",
                "fall" => "秋",
                "winter" => "冬",
                _ => Game1.currentSeason ?? ""
            };
            return $"{season}{Game1.dayOfMonth}日 第{Game1.year}年";
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string CleanText(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        Span<char> buf = stackalloc char[Math.Min(maxLen, raw.Length)];
        int n = 0;
        for (int i = 0; i < raw.Length && n < buf.Length; i++)
        {
            char c = raw[i];
            if (!char.IsControl(c))
                buf[n++] = c;
        }
        return new string(buf[..n]).Trim();
    }
}

internal sealed class LanDiscoveryScanner(IPEndPoint? target = null) : IDisposable
{
    private static readonly object ActiveScannerLock = new();
    private static readonly HashSet<NetPeer> RegisteredPeers = [];

    private readonly object _sync = new();
    private readonly List<DiscoveredLanRoom> _rooms = [];
    private NetClient? _client;
    private long _lastProbeTicks;
    private bool _disposed;

    public bool IsScanning { get; private set; }
    public string StatusError { get; private set; } = string.Empty;

    internal static bool IsRegisteredScannerPeer(NetPeer? peer)
    {
        if (peer is null)
            return false;
        lock (ActiveScannerLock)
            return RegisteredPeers.Contains(peer);
    }

    public void StartOrRefresh(int customPort, IMonitor monitor)
    {
        if (_disposed)
            return;

        lock (_sync)
        {
            StatusError = string.Empty;
            try
            {
                if (_client is null)
                {
                    NetPeerConfiguration cfg = new("StardewValley")
                    {
                        Port = 0,
                        MaximumTransmissionUnit = 1200,
                        ConnectionTimeout = 5f
                    };
                    cfg.EnableMessageType(NetIncomingMessageType.DiscoveryResponse);
                    cfg.EnableMessageType(NetIncomingMessageType.ErrorMessage);
                    cfg.EnableMessageType(NetIncomingMessageType.WarningMessage);
                    _client = new NetClient(cfg);
                    _client.Start();
                    try
                    {
                        if (target is null && _client.Socket is not null)
                            _client.Socket.EnableBroadcast = true;
                    }
                    catch { }

                    if (target is null)
                        lock (ActiveScannerLock)
                            RegisteredPeers.Add(_client);
                }

                _lastProbeTicks = Stopwatch.GetTimestamp();
                SendDiscoveryProbes(_client, customPort, monitor, logProbes: true);

                IsScanning = true;
            }
            catch (Exception ex)
            {
                IsScanning = false;
                if (target is not null)
                {
                    Stop();
                    _lastProbeTicks = Stopwatch.GetTimestamp();
                    return;
                }
                string msg = ex.Message ?? string.Empty;
                StatusError = msg.Contains("Permission", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("Access", StringComparison.OrdinalIgnoreCase)
                    ? UiText.Pick("局域网广播权限受限，可直接输入或粘贴 IP:端口 连接", "區域網路廣播權限受限，可直接輸入或貼上 IP:連接埠 連線", "LAN discovery restricted. Enter or paste an IP and port.")
                    : UiText.Pick("暂时无法扫描局域网，请检查 Wi-Fi 连接或直接输 IP", "暫時無法掃描區域網路，請檢查 Wi-Fi 連線或直接輸 IP", "Cannot scan LAN. Check Wi-Fi or enter an IP.");
                monitor.Log($"[MobileCoopEnhancer] LAN discovery probe failed: {ex.Message}", LogLevel.Trace);
            }
        }
    }

    public void Poll(int customPort, IMonitor monitor)
    {
        if (_disposed)
            return;

        lock (_sync)
        {
            long now = Stopwatch.GetTimestamp();
            if (_client is null)
            {
                if (target is not null && (now - _lastProbeTicks) / (double)Stopwatch.Frequency >= 3.5)
                    StartOrRefresh(customPort, monitor);
                return;
            }

            double sinceProbeSec = (now - _lastProbeTicks) / (double)Stopwatch.Frequency;
            if (sinceProbeSec > 4.5)
                IsScanning = false;

            // Auto-refresh every 3.5 seconds while lobby is open
            if (sinceProbeSec >= 3.5)
            {
                try
                {
                    _lastProbeTicks = now;
                    SendDiscoveryProbes(_client, customPort, monitor, logProbes: false);
                    IsScanning = true;
                }
                catch
                {
                    IsScanning = false;
                }
            }

            NetIncomingMessage? msg;
            while ((msg = _client.ReadMessage()) is not null)
            {
                try
                {
                    if (msg.MessageType == NetIncomingMessageType.DiscoveryResponse)
                    {
                        if (target is not null && !target.Equals(msg.SenderEndPoint))
                            continue;
                        int rttMs = (int)Math.Max(1, (now - _lastProbeTicks) * 1000.0 / Stopwatch.Frequency);
                        if (CoopLanProtocol.TryDecodeDiscoveryResponse(msg, rttMs, out DiscoveredLanRoom? decoded) && decoded is not null)
                        {
                            StatusError = string.Empty;
                            int idx = _rooms.FindIndex(r => string.Equals(r.Address, decoded.Address, StringComparison.OrdinalIgnoreCase));
                            if (idx >= 0)
                                _rooms[idx] = decoded;
                            else
                                _rooms.Add(decoded);
                        }
                    }
                    else if (msg.MessageType is NetIncomingMessageType.ErrorMessage or NetIncomingMessageType.WarningMessage)
                    {
                        string detail = msg.ReadString();
                        monitor.Log($"[MobileCoopEnhancer] LAN scanner socket notice: {detail}", LogLevel.Trace);
                        if (_rooms.Count == 0 && (detail.Contains("Permission", StringComparison.OrdinalIgnoreCase) || detail.Contains("Access", StringComparison.OrdinalIgnoreCase)))
                            StatusError = UiText.Pick("局域网广播权限受限，可直接输入或粘贴 IP:端口 连接", "區域網路廣播權限受限，可直接輸入或貼上 IP:連接埠 連線", "LAN discovery restricted. Enter or paste an IP and port.");
                    }
                }
                finally
                {
                    _client.Recycle(msg);
                }
            }

            // Expire rooms unseen for > 12 seconds
            _rooms.RemoveAll(r => (now - r.LastSeenTicks) / (double)Stopwatch.Frequency > 12.0);
            _rooms.Sort((a, b) =>
            {
                int resdwCmp = b.IsReSdwHost.CompareTo(a.IsReSdwHost);
                if (resdwCmp != 0)
                    return resdwCmp;
                return a.PingMs.CompareTo(b.PingMs);
            });
        }
    }

    private void SendDiscoveryProbes(NetClient client, int customPort, IMonitor monitor, bool logProbes)
    {
        if (target is not null)
        {
            client.DiscoverKnownPeer(target);
            return;
        }

        List<int> ports = [CoopLanProtocol.DefaultPort];
        if (customPort != CoopLanProtocol.DefaultPort && customPort is >= 1024 and <= 65535)
            ports.Add(customPort);

        List<IPAddress> directedBroadcasts = NetworkAddressHelper.GetDirectedBroadcastAddresses();
        if (logProbes)
            monitor.Log($"[MobileCoopEnhancer] Sending LAN discovery probes (ports={string.Join(",", ports)}, directedBroadcasts={string.Join(",", directedBroadcasts)}).", LogLevel.Trace);

        foreach (int port in ports)
        {
            // Send directed subnet broadcasts FIRST (critical for Android Hotspot ap0 & Wi-Fi)
            // with SO_BROADCAST enforced by our NetPeer.SendPacket prefix.
            foreach (IPAddress bcast in directedBroadcasts)
            {
                try { client.DiscoverKnownPeer(new IPEndPoint(bcast, port)); } catch { }
            }

            // Also send global limited broadcast 255.255.255.255
            try { client.DiscoverKnownPeer(new IPEndPoint(IPAddress.Broadcast, port)); } catch { }
        }
    }

    public List<DiscoveredLanRoom> GetSnapshot()
    {
        lock (_sync)
            return [.. _rooms];
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (_client is not null)
            {
                lock (ActiveScannerLock)
                    RegisteredPeers.Remove(_client);
                try { _client.Shutdown("close"); } catch { }
            }
            _client = null;
            _rooms.Clear();
            IsScanning = false;
            StatusError = string.Empty;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}

internal static class NetworkAddressHelper
{
    public static List<LocalEndpointInfo> GetActiveLocalEndpoints(int port)
    {
        List<LocalEndpointInfo> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (IsCellularInterface(ni.Name))
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    string nameLower = ni.Name.ToLowerInvariant();
                    if (!nameLower.Contains("tun") && !nameLower.Contains("zt") && !nameLower.Contains("tail") && !nameLower.Contains("wg"))
                        continue;
                }

                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); }
                catch { continue; }

                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(uni.Address))
                        continue;

                    string ip = uni.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal) || !seen.Add(ip))
                        continue;

                    var category = ClassifyAddress(ni.Name, ip);
                    result.Add(new LocalEndpointInfo(ip, port, category));
                }
            }
        }
        catch
        {
            // Fallback silently
        }

        // Preserve the original endpoint priority independently of the display language.
        result.Sort((a, b) => a.Kind.CompareTo(b.Kind));
        return result;
    }

    public static List<IPAddress> GetDirectedBroadcastAddresses()
    {
        List<IPAddress> list = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || IsCellularInterface(ni.Name))
                    continue;

                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); }
                catch { continue; }

                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(uni.Address))
                        continue;

                    byte[] ipBytes = uni.Address.GetAddressBytes();
                    byte[]? maskBytes = uni.IPv4Mask?.GetAddressBytes();
                    if (ipBytes.Length != 4)
                        continue;

                    // Fallback to /24 mask if Android returns 0.0.0.0 for IPv4Mask on hotspot/ap0
                    if (maskBytes is null || maskBytes.Length != 4 || (maskBytes[0] == 0 && maskBytes[1] == 0 && maskBytes[2] == 0 && maskBytes[3] == 0))
                        maskBytes = [255, 255, 255, 0];

                    byte[] bcastBytes =
                    [
                        (byte)(ipBytes[0] | ~maskBytes[0]),
                        (byte)(ipBytes[1] | ~maskBytes[1]),
                        (byte)(ipBytes[2] | ~maskBytes[2]),
                        (byte)(ipBytes[3] | ~maskBytes[3])
                    ];

                    IPAddress bcast = new(bcastBytes);
                    string s = bcast.ToString();
                    if (s != "255.255.255.255" && seen.Add(s))
                        list.Add(bcast);
                }
            }
        }
        catch
        {
            // Never fail discovery loop
        }

        return list;
    }

    private static bool IsCellularInterface(string? ifName)
    {
        if (string.IsNullOrWhiteSpace(ifName))
            return false;
        string lower = ifName.ToLowerInvariant();
        return lower.StartsWith("wwan", StringComparison.Ordinal)
            || lower.StartsWith("rmnet", StringComparison.Ordinal)
            || lower.StartsWith("ccmni", StringComparison.Ordinal)
            || lower.StartsWith("pdp", StringComparison.Ordinal)
            || lower.StartsWith("radio", StringComparison.Ordinal);
    }

    public static LocalEndpointInfo? GetPrimaryEndpoint(int port)
    {
        List<LocalEndpointInfo> list = GetActiveLocalEndpoints(port);
        return list.Count > 0 ? list[0] : null;
    }

    private static EndpointKind ClassifyAddress(string ifName, string ip)
    {
        string lower = (ifName ?? string.Empty).ToLowerInvariant();
        if (lower.StartsWith("ap", StringComparison.Ordinal) || lower.Contains("softap") || lower.Contains("swlan"))
            return EndpointKind.Hotspot;
        if (lower.Contains("tun") || lower.Contains("zt") || lower.Contains("tail") || lower.Contains("wg"))
            return EndpointKind.Virtual;
        if (lower.Contains("wlan") || ip.StartsWith("192.168.", StringComparison.Ordinal))
            return EndpointKind.Wifi;
        if (ip.StartsWith("10.", StringComparison.Ordinal) || ip.StartsWith("172.", StringComparison.Ordinal))
            return EndpointKind.Lan;
        return EndpointKind.Other;
    }

    public static bool TryCopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        try
        {
            var ctx = Android.App.Application.Context;
            if (ctx?.GetSystemService(Android.Content.Context.ClipboardService) is Android.Content.ClipboardManager cm)
            {
                var clip = Android.Content.ClipData.NewPlainText("ReSDW Co-op Address", text);
                cm.PrimaryClip = clip;
                return true;
            }
        }
        catch
        {
            // Retry on Android main looper if thread-restricted
            try
            {
                using var handler = new Android.OS.Handler(Android.OS.Looper.MainLooper!);
                handler.Post(() =>
                {
                    try
                    {
                        var ctx = Android.App.Application.Context;
                        if (ctx?.GetSystemService(Android.Content.Context.ClipboardService) is Android.Content.ClipboardManager cm)
                            cm.PrimaryClip = Android.Content.ClipData.NewPlainText("ReSDW Co-op Address", text);
                    }
                    catch { }
                });
                return true;
            }
            catch { }
        }
        return false;
    }

    public static string TryReadFromClipboard()
    {
        try
        {
            var ctx = Android.App.Application.Context;
            if (ctx?.GetSystemService(Android.Content.Context.ClipboardService) is Android.Content.ClipboardManager cm
                && cm.HasPrimaryClip
                && cm.PrimaryClip is not null
                && cm.PrimaryClip.ItemCount > 0)
            {
                string? text = cm.PrimaryClip.GetItemAt(0)?.CoerceToText(ctx)?.ToString();
                return text?.Trim() ?? string.Empty;
            }
        }
        catch
        {
            // Clipboard may require foreground focus on some OEM ROMs
        }
        return string.Empty;
    }
}
