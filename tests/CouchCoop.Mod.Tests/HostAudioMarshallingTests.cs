using System.Reflection;
using System.Reflection.Emit;
using CouchCoop.Mod.Audio.Host;
using Godot;
using HarmonyLib;

namespace CouchCoop.Mod.Tests;

internal static class HostAudioMarshallingTests
{
    private static readonly MethodInfo SpanGetter = typeof(ReadOnlySpan<Variant>).GetProperty("Item")!.GetMethod!;
    private static readonly MethodInfo SpanItem = AccessTools.Method(typeof(HostAudioHooks), nameof(HostAudioHooks.SpanItem));

    internal static void Run()
    {
        RewritePreservesInstructionMetadata();
        var helper = HostAudioHooks.ResolveMarshallingHelper()
            ?? throw new InvalidOperationException("HostAudioMarshalling: target did not resolve");
        var indexerCount = RewriteRealHelper(helper);
        PatchWithReturnModifiers(helper, indexerCount);
        Console.WriteLine("host audio marshalling: ok");
    }

    private static void RewritePreservesInstructionMetadata()
    {
        var lengthGetter = typeof(ReadOnlySpan<Variant>).GetProperty(nameof(ReadOnlySpan<Variant>.Length))!.GetMethod!;
        var label = new DynamicMethod("SpanIndexerLabel", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
        var block = new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock);

        foreach (var opcode in new[] { OpCodes.Call, OpCodes.Callvirt })
        {
            CodeInstruction[] instructions =
            [
                new(OpCodes.Ldarga_S, (byte)0),
                new(opcode, SpanGetter),
                new(OpCodes.Call, lengthGetter),
                new(OpCodes.Ret),
            ];
            instructions[1].labels.Add(label);
            instructions[1].blocks.Add(block);

            var rewritten = HostAudioHooks.RewriteSpanIndexers(instructions).ToArray();

            Check(rewritten.SequenceEqual(instructions), "instruction instances and order are preserved");
            Check(rewritten[0].opcode == OpCodes.Ldarga_S && Equals(rewritten[0].operand, (byte)0),
                "span address load is preserved");
            Check(rewritten[1].opcode == OpCodes.Call && Equals(rewritten[1].operand, SpanItem),
                "span indexer is replaced by a plain call to SpanItem");
            Check(rewritten[1].labels.SequenceEqual([label]), "span indexer label is preserved");
            Check(rewritten[1].blocks.SequenceEqual([block]), "span indexer exception block is preserved");
            Check(rewritten[2].opcode == OpCodes.Call && Equals(rewritten[2].operand, lengthGetter),
                "span length call is preserved");
            Check(rewritten[3].opcode == OpCodes.Ret && rewritten[3].operand is null, "return is preserved");
            Check(new[] { rewritten[0], rewritten[2], rewritten[3] }
                .All(instruction => instruction.labels.Count == 0 && instruction.blocks.Count == 0),
                "only the indexer carries instruction metadata");
        }
    }

    private static int RewriteRealHelper(MethodInfo helper)
    {
        var instructions = PatchProcessor.GetOriginalInstructions(helper);
        var count = instructions.Count(instruction => instruction.Calls(SpanGetter));
        var rewritten = HostAudioHooks.RewriteSpanIndexers(instructions).ToArray();

        Check(rewritten.Count(instruction => instruction.Calls(SpanItem)) == count,
            "real helper's indexer calls are replaced one for one");
        Check(!rewritten.Any(instruction => instruction.Calls(SpanGetter)), "real helper has no remaining indexer calls");
        return count;
    }

