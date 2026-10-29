using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>
/// SpaceCore 安卓修复与性能优化：
/// 1. 禁掉 SpaceCore.GatherLocals（该方法在安卓运行时不可用）；
/// 2. 为 SpaceCore.Framework.SerializerManager.InitializeSerializer 增加按类型粒度去重锁，
///    避免启动与读档阶段多线程重复编译同一 XmlSerializer 导致额外 CPU 与内存抖动。
/// </summary>
public sealed class SpaceCoreFix : IMobileFixPlugin
{
    public int ApiVersion => 2;

    private static readonly ConcurrentDictionary<Type, object> SerializerLocks = new();
    private static int DeduplicatedLockWaits;

    public void Init(IMobileFixRegistry registry)
    {
        registry.RegisterOnModLoaded(DllNames.SpaceCore, asm => OnModLoaded(registry, asm));
    }

    static void OnModLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        var monitor = registry.Monitor;
        monitor.Log("[SpaceCoreFix] Applying Android compatibility & serializer deduplication patches...");
        try
        {
            var harmony = registry.CreateHarmony("SDWModFixes.SpaceCoreFix");

            var spaceCoreType = asm.GetType("SpaceCore.SpaceCore");
            var gatherLocals = spaceCoreType is not null ? AccessTools.Method(spaceCoreType, "GatherLocals") : null;
            if (gatherLocals is not null)
            {
                harmony.Patch(
                    original: gatherLocals,
                    prefix: new HarmonyMethod(typeof(SpaceCoreFix), nameof(Prefix_GatherLocals))
                );
                monitor.Log("[SpaceCoreFix] Disabled SpaceCore.GatherLocals().");
            }

            var serializerMgrType = asm.GetType("SpaceCore.Framework.SerializerManager");
            var initSerializer = serializerMgrType is not null
                ? AccessTools.Method(serializerMgrType, "InitializeSerializer", [typeof(Type), typeof(Type[])])
                : null;
            if (initSerializer is not null)
            {
                harmony.Patch(
                    original: initSerializer,
                    prefix: new HarmonyMethod(typeof(SpaceCoreFix), nameof(Prefix_InitializeSerializer)),
                    finalizer: new HarmonyMethod(typeof(SpaceCoreFix), nameof(Finalizer_InitializeSerializer))
                );
                monitor.Log("[SpaceCoreFix] Enabled per-type deduplication guard on SerializerManager.InitializeSerializer.");
            }
        }
        catch (Exception ex)
        {
            monitor.Log($"[SpaceCoreFix] Patch failed: {ex}", LogLevel.Error);
        }
    }

    static bool Prefix_GatherLocals() => false;

    static void Prefix_InitializeSerializer(Type __0, out object? __state)
    {
        if (__0 is null)
        {
            __state = null;
            return;
        }

        object gate = SerializerLocks.GetOrAdd(__0, static _ => new object());
        if (!Monitor.TryEnter(gate))
        {
            Interlocked.Increment(ref DeduplicatedLockWaits);
            Monitor.Enter(gate);
        }
        __state = gate;
    }

    static void Finalizer_InitializeSerializer(object? __state)
    {
        if (__state is not null && Monitor.IsEntered(__state))
            Monitor.Exit(__state);
    }
}
