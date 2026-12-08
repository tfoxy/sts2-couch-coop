using System.Text.Json;

namespace CouchCoop.MirrorProtocol;

internal static class JsonValueFacts
{
    /// <summary>TS <c>x === true</c>: only an explicit JSON true.</summary>
    internal static bool IsTrue(JsonElement? v) => v is { ValueKind: JsonValueKind.True };
}
