using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using static CouchCoop.Mod.Protocol.SessionWire;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    private bool _dragContinuity;
    private bool _hostShaders;
    private volatile bool _profile;
    private volatile bool _prediction;
    private readonly SessionChoices _choices = new();

    private void Downgrade(JsonElement record)
    {
        Exact(record, "type", "viewGeneration", "layer");
        var next = record.GetProperty("layer").GetString();
        Require(_profile && (next == "C" || (_prediction && next == "B")));
        _prediction = false;
        if (next == "B") return;
        _profile = false;
        _choices.Clear();
    }

    private string[] AvailableSessionSeats(bool allowNamedReturn = false)
    {
        if (!_profile || _headlessManager is not { SupportsSessionRelay: true } manager) return [];
        var join = _lobby.DescribeJoin();
        var context = join.Context;
        if (context.IsSingleplayerLobby || context.IsSingleplayerRun || context.IsMainMenu ||
            string.Equals(context.HostName, _viewerName?.Trim(), StringComparison.OrdinalIgnoreCase)) return [];
        var available = manager.DescribeSeats(join.Seats.MaxCouchSeats)
            .Where(seat => !seat.RunFinished && (manager.SessionSeatFree(seat.NetId)
                || (allowNamedReturn && manager.CanReturnToSessionSeat(seat.NetId, _viewerName)))
                && (context.SpawnAllowed || context.MayRejoinNetId(seat.NetId))
                && (!join.Seats.RunInProgress || seat.ProcessLive)
                && _envelopeFactory.RefuseSeatJoin(seat.NetId) is null)
            .Select(seat => seat.NetId).ToHashSet();
        return SessionProfile.Seats.Where(pair => available.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
    }

    private bool Authorized(SessionSelection selection)
        => _profile && _choices.Allows(selection, Environment.TickCount64, _isHeadlessClient)
            && (selection.Kind != "seat" || _isHeadlessClient || AvailableSessionSeats().Contains(selection.Id));

    // The writer has one pending signal, never a backlog of pictures. A blocked network only
    // replaces the pending snapshot. The timer refreshes the last selected picture and controls.
    private async Task PublishProfileAsync(SessionPublication view, Func<bool> current, CancellationToken token)
    {
        var signal = Channel.CreateBounded<bool>(1);
        void Wake() => signal.Writer.TryWrite(true);
        var limit = new SessionObjectWriter(_dragContinuity);
        var identities = new HandIdentityTable { DragContinuity = _dragContinuity };
        using var timer = new Timer(_ => Wake(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
        Func<SessionPicture?> read = () => null;
        IDisposable? subscription = null;
        long lastChoices = -1, lastObjects = -1, grant = -1;
        SessionPicture? last = null;
        try
        {
            while (_profile && current())
            {
                await signal.Reader.ReadAsync(token).ConfigureAwait(false);
                if (!_profile || !current()) return;
                var access = AccessState;
                if (!access.Allowed || access.Generation != grant)
                {
                    _choices.Clear();
                    subscription?.Dispose();
                    subscription = null;
                    read = () => null;
                    last = null;
                    lastChoices = -1;
                    if (!access.Allowed) continue;
                    grant = access.Generation;
                    if (_rendererSwapHost is ISessionFixture fixture)
                        read = () => fixture.Picture;
                    else if (SessionHandCapture.Ready(view.SessionId))
                        subscription = GameMainThread.Invoke(() => SessionHandCapture.Subscribe(view.SessionId!, Wake, identities, out read, () => _prediction));
                }
                bool Granted() => _profile && current() && AccessState is { Allowed: true } now
                    && now.Generation == grant && !token.IsCancellationRequested;
                var now = Environment.TickCount64;
                if (lastChoices < 0 || now - lastChoices >= 150)
                {
                    var seats = AvailableSessionSeats();
                    if (!Granted()) continue;
                    var grantBytes = JsonSerializer.SerializeToUtf8Bytes(_choices.Publish(_generation, seats, now));
                    await SendSessionBytesAsync(grantBytes, Limit, token, Granted).ConfigureAwait(false);
                    lastChoices = now;
                }
                var picture = read();
                if (picture is null || (picture == last && now - lastObjects < 150)) continue;
                // Integer millisecond spacing bounds every rolling second, even across a refresh.
                var wait = lastObjects < 0 ? 0 : 17 - (Environment.TickCount64 - lastObjects);
                if (wait > 0) await Task.Delay((int)wait, token).ConfigureAwait(false);
                if (!Granted() || read() is not { } latest) continue;
                // A held picture can predate a downgrade. Never renew its read-only rows.
                if (!_prediction && latest.Objects.Any(o => o.Group is null))
                    latest = latest with { Objects = latest.Objects.Where(o => o.Group is not null).ToArray() };
                var bytes = limit.Encode(_generation, latest);
                await SendSessionBytesAsync(bytes, ObjectLimit, token, Granted).ConfigureAwait(false);
                last = latest;
                lastObjects = Environment.TickCount64;
            }
        }
        finally
        {
            subscription?.Dispose();
            _choices.Clear();
        }
    }
}

internal sealed class SessionObjectWriter(bool dragContinuity = false)
{
    private uint _sequence;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal byte[] Encode(uint view, SessionPicture picture)
    {
        var sequence = checked(++_sequence);
        byte[] Body(SessionObject[] objects) => JsonSerializer.SerializeToUtf8Bytes(
            new { type = "objects", viewGeneration = view, sequence, frame = picture.Frame, objects }, Json);
        var rows = picture.Objects;
        if (!dragContinuity && rows.Any(o => o.Drag is not null))
            rows = rows.Select(o => o with { Drag = null }).ToArray();
        var bytes = Body(rows);
        return bytes.Length <= ObjectLimit ? bytes : Body([]);
    }
}
