using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Contracts;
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

    private string[] AvailableSessionSeats()
    {
        if (!_profile || _headlessManager is not { SupportsSessionRelay: true } manager) return [];
        var join = _lobby.DescribeJoin();
        var context = join.Context;
        if (context.IsSingleplayerLobby || context.IsSingleplayerRun || context.IsMainMenu ||
            string.Equals(context.HostName, _viewerName?.Trim(), StringComparison.OrdinalIgnoreCase)) return [];
        var seats = _minor1
            ? manager.DescribeSeats(join.Seats.MaxCouchSeats, context.SeatNetIds)
            : manager.DescribeSeats(join.Seats.MaxCouchSeats);
        var statuses = _minor1 && join.Roster is { } roster ? _envelopeFactory.PreviewSeats(roster, seats) : null;
        var available = seats
            .Where(seat => !seat.RunFinished && manager.SessionSeatFree(seat.NetId)
                && (_minor1 ? SessionSeatExists(join, seat.NetId)
                    : context.SpawnAllowed || context.MayRejoinNetId(seat.NetId))
                && (!join.Seats.RunInProgress || seat.ProcessLive)
                && SeatRejection(seat.NetId, statuses) is null)
            .Select(seat => seat.NetId).ToHashSet();
        return SessionProfile.Seats.Where(pair => available.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
    }

    private bool Authorized(SessionSelection selection)
        => _profile && _choices.Allows(selection, Environment.TickCount64, _isHeadlessClient)
            && (selection.Kind != "seat" || _isHeadlessClient || AvailableSessionSeats().Contains(selection.Id));

    // One history and one binding per control link. The publisher and the control
    // loop can observe an access change in either order.
    internal sealed class ProfilePictures(string? sessionId, bool streamIdentity, bool dragContinuity,
        Func<bool> prediction, bool capturePictures, (SessionRenderer Renderer, string Owner)? ownership = null) : IDisposable
    {
        private readonly object _gate = new();
        private readonly HandIdentityTable _identities = new() { DragContinuity = dragContinuity };
        private SessionHandCapture.Viewer? _viewer;
        private Func<SessionPicture?>? _read;
        private string? _stream;
        private long _accessGeneration = -1, _binding;
        private bool _disposed;
        private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(1);

        internal ChannelReader<bool> Signal => _signal.Reader;
        internal void Wake() => _signal.Writer.TryWrite(true);

        internal void Refresh(HostBrowserAccessState access)
        {
            lock (_gate)
            {
                // Remember revocations too, so a late pass cannot resume an older grant.
                if (_disposed || access.Generation <= _accessGeneration) return;
                _accessGeneration = access.Generation;
                _viewer?.Pause();
                _binding++;
                if (!access.Allowed || !capturePictures || !SessionHandCapture.Ready(sessionId)) return;
                if (_viewer?.Resume() == true) return;
                _viewer?.Dispose();
                _viewer = GameMainThread.Invoke(() => SessionHandCapture.Subscribe(sessionId!, Wake, _identities,
                    out _read, streamIdentity, prediction, ownership));
                if (_stream is not null && !_viewer.Bind(_stream)) _stream = null;
            }
        }

        internal void Bind(string streamId)
        {
            lock (_gate)
            {
                if (_disposed || _stream == streamId) return;
                _stream = streamId;
                _binding++;
                if (_viewer is not null && !_viewer.Bind(streamId)) _stream = null;
            }
        }

        internal (SessionPicture? Picture, long Binding) Read()
        {
            lock (_gate) return (_read?.Invoke(), _binding);
        }

        internal bool StillBound(long binding)
        {
            lock (_gate) return binding == _binding && _read?.Invoke() is not null;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _viewer?.Dispose();
                _viewer = null;
                _read = null;
            }
        }
    }

    // The writer has one pending signal, never a backlog of pictures. A blocked network only
    // replaces the pending snapshot. The timer refreshes the last selected picture and controls.
    private async Task PublishProfileAsync(ProfilePictures pictures, Func<bool> current, CancellationToken token)
    {
        var limit = new SessionObjectWriter(_dragContinuity);
        using var timer = new Timer(_ => pictures.Wake(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
        long lastChoices = -1, lastObjects = -1, grant = -1;
        SessionPicture? last = null;
        try
        {
            while (_profile && current())
            {
                await pictures.Signal.ReadAsync(token).ConfigureAwait(false);
                if (!_profile || !current()) return;
                var access = AccessState;
                if (!access.Allowed || access.Generation != grant)
                {
                    _choices.Clear();
                    last = null;
                    lastChoices = -1;
                    pictures.Refresh(access);
                    if (!access.Allowed)
                    {
                        if (_rendererSwapHost is ISessionFixture fixture)
                            await fixture.PicturesPausedAsync(token).ConfigureAwait(false);
                        continue;
                    }
                    grant = access.Generation;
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
                var (picture, _) = pictures.Read();
                if (picture is null || (picture == last && now - lastObjects < 150)) continue;
                // Integer millisecond spacing bounds every rolling second, even across a refresh.
                var wait = lastObjects < 0 ? 0 : 17 - (Environment.TickCount64 - lastObjects);
                if (wait > 0) await Task.Delay((int)wait, token).ConfigureAwait(false);
                var (latest, binding) = pictures.Read();
                if (!Granted() || latest is null) continue;
                // A held picture can predate a downgrade. Never renew its read-only rows.
                if (!_prediction && latest.Objects.Any(o => o.Group is null))
                    latest = latest with { Objects = latest.Objects.Where(o => o.Group is not null).ToArray() };
                var bytes = limit.Encode(_generation, latest);
                // A receipt can change the binding while a record waits for the send gate.
                await SendSessionBytesAsync(bytes, ObjectLimit, token, () => Granted() && pictures.StillBound(binding))
                    .ConfigureAwait(false);
                last = latest;
                lastObjects = Environment.TickCount64;
            }
        }
        finally
        {
            pictures.Dispose();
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
