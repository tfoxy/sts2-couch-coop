using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Runtime;
using CouchHost;

// Announcing this PC while players can join. A fake stands in for the library's handle everywhere but in the one
// child process, which runs the real one without a `configure`: nothing here puts an announcement on the network.
internal static class HostAnnouncerTests
{
    public const string RealLibraryChildVerb = "host-announcer-real-library";

    private const string Configure = """{"configure":{}}""";
    private const string AnnounceOn = """{"announce":true}""";
    private const string AnnounceOff = """{"announce":false}""";
    private static readonly Func<string> MakeConfigure = () => Configure;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public static async Task RunAsync()
    {
        await AnnouncesAndGivesTheHandleBack();
        await GivesTheStateAfterAChange();
        await AStartedHostIsAnnounced();
        await AHostThatCannotStartIsNotAnnounced();
        await AnEndDuringTheSetUpDoesNotWaitOnTheCaller();
        await AnEndDuringTheConfigureDoesNotAnnounce();
        await TheConfigureRequestIsMadeOnTheAnnouncersThread();
        await TellsTheQueuedAddressesBeforeTheEnd();
        await TellsAnAddressAcceptedWhileTurningOff();
        await TellsAnAddressAcceptedWhileTurningOn();
        await TellsNothingWhenTheAnnouncingFailed();
        await EndsWhenTurningOffFails();
        await FollowsEveryDemandChange();
        await OnlyWhenAskedFor();
        await AnUnavailableLibraryAnnouncesNothing();
        TheModAsksForItExceptOnASeat();
        RunRealLibraryChild();
        Console.WriteLine("HostAnnouncerTests: ok");
    }

