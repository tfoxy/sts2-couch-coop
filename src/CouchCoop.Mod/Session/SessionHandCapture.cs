using System.Globalization;
using System.Text.Json.Serialization;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace CouchCoop.Mod.Session;

// Keep these DTOs and the capture owner in the game assembly across browser server reloads.
// A sample is immutable after publication. No Godot reference crosses to a network writer.
public sealed record SessionDrag(string Id, bool Held);
public sealed record SessionObject(string Handle, uint Generation, string InstanceId, string? Parent,
    string? Group, uint Order, int Flags, uint Bits, float[] Bounds, float[] Pose, float[] Focus, float[] Lift)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SessionDrag? Drag { get; init; }
}
public sealed record SessionPicture(uint Frame, SessionObject[] Objects);

internal sealed record HandVisual(ulong Id, object Card, ulong Parent, int Z, int Index,
    bool Enabled, uint Bits, float[] Bounds, float[] Pose, bool Evidence = false,
    ulong Hand = 0, bool InFan = false, ulong Play = 0);

public sealed class HandIdentityTable
{
    private enum Change { None, Removed, Reattached }

    private readonly record struct Slot(ulong Id, object? Card, ulong Parent, uint Generation,
        ulong Hand, ulong Play, SessionDrag? Drag, Change Change)
    {
        internal Slot Retired => new() { Generation = Generation };
    }

    private readonly Slot[] _slots = new Slot[64];
    private ulong _nextDrag;
    public bool DragContinuity { get; init; }

    // Reparent emits removal and addition before the game creates its live play.
    // Retain a fan candidate through exactly that pair until the next sample.
    internal void Remove(ulong id)
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.Id != id) continue;
            _slots[i] = slot is { Drag.Held: false, Change: Change.None }
                ? slot with { Change = Change.Removed } : slot.Retired;
        }
    }

    internal void Added(ulong id, ulong parent)
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.Id != id) continue;
            _slots[i] = slot.Change == Change.Removed && slot.Hand == parent
                ? slot with { Change = Change.Reattached } : slot.Retired;
        }
    }

    private SessionDrag? DragFor(HandVisual h, Slot previous, bool sameCard)
    {
        if (!DragContinuity || h.Evidence || h.Hand == 0) return null;
        var sameHand = sameCard && previous.Hand == h.Hand;
        if (h.InFan && h.Enabled)
        {
            if (sameHand && previous.Change == Change.None && previous.Parent == h.Parent
                && previous.Drag is { Held: false } source) return source;
            return new("d" + checked(++_nextDrag).ToString(CultureInfo.InvariantCulture), false);
        }
        if (!sameHand || h.Play == 0 || h.Parent != h.Hand || previous.Drag is not { } drag) return null;
        if (drag.Held) return previous.Play == h.Play && previous.Change == Change.None ? drag : null;
        return previous.Change == Change.Reattached && previous.Parent != h.Parent ? drag with { Held = true } : null;
    }

    internal SessionObject[] Sample(IReadOnlyList<HandVisual> hand)
    {
        var active = new HashSet<ulong>();
        if (hand.Count > _slots.Length || hand.Any(h => h.Id == 0 || !active.Add(h.Id)))
        {
            hand = [];
            active.Clear();
        }
        for (var i = 0; i < _slots.Length; i++)
            if (!active.Contains(_slots[i].Id)) _slots[i] = _slots[i].Retired;

        var result = new List<SessionObject>(hand.Count);
        foreach (var h in hand.OrderBy(h => h.Evidence).ThenBy(h => h.Z).ThenBy(h => h.Index))
        {
            var i = Array.FindIndex(_slots, slot => slot.Id == h.Id);
            if (i < 0) i = Array.FindIndex(_slots, slot => slot.Id == 0);
            var previous = _slots[i];
            var generation = previous.Generation;
            var sameCard = previous.Id == h.Id && ReferenceEquals(previous.Card, h.Card);
            if (!sameCard || previous.Parent != h.Parent || previous.Change != Change.None)
                generation = checked(generation + 1);
            var drag = DragFor(h, previous, sameCard);
            _slots[i] = new(h.Id, h.Card, h.Parent, generation, h.Hand, h.Play, drag, Change.None);
            result.Add(new("h" + i.ToString(CultureInfo.InvariantCulture), generation,
                h.Id.ToString(CultureInfo.InvariantCulture), null, h.Evidence ? null : "hand", (uint)result.Count,
                h.Evidence ? (h.Enabled ? 1 : 0) : (h.Enabled && h.Play == 0 ? 15 : 1), h.Bits, h.Bounds, h.Pose,
                [0, 0], [0, h.Evidence ? 0 : -119]) { Drag = drag });
        }
        return result.ToArray();
    }
}

