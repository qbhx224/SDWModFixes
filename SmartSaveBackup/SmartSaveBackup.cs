using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Xml.Serialization;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Network;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;

namespace SDWModFixes;

/// <summary>
/// Self-developed plugin-based mid-day QuickSave &amp; Safe Backup (SmartSaveBackup).
///
/// Key architectural guarantees:
/// 1. True QuickSave slot isolation: <c>Saves/&lt;Folder&gt;/</c> ALWAYS stays at the untouched morning start of the day.
///    QuickSaves are stored in <c>ModFixes/SmartSaveBackup/quicksaves/&lt;Folder&gt;/</c>, so force-closing and reopening
///    the game loads the clean morning start unless the player explicitly clicks "读取即时存档".
/// 2. Full Mod compatibility (SpaceCore / FarmTypeManager / SVE): raises SMAPI <c>Saving</c>/<c>Saved</c> events and
///    temporarily stashes &amp; restores transient non-XML-serializable mod entities around <c>SaveGame.Save</c>.
/// 3. Native Stardew parchment toast UI with animated saving/done icons (replaces plain yellow quest HUD alerts).
/// 4. Keeps unsafe UI-thread <c>OnPause emergencyBackup()</c> disabled.
/// </summary>
public sealed class SmartSaveBackup : IMobileFixPlugin
{
    public static bool ProvidesBuiltInQuickSave { get; private set; }

    public int ApiVersion => 2;

    private enum ToastKind
    {
        None,
        Saving,
        Success,
        Error
    }

    private sealed class QuickSaveSnapshot
    {
        public int SchemaVersion { get; set; } = 2;
        public string? PayloadGeneration { get; set; }
        public string SaveFolderName { get; set; } = string.Empty;
        public string LocationName { get; set; } = "FarmHouse";
        public string LocationDisplayName { get; set; } = "FarmHouse";
        public int TileX { get; set; }
        public int TileY { get; set; }
        public int FacingDirection { get; set; } = 2;
        public int TimeOfDay { get; set; } = 600;
        public float Stamina { get; set; } = 270f;
        public int Health { get; set; } = 100;
        public int DayOfMonth { get; set; } = 1;
        public string Season { get; set; } = "spring";
        public int Year { get; set; } = 1;
        public DateTime SavedAtUtc { get; set; }
    }

    private sealed class BackupConfig
    {
        public bool Enabled { get; set; } = true;
        public bool AutoClearQuickSaveOnNextDay { get; set; } = true;
        public bool KeepRollingMorningCopy { get; set; } = true;
        public bool ShowParchmentToast { get; set; } = true;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    private static IMonitor Monitor = null!;
    private static IMobileFixRegistry Registry = null!;
    private static string PluginDir = string.Empty;
    private static BackupConfig Config = new();
    private static Harmony? PatchHarmony;
    private static bool OptionsPagePatched;
    private static bool SaveWholeBackupPatched;
    private static bool EmergencyBackupPatched;
    private static bool SetGameModePatched;
    private static bool GameDrawPatched;

    // Active save / load state
    private static IEnumerator<int>? ActiveSaveEnumerator;
    private static QuickSaveSnapshot? ActiveSaveSnapshot;
    private static string? ActiveMorningHoldFolder;
    private static bool SavingEventRaised;

    // Explicit QuickSave load state (in-memory only: force-closing never hijacks normal morning Load!)
    private static QuickSaveSnapshot? PendingExplicitLoadSnapshot;
    private static string? PendingMorningRestoreFolder;
    private static bool WaitingForWorldReload;
    private static bool IsSilentQuickLoading;
    private static long SilentLoadStartTicks;
    private static int RestoreDelayTicks;
    private static bool WasWorldReady;

    // Transient non-XML-serializable mod entity stashes
    private static readonly List<(GameLocation Location, Vector2 Tile, StardewValley.Object Obj)> StashedObjects = [];
    private static readonly List<(GameLocation Location, NPC Character)> StashedCharacters = [];
    private static readonly List<(GameLocation Location, Vector2 Tile, TerrainFeature Feature)> StashedTerrainFeatures = [];
    private static readonly List<(GameLocation Location, LargeTerrainFeature Feature)> StashedLargeTerrainFeatures = [];
    private static readonly List<(GameLocation Location, ResourceClump Clump)> StashedResourceClumps = [];
    private static readonly List<(GameLocation Location, Furniture Item)> StashedFurniture = [];
    private static readonly List<(string Key, LocationWeather Weather)> StashedLocationWeather = [];

    private static WeakReference<OptionsPage>? ActiveOptionsPage;
    private static readonly MethodInfo? OptionsPageCloseMethod = AccessTools.Method(typeof(OptionsPage), "OnTapCloseButton");
    private static readonly FieldInfo? GameModeField = AccessTools.Field(typeof(Game1), "_gameMode");
    private static readonly MethodInfo? DrawLoadScreenMethod = AccessTools.Method(typeof(Game1), "DrawLoadScreen", [typeof(GameTime), typeof(RenderTarget2D)]);

    // Native Stardew parchment toast animation state
    private static ToastKind CurrentToastKind = ToastKind.None;
    private static string CurrentToastTitle = string.Empty;
    private static string CurrentToastSubtitle = string.Empty;
    private static long ToastStartTicks;
    private static double ToastDurationSec = 2.8;

    // Cached reflection handles for SMAPI Saving / Saved events
    private static PropertyInfo? SCoreInstanceProp;
    private static FieldInfo? SCoreInstanceField;
    private static FieldInfo? SCoreEventManagerField;
    private static FieldInfo? EventSavingField;
    private static FieldInfo? EventSavedField;
    private static MethodInfo? RaiseSavingEmptyMethod;
    private static MethodInfo? RaiseSavedEmptyMethod;
    private static bool SaveEventsResolved;

    public void Init(IMobileFixRegistry registry)
    {
        Registry = registry;
        Monitor = registry.Monitor;
        PluginDir = NormalizePluginDataDir(registry.GetPluginDirectory(this), "SmartSaveBackup");
        Config = LoadConfig(PluginDir);

        // Crash-recovery safety: if a previous session died mid-QuickSave/Load while morning_hold existed,
        // restore the untouched morning save back to Saves/<Folder>/ immediately.
        RecoverInterruptedMorningHolds();

        if (!Config.Enabled)
        {
            Monitor.Log("[SmartSaveBackup] Disabled via config.json.");
            return;
        }

        ProvidesBuiltInQuickSave = true;
        registry.RegisterOnCorePatched(ApplyPatches);
        registry.RegisterOnGameUpdating(OnGameUpdating);
        registry.OnRenderedStep += OnRenderedStep;
        registry.OnLifecycleChanged += OnLifecycleChanged;
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt == AndroidLifecycleEvent.AppResume)
            Config = LoadConfig(PluginDir);
    }

    private static void ApplyPatches(Harmony _)
    {
        if (OptionsPagePatched && SaveWholeBackupPatched && EmergencyBackupPatched && SetGameModePatched && GameDrawPatched)
            return;

        PatchHarmony ??= Registry.CreateHarmony("SDWModFixes.SmartSaveBackup");
        Harmony harmony = PatchHarmony;
        List<string> missingFeatures = [];

        TryInstallPatch(
            ref OptionsPagePatched,
            "OptionsPage QuickSave UI",
            () => AccessTools.Constructor(typeof(OptionsPage), [
                typeof(int), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float)
            ]),
            target => harmony.Patch(
                original: target,
                postfix: new HarmonyMethod(typeof(SmartSaveBackup), nameof(Postfix_OptionsPage_Ctor))
            ),
            missingFeatures);

