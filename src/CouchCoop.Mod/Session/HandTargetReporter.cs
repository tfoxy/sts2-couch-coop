using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CouchCoop.Mod.Session;

public static class HandTargetReporter
{
    internal static void Removed(Node node) => Record(node, added: false);

    internal static void Record(Node node, bool added) => SessionHandCapture.TreeChanged(node, added);

    // The game centers these cards and shows a targeting arrow.
    internal static bool IsSingleTarget(TargetType? kind) => kind is TargetType.AnyEnemy or TargetType.AnyAlly;
}
