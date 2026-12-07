using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Session;

internal readonly record struct StreamIntentFrames<TFrame>(
    ulong GlyphId, string Animation, IReadOnlyList<RenderStreamFlipbookFrame<TFrame>> Frames, Action<TFrame> Pin);

/// <summary>Freezes a tracked intent while its glyph can be replayed as a flip-book.</summary>
internal sealed class CouchCoopStreamIntentAnnouncer<TFrame>(
    Func<Action, Action> subscribe, Action<Action> nextFrame,
    Action<RenderStreamFlipbook<TFrame>> begin, Action<long> cancel)
{
    private sealed class Intent(Func<StreamIntentFrames<TFrame>?> read, Action freeze, Action thaw)
    {
        internal readonly Func<StreamIntentFrames<TFrame>?> Read = read;
        internal readonly Action Freeze = freeze;
        internal readonly Action Thaw = thaw;
        internal StreamIntentFrames<TFrame>? Frames;
        internal long Id;
    }

    private readonly Dictionary<ulong, Intent> _intents = [];
    private Action? _unsubscribe;
    private bool _refreshPending;
    private int _generation;
    private long _nextId;

    internal void Activate() => _unsubscribe ??= subscribe(ScheduleRefresh);

    internal void Track(ulong id, Func<StreamIntentFrames<TFrame>?> read, Action freeze, Action thaw)
    {
        if (_unsubscribe is null) return;
        var intent = new Intent(read, freeze, thaw);
        if (_intents.TryAdd(id, intent)) Refresh(intent);
    }

    internal void Remove(ulong id)
    {
        if (_intents.Remove(id, out var intent)) Stop(intent);
    }

    internal void Deactivate()
    {
        var unsubscribe = _unsubscribe;
        _unsubscribe = null;
        _refreshPending = false;
        _generation++;
        unsubscribe?.Invoke();
        foreach (var intent in _intents.Values) Stop(intent);
        _intents.Clear();
    }

    internal void ScheduleRefresh()
    {
        if (_unsubscribe is null || _refreshPending || _intents.Count == 0) return;
        var generation = _generation;
        _refreshPending = true;
        nextFrame(() =>
        {
            if (generation != _generation) return;
            _refreshPending = false;
            foreach (var intent in _intents.Values) Refresh(intent);
        });
    }

    private void Refresh(Intent intent)
    {
        if (intent.Read() is not { Frames.Count: > 0 } animation)
        {
            Stop(intent);
            return;
        }
        // Capture retains live flip-books and replays them to granted viewers on join and resync, so announce once per change.
        if (intent.Frames is { } previous && animation.GlyphId == previous.GlyphId
            && animation.Animation == previous.Animation && animation.Frames.SequenceEqual(previous.Frames)) return;

        if (intent.Id == 0) intent.Freeze();
        else cancel(intent.Id);

        // Capture must see the texture upsert and its replacement flip-book in the same frame.
        animation.Pin(animation.Frames[0].Texture);
        intent.Id = ++_nextId;
        intent.Frames = animation;
        begin(new(intent.Id, animation.GlyphId, animation.Frames, EmbeddableIntentFrames.Fps, Loop: true));
    }

    private void Stop(Intent intent)
    {
        if (intent.Id == 0) return;
        cancel(intent.Id);
        intent.Id = 0;
        intent.Frames = null;
        intent.Thaw();
    }
}