        TryInstallPatch(
            ref SaveWholeBackupPatched,
            "Game1.saveWholeBackup redirect",
            () => AccessTools.Method(typeof(Game1), nameof(Game1.saveWholeBackup)),
            target => harmony.Patch(
                original: target,
                prefix: new HarmonyMethod(typeof(SmartSaveBackup), nameof(Prefix_SaveWholeBackup))
            ),
            missingFeatures);

        TryInstallPatch(
            ref EmergencyBackupPatched,
            "Game1.emergencyBackup guard",
            () => AccessTools.Method(typeof(Game1), nameof(Game1.emergencyBackup)),
            target => harmony.Patch(
                original: target,
                prefix: new HarmonyMethod(typeof(SmartSaveBackup), nameof(Prefix_EmergencyBackup))
            ),
            missingFeatures);

        // Seamless QuickLoad guards: suppress TitleMenu creation & render black DrawLoadScreen ONLY while IsSilentQuickLoading is true.
        TryInstallPatch(
            ref SetGameModePatched,
            "Game1.setGameMode seamless QuickLoad guard",
            () => AccessTools.Method(typeof(Game1), nameof(Game1.setGameMode), [typeof(byte)]),
            target => harmony.Patch(
                original: target,
                prefix: new HarmonyMethod(typeof(SmartSaveBackup), nameof(Prefix_SetGameMode))
            ),
            missingFeatures);

        TryInstallPatch(
            ref GameDrawPatched,
            "Game1._draw black-screen QuickLoad overlay",
            () => AccessTools.Method(typeof(Game1), "_draw", [typeof(GameTime), typeof(RenderTarget2D)]),
            target => harmony.Patch(
                original: target,
                prefix: new HarmonyMethod(typeof(SmartSaveBackup), nameof(Prefix_Game1_Draw))
            ),
            missingFeatures);

