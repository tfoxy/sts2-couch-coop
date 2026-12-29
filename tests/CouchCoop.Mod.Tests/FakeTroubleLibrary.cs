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
    private string _verdict = "unknown";
    private string _busy = "";
    private string _result = "";
    private bool _announcing = true;
    private string? _host;
    private long _hostRevision;
    private readonly HashSet<string> _changed = [];
    private volatile bool _released;

    /// <summary>The addresses of the <c>connected</c> requests, in the order they came.</summary>
    public ConcurrentQueue<string> Connected { get; } = new();
    public ConcurrentQueue<string> FirewallRequests { get; } = new();
    public ConcurrentQueue<string?> ReadHosts { get; } = new();
    public SemaphoreSlim ReadRequested { get; } = new(0);
    public Status ReadStatus { get; set; } = Status.Ok;
    public event Action? HostChanged;
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Thread? FixThread { get; private set; }
    public bool IgnoreFix { get; set; }

    public void Firewall(string verdict, string busy = "", bool announcing = true, string result = "")
    {
        lock (_gate)
        {
            _verdict = verdict;
            _busy = busy;
            _result = result;
            _announcing = announcing;
        }

        Change("firewall");
    }

    public void Trouble(string address, string code = "timeout")
    {
        lock (_gate)
        {
            _rows.RemoveAll(row => row.Address == address);
            _rows.Add((address, code));
        }

        Change();
    }

    private void Change(string name = "trouble")
    {
        lock (_gate) _changed.Add(name);
        _wake.Release();
    }

    public Status Start() => Status.Ok;

    public Status Stop() => Status.Ok;

    public Status Configure(string request, out string response)
    {
        response = "{}";
        using var document = JsonDocument.Parse(request);
        if (!document.RootElement.TryGetProperty("configure", out var configure) ||
            !configure.TryGetProperty("host", out var host)) return Status.Ok;
        lock (_gate)
        {
            if (host.GetString() == _host) return Status.Ok;
            var hadHost = _host is not null;
            _host = host.GetString();
            _hostRevision++;
            if (!hadHost) return Status.Ok;
            var changed = _verdict != "unknown" || _result != "";
            _verdict = "unknown";
            _result = "";
            HostChanged?.Invoke();
            if (changed) Change("firewall");
        }
        return Status.Ok;
    }

    public long? ReadFirewall(long? previous, Action<string> log)
    {
        lock (_gate) return HostAnnouncer.ReadFirewall(this, previous, _hostRevision, log);
    }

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
        else if (document.RootElement.TryGetProperty("firewall", out var requestKind))
        {
            FirewallRequests.Enqueue(requestKind.GetString()!);
            if (requestKind.GetString() == "read")
            {
                ReadHosts.Enqueue(_host);
                ReadRequested.Release();
                return ReadStatus;
            }
            if (requestKind.GetString() == "fix" && !IgnoreFix)
            {
                lock (_gate)
                {
                    FixThread = Thread.CurrentThread;
                    _busy = "fix";
                    _result = "";
                }
            }
        }
        else if (document.RootElement.TryGetProperty("state", out _))
        {
            lock (_gate)
            {
                response = JsonSerializer.Serialize(new
                {
                    announcing = _announcing,
                    trouble = _rows.Select(row => new { address = row.Address, code = row.Code, age_s = 1 }),
                    firewall = new { verdict = _verdict, busy = _busy, result = _result },
                });
            }
        }

        return Status.Ok;
    }

    public Status Wait(uint timeoutMs)
    {
        Waiting.TrySetResult();
        _wake.Wait();
        return _released ? Status.Handle : Status.Ok;
    }

    public Status Poll(out string? changes)
    {
        lock (_gate)
        {
            changes = _changed.Count == 0 ? null : JsonSerializer.Serialize(new { changed = _changed });
            _changed.Clear();
        }

        return Status.Ok;
    }

    public void Dispose()
    {
        _released = true;
        _wake.Release();
    }
}
