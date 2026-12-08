using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;

namespace SDWModFixes;

internal static class SleepMemoryCleaner
{
    private const int MalloptPurgeAll = -104;
    private const int MalloptPurge = -101;

    private static readonly string[] RetainedTexturePrefixes =
    [
        "LooseSprites/Cursors", "LooseSprites/font", "LooseSprites/ControllerMaps",
        "Fonts/", "TileSheets/", "Minigames/",
        "Maps/springobjects", "Maps/MenuTiles", "Maps/walls_and_floors"
    ];
    private static readonly string[] WorldTexturePrefixes = ["Maps/", "Buildings/", "TerrainFeatures/"];

    private static IMonitor Monitor = null!;
    private static int RssThresholdMb;
    private static int MinDayInterval;
    private static int Cleaning;
    private static ulong LastSaveId;
    private static WeakReference<Farmer>? LastFarmer;
    private static long? LastSleepCleanupDay;
    private static long? LastTitleCleanupTimestamp;

    private static PropertyInfo? CoreInstance;
    private static FieldInfo? ContentCoordinator;
    private static PropertyInfo? MainContentManager;
    private static FieldInfo? ContentManagers;
    private static FieldInfo? ContentManagerLock;
    private static FieldInfo? ContentCache;
    private static MethodInfo? RemoveCachedAssets;

    internal static void Register(IMobileFixRegistry registry, int rssThresholdMb, int minDayInterval)
    {
        Monitor = registry.Monitor;
        RssThresholdMb = rssThresholdMb;
        MinDayInterval = minDayInterval;
        registry.RegisterOnCorePatched(_ =>
        {
            BindContentCache();
            var harmony = registry.CreateHarmony("SDWModFixes.HeavyModPerfFix.MemoryCleanup");
            var newDay = AccessTools.DeclaredMethod(typeof(Game1), "newDayAfterFade", [typeof(Action)]);
            var returnToTitle = AccessTools.DeclaredMethod(typeof(Game1), nameof(Game1.CleanupReturningToTitle), Type.EmptyTypes);
            var prefix = AccessTools.DeclaredMethod(typeof(SleepMemoryCleaner), nameof(BeforeNewDayAfterFade));
            var postfix = AccessTools.DeclaredMethod(typeof(SleepMemoryCleaner), nameof(AfterCleanupReturningToTitle));

            Patch(newDay, "newDayAfterFade", prefix: new HarmonyMethod(prefix));
            Patch(returnToTitle, nameof(Game1.CleanupReturningToTitle), postfix: new HarmonyMethod(postfix));

            void Patch(MethodInfo? target, string name, HarmonyMethod? prefix = null, HarmonyMethod? postfix = null)
            {
                try
                {
                    if (target is not null)
                        harmony.Patch(target, prefix: prefix, postfix: postfix);
                    else
                        Monitor.Log($"[HeavyModPerfFix] Memory cleanup hook unavailable: Game1.{name}.", LogLevel.Debug);
                }
                catch (Exception ex)
                {
                    Monitor.Log($"[HeavyModPerfFix] Could not patch Game1.{name}: {ex.Message}", LogLevel.Warn);
                }
            }
        });
    }

    private static void BeforeNewDayAfterFade(ref Action __0)
    {
        // The game invokes this callback after the end-of-night menus finish and before doMorningStuff fades in.
        Action after = __0;
        __0 = () =>
        {
            try
            {
                if (Context.IsWorldReady && Game1.game1.IsMainInstance && !Game1.game1.IsSaving && !SaveGame.saveInProgress)
                {
                    long day = Game1.stats.DaysPlayed;
                    ulong saveId = Game1.uniqueIDForThisGame;
                    Farmer farmer = Game1.player;
                    if (saveId != LastSaveId || LastFarmer?.TryGetTarget(out Farmer? previousFarmer) != true ||
                        !ReferenceEquals(farmer, previousFarmer) || day < LastSleepCleanupDay)
                    {
                        LastSaveId = saveId;
                        LastFarmer = new WeakReference<Farmer>(farmer);
                        LastSleepCleanupDay = null;
                    }

                    if ((LastSleepCleanupDay is null || day - LastSleepCleanupDay >= MinDayInterval) &&
                        ReadRssMegabytes() is double rssMb && rssMb >= RssThresholdMb &&
                        Clean("sleep", rssMb, evictMainContent: false))
                    {
                        LastSleepCleanupDay = day;
                    }
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"[HeavyModPerfFix] Sleep memory cleanup failed: {ex.Message}", LogLevel.Warn);
            }
            after?.Invoke();
        };
    }

    private static void AfterCleanupReturningToTitle(Game1 __instance)
    {
        if (!__instance.IsMainInstance)
            return;

        LastSleepCleanupDay = null;
        LastFarmer = null;
        if (LastTitleCleanupTimestamp is long last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromSeconds(30))
            return;

        if (Clean("return to title", ReadRssMegabytes(), evictMainContent: true))
            LastTitleCleanupTimestamp = Stopwatch.GetTimestamp();
    }

