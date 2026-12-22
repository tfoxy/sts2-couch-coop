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
    private readonly (SessionPicture? Picture, long At)[] _pictures = new (SessionPicture?, long)[64];
    private readonly HashSet<long> _connections = [];
    private long? _connection;
    private string? _stream;
    private long _sequence;
    private long _frame = -1;
    private bool _ambiguous;

    internal void Connected(long id)
    {
        _connections.Add(id);
        if (_connections.Count > 1 || (_connection is { } old && old != id)) _ambiguous = true;
    }

    internal void Left(long id)
    {
        _connections.Remove(id);
        if (id == _connection) _ambiguous = true;
    }

    internal void Sample(SessionPicture picture, long? at = null)
        => _pictures[picture.Frame % 64] = (picture, at ?? System.Environment.TickCount64);

    internal SessionPicture? Select(long connection, string stream, long sequence, uint frame, long? at = null)
    {
        if (_ambiguous || _connections.Count != 1 || !_connections.Contains(connection)
            || sequence <= _sequence || frame <= _frame || (_stream is not null && _stream != stream)
            || (_connection is { } old && old != connection)) return null;
        _connection = connection;
        _stream = stream;
        _sequence = sequence;
        _frame = frame;
        // A slow worker may still find a buffered low-rate picture long after its
        // grant should expire. Only a timely selection can start periodic refresh.
        var (picture, sampled) = _pictures[frame % 64];
        var age = (at ?? System.Environment.TickCount64) - sampled;
        return picture?.Frame == frame && age is >= 0 and < 500 ? picture : null;
    }
}

public static class SessionHandCapture
{
    private static readonly HashSet<long> Connections = [];
    private static string? _arm;
    private static Viewer? _viewer;

    // The renderer grants only one controlling page. Disposing a stale subscription cannot
    // detach a newer page. A fresh subscription owns new generation and selection tables.
    private sealed class Viewer(Action selected, HandIdentityTable identities, Func<bool>? prediction) : IDisposable
    {
        internal readonly SessionFrameHistory History = new();
        internal readonly HandIdentityTable Identities = identities;
        internal SessionPicture? Latest;
        internal bool Prediction => prediction?.Invoke() == true;
        internal void Notify() => selected();

        public void Dispose() => Interlocked.CompareExchange(ref _viewer, null, this);
    }

    public static bool Ready(string? arm) => arm is not null && Volatile.Read(ref _arm) == arm;

    public static IDisposable Subscribe(string arm, Action selected, HandIdentityTable identities, out Func<SessionPicture?> read,
        Func<bool>? prediction = null)
    {
        // Called through GameMainThread to take a consistent initial connection set.
        if (!Ready(arm)) throw new InvalidOperationException("Capture changed.");
        identities.Sample([]);
        var viewer = new Viewer(selected, identities, prediction);
        foreach (var connection in Connections) viewer.History.Connected(connection);
        Volatile.Write(ref _viewer, viewer);
        read = () => Volatile.Read(ref _viewer) == viewer ? Volatile.Read(ref viewer.Latest) : null;
        return viewer;
    }

    internal static void PresentationChanged(string? session)
    {
        // A changed presentation replaces the stream and its connections, but
        // cannot grant frame association to an arm that did not negotiate it.
        if (_arm is not null && session is not null && session != _arm) Arm(session);
    }

    internal static void Arm(string? arm)
    {
        Volatile.Write(ref _viewer, null);
        Connections.Clear();
        Volatile.Write(ref _arm, arm);
    }

    internal static void Connected(long id)
    {
        if (_arm is null) return;
        Connections.Add(id);
        if (_viewer is not { } viewer) return;
        viewer.History.Connected(id);
        Volatile.Write(ref viewer.Latest, null);
    }

    internal static void Left(long id)
    {
        Connections.Remove(id);
        if (_viewer is not { } viewer) return;
        viewer.History.Left(id);
        Volatile.Write(ref viewer.Latest, null);
    }

    internal static void TreeChanged(Node node, bool added)
    {
        if (_viewer is { } viewer && GodotObject.IsInstanceValid(node)
            && (node is NHandCardHolder || (viewer.Prediction && node.IsInGroup(RenderStreamItemTagger.CreatureReticleGroup))))
        {
            if (added) viewer.Identities.Added(node.GetInstanceId(), node.GetParent()?.GetInstanceId() ?? 0);
            else viewer.Identities.Remove(node.GetInstanceId());
        }
    }

    internal static void Sample(Godot.Collections.Dictionary info)
    {
        if (Volatile.Read(ref _viewer) is not { } viewer || info["session_id"].AsString() != _arm) return;
        var frame = info["frame"].AsInt64();
        if (frame is < 0 or >= uint.MaxValue) return;
        try
        {
            viewer.History.Sample(new((uint)frame, viewer.Identities.Sample(ReadHand(viewer.Prediction, viewer.Identities.DragContinuity))));
        }
        catch (Exception)
        {
            // A scene transition may retire the hand during a callback. Do not pair the prior
            // pose with the new transaction, and do not interfere with the stream itself.
            viewer.History.Sample(new((uint)frame, viewer.Identities.Sample([])));
        }
    }

    internal static void Selected(Godot.Collections.Dictionary info)
    {
        if (Volatile.Read(ref _viewer) is not { } viewer || info["session_id"].AsString() != _arm) return;
        var frame = info["frame"].AsInt64();
        var selected = frame is >= 0 and < uint.MaxValue
            ? viewer.History.Select(info["connection"].AsInt64(), info["stream_id"].AsString(),
                info["seq"].AsInt64(), (uint)frame)
            : null;
        Volatile.Write(ref viewer.Latest, selected);
        viewer.Notify();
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
            // The receiver includes the viewport's stretch and global canvas transform.
            // GetGlobalTransformWithCanvas alone omits both on a scaled presentation.
            var pose = holder.GetViewportTransform() * holder.GetGlobalTransform();
            if (!pose.IsFinite() || !float.IsFinite(pose.Determinant()) || pose.Determinant() == 0
                || !pose.AffineInverse().IsFinite()) continue;
            var local = pose.AffineInverse() * (hit.GetViewportTransform() * hit.GetGlobalTransform());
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
                var pose = target.GetViewportTransform() * target.GetGlobalTransform();
                if (!pose.IsFinite() || pose.Determinant() == 0 || !pose.AffineInverse().IsFinite()) continue;
                result.Add(new(target.GetInstanceId(), target, parent.GetInstanceId(), target.ZIndex,
                    target.GetIndex(), target.IsVisibleInTree(), 32, [0, 0, 1, 1],
                    [pose.X.X, pose.X.Y, pose.Y.X, pose.Y.Y, pose.Origin.X, pose.Origin.Y], Evidence: true));
            }
        }
        return result;
    }
}