// The two capture callbacks run on the game thread. A texture worker can delay publication
// past later samples, so the selected transaction must resolve its own source picture.
internal sealed class SessionFrameHistory
{
    private readonly record struct Entry(SessionPicture? Picture, long At)
    {
        internal SessionPicture? Fresh(long at) => at - At is >= 0 and < 500 ? Picture : null;
    }

    private readonly Entry[] _pictures = new Entry[64];
    private readonly Dictionary<long, Entry> _selected = [];

    internal void Clear()
    {
        Array.Clear(_pictures);
        _selected.Clear();
    }

    internal void Sample(SessionPicture picture, long at)
        => _pictures[picture.Frame % 64] = new(picture, at);

    private Entry Find(uint frame)
    {
        var entry = _pictures[frame % 64];
        return entry.Picture?.Frame == frame ? entry : default;
    }

    internal SessionPicture? Resolve(uint frame, long at) => Find(frame).Fresh(at);

    // A receipt can outlive the ring slot. Keep the selected pose and its original
    // sample time so binding cannot start a grant once that pose has expired.
    internal SessionPicture? Select(long connection, uint frame, long at)
    {
        var entry = Find(frame);
        var picture = entry.Fresh(at);
        if (picture is null) _selected.Remove(connection);
        else _selected[connection] = entry;
        return picture;
    }

    internal SessionPicture? Selected(long connection, long at) => _selected.GetValueOrDefault(connection).Fresh(at);

    internal void Left(long connection) => _selected.Remove(connection);
}

public static class SessionHandCapture
{
    private readonly record struct Selection(string Stream, long Sequence, uint Frame);

    private static readonly object Gate = new();
    private static readonly Dictionary<long, Selection?> Connections = [];
    private static string? _arm;
    // A fixture can hold capture time still between its one selection and a network receipt.
    private static long? _fixedTime;
    private static long Now => _fixedTime ?? System.Environment.TickCount64;
    // A paused control link retains ownership, but is absent from the sampling set.
    private static readonly List<Viewer> Subscriptions = [];
    private static Viewer[] _viewers = [];

    // Selection and sampling run on the game thread. The gate also protects the
    // subscription set from disposal by the network publisher.
    public sealed class Viewer : IDisposable
    {
        private readonly Action _selected;
        private readonly Func<bool>? _prediction;
        internal readonly SessionFrameHistory History = new();
        internal readonly HandIdentityTable Identities;
        internal readonly bool StreamIdentity;
        internal string? Stream;
        internal readonly (SessionRenderer Renderer, string Owner)? Ownership;
        internal readonly HashSet<long>? PreexistingConnections;
        internal long? LegacyConnection;
        internal bool LegacyLost;
        internal SessionPicture? LegacyGrant;
        internal SessionPicture? Latest;
        internal bool Prediction => _prediction?.Invoke() == true;

        internal Viewer(Action selected, HandIdentityTable identities, Func<bool>? prediction, bool streamIdentity,
            (SessionRenderer Renderer, string Owner)? ownership)
        {
            _selected = selected;
            _prediction = prediction;
            Identities = identities;
            StreamIdentity = streamIdentity;
            Ownership = ownership;
            // The descriptor follows subscription, so none of these can be this viewer's stream.
            if (!streamIdentity && Connections.Count != 0) PreexistingConnections = [.. Connections.Keys];
        }

        internal void TryAdopt(long connection, long now)
        {
            // Without a stream identity we can only infer ownership. A departing device's
            // connection can briefly outlive its renderer claim.
            if (LegacyLost || LegacyConnection is not null || Connections.Count != 1
                || PreexistingConnections?.Contains(connection) == true
                || Connections[connection] is null
                || Ownership is not { } owner || !owner.Renderer.IsSoleOwner(owner.Owner)) return;
            // A valid selection identifies the connection even if its rows have expired.
            LegacyConnection = connection;
            LegacyGrant = History.Selected(connection, now);
            if (LegacyGrant is not null) Publish(LegacyGrant);
        }

        internal void Publish(SessionPicture? picture)
        {
            Volatile.Write(ref Latest, picture);
            _selected();
        }

        public bool Bind(string streamId) => Bind(streamId, null);

