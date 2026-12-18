using System.Net;
using System.Net.Sockets;
using System.Reflection;
using HarmonyLib;
using Lidgren.Network;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Network;

namespace SDWModFixes;

/// <summary>
/// Self-developed ReSDW Mobile Co-op Enhancer plugin (<see cref="IMobileFixPlugin"/> v2):
/// 1. Unlocks Stardew Valley 1.6.15.3 native Co-op entry on Android without core hardcoding.
/// 2. Unified in-place Stardew wooden Co-op Lobby on <see cref="CoopMenu"/>'s Join tab:
///    real-time LAN scanner (<c>ReSDW.Coop.1</c> rich metadata + vanilla PC/Android hosts),
///    persistent Favorites &amp; Recent direct-connect rooms (<c>IP:Port</c> &amp; <c>Domain:Port</c>),
///    and fixed Android Clipboard Paste inside <see cref="TitleTextInputMenu"/>.
/// 3. Host enhancements: configurable UDP <c>HostPort</c>, rich <c>ReSDW.Coop.1</c> discovery payload,
///    startup IP parchment banner, and OptionsPage "房间联机信息" modal with active IPv4 list,
///    one-tap copy, live farmhand ping &amp; mod status.
/// 4. Smart Host-vs-Client Mod consistency check (<c>Warn</c> / <c>Strict</c> / <c>Ignore</c>)
///    filtering known client-only UI/visual mods to prevent false alarms.
/// 5. Client mobile HUD refresh fix (<see cref="StardewValley.Menus.Toolbar"/> layout + <c>dateTimeScale</c>).
/// </summary>
public sealed class MobileCoopEnhancerPlugin : IMobileFixPlugin
{
    public int ApiVersion => 2;

    private static IMobileFixRegistry Registry = null!;
    private static IMonitor Monitor = null!;
    private static string PluginDir = string.Empty;
    private static CoopConfig Config = new();
    private static CoopLobbyController Lobby = null!;

    private static bool HostBannerShownForSession;
    private static bool WasWorldReady;
    private static bool PendingClientHudRefresh;
    private static ModDiffReport? PendingClientMismatchReport;
    private static int MismatchPopupDelayTicks;

    // Cached reflection handles (Mono .NET 9 ARM64 SGen-safe)
    private static readonly FieldInfo? Game1MultiplayerField = AccessTools.Field(typeof(Game1), "multiplayer");
    private static readonly FieldInfo? LidgrenServerField = AccessTools.Field(typeof(LidgrenServer), "server");
    private static readonly FieldInfo? LidgrenBandwidthField = AccessTools.Field(typeof(LidgrenServer), "bandwidthLogger");
    private static readonly MethodInfo? BandwidthRecordUpMethod = AccessTools.Method(typeof(BandwidthLogger), nameof(BandwidthLogger.RecordBytesUp), [typeof(long)]);
    private static readonly FieldInfo? ToolbarVerticalField = AccessTools.Field(typeof(StardewValley.Menus.Toolbar), "vertical");
    private static readonly MethodInfo? ToolbarUpdateBoundsMethod = AccessTools.Method(typeof(StardewValley.Menus.Toolbar), "UpdateButtonBounds");
    private static readonly FieldInfo? InputTextBoxField = AccessTools.Field(typeof(NamingMenu), "textBox");
    private static readonly MethodInfo? OptionsPageCloseMethod = AccessTools.Method(typeof(OptionsPage), "OnTapCloseButton");

    internal static Multiplayer? GetMultiplayer() => Game1MultiplayerField?.GetValue(null) as Multiplayer;

