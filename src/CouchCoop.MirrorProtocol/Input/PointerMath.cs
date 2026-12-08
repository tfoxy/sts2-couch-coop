using CouchCoop.MirrorProtocol.SceneModel;

namespace CouchCoop.MirrorProtocol.Input;

internal static class PointerMath
{
    private const double GameWidth = SceneTreeApplier.MirrorDesignWidth;

    internal static double Clamp(double value, double lo, double hi) => value < lo ? lo : value > hi ? hi : value;

    /// <summary>Clamp a game-space x into the design width.</summary>
    internal static double ClampGameX(double value) => value < 0 ? 0 : value > GameWidth ? GameWidth : value;
}