        internal bool Bind(string streamId, long? at)
        {
            lock (Gate)
            {
                if (!StreamIdentity || !Subscriptions.Contains(this)) return false;
                if (Stream == streamId) return true;
                Stream = null;
                // The receipt can name a stream whose first selection was already sent.
                // Keep the first owner if another viewer names that same stream.
                if (Subscriptions.Any(v => v.Stream == streamId))
                {
                    Publish(null);
                    return false;
                }
                Stream = streamId;
                var (connection, selection) = Connections.FirstOrDefault(pair => pair.Value?.Stream == streamId);
                Publish(selection is null ? null : History.Selected(connection, at ?? Now));
                return true;
            }
        }

        public void Pause()
        {
            lock (Gate)
            {
                if (!_viewers.Contains(this)) return;
                Volatile.Write(ref _viewers, _viewers.Where(v => v != this).ToArray());
                History.Clear();
                LegacyGrant = null;
                Volatile.Write(ref Latest, null);
            }
        }

        public bool Resume()
        {
            lock (Gate)
            {
                if (!Subscriptions.Contains(this)) return false;
                if (!_viewers.Contains(this))
                {
                    Identities.Sample([]);
                    Volatile.Write(ref _viewers, [.. _viewers, this]);
                }
                return true;
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                Pause();
                Subscriptions.Remove(this);
            }
        }
    }

    public static bool Ready(string? arm) => arm is not null && Volatile.Read(ref _arm) == arm;

    public static Viewer Subscribe(string arm, Action selected, HandIdentityTable identities, out Func<SessionPicture?> read,
        bool streamIdentity = false, Func<bool>? prediction = null, (SessionRenderer Renderer, string Owner)? ownership = null)
    {
        // Called through GameMainThread to take a consistent initial connection set.
        lock (Gate)
        {
            if (!Ready(arm)) throw new InvalidOperationException("Capture changed.");
            identities.Sample([]);
            var viewer = new Viewer(selected, identities, prediction, streamIdentity, ownership);
            Subscriptions.Add(viewer);
            Volatile.Write(ref _viewers, [.. _viewers, viewer]);
            read = () => Volatile.Read(ref _viewers).Contains(viewer) ? Volatile.Read(ref viewer.Latest) : null;
            return viewer;
        }
    }

    internal static void PresentationChanged(string? session)
    {
        // A changed presentation replaces the stream and its connections, but
        // cannot grant frame association to an arm that did not negotiate it.
        if (_arm is not null && session is not null && session != _arm) Arm(session);
    }

    internal static void Arm(string? arm, long? fixedTime = null)
    {
        lock (Gate)
        {
            Volatile.Write(ref _viewers, []);
            foreach (var viewer in Subscriptions) viewer.History.Clear();
            Subscriptions.Clear();
            Connections.Clear();
            _fixedTime = fixedTime;
            Volatile.Write(ref _arm, arm);
        }
    }

    internal static void Connected(long id)
    {
        lock (Gate)
        {
            if (_arm is null || !Connections.TryAdd(id, null)) return;
            if (Connections.Count <= 1) return;
            foreach (var viewer in Subscriptions)
            {
                if (viewer.StreamIdentity) continue;
                if (viewer.LegacyConnection is not null) viewer.Publish(null);
                // Two new connections are indistinguishable even after one leaves.
                // An old connection still closing during a rejoin is never a candidate.
                else if (Connections.Count - (viewer.PreexistingConnections?.Count ?? 0) > 1)
                    viewer.LegacyLost = true;
            }
        }
    }

    internal static void OwnerReleased(SessionRenderer renderer, long? at)
    {
        lock (Gate)
        {
            if (Connections.Count != 1) return;
            var connection = Connections.Keys.First();
            foreach (var viewer in _viewers)
                if (!viewer.StreamIdentity && viewer.Ownership?.Renderer == renderer)
                    viewer.TryAdopt(connection, at ?? Now);
        }
    }

    internal static void Left(long id, long? at = null)
    {
        lock (Gate)
        {
            if (!Connections.Remove(id, out var selection)) return;
            foreach (var viewer in Subscriptions)
            {
                viewer.History.Left(id);
                if (viewer.StreamIdentity)
                {
                    if (selection is { } known && viewer.Stream == known.Stream) viewer.Publish(null);
                    continue;
                }
                viewer.PreexistingConnections?.Remove(id);
                if (viewer.LegacyConnection == id)
                {
                    viewer.LegacyLost = true;
                    viewer.LegacyGrant = null;
                }
                if (Connections.Count == 1 && viewer.LegacyConnection is null)
                    viewer.TryAdopt(Connections.Keys.First(), at ?? Now);
                else if (Connections.Count <= 1)
                    viewer.Publish(viewer.LegacyGrant);
            }
        }
    }

