using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;

namespace SDWModFixes;

/// <summary>
/// Reduces Android load from heavy mods and reclaims memory at world transitions.
/// </summary>
public sealed class HeavyModPerfFixPlugin : IMobileFixPlugin
{
    public int ApiVersion => 2;

    private sealed class HeavyModPerfConfig
    {
        public bool Enabled { get; set; } = true;
        public bool EnableAutomateReloadThrottling { get; set; } = true;
        public int AutomateMaxLocationsPerTick { get; set; } = 1;
        public bool EnableNpcMapProjectionCache { get; set; } = true;
        public int NpcMapCacheDurationMs { get; set; } = 100;
        public int NpcMapMaxCacheEntries { get; set; } = 1024;
        public bool EnableSleepMemoryCleanup { get; set; } = true;
        public int SleepCleanupRssThresholdMb { get; set; } = 1600;
        public int SleepCleanupMinDayInterval { get; set; } = 2;
    }

    private readonly record struct ProjectionCacheKey(string LocationName, int TileX, int TileY);

    private readonly record struct ProjectionCacheEntry(object Value, long TimestampTicks);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static IMobileFixRegistry Registry = null!;
    private static IMonitor Monitor = null!;
    private static HeavyModPerfConfig Config = new();

    // Automate throttling state
    private static FieldInfo? AutomateMachineManagerField;
    private static PropertyInfo? AutomateMachineManagerProp;
    private static FieldInfo? AutomateReloadQueueField;
    private static PropertyInfo? AutomateReloadQueueProp;
    private static readonly List<GameLocation> AutomateDeferredLocations = new(32);
    private static bool AutomatePatchBroken;

    // NPCMapLocations bounded projection cache (supports both Vector2 and Android WorldMapPosition return types)
    private static readonly Dictionary<ProjectionCacheKey, ProjectionCacheEntry> ProjectionCache = new(256);
    private static readonly List<string> CachedExcludedNpcs = ["Mister Qi", "Bouncer", "Henchman", "Birdie"];
    private static long ProjectionCacheDurationTicks;
    private static int LastYear;
    private static int LastDay;
    private static int LastTime;
    private static string? LastSeason;
    private static GameLocation? LastLocation;
    private static bool NpcMapPatchPatched;
    private static bool ObjectProgressBarsPatched;

    public void Init(IMobileFixRegistry registry)
    {
        Registry = registry;
        Monitor = registry.Monitor;
        string dataDir = NormalizePluginDataDir(registry.GetPluginDirectory(this), "HeavyModPerfFix");
        Config = LoadConfig(dataDir);

        if (!Config.Enabled)
        {
            Monitor.Log("[HeavyModPerfFix] Disabled via config.json.");
            return;
        }

        Config.AutomateMaxLocationsPerTick = Math.Clamp(Config.AutomateMaxLocationsPerTick, 1, 8);
        Config.NpcMapCacheDurationMs = Math.Clamp(Config.NpcMapCacheDurationMs, 20, 500);
        Config.NpcMapMaxCacheEntries = Math.Clamp(Config.NpcMapMaxCacheEntries, 128, 4096);
        ProjectionCacheDurationTicks = (long)(Stopwatch.Frequency * (Config.NpcMapCacheDurationMs / 1000.0));

        if (Config.EnableSleepMemoryCleanup)
        {
            SleepMemoryCleaner.Register(registry,
                Math.Clamp(Config.SleepCleanupRssThresholdMb, 1024, 4096),
                Math.Clamp(Config.SleepCleanupMinDayInterval, 1, 14));
        }

        if (Config.EnableAutomateReloadThrottling)
            registry.RegisterOnPostModEntry("Automate.dll", OnAutomateLoaded);

        if (Config.EnableNpcMapProjectionCache)
        {
            registry.RegisterOnPostModEntry("NPCMapLocations.dll", OnNpcMapLocationsLoaded);
            registry.RegisterOnPostModEntry("NPCMapLocations_Android.dll", OnNpcMapLocationsLoaded);
        }

        registry.RegisterOnPostModEntry("ObjectProgressBars.dll", OnObjectProgressBarsLoaded);

        registry.OnLifecycleChanged += evt =>
        {
            if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
                ProjectionCache.Clear();
        };
    }

