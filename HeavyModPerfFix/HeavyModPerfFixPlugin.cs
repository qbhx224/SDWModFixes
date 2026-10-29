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
/// Self-developed on-demand performance plugin for heavy PC mods on Android (Automate, NPCMapLocations).
/// Activates only when the target mod is installed; incurs zero overhead otherwise.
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
    }

    private readonly record struct ProjectionCacheKey(string LocationName, int TileX, int TileY);

    private readonly record struct ProjectionCacheEntry(Vector2 Value, long TimestampTicks);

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

    // NPCMapLocations bounded projection cache (zero-allocation Vector2 value type + primitive invalidation)
    private static readonly Dictionary<ProjectionCacheKey, ProjectionCacheEntry> ProjectionCache = new(256);
    private static long ProjectionCacheDurationTicks;
    private static int LastYear;
    private static int LastDay;
    private static int LastTime;
    private static string? LastSeason;
    private static GameLocation? LastLocation;
    private static bool NpcMapPatchPatched;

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

        if (Config.EnableAutomateReloadThrottling)
            registry.RegisterOnPostModEntry("Automate.dll", OnAutomateLoaded);

        if (Config.EnableNpcMapProjectionCache)
        {
            registry.RegisterOnPostModEntry("NPCMapLocations.dll", OnNpcMapLocationsLoaded);
            registry.RegisterOnPostModEntry("NPCMapLocations_Android.dll", OnNpcMapLocationsLoaded);
        }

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
            MethodInfo? target = null;
            foreach (Type type in asm.GetTypes())
            {
                if (!type.Name.Contains("ModMain", StringComparison.Ordinal) && !type.Name.Contains("ModEntry", StringComparison.Ordinal))
                    continue;

                foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
                {
                    if (m.Name != "GetWorldMapPosition")
                        continue;

                    ParameterInfo[] ps = m.GetParameters();
                    if (m.ReturnType == typeof(Vector2)
                        && ps.Length >= 3
                        && ps[0].ParameterType == typeof(string)
                        && ps[1].ParameterType == typeof(int)
                        && ps[2].ParameterType == typeof(int))
                    {
                        target = m;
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

            Harmony harmony = Registry.CreateHarmony("SDWModFixes.HeavyModPerfFix.NPCMapLocations");
            harmony.Patch(
                original: target,
                prefix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Prefix_NpcMap_GetWorldMapPosition)),
                postfix: new HarmonyMethod(typeof(HeavyModPerfFixPlugin), nameof(Postfix_NpcMap_GetWorldMapPosition))
            );
            NpcMapPatchPatched = true;
            Monitor.Log($"[HeavyModPerfFix] NPCMapLocations projection cache active ({Config.NpcMapCacheDurationMs}ms TTL, max {Config.NpcMapMaxCacheEntries} entries).");
        }
        catch (Exception ex)
        {
            Monitor.Log($"[HeavyModPerfFix] Failed patching NPCMapLocations: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_NpcMap_GetWorldMapPosition(string __0, int __1, int __2, ref Vector2 __result, out ProjectionCacheKey __state)
    {
        EnsureCacheContextFresh();

        __state = default;
        if (string.IsNullOrEmpty(__0))
            return true;

        ProjectionCacheKey key = new(__0, __1, __2);
        __state = key;

        if (ProjectionCache.TryGetValue(key, out ProjectionCacheEntry entry))
        {
            long age = Stopwatch.GetTimestamp() - entry.TimestampTicks;
            if (age <= ProjectionCacheDurationTicks)
            {
                __result = entry.Value;
                return false;
            }
        }

        return true;
    }

    private static void Postfix_NpcMap_GetWorldMapPosition(ProjectionCacheKey __state, Vector2 __result)
    {
        if (string.IsNullOrEmpty(__state.LocationName))
            return;

        if (ProjectionCache.Count >= Config.NpcMapMaxCacheEntries)
            ProjectionCache.Clear();

        ProjectionCache[__state] = new ProjectionCacheEntry(__result, Stopwatch.GetTimestamp());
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