    public void Init(IMobileFixRegistry registry)
    {
        Registry = registry;
        Monitor = registry.Monitor;
        PluginDir = NormalizePluginDataDir(registry.GetPluginDirectory(this), "MobileCoopEnhancer");
        Config = CoopRoomStore.LoadConfig(PluginDir, Monitor);
        Lobby = new CoopLobbyController(() => Config, () => PluginDir, Monitor);
        Lobby.ReloadSavedRooms();

        registry.RegisterOnCorePatched(ApplyPatches);
        registry.RegisterOnGameUpdating(OnGameUpdating);
        registry.OnRenderedStep += OnRenderedStep;
        registry.OnLifecycleChanged += OnLifecycleChanged;
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt == AndroidLifecycleEvent.AppResume)
        {
            Config = CoopRoomStore.LoadConfig(PluginDir, Monitor);
            Lobby.ReloadSavedRooms();
            CoopUiStyle.ResetTextureCache();
        }
        else if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
        {
            Lobby.OnLeaveLobby();
        }
    }

    private static void ApplyPatches(Harmony _)
    {
        Harmony harmony = Registry.CreateHarmony("SDWModFixes.MobileCoopEnhancer");

        // 1. Unlock native Co-op button on Title Screen
        TryPatch(harmony, "UnlockedMultiplayer", () =>
        {
            MethodInfo? unlockedProp = AccessTools.PropertyGetter(typeof(Game1), "UnlockedMultiplayer");
            if (unlockedProp is not null)
                harmony.Patch(unlockedProp, postfix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Postfix_UnlockedMultiplayer)));
        });

        // 2. Custom Host UDP port on LidgrenServer.initialize()
        TryPatch(harmony, "LidgrenServer.initialize", () =>
        {
            MethodInfo? lidgrenInit = AccessTools.DeclaredMethod(typeof(LidgrenServer), nameof(LidgrenServer.initialize));
            if (lidgrenInit is not null)
                harmony.Patch(lidgrenInit, prefix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Prefix_LidgrenServer_Initialize)));
        });

        // 3. Rich ReSDW.Coop.1 discovery response on LidgrenServer.sendVersionInfo()
        TryPatch(harmony, "LidgrenServer.sendVersionInfo", () =>
        {
            MethodInfo? sendVer = AccessTools.DeclaredMethod(typeof(LidgrenServer), "sendVersionInfo", [typeof(NetIncomingMessage)]);
            if (sendVer is not null)
                harmony.Patch(sendVer, prefix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Prefix_LidgrenServer_SendVersionInfo)));
        });

        // 3b. Ensure SO_BROADCAST is enabled for directed subnet broadcasts (Android Hotspot ap0 / Wi-Fi)
        TryPatch(harmony, "NetPeer.SendPacket.Broadcast", () =>
        {
            MethodInfo? sendPacket = AccessTools.DeclaredMethod(typeof(NetPeer), "SendPacket", [
                typeof(int), typeof(IPEndPoint), typeof(int), typeof(bool).MakeByRefType()
            ]);
            if (sendPacket is not null)
                harmony.Patch(sendPacket, prefix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Prefix_NetPeer_SendPacket)));
        });

        // 4. Unified Co-op Lobby rendered inside CoopGameMenu (Join tab) + Host port badge
        // NOTE: CoopGameMenu overrides update/receiveLeftClick, while draw/leftClickHeld/releaseLeftClick are declared on LoadGameMenu/IClickableMenu.
        TryPatch(harmony, "CoopGameMenu.Lobby", () =>
        {
            PatchDeclared(harmony, typeof(CoopGameMenu), nameof(CoopGameMenu.update), [typeof(GameTime)], postfix: nameof(Postfix_CoopGameMenu_Update));
            PatchDeclared(harmony, typeof(CoopGameMenu), nameof(CoopGameMenu.draw), [typeof(SpriteBatch)], prefix: nameof(Prefix_LoadGameMenu_Draw), postfix: nameof(Postfix_LoadGameMenu_Draw));
            PatchDeclared(harmony, typeof(CoopGameMenu), nameof(CoopGameMenu.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)], prefix: nameof(Prefix_CoopGameMenu_ReceiveLeftClick));
            PatchDeclared(harmony, typeof(CoopGameMenu), nameof(CoopGameMenu.leftClickHeld), [typeof(int), typeof(int)], prefix: nameof(Prefix_LoadGameMenu_LeftClickHeld));
            PatchDeclared(harmony, typeof(CoopGameMenu), nameof(CoopGameMenu.releaseLeftClick), [typeof(int), typeof(int)], prefix: nameof(Prefix_LoadGameMenu_ReleaseLeftClick));
        });

        // 5. Fix broken empty Android pasteButton in Stardew's TitleTextInputMenu
        TryPatch(harmony, "TitleTextInputMenu.pasteButton", () =>
        {
            PatchDeclared(harmony, typeof(TitleTextInputMenu), nameof(TitleTextInputMenu.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)], prefix: nameof(Prefix_TitleTextInputMenu_ReceiveLeftClick));
        });

        // 6. OptionsPage "房间联机信息" button for active Host
        TryPatch(harmony, "OptionsPage.HostInfo", () =>
        {
            ConstructorInfo? optCtor = AccessTools.Constructor(typeof(OptionsPage), [
                typeof(int), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float)
            ]);
            if (optCtor is not null)
                harmony.Patch(optCtor, postfix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Postfix_OptionsPage_Ctor)));
        });

        // 7. Client mobile HUD refresh fix when client options finish loading
        TryPatch(harmony, "FarmhandMenu.loadClientOptions", () =>
        {
            MethodInfo? loadClientOpts = AccessTools.DeclaredMethod(typeof(FarmhandMenu), "loadClientOptions");
            if (loadClientOpts is not null)
                harmony.Patch(loadClientOpts, postfix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Postfix_FarmhandMenu_LoadClientOptions)));
        });

        // 8. Host vs Client Mod consistency handshake hook on SMAPI SMultiplayer.AddPeer & CleanupOnMultiplayerExit
        TryPatch(harmony, "SMultiplayer.ModCheck", () =>
        {
            Type? sMultiplayerType = typeof(IMonitor).Assembly.GetType("StardewModdingAPI.Framework.SMultiplayer");
            MethodInfo? addPeer = sMultiplayerType?.GetMethod("AddPeer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (addPeer is not null)
                harmony.Patch(addPeer, postfix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Postfix_SMultiplayer_AddPeer)));

            MethodInfo? cleanupMp = sMultiplayerType?.GetMethod("CleanupOnMultiplayerExit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (cleanupMp is not null)
                harmony.Patch(cleanupMp, postfix: new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), nameof(Postfix_SMultiplayer_Cleanup)));
        });

        Monitor.Log($"[MobileCoopEnhancer] Active (enabled={Config.Enabled}, lan={Config.EnableLanDiscovery}, port={Config.EffectiveHostPort}, mismatchPolicy={Config.ParsedMismatchPolicy}).");
    }

    private static void TryPatch(Harmony _, string tag, Action patchAction)
    {
        try
        {
            patchAction();
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MobileCoopEnhancer] Patch '{tag}' failed: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void PatchDeclared(Harmony harmony, Type type, string name, Type[] args, string? prefix = null, string? postfix = null)
    {
        MethodInfo? resolved = AccessTools.Method(type, name, args);
        if (resolved is null)
            return;

        // Harmony 2.4.x requires patching the declaring implementation, not an inherited reflected handle
        MethodInfo? declared = resolved.DeclaringType is not null
            ? AccessTools.DeclaredMethod(resolved.DeclaringType, name, args) ?? resolved
            : resolved;

        harmony.Patch(
            original: declared,
            prefix: prefix is not null ? new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), prefix) : null,
            postfix: postfix is not null ? new HarmonyMethod(typeof(MobileCoopEnhancerPlugin), postfix) : null
        );
    }

    private static bool OnGameUpdating(GameTime gameTime)
    {
        if (!Config.Enabled)
            return false;

        // Clean up LAN scanner when player exits CoopMenu
        bool inCoopLobby = Game1.activeClickableMenu is CoopMenu
            || (Game1.activeClickableMenu is TitleMenu && TitleMenu.subMenu is CoopMenu);
        if (!inCoopLobby)
            Lobby.OnLeaveLobby();

        bool worldReady = Context.IsWorldReady;
        if (worldReady && !WasWorldReady)
        {
            WasWorldReady = true;
            CoopModConsistency.InvalidateCache();

            // Show Host startup parchment banner once when hosting starts
            if (Config.ShowHostBannerOnStart && Game1.IsServer && Game1.multiplayerMode == 2 && !HostBannerShownForSession)
            {
                HostBannerShownForSession = true;
                int port = Config.EffectiveHostPort;
                LocalEndpointInfo? primary = NetworkAddressHelper.GetPrimaryEndpoint(port);
                string sub = primary is not null
                    ? string.Format(UiText.Pick("{0}: {1}（选项页可复制）", "{0}: {1}（選項頁可複製）", "{0}: {1} (copy in Options)"), primary.CategoryLabel, primary.DisplayAddress)
                    : string.Format(UiText.Pick("端口 {0} 已就绪（选项页可查看联机信息）", "連接埠 {0} 已就緒（選項頁可查看連線資訊）", "Port {0} ready (see Options for details)"), port);
                CoopUiStyle.ShowToast(UiText.Pick("联机房间已开启", "連線房間已開啟", "Farm open to friends"), sub, 4.8);
            }
        }
        else if (!worldReady && WasWorldReady)
        {
            WasWorldReady = false;
            HostBannerShownForSession = false;
            PendingClientMismatchReport = null;
            PendingClientHudRefresh = false;
            CoopModConsistency.ClearPeerReports();
        }

        // Apply client mobile HUD refresh safely on main game thread
        if (PendingClientHudRefresh && worldReady && Config.AutoFixClientHud)
        {
            PendingClientHudRefresh = false;
            ApplyClientMobileHudRefresh();
        }

        // Show Mod mismatch modal to joining Client once world is ready & no blocking menu is up
        if (PendingClientMismatchReport is not null && worldReady && Game1.activeClickableMenu is null)
        {
            if (MismatchPopupDelayTicks > 0)
            {
                MismatchPopupDelayTicks--;
            }
            else
            {
                ModDiffReport report = PendingClientMismatchReport;
                PendingClientMismatchReport = null;
                Game1.activeClickableMenu = new ModMismatchMenu(
                    report,
                    onContinue: () => Monitor.Log("[MobileCoopEnhancer] Client chose to continue playing despite mod mismatch.", LogLevel.Info),
                    onLeave: () =>
                    {
                        Monitor.Log("[MobileCoopEnhancer] Client chose to leave room due to mod mismatch.", LogLevel.Info);
                        Game1.ExitToTitle();
                    }
                );
            }
        }

        return false;
    }

    private static void OnRenderedStep(MobileRenderStep step)
    {
        if (step != MobileRenderStep.Overlays || !Config.Enabled)
            return;

        if (Game1.spriteBatch is not null)
            CoopUiStyle.DrawActiveToast(Game1.spriteBatch);
    }

    // ---- Harmony Patches ----

    private static void Postfix_UnlockedMultiplayer(ref bool __result)
    {
        if (Config.Enabled)
            __result = true;
    }

    private static bool Prefix_LidgrenServer_Initialize(LidgrenServer __instance)
    {
        if (!Config.Enabled)
            return true;

        var remote = Config.Remote;
        int port = remote is { Role: "host" } ? remote.Endpoint.Port : Config.ValidatedHostPort;
        try
        {
            Monitor.Log($"[MobileCoopEnhancer] Starting Lidgren LAN server on UDP port {port} (1MB send/recv buffers)...", LogLevel.Info);
            NetPeerConfiguration cfg = new("StardewValley");
            cfg.EnableMessageType(NetIncomingMessageType.DiscoveryRequest);
            cfg.EnableMessageType(NetIncomingMessageType.ConnectionApproval);
            cfg.Port = port;
            cfg.ConnectionTimeout = 30f;
            cfg.PingInterval = 5f;
            cfg.MaximumConnections = (GetMultiplayer()?.playerLimit ?? 4) * 2;
            cfg.MaximumTransmissionUnit = 1200;
            // Enlarge UDP socket buffers (1MB vs Lidgren 128KB default) to eliminate "send buffer full" burst warnings on Android hosts
            cfg.SendBufferSize = 1024 * 1024;
            cfg.ReceiveBufferSize = 1024 * 1024;

            NetServer server = new(cfg);
            server.Start();
            LidgrenServerField?.SetValue(__instance, server);
            return false;
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MobileCoopEnhancer] Port {port} bind failed ({ex.Message}), falling back to vanilla initialize.", LogLevel.Warn);
            if (port != CoopLanProtocol.DefaultPort)
                CoopUiStyle.ShowToast(string.Format(UiText.Pick("端口 {0} 占用", "連接埠 {0} 占用", "Port {0} in use"), port),
                    remote is { Role: "host" }
                        ? UiText.Pick("已回退至 24642，邀请端口可能不匹配。请在启动器重建房间。",
                            "已回退至 24642，邀請連接埠可能不符。請在啟動器重建房間。",
                            "Using 24642. The invite port may differ. Recreate the room in the launcher.")
                        : UiText.Pick("已自动回退至默认端口 24642", "已自動回退至預設連接埠 24642", "Using default port 24642"), 6.0, isWarning: true);
            return true;
        }
    }

    private static void Prefix_NetPeer_SendPacket(NetPeer __instance)
    {
        if (!LanDiscoveryScanner.IsRegisteredScannerPeer(__instance))
            return;

        try
        {
            Socket? sock = __instance.Socket;
            if (sock is not null && !sock.EnableBroadcast)
                sock.EnableBroadcast = true;
        }
        catch
        {
            // Ignore socket option race on shutdown
        }
    }

    private static bool Prefix_LidgrenServer_SendVersionInfo(LidgrenServer __instance, NetIncomingMessage __0)
    {
        if (!Config.Enabled || (!Config.EnableLanDiscovery &&
            (Config.Remote is not { Role: "host" } || __0?.SenderEndPoint?.Address.Equals(System.Net.IPAddress.Loopback) != true)))
            return true;

        try
        {
            if (LidgrenServerField?.GetValue(__instance) is not NetServer server || __0?.SenderEndPoint is null)
                return true;

            NetOutgoingMessage response = server.CreateMessage();
            response.Write(Multiplayer.protocolVersion);
            response.Write("StardewValley");
            CoopLanProtocol.WriteRichDiscoveryMetadata(response);

            server.SendDiscoveryResponse(response, __0.SenderEndPoint);

            object? bw = LidgrenBandwidthField?.GetValue(__instance);
            if (bw is not null && BandwidthRecordUpMethod is not null)
                BandwidthRecordUpMethod.Invoke(bw, [(long)response.LengthBytes]);

            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void Postfix_CoopGameMenu_Update(CoopGameMenu __instance, GameTime __0)
    {
        if (Config.Enabled)
            Lobby.Update(__instance, __0);
    }

    private static bool Prefix_LoadGameMenu_Draw(IClickableMenu __instance, SpriteBatch __0)
    {
        if (!Config.Enabled || __instance is not CoopGameMenu coop || coop.isHostMenu)
            return true;

        // Replace Join tab content with our unified Stardew wooden lobby while keeping CoopMenu's tab bar intact
        Lobby.Draw(coop, __0);
        return false;
    }

    private static void Postfix_LoadGameMenu_Draw(IClickableMenu __instance, SpriteBatch __0)
    {
        if (Config.Enabled && __instance is CoopGameMenu coop && coop.isHostMenu)
            Lobby.Draw(coop, __0);
    }

    private static bool Prefix_CoopGameMenu_ReceiveLeftClick(IClickableMenu __instance, int __0, int __1)
    {
        if (!Config.Enabled || __instance is not CoopGameMenu coop || coop.isHostMenu)
            return true;

        return !Lobby.ReceiveLeftClick(coop, __0, __1);
    }

    private static bool Prefix_LoadGameMenu_LeftClickHeld(IClickableMenu __instance, int __0, int __1)
    {
        if (!Config.Enabled || __instance is not CoopGameMenu coop || coop.isHostMenu)
            return true;

        return !Lobby.LeftClickHeld(coop, __0, __1);
    }

    private static bool Prefix_LoadGameMenu_ReleaseLeftClick(IClickableMenu __instance, int __0, int __1)
    {
        if (!Config.Enabled || __instance is not CoopGameMenu coop || coop.isHostMenu)
            return true;

        return !Lobby.ReleaseLeftClick(coop, __0, __1);
    }

    private static bool Prefix_TitleTextInputMenu_ReceiveLeftClick(TitleTextInputMenu __instance, int __0, int __1)
    {
        if (!Config.Enabled)
            return true;

        try
        {
            if (__instance.pasteButton is not null && __instance.pasteButton.containsPoint(__0, __1))
            {
                string clip = NetworkAddressHelper.TryReadFromClipboard();
                string normalized = CoopRoomStore.NormalizeAddress(clip);
                string textToPaste = string.IsNullOrEmpty(normalized) ? clip : normalized;

                if (!string.IsNullOrEmpty(textToPaste) && InputTextBoxField?.GetValue(__instance) is TextBox tb)
                {
                    tb.Text = textToPaste;
                    Game1.playSound("coin");
                    CoopUiStyle.ShowToast(UiText.Pick("已粘贴地址", "已貼上位址", "Address pasted"), textToPaste, 1.8);
                }
                else
                {
                    Game1.playSound("cancel");
                    CoopUiStyle.ShowToast(UiText.Pick("剪贴板为空", "剪貼簿為空", "Clipboard empty"), UiText.Pick("请先复制房主的 IP:端口 或域名", "請先複製房主的 IP:連接埠 或域名", "Copy the host IP:port or domain first"), 2.0, isWarning: true);
                }
                return false;
            }
        }
        catch
        {
            // Fall through safely
        }

        return true;
    }

    private static void Postfix_OptionsPage_Ctor(OptionsPage __instance, ref List<OptionsElement> ___options)
    {
        if (!Config.Enabled || !Context.IsWorldReady)
            return;

        bool isHost = Game1.IsServer && Game1.server is not null;
        bool isClient = Game1.IsClient && Game1.client is not null;
        if (!isHost && !isClient)
            return;

        try
        {
            string label;
            if (isHost)
            {
                int port = Config.EffectiveHostPort;
                LocalEndpointInfo? primary = NetworkAddressHelper.GetPrimaryEndpoint(port);
                label = primary is not null
                    ? string.Format(UiText.Pick("房间联机信息 ({0})", "房間連線資訊 ({0})", "Co-op info ({0})"), primary.DisplayAddress)
                    : string.Format(UiText.Pick("房间联机信息 (端口 {0})", "房間連線資訊 (連接埠 {0})", "Co-op info (port {0})"), port);
            }
            else
            {
                int pingMs = GetClientPingToHostMs();
                label = pingMs > 0
                    ? string.Format(UiText.Pick("房间联机信息 (延迟 {0}ms)", "房間連線資訊 (延遲 {0}ms)", "Co-op info ({0} ms)"), pingMs)
                    : UiText.Pick("房间联机信息 (客机联机)", "房間連線資訊 (用戶端連線)", "Co-op info (guest)");
            }

            OptionsButton btn = new(label, () =>
            {
                try { OptionsPageCloseMethod?.Invoke(__instance, null); } catch { }
                Game1.activeClickableMenu = new CoopHostInfoMenu(isHost, Config.EffectiveHostPort, Config.ParsedMismatchPolicy);
            });

            // Insert near the top of OptionsPage right below QuickSave/Backup buttons for immediate discoverability
            int insertAt = Math.Min(4, ___options.Count);
            ___options.Insert(insertAt, btn);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MobileCoopEnhancer] Failed to inject Room Info button into OptionsPage: {ex.Message}", LogLevel.Warn);
        }
    }

    /// <summary>Returns full network round-trip latency (RTT) in milliseconds from Client to Host, or 0 if unavailable.</summary>
    internal static int GetClientPingToHostMs()
    {
        try
        {
            if (Game1.client is LidgrenClient lc)
            {
                float rttSec = lc.client?.ServerConnection?.AverageRoundtripTime ?? 0f;
                if (rttSec > 0.0005f)
                    return Math.Clamp((int)MathF.Round(rttSec * 1000f), 1, 9999);
            }

            // LidgrenClient.GetPingToHost() returns half-RTT (lastLatencyMs / 2f); multiply by 2 for standard RTT.
            float halfRtt = Game1.client?.GetPingToHost() ?? 0f;
            if (halfRtt > 0.25f)
                return Math.Clamp((int)MathF.Round(halfRtt * 2f), 1, 9999);
        }
        catch { }
        return 0;
    }

    /// <summary>Returns full network round-trip latency (RTT) in milliseconds from Host to a specific Farmhand, or 0 if unavailable.</summary>
    internal static int GetHostPingToClientMs(long farmerId)
    {
        try
        {
            // LidgrenServer.getPingToClient() returns AverageRoundtripTime / 2f * 1000f (half-RTT); multiply by 2 for standard RTT.
            float halfRtt = Game1.server?.getPingToClient(farmerId) ?? -1f;
            if (halfRtt > 0.25f)
                return Math.Clamp((int)MathF.Round(halfRtt * 2f), 1, 9999);
        }
        catch { }
        return 0;
    }

    /// <summary>Returns the connected remote host address (IP:Port or Domain:Port) for Client mode.</summary>
    internal static string GetClientRemoteAddress()
    {
        try
        {
            if (Game1.client is LidgrenClient lc)
            {
                string raw = (lc.address ?? string.Empty).Trim();
                IPEndPoint? ep = lc.client?.ServerConnection?.RemoteEndPoint;
                if (!string.IsNullOrEmpty(raw))
                {
                    if (raw.Contains(':'))
                        return raw;
                    if (ep is not null && ep.Port > 0)
                        return $"{raw}:{ep.Port}";
                    return $"{raw}:24642";
                }
                if (ep is not null)
                    return $"{ep.Address}:{ep.Port}";
            }
        }
        catch { }
        return string.Empty;
    }

    private static void Postfix_FarmhandMenu_LoadClientOptions()
    {
        if (Config.Enabled && Config.AutoFixClientHud)
            PendingClientHudRefresh = true;
    }

    private static void ApplyClientMobileHudRefresh()
    {
        try
        {
            Options? options = Game1.options;
            if (options is null)
                return;

            StardewValley.Menus.Toolbar? toolbar = StardewValley.Menus.Toolbar.Instance;
            if (toolbar is not null)
            {
                ToolbarVerticalField?.SetValue(toolbar, options.verticalToolbar);
                toolbar.resetToolbar();
                ToolbarUpdateBoundsMethod?.Invoke(toolbar, null);
            }

            Monitor.Log($"[MobileCoopEnhancer] Refreshed client mobile HUD (viewport={Game1.uiViewport.Width}x{Game1.uiViewport.Height}, verticalToolbar={options.verticalToolbar}, dateScale={options.dateTimeScale:F2}).", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MobileCoopEnhancer] Client HUD refresh failed: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void Postfix_SMultiplayer_AddPeer(object __0)
    {
        if (!Config.Enabled || __0 is not IMultiplayerPeer peer)
            return;

        ModMismatchPolicy policy = Config.ParsedMismatchPolicy;
        try
        {
            IReadOnlyList<LocalModEntry> localMods = CoopModConsistency.GetLocalMods();
            var localList = localMods.Select(m => (m.Id, m.Name, m.Version));
            var remoteList = peer.HasSmapi
                ? peer.Mods.Select(m => (m.ID, m.Name, m.Version?.ToString() ?? "0.0.0"))
                : Enumerable.Empty<(string, string, string)>();

            if (Context.IsMainPlayer && !peer.IsHost)
            {
                // Host evaluating incoming Farmhand
                ModDiffReport report = CoopModConsistency.CompareHostAndClient(peer.PlayerID, peer.HasSmapi, localList, remoteList);
                CoopModConsistency.RecordPeerReport(peer.PlayerID, report);

                Monitor.Log($"[MobileCoopEnhancer] Farmhand {peer.PlayerID} connected ({report.ShortSummary()}).", LogLevel.Info);

                if (policy == ModMismatchPolicy.Strict && report.MissingRequiredOnClient.Count > 0)
                {
                    Monitor.Log($"[MobileCoopEnhancer] Strict mode rejecting farmhand {peer.PlayerID}: missing {report.MissingRequiredOnClient.Count} required mod(s).", LogLevel.Warn);
                    try { Game1.server?.kick(peer.PlayerID); } catch { }
                    CoopModConsistency.RemovePeerReport(peer.PlayerID);
                    CoopUiStyle.ShowToast(UiText.Pick("严格模式已拦截客机", "嚴格模式已攔截用戶端", "Guest blocked by strict mode"), string.Format(UiText.Pick("对方缺少 {0} 个必要 Mod", "對方缺少 {0} 個必要 Mod", "Required mods missing: {0}"), report.MissingRequiredOnClient.Count), 4.0, isWarning: true);
                }
                else if (policy == ModMismatchPolicy.Warn && report.HasActionableDiff)
                {
                    CoopUiStyle.ShowToast(UiText.Pick("客机 Mod 存在差异", "用戶端 Mod 存在差異", "Guest mods differ"), report.ShortSummary(), 3.6, isWarning: true);
                }
            }
            else if (!Context.IsMainPlayer && peer.IsHost)
            {
                // Client evaluating Host
                ModDiffReport report = CoopModConsistency.CompareHostAndClient(peer.PlayerID, peer.HasSmapi, remoteList, localList);
                CoopModConsistency.RecordPeerReport(peer.PlayerID, report);

                Monitor.Log($"[MobileCoopEnhancer] Connected to Host {peer.PlayerID} ({report.ShortSummary()}).", LogLevel.Info);

                if (policy != ModMismatchPolicy.Ignore && report.HasActionableDiff)
                {
                    PendingClientMismatchReport = report;
                    MismatchPopupDelayTicks = 25; // Wait ~0.4s after world ready for farm fade-in
                }
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MobileCoopEnhancer] Mod consistency evaluation failed: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void Postfix_SMultiplayer_Cleanup()
    {
        CoopModConsistency.ClearPeerReports();
        HostBannerShownForSession = false;
        PendingClientMismatchReport = null;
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