    private static async Task AnnouncesAndGivesTheHandleBack()
    {
        var host = new FakeHost();
        var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { });
        await host.Waiting.Task.WaitAsync(Limit);
        ExpectCalls(host, "start", Configure, """{"announce":true}""");
        Expect(!announcer.Join(TimeSpan.Zero), "the thread waits while announcing");

        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(announcer.Join(TimeSpan.Zero), "no thread is left after the end");
        // This one's start answered ok, so the host's thread is its own to end.
        ExpectCalls(host, "start", Configure, """{"announce":true}""", """{"announce":false}""", "stop", "release");
    }

    private static async Task GivesTheStateAfterAChange()
    {
        var host = new FakeHost();
        var states = new BlockingCollection<string>();
        var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { }, states.Add);
        foreach (var state in new[] { """{"n":1}""", """{"n":2}""" })
        {
            host.Change(state);
            Expect(states.TryTake(out var given, Limit) && given == state, $"the state after a change: {state}");
        }

        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(announcer.Join(TimeSpan.Zero), "the thread ends");
    }

    private static async Task AStartedHostIsAnnounced()
    {
        var host = new FakeHost { StartStatus = Status.Started };
        var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { });
        await host.Waiting.Task.WaitAsync(Limit);
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(host.Calls.Contains("""{"announce":true}"""), "somebody else left the host started");
        Expect(!host.Calls.Contains("stop"), "and it is not this one's to stop");
    }

    private static async Task AHostThatCannotStartIsNotAnnounced()
    {
        var host = new FakeHost { StartStatus = Status.Io };
        var logs = new ConcurrentQueue<string>();
        var announcer = new HostAnnouncer(() => host, MakeConfigure, logs.Enqueue);
        Expect(announcer.Join(Limit), "the thread ends");
        ExpectCalls(host, "start");
        Expect(logs.Count == 1 && logs.First().Contains("reason=start", StringComparison.Ordinal),
            $"says why: {string.Join(" | ", logs)}");
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(host.Calls.Last() == "release", "and the handle is still given back");
    }

    private static async Task AnEndDuringTheSetUpDoesNotWaitOnTheCaller()
    {
        var host = new FakeHost();
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var announcer = new HostAnnouncer(() =>
        {
            entered.Set();
            proceed.Wait(Limit);
            return host;
        }, MakeConfigure, _ => { });
        Expect(entered.Wait(Limit), "the handle is taken on the announcer's thread");

        var end = announcer.DisposeAsync().AsTask();
        Expect(!end.IsCompleted, "the caller got its thread back while the set-up runs");
        proceed.Set();
        await end.WaitAsync(Limit);
        Expect(announcer.Join(TimeSpan.Zero), "the thread ends");
        Expect(host.Calls.Last() == "release", "the handle is given back");
        Expect(!host.Calls.Contains(AnnounceOn), $"nothing turns the announcing on: {string.Join(" ", host.Calls)}");
    }

    private static async Task AnEndDuringTheConfigureDoesNotAnnounce()
    {
        using var hold = new Hold(Configure);
        var host = new FakeHost { Called = hold.Call };
        var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { });
        Expect(hold.Entered.Wait(Limit), "the set-up is configuring");

        var end = announcer.DisposeAsync().AsTask();
        hold.Release.Set();
        await end.WaitAsync(Limit);
        Expect(announcer.Join(TimeSpan.Zero), "the thread ends");
        ExpectCalls(host, "start", Configure, AnnounceOff, "stop", "release");
    }

    private static async Task TheConfigureRequestIsMadeOnTheAnnouncersThread()
    {
        var threads = new ConcurrentQueue<string?>();
        string Make()
        {
            threads.Enqueue(Thread.CurrentThread.Name);
            return Configure;
        }

        var host = new FakeHost();
        var announcer = new HostAnnouncer(() => host, Make, _ => { });
        await host.Waiting.Task.WaitAsync(Limit);
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(threads.SequenceEqual([HostAnnouncer.ThreadName]),
            $"made once, on the announcer's thread: {string.Join(" ", threads)}");

        threads.Clear();
        var none = new HostAnnouncer(() => null, Make, _ => { });
        Expect(none.Join(Limit), "with no handle the thread ends");
        await none.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(threads.IsEmpty, "and no request is made");
    }

    // An address accepted before the end reaches the library, however long the call before it takes.
    private static async Task TellsTheQueuedAddressesBeforeTheEnd()
    {
        using var hold = new Hold(Connected("192.168.1.9"));
        var host = new FakeHost { Called = hold.Call };
        var watch = new HostReachabilityWatch(new ConnectionRegistry());
        var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { }, accepts: watch);
        // The sink is attached before the thread first waits.
        await host.Waiting.Task.WaitAsync(Limit);

        Note(watch, "192.168.1.9");
        Expect(hold.Entered.Wait(Limit), "the first address is being told");
        Note(watch, "192.168.1.10");
        var end = announcer.DisposeAsync().AsTask();
        Expect(SpinWait.SpinUntil(() => host.Calls.Contains(AnnounceOff), Limit), "the announcing is turned off");
        // Long enough for an end that does not wait to have released the handle.
        await Task.WhenAny(end, Task.Delay(TimeSpan.FromMilliseconds(500)));
        Expect(!end.IsCompleted, "the end waits for the call that is running");
        hold.Release.Set();
        await end.WaitAsync(Limit);
        ExpectCalls(host, "start", Configure, AnnounceOn, Connected("192.168.1.9"), AnnounceOff,
            Connected("192.168.1.10"), "stop", "release");
    }

    // The library still announces while the request to stop runs.
    private static async Task TellsAnAddressAcceptedWhileTurningOff()
    {
        using var hold = new Hold(AnnounceOff);
        var host = new FakeHost { Called = hold.Call };
        var watch = new HostReachabilityWatch(new ConnectionRegistry());
        var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { }, accepts: watch);
        await host.Waiting.Task.WaitAsync(Limit);

        var end = announcer.DisposeAsync().AsTask();
        Expect(hold.Entered.Wait(Limit), "the announcing is being turned off");
        Note(watch, "192.168.1.9");
        Expect(SpinWait.SpinUntil(() => host.Calls.Contains(Connected("192.168.1.9")), Limit),
            "the library is told of it");
        hold.Release.Set();
        await end.WaitAsync(Limit);
        ExpectCalls(host, "start", Configure, AnnounceOn, AnnounceOff, Connected("192.168.1.9"), "stop", "release");

        Note(watch, "192.168.1.10");
        ExpectNotTold(host, "192.168.1.10", "after the end");
    }

    // The library may announce before the request to start has returned.
    private static async Task TellsAnAddressAcceptedWhileTurningOn()
    {
        using var hold = new Hold(AnnounceOn);
        var host = new FakeHost { Called = hold.Call };
        var watch = new HostReachabilityWatch(new ConnectionRegistry());
        var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { }, accepts: watch);
        Expect(hold.Entered.Wait(Limit), "the announcing is being turned on");

        Note(watch, "192.168.1.9");
        Expect(SpinWait.SpinUntil(() => host.Calls.Contains(Connected("192.168.1.9")), Limit),
            "the library is told of it");
        hold.Release.Set();
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    private static async Task TellsNothingWhenTheAnnouncingFailed()
    {
        foreach (var throws in new[] { false, true })
        {
            var host = new FakeHost
            {
                Failing = throws ? null : AnnounceOn,
                Called = request =>
                {
                    if (throws && request == AnnounceOn) throw new InvalidOperationException("no announcing");
                },
            };
            var watch = new HostReachabilityWatch(new ConnectionRegistry());
            var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { }, accepts: watch);
            Expect(announcer.Join(Limit), "the thread ends");

            Note(watch, "192.168.1.9");
            ExpectNotTold(host, "192.168.1.9", $"after a failed request, throws={throws}");
            await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
            Expect(host.Calls.Last() == "release", "the handle is given back");
        }
    }

    private static async Task EndsWhenTurningOffFails()
    {
        foreach (var throws in new[] { false, true })
        {
            var host = new FakeHost
            {
                Failing = throws ? null : AnnounceOff,
                Called = request =>
                {
                    if (throws && request == AnnounceOff) throw new InvalidOperationException("no end");
                },
            };
            var watch = new HostReachabilityWatch(new ConnectionRegistry());
            var ended = 0;
            var announcer = new HostAnnouncer(() => host, MakeConfigure, _ => { }, accepts: watch,
                ended: () => ended++);
            await host.Waiting.Task.WaitAsync(Limit);

            await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
            Expect(announcer.Join(TimeSpan.Zero) && ended == 1, $"the end goes on, throws={throws}");
            ExpectCalls(host, "start", Configure, AnnounceOn, AnnounceOff, "stop", "release");
            Note(watch, "192.168.1.9");
            ExpectNotTold(host, "192.168.1.9", $"after a failed end, throws={throws}");
        }
    }

    private static string Connected(string address) => $$$"""{"connected":{"address":"{{{address}}}"}}""";

    private static void Note(HostReachabilityWatch watch, string address)
        => watch.NoteInboundConnection(IPAddress.Parse(address));

    // A call would come from a thread-pool task, so it is given a moment to show.
    private static void ExpectNotTold(FakeHost host, string address, string when)
        => Expect(!SpinWait.SpinUntil(() => host.Calls.Contains(Connected(address)), TimeSpan.FromMilliseconds(300)),
            $"nothing is told {when}");

    // The demand's answers applied to the services as CouchCoopMod applies them, one change after the other.
    private static async Task FollowsEveryDemandChange()
    {
        using var fixture = new Fixture(announceToPlayers: true);
        var hosts = new ConcurrentQueue<FakeHost>();
        fixture.Services.AcquireAnnouncerHandle = () =>
        {
            var host = new FakeHost();
            hosts.Enqueue(host);
            return host;
        };
        await fixture.Services.StartAsync();
        Expect(fixture.Services.Announcer is null, "nothing is announced before players can join");

        var demand = new CouchPlayDiscoveryDemand();
        var mode = CouchPlayMode.Off;
        var sessions = 0;
        HostAnnouncer? running = null;

        async Task Change(string change, Action apply, bool announcing)
        {
            apply();
            if (demand.ShouldRun(mode)) fixture.Services.StartDiscoveryServices();
            else await fixture.Services.StopDiscoveryServicesAsync().AsTask().WaitAsync(Limit);
            await fixture.Services.DiscoveryServicesReady.WaitAsync(Limit);

            var announcer = fixture.Services.Announcer;
            Expect((announcer is not null) == announcing, $"{change}: announcing={announcing}");
            if (announcer is not null && running is null)
            {
                sessions++;
                // The thread takes its handle after this returns.
                Expect(SpinWait.SpinUntil(() => hosts.Count == sessions, Limit), $"{change}: a handle of its own");
                await hosts.Last().Waiting.Task.WaitAsync(Limit);
                Expect(hosts.Last().Calls.Contains("""{"announce":true}"""), $"{change}: announce on");
                var configure = hosts.Last().Calls.Single(call => call.StartsWith("""{"configure":""", StringComparison.Ordinal));
                using var document = JsonDocument.Parse(configure);
                var facts = document.RootElement.GetProperty("configure");
                Expect(facts.GetProperty("port").GetInt32() == fixture.Port, $"{change}: the game's port: {configure}");
                Expect(facts.GetProperty("name").GetString() == Environment.MachineName, $"{change}: this PC's name");
                Expect(facts.GetProperty("firewall").GetBoolean() == HostFirewall.Enabled,
                    $"{change}: the firewall switch");
                Expect(!hosts.Last().Calls.Contains("""{"firewall":"read"}"""), $"{change}: no firewall query");
            }
            else if (announcer is not null)
            {
                Expect(ReferenceEquals(announcer, running), $"{change}: the same announcing goes on");
            }
            else if (running is not null)
            {
                Expect(running.Join(TimeSpan.Zero), $"{change}: no thread is left");
                Expect(hosts.Last().Calls.TakeLast(3).SequenceEqual(["""{"announce":false}""", "stop", "release"]),
                    $"{change}: announce off, the host stopped, then the handle given back");
            }

            running = announcer;
        }

        await Change("a solo lobby while Off", () => demand.SoloLobbyPresented = true, announcing: false);
        await Change("SoloScreens on that lobby", () => mode = CouchPlayMode.SoloScreens, announcing: true);
        await Change("the run starts", () => demand.SoloLobbyPresented = false, announcing: true);
        await Change("Off", () => mode = CouchPlayMode.Off, announcing: false);
        await Change("SoloScreens away from an entry", () => mode = CouchPlayMode.SoloScreens, announcing: false);
        await Change("the solo pause menu", () => demand.SoloPausePresented = true, announcing: true);
        await Change("EveryScreen", () => mode = CouchPlayMode.EveryScreen, announcing: true);
        await Change("Off again", () => { demand.SoloPausePresented = false; mode = CouchPlayMode.Off; }, announcing: false);
        await Change("a multiplayer lobby", () => demand.MultiplayerHosting = true, announcing: true);
        await Change("EveryScreen while hosting", () => mode = CouchPlayMode.EveryScreen, announcing: true);
        await Change("hosting ends", () => { demand.MultiplayerHosting = false; mode = CouchPlayMode.Off; }, announcing: false);
        Expect(sessions == 3, $"three times on, got {sessions}");

        // A start right after a stop: it waits for the old thread, then takes a handle anew.
        fixture.Services.StartDiscoveryServices();
        var last = fixture.Services.Announcer!;
        var stopping = fixture.Services.StopDiscoveryServicesAsync().AsTask();
        fixture.Services.StartDiscoveryServices();
        await fixture.Services.DiscoveryServicesReady.WaitAsync(Limit);
        Expect(last.Join(TimeSpan.Zero), "the next announcing starts after the last thread ended");
        await stopping.WaitAsync(Limit);
        var next = fixture.Services.Announcer;
        Expect(next is not null && !ReferenceEquals(next, last), "a new announcer");

        await fixture.Services.DisposeAsync();
        Expect(next!.Join(TimeSpan.Zero), "the services' end leaves no thread");
    }

    private static async Task OnlyWhenAskedFor()
    {
        using var fixture = new Fixture(announceToPlayers: false);
        var taken = 0;
        fixture.Services.AcquireAnnouncerHandle = () =>
        {
            Interlocked.Increment(ref taken);
            return new FakeHost();
        };
        await fixture.Services.StartAsync();
        fixture.Services.StartDiscoveryServices();
        Expect(fixture.Services.Announcer is null && taken == 0, "announcing is off unless the caller asks for it");
    }

    private static async Task AnUnavailableLibraryAnnouncesNothing()
    {
        var logs = new ConcurrentQueue<string>();
        var library = new HostLibrary(AppContext.BaseDirectory, logs.Enqueue, abiVersion: 2);
        using var scope = HostLibrary.UseForTest(library);
        using var fixture = new Fixture(announceToPlayers: true);
        await fixture.Services.StartAsync();
        fixture.Services.StartDiscoveryServices();
        var announcer = fixture.Services.Announcer!;
        Expect(announcer.Join(Limit), "without a compatible library the thread ends at once");
        Expect(!library.Available && !library.Holding, "and no handle is taken");
        await fixture.Services.DisposeAsync();
        var warning = ConnectionRegistry.Shared.Snapshot().Rows.Single(row => row.Issue?.Code == HostLibrary.UnavailableCode);
        ConnectionRegistry.Shared.Dismiss(warning.Id);
    }

    private static void TheModAsksForItExceptOnASeat()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CouchCoop.sln")))
        {
            directory = directory.Parent;
        }

        // The mod's start calls into the engine, so it cannot run here: what it passes is read from the source.
        var mod = File.ReadAllText(Path.Combine(directory!.FullName, "src", "CouchCoop.Mod", "CouchCoopMod.cs"));
        Expect(mod.Contains("announceToPlayers: !IsHeadlessClient,", StringComparison.Ordinal),
            "the mod announces, and a headless seat never does");
    }

    // A process of its own: the host is one per process, and another suite's facts would be announced.
    private static void RunRealLibraryChild()
    {
        HostLibraryTests.RequireBuiltLibrary();
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No test process executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        }
        start.ArgumentList.Add(RealLibraryChildVerb);

        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the child.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(30_000))
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
            throw new InvalidOperationException("HostAnnouncerTests: the real-library child timed out.");
        }

        Expect(child.ExitCode == 0, "the real-library child failed: " + error.GetAwaiter().GetResult());
        Expect(output.GetAwaiter().GetResult().Contains("real library: ok", StringComparison.Ordinal),
            "the child ran to its end");
    }

    public static async Task RunRealLibraryAsync()
    {
        var starts = new ConcurrentQueue<Status>();
        IAnnouncerHandle? Recorded()
            => HostAnnouncer.FromLibrary() is { } handle ? new StartRecorder(handle, starts.Enqueue) : null;

        var states = new BlockingCollection<string>();
        // No configure: the library has nothing to say, so it opens no socket.
        var announcer = new HostAnnouncer(Recorded, null, Console.Error.WriteLine, states.Add);
        Expect(states.TryTake(out var state, Limit) && state.Contains("\"announcing\":true", StringComparison.Ordinal),
            $"the library says it announces: {state}");
        Expect(HostThreadRuns() != false, "the host's thread runs while announcing");

        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(announcer.Join(TimeSpan.Zero), "releasing the handle ends the wait, and the thread");
        Expect(HostLibrary.Current.TryCall("""{"state":{}}""", out var after)
            && after.Contains("\"announcing\":false", StringComparison.Ordinal), $"and the announcing: {after}");
        // The process's holder keeps the host itself, which must not keep the thread. The system can list a joined
        // thread a moment longer.
        Expect(HostLibrary.Current.Holding, "the process still holds its handle");
        Expect(SpinWait.SpinUntil(() => HostThreadRuns() != true, Limit), "and no thread of the host is left");

        var later = new BlockingCollection<string>();
        var again = new HostAnnouncer(Recorded, null, Console.Error.WriteLine, later.Add);
        Expect(later.TryTake(out var second, Limit) && second.Contains("\"announcing\":true", StringComparison.Ordinal),
            $"announces again: {second}");
        Expect(starts.SequenceEqual([Status.Ok, Status.Ok]), $"each start started the host: {string.Join(" ", starts)}");
        Expect(HostThreadRuns() != false, "with a thread again");
        await again.DisposeAsync().AsTask().WaitAsync(Limit);
        HostLibrary.Current.Release();
        Console.WriteLine("real library: ok");
    }

    // Whether the library's own thread exists, by the name the system has for it. Null where that cannot be read.
    private static bool? HostThreadRuns()
    {
        if (!OperatingSystem.IsLinux()) return null;
        return Directory.EnumerateDirectories("/proc/self/task").Any(task =>
        {
            try { return File.ReadAllText(Path.Combine(task, "comm")).TrimEnd() == "couch-host"; }
            catch (IOException) { return false; } // The thread ended while they were listed.
        });
    }

    private static void ExpectCalls(FakeHost host, params string[] expected)
        => Expect(host.Calls.SequenceEqual(expected),
            $"calls: expected {string.Join(" ", expected)}, got {string.Join(" ", host.Calls)}");

    private static void Expect(bool condition, string because)
    {
        if (!condition) throw new InvalidOperationException($"HostAnnouncerTests failed: {because}");
    }

    private sealed class FakeHost : IAnnouncerHandle
    {
        private readonly SemaphoreSlim _wake = new(0);
        private readonly ConcurrentQueue<string> _changes = new();
        private volatile bool _released;
        private string _state = "{}";

        public Status StartStatus { get; init; } = Status.Ok;
        /// <summary>The request that answers with an error.</summary>
        public string? Failing { get; init; }
        /// <summary>Run within each request other than for the state, after it is recorded.</summary>
        public Action<string>? Called { get; init; }
        public ConcurrentQueue<string> Calls { get; } = new();
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Change(string state)
        {
            _changes.Enqueue(state);
            _wake.Release();
        }

        public Status Start()
        {
            Calls.Enqueue("start");
            return StartStatus;
        }

        public Status Call(string request, out string response)
        {
            response = request == """{"state":{}}""" ? _state : "{}";
            if (request != """{"state":{}}""")
            {
                Calls.Enqueue(request);
                Called?.Invoke(request);
            }

            return request == Failing ? Status.Io : Status.Ok;
        }

        public Status Stop()
        {
            Calls.Enqueue("stop");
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
            changes = null;
            if (_changes.TryDequeue(out var state))
            {
                _state = state;
                changes = """{"changed":["trouble"]}""";
            }

            return Status.Ok;
        }

        public void Dispose()
        {
            Calls.Enqueue("release");
            _released = true;
            _wake.Release();
        }
    }

    // Holds one request inside the fake until the test lets it go.
    private sealed class Hold(string held) : IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public void Call(string request)
        {
            if (request != held) return;
            Entered.Set();
            Release.Wait(Limit);
        }

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }
    }

    // A real handle, with what its start answered.
    private sealed class StartRecorder(IAnnouncerHandle real, Action<Status> started) : IAnnouncerHandle
    {
        public Status Start()
        {
            var status = real.Start();
            started(status);
            return status;
        }

        public Status Stop() => real.Stop();
        public Status Call(string request, out string response) => real.Call(request, out response);
        public Status Configure(string request, out string response) => real.Configure(request, out response);
        public Status Poll(out string? changes) => real.Poll(out changes);
        public Status Wait(uint timeoutMs) => real.Wait(timeoutMs);
        public void Dispose() => real.Dispose();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("couch-announcer-tests-").FullName;

        public Fixture(bool announceToPlayers)
        {
            var stub = new AssetCacheTokenEnvelopeTests.StubRuntime("announcer-test");
            var runtime = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(
                stub, stub, stub, stub, stub, stub, stub, stub, stub), _ => { });
            Port = TestPorts.ReserveEphemeralPort();
            Services = new CouchCoopHostUiServices(runtime, _root, IPAddress.Loopback, Port, _ => { },
                deferDiscoveryServices: true, announceToPlayers: announceToPlayers) { LanRtcEnabled = false };
        }

        public int Port { get; }
        public CouchCoopHostUiServices Services { get; }

        public void Dispose()
        {
            Services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Directory.Delete(_root, recursive: true);
        }
    }
}
