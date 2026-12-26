using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using CouchCoop.Mod.Audio.Host;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal static class GrcAudioHostTests
{
    private static int _checks;
    private static readonly List<(uint Op, ulong Id, string Text, float Value)> Observed = [];
    private sealed class Module : IGrcFmodModule
    {
        internal int Opens, Closes;
        internal readonly TaskCompletionSource<byte[]> Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void SeatOpen(uint seat) { Opens++; GrcStreamAudio.Output(seat, [9, 8, 7]); }
        public void SeatClose(uint seat) => Closes++;
        public void LinkIn(uint seat, ReadOnlySpan<byte> message) => Received.TrySetResult(message.ToArray());
        public void Observe(uint op, ulong id, string text, float value = 0) => Observed.Add((op, id, text, value));
    }
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception("[GrcAudioHostTests] " + name);
        _checks++;
    }

    private static nint _moduleHost;

    // The line reaches the product through the callback the module was started with.
    private static unsafe void ModuleLogs(string line)
    {
        var host = (GrcFmodModule.Host*)_moduleHost;
        var bytes = Encoding.UTF8.GetBytes(line);
        fixed (byte* text = bytes) host->Log(host->Self, 1, text, (nuint)bytes.Length);
    }

    internal static async Task RunAsync()
    {
        Mapping();
        ModulePaths();
        Loading(Binding());
        await RelayAsync();
        await HandoverAsync();
        Console.WriteLine($"GSW audio host: {_checks} checks passed");
    }

    internal static void NoDemandDoesNoWork()
    {
        var before = Observed.Count;
        HostAudioHooks.Publish(new(HostAudioOpKind.Global, default, "", "gsw-idle-test", "1", 0));
        Check(Observed.Count == before && ZeroClientEntries.GrcAudioModuleLoad.Hits == 0
            && ZeroClientEntries.GrcAudioObserve.Hits == 0, "no subscribers means no module load or observe");
    }

    private static void Mapping()
    {
        ZeroClientGuard.ClientOpened();
        try
        {
            Observed.Clear();
            var observer = new GrcAudioObserve(new Module());
            void Apply(HostAudioOpKind kind, string name = "", string value = "")
                => observer.Apply(new(kind, HostAudioLane.Music, "music", name, value, 0));
            Apply(HostAudioOpKind.Start, "event:/music/test");
            Apply(HostAudioOpKind.Parameter, "Intensity", "0.5");
            Apply(HostAudioOpKind.Label, "State", "Menu");
            Apply(HostAudioOpKind.Global, "Level", "2");
            Apply(HostAudioOpKind.Global, "GlobalState", "Battle");
            Apply(HostAudioOpKind.LoadBank, "res://test.bank");
            Apply(HostAudioOpKind.UnloadBank, "res://test.bank");
            Apply(HostAudioOpKind.Stop);
            Check(Observed.Select(o => o.Op).SequenceEqual(new uint[] {3,4,7,10,8,11,1,2,5,6}), "maps host ops including label 10/11 and bank evidence");
            Check(Observed[2].Value == .5f && Observed[3].Text == "State\0Menu" && Observed[5].Text == "GlobalState\0Battle", "label payload preserves the separator and numeric gain");
            Check(Observed[0].Id != 0 && Observed[0].Id == Observed[^1].Id, "stable identity until release");
            Check(Observed[^2].Op == 5 && Observed[^2].Value == 0f, "stop allows fadeout before release");
            var count = Observed.Count;
            Apply(HostAudioOpKind.Stop);
            Apply(HostAudioOpKind.Label, "State", "Ended");
            Check(Observed.Count == count, "no release or parameter for an absent instance");
            Apply(HostAudioOpKind.Start, "event:/music/a");
            Apply(HostAudioOpKind.Start, "event:/music/b");
            Check(Observed.TakeLast(4).Select(o => o.Op).SequenceEqual(new uint[]{5,6,3,4}), "replacement stops and releases before creating");
            Check(Observed[^4].Value == 0f, "replacement allows fadeout before release");
            Check(Observed[^1].Id > Observed[0].Id, "observer identities are never reused");
            var snapshot = new HostMusicState();
            snapshot.Apply(new(HostAudioOpKind.Start, HostAudioLane.Music, "menu", "event:/music/menu", "", 0));
            snapshot.Apply(new(HostAudioOpKind.Label, HostAudioLane.Music, "menu", "State", "Menu", 0));
            count = Observed.Count;
            observer.Reset(snapshot.Snapshot());
            Check(Observed[count].Op == 5 && Observed[count].Value == 1f && Observed[count + 1].Op == 6,
                "reset immediately stops and releases stale instances before replay");
            Check(Observed[^1].Op == 10 && Observed[^1].Text == "State\0Menu", "join replays string label state");
            var state = new HostMusicState();
            int calls = 0;
            using (state.Subscribe(_ => calls++, _ => calls++)) state.Apply(new(HostAudioOpKind.Global, default, "", "Level", "1", 0));
            state.Apply(new(HostAudioOpKind.Global, default, "", "Level", "2", 0));
            Check(calls == 2, "observation is dormant after the last subscription");
        }
        finally { ZeroClientGuard.ClientClosed(); }
    }

    private static unsafe GrcFmodModule Binding()
    {
        var table = new GrcFmodModule.Table { Abi = 1, Size = (uint)sizeof(GrcFmodModule.Table), Start = &Start,
            State = &State, SeatOpen = &Seat, SeatClose = &Seat, LinkIn = &Input, Observe = &Observe };
        Check(sizeof(GrcFmodModule.Table) == 96 && sizeof(GrcFmodModule.Host) == 40, "Q7 x64 struct sizes");
        var bad = table; bad.Size--;
        try { _ = new GrcFmodModule(bad, new Dictionary<string,string>(), (_,_) => {}); throw new Exception("short ABI accepted"); }
        catch (ArgumentException) { _checks++; }
        var module = new GrcFmodModule(table, new Dictionary<string,string> { ["lanes"] = "1:music:bus:/master/music" }, (_,_) => {});
        module.Observe(10, 45, "State\0Menu");
        Check(Observed[^1] == (10u,45ul,"State\0Menu",0f), "native length covers both strings with embedded NUL");
        return module;
    }

    private static void ModulePaths()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "payload");
        foreach (var directory in new[] { root, Path.Combine(root, "lanes", "0.111.0"), Path.Combine(root, "lanes", "0.113.0") })
        foreach (var (os, library) in new[] { ("linux", "libgrc_fmod.so"), ("windows", "grc_fmod.dll"), ("macos", "libgrc_fmod.dylib") })
            Check(GrcFmodModule.ModulePath(directory, os) == Path.Combine(root, "render-capture", os, library),
                $"{os} module resolves from flat and lane layouts to the shared payload");
    }

    private static void Loading(GrcFmodModule module)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "grc-fmod-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "libgrc_fmod.dylib");
        Action<uint, byte[]> output = (_, _) => { };
        var lines = new List<string>();
        Exception Failure(GrcFmodModule.Loader loader)
        {
            try { loader.Load(path, output); }
            catch (Exception error) { return error; }
            throw new Exception("module load unexpectedly succeeded");
        }
        ZeroClientGuard.ClientOpened();
        try
        {
            var absent = new GrcFmodModule.Loader(lines.Add);
            Check(lines.Count == 0, "constructing a loader does no work or logging");
            var missing = Failure(absent);
            Check(missing is FileNotFoundException { FileName: var name } && name == path,
                "absent module is detected before any game package or native dependency is needed");
            Check(lines.SequenceEqual([$"[gsw-audio] module path={path}: absent (file missing)"]),
                "absent module logs its attempted path and result once");
            File.WriteAllText(path, "test module placeholder");
            Check(Failure(absent) is InvalidOperationException { InnerException: var original } && ReferenceEquals(original, missing),
                "absent outcome is cached even if the file appears later");
            Check(lines.Count == 1, "cached absence does not log again");

            lines.Clear();
            File.Delete(path);
            var selection = new GrcFmodModule.Loader(lines.Add, (_, _) => throw new Exception("selection must not bind"));
            Check(!selection.EnableForSeat(false, path) && lines.Count == 0,
                "flag-off seat selection does no presence check or logging");
            File.WriteAllText(path, "test module placeholder");
            Check(selection.EnableForSeat(true, path) && lines.Count == 0,
                "present module selects stream audio without loading it");
            File.Delete(path);
            Check(selection.EnableForSeat(true, path), "module presence is checked only once per process");
            selection = new GrcFmodModule.Loader(lines.Add);
            var config = new StreamingSeatLaunch.Config("/capture/render_stream_capture.gdextension", "/capture/calibration");
            var legacy = StreamingSeatLaunch.Environment(config, 13366, "/evidence", ["http://localhost:13337"],
                streamAudio: selection.EnableForSeat(true, path) ? "gsw" : null);
            Check(!legacy.ContainsKey(GrcAudioCue.EnvironmentVariable) && !legacy.ContainsKey("GRC_LIVE_TRACKS"),
                "absent module launches with legacy audio and no stream-audio credential grant");
            Check(lines.SequenceEqual([$"[gsw-audio] module path={path}: absent (file missing)"]),
                "seat selection reuses the one-shot absent-module diagnostic");
            File.WriteAllText(path, "test module placeholder");
            Check(!selection.EnableForSeat(true, path) && Failure(selection) is InvalidOperationException && lines.Count == 1,
                "absence is cached across seat decisions and later loads without another diagnostic");

            lines.Clear();
            var binds = 0;
            var loaded = new GrcFmodModule.Loader(lines.Add, (library, callback) =>
            {
                binds++;
                Check(library == path && callback == output, "binding gets the attempted path and output callback");
                return module;
            });
            var stream = StreamingSeatLaunch.Environment(config, 13366, "/evidence", ["http://localhost:13337"],
                streamAudio: loaded.EnableForSeat(true, path) ? "gsw" : null);
            Check(stream.GetValueOrDefault(GrcAudioCue.EnvironmentVariable) == "gsw"
                && stream.GetValueOrDefault("GRC_LIVE_TRACKS") == "audio" && binds == 0 && lines.Count == 0,
                "present module launches with the stream-audio grant but defers binding until demand");
            var results = new GrcFmodModule[8];
            Parallel.For(0, results.Length, i => results[i] = loaded.Load(path, output));
            Check(binds == 1 && results.All(result => ReferenceEquals(result, module)),
                "concurrent loads share one cached module");
            Check(lines.SequenceEqual([$"[gsw-audio] module path={path}: loaded; grc_fmod_get_v1 resolved"]),
                "successful load logs its path and resolved export once");

            foreach (var failure in new Exception[] { new DllNotFoundException("invalid native module\nloader detail"),
                new EntryPointNotFoundException("grc_fmod_get_v1 missing"), new FileNotFoundException("Game package is missing", "host.pck") })
            {
                lines.Clear();
                binds = 0;
                var failed = new GrcFmodModule.Loader(lines.Add, (_, _) => { binds++; throw failure; });
                Check(ReferenceEquals(Failure(failed), failure), "first binding failure is preserved");
                Check(lines.SequenceEqual([$"[gsw-audio] module path={path}: failed ({failure.GetType().Name}: {failure.Message.ReplaceLineEndings(" ")})"]),
                    "binding failure logs its path, exception type and message on one line");
                Check(Failure(failed) is InvalidOperationException { InnerException: var error } && ReferenceEquals(error, failure)
                    && binds == 1 && lines.Count == 1, "binding failure is cached without a retry or repeated log");
                Check(!failed.EnableForSeat(true, path) && lines.Count == 1,
                    "a cached binding failure selects legacy for later seats without another diagnostic");
            }
        }
        finally { ZeroClientGuard.ClientClosed(); Directory.Delete(root, recursive: true); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Start(void* self, GrcFmodModule.Host* host, void* banks, byte* error, nuint cap)
    {
        _moduleHost = (nint)host;
        fixed (byte* key = "lanes\0"u8)
            return host->Abi == 1 && host->Size == sizeof(GrcFmodModule.Host) && banks == null && host->Config(host->Self, key) != null ? 1 : 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int State(void* self, byte* reason, nuint cap) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Seat(void* self, uint seat) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Input(void* self, uint seat, byte* bytes, nuint length) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Observe(void* self, uint op, ulong id, byte* bytes, nuint length, float value)
        => Observed.Add((op,id,Encoding.UTF8.GetString(new ReadOnlySpan<byte>(bytes,(int)length)),value));

    private static readonly TaskCompletionSource<byte[]> CaptureReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int _attached, _detached;
    private static TaskCompletionSource Detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // A capture whose link endpoint takes what a seat attaches to it.
    internal static unsafe GrcAudioCueBinding Capture() => new(new GrcAudioCueBinding.Table
    {
        AbiVersion = 2, Size = (uint)sizeof(GrcAudioCueBinding.Table), Active = &Active, NowUs = &Now,
        Cue = &Cue, Groups = &Groups, KeyId = &KeyId, Credential = &Credential
    }, &Attach, &CaptureInput);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int Active() => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static ulong Now() => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Cue(uint kind, byte* id, byte* key, nuint len, byte* group, nuint gl, ulong t, float pitch, float volume) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static unsafe int Groups(GrcAudioCueBinding.Gain* g, nuint n, int snapshot) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static unsafe int KeyId(byte* key, nuint n, byte* id) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static unsafe int Credential(byte* view, nuint length, byte* output, nuint capacity) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Attach(GrcAudioCueBinding.Link* link)
    {
        if (link == null) { _detached++; Detached.TrySetResult(); return 1; }
        _attached++;
        byte* bytes = stackalloc byte[] {1,2,3};
        return link->Out(link->Self, bytes, 3);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int CaptureInput(byte* bytes, nuint length)
    {
        CaptureReceived.TrySetResult(new ReadOnlySpan<byte>(bytes,(int)length).ToArray());
        return 1;
    }

    // A seat's end of a link that sees its host's close only once released.
    internal sealed class LateClose(Stream pipe, Task released) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => pipe.Flush();
        public override Task FlushAsync(CancellationToken token) => pipe.FlushAsync(token);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
            => pipe.WriteAsync(buffer, token);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var read = 0;
            try { read = await pipe.ReadAsync(buffer, token); }
            finally
            {
                if (read == 0) await released;
            }
            return read;
        }
    }

    // One capture endpoint serves a seat's links one after another, whatever the order the two ends see a close in.
    private static async Task HandoverAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = SeatBrowserPipe.EndpointFor("gswhandover" + Guid.NewGuid().ToString("N"));
        var token = new string('a', 64);
        var prior = GrcAudioCue.SwapForTest(Capture());
        GrcStreamAudio.SetModuleForTest(new Module());
        // Completed for a link that sees its close at once.
        var release = Task.CompletedTask;
        var arrivals = Channel.CreateUnbounded<Task>();
        try
        {
            await using var pipe = SeatBrowserPipe.Start(name, token, async (stream, _, _, ct) =>
            {
                var request = await CouchCoopHttpRequest.TryReadAsync(stream, ct) ?? throw new IOException("missing request");
                var serving = GrcAudioLinkConnection.AcceptSeatAsync(new LateClose(stream, release), request, ct);
                arrivals.Writer.TryWrite(serving);
                await serving;
            });
            var holds = new List<TaskCompletionSource>();
            try
            {
                Task<GrcStreamAudio.Subscription> SubscribeAsync(CancellationToken ct)
                    => GrcStreamAudio.SubscribeAsync("handover", c => SeatBrowserPipe.ConnectAudioLinkAsync(name, token, c), ct);
                async Task<(GrcStreamAudio.Subscription Subscription, TaskCompletionSource Release)> HeldAsync()
                {
                    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    holds.Add(held);
                    release = held.Task;
                    var subscription = await SubscribeAsync(stop.Token);
                    await arrivals.Reader.ReadAsync(stop.Token);
                    release = Task.CompletedTask;
                    return (subscription, held);
                }
                // Long enough for a refusal to reach the host.
                static async Task<bool> PendingAsync(Task subscribing)
                    => await Task.WhenAny(subscribing, Task.Delay(300)) != subscribing;

                var (first, released) = await HeldAsync();
                var attached = _attached;
                await first.DisposeAsync();
                var second = SubscribeAsync(stop.Token);
                var serving = await arrivals.Reader.ReadAsync(stop.Token);
                Check(await PendingAsync(second) && !serving.IsCompleted && _attached == attached,
                    "a new link waits while the last one still owns the capture");
                released.SetResult();
                await (await second).DisposeAsync();
                Check(_attached == attached + 1, "and attaches once that one has detached");

                var failures = 0;
                for (var cycle = 0; cycle < 200; cycle++)
                {
                    try { await (await SubscribeAsync(stop.Token)).DisposeAsync(); }
                    catch (IOException) { failures++; }
                    await arrivals.Reader.ReadAsync(stop.Token);
                }
                Check(failures == 0, $"immediate reconnects all attach ({failures} of 200 failed)");

                (first, released) = await HeldAsync();
                await first.DisposeAsync();
                using var leaving = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var abandoned = SubscribeAsync(leaving.Token);
                var waiter = await arrivals.Reader.ReadAsync(stop.Token);
                Check(await PendingAsync(abandoned), "a link waits for the capture");
                leaving.Cancel();
                try
                {
                    await abandoned;
                    Check(false, "a cancelled subscribe does not succeed");
                }
                catch (OperationCanceledException) { _checks++; }
                var next = SubscribeAsync(stop.Token);
                var following = await arrivals.Reader.ReadAsync(stop.Token);
                released.SetResult();
                await waiter.WaitAsync(stop.Token);
                var subscribed = await next;
                Check(!following.IsCompleted, "a waiter whose host has gone does not keep the capture");
                await subscribed.DisposeAsync();
                await following.WaitAsync(stop.Token);
                Check(_attached == _detached, "every attach is matched by a detach");
            }
            // A failed check must not leave the pipe waiting for a held link.
            finally { holds.ForEach(held => held.TrySetResult()); }
        }
        finally { GrcAudioCue.SwapForTest(prior); GrcStreamAudio.SetModuleForTest(null); }
    }

    private static async Task RelayAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = SeatBrowserPipe.EndpointFor("gswaudio" + Guid.NewGuid().ToString("N"));
        var token = new string('a',64);
        var prior = GrcAudioCue.SwapForTest(Capture());
        var module = new Module();
        GrcStreamAudio.SetModuleForTest(module);
        try
        {
            Check(module.Opens == 0, "constructing the service creates no module demand");
            await using var pipe = SeatBrowserPipe.Start(name, token, async (stream, secure, remote, ct) =>
            {
                var request = await CouchCoopHttpRequest.TryReadAsync(stream, ct) ?? throw new IOException("missing request");
                Check(GrcAudioLinkConnection.Authorized(request, remote, true, token), "pipe token authorizes loopback internal link");
                Check(!GrcAudioLinkConnection.Authorized(request, IPAddress.Parse("192.0.2.1"), true, token), "LAN client refused");
                Check(!GrcAudioLinkConnection.Authorized(request, remote, false, token), "host process refuses seat-only route");
                Check(!GrcAudioLinkConnection.Authorized(request, remote, true, new string('b',64)), "wrong pipe credential refused");
                await GrcAudioLinkConnection.AcceptSeatAsync(stream, request, ct);
            });
            Task<WebSocket> Connect(CancellationToken ct) => SeatBrowserPipe.ConnectAudioLinkAsync(name,token,ct);
            var first = await GrcStreamAudio.SubscribeAsync("route", Connect, stop.Token);
            Check((await module.Received.Task.WaitAsync(stop.Token)).SequenceEqual(new byte[]{1,2,3}), "seat callback reaches fake host as one binary message");
            Check((await CaptureReceived.Task.WaitAsync(stop.Token)).SequenceEqual(new byte[]{9,8,7}), "host callback reaches fake capture intact");
            var second = await GrcStreamAudio.SubscribeAsync("route", Connect, stop.Token);
            Check(module.Opens == 1 && _attached == 1, "two viewers share one seat endpoint");
            await first.DisposeAsync();
            Check(module.Closes == 0 && _detached == 0, "first viewer leaving retains the link");
            await second.DisposeAsync();
            Check(module.Closes == 1, "last viewer closes module seat");
            // The next pipe connection is accepted only after the old capture detach completes.
            await Detached.Task.WaitAsync(stop.Token);
            Check(_detached == 1, "capture detaches on relay close");
            Detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var reconnected = await GrcStreamAudio.SubscribeAsync("route", Connect, stop.Token);
            Check(_attached == 2 && module.Opens == 2, "reconnect attaches a fresh capture endpoint");
            await reconnected.DisposeAsync();
            await Detached.Task.WaitAsync(stop.Token);
            Check(module.Closes == 2 && _detached == 2, "reconnected endpoint also detaches");

            Detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var heard = await GrcStreamAudio.SubscribeAsync("route", Connect, stop.Token);
            Check(!heard.Ended.IsCompleted, "an open link has not ended");
            ModuleLogs("grc_fmod: lane ignored");
            ModuleLogs("grc_fmod seat 999999 off: link-protocol");
            Check(!heard.Ended.IsCompleted, "another line or seat ends nothing");
            ModuleLogs("grc_fmod off: bank-load");
            await heard.Ended.WaitAsync(stop.Token);
            Check(!heard.Completion.IsCompleted, "the module's own log ends the sound and leaves the link open");
            await heard.DisposeAsync();
            await Detached.Task.WaitAsync(stop.Token);
        }
        finally { GrcAudioCue.SwapForTest(prior); GrcStreamAudio.SetModuleForTest(null); }
    }
}