    internal static void TreeChanged(Node node, bool added)
    {
        if (Volatile.Read(ref _viewers).Length == 0) return;
        lock (Gate)
        {
            if (_viewers.Length == 0 || !GodotObject.IsInstanceValid(node)) return;
            foreach (var viewer in _viewers)
            {
                if (node is not NHandCardHolder && !(viewer.Prediction && node.IsInGroup(RenderStreamItemTagger.CreatureReticleGroup)))
                    continue;
                if (added) viewer.Identities.Added(node.GetInstanceId(), node.GetParent()?.GetInstanceId() ?? 0);
                else viewer.Identities.Remove(node.GetInstanceId());
            }
        }
    }

    internal static void Sample(Godot.Collections.Dictionary info)
    {
        if (Volatile.Read(ref _viewers).Length == 0 || info["session_id"].AsString() != _arm) return;
        var frame = info["frame"].AsInt64();
        if (frame is < 0 or >= uint.MaxValue) return;
        Sample((uint)frame, ReadHand);
    }

    internal static void Sample(uint frame, Func<bool, bool, IReadOnlyList<HandVisual>> readHand, long? at = null)
    {
        lock (Gate)
        {
            foreach (var viewer in _viewers)
            {
                try
                {
                    viewer.History.Sample(new(frame, viewer.Identities.Sample(readHand(viewer.Prediction, viewer.Identities.DragContinuity))),
                        at ?? Now);
                }
                catch (Exception)
                {
                    // A scene transition may retire the hand during a callback. Do not pair the prior
                    // pose with the new transaction, and do not interfere with the stream itself.
                    viewer.History.Sample(new(frame, viewer.Identities.Sample([])), at ?? Now);
                }
            }
        }
    }

    // A game-free capture fixture supplies the rows for its own static control.
    internal static void SamplePicture(SessionPicture picture)
    {
        lock (Gate)
            foreach (var viewer in _viewers)
                viewer.History.Sample(picture, Now);
    }

    internal static void Selected(Godot.Collections.Dictionary info)
    {
        if (Volatile.Read(ref _viewers).Length == 0 || info["session_id"].AsString() != _arm) return;
        Selected(info["connection"].AsInt64(), info["stream_id"].AsString(), info["seq"].AsInt64(), info["frame"].AsInt64());
    }

    internal static void Selected(long connection, string stream, long sequence, long frame, long? at = null)
    {
        lock (Gate)
        {
            if (_viewers.Length == 0 || !Connections.TryGetValue(connection, out var previous)) return;
            var valid = frame is >= 0 and < uint.MaxValue && sequence > 0
                && (previous is not { } old || (old.Stream == stream && sequence > old.Sequence && frame > old.Frame));
            if (valid) Connections[connection] = new Selection(stream, sequence, (uint)frame);
            // An invalid selection retires the affected grant without replacing the newest
            // valid cached selection or clearing the grant of another connection's viewer.
            var now = at ?? Now;
            foreach (var viewer in _viewers)
            {
                if (viewer.StreamIdentity)
                {
                    var picture = valid ? viewer.History.Select(connection, (uint)frame, now) : null;
                    if (viewer.Stream == (previous?.Stream ?? stream))
                        viewer.Publish(picture);
                    continue;
                }
                if (viewer.LegacyLost || (viewer.LegacyConnection is { } id && id != connection)) continue;
                if (viewer.LegacyConnection is null)
                {
                    if (valid)
                    {
                        viewer.History.Select(connection, (uint)frame, now);
                        viewer.TryAdopt(connection, now);
                    }
                    continue;
                }
                viewer.LegacyGrant = valid ? viewer.History.Resolve((uint)frame, now) : null;
                if (Connections.Count == 1) viewer.Publish(viewer.LegacyGrant);
            }
        }
    }

    // A previously queued card can still be a child of the hand. Only the
    // active mouse play can authorize its own holder to keep a contact.
    private static NMouseCardPlay? MousePlay(NPlayerHand hand)
    {
        if (!hand.InCardPlay) return null;
        NMouseCardPlay? active = null;
        foreach (var child in hand.GetChildren())
        {
            if (child is not NCardPlay play || !GodotObject.IsInstanceValid(play)
                || play.IsQueuedForDeletion() || !play.IsInsideTree()) continue;
            if (active is not null || play is not NMouseCardPlay mouse) return null;
            active = mouse;
        }
        return active;
    }

    internal static ulong HeldPlay(ulong play, ulong owner, ulong holder, bool underHand, bool awaiting, bool enabled)
        => owner == holder && underHand && awaiting && enabled ? play : 0;

