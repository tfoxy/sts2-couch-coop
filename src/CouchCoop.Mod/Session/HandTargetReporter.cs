using System.Globalization;
using System.Text;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace CouchCoop.Mod.Session;

public static class HandTargetReporter
{
    private static readonly HandTargetSnapshots<NHandCardHolder> Snapshots = new(Schedule, Engine.GetProcessFrames,
        SeedHand, ReadHolder);

    // The browser server can run in a hot-reloaded assembly. Keep the producer and its viewer count in the game assembly.
    public static IDisposable Subscribe(Action<byte[]> send, Func<bool> allowed) => Snapshots.Subscribe(send, allowed);

    internal static void Removed(Node node) => Record(node, added: false);

    internal static void Record(Node node, bool added)
    {
        SessionHandCapture.TreeChanged(node, added);
        if (Snapshots.HasViewers && node is NHandCardHolder holder) Snapshots.Record(holder);
    }

    internal static void Reseed() => Snapshots.Reseed();

    private static IEnumerable<NHandCardHolder> SeedHand()
        => NPlayerHand.Instance is { } hand && GodotObject.IsInstanceValid(hand) ? WalkHolders(hand) : [];

    private static IEnumerable<NHandCardHolder> WalkHolders(Node node)
    {
        if (node is NHandCardHolder holder) yield return holder;
        foreach (var child in node.GetChildren())
            foreach (var descendant in WalkHolders(child)) yield return descendant;
    }

    private static void Schedule(Action work, Action dropped)
    {
        if (!GameDeferred.Post(() =>
        {
            var result = Error.Unavailable;
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                var callback = Callable.From(() => { if (!CouchCoopMod.HostExiting) work(); });
                GameDeferred.Register(() => result = tree.Connect(SceneTree.SignalName.ProcessFrame, callback,
                    (uint)GodotObject.ConnectFlags.OneShot));
            }
            if (result != Error.Ok) dropped();
        })) dropped();
    }

    private static BrowserHandTarget? ReadHolder(NHandCardHolder holder)
    {
        if (!GodotObject.IsInstanceValid(holder) || !holder.IsInsideTree() || holder.IsQueuedForDeletion()) return null;
        var instanceId = holder.GetInstanceId().ToString(CultureInfo.InvariantCulture);
        bool single;
        try { single = IsSingleTarget(holder.CardModel?.TargetType); }
        catch (Exception) { single = false; }
        return new(instanceId, single);
    }

    // The game centers these cards and shows a targeting arrow.
    internal static bool IsSingleTarget(TargetType? kind) => kind is TargetType.AnyEnemy or TargetType.AnyAlly;
}

internal sealed class HandTargetSnapshots<THolder>(Action<Action, Action> schedule, Func<ulong> frame,
    Func<IEnumerable<THolder>> seed, Func<THolder, BrowserHandTarget?> read) where THolder : class
{
    private readonly object _gate = new();
    private readonly HashSet<Viewer> _viewers = [];
    private readonly Dictionary<THolder, ulong?> _pending = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<THolder, BrowserHandTarget> _holders = new(ReferenceEqualityComparer.Instance);
    private volatile bool _hasViewers;
    private bool _seed = true;
    private bool _scheduled;

    internal bool HasViewers => _hasViewers;

    internal IDisposable Subscribe(Action<byte[]> send, Func<bool> allowed)
    {
        var viewer = new Viewer(this, send, allowed);
        lock (_gate)
        {
            if (!_viewers.Any(current => current.Allowed())) Reset();
            _viewers.Add(viewer);
            _hasViewers = true;
            Schedule();
        }
        return viewer;
    }

    internal void Record(THolder holder)
    {
        lock (_gate)
        {
            if (!_hasViewers) return;
            _pending[holder] = frame();
            Schedule();
        }
    }

    internal void Reseed()
    {
        lock (_gate)
        {
            if (!_hasViewers) return;
            foreach (var holder in _holders.Keys) _pending.TryAdd(holder, null);
            _seed = true;
            Schedule();
        }
    }

    private void Schedule()
    {
        if (_scheduled) return;
        _scheduled = true;
        schedule(ReadFrame, () => { lock (_gate) _scheduled = false; });
    }

    private void ReadFrame()
    {
        Viewer[] recipients;
        byte[] bytes;
        lock (_gate)
        {
            _scheduled = false;
            var viewers = _viewers.Where(viewer => viewer.Allowed()).ToArray();
            if (viewers.Length == 0)
            {
                Reset();
                return;
            }

            if (_seed)
            {
                foreach (var holder in seed()) _pending.TryAdd(holder, null);
                _seed = false;
            }
            var changed = false;
            var currentFrame = frame();
            foreach (var (holder, recordedFrame) in _pending)
            {
                // Seed entries have no stamp. A tree event in this emission must wait for the next frame.
                if (recordedFrame is { } recorded && recorded >= currentFrame) continue;
                _pending.Remove(holder);
                // Entry and exit share one read. A same-frame reparent leaves the holder valid and in the tree.
                if (read(holder) is not { } target)
                    changed |= _holders.Remove(holder);
                else if (_holders.GetValueOrDefault(holder) != target)
                {
                    _holders[holder] = target;
                    changed = true;
                }
            }
            if (_pending.Count != 0) Schedule();
            recipients = viewers.Where(viewer => changed || !viewer.SnapshotSent).ToArray();
            if (recipients.Length == 0) return;
            bytes = Encoding.UTF8.GetBytes(BrowserJson.Serialize(new BrowserHandTargetsEnvelope(_holders.Values.ToArray())));
            foreach (var viewer in recipients) viewer.SnapshotSent = true;
        }

        foreach (var viewer in recipients)
            if (viewer.Allowed()) viewer.Send(bytes);
    }

    private void Reset()
    {
        _pending.Clear();
        _holders.Clear();
        _seed = true;
    }

    private sealed class Viewer(HandTargetSnapshots<THolder> owner, Action<byte[]> send, Func<bool> allowed) : IDisposable
    {
        internal Action<byte[]> Send { get; } = send;
        internal Func<bool> Allowed { get; } = allowed;
        internal bool SnapshotSent { get; set; }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._viewers.Remove(this);
                owner._hasViewers = owner._viewers.Count != 0;
                if (!owner._hasViewers) owner.Reset();
            }
        }
    }
}