    private static void PatchWithReturnModifiers(MethodInfo helper, int indexerCount)
    {
        var importerPatch = new Harmony("com.couchcoop.tests.audio-marshalling.importer");
        var prefixOnlyPatch = new Harmony("com.couchcoop.tests.audio-marshalling.prefix-only");
        var marshallingPatch = new Harmony("com.couchcoop.tests.audio-marshalling.full");
        var signature = new[] { typeof(MethodBase), CecilType("IGenericParameterProvider") };
        var importer = typeof(Harmony).Assembly.GetType("MonoMod.Utils.MMReflectionImporter", throwOnError: true)!
            .GetMethod("ImportReference", signature)!;
        var postfix = new HarmonyMethod(AccessTools.Method(typeof(HostAudioMarshallingTests), nameof(PreserveReturnModifiers)));
        var helperPatched = false;

        // Run strict emission on .NET 9, for example by pointing DOTNET_ROOT_X64 at a .NET 9 install.
        try
        {
            importerPatch.Patch(importer, postfix: postfix);
        }
        catch (PlatformNotSupportedException error)
        {
            Console.WriteLine($"host audio marshalling: emission reproduction skipped (Harmony refuses this runtime: {error.Message})");
            return;
        }

        try
        {
            if (indexerCount > 0)
            {
                ExpectPrefixOnlyFailure(helper, prefixOnlyPatch);
                Check(!HasOwner(helper, prefixOnlyPatch), "failed prefix-only emission registered a patch");
            }

            HostAudioHooks.PatchMarshallingHelper(marshallingPatch, helper);
            helperPatched = true;
            Check(HasOwner(helper, marshallingPatch), "successful marshalling emission registered no patch");
        }
        finally
        {
            // Removing the helper patch rebuilds its wrapper, so restore the importer first.
            importerPatch.Unpatch(importer, HarmonyPatchType.Postfix, importerPatch.Id);
            if (HasOwner(helper, prefixOnlyPatch)) prefixOnlyPatch.Unpatch(helper, HarmonyPatchType.All, prefixOnlyPatch.Id);
            if (helperPatched) marshallingPatch.Unpatch(helper, HarmonyPatchType.All, marshallingPatch.Id);
        }

        Check(!HasOwner(helper, prefixOnlyPatch) && !HasOwner(helper, marshallingPatch),
            "marshalling test left a patch installed");
    }

    private static void ExpectPrefixOnlyFailure(MethodInfo helper, Harmony harmony)
    {
        var prefix = AccessTools.Method(typeof(HostAudioHooks), helper.GetParameters().Length == 3 ? "ProxyCall3" : "ProxyCall5");
        try
        {
            harmony.Patch(helper, prefix: new HarmonyMethod(prefix));
        }
        catch (InvalidOperationException error) when (
            error.Message.Contains("Unexpected null", StringComparison.Ordinal) &&
            error.Message.Contains("get_Item", StringComparison.Ordinal) &&
            error.Message.Contains("modreq(System.Runtime.InteropServices.InAttribute)", StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException("HostAudioMarshalling: prefix-only patch emitted with return modifiers enabled");
    }

    private static bool HasOwner(MethodInfo helper, Harmony harmony)
        => Harmony.GetPatchInfo(helper)?.Owners.Contains(harmony.Id) == true;

    private static Type CecilType(string name)
        => typeof(Harmony).Assembly.GetType("Mono.Cecil." + name, throwOnError: true)!;

    private static void PreserveReturnModifiers(MethodBase __0, object __result)
    {
        if (__0 is not MethodInfo method) return;
        var modifiers = method.ReturnParameter.GetRequiredCustomModifiers();
        if (modifiers.Length == 0) return;

        var referenceType = CecilType("MethodReference");
        var typeReference = CecilType("TypeReference");
        var requiredModifier = CecilType("RequiredModifierType");
        var methodReturn = referenceType.GetProperty("MethodReturnType")!.GetValue(__result)!;
        var returnProperty = methodReturn.GetType().GetProperty("ReturnType")!;
        var returnType = returnProperty.GetValue(methodReturn)!;
        var module = referenceType.GetProperty("Module")!.GetValue(__result)!;
        var importType = module.GetType().GetMethod("ImportReference", [typeof(Type)])!;
        var fullName = typeReference.GetProperty("FullName")!;
        var modifierType = requiredModifier.GetProperty("ModifierType")!;
        var elementType = requiredModifier.GetProperty("ElementType")!;

        var existing = new HashSet<string>(StringComparer.Ordinal);
        for (var current = returnType; requiredModifier.IsInstanceOfType(current); current = elementType.GetValue(current)!)
        {
            existing.Add((string)fullName.GetValue(modifierType.GetValue(current))!);
        }

        foreach (var modifier in modifiers)
        {
            var imported = importType.Invoke(module, [modifier])!;
            if (existing.Add((string)fullName.GetValue(imported)!))
            {
                returnType = Activator.CreateInstance(requiredModifier, imported, returnType)!;
            }
        }

        returnProperty.SetValue(methodReturn, returnType);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("HostAudioMarshalling: " + message);
    }
}
