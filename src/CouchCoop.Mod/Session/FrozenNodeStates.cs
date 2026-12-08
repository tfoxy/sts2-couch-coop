using System;
using System.Collections.Generic;

namespace CouchCoop.Mod.Session;

/// <summary>First-write-wins prior state, independent of Godot so freeze/thaw round-trips can be tested.</summary>
internal sealed class FrozenNodeStates<T>
{
    private readonly Dictionary<ulong, T> _prior = [];

    public int Count => _prior.Count;
    public bool Contains(ulong id) => _prior.ContainsKey(id);
    public bool Remember(ulong id, T state) => _prior.TryAdd(id, state);
    public bool TryRemove(ulong id, out T state) => _prior.Remove(id, out state!);

    public void Restore(Action<ulong, T> restore)
    {
        foreach (var (id, state) in _prior) restore(id, state);
        _prior.Clear();
    }
}
