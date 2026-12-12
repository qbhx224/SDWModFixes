using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Mobile;

namespace SDWModFixes;

/// <summary>
/// Fixes Sunberry Village's TarotManager static-constructor bootstrap cycle on Android Mono:
/// TarotManager..cctor() loads "SunberryTeam.SBV/Tarot/BuffIcons" before TarotManager.AddEventHooks()
/// registers its AssetRequested handler, causing ModEntry.Entry() to abort with DirectoryNotFoundException.
/// </summary>
public sealed class SunberryVillageFix : IMobileFixPlugin
{
    private const string SunberryDll = "SunberryVillage.dll";
    private const string TarotBuffIconsAsset = "SunberryTeam.SBV/Tarot/BuffIcons";

    private static IMonitor? _monitor;
    private static EventHandler<AssetRequestedEventArgs>? _bootstrapHandler;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        _monitor = registry.Monitor;
        registry.RegisterOnModLoaded(SunberryDll, asm => OnSunberryLoaded(registry, asm));
    }

    private static void OnSunberryLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        IMonitor monitor = registry.Monitor;
        Type? modEntryType = asm.GetType("SunberryVillage.ModEntry");
        MethodInfo? entryMethod = AccessTools.DeclaredMethod(modEntryType, "Entry", [typeof(IModHelper)]);
        if (entryMethod == null)
        {
            monitor.Log("[SunberryVillageFix] SunberryVillage.ModEntry.Entry(IModHelper) not found; skipping.", LogLevel.Warn);
            return;
        }

        Harmony harmony = registry.CreateHarmony("SDWModFixes.SunberryVillageFix");
        harmony.Patch(
            entryMethod,
            prefix: new HarmonyMethod(typeof(SunberryVillageFix), nameof(Prefix_ModEntry)),
            finalizer: new HarmonyMethod(typeof(SunberryVillageFix), nameof(Finalizer_ModEntry)));

        monitor.Log("[SunberryVillageFix] Hooked SunberryVillage.ModEntry.Entry to guard TarotManager BuffIcons preload.", LogLevel.Trace);
    }

    private static void Prefix_ModEntry(IModHelper helper)
    {
        if (helper == null)
            return;

        string? assetRelPath = ResolveBuffIconsRelativePath(helper.DirectoryPath);
        if (assetRelPath == null)
            return;

        EventHandler<AssetRequestedEventArgs> handler = (_, e) =>
        {
            if (e.NameWithoutLocale.StartsWith(TarotBuffIconsAsset, allowPartialWord: true, allowSubfolder: true))
            {
                e.LoadFromModFile<Texture2D>(assetRelPath, AssetLoadPriority.Low);
            }
        };

        _bootstrapHandler = handler;
        helper.Events.Content.AssetRequested += handler;
        _monitor?.Log($"[SunberryVillageFix] Registered bootstrap AssetRequested fallback for '{TarotBuffIconsAsset}' -> '{assetRelPath}'.", LogLevel.Trace);
    }

    private static Exception? Finalizer_ModEntry(IModHelper helper, Exception? __exception)
    {
        EventHandler<AssetRequestedEventArgs>? handler = Interlocked.Exchange(ref _bootstrapHandler, null);
        if (handler != null && helper != null)
        {
            // Once Entry() finishes, Sunberry Village's own Tarot_AssetRequested (Medium priority) is registered.
            // Keep the fallback only if Entry() still failed before registering its own handler.
            if (__exception == null)
            {
                helper.Events.Content.AssetRequested -= handler;
            }
        }
        return __exception;
    }

    private static string? ResolveBuffIconsRelativePath(string modDir)
    {
        if (string.IsNullOrWhiteSpace(modDir))
            return null;

        string lower = Path.Combine(modDir, "assets", "Tarot", "Buffs.png");
        if (File.Exists(lower))
            return "assets/Tarot/Buffs.png";

        string upper = Path.Combine(modDir, "Assets", "Tarot", "Buffs.png");
        if (File.Exists(upper))
            return "Assets/Tarot/Buffs.png";

        return null;
    }
}