    private static void OnAutomateLoaded(IMod mod)
    {
        try
        {
            Type modEntryType = mod.GetType();
            Assembly asm = modEntryType.Assembly;
            AutomateMachineManagerField = AccessTools.Field(modEntryType, "MachineManager");
            AutomateMachineManagerProp = AccessTools.Property(modEntryType, "MachineManager");

            Type? managerType = AutomateMachineManagerField?.FieldType ?? AutomateMachineManagerProp?.PropertyType
                ?? asm.GetType("Pathoschild.Stardew.Automate.Framework.MachineManager");
            if (managerType is null)
            {
                Monitor.Log("[HeavyModPerfFix] Automate MachineManager not found; skipping reload throttling.", LogLevel.Trace);
                return;
            }

            AutomateReloadQueueField = AccessTools.Field(managerType, "ReloadQueue");
            AutomateReloadQueueProp = AccessTools.Property(managerType, "ReloadQueue");
            if (AutomateReloadQueueField is null && AutomateReloadQueueProp is null)
            {
                Monitor.Log("[HeavyModPerfFix] Automate ReloadQueue member not found; skipping reload throttling.", LogLevel.Trace);
                return;
            }

            MethodInfo? onUpdateTicked = AccessTools.Method(modEntryType, "OnUpdateTicked");
            if (onUpdateTicked is null)
            {
                Monitor.Log("[HeavyModPerfFix] Automate OnUpdateTicked not found; skipping reload throttling.", LogLevel.Trace);
                return;
            }

            Harmony harmony = Registry.CreateHarmony("SDWModFixes.HeavyModPerfFix.Automate");
            harmony.Patch(
                original: onUpdateTicked,
                prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_Automate_OnUpdateTicked)),
                finalizer: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Finalizer_Automate_OnUpdateTicked))
            );
            Monitor.Log($"[HeavyModPerfFix] Automate reload throttling active (max {Config.AutomateMaxLocationsPerTick} location/tick).");
        }
        catch (Exception ex)
        {
            Monitor.Log($"[HeavyModPerfFix] Failed patching Automate: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void Prefix_Automate_OnUpdateTicked(object __instance, out ISet<GameLocation>? __state)
    {
        __state = null;
        if (AutomatePatchBroken)
            return;

        try
        {
            object? manager = AutomateMachineManagerField?.GetValue(__instance)
                ?? AutomateMachineManagerProp?.GetValue(__instance);
            if (manager is null)
                return;

            object? queueObj = AutomateReloadQueueField?.GetValue(manager)
                ?? AutomateReloadQueueProp?.GetValue(manager);
            if (queueObj is not ISet<GameLocation> reloadQueue)
                return;

            int limit = Config.AutomateMaxLocationsPerTick;
            if (reloadQueue.Count <= limit)
                return;

            AutomateDeferredLocations.Clear();
            int keep = 0;
            foreach (GameLocation loc in reloadQueue)
            {
                if (keep < limit)
                {
                    keep++;
                    continue;
                }
                AutomateDeferredLocations.Add(loc);
            }

            for (int i = 0; i < AutomateDeferredLocations.Count; i++)
                reloadQueue.Remove(AutomateDeferredLocations[i]);

            __state = reloadQueue;
        }
        catch (Exception ex)
        {
            AutomatePatchBroken = true;
            AutomateDeferredLocations.Clear();
            Monitor.Log($"[HeavyModPerfFix] Disabled Automate throttling after runtime mismatch: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void Finalizer_Automate_OnUpdateTicked(ISet<GameLocation>? __state)
    {
        if (__state is null || AutomateDeferredLocations.Count == 0)
            return;

        try
        {
            for (int i = 0; i < AutomateDeferredLocations.Count; i++)
                __state.Add(AutomateDeferredLocations[i]);
        }
        finally
        {
            AutomateDeferredLocations.Clear();
        }
    }

    private static void OnNpcMapLocationsLoaded(IMod mod)
    {
        if (NpcMapPatchPatched)
            return;

        try
        {
            Assembly asm = mod.GetType().Assembly;
            Harmony harmony = Registry.CreateHarmony("SDWModFixes.HeavyModPerfFix.NPCMapLocations");

            // 1. Eliminate per-call constant List<string> allocation in ModConstants.get_ExcludedNpcs()
            foreach (Type type in asm.GetTypes())
            {
                if (type.Name != "ModConstants")
                    continue;
                MethodInfo? excludedGetter = AccessTools.PropertyGetter(type, "ExcludedNpcs");
                if (excludedGetter is { IsStatic: true } && excludedGetter.ReturnType == typeof(List<string>))
                {
                    harmony.Patch(
                        original: excludedGetter,
                        prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_NpcMap_GetExcludedNpcs))
                    );
                    Monitor.Log("[HeavyModPerfFix] NPCMapLocations constant exclusion-list cache active.", LogLevel.Trace);
                    break;
                }
            }

            // 2. Bounded projection cache for GetWorldMapPosition (Vector2 on PC, WorldMapPosition on Android)
            MethodInfo? target = null;
            bool isVector2Return = false;
            bool hasVisitedParam = false;
            foreach (Type type in asm.GetTypes())
            {
                if (!type.Name.Contains("ModMain", StringComparison.Ordinal) && !type.Name.Contains("ModEntry", StringComparison.Ordinal))
                    continue;

                foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
                {
                    if (m.Name != "GetWorldMapPosition")
                        continue;

                    ParameterInfo[] ps = m.GetParameters();
                    bool validReturn = m.ReturnType == typeof(Vector2)
                        || m.ReturnType.Name == "WorldMapPosition";
                    if (validReturn
                        && ps.Length >= 3
                        && ps[0].ParameterType == typeof(string)
                        && ps[1].ParameterType == typeof(int)
                        && ps[2].ParameterType == typeof(int))
                    {
                        target = m;
                        isVector2Return = m.ReturnType == typeof(Vector2);
                        hasVisitedParam = ps.Length >= 4 && ps[3].ParameterType == typeof(HashSet<string>);
                        break;
                    }
                }
                if (target is not null)
                    break;
            }

            if (target is null)
            {
                Monitor.Log("[HeavyModPerfFix] NPCMapLocations GetWorldMapPosition not found; skipping projection cache.", LogLevel.Trace);
                return;
            }

            if (isVector2Return)
            {
                harmony.Patch(
                    original: target,
                    prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_NpcMap_GetWorldMapPosition_Vector2)),
                    postfix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Postfix_NpcMap_GetWorldMapPosition_Vector2))
                );
            }
            else if (hasVisitedParam)
            {
                harmony.Patch(
                    original: target,
                    prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_NpcMap_GetWorldMapPosition_ObjVisited)),
                    postfix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Postfix_NpcMap_GetWorldMapPosition_Obj))
                );
            }
            else
            {
                harmony.Patch(
                    original: target,
                    prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_NpcMap_GetWorldMapPosition_Obj)),
                    postfix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Postfix_NpcMap_GetWorldMapPosition_Obj))
                );
            }
            NpcMapPatchPatched = true;
            Monitor.Log($"[HeavyModPerfFix] NPCMapLocations projection cache active ({Config.NpcMapCacheDurationMs}ms TTL, max {Config.NpcMapMaxCacheEntries} entries, return={target.ReturnType.Name}).");
        }
        catch (Exception ex)
        {
            Monitor.Log($"[HeavyModPerfFix] Failed patching NPCMapLocations: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_NpcMap_GetExcludedNpcs(ref List<string> __result)
    {
        __result = CachedExcludedNpcs;
        return false;
    }

    private static bool Prefix_NpcMap_GetWorldMapPosition_Vector2(string __0, int __1, int __2, ref Vector2 __result, out ProjectionCacheKey __state)
    {
        if (TryGetCachedProjection(__0, __1, __2, out object? cached, out __state) && cached is Vector2 vec)
        {
            __result = vec;
            return false;
        }
        return true;
    }

    private static void Postfix_NpcMap_GetWorldMapPosition_Vector2(ProjectionCacheKey __state, Vector2 __result)
        => StoreCachedProjection(__state, __result);

    private static bool Prefix_NpcMap_GetWorldMapPosition_ObjVisited(string __0, int __1, int __2, HashSet<string>? __3, ref object? __result, out ProjectionCacheKey __state)
    {
        // Only cache top-level calls (visited == null) so recursive warp resolution keeps exact cycle detection semantics.
        if (__3 is not null)
        {
            __state = default;
            return true;
        }
        if (TryGetCachedProjection(__0, __1, __2, out object? cached, out __state))
        {
            __result = cached;
            return false;
        }
        return true;
    }

    private static bool Prefix_NpcMap_GetWorldMapPosition_Obj(string __0, int __1, int __2, ref object? __result, out ProjectionCacheKey __state)
    {
        if (TryGetCachedProjection(__0, __1, __2, out object? cached, out __state))
        {
            __result = cached;
            return false;
        }
        return true;
    }

    private static void Postfix_NpcMap_GetWorldMapPosition_Obj(ProjectionCacheKey __state, object? __result)
    {
        if (__result is not null)
            StoreCachedProjection(__state, __result);
    }

    private static bool TryGetCachedProjection(string locationName, int tileX, int tileY, out object? value, out ProjectionCacheKey key)
    {
        EnsureCacheContextFresh();
        value = null;
        key = default;
        if (string.IsNullOrEmpty(locationName))
            return false;

        var candidate = new ProjectionCacheKey(locationName, tileX, tileY);
        if (ProjectionCache.TryGetValue(candidate, out ProjectionCacheEntry entry))
        {
            long age = Stopwatch.GetTimestamp() - entry.TimestampTicks;
            if (age <= ProjectionCacheDurationTicks)
            {
                value = entry.Value;
                // Keep key = default on cache hit so Harmony Postfix skips StoreCachedProjection
                // without evicting other entries or refreshing the original TTL.
                return true;
            }
        }
        key = candidate;
        return false;
    }

    private static void StoreCachedProjection(ProjectionCacheKey key, object value)
    {
        if (string.IsNullOrEmpty(key.LocationName))
            return;

        if (ProjectionCache.Count >= Config.NpcMapMaxCacheEntries)
            ProjectionCache.Clear();

        ProjectionCache[key] = new ProjectionCacheEntry(value, Stopwatch.GetTimestamp());
    }

    private static void OnObjectProgressBarsLoaded(IMod mod)
    {
        if (ObjectProgressBarsPatched)
            return;

        try
        {
            Type? extType = mod.GetType().Assembly.GetType("ObjectProgressBars.DictionaryExtentions");
            if (extType is null)
                return;

            MethodInfo? containsOpen = extType.GetMethod("ContainsKeyPattern", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? getItemOpen = extType.GetMethod("GetItemByKeyPattern", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (containsOpen is null || getItemOpen is null || !containsOpen.IsGenericMethodDefinition || !getItemOpen.IsGenericMethodDefinition)
                return;

            Harmony harmony = Registry.CreateHarmony("SDWModFixes.HeavyModPerfFix.ObjectProgressBars");
            harmony.Patch(
                original: containsOpen.MakeGenericMethod(typeof(int)),
                prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_Opb_ContainsKeyPattern))
            );
            harmony.Patch(
                original: getItemOpen.MakeGenericMethod(typeof(int)),
                prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_Opb_GetItemByKeyPattern))
            );
            ObjectProgressBarsPatched = true;
            Monitor.Log("[HeavyModPerfFix] ObjectProgressBars zero-allocation key-pattern matching active.", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[HeavyModPerfFix] Failed patching ObjectProgressBars: {ex.Message}", LogLevel.Trace);
        }
    }

    private static bool Prefix_Opb_ContainsKeyPattern(Dictionary<string, int> __0, string __1, ref bool __result)
    {
        if (__0 is null || __1 is null)
            return true;

        if (__1.IndexOf('_') < 0)
        {
            __result = __0.ContainsKey(__1);
            return false;
        }

        ReadOnlySpan<char> targetSpan = __1.AsSpan();
        foreach (string pattern in __0.Keys)
        {
            int sep = pattern.IndexOf('_');
            if (sep < 0)
                continue;
            ReadOnlySpan<char> prefix = pattern.AsSpan(0, sep);
            int nextSep = pattern.IndexOf('_', sep + 1);
            ReadOnlySpan<char> suffix = nextSep >= 0
                ? pattern.AsSpan(sep + 1, nextSep - sep - 1)
                : pattern.AsSpan(sep + 1);
            if (targetSpan.StartsWith(prefix, StringComparison.Ordinal)
                && targetSpan.EndsWith(suffix, StringComparison.Ordinal))
            {
                __result = true;
                return false;
            }
        }

        __result = false;
        return false;
    }

    private static bool Prefix_Opb_GetItemByKeyPattern(Dictionary<string, int> __0, string __1, ref int __result)
    {
        if (__0 is null || __1 is null)
            return true;

        if (__1.IndexOf('_') < 0)
        {
            __result = __0[__1];
            return false;
        }

        ReadOnlySpan<char> targetSpan = __1.AsSpan();
        foreach (KeyValuePair<string, int> kv in __0)
        {
            string pattern = kv.Key;
            int sep = pattern.IndexOf('_');
            if (sep < 0)
                continue;
            ReadOnlySpan<char> prefix = pattern.AsSpan(0, sep);
            int nextSep = pattern.IndexOf('_', sep + 1);
            ReadOnlySpan<char> suffix = nextSep >= 0
                ? pattern.AsSpan(sep + 1, nextSep - sep - 1)
                : pattern.AsSpan(sep + 1);
            if (targetSpan.StartsWith(prefix, StringComparison.Ordinal)
                && targetSpan.EndsWith(suffix, StringComparison.Ordinal))
            {
                __result = kv.Value;
                return false;
            }
        }

        __result = default;
        return false;
    }

    private static void EnsureCacheContextFresh()
    {
        if (!Context.IsWorldReady)
        {
            if (ProjectionCache.Count > 0)
                ProjectionCache.Clear();
            LastLocation = null;
            return;
        }

        if (LastYear != Game1.year
            || LastDay != Game1.dayOfMonth
            || LastTime != Game1.timeOfDay
            || !ReferenceEquals(LastLocation, Game1.currentLocation)
            || !string.Equals(LastSeason, Game1.currentSeason, StringComparison.Ordinal))
        {
            LastYear = Game1.year;
            LastDay = Game1.dayOfMonth;
            LastTime = Game1.timeOfDay;
            LastSeason = Game1.currentSeason;
            LastLocation = Game1.currentLocation;
            if (ProjectionCache.Count > 0)
                ProjectionCache.Clear();
        }
    }

    private static HeavyModPerfConfig LoadConfig(string pluginDir)
    {
        HeavyModPerfConfig defaults = new();
        if (string.IsNullOrWhiteSpace(pluginDir))
            return defaults;

        string path = Path.Combine(pluginDir, "config.json");
        try
        {
            if (!File.Exists(path))
                return defaults;

            return JsonSerializer.Deserialize<HeavyModPerfConfig>(File.ReadAllText(path), JsonOptions) ?? defaults;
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
}
