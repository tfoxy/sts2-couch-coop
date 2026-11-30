using System.Reflection;
using CouchCoop.Mod.Session;

internal static class RenderStreamWarmupInventoryTests
{
    internal sealed record Coverage(int Total, string[] Uncovered);

    // JIT inventories canonicalize reference generic arguments. Overloads are compared by method name.
    private static string TypeName(Type type, bool argument = false)
    {
        if (argument && !type.IsValueType) return "System.__Canon";
        if (!type.IsConstructedGenericType) return type.FullName!;
        return type.GetGenericTypeDefinition().FullName + "["
            + string.Join(",", type.GenericTypeArguments.Select(value => TypeName(value, argument: true))) + "]";
    }

    internal static Coverage Compare(IEnumerable<string> inventory, IEnumerable<MethodBase> prepared)
    {
        var names = prepared.Select(method => $"{TypeName(method.DeclaringType!)}::{method.Name}").ToHashSet();
        var rows = inventory.Where(line => line.StartsWith("- [CouchCoop.Mod] ", StringComparison.Ordinal)
            && line.Contains("(main)", StringComparison.Ordinal)).ToArray();
        var uncovered = rows.Where(line =>
        {
            var signature = line[..line.IndexOf(" — ", StringComparison.Ordinal)];
            var separator = signature.IndexOf("::", StringComparison.Ordinal);
            var typeStart = signature.LastIndexOf(' ', separator) + 1;
            var methodEnd = signature.IndexOf('(', separator);
            var type = signature[typeStart..separator].Replace('/', '+');
            var method = signature[(separator + 2)..methodEnd];
            return !names.Contains($"{type}::{method}");
        }).ToArray();
        return new(rows.Length, uncovered);
    }

    public static void Run()
    {
        var method = typeof(Fixture).GetMethod(nameof(Fixture.Covered))!;
        var type = typeof(Fixture).FullName!;
        var coverage = Compare(
        [
            $"- [CouchCoop.Mod] void [CouchCoop.Mod] {type}::Covered()[MinOptJitted] — run 1: +1 (main)",
            $"- [CouchCoop.Mod] void [CouchCoop.Mod] {type}::Missing()[MinOptJitted] — run 1: +2 (main)",
            $"- [CouchCoop.Mod] void [CouchCoop.Mod] {type}::WorkerOnly()[MinOptJitted] — run 1: +3 (worker)",
            "- [CouchCoop.Spirectl] void Other::Ignored() — run 1: +4 (main)",
        ], [method]);
        if (coverage.Total != 2 || coverage.Uncovered.Length != 1 || !coverage.Uncovered[0].Contains("::Missing()"))
            throw new InvalidOperationException("inventory reports only uncovered couch main-thread methods");
        var generic = typeof(GenericFixture<string>).GetMethod(nameof(GenericFixture<string>.Covered))!;
        var normalized = Compare(
        [
            $"- [CouchCoop.Mod] void [CouchCoop.Mod] {typeof(GenericFixture<>).FullName!.Replace('+', '/')}[System.__Canon]::Covered()[MinOptJitted] — run 1: +1 (main)",
        ], [generic]);
        if (normalized.Total != 1 || normalized.Uncovered.Length != 0)
            throw new InvalidOperationException("inventory normalizes nested types and canonical reference arguments");
        Console.WriteLine("render stream warmup inventory: 2 checks passed");
    }

    public static void Report(string inventoryPath)
    {
        var prepared = RenderStreamWarmup.Types.SelectMany(RenderStreamWarmup.DeclaredMethods)
            .Where(RenderStreamWarmup.CanPrepare).Distinct();
        var coverage = Compare(File.ReadLines(inventoryPath), prepared);
        if (coverage.Total == 0) throw new InvalidOperationException("inventory has no couch main-thread rows");
        Console.WriteLine($"warmup inventory coverage (type + method name): "
            + $"{coverage.Total - coverage.Uncovered.Length}/{coverage.Total} couch main-thread rows");
        foreach (var row in coverage.Uncovered) Console.WriteLine($"uncovered: {row}");
    }

    private static class Fixture
    {
        public static void Covered() { }
    }

    private static class GenericFixture<T>
    {
        public static void Covered() { }
    }
}
