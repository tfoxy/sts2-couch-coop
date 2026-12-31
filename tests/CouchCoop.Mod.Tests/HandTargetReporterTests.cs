using CouchCoop.Mod.Session;
using MegaCrit.Sts2.Core.Entities.Cards;
using static TestAssert.InvalidOperation;

namespace CouchCoop.Mod.Tests;

internal static class HandTargetReporterTests
{
    internal static void Run()
    {
        TargetKinds();
        Console.WriteLine("HandTargetReporterTests: 1 passed.");
    }

    private static void TargetKinds()
    {
        foreach (var kind in Enum.GetValues<TargetType>())
            Assert(HandTargetReporter.IsSingleTarget(kind) == (kind is TargetType.AnyEnemy or TargetType.AnyAlly),
                $"single target classification for {kind}");
        Assert(!HandTargetReporter.IsSingleTarget(null) && !HandTargetReporter.IsSingleTarget((TargetType)int.MaxValue),
            "missing and unknown target kinds are false");
    }
}
