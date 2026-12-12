using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

/// <summary>
/// What the browser server does with each roster the roster observer reads: on a change, republish the names and re-send
/// every connection's session; and once the game has left both the run and any lobby, reap the detached seats.
/// </summary>
/// <remarks>
/// The effects are injected so the decisions are testable without a server, a game or a seat process. Not thread-safe
/// across calls: <see cref="Apply"/> is called one roster at a time (the server serialises them), while
/// <see cref="Reset"/> may come from any thread.
/// </remarks>
public sealed class CouchCoopRosterReaction(
    Action<IReadOnlyList<(ulong NetId, string Name)>>? publishNames,
    Action resendSessions,
    Action? reapDetachedSeats,
    Action<string>? log = null)
{
    private readonly Action<string> _log = log ?? CouchCoopLog.Stderr;
    private readonly object _gate = new();
    private RosterFacts? _lastRoster;

    /// <summary>
    /// Forget the last roster, so the next read counts as a change. Called when the observer that produced it stops:
    /// the next observer must be free to re-broadcast the very first roster it reads.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _lastRoster = null;
        }
    }

    /// <summary>Apply one roster: the change broadcast first, then the reap, in the order the join screen needs them.</summary>
    public void Apply(RosterFacts roster)
    {
        ArgumentNullException.ThrowIfNull(roster);
        RebroadcastIfChanged(roster);
        if (reapDetachedSeats is not null && CouchCoopRosterChange.HasLeftRunAndLobby(roster))
        {
            reapDetachedSeats();
        }
    }

    private void RebroadcastIfChanged(RosterFacts roster)
    {
        lock (_gate)
        {
            if (roster == _lastRoster)
            {
                return;
            }

            _lastRoster = roster;
        }

        // Merge changed names on the host and send the roster over the pipe to ready seats. The join
        // handler also publishes so the next seat gets current names even if the roster changed while
        // nobody was using the browser.
        if (publishNames is not null)
        {
            try
            {
                publishNames(CouchCoopLobbyParticipation.RosterNames(roster));
            }
            catch (Exception exception)
            {
                // Naming is cosmetic: never let it break the session rebroadcast this method exists for.
                _log($"publishing roster names failed: {exception.GetType().Name}: {exception.Message}");
            }
        }

        resendSessions();
    }
}