    private static void BindContentCache()
    {
        var api = typeof(Context).Assembly;
        Type? core = api.GetType("StardewModdingAPI.Framework.SCore");
        Type? manager = api.GetType("StardewModdingAPI.Framework.ContentManagers.BaseContentManager");
        CoreInstance = core?.GetProperty("Instance", BindingFlags.Static | BindingFlags.NonPublic);
        ContentCoordinator = core?.GetField("ContentCore", BindingFlags.Instance | BindingFlags.NonPublic);
        MainContentManager = ContentCoordinator?.FieldType.GetProperty("MainContentManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        ContentManagers = ContentCoordinator?.FieldType.GetField("ContentManagers", BindingFlags.Instance | BindingFlags.NonPublic);
        ContentManagerLock = ContentCoordinator?.FieldType.GetField("ContentManagerLock", BindingFlags.Instance | BindingFlags.NonPublic);
        ContentCache = manager?.GetField("Cache", BindingFlags.Instance | BindingFlags.NonPublic);
        RemoveCachedAssets = ContentCache?.FieldType.GetMethod("Remove", [typeof(Func<string, object, bool>), typeof(bool)]);
        if (CoreInstance is null || ContentManagers is null || ContentManagerLock is null || RemoveCachedAssets is null)
        {
            RemoveCachedAssets = null;
            Monitor.Log("[HeavyModPerfFix] Texture cache hooks unavailable. Memory cleanup will use GC and native heap trimming.", LogLevel.Debug);
        }
    }

    private static int InvalidateTextures(bool evictMainContent)
    {
        if (RemoveCachedAssets is null || CoreInstance?.GetValue(null) is not { } core ||
            ContentCoordinator?.GetValue(core) is not { } coordinator ||
            ContentManagers?.GetValue(coordinator) is not IEnumerable managers ||
            ContentManagerLock?.GetValue(coordinator) is not ReaderWriterLockSlim cacheLock || !cacheLock.TryEnterWriteLock(0))
            return 0;

        try
        {
            // Keep the main manager's loaded entries available for SMAPI's next in-place texture refresh.
            object? mainManager = evictMainContent ? null : MainContentManager?.GetValue(coordinator);
            if (!evictMainContent && mainManager is null)
                return 0;

            Func<string, object, bool> shouldEvict = (key, asset) => IsEvictableTexture(key, asset, evictMainContent);
            object[] args = [shouldEvict, false]; // dispose: false
            int removed = 0;
            foreach (object manager in managers)
            {
                if (!evictMainContent && ReferenceEquals(manager, mainManager))
                    continue;

                if (ContentCache!.DeclaringType!.IsInstanceOfType(manager) && ContentCache.GetValue(manager) is { } cache &&
                    RemoveCachedAssets.Invoke(cache, args) is IEnumerable<string> keys)
                    removed += keys.Count();
            }
            return removed;
        }
        finally
        {
            cacheLock.ExitWriteLock();
        }
    }

    private static bool IsEvictableTexture(string key, object asset, bool evictMainContent)
    {
        if (asset.GetType() != typeof(Texture2D))
            return false;

        string name = key.Replace('\\', '/');
        return !RetainedTexturePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            && (evictMainContent || !WorldTexturePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool Clean(string reason, double? beforeMb, bool evictMainContent)
    {
        if (Interlocked.CompareExchange(ref Cleaning, 1, 0) != 0)
            return false;

        try
        {
            long start = Stopwatch.GetTimestamp();
            int invalidated = 0;
            try
            {
                invalidated = InvalidateTextures(evictMainContent);
            }
            catch (Exception ex)
            {
                Monitor.Log($"[HeavyModPerfFix] Texture eviction failed: {ex.GetBaseException().Message}", LogLevel.Warn);
            }

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            try { Java.Lang.JavaSystem.Gc(); } catch { }
            string nativeTrim = TrimNativeHeap();

            double? afterMb = ReadRssMegabytes();
            long elapsedMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Monitor.Log($"[HeavyModPerfFix] Memory cleanup ({reason}): invalidated={invalidated} textures, RSS {FormatRss(beforeMb)} -> {FormatRss(afterMb)}, elapsed={elapsedMs}ms, nativeTrim={nativeTrim}", LogLevel.Info);
            return true;
        }
        catch (Exception ex)
        {
            Monitor.Log($"[HeavyModPerfFix] Memory cleanup ({reason}) failed: {ex.Message}", LogLevel.Warn);
            return false;
        }
        finally
        {
            Volatile.Write(ref Cleaning, 0);
        }
    }

    private static string TrimNativeHeap()
    {
        try
        {
            if (Mallopt(MalloptPurgeAll, 0) == 1)
                return "mallopt(M_PURGE_ALL)";
            if (Mallopt(MalloptPurge, 0) == 1)
                return "mallopt(M_PURGE)";
            return "none";
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            // Use the fallback on runtimes where mallopt cannot be called.
        }

        try
        {
            return MallocTrim(IntPtr.Zero) == 1 ? "malloc_trim" : "none";
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            return "none";
        }
    }

    private static double? ReadRssMegabytes()
    {
        try
        {
            string[] fields = File.ReadAllText("/proc/self/statm").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 1 && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long rssPages) && rssPages > 0)
                return rssPages * (double)Environment.SystemPageSize / (1024 * 1024);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string FormatRss(double? rss) => rss is double mb ? $"{mb:F0}MB" : "n/a";

    [DllImport("c", EntryPoint = "mallopt")]
    private static extern int Mallopt(int param, int value);

    [DllImport("c", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(IntPtr pad);
}
