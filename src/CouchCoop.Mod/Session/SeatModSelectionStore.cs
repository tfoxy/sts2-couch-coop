using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Where the host's seat mod choices are remembered between sessions: the ids it EXPLICITLY switched off for
/// its seats, and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// ONLY THE EXPLICIT SET. The cascade — the dependents that go off with a mod — is derived from the dependency
/// graph on every read (<see cref="SeatModSelectionPlan.Resolve"/>), never stored, which is what makes
/// re-enabling a mod bring back exactly what it took. A stored cascade would have to be reconciled every time a
/// subscription changes.
/// </para>
/// <para>
/// EMPTY BY DEFAULT, and empty is what an unreadable, malformed or unknown store returns — a host who has never
/// picked anything, or whose file is corrupt, gets seats with every mod on, which is exactly what shipped before
/// this existed. The JSON uses <see cref="Utf8JsonWriter"/> directly because the mod loads into a trimmed
/// game process.
/// </para>
/// </remarks>
internal static class SeatModSelectionStore
{
    /// <summary>Overrides the file location; also what the unit suite points at a temp path.</summary>
    internal const string PathEnvironmentVariable = CouchCoopStorage.SeatModsPathEnvironmentVariable;
    private const CouchCoopStorage.Key Key = CouchCoopStorage.Key.SeatMods;

    // Named for what it holds, so the file explains itself to whoever opens it while debugging a seat.
    private const string ExplicitlyDisabledProperty = "explicitlyDisabled";

    /// <summary>Read the explicit set. Any failure or unknown content answers an empty set.</summary>
    internal static IReadOnlySet<string> Read() => Read(CouchCoopStorage.Backend);

    /// <summary>Persist the explicit set. Best-effort: a store we cannot write costs the host one re-pick.</summary>
    internal static void Write(IReadOnlyCollection<string> ids) => Write(CouchCoopStorage.Backend, ids);

    internal static IReadOnlySet<string> TryRead(string? path)
        => Read(CouchCoopStorage.FileBackend.ForPath(path));

    internal static void TryWrite(string? path, IReadOnlyCollection<string> ids)
        => Write(CouchCoopStorage.FileBackend.ForPath(path), ids);

    private static IReadOnlySet<string> Read(CouchCoopStorage.IBackend backend)
    {
        var empty = new HashSet<string>(SeatModSelectionPlan.IdComparer);
        try
        {
            if (!backend.Exists(Key)) return empty;
            using var document = CouchCoopStorage.ReadJson(backend, Key);
            if (document is null) return empty;
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(ExplicitlyDisabledProperty, out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return empty;
            }

            var ids = new HashSet<string>(SeatModSelectionPlan.IdComparer);
            foreach (var element in list.EnumerateArray())
            {
                // One element of a shape this build did not write makes the whole file unknown. Keeping the
                // readable half would be guessing at what a newer build meant by the rest — and a guess here
                // is a mod missing from somebody's seat.
                if (element.ValueKind != JsonValueKind.String) return empty;
                var id = element.GetString();
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
            }

            return ids;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return empty;
        }
    }

    private static void Write(CouchCoopStorage.IBackend backend, IReadOnlyCollection<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        try
        {
            // Deduplicated the way ids are compared, and sorted, so the same choice always writes the same bytes.
            var ordered = ids
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(SeatModSelectionPlan.IdComparer)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToList();

            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            writer.WriteStartArray(ExplicitlyDisabledProperty);
            foreach (var id in ordered)
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            backend.WriteText(Key, Encoding.UTF8.GetString(buffer.WrittenSpan));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    internal static string? ResolvePath() => CouchCoopStorage.Legacy.ResolvePath(Key);
}
