using System.Collections.Concurrent;
using System.Text.Json;
using CouchCoop.Mod.HostUi;
using CouchHost;

// The host library's part in trouble rows: its state lists them, `connected` drops one, and each change wakes the
// waiting holder. Real rows cannot be made over loopback, which the library does not count.
internal sealed class FakeTroubleLibrary : IAnnouncerHandle
{
    private readonly object _gate = new();
    private readonly List<(string Address, string Code)> _rows = [];
    private readonly SemaphoreSlim _wake = new(0);
    private bool _changed;
    private volatile bool _released;

    /// <summary>The addresses of the <c>connected</c> requests, in the order they came.</summary>
    public ConcurrentQueue<string> Connected { get; } = new();

    public void Trouble(string address, string code = "timeout")
    {
        lock (_gate)
        {
            _rows.RemoveAll(row => row.Address == address);
            _rows.Add((address, code));
        }

        Change();
    }

    private void Change()
    {
        lock (_gate) _changed = true;
        _wake.Release();
    }

    public Status Start() => Status.Ok;

    public Status Stop() => Status.Ok;

    public Status Call(string request, out string response)
    {
        response = "";
        if (_released) return Status.Handle;
        response = "{}";
        using var document = JsonDocument.Parse(request);
        if (document.RootElement.TryGetProperty("connected", out var connected))
        {
            var address = connected.GetProperty("address").GetString()!;
            bool dropped;
            lock (_gate) dropped = _rows.RemoveAll(row => row.Address == address) > 0;
            Connected.Enqueue(address);
            if (dropped) Change();
        }
        else if (document.RootElement.TryGetProperty("state", out _))
        {
            lock (_gate)
            {
                response = JsonSerializer.Serialize(new
                {
                    announcing = true,
                    trouble = _rows.Select(row => new { address = row.Address, code = row.Code, age_s = 1 }),
                });
            }
        }

        return Status.Ok;
    }

    public Status Wait(uint timeoutMs)
    {
        _wake.Wait();
        return _released ? Status.Handle : Status.Ok;
    }

    public Status Poll(out string? changes)
    {
        lock (_gate)
        {
            changes = _changed ? """{"changed":["trouble"]}""" : null;
            _changed = false;
        }

        return Status.Ok;
    }

    public void Dispose()
    {
        _released = true;
        _wake.Release();
    }
}