    // Hand and reticle poses use the streamed presentation's pixels: canvas * global.
    // The physical window's stretch and letterbox margin are both outside that picture.
    internal static Transform2D PicturePose(Transform2D canvas, Transform2D global)
        => canvas * global;

    private static Transform2D PicturePose(CanvasItem item)
        => PicturePose(item.GetCanvasTransform(), item.GetGlobalTransform());

    private static IReadOnlyList<HandVisual> ReadHand(bool prediction, bool continuity)
    {
        if (NPlayerHand.Instance is not { } hand || !GodotObject.IsInstanceValid(hand)
            || !hand.IsInsideTree() || !hand.IsVisibleInTree()) return [];
        var tree = hand.GetTree();
        bool Visible(string group) => tree.GetNodesInGroup(group).OfType<CanvasItem>().Any(n => n.IsVisibleInTree());
        if (Visible(RenderStreamItemTagger.HandCoverGroup) || Visible(RenderStreamItemTagger.HandChoiceGroup)) return [];
        var arrow = Visible(RenderStreamItemTagger.TargetingArrowGroup);
        var reticle = Visible(RenderStreamItemTagger.CreatureReticleGroup);
        var result = new List<HandVisual>();
        var play = continuity ? MousePlay(hand) : null;
        var owner = play?.Holder is { } current && GodotObject.IsInstanceValid(current) ? current.GetInstanceId() : 0;
        var handId = continuity ? hand.GetInstanceId() : 0;
        // Tagging already indexed the tree. Visit only holders, including a held card
        // reparented to the hand root, instead of traversing every animated descendant.
        foreach (var holder in tree.GetNodesInGroup(RenderStreamItemTagger.HandHolderGroup).OfType<NHandCardHolder>())
        {
            if (!hand.IsAncestorOf(holder) || holder.IsQueuedForDeletion() || !holder.IsVisibleInTree() || holder.CardModel is not { } card
                || holder.GetNodeOrNull<NClickableControl>("Hitbox") is not { } hit || !hit.IsVisibleInTree()) continue;
            var pose = PicturePose(holder);
            if (!pose.IsFinite() || !float.IsFinite(pose.Determinant()) || pose.Determinant() == 0
                || !pose.AffineInverse().IsFinite()) continue;
            var local = pose.AffineInverse() * PicturePose(hit);
            var box = local * new Rect2(Vector2.Zero, hit.Size);
            if (!box.Position.IsFinite() || !box.Size.IsFinite() || !box.HasArea()) continue;
            var parent = holder.GetParent();
            var inFan = parent == hand.CardHolderContainer;
            var id = holder.GetInstanceId();
            var heldPlay = play is null ? 0 : HeldPlay(play.GetInstanceId(), owner, id, parent == hand,
                hand.IsAwaitingPlay(holder), hit.IsEnabled);
            var bits = (HandTargetReporter.IsSingleTarget(card.TargetType) ? 1u : 0u)
                | (inFan ? 2u : parent == hand ? 4u : 0u) | (arrow ? 8u : 0u) | (reticle ? 16u : 0u);
            result.Add(new(id, card, parent.GetInstanceId(), holder.ZIndex, holder.GetIndex(),
                hit.IsEnabled && hit.MouseFilter != Control.MouseFilterEnum.Ignore, bits,
                [box.Position.X, box.Position.Y, box.Size.X, box.Size.Y],
                [pose.X.X, pose.X.Y, pose.Y.X, pose.Y.Y, pose.Origin.X, pose.Origin.Y],
                Hand: handId, InFan: inFan, Play: heldPlay));
        }
        if (prediction && result.Count != 0)
        {
            // The receiver measures the commands at the applied picture, even if the
            // root is hidden. The unit square identifies a local basis and is never hit-tested.
            foreach (var target in tree.GetNodesInGroup(RenderStreamItemTagger.CreatureReticleGroup).OfType<CanvasItem>())
            {
                if (!target.IsInsideTree() || target.IsQueuedForDeletion() || target.GetParent() is not { } parent) continue;
                var pose = PicturePose(target);
                if (!pose.IsFinite() || pose.Determinant() == 0 || !pose.AffineInverse().IsFinite()) continue;
                result.Add(new(target.GetInstanceId(), target, parent.GetInstanceId(), target.ZIndex,
                    target.GetIndex(), target.IsVisibleInTree(), 32, [0, 0, 1, 1],
                    [pose.X.X, pose.X.Y, pose.Y.X, pose.Y.Y, pose.Origin.X, pose.Origin.Y], Evidence: true));
            }
        }
        return result;
    }
}