        if (missingFeatures.Count == 0)
        {
            Monitor.Log("[SmartSaveBackup] Active: Isolated QuickSave slot, seamless black-screen QuickLoad & parchment toast enabled.");
        }
        else
        {
            Monitor.Log($"[SmartSaveBackup] Partially initialized; unavailable feature(s): {string.Join(", ", missingFeatures)}.", LogLevel.Warn);
        }
    }

    private static void TryInstallPatch(
        ref bool patchedFlag,
        string featureName,
        Func<MethodBase?> resolveTarget,
        Action<MethodBase> install,
        List<string> missingFeatures)
    {
        if (patchedFlag)
            return;

        try
        {
            MethodBase? target = resolveTarget();
            if (target is null)
            {
                missingFeatures.Add($"{featureName} (target not found)");
                return;
            }

            install(target);
            patchedFlag = true;
        }
        catch (Exception ex)
        {
            missingFeatures.Add($"{featureName} ({ex.Message})");
            Monitor.Log($"[SmartSaveBackup] Failed patching {featureName}: {ex}", LogLevel.Warn);
        }
    }

    private static bool OnGameUpdating(GameTime gameTime)
    {
        // 1. Step active incremental save cleanly (max 12ms/frame so Android UI never ANRs).
        if (ActiveSaveEnumerator is not null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                bool finished = false;
                while (sw.ElapsedMilliseconds < 12)
                {
                    if (!ActiveSaveEnumerator.MoveNext())
                    {
                        finished = true;
                        break;
                    }
                }

                if (finished)
                {
                    ActiveSaveEnumerator.Dispose();
                    ActiveSaveEnumerator = null;
                    FinishSavingEventIfNeeded();

                    if (ActiveSaveSnapshot is not null)
                    {
                        QuickSaveSnapshot snap = ActiveSaveSnapshot;
                        ActiveSaveSnapshot = null;

                        // Move freshly serialized mid-day files into our isolated QuickSave slot,
                        // then immediately restore the untouched morning save back to Saves/<Folder>/.
                        PublishQuickSave(snap);
                        if (!TryRestoreMorningHold(ref ActiveMorningHoldFolder))
                        {
                            ShowToast(ToastKind.Error, UiText.Pick("即时存档失败", "即時存檔失敗", "Quicksave failed"), UiText.Pick("未能恢复清晨主存档，请查看日志", "未能恢復清晨主存檔，請查看記錄", "Could not restore morning save. Check the log."), 3.5);
                            return true;
                        }

                        string timeText = FormatGameTime(snap.TimeOfDay);
                        ShowToast(ToastKind.Success, UiText.Pick("即时存档完成", "即時存檔完成", "Quicksave complete"), $"{timeText} · {snap.LocationDisplayName}", 2.8);
                        Monitor.Log($"[SmartSaveBackup] Isolated QuickSave completed: {snap.SaveFolderName} @ {snap.LocationName} ({snap.TileX},{snap.TileY}) {timeText} (morning save preserved).", LogLevel.Info);
                    }
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"[SmartSaveBackup] Incremental save failed: {ex}", LogLevel.Error);
                try { ActiveSaveEnumerator?.Dispose(); } catch { }
                ActiveSaveEnumerator = null;
                FinishSavingEventIfNeeded();
                ActiveSaveSnapshot = null;
                bool restored = TryRestoreMorningHold(ref ActiveMorningHoldFolder);
                ShowToast(ToastKind.Error, UiText.Pick("即时存档失败", "即時存檔失敗", "Quicksave failed"), restored ? UiText.Pick("主存档已恢复，请查看日志", "主存檔已恢復，請查看記錄", "Main save restored. Check the log.") : UiText.Pick("未能恢复清晨主存档，请查看日志", "未能恢復清晨主存檔，請查看記錄", "Could not restore morning save. Check the log."), 3.5);
            }

            return true;
        }

        // 1b. Hand off silent QuickLoad mask seamlessly as soon as native loadingMode (6) takes over (or safety timeout).
        if (IsSilentQuickLoading)
        {
            if (Game1.gameMode == Game1.loadingMode)
            {
                IsSilentQuickLoading = false;
            }
            else if ((Stopwatch.GetTimestamp() - SilentLoadStartTicks) / (double)Stopwatch.Frequency > 10.0)
            {
                IsSilentQuickLoading = false;
            }
        }

        // 2. Detect world load transitions.
        bool isWorldReady = Context.IsWorldReady;
        if (isWorldReady && !WasWorldReady)
        {
            WasWorldReady = true;
            IsSilentQuickLoading = false;

            // If this load came from explicit "读取即时存档", restore untouched morning save files on disk
            // and schedule mid-day state application (time, position, stamina, health).
            if (!TryRestoreMorningHold(ref PendingMorningRestoreFolder))
            {
                PendingExplicitLoadSnapshot = null;
                ShowToast(ToastKind.Error, UiText.Pick("读取即时存档失败", "讀取即時存檔失敗", "Could not load quicksave"), UiText.Pick("未能恢复清晨主存档，请查看日志", "未能恢復清晨主存檔，請查看記錄", "Could not restore morning save. Check the log."), 3.5);
                return false;
            }

            if (PendingExplicitLoadSnapshot is not null && !WaitingForWorldReload)
            {
                if (Game1.activeClickableMenu is TitleMenu)
                    Game1.exitActiveMenu();
                RestoreDelayTicks = 6; // Let SaveLoaded / DayStarted mod handlers settle cleanly
            }
            else if (Config.AutoClearQuickSaveOnNextDay)
            {
                // Normal world load or next-day sleep: clear stale QuickSave from a previous game day.
                PruneStaleQuickSaveForCurrentDay();
            }
        }
        else if (!isWorldReady && WasWorldReady)
        {
            WasWorldReady = false;
            WaitingForWorldReload = false;
            if (PendingExplicitLoadSnapshot is null)
                RestoreDelayTicks = 0;
        }

        if (!WaitingForWorldReload && PendingExplicitLoadSnapshot is not null && isWorldReady)
        {
            if (RestoreDelayTicks > 0)
            {
                RestoreDelayTicks--;
            }
            else
            {
                QuickSaveSnapshot snap = PendingExplicitLoadSnapshot;
                PendingExplicitLoadSnapshot = null;
                ApplySnapshotToWorld(snap);
            }
        }

        return false;
    }

    private static void Postfix_OptionsPage_Ctor(OptionsPage __instance, ref List<OptionsElement> ___options)
    {
        try
        {
            ActiveOptionsPage = new WeakReference<OptionsPage>(__instance);

            bool hasValidQuickSave = TryGetValidQuickSaveForCurrentDay(Constants.SaveFolderName, out QuickSaveSnapshot? existing)
                && existing is not null;
            string saveLabel = UiText.Pick("即时存档", "即時存檔", "Quicksave");
            string loadLabel = hasValidQuickSave
                ? string.Format(UiText.Pick("读取即时存档 ({0})", "讀取即時存檔 ({0})", "Load quicksave ({0})"), FormatGameTime(existing!.TimeOfDay))
                : UiText.Pick("读取即时存档 (暂无)", "讀取即時存檔 (目前沒有)", "Load quicksave (none)");

            OptionsButton btnSave = new(saveLabel, TriggerQuickSaveFromUi);
            OptionsButton btnLoad = new(loadLabel, TriggerLoadBackupFromUi) { enabled = hasValidQuickSave && Context.IsMainPlayer };

            // Remove vanilla "Swap to previous save" button since SmartSaveBackup manages isolated QuickSave & morning recovery cleanly
            string nativeSwapLabel = Game1.content.LoadString("Strings\\UI:swap_saves");
            if (!string.IsNullOrEmpty(nativeSwapLabel))
                ___options.RemoveAll(e => e is OptionsButton b && b.label.Equals(nativeSwapLabel, StringComparison.OrdinalIgnoreCase));

            string nativeBackupLabel = Game1.content.LoadString("Strings\\UI:save_backup");
            int nativeIdx = ___options.FindIndex(e => e is OptionsButton b && b.label.Equals(nativeBackupLabel, StringComparison.OrdinalIgnoreCase));
            if (nativeIdx >= 0)
            {
                ___options[nativeIdx] = btnSave;
                ___options.Insert(nativeIdx + 1, btnLoad);
            }
            else
            {
                int insertAt = Math.Min(1, ___options.Count);
                ___options.Insert(insertAt, btnSave);
                ___options.Insert(insertAt + 1, btnLoad);
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] OptionsPage button injection failed: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_SaveWholeBackup()
    {
        TriggerQuickSaveCore();
        return false;
    }

    private static bool Prefix_EmergencyBackup()
    {
        Monitor.Log("[SmartSaveBackup] Suppressed unsafe OnPause Game1.emergencyBackup().");
        return false;
    }

    private static bool Prefix_SetGameMode(byte __0)
    {
        if (!IsSilentQuickLoading || __0 != 0)
            return true;

        // Suppress instantiating TitleMenu during silent QuickLoad while keeping CleanupReturningToTitle intact.
        GameModeField?.SetValue(null, (byte)0);
        try { Game1.temporaryContent?.Unload(); } catch { }
        Game1.activeClickableMenu = null;
        return false;
    }

    private static bool Prefix_Game1_Draw(Game1 __instance, GameTime __0, RenderTarget2D __1)
    {
        if (!IsSilentQuickLoading)
            return true;

        if (Game1.gameMode == Game1.loadingMode)
        {
            IsSilentQuickLoading = false;
            return true;
        }

        try
        {
            if (__1 is not null)
                __instance.GraphicsDevice.SetRenderTarget(__1);
            Game1.bgColor = Color.Black;
            if (DrawLoadScreenMethod is not null)
            {
                DrawLoadScreenMethod.Invoke(__instance, [__0, __1]);
                return false;
            }
        }
        catch
        {
            // Fallback to plain black clear
        }

        try { __instance.GraphicsDevice.Clear(Color.Black); } catch { }
        return false;
    }

    private static void TriggerQuickSaveFromUi()
    {
        CloseOptionsMenuIfOpen();
        TriggerQuickSaveCore();
    }

    public static void TriggerQuickSaveCore()
    {
        if (ActiveSaveSnapshot is not null || ActiveSaveEnumerator is not null
            || SaveGame.saveInProgress || PendingExplicitLoadSnapshot is not null)
        {
            ShowToast(ToastKind.Saving, UiText.Pick("正在即时存档", "正在即時存檔", "Saving…"), UiText.Pick("请稍候片刻…", "請稍候片刻…", "Please wait…"), 2.0);
            return;
        }

        if (!Context.IsWorldReady || !Context.IsMainPlayer)
        {
            ShowToast(ToastKind.Error, UiText.Pick("无法即时存档", "無法即時存檔", "Cannot quicksave"), UiText.Pick("仅单人或房主在游戏内可用", "僅單人或房主在遊戲內可用", "Only available in single-player or as host"), 2.8);
            return;
        }

        if (Game1.eventUp || Game1.CurrentEvent is not null || Game1.currentMinigame is not null || Game1.currentLocation is null)
        {
            ShowToast(ToastKind.Error, UiText.Pick("当前暂不可存档", "目前暫不可存檔", "Cannot save now"), UiText.Pick("剧情或小游戏期间无法即时存档", "劇情或小遊戲期間無法即時存檔", "Unavailable during events and minigames"), 2.8);
            return;
        }

        string? folderName = Constants.SaveFolderName;
        if (string.IsNullOrWhiteSpace(folderName))
        {
            ShowToast(ToastKind.Error, UiText.Pick("无法即时存档", "無法即時存檔", "Cannot quicksave"), UiText.Pick("未检测到当前存档目录", "未偵測到目前存檔目錄", "Save folder not found"), 2.8);
            return;
        }

        try
        {
            // Step 1: Preserve the untouched morning save BEFORE SaveGame.Save touches Saves/<Folder>/.
            if (!TryRestoreMorningHold(ref ActiveMorningHoldFolder)
                || !TryRestoreMorningHold(ref PendingMorningRestoreFolder)
                || !PreserveMorningSaveToHold(folderName))
            {
                ShowToast(ToastKind.Error, UiText.Pick("即时存档已取消", "即時存檔已取消", "Quicksave canceled"), UiText.Pick("未能安全保留清晨主存档", "未能安全保留清晨主存檔", "Could not preserve the morning save"), 3.0);
                return;
            }
            ActiveMorningHoldFolder = folderName;

            if (Config.KeepRollingMorningCopy)
                TryCopyRollingSaveBackup(folderName);

            Farmer player = Game1.player;
            Point tile = player.TilePoint;
            string locName = Game1.currentLocation.NameOrUniqueName ?? Game1.currentLocation.Name ?? "FarmHouse";
            string locDisplay = Game1.currentLocation.DisplayName;
            if (string.IsNullOrWhiteSpace(locDisplay))
                locDisplay = locName;

            ActiveSaveSnapshot = new QuickSaveSnapshot
            {
                SchemaVersion = 2,
                SaveFolderName = folderName,
                LocationName = locName,
                LocationDisplayName = locDisplay,
                TileX = tile.X,
                TileY = tile.Y,
                FacingDirection = player.FacingDirection,
                TimeOfDay = Game1.timeOfDay,
                Stamina = player.Stamina,
                Health = player.health,
                DayOfMonth = Game1.dayOfMonth,
                Season = Game1.currentSeason ?? "spring",
                Year = Game1.year,
                SavedAtUtc = DateTime.UtcNow
            };

            Game1.playSound("bigSelect");
            ShowToast(ToastKind.Saving, UiText.Pick("正在即时存档", "正在即時存檔", "Saving…"), $"{FormatGameTime(Game1.timeOfDay)} · {locDisplay}", 15.0);

            RaiseSmapiSaveEvent(isBeforeSave: true);
            SavingEventRaised = true;
            StashTransientModEntities();
            ActiveSaveEnumerator = SaveGame.Save(wholeBackup: false, emergencyBackup: false);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Failed to start QuickSave: {ex}", LogLevel.Error);
            ActiveSaveEnumerator = null;
            FinishSavingEventIfNeeded();
            ActiveSaveSnapshot = null;
            bool restored = TryRestoreMorningHold(ref ActiveMorningHoldFolder);
            ShowToast(ToastKind.Error, UiText.Pick("即时存档失败", "即時存檔失敗", "Quicksave failed"), restored ? UiText.Pick("请查看日志", "請查看記錄", "Check the log") : UiText.Pick("未能恢复清晨主存档，请查看日志", "未能恢復清晨主存檔，請查看記錄", "Could not restore morning save. Check the log."), 3.2);
        }
    }

    private static void TriggerLoadBackupFromUi()
    {
        string? folderName = Constants.SaveFolderName;
        if (string.IsNullOrWhiteSpace(folderName)
            || !TryGetValidQuickSaveForCurrentDay(folderName, out QuickSaveSnapshot? snap)
            || snap is null)
        {
            ShowToast(ToastKind.Error, UiText.Pick("暂无可用即时存档", "目前沒有可用即時存檔", "No quicksave available"), UiText.Pick("请先点击「即时存档」创建当日备份点", "請先點選「即時存檔」建立當日備份點", "Use Quicksave to create a restore point today"), 2.8);
            return;
        }

        if (!Context.IsMainPlayer || SaveGame.saveInProgress || ActiveSaveSnapshot is not null
            || ActiveSaveEnumerator is not null || PendingExplicitLoadSnapshot is not null)
        {
            ShowToast(ToastKind.Error, UiText.Pick("当前无法读取", "目前無法讀取", "Cannot load now"), UiText.Pick("请等待当前操作完成后再试", "請等待目前操作完成後再試", "Wait for the current operation to finish"), 2.5);
            return;
        }

        try
        {
            // Preserve untouched morning save, swap isolated QuickSave XML into Saves/<Folder>/ temporarily,
            // load it, and immediately restore the untouched morning save once WorldReady fires.
            if (!TryRestoreMorningHold(ref ActiveMorningHoldFolder)
                || !TryRestoreMorningHold(ref PendingMorningRestoreFolder)
                || !PreserveMorningSaveToHold(folderName))
            {
                ShowToast(ToastKind.Error, UiText.Pick("读取失败", "讀取失敗", "Load failed"), UiText.Pick("未能安全保留清晨主存档", "未能安全保留清晨主存檔", "Could not preserve the morning save"), 3.0);
                return;
            }

            PendingMorningRestoreFolder = folderName;
            string savesSlotDir = Path.Combine(Constants.SavesPath, folderName);
            ReplaceSaveFiles(GetQuickSavePayloadDir(snap), savesSlotDir, folderName, includeOld: false, preserveOtherFiles: true);

            PendingExplicitLoadSnapshot = snap;
            WaitingForWorldReload = true;
            IsSilentQuickLoading = true;
            SilentLoadStartTicks = Stopwatch.GetTimestamp();

            CloseOptionsMenuIfOpen();
            Game1.playSound("bigSelect");
            Game1.bgColor = Color.Black;
            try
            {
                Game1.loadingMessage = Game1.content.LoadString("Strings\\StringsFromCSFiles:SaveGame.cs.4690");
            }
            catch
            {
                Game1.loadingMessage = UiText.Pick("正在加载", "正在載入", "Loading…");
            }

            Monitor.Log($"[SmartSaveBackup] Explicitly loading isolated QuickSave '{folderName}' via seamless silent reload ({FormatGameTime(snap.TimeOfDay)} @ {snap.LocationName}).", LogLevel.Info);

            // ExitToTitle runs full CleanupReturningToTitle / ResetGameStateOnTitleScreen while our
            // IsSilentQuickLoading guards suppress TitleMenu instantiation and draw native black DrawLoadScreen seamlessly.
            string targetFolder = folderName;
            Game1.ExitToTitle(() =>
            {
                SaveGame.Load(targetFolder);
                Game1.exitActiveMenu();
            });
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Failed to load QuickSave: {ex}", LogLevel.Error);
            PendingExplicitLoadSnapshot = null;
            WaitingForWorldReload = false;
            IsSilentQuickLoading = false;
            bool restored = TryRestoreMorningHold(ref PendingMorningRestoreFolder);
            ShowToast(ToastKind.Error, UiText.Pick("读取即时存档失败", "讀取即時存檔失敗", "Could not load quicksave"), restored ? UiText.Pick("请查看日志", "請查看記錄", "Check the log") : UiText.Pick("未能恢复清晨主存档，请查看日志", "未能恢復清晨主存檔，請查看記錄", "Could not restore morning save. Check the log."), 3.2);
        }
    }

    private static void ApplySnapshotToWorld(QuickSaveSnapshot snap)
    {
        try
        {
            Game1.timeOfDay = Math.Clamp(snap.TimeOfDay, 600, 2550);
            Game1.pauseTime = 0f;
            Game1.fadeToBlack = false;
            Game1.globalFade = false;

            if (Game1.player is not null)
            {
                Game1.player.isInBed.Value = false;
                Game1.player.completelyStopAnimatingOrDoingAction();
                Game1.player.canMove = true;
                Game1.player.forceCanMove();
                Game1.displayFarmer = true;
                Game1.player.Stamina = Math.Clamp(snap.Stamina, 0f, Game1.player.MaxStamina);
                Game1.player.health = Math.Clamp(snap.Health, 1, Game1.player.maxHealth);
            }

            if (!string.IsNullOrWhiteSpace(snap.LocationName) && Game1.getLocationFromName(snap.LocationName) is not null)
            {
                string? currentLocName = Game1.currentLocation?.NameOrUniqueName ?? Game1.currentLocation?.Name;
                if (string.Equals(currentLocName, snap.LocationName, StringComparison.OrdinalIgnoreCase) && Game1.player is not null)
                {
                    Game1.player.Position = new Vector2(snap.TileX * 64f, snap.TileY * 64f);
                    Game1.player.faceDirection(snap.FacingDirection);
                    Game1.currentLocation?.tapToMove?.Reset();
                }
                else
                {
                    Game1.warpFarmer(snap.LocationName, snap.TileX, snap.TileY, snap.FacingDirection);
                }
            }

            string timeText = FormatGameTime(snap.TimeOfDay);
            string locDisplay = string.IsNullOrWhiteSpace(snap.LocationDisplayName) ? snap.LocationName : snap.LocationDisplayName;
            ShowToast(ToastKind.Success, UiText.Pick("已读取即时存档", "已讀取即時存檔", "Quicksave loaded"), $"{timeText} · {locDisplay}", 3.0);
            Monitor.Log($"[SmartSaveBackup] Restored explicit QuickSave state: {snap.LocationName} ({snap.TileX},{snap.TileY}) @ {timeText}.", LogLevel.Info);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Failed to apply snapshot state: {ex}", LogLevel.Error);
        }
    }

    // ---- Native Stardew Parchment Toast Renderer ----

    private static void OnRenderedStep(MobileRenderStep step)
    {
        if (step != MobileRenderStep.Overlays || !Config.ShowParchmentToast || CurrentToastKind == ToastKind.None)
            return;

        double elapsed = (Stopwatch.GetTimestamp() - ToastStartTicks) / (double)Stopwatch.Frequency;
        if (CurrentToastKind != ToastKind.Saving && elapsed >= ToastDurationSec)
        {
            CurrentToastKind = ToastKind.None;
            return;
        }

        SpriteBatch? sb = Game1.spriteBatch;
        SpriteFont? font = Game1.smallFont;
        int uiW = Game1.uiViewport.Width;
        int uiH = Game1.uiViewport.Height;
        if (sb is null || font is null || uiW <= 0 || uiH <= 0)
            return;

        try
        {
            float alpha = 1f;
            float slideOffsetY = 0f;
            const double fadeInSec = 0.18;
            const double fadeOutSec = 0.42;
            if (elapsed < fadeInSec)
            {
                float t = (float)(elapsed / fadeInSec);
                alpha = t;
                slideOffsetY = (1f - t) * 18f;
            }
            else if (CurrentToastKind != ToastKind.Saving && elapsed > ToastDurationSec - fadeOutSec)
            {
                float t = (float)Math.Clamp((ToastDurationSec - elapsed) / fadeOutSec, 0.0, 1.0);
                alpha = t;
                slideOffsetY = (1f - t) * 10f;
            }

            string title = CurrentToastTitle;
            if (CurrentToastKind == ToastKind.Saving)
            {
                int dots = ((int)(elapsed * 3.0) % 3) + 1;
                title = CurrentToastTitle + new string('.', dots);
            }

            string subtitle = CurrentToastSubtitle;
            const float titleScale = 1.0f;
            const float subScale = 0.80f;

            Vector2 titleSize = SafeMeasure(font, title) * titleScale;
            Vector2 subSize = string.IsNullOrEmpty(subtitle) ? Vector2.Zero : SafeMeasure(font, subtitle) * subScale;

            int iconColW = 58;
            int padX = 24;
            int padY = 18;
            int textW = (int)MathF.Ceiling(MathF.Max(titleSize.X, subSize.X));
            int textH = (int)MathF.Ceiling(titleSize.Y + (subSize.Y > 0 ? subSize.Y + 4f : 0f));

            int boxW = Math.Clamp(padX * 2 + iconColW + textW + 14, 285, Math.Max(300, uiW - 180));
            int boxH = Math.Max(92, padY * 2 + textH + 8);

            // Position cleanly at bottom-left, clear of vertical mobile toolbar.
            int x = Math.Clamp((int)(uiW * 0.11f), 96, Math.Max(96, uiW - boxW - 24));
            int y = (int)(uiH - boxH - 26 + slideOffsetY);

            // Authentic Stardew Valley wooden parchment box
            IClickableMenu.drawTextureBox(
                sb,
                Game1.menuTexture,
                new Rectangle(0, 256, 60, 60),
                x, y, boxW, boxH,
                Color.White * alpha,
                scale: 1f,
                drawShadow: true
            );

            // Left status icon from Game1.mouseCursors
            Vector2 iconCenter = new(x + padX + 20, y + boxH * 0.5f);
            if (CurrentToastKind == ToastKind.Saving)
            {
                // Stardew golden clock icon with gentle pulse rotation
                float rot = MathF.Sin((float)elapsed * 5f) * 0.18f;
                sb.Draw(
                    Game1.mouseCursors,
                    iconCenter,
                    new Rectangle(434, 475, 9, 9),
                    Color.White * alpha,
                    rot,
                    new Vector2(4.5f, 4.5f),
                    4.2f,
                    SpriteEffects.None,
                    1f
                );
            }
            else if (CurrentToastKind == ToastKind.Success)
            {
                // Stardew stardrop/star icon
                sb.Draw(
                    Game1.mouseCursors,
                    iconCenter,
                    new Rectangle(346, 392, 8, 8),
                    Color.White * alpha,
                    0f,
                    new Vector2(4f, 4f),
                    4.5f,
                    SpriteEffects.None,
                    1f
                );
            }
            else if (CurrentToastKind == ToastKind.Error)
            {
                // Stardew red X icon
                sb.Draw(
                    Game1.mouseCursors,
                    iconCenter,
                    new Rectangle(268, 470, 16, 16),
                    Color.White * alpha,
                    0f,
                    new Vector2(8f, 8f),
                    2.5f,
                    SpriteEffects.None,
                    1f
                );
            }

            // Title + Subtitle in Stardew ink color
            float textX = x + padX + iconColW;
            float textTop = y + (boxH - textH) * 0.5f;
            Color titleColor = CurrentToastKind == ToastKind.Error ? new Color(165, 36, 36) : Game1.textColor;
            Color subColor = new Color(110, 74, 48);

            if (CanRender(font, title))
            {
                sb.DrawString(font, title, new Vector2(textX + 1f, textTop + 1f), Color.White * (0.45f * alpha), 0f, Vector2.Zero, titleScale, SpriteEffects.None, 1f);
                sb.DrawString(font, title, new Vector2(textX, textTop), titleColor * alpha, 0f, Vector2.Zero, titleScale, SpriteEffects.None, 1f);
            }

            if (!string.IsNullOrEmpty(subtitle) && CanRender(font, subtitle))
            {
                sb.DrawString(font, subtitle, new Vector2(textX, textTop + titleSize.Y + 4f), subColor * alpha, 0f, Vector2.Zero, subScale, SpriteEffects.None, 1f);
            }
        }
        catch
        {
            // Never disrupt game render loop
        }
    }

    private static void ShowToast(ToastKind kind, string title, string subtitle, double durationSec)
    {
        CurrentToastKind = kind;
        CurrentToastTitle = title;
        CurrentToastSubtitle = subtitle;
        ToastStartTicks = Stopwatch.GetTimestamp();
        ToastDurationSec = durationSec;
    }

    // ---- Isolated QuickSave Storage & Morning Preservation ----

    private static string GetBaseDataDir()
    {
        return !string.IsNullOrWhiteSpace(PluginDir)
            ? PluginDir
            : Path.Combine(Constants.SavesPath, "..", "ModFixes", "SmartSaveBackup");
    }

    private static string GetQuickSaveDir(string saveFolderName)
        => Path.Combine(GetBaseDataDir(), "quicksaves", saveFolderName);

    private static string GetMorningHoldDir(string saveFolderName)
        => Path.Combine(GetBaseDataDir(), "morning_hold", saveFolderName);

    private static string GetQuickSavePayloadDir(QuickSaveSnapshot snapshot)
    {
        string slotDir = GetQuickSaveDir(snapshot.SaveFolderName);
        if (snapshot.PayloadGeneration is null)
            return slotDir;
        if (!Guid.TryParseExact(snapshot.PayloadGeneration, "N", out Guid generation))
            throw new InvalidDataException("Invalid QuickSave payload generation.");
        return Path.Combine(slotDir, $"payload-{generation:N}");
    }

    private static bool PreserveMorningSaveToHold(string saveFolderName)
    {
        string holdDir = GetMorningHoldDir(saveFolderName);
        string stage = Path.Combine(Path.GetDirectoryName(holdDir)!, $".stage-{Guid.NewGuid():N}");
        try
        {
            if (Directory.Exists(holdDir) && !RestoreMorningHold(saveFolderName))
                return false;

            string savesSlotDir = Path.Combine(Constants.SavesPath, saveFolderName);
            CopySaveFiles(savesSlotDir, stage, saveFolderName, includeOld: true);
            Directory.Move(stage, holdDir);
            return true;
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Failed preserving morning save: {ex.Message}", LogLevel.Error);
            return false;
        }
        finally
        {
            TryDeleteDirectory(stage);
        }
    }

    private static void PublishQuickSave(QuickSaveSnapshot snapshot)
    {
        string folderName = snapshot.SaveFolderName;
        string slotDir = GetQuickSaveDir(folderName);
        snapshot.PayloadGeneration = Guid.NewGuid().ToString("N");
        string payloadDir = GetQuickSavePayloadDir(snapshot);
        string tempSnapshot = Path.Combine(slotDir, $".snapshot-{snapshot.PayloadGeneration}.tmp");
        try
        {
            CopySaveFiles(Path.Combine(Constants.SavesPath, folderName), payloadDir, folderName, includeOld: false);
            using (var file = new FileStream(tempSnapshot, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, snapshot, JsonOptions);
                file.Flush(flushToDisk: true);
            }

            File.Move(tempSnapshot, Path.Combine(slotDir, "snapshot.json"), overwrite: true);
        }
        catch
        {
            TryDeleteDirectory(payloadDir);
            throw;
        }
        finally
        {
            try { File.Delete(tempSnapshot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Monitor.Log($"[SmartSaveBackup] Could not clean up '{tempSnapshot}': {ex.Message}", LogLevel.Warn);
            }
        }

        try
        {
            foreach (string directory in Directory.EnumerateDirectories(slotDir, "payload-*"))
            {
                if (directory != payloadDir)
                    TryDeleteDirectory(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Monitor.Log($"[SmartSaveBackup] Could not clean up older QuickSave payloads: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool TryRestoreMorningHold(ref string? saveFolderName)
    {
        if (saveFolderName is null)
            return true;
        if (!RestoreMorningHold(saveFolderName))
            return false;

        saveFolderName = null;
        return true;
    }

    private static bool RestoreMorningHold(string saveFolderName)
    {
        string holdDir = GetMorningHoldDir(saveFolderName);
        try
        {
            string savesSlotDir = Path.Combine(Constants.SavesPath, saveFolderName);
            ReplaceSaveFiles(holdDir, savesSlotDir, saveFolderName, includeOld: true, preserveOtherFiles: true);

            string completed = Path.Combine(Path.GetDirectoryName(holdDir)!, $".completed-{Guid.NewGuid():N}");
            Directory.Move(holdDir, completed);
            TryDeleteDirectory(completed);
            return true;
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Failed restoring preserved morning save '{saveFolderName}': {ex.Message}", LogLevel.Error);
            return false;
        }
    }

    private static void RecoverInterruptedMorningHolds()
    {
        try
        {
            string holdRoot = Path.Combine(GetBaseDataDir(), "morning_hold");
            if (!Directory.Exists(holdRoot))
                return;

            foreach (string directory in Directory.GetDirectories(holdRoot))
            {
                string folderName = Path.GetFileName(directory);
                if (folderName.StartsWith(".stage-", StringComparison.Ordinal) || folderName.StartsWith(".completed-", StringComparison.Ordinal))
                {
                    TryDeleteDirectory(directory);
                    continue;
                }

                Monitor.Log($"[SmartSaveBackup] Recovering interrupted morning save hold for '{folderName}'.", LogLevel.Warn);
                RestoreMorningHold(folderName);
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Morning hold recovery check warning: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void ValidateSaveFiles(string directory, string folderName)
    {
        foreach (string name in new[] { folderName, "SaveGameInfo" })
        {
            var file = new FileInfo(Path.Combine(directory, name));
            if (!file.Exists || file.Length == 0)
                throw new InvalidDataException($"Missing or empty save file '{file.FullName}'.");
        }
    }

    private static void CopySaveFiles(string source, string destination, string folderName, bool includeOld)
    {
        ValidateSaveFiles(source, folderName);
        Directory.CreateDirectory(destination);
        string[] names = includeOld ? [folderName, "SaveGameInfo", folderName + "_old", "SaveGameInfo_old"] : [folderName, "SaveGameInfo"];

        foreach (string name in names)
        {
            string sourceFile = Path.Combine(source, name);
            string targetFile = Path.Combine(destination, name);
            if (name.EndsWith("_old", StringComparison.Ordinal) && !File.Exists(sourceFile))
            {
                File.Delete(targetFile);
                continue;
            }

            using var input = File.OpenRead(sourceFile);
            using var output = new FileStream(targetFile, FileMode.Create, FileAccess.Write);
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
    }

    private static void ReplaceSaveFiles(string source, string liveSlot, string folderName, bool includeOld, bool preserveOtherFiles)
    {
        ValidateSaveFiles(source, folderName);
        string workDir = Path.Combine(Path.GetDirectoryName(liveSlot)!, ".smart-save-restore", folderName);
        string backup = Path.Combine(workDir, "previous");
        string stage = Path.Combine(workDir, "staged");

        // Recover the previous slot before constructing a new replacement after an interruption.
        if (Directory.Exists(backup) && !Directory.Exists(liveSlot))
            Directory.Move(backup, liveSlot);
        if (Directory.Exists(workDir))
            Directory.Delete(workDir, recursive: true);

        try
        {
            if (preserveOtherFiles && Directory.Exists(liveSlot))
            {
                string[] replacedNames = includeOld
                    ? [folderName, "SaveGameInfo", folderName + "_old", "SaveGameInfo_old"]
                    : [folderName, "SaveGameInfo"];
                CopyDirectory(liveSlot, stage, replacedNames);
            }
            CopySaveFiles(source, stage, folderName, includeOld);

            bool hadLiveSlot = Directory.Exists(liveSlot);
            if (hadLiveSlot)
                Directory.Move(liveSlot, backup);

            try
            {
                Directory.Move(stage, liveSlot);
            }
            catch
            {
                if (hadLiveSlot)
                    Directory.Move(backup, liveSlot);
                throw;
            }

            TryDeleteDirectory(backup);
        }
        finally
        {
            TryDeleteDirectory(stage);
        }
    }

    private static void CopyDirectory(string source, string destination, string[]? excludedNames = null)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            string name = Path.GetFileName(file);
            if (excludedNames?.Contains(name, StringComparer.Ordinal) != true)
                File.Copy(file, Path.Combine(destination, name));
        }

        foreach (string child in Directory.EnumerateDirectories(source))
            CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Monitor.Log($"[SmartSaveBackup] Could not clean up '{path}': {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool TryGetValidQuickSaveForCurrentDay(string? saveFolderName, out QuickSaveSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(saveFolderName))
            return false;

        try
        {
            string qsDir = GetQuickSaveDir(saveFolderName);
            string snapPath = Path.Combine(qsDir, "snapshot.json");
            if (!File.Exists(snapPath))
                return false;

            QuickSaveSnapshot? loaded = JsonSerializer.Deserialize<QuickSaveSnapshot>(File.ReadAllText(snapPath), JsonOptions);
            if (loaded is null || !string.Equals(loaded.SaveFolderName, saveFolderName, StringComparison.Ordinal))
                return false;

            ValidateSaveFiles(GetQuickSavePayloadDir(loaded), saveFolderName);
            if (Context.IsWorldReady
                && (loaded.Year != Game1.year
                    || loaded.DayOfMonth != Game1.dayOfMonth
                    || !string.Equals(loaded.Season, Game1.currentSeason, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            snapshot = loaded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void PruneStaleQuickSaveForCurrentDay()
    {
        string? folderName = Constants.SaveFolderName;
        if (string.IsNullOrWhiteSpace(folderName))
            return;

        try
        {
            string qsDir = GetQuickSaveDir(folderName);
            string snapPath = Path.Combine(qsDir, "snapshot.json");
            if (!File.Exists(snapPath))
                return;

            QuickSaveSnapshot? loaded = JsonSerializer.Deserialize<QuickSaveSnapshot>(File.ReadAllText(snapPath), JsonOptions);
            if (loaded is null)
                return;

            bool sameDay = loaded.Year == Game1.year
                && loaded.DayOfMonth == Game1.dayOfMonth
                && string.Equals(loaded.Season, Game1.currentSeason, StringComparison.OrdinalIgnoreCase);

            if (!sameDay)
            {
                Directory.Delete(qsDir, recursive: true);
                Monitor.Log($"[SmartSaveBackup] Cleared previous-day QuickSave for '{folderName}' ({loaded.Season} {loaded.DayOfMonth} Y{loaded.Year}).");
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private static void TryCopyRollingSaveBackup(string saveFolderName)
    {
        try
        {
            string srcDir = Path.Combine(Constants.SavesPath, saveFolderName);
            if (!Directory.Exists(srcDir))
                return;

            string dstDir = Path.Combine(GetBaseDataDir(), "rolling", saveFolderName);
            ReplaceSaveFiles(srcDir, dstDir, saveFolderName, includeOld: false, preserveOtherFiles: false);
        }
        catch
        {
            // best-effort rolling backup
        }
    }

    private static void CloseOptionsMenuIfOpen()
    {
        if (ActiveOptionsPage is not null && ActiveOptionsPage.TryGetTarget(out OptionsPage? page))
        {
            try
            {
                if (OptionsPageCloseMethod is not null)
                    OptionsPageCloseMethod.Invoke(page, null);
                else
                    Game1.exitActiveMenu();
            }
            catch
            {
                Game1.exitActiveMenu();
            }
        }
        else if (Game1.activeClickableMenu is not null)
        {
            Game1.exitActiveMenu();
        }
    }

    // ---- SMAPI Saving/Saved Event Bridge & Transient Mod Entity Stash ----

    private static void FinishSavingEventIfNeeded()
    {
        RestoreTransientModEntities();

        if (!SavingEventRaised)
            return;

        SavingEventRaised = false;
        RaiseSmapiSaveEvent(isBeforeSave: false);
    }

    private static bool IsXmlSerializableEntityType(Type type)
    {
        if (type.Assembly == typeof(Game1).Assembly)
            return true;

        if (!type.IsPublic && !type.IsNestedPublic)
            return false;

        return type.GetCustomAttribute<XmlTypeAttribute>(inherit: false) is not null;
    }

    private static void StashTransientModEntities()
    {
        StashedObjects.Clear();
        StashedCharacters.Clear();
        StashedTerrainFeatures.Clear();
        StashedLargeTerrainFeatures.Clear();
        StashedResourceClumps.Clear();
        StashedFurniture.Clear();
        StashedLocationWeather.Clear();

        try
        {
            Utility.ForEachLocation(loc =>
            {
                if (loc is null)
                    return true;

                List<Vector2>? removeObjKeys = null;
                foreach (KeyValuePair<Vector2, StardewValley.Object> kvp in loc.objects.Pairs)
                {
                    if (kvp.Value is not null && !IsXmlSerializableEntityType(kvp.Value.GetType()))
                    {
                        StashedObjects.Add((loc, kvp.Key, kvp.Value));
                        (removeObjKeys ??= []).Add(kvp.Key);
                    }
                }
                if (removeObjKeys is not null)
                {
                    for (int i = 0; i < removeObjKeys.Count; i++)
                        loc.objects.Remove(removeObjKeys[i]);
                }

                List<Vector2>? removeTerrainKeys = null;
                foreach (KeyValuePair<Vector2, TerrainFeature> kvp in loc.terrainFeatures.Pairs)
                {
                    if (kvp.Value is not null && !IsXmlSerializableEntityType(kvp.Value.GetType()))
                    {
                        StashedTerrainFeatures.Add((loc, kvp.Key, kvp.Value));
                        (removeTerrainKeys ??= []).Add(kvp.Key);
                    }
                }
                if (removeTerrainKeys is not null)
                {
                    for (int i = 0; i < removeTerrainKeys.Count; i++)
                        loc.terrainFeatures.Remove(removeTerrainKeys[i]);
                }

                for (int i = loc.largeTerrainFeatures.Count - 1; i >= 0; i--)
                {
                    LargeTerrainFeature? ltf = loc.largeTerrainFeatures[i];
                    if (ltf is not null && !IsXmlSerializableEntityType(ltf.GetType()))
                    {
                        StashedLargeTerrainFeatures.Add((loc, ltf));
                        loc.largeTerrainFeatures.RemoveAt(i);
                    }
                }

                for (int i = loc.resourceClumps.Count - 1; i >= 0; i--)
                {
                    ResourceClump? rc = loc.resourceClumps[i];
                    if (rc is not null && !IsXmlSerializableEntityType(rc.GetType()))
                    {
                        StashedResourceClumps.Add((loc, rc));
                        loc.resourceClumps.RemoveAt(i);
                    }
                }

                for (int i = loc.furniture.Count - 1; i >= 0; i--)
                {
                    Furniture? f = loc.furniture[i];
                    if (f is not null && !IsXmlSerializableEntityType(f.GetType()))
                    {
                        StashedFurniture.Add((loc, f));
                        loc.furniture.RemoveAt(i);
                    }
                }

                for (int i = loc.characters.Count - 1; i >= 0; i--)
                {
                    NPC? npc = loc.characters[i];
                    if (npc is not null && !IsXmlSerializableEntityType(npc.GetType()))
                    {
                        StashedCharacters.Add((loc, npc));
                        loc.characters.RemoveAt(i);
                    }
                }

                return true;
            });

            var locationWeather = Game1.netWorldState?.Value?.LocationWeather;
            if (locationWeather is not null)
            {
                List<string>? removeWeatherKeys = null;
                foreach (string key in locationWeather.Keys)
                {
                    if (locationWeather.TryGetValue(key, out LocationWeather? weather)
                        && weather is not null
                        && !IsXmlSerializableEntityType(weather.GetType()))
                    {
                        StashedLocationWeather.Add((key, weather));
                        (removeWeatherKeys ??= []).Add(key);
                    }
                }
                if (removeWeatherKeys is not null)
                {
                    for (int i = 0; i < removeWeatherKeys.Count; i++)
                        locationWeather.Remove(removeWeatherKeys[i]);
                }
            }

            int total = StashedObjects.Count + StashedTerrainFeatures.Count + StashedLargeTerrainFeatures.Count
                + StashedResourceClumps.Count + StashedFurniture.Count + StashedCharacters.Count
                + StashedLocationWeather.Count;
            if (total > 0)
            {
                Monitor.Log(
                    $"[SmartSaveBackup] Temporarily stashed {total} transient mod entities " +
                    $"(obj={StashedObjects.Count}, terrain={StashedTerrainFeatures.Count}, large={StashedLargeTerrainFeatures.Count}, " +
                    $"clump={StashedResourceClumps.Count}, furn={StashedFurniture.Count}, npc={StashedCharacters.Count}, weather={StashedLocationWeather.Count}) during QuickSave."
                );
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Warning stashing transient mod entities: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void RestoreTransientModEntities()
    {
        if (StashedObjects.Count == 0
            && StashedTerrainFeatures.Count == 0
            && StashedLargeTerrainFeatures.Count == 0
            && StashedResourceClumps.Count == 0
            && StashedFurniture.Count == 0
            && StashedCharacters.Count == 0
            && StashedLocationWeather.Count == 0)
            return;

        try
        {
            for (int i = 0; i < StashedObjects.Count; i++)
            {
                (GameLocation loc, Vector2 tile, StardewValley.Object obj) = StashedObjects[i];
                if (!loc.objects.ContainsKey(tile))
                    loc.objects[tile] = obj;
            }

            for (int i = 0; i < StashedTerrainFeatures.Count; i++)
            {
                (GameLocation loc, Vector2 tile, TerrainFeature tf) = StashedTerrainFeatures[i];
                if (!loc.terrainFeatures.ContainsKey(tile))
                    loc.terrainFeatures[tile] = tf;
            }

            for (int i = 0; i < StashedLargeTerrainFeatures.Count; i++)
            {
                (GameLocation loc, LargeTerrainFeature ltf) = StashedLargeTerrainFeatures[i];
                if (!loc.largeTerrainFeatures.Contains(ltf))
                    loc.largeTerrainFeatures.Add(ltf);
            }

            for (int i = 0; i < StashedResourceClumps.Count; i++)
            {
                (GameLocation loc, ResourceClump rc) = StashedResourceClumps[i];
                if (!loc.resourceClumps.Contains(rc))
                    loc.resourceClumps.Add(rc);
            }

            for (int i = 0; i < StashedFurniture.Count; i++)
            {
                (GameLocation loc, Furniture f) = StashedFurniture[i];
                if (!loc.furniture.Contains(f))
                    loc.furniture.Add(f);
            }

            for (int i = 0; i < StashedCharacters.Count; i++)
            {
                (GameLocation loc, NPC npc) = StashedCharacters[i];
                if (!loc.characters.Contains(npc))
                    loc.characters.Add(npc);
            }

            var locationWeather = Game1.netWorldState?.Value?.LocationWeather;
            if (locationWeather is not null)
            {
                for (int i = 0; i < StashedLocationWeather.Count; i++)
                {
                    (string key, LocationWeather weather) = StashedLocationWeather[i];
                    if (!locationWeather.ContainsKey(key))
                        locationWeather[key] = weather;
                }
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Warning restoring transient mod entities: {ex.Message}", LogLevel.Warn);
        }
        finally
        {
            StashedObjects.Clear();
            StashedTerrainFeatures.Clear();
            StashedLargeTerrainFeatures.Clear();
            StashedResourceClumps.Clear();
            StashedFurniture.Clear();
            StashedCharacters.Clear();
            StashedLocationWeather.Clear();
        }
    }

    private static void RaiseSmapiSaveEvent(bool isBeforeSave)
    {
        try
        {
            if (!SaveEventsResolved)
            {
                SaveEventsResolved = true;
                Type? sCoreType = typeof(IMobileFixRegistry).Assembly.GetType("StardewModdingAPI.Framework.SCore");
                if (sCoreType is not null)
                {
                    SCoreInstanceProp = AccessTools.Property(sCoreType, "Instance");
                    SCoreInstanceField = AccessTools.Field(sCoreType, "Instance");
                    SCoreEventManagerField = AccessTools.Field(sCoreType, "EventManager");
                    if (SCoreEventManagerField is not null)
                    {
                        EventSavingField = AccessTools.Field(SCoreEventManagerField.FieldType, "Saving");
                        EventSavedField = AccessTools.Field(SCoreEventManagerField.FieldType, "Saved");
                        RaiseSavingEmptyMethod = EventSavingField is not null
                            ? AccessTools.Method(EventSavingField.FieldType, "Raise", [typeof(StardewModdingAPI.Events.SavingEventArgs)])
                            : null;
                        RaiseSavedEmptyMethod = EventSavedField is not null
                            ? AccessTools.Method(EventSavedField.FieldType, "Raise", [typeof(StardewModdingAPI.Events.SavedEventArgs)])
                            : null;
                    }
                }
            }

            object? sCore = SCoreInstanceProp?.GetValue(null) ?? SCoreInstanceField?.GetValue(null);
            object? eventMgr = sCore is not null ? SCoreEventManagerField?.GetValue(sCore) : null;
            if (eventMgr is null)
                return;

            if (isBeforeSave)
            {
                object? savingEvt = EventSavingField?.GetValue(eventMgr);
                if (savingEvt is not null && RaiseSavingEmptyMethod is not null)
                    RaiseSavingEmptyMethod.Invoke(savingEvt, [new StardewModdingAPI.Events.SavingEventArgs()]);
            }
            else
            {
                object? savedEvt = EventSavedField?.GetValue(eventMgr);
                if (savedEvt is not null && RaiseSavedEmptyMethod is not null)
                    RaiseSavedEmptyMethod.Invoke(savedEvt, [new StardewModdingAPI.Events.SavedEventArgs()]);
            }
        }
        catch (Exception ex)
        {
            Monitor.Log($"[SmartSaveBackup] Warning raising SMAPI {(isBeforeSave ? "Saving" : "Saved")} event: {ex.Message}", LogLevel.Warn);
        }
    }

    // ---- Utilities ----

    private static BackupConfig LoadConfig(string pluginDir)
    {
        BackupConfig defaults = new();
        if (string.IsNullOrWhiteSpace(pluginDir))
            return defaults;

        string path = Path.Combine(pluginDir, "config.json");
        try
        {
            if (!File.Exists(path))
                return defaults;

            return JsonSerializer.Deserialize<BackupConfig>(File.ReadAllText(path), JsonOptions) ?? defaults;
        }
        catch
        {
            return defaults;
        }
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

    private static Vector2 SafeMeasure(SpriteFont font, string text)
    {
        return CanRender(font, text) ? font.MeasureString(text) : new Vector2(text.Length * 14f, 24f);
    }

    private static string FormatGameTime(int timeOfDay)
    {
        int hour = (timeOfDay / 100) % 24;
        int min = timeOfDay % 100;
        return $"{hour:00}:{min:00}";
    }
}
