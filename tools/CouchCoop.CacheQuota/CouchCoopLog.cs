namespace CouchCoop.Mod.Session;

// The sidecar is BCL-only: the mod's CouchCoopLog also reaches the STS2 logger, which needs the engine.
internal static class CouchCoopLog
{
    public static void Stderr(string message) => Console.Error.WriteLine(message);
}
