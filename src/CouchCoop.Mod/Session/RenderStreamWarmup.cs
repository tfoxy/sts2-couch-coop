using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Protocol;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;

namespace CouchCoop.Mod.Session;

/// <summary>Compile the attach path after explicit couch use, without executing it or waiting on arm.</summary>
internal static class RenderStreamWarmup
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private static int _started;
    private static readonly TaskCompletionSource<Result> Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal sealed record Result(int Prepared, int Skipped, int Failed, long Milliseconds, bool PoolThread);
    internal static Task<Result> Completion => Completed.Task;

    internal static bool Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return false;
        ThreadPool.QueueUserWorkItem(static _ =>
        {
            Result result;
            try { result = Run(); }
            catch (Exception) { result = new(0, 0, 1, 0, true); }
            CouchCoopLog.Info($"[RenderStreamWarmup] prepared={result.Prepared} skipped={result.Skipped} "
                + $"failed={result.Failed} ms={result.Milliseconds} thread=pool");
            Completed.TrySetResult(result);
        });
        return true;
    }

    // Keep type resolution and reflection on the worker too. typeof does not run type initializers.
    internal static Type[] Types =>
    [
        typeof(RenderStreamSwap), typeof(RenderStreamItemTagger), typeof(GodotRenderStreamCapture),
        typeof(RenderStreamCaptureHelpers), typeof(HeadlessViewportConfigurator),
        typeof(RenderStreamSelf), typeof(RenderStreamCaptureSignals), typeof(RenderStreamSnapshot),
        typeof(HeadlessViewportPatch), typeof(StreamingSeatLaunch), typeof(GrcAudioCue),
        typeof(CouchCoopHeadlessVisualSuspender), typeof(BrowserAspect),
        typeof(CouchCoopStreamDecorFreeze), typeof(CouchCoopStreamSpineStills),
        typeof(CouchCoopStreamStaticParticles), typeof(CouchCoopStreamTweenAnnouncer),
        typeof(FrozenNodeStates<bool>), typeof(FrozenNodeStates<Node.ProcessModeEnum>), typeof(StreamParticleDeadlines),
        typeof(StreamCardRewardPlacementPatch), typeof(StreamCreaturePlacementPatch),
        typeof(StreamEnergyPlacementPatch), typeof(StreamHandPlacementPatch), typeof(StreamMapDrawingToolsPatch),
        typeof(StreamCardRewardPlacementPatch.Placement<NCardRewardSelectionScreen, NGridCardHolder>),
        typeof(StreamCreaturePlacementPatch.Placement<NCreature>),
        typeof(StreamCreaturePlacementPatch.DeferredResize<NCreature>),
        typeof(StreamEnergyPlacementPatch.Placement<Control>), typeof(StreamMapDrawingToolsPatch.Placement<Control>),
        typeof(StreamCombatBackgroundPatch), typeof(StreamCombatBackgroundPatch.Placement<Control>),
        typeof(StreamCreaturePlacementPatch.DeferredResize<Control>),
        typeof(SceneState), typeof(PackedScene),
        typeof(Dictionary<long, (Node Node, Action Exit)>), typeof(HashSet<Callable>),
        typeof(Dictionary<ulong, (Node Node, Action Exit)>), typeof(Dictionary<ulong, bool>),
        typeof(Dictionary<ulong, float>), typeof(HashSet<long>),
        typeof(List<(string Signal, Callable Callback)>), typeof(ValueTuple<string, Callable>),
    ];

    internal static IEnumerable<MethodBase> DeclaredMethods(Type type)
    {
        foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
            yield return method;
        if (type.TypeInitializer is { } initializer) yield return initializer;
        // Reflection returns open nested definitions even when their parent is a closed generic type.
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            var resolved = nested;
            if (nested.IsGenericTypeDefinition && type.IsConstructedGenericType
                && nested.GetGenericArguments().Length == type.GenericTypeArguments.Length)
                resolved = nested.MakeGenericType(type.GenericTypeArguments);
            foreach (var method in DeclaredMethods(resolved)) yield return method;
        }
    }

    internal static bool CanPrepare(MethodBase method)
        => method.DeclaringType?.Namespace?.Split('.').Contains("Patches") != true
            && !method.IsAbstract && !method.ContainsGenericParameters && method.GetMethodBody() is not null
            && Harmony.GetPatchInfo(method) is null;

    // Also used synchronously by the engine-free test host. Preparing a method never invokes its body.
    internal static Result Run(IEnumerable<Type>? types = null, Action<MethodBase?, Exception>? failure = null)
    {
        var clock = Stopwatch.StartNew();
        var prepared = 0;
        var skipped = 0;
        var failed = 0;
        var seen = new HashSet<MethodBase>();
        foreach (var type in types ?? Types)
        {
            try
            {
                foreach (var method in DeclaredMethods(type))
                {
                    if (!seen.Add(method)) continue;
                    try
                    {
                        if (!CanPrepare(method)) { skipped++; continue; }
                        if (method.DeclaringType is { IsConstructedGenericType: true } declaring)
                            RuntimeHelpers.PrepareMethod(method.MethodHandle,
                                declaring.GenericTypeArguments.Select(argument => argument.TypeHandle).ToArray());
                        else RuntimeHelpers.PrepareMethod(method.MethodHandle);
                        prepared++;
                    }
                    catch (Exception exception) { failed++; failure?.Invoke(method, exception); }
                }
            }
            catch (Exception exception) { failed++; failure?.Invoke(null, exception); }
        }
        return new(prepared, skipped, failed, clock.ElapsedMilliseconds, Thread.CurrentThread.IsThreadPoolThread);
    }
}
