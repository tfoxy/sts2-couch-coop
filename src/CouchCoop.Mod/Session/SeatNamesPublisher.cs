using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Session;

/// <summary>Sends the current roster to each ready seat and repairs missed deliveries on existing status reports.</summary>
internal sealed class SeatNamesPublisher(Action<string>? log = null)
{
    // A healthy heartbeat must be able to queue names while the manager is busy launching another seat.
    private readonly object _gate = new();
    private readonly Dictionary<(int Slot, long Generation), Seat> _seats = [];
    private readonly Action<string> _log = log ?? CouchCoopLog.Stderr;
    private SeatNamesRoster? _current;

    internal void Register(int slot, long generation, string pipe, string token)
    {
        lock (_gate) _seats.Add((slot, generation), new(slot, generation, pipe, token));
    }

    internal void Forget(int slot, long generation)
    {
        lock (_gate)
        {
            if (_seats.Remove((slot, generation), out var seat)) seat.Pending = null;
        }
    }

    internal void Publish(SeatNamesRoster roster)
    {
        lock (_gate)
        {
            _current = roster;
            foreach (var seat in _seats.Values)
            {
                if (seat.Ready && !seat.Unavailable) Queue(seat, roster);
            }
        }
    }

    internal Task? Observe(HeadlessConnectionControlSnapshot snapshot)
    {
        lock (_gate)
        {
            if (snapshot.Status is not { } status
                || !_seats.TryGetValue((snapshot.Slot, snapshot.Generation), out var seat)
                || status.Sequence <= seat.LastStatusSequence)
                return null;

            seat.LastStatusSequence = status.Sequence;
            seat.Unavailable |= status.NamesUnavailable;
            var wasReady = seat.Ready;
            seat.Ready = status.RelayReady && !snapshot.ShutdownRequested;
            if (!seat.Ready || seat.Unavailable)
            {
                seat.Pending = null;
                return null;
            }

            if (_current is { } current
                && (!wasReady || (seat.Worker is null && status.NamesHash != current.Hash)))
                return Queue(seat, current);

            return null;
        }
    }

    private Task Queue(Seat seat, SeatNamesRoster roster)
    {
        seat.Pending = roster;
        return seat.Worker ??= Task.Run(() => SendPendingAsync(seat));
    }

    private async Task SendPendingAsync(Seat seat)
    {
        while (true)
        {
            SeatNamesRoster roster;
            lock (_gate)
            {
                if (seat.Pending is not { } next)
                {
                    seat.Worker = null;
                    return;
                }
                roster = next;
                seat.Pending = null;
            }

            if (roster.Truncated && !seat.LoggedTruncation)
            {
                seat.LoggedTruncation = true;
                _log($"seat names roster cut to fit the pipe limit: slot={seat.Slot} generation={seat.Generation}");
            }

            if (!await SeatBrowserPipe.PushNamesAsync(seat.Pipe, seat.Token, ++seat.SendSequence, roster.Body)
                    .ConfigureAwait(false) && !seat.LoggedFailure)
            {
                seat.LoggedFailure = true;
                _log($"seat names delivery failed: slot={seat.Slot} generation={seat.Generation}");
            }
        }
    }

    private sealed class Seat(int slot, long generation, string pipe, string token)
    {
        public int Slot { get; } = slot;
        public long Generation { get; } = generation;
        public string Pipe { get; } = pipe;
        public string Token { get; } = token;
        public Task? Worker;
        public SeatNamesRoster? Pending;
        public long SendSequence, LastStatusSequence;
        public bool Ready, Unavailable, LoggedFailure, LoggedTruncation;
    }
}
