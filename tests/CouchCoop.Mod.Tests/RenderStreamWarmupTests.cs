using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CouchCoop.Mod;
using CouchCoop.Mod.Session;

internal static class RenderStreamWarmupTests
{
    public static async Task RunAsync()
    {
        var checks = 0;
        void Assert(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++;
        }

        Assert(!CouchCoopMod.EngineAvailable, "warm-up must run without a Godot engine");
        foreach (var type in RenderStreamWarmup.Types)
            Assert(type.Assembly.GetType(type.FullName!, throwOnError: true) == type,
                $"allowlisted type resolves: {type.FullName}");
        var methods = RenderStreamWarmup.Types.SelectMany(RenderStreamWarmup.DeclaredMethods).Distinct().ToArray();
        Assert(methods.Any(method => method.DeclaringType == typeof(RenderStreamItemTagger.ItemTagFacts)),
            "explicit nested facts are covered");
        Assert(methods.Any(method => method.DeclaringType!.IsDefined(typeof(CompilerGeneratedAttribute), false)),
            "compiler-generated closures are covered");
        Assert(methods.Any(method => method is ConstructorInfo && method.IsStatic), "type initializers are covered");
        Assert(methods.Any(method => method.DeclaringType!.IsConstructedGenericType
            && RenderStreamWarmup.CanPrepare(method)), "closed generic methods are covered");
        Assert(methods.Any(method => method.DeclaringType!.IsGenericTypeDefinition
            && !RenderStreamWarmup.CanPrepare(method)), "open generic methods are skipped");
        Assert(methods.Where(RenderStreamWarmup.CanPrepare)
            .All(method => method.DeclaringType!.Namespace?.Split('.').Contains("Patches") != true),
            "patch namespaces are excluded");

        Assert(!RenderStreamWarmup.Completion.IsCompleted, "no work before explicit use");
        var deferred = new List<Action>();
        var capture = new RenderStreamSelf.DeferredCapture("unused", _ => throw new InvalidOperationException("load ran"));
        capture.CouchUsed((work, _) => deferred.Add(work));
        capture.CouchUsed((work, _) => deferred.Add(work));
        Assert(deferred.Count == 1, "explicit use queues one capture load without executing it");
        Assert(!RenderStreamWarmup.Start(), "a second Start does nothing, including while pending");
        var result = await RenderStreamWarmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert(result.PoolThread, "production warm-up runs on a pool thread");
        Assert(result.Prepared > 0, "production warm-up prepares methods");
        if (result.Failed != 0)
        {
            RenderStreamWarmup.Run(failure: (method, exception) => Console.WriteLine($"{method}: {exception}"));
            throw new InvalidOperationException($"warm-up failed for {result.Failed} methods/types");
        }
        Assert(result.Failed == 0, "all allowlisted methods prepare without an engine");
        Assert(!RenderStreamSelf.Enabled && !RenderStreamSelf.HelpersInstalled,
            "compilation does not enable or attach capture helpers");
        Assert(!RenderStreamWarmup.Start(), "Start remains a no-op after completion");
        Assert(ReferenceEquals(result, await RenderStreamWarmup.Completion), "one result per process");

        var sentinel = RenderStreamWarmup.Run([typeof(NeverExecute), typeof(OpenGeneric<>)]);
        Assert(sentinel.Prepared > 0 && sentinel.Failed == 0 && sentinel.Skipped > 0,
            "synchronous seam compiles bodies and initializers without running them, skipping open generics");
        var failure = RenderStreamWarmup.Run([new UnresolvableType(), typeof(NeverExecute)]);
        Assert(failure.Failed == 1 && failure.Prepared > 0, "a type failure is counted and later types still compile");
        var badMethod = RenderStreamWarmup.Run([InvalidMethodType(), typeof(NeverExecute)]);
        Assert(badMethod.Failed == 1 && badMethod.Prepared > 0,
            "a method that cannot JIT is counted and remaining methods still compile");
        var excluded = RenderStreamWarmup.Run([typeof(CouchCoop.Mod.Tests.Patches.WarmupPatchFixture)]);
        Assert(excluded.Prepared == 0 && excluded.Skipped > 0 && excluded.Failed == 0,
            "Patches namespace bodies are never prepared");
        Assert(!RenderStreamWarmup.CanPrepare(typeof(AbstractFixture).GetMethod(nameof(AbstractFixture.Body))!),
            "abstract methods are skipped");
        Assert(!RenderStreamWarmup.CanPrepare(typeof(Action).GetMethod(nameof(Action.Invoke))!),
            "methods without IL are skipped");
        Console.WriteLine($"render stream warmup: {checks} checks passed "
            + $"(prepared={result.Prepared} skipped={result.Skipped} failed={result.Failed} ms={result.Milliseconds})");
    }

    private static class NeverExecute
    {
        static NeverExecute() => throw new InvalidOperationException("type initializer executed");
        internal static void Body() => throw new InvalidOperationException("method body executed");
    }

    private static class OpenGeneric<T>
    {
        internal static T Body(T value) => value;
    }

    private abstract class AbstractFixture
    {
        public abstract void Body();
    }

    private sealed class UnresolvableType() : TypeDelegator(typeof(NeverExecute))
    {
        public override MethodInfo[] GetMethods(BindingFlags bindingAttr) => throw new TypeLoadException();
    }

    private static Type InvalidMethodType()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new("WarmupInvalidIl"), AssemblyBuilderAccess.Run);
        var type = assembly.DefineDynamicModule("Main").DefineType("InvalidIl", TypeAttributes.Public);
        // A non-void return with an empty evaluation stack is invalid IL, rejected at preparation time.
        type.DefineMethod("Body", MethodAttributes.Public | MethodAttributes.Static, typeof(int), Type.EmptyTypes)
            .GetILGenerator().Emit(OpCodes.Ret);
        return type.CreateType()!;
    }
}

namespace CouchCoop.Mod.Tests.Patches
{
    internal static class WarmupPatchFixture
    {
        internal static void Body() => throw new InvalidOperationException("patch body executed");
    }
}
