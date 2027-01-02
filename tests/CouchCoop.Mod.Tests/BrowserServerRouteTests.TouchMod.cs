using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using Spirectl.Sts2.Embedding;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private sealed class FakeTouchMod : ITouchMod
    {
        private int _suppressors, _suppressions;
        public int ApiVersion { get; set; } = 1;
        public bool Starts { get; set; } = true;
        public Exception? Failure { get; set; }
        internal readonly List<string> Started = [];
        internal int Suppressors => Volatile.Read(ref _suppressors);
        internal int Suppressions => Volatile.Read(ref _suppressions);

        public bool Start(string storageModId)
        {
            Started.Add(storageModId);
            return Failure is null ? Starts : throw Failure;
        }
        public string Settings { get; set; } = "";
        public string Unavailable { get; set; } = "";
        public string Describe() => Failure is null
            ? $$"""{"settings":[{{Settings}}],"unavailable":[{{Unavailable}}]}""" : throw Failure;
        // As the mod: one session at a time, over the saved values; a replaced one's disposal does nothing.
        internal readonly Dictionary<string, bool> Saved = [];
        private Dictionary<string, bool>? _session;
        private int _ended;
        internal readonly ConcurrentQueue<string> Begun = new();
        internal int Ended => Volatile.Read(ref _ended);
        internal bool InSession => Volatile.Read(ref _session) is not null;
        // Closed, it keeps the game thread from composing a record.
        internal readonly ManualResetEventSlim Reads = new(initialState: true);
        public string? Get(string key)
        {
            Reads.Wait(TimeSpan.FromSeconds(10));
            return Held(key);
        }
        private string? Held(string key)
            => (_session?.TryGetValue(key, out var value) == true) || Saved.TryGetValue(key, out value)
                ? value ? "true" : "false" : null;
        public IDisposable BeginSession(string valuesJson)
        {
            if (Failure is not null) throw Failure;
            var session = JsonSerializer.Deserialize<Dictionary<string, bool>>(valuesJson)!;
            _session = session;
            Begun.Enqueue(valuesJson);
            return new CallbackCancellation(() =>
            {
                Interlocked.Increment(ref _ended);
                Interlocked.CompareExchange(ref _session, null, session);
            });
        }
        internal bool Refusing { get; set; }
        public bool SetSession(string key, string json)
        {
            if (_session is null || Refusing) return false;
            var gestures = HandGestures;
            _session[key] = json == "true";
            RaiseChanged(key);
            if (HandGestures != gestures) RaiseChanged("handGestures");
            return true;
        }
        public IDisposable Suppress()
        {
            if (Failure is not null) throw Failure;
            Interlocked.Increment(ref _suppressions);
            Interlocked.Increment(ref _suppressors);
            return new CallbackCancellation(() => Interlocked.Decrement(ref _suppressors));
        }
        internal bool Streamed { get; private set; }
        public void SetStreamed(bool streamed) => Streamed = streamed;
        internal int Lift { get; set; } = 120;
        internal bool ReturnsCanceled { get; set; }
        // A copy that cannot say yet how touch behaves, so that no record has gestures.
        internal bool Silent { get; set; }
        public string HandGestures => Silent ? throw new InvalidOperationException("no gestures yet")
            : $$"""{"peekLift":{{Lift}},"oneTapActs":{{(Get("confirm_tap") == "false" ? "true" : "false")}}{{(ReturnsCanceled ? ",\"returnsCanceled\":true" : "")}}}""";
        public event Action<string>? Changed;
        public event Action<string>? Chosen;
        internal int Listeners => Changed?.GetInvocationList().Length ?? 0;
        internal int ChoiceListeners => Chosen?.GetInvocationList().Length ?? 0;
        internal void RaiseChanged(string key) => Changed?.Invoke(key);
        internal void RaiseChosen(string key) => Chosen?.Invoke(key);
        // As the mod's button in the game: the value holds, then the choice is said, then the change.
        internal void Press(string key, bool value)
        {
            var gestures = HandGestures;
            _session![key] = value;
            RaiseChosen(key);
            RaiseChanged(key);
            if (HandGestures != gestures) RaiseChanged("handGestures");
        }
    }

    // The mod's interface by name and shape alone, as it is reached by reflection: without the choice event, and with it.
    private static class PlainTouchApi
    {
        public static int ApiVersion => 1;
        public static bool Start(string storageModId) => true;
        public static string Describe() => """{"settings":[],"unavailable":[]}""";
        public static string? Get(string key) => null;
        public static IDisposable BeginSession(string valuesJson) => new CallbackCancellation(() => { });
        public static bool SetSession(string key, string json) => false;
        public static IDisposable Suppress() => new CallbackCancellation(() => { });
        public static void SetStreamed(bool streamed) { }
        public static string HandGestures => "{}";
        public static event Action<string>? Changed;
        internal static void Press(string key) => Changed?.Invoke(key);
    }

    private static class ChoosingTouchApi
    {
        public static int ApiVersion => 1;
        public static bool Start(string storageModId) => true;
        public static string Describe() => """{"settings":[],"unavailable":[]}""";
        public static string? Get(string key) => null;
        public static IDisposable BeginSession(string valuesJson) => new CallbackCancellation(() => { });
        public static bool SetSession(string key, string json) => false;
        public static IDisposable Suppress() => new CallbackCancellation(() => { });
        public static void SetStreamed(bool streamed) { }
        public static string HandGestures => "{}";
        public static event Action<string>? Changed;
        public static event Action<string>? Chosen;
        internal static void Press(string key)
        {
            Chosen?.Invoke(key);
            Changed?.Invoke(key);
        }
    }

    private sealed class InlineMainThread : IGameMainThread
    {
        public T Invoke<T>(Func<T> action) => action();
        public Task<T> InvokeAsync<T>(Func<Task<T>> action) => action();
    }

    private static void TouchModDecisionChecks(Action<bool, string> check)
    {
        var prior = GameMainThread.Source;
        GameMainThread.Source = new InlineMainThread();
        try
        {
            var log = new List<string>();
            int installedAsked = 0, includedAsked = 0;
            TouchModControl Decide(InstalledTouchMod installed, ITouchMod? own, Func<ITouchMod?> included, bool seat = false)
            {
                log.Clear();
                installedAsked = includedAsked = 0;
                var control = new TouchModControl(seat, log.Add);
                control.Decide(installed, () => { installedAsked++; return own; }, () => { includedAsked++; return included(); });
                check(control.Decided.IsCompletedSuccessfully && log.Count == 1, $"one decision and one log line: {string.Join('|', log)}");
                return control;
            }

            var own = new FakeTouchMod();
            var spare = new FakeTouchMod();
            var control = Decide(InstalledTouchMod.Loaded, own, () => spare);
            check(control.Runs && control.Use(mod => mod == own, false) && includedAsked == 0 && own.Started.Count == 0,
                "a loaded own mod is used and not started again");
            control.Decide(InstalledTouchMod.Absent, () => null, () => spare);
            control.DecideNothing("late");
            check(log.Count == 1 && control.Use(mod => mod == own, false) && spare.Started.Count == 0, "the decision is made once");

            control = Decide(InstalledTouchMod.NotLoaded, own, () => spare);
            check(!control.Runs && installedAsked == 0 && includedAsked == 0, "an own mod that did not load leaves nothing running");
            control = Decide(InstalledTouchMod.Loaded, null, () => spare);
            check(!control.Runs && includedAsked == 0, "an own mod without the interface leaves nothing running");

            control = Decide(InstalledTouchMod.Absent, null, () => spare);
            check(control.Runs && installedAsked == 0 && spare.Started.SequenceEqual(["couchcoop"]), "the included copy is started");
            control = Decide(InstalledTouchMod.Absent, null, () => null);
            check(!control.Runs && log[0].Contains("no included copy"), "no included copy");
            control = Decide(InstalledTouchMod.Absent, null, () => new FakeTouchMod { Starts = false });
            check(!control.Runs, "a copy that refuses to start");
            control = Decide(InstalledTouchMod.Absent, null,
                () => new FakeTouchMod { Failure = new InvalidOperationException("boom") });
            check(!control.Runs && log[0].Contains("boom"), "a copy that throws from Start");
            control = Decide(InstalledTouchMod.Absent, null, () => throw new FileLoadException("unloadable"));
            check(!control.Runs && log[0].Contains("unloadable"), "a copy that cannot be loaded");
            foreach (var installed in new[] { InstalledTouchMod.Absent, InstalledTouchMod.Loaded })
            {
                var other = new FakeTouchMod { ApiVersion = 2 };
                control = Decide(installed, other, () => other);
                check(!control.Runs && other.Started.Count == 0, "another interface version is not used");
            }

            log.Clear();
            control = new TouchModControl(seat: false, log.Add);
            check(!control.Decided.IsCompleted && !control.Runs && control.Use(_ => 1, 7) == 7, "nothing runs before the decision");
            control.DecideNothing("no engine");
            check(control.Decided.IsCompletedSuccessfully && !control.Runs && log.SequenceEqual(["touch options: off: no engine"]),
                "a process that cannot ask decides nothing");

            // A seat is off except during a view with a mod session.
            var seatMod = new FakeTouchMod { Settings = TouchEntries };
            seatMod.Saved["confirm_tap"] = true;
            control = Decide(InstalledTouchMod.Loaded, seatMod, () => null, seat: true);
            check(seatMod.Suppressors == 1, "a seat is suppressed from the decision");
            seatMod.Failure = new InvalidOperationException("no session today");
            var failed = control.ModSession();
            check(seatMod.Suppressors == 1, "a session the mod could not begin leaves the seat suppressed");
            seatMod.Failure = null;
            check(failed.Values.Count == 0 && failed.Unavailable.SequenceEqual(["confirm_tap", "larger_text"]),
                "and offers nothing that could not be changed");
            failed.Dispose();
            IDisposable first = control.ModSession();
            IDisposable second = control.ModSession();
            check(seatMod.Suppressors == 0, "a mod session lifts the suppression");
            first.Dispose();
            first.Dispose();
            check(seatMod.Suppressors == 0, "one of two sessions still holds");
            second.Dispose();
            check(seatMod.Suppressors == 1 && seatMod.Suppressions == 2, "suppressed again after the last session");

            // Without its defaults a session would run on what the player saved.
            var undescribed = new FakeTouchMod { Settings = "nonsense" };
            control = new TouchModControl(seat: true, _ => { });
            control.Decide(InstalledTouchMod.Loaded, () => undescribed, () => null);
            undescribed.Settings = TouchEntries;
            using (var none = control.ModSession())
                check(undescribed.Begun.IsEmpty && undescribed.Suppressors == 1 && none.HandGestures is null
                    && !none.Set("confirm_tap", true) && !none.ReadsMarks,
                    "a mod that could not describe itself has no session, and its seat stays suppressed");

            // The host is on with a mod session, or when nobody watches its view.
            var hostMod = new FakeTouchMod();
            control = Decide(InstalledTouchMod.Loaded, hostMod, () => null);
            check(hostMod.Suppressions == 0, "a host with no viewer is not suppressed");
            first = control.HostViewer();
            second = control.HostViewer();
            var session = control.ModSession();
            check(hostMod.Suppressors == 0 && hostMod.Suppressions == 1, "a mod session lifts the plain viewers' suppression");
            first.Dispose();
            check(hostMod.Suppressors == 0, "a plain viewer remains beside the mod session");
            second.Dispose();
            check(hostMod.Suppressors == 0, "the last viewer lets go");
            session.Dispose();
            check(hostMod.Suppressors == 0, "a mod session's end does not suppress the host");

            // What a view reads and changes through its session.
            var viewMod = new FakeTouchMod { Settings = TouchEntries, Unavailable = "\"larger_text\"" };
            control = Decide(InstalledTouchMod.Loaded, viewMod, () => null);
            var view = control.ModSession();
            var heard = new List<string>();
            view.Changed += heard.Add;
            check(view.Values.OrderBy(value => value.Key).Select(value => (value.Key, value.Value))
                .SequenceEqual([("confirm_tap", true), ("larger_text", false)]), "the values that hold, the declared keys only");
            check(view.Set("larger_text", true) && view.Values["larger_text"] && heard.SequenceEqual(["larger_text"]),
                "one value changed for the view, and heard");
            check(view.Unavailable.SequenceEqual(["larger_text"])
                && view.HandGestures?.GetProperty("peekLift").GetInt32() == 120, "the unavailable keys and the gestures");
            view.Changed += _ => throw new InvalidOperationException("listener failure");
            viewMod.RaiseChanged("confirm_tap");
            viewMod.RaiseChanged("confirm_tap");
            check(log.Count(line => line.Contains("listener failure")) == 1, "nothing is thrown back into the mod");
            view.Dispose();
            view.Dispose();
            heard.Clear();
            viewMod.RaiseChanged("handGestures");
            check(viewMod.Ended == 1 && !view.Set("larger_text", true) && heard.Count == 0, "an ended session is silent");

            // What the player chose with the mod's own button.
            var pressed = new FakeTouchMod { Settings = TouchEntries };
            control = Decide(InstalledTouchMod.Loaded, pressed, () => null);
            view = control.ModSession();
            heard.Clear();
            view.Chosen += key => heard.Add($"chosen {key}");
            view.Changed += key => heard.Add($"changed {key}");
            pressed.Press("larger_text", true);
            pressed.RaiseChosen("every_click_is_touch");
            check(heard.SequenceEqual(["chosen larger_text", "changed larger_text"]),
                $"a choice is heard before its change, for a declared key only: {string.Join('|', heard)}");
            view.Chosen += _ => throw new InvalidOperationException("choice listener failure");
            heard.Clear();
            pressed.Press("confirm_tap", false);
            pressed.RaiseChosen("confirm_tap");
            check(heard.SequenceEqual(["chosen confirm_tap", "changed confirm_tap", "changed handGestures",
                    "chosen confirm_tap"]) && log.Count(line => line.Contains("choice listener failure")) == 1,
                $"nothing is thrown back into the mod from a choice: {string.Join('|', heard)}");
            view.Dispose();
            heard.Clear();
            pressed.RaiseChosen("larger_text");
            check(heard.Count == 0 && pressed.ChoiceListeners == 0, "an ended session hears no choice");

            // By reflection, the event is bound if the copy has it.
            var without = ReflectedTouchMod.From(typeof(PlainTouchApi));
            var with = ReflectedTouchMod.From(typeof(ChoosingTouchApi));
            Action<string> chosen = key => heard.Add($"chosen {key}"), changed = key => heard.Add($"changed {key}");
            heard.Clear();
            foreach (var copy in new[] { without, with })
            {
                copy.Chosen += chosen;
                copy.Changed += changed;
            }
            PlainTouchApi.Press("a");
            ChoosingTouchApi.Press("b");
            check(heard.SequenceEqual(["changed a", "chosen b", "changed b"]),
                $"a copy without the choice event works, one with it is heard: {string.Join('|', heard)}");
            heard.Clear();
            foreach (var copy in new[] { without, with })
            {
                copy.Chosen -= chosen;
                copy.Changed -= changed;
            }
            PlainTouchApi.Press("a");
            ChoosingTouchApi.Press("b");
            check(heard.Count == 0, "and both let go");
            control = Decide(InstalledTouchMod.Loaded, without, () => null);
            using (var old = control.ModSession())
            {
                old.Changed += heard.Add;
                PlainTouchApi.Press("handGestures");
                check(heard.SequenceEqual(["handGestures"]) && log.Count == 1,
                    $"a session over a copy without the event works as before: {string.Join('|', log)}");
            }
            control = new TouchModControl(seat: false, log.Add);
            control.DecideNothing("test");
            using (var nothing = control.ModSession())
                check(nothing.Values.Count == 0 && nothing.Unavailable.Count == 0 && nothing.HandGestures is null
                    && !nothing.Set("confirm_tap", true), "with nothing running a session holds nothing");

            var early = new FakeTouchMod();
            control = new TouchModControl(seat: false, log.Add);
            first = control.HostViewer();
            control.Decide(InstalledTouchMod.Loaded, () => early, () => null);
            check(early.Suppressors == 1, "a viewer that came before the decision counts");
            first.Dispose();
            check(early.Suppressors == 0, "and lets go");

            var broken = new FakeTouchMod();
            control = Decide(InstalledTouchMod.Loaded, broken, () => null);
            broken.Failure = new InvalidOperationException("later failure");
            control.HostViewer().Dispose();
            control.HostViewer().Dispose();
            check(control.Use<int>(_ => throw broken.Failure, 3) == 3, "a failed call answers with the fallback");
            check(log.Count(line => line.Contains("later failure")) == 1, "later failures are logged once");
        }
        finally { GameMainThread.Source = prior; }

        static InstalledTouchMod Installed(params (string?, string)[] mods) => SessionTouch.Installed(mods);
        check(Installed() == InstalledTouchMod.Absent && Installed(("other", "Loaded"), (null, "Failed")) == InstalledTouchMod.Absent,
            "no own mod");
        check(Installed(("bettertouch", "Loaded")) == InstalledTouchMod.Loaded
            && Installed(("BetterTouch", "Disabled"), ("bettertouch", "Loaded")) == InstalledTouchMod.Loaded, "own mod loaded");
        check(Installed(("bettertouch", "Disabled")) == InstalledTouchMod.NotLoaded
            && Installed((" BetterTouch ", "Failed")) == InstalledTouchMod.NotLoaded, "own mod known and not loaded");
        check(Installed(("bettertouch", "AddedAtRuntime")) == InstalledTouchMod.Absent, "a mod added while running is not this run's");
    }

    // The copy the build put beside this assembly, when the mod's checkout was there to build it from.
    private static void IncludedTouchModCheck(Action<bool, string> check)
    {
        var path = Path.Combine(AppContext.BaseDirectory, SessionTouch.IncludedAssembly + ".dll");
        if (!File.Exists(path))
        {
            Console.WriteLine("Session v1: no included touch mod in this build; its check is skipped");
            return;
        }

        var mod = ReflectedTouchMod.From(System.Reflection.Assembly.LoadFrom(path));
        check(mod.ApiVersion == ReflectedTouchMod.Version, "included copy's interface version");
        using var description = JsonDocument.Parse(mod.Describe());
        check(description.RootElement.GetProperty("settings").GetArrayLength() > 0
            && description.RootElement.GetProperty("unavailable").ValueKind == JsonValueKind.Array,
            "included copy describes its settings without being started");
        check(ReflectedTouchMod.Find(SessionTouch.IncludedAssembly)?.ApiVersion == ReflectedTouchMod.Version
            && ReflectedTouchMod.Find("no-such-assembly") is null, "a loaded copy is found by assembly name");
    }

    // The mod's settings in the profile and the offer, and the wait for the decision behind both and behind a join.
    private static async Task TouchModProfileRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        const string offer = "/client/session/offer.json";
        const string profile = "/client/session/profile.json";
        var minorJoin = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"C\",\"minor\":1");
        var prior = SessionTouch.Process;
        var log = new List<string>();
        TouchModControl Use(TimeSpan? wait = null)
        {
            log.Clear();
            return SessionTouch.Process = new TouchModControl(seat: false, log.Add)
            {
                DecisionWait = wait ?? TimeSpan.FromSeconds(10),
            };
        }
        static Task Decide(TouchModControl control, ITouchMod mod) => GameMainThread.InvokeAsync(() =>
        {
            control.Decide(InstalledTouchMod.Loaded, () => mod, () => null);
            return Task.FromResult(true);
        });
        try
        {
            await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
            {
                async Task<string> Fetch(string target, bool secure)
                    => Encoding.UTF8.GetString(await SessionArtifactAsync(server, target, secure, token));
                void Describes(string offered, string served, string label)
                {
                    using var document = JsonDocument.Parse(offered);
                    var controls = document.RootElement.GetProperty("layers")[1];
                    var bytes = Encoding.UTF8.GetBytes(served);
                    check(controls.GetProperty("bytes").GetInt32() == bytes.Length
                        && controls.GetProperty("sha256").GetString() == SessionProfile.Digest(bytes), label);
                }

                foreach (var secure in new[] { false, true })
                {
                    var scheme = secure ? "HTTPS" : "HTTP";
                    Use().DecideNothing("test");
                    string todayOffer = await Fetch(offer, secure), todayProfile = await Fetch(profile, secure);
                    var minorOffer = await Fetch(offer + "?minor=1", secure);
                    var minorProfile = await Fetch(profile + "?minor=1", secure);

                    var control = Use();
                    check(await Fetch(offer, secure) == todayOffer && await Fetch(profile, secure) == todayProfile,
                        $"{scheme} without a minor nothing waits for the decision");
                    var offering = Fetch(offer + "?minor=1", secure);
                    var serving = Fetch(profile + "?minor=1", secure);
                    await Task.Delay(100, token);
                    check(!offering.IsCompleted && !serving.IsCompleted, $"{scheme} a minor waits for the decision");
                    await Decide(control, new FakeTouchMod { Settings = TouchEntries });
                    string offered = await offering, served = await serving;
                    const string end = "for this seat.\"}],\"presets\"";
                    check(minorProfile.Contains(end)
                        && served == minorProfile.Replace(end, "for this seat.\"}," + TouchEntries + "],\"presets\""),
                        $"{scheme} the mod's settings follow the seat's own, in order and unchanged: {served}");
                    Describes(offered, served, $"{scheme} an offer asked for before the decision describes the profile");
                    check(offered != minorOffer && await Fetch(offer + "?minor=1", secure) == offered
                        && await Fetch(profile + "?minor=1", secure) == served, $"{scheme} and both stay");
                    check(await Fetch(offer, secure) == todayOffer && await Fetch(profile, secure) == todayProfile,
                        $"{scheme} without a minor the mod changes nothing");

                    await Decide(Use(), new FakeTouchMod { Failure = new InvalidOperationException("boom") });
                    check(await Fetch(offer + "?minor=1", secure) == minorOffer
                        && await Fetch(profile + "?minor=1", secure) == minorProfile
                        && log.Count(line => line.Contains("boom")) == 1,
                        $"{scheme} a mod that cannot describe itself adds nothing");

                    control = Use(TimeSpan.FromMilliseconds(50));
                    foreach (var target in new[] { offer, profile })
                    {
                        var (status, body) = await SessionResponseAsync(server, target + "?minor=1", secure, token);
                        check(status == 503 && body.Length == 0, $"{scheme} {target} gives up waiting");
                    }
                    check(await Fetch(profile, secure) == todayProfile, $"{scheme} without a minor still served");
                    await Decide(control, new FakeTouchMod { Settings = TouchEntries });
                    check(await Fetch(profile + "?minor=1", secure) == served, $"{scheme} served once decided");
                }

                async Task<string> NextType(ClientWebSocket socket)
                {
                    using var message = JsonDocument.Parse(await ReadWsMessageAsync(socket, token));
                    return message.RootElement.GetProperty("type").GetString()!;
                }
                async Task<bool> Reaches(ClientWebSocket socket, string wanted)
                {
                    while (true)
                    {
                        var type = await NextType(socket);
                        if (type == wanted) return true;
                        if (type is "stream" or "denied") return false;
                    }
                }
                async Task Leave((ClientWebSocket Socket, Task Done) link)
                {
                    await SendControlAsync(link.Socket, """{"type":"leave","viewGeneration":1}""");
                    await link.Done.WaitAsync(token);
                }

                var undecided = Use();
                var plain = await ConnectSessionAsync(server, token);
                using (plain.Socket)
                {
                    await SendControlAsync(plain.Socket, SessionJoinText);
                    check(await Reaches(plain.Socket, "stream") && !undecided.Decided.IsCompleted,
                        "a join without a minor does not wait");
                    await Leave(plain);
                }

                var gone = await ConnectSessionAsync(server, token);
                using (gone.Socket)
                {
                    await SendControlAsync(gone.Socket, minorJoin);
                    check(await NextType(gone.Socket) == "progress", "the join is under way");
                    await Leave(gone);
                    check(!undecided.Decided.IsCompleted, "a leave ends a join that still waits");
                }

                var waiting = await ConnectSessionAsync(server, token);
                using (waiting.Socket)
                {
                    await SendControlAsync(waiting.Socket, minorJoin);
                    check(await NextType(waiting.Socket) == "progress", "the join is under way");
                    var next = Reaches(waiting.Socket, "stream");
                    await Task.Delay(100, token);
                    check(!next.IsCompleted, "a join with a minor waits for the decision");
                    await Decide(undecided, new FakeTouchMod());
                    check(await next, "and goes on once decided");
                    await Leave(waiting);
                }

                Use(TimeSpan.FromMilliseconds(50));
                var late = await ConnectSessionAsync(server, token);
                using (late.Socket)
                {
                    await SendControlAsync(late.Socket, minorJoin);
                    check(await DenialAsync(late.Socket) == "The game is still starting. Wait a moment and try again.",
                        "startup refusal after waiting for the decision");
                    await late.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
                    await late.Done.WaitAsync(token);
                }
            });
        }
        finally { SessionTouch.Process = prior; }
    }

    // Which viewers of the host's own view switch the mod off there, through the real connection.
    private static async Task TouchModViewerRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var mod = new FakeTouchMod();
        var prior = SessionTouch.Process;
        SessionTouch.Process = new TouchModControl(seat: false, _ => { });
        try
        {
            var host = new SessionHost();
            await WithSessionServerAsync(host, async (server, _, _) =>
            {
                await GameMainThread.InvokeAsync(() =>
                {
                    SessionTouch.Process.Decide(InstalledTouchMod.Loaded, () => mod, () => null);
                    return Task.FromResult(true);
                });

                async Task Expected(int suppressors, string label)
                {
                    await FlushGameThreadAsync(token);
                    check(mod.Suppressors == suppressors, label);
                }
                async Task Watch(ClientWebSocket socket, bool on)
                {
                    await SendWatchAsync(socket, on);
                    await SendControlAsync(socket, """{"type":"ping","t0":1}""");
                    while (true)
                    {
                        using var reply = JsonDocument.Parse(await ReadWsMessageAsync(socket, token));
                        if (reply.RootElement.GetProperty("type").GetString() == "pong") return;
                    }
                }

                await Expected(0, "no viewer, not suppressed");
                // Old web clients connect to a host without the session fixture's renderer, which admits one page.
                using var oldRoot = new TempStaticRoot();
                using var access = new TestHostBrowserAccess();
                await using var old = new CouchCoopBrowserServer(new StaticSpaFileProvider(oldRoot.Path),
                    new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                    headlessManagerFactory: () => null, isHeadlessClient: false, hostBrowserAccess: access);
                await old.StartAsync();
                var first = await ConnectLegacyAsync(old, token, watch: false);
                using var a = first.Socket;
                await Expected(0, "an old client that does not watch");
                await Watch(a, true);
                await Expected(1, "an old web client watching the host");
                var second = await ConnectLegacyAsync(old, token, watch: true);
                using var b = second.Socket;
                await Watch(b, true);
                await Expected(1, "two old viewers hold once");
                await Watch(a, false);
                await Expected(1, "one old viewer left watching");
                b.Abort();
                await second.Done.WaitAsync(token);
                await Expected(0, "a broken old socket lets go");
                await Watch(a, true);
                await Expected(1, "watching again");
                access.Set(false);
                await Expected(0, "an old viewer without access is shown nothing");
                await Watch(a, false);
                await Watch(a, true);
                await Expected(0, "nor when it asks again");
                access.Set(true);
                await Expected(1, "access brings it back");
                await a.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
                await first.Done.WaitAsync(token);
                await Expected(0, "a closed old socket lets go");
                access.Set(false);
                access.Set(true);
                await Expected(0, "and is not brought back");

                foreach (var broken in new[] { false, true })
                {
                    var link = await ConnectSessionAsync(server, token);
                    using var socket = link.Socket;
                    await SendControlAsync(socket, SessionJoinText);
                    _ = await ReadNextWsMessageOfTypeAsync(socket, "stream");
                    await Expected(1, "a session view without a minor");
                    if (broken) socket.Abort();
                    else await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                    await link.Done.WaitAsync(token);
                    await Expected(0, "the view's end lets go");
                }

                var suppressions = mod.Suppressions;
                var current = await ConnectSessionAsync(server, token);
                using var session = current.Socket;
                await SendControlAsync(session, SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"C\",\"minor\":1"));
                _ = await ReadNextWsMessageOfTypeAsync(session, "stream");
                await Expected(0, "a session view with a minor does not suppress");
                check(mod.Suppressions == suppressions, "nor did it for a moment");
                await SendControlAsync(session, """{"type":"leave","viewGeneration":1}""");
                await current.Done.WaitAsync(token);

                // A seat's own viewers are not viewers of the host's view.
                var seatMod = new FakeTouchMod();
                var seatControl = SessionTouch.Process = new TouchModControl(seat: true, _ => { });
                await OnGameThread(() => seatControl.Decide(InstalledTouchMod.Loaded, () => seatMod, () => null));
                using var root = new TempStaticRoot();
                await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                    new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                    isHeadlessClient: true, rendererSwapHost: new SessionHost());
                await seat.StartAsync();
                var seated = await ConnectLegacyAsync(seat, token, watch: true);
                using var c = seated.Socket;
                await Watch(c, true);
                await Expected(0, "a seat's viewer claims nothing on the host");
                check(seatMod.Suppressors == 1, "the old viewer's own seat keeps touch suppressed");
                c.Abort();
                await seated.Done.WaitAsync(token);
            });
        }
        finally { SessionTouch.Process = prior; }
    }

    // Claims are queued on the game thread, so a later item on it runs after them. It is queued from a pool
    // thread: from the game thread itself it would run at once.
    private static Task FlushGameThreadAsync(CancellationToken token)
        => Task.Run(() => GameMainThread.InvokeAsync(() => Task.FromResult(true)), token);

    private const string TouchEntries =
        """{"key":"confirm_tap","label":"Confirm taps","type":"bool","default":true,"group":"readability","scope":"seat","applies":"live"},"""
        + """{"key":"larger_text","label":"Larger text","type":"bool","default":false,"group":"readability","scope":"seat","applies":"live","deviceDefaults":{"phone":true}}""";

    // What a session starts from: every declared default, and every click from touch off.
    private const string TouchDefaults = """{"confirm_tap":true,"larger_text":false,"every_click_is_touch":false}""";

    // The life of a view's mod session, through the real connection: on the host's own view and on a seat.
    private static async Task TouchModSessionRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var minorJoin = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"C\",\"minor\":1");
        const string leave = """{"type":"leave","viewGeneration":1}""";
        var prior = SessionTouch.Process;
        var log = new List<string>();
        async Task<TouchModControl> Decided(FakeTouchMod? mod, bool seat)
        {
            log.Clear();
            var control = SessionTouch.Process = new TouchModControl(seat, log.Add);
            await GameMainThread.InvokeAsync(() =>
            {
                if (mod is null) control.DecideNothing("test");
                else control.Decide(InstalledTouchMod.Loaded, () => mod, () => null);
                return Task.FromResult(true);
            });
            return control;
        }
        static FakeTouchMod Mod() => new() { Settings = TouchEntries, Unavailable = "\"larger_text\"" };
        // A change as a request of the view will make it.
        Task Change(FakeTouchMod mod, string key, bool value) => GameMainThread.InvokeAsync(
            () => Task.FromResult(mod.SetSession(key, value ? "true" : "false")));
        async Task<(ClientWebSocket Socket, Task Done)> View(CouchCoopBrowserServer server, string join,
            CancellationToken serving = default)
        {
            var link = await ConnectSessionAsync(server, serving.CanBeCanceled ? serving : token);
            await SendControlAsync(link.Socket, join);
            _ = await ReadNextWsMessageOfTypeAsync(link.Socket, "stream");
            await FlushGameThreadAsync(token);
            return link;
        }
        async Task End((ClientWebSocket Socket, Task Done) link)
        {
            using var socket = link.Socket;
            await SendControlAsync(socket, leave);
            await link.Done.WaitAsync(token);
            await FlushGameThreadAsync(token);
        }
        static CouchCoopBrowserServer Server(TempStaticRoot root, SessionHost renderer, bool seat,
            TestHostBrowserAccess? access = null)
            => new(new StaticSpaFileProvider(root.Path), new CapturingAssetAdapter(),
                new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0, headlessManagerFactory: () => null,
                isHeadlessClient: seat, rendererSwapHost: renderer, hostBrowserAccess: access);

        try
        {
            await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
            {
                var mod = Mod();
                mod.Saved["confirm_tap"] = false;
                await Decided(mod, seat: false);
                check(mod.Begun.IsEmpty && !mod.Streamed, "nothing before a view");

                // A view that starts in C has the session too, and any way it ends, ends it.
                var link = await View(server, minorJoin);
                check(mod.Begun.ToArray() is [TouchDefaults] && mod.InSession && mod.Streamed && mod.Suppressors == 0
                    && mod.Listeners == 1, $"the host's own view begins from the defaults: {string.Join('|', mod.Begun)}");
                await Change(mod, "confirm_tap", false);
                await End(link);
                check(mod.Ended == 1 && !mod.InSession && !mod.Streamed && mod.Listeners == 0 && mod.Get("confirm_tap") == "false",
                    "a leave ends it, and the host's own values come back");

                link = await View(server, minorJoin);
                check(mod.Begun.ToArray() is [TouchDefaults, TouchDefaults] && mod.Get("confirm_tap") == "true",
                    "the next view starts from the defaults");
                link.Socket.Abort();
                await link.Done.WaitAsync(token);
                link.Socket.Dispose();
                await FlushGameThreadAsync(token);
                check(mod.Ended == 2 && !mod.InSession && !mod.Streamed, "a broken socket ends it");

                link = await View(server, minorJoin);
                using (link.Socket)
                {
                    await SendControlAsync(link.Socket, """{"type":"unknown","viewGeneration":1}""");
                    _ = await ReadNextWsMessageOfTypeAsync(link.Socket, "denied");
                    await FlushGameThreadAsync(token);
                    check(mod.Ended == 3 && !mod.InSession && !mod.Streamed, "a denied view ends it");
                    await link.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
                    await link.Done.WaitAsync(token);
                }

                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    link = await View(server, minorJoin, stop.Token);
                    using var socket = link.Socket;
                    stop.Cancel();
                    try { await link.Done.WaitAsync(token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    await FlushGameThreadAsync(token);
                    check(mod.Ended == 4 && !mod.InSession, "a server that stops ends it");
                }

                // A fallback keeps the session and its values.
                link = await View(server, minorJoin.Replace("\"layer\":\"C\"", "\"layer\":\"B\""));
                _ = await NextSettingsAsync(link.Socket);
                await Change(mod, "larger_text", true);
                _ = await NextSettingsAsync(link.Socket);
                await SendControlAsync(link.Socket, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                await SendControlAsync(link.Socket, """{"type":"settings","viewGeneration":1,"values":{"refreshRate":30}}""");
                var answer = await NextSettingsAsync(link.Socket);
                check(answer.GetProperty("values").GetProperty("refreshRate").GetInt32() == 30
                    && mod.Begun.Count == 5 && mod.Ended == 4 && mod.Get("larger_text") == "true",
                    "a fallback to C keeps the values");

                // Old viewers of the host's own view beside the view with a session.
                using (var oldRoot = new TempStaticRoot())
                using (var access = new TestHostBrowserAccess())
                {
                    await using var other = Server(oldRoot, new SessionHost(), seat: false, access);
                    await other.StartAsync();
                    var old = await ConnectLegacyAsync(other, token, watch: true);
                    using var socket = old.Socket;
                    await SendWatchAsync(socket, true);
                    await SendControlAsync(socket, """{"type":"ping","t0":1}""");
                    _ = await ReadNextWsMessageOfTypeAsync(socket, "pong");
                    await FlushGameThreadAsync(token);
                    check(mod.Suppressors == 0 && mod.InSession && mod.Streamed, "an old web client beside it: the touch mod stays on");
                    socket.Abort();
                    await old.Done.WaitAsync(token);
                    await FlushGameThreadAsync(token);
                    check(mod.Suppressors == 0 && mod.InSession, "and back once it left");

                    await using var plain = Server(oldRoot, new SessionHost(), seat: false, access);
                    await plain.StartAsync();
                    var view = await View(plain, SessionJoinText);
                    check(mod.Suppressors == 0 && mod.Begun.Count == 5, "a session client without a minor beside it: no session of its own");
                    await End(view);
                    check(mod.Suppressors == 0 && mod.Ended == 4 && mod.Streamed, "nor does it end the other's");
                }
                await End(link);
                check(mod.Ended == 5 && !mod.InSession && !mod.Streamed, "the view's end");

                await Decided(null, seat: false);
                await End(await View(server, minorJoin));
                check(log.Count == 1, "without the mod a view has nothing to begin or end");

                var broken = Mod();
                await Decided(broken, seat: false);
                broken.Failure = new InvalidOperationException("no session today");
                await End(await View(server, minorJoin));
                await End(await View(server, minorJoin));
                check(broken.Begun.IsEmpty && log.Count(line => line.Contains("no session today")) == 1,
                    "a mod that throws from BeginSession: logged once, and the view runs");
            });

            // A seat's own process holds the session, also for a view the host relays to it.
            await WithSessionServerAsync(new SessionHost(), async (_, _, _) =>
            {
                var mod = Mod();
                await Decided(mod, seat: true);
                using var root = new TempStaticRoot();
                await using var seat = Server(root, new SessionHost(), seat: true);
                await seat.StartAsync();
                check(mod.Suppressors == 1 && mod.Streamed, "a seat is off and streamed from the start");

                // A seat takes a session from its host's pipe alone.
                var endpoint = SeatBrowserPipe.EndpointFor(Guid.NewGuid().ToString("N"));
                var credential = new string('b', 64);
                await using var pipe = SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync);
                async Task Relayed(string join, Action held)
                {
                    using var link = await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, true, token);
                    Task Send(string record) => link.SendAsync(Encoding.UTF8.GetBytes(record).AsMemory(),
                        WebSocketMessageType.Text, true, token).AsTask();
                    await Send(join);
                    JsonElement? message;
                    do { message = await SessionWire.ReadAsync(link, token); }
                    while (message is { } record && record.GetProperty("type").GetString() != "stream");
                    check(message is not null, "a seat's view has its stream");
                    await FlushGameThreadAsync(token);
                    held();
                    await Send(leave);
                    while (await SessionWire.ReadAsync(link, token) is not null) { }
                    await FlushGameThreadAsync(token);
                }

                await Relayed(SessionJoinText,
                    () => check(mod.Suppressors == 1 && mod.Begun.IsEmpty, "a viewer without a minor leaves the seat off"));
                await Relayed(minorJoin, () => check(mod.Suppressors == 0 && mod.Begun.ToArray() is [TouchDefaults],
                    "a seat's view lifts it, from the defaults"));
                check(mod.Suppressors == 1 && mod.Ended == 1 && mod.Streamed, "off again and still streamed");
            });

            var relayed = Mod();
            var other = Mod();
            var firstControl = await Decided(relayed, seat: true);
            var secondControl = new TouchModControl(seat: true, _ => { });
            await OnGameThread(() => secondControl.Decide(InstalledTouchMod.Loaded, () => other, () => null));
            await SessionSeatsAsync(token, profile: true, minor1: true,
                prepare: (a, b) => (a.Touch, b.Touch) = (firstControl, secondControl));
            await FlushGameThreadAsync(token);
            foreach (var mod in new[] { relayed, other })
                check(mod.Begun.Count == 1 && mod.Ended == 1 && mod.Listeners == 0 && mod.Suppressors == 1,
                    $"each relayed view has one session, its seat's: {mod.Begun.Count} begun, {mod.Ended} ended");
        }
        finally { SessionTouch.Process = prior; }
    }

    private static async Task<JsonElement> NextSettingsAsync(ClientWebSocket socket)
    {
        using var record = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "settings"));
        return record.RootElement.Clone();
    }

    // The next record of the view's own control: choices and objects come on their own schedule.
    private static async Task<JsonElement> NextControlAsync(ClientWebSocket socket, CancellationToken token)
    {
        while (true)
        {
            using var record = JsonDocument.Parse(await ReadWsMessageAsync(socket, token));
            if (record.RootElement.GetProperty("type").GetString() is not ("choices" or "objects"))
                return record.RootElement.Clone();
        }
    }

    private static bool SameJson(JsonElement actual, string expected)
        => JsonNode.DeepEquals(JsonNode.Parse(actual.GetRawText()), JsonNode.Parse(expected));

    private static string SettingsRequest(string values)
        => $$$"""{"type":"settings","viewGeneration":1,"values":{{{{values}}}}}""";

    private static string SettingsRecord(string values, string more = "")
        => $$$"""{"type":"settings","viewGeneration":1,"values":{{{{values}}}}{{{more}}}}""";

    private const string Tapping = ""","gestures":{"peekLift":120,"oneTapActs":false}""";
    private const string OneTap = ""","gestures":{"peekLift":120,"oneTapActs":true}""";

    private static async Task SharedBrowserSettingsAsync(bool seat, CancellationToken token, Action<bool, string> check)
    {
        var prior = SessionTouch.Process;
        try
        {
            foreach (var browserFirst in new[] { false, true })
            {
                var host = new SessionHost { Rate = 24 };
                await WithSessionServerAsync(host, async (view, _, _) =>
                {
                    var control = SessionTouch.Process = new TouchModControl(seat, _ => { });
                    await OnGameThread(() => control.DecideNothing("test"));
                    if (seat)
                        await WithSharedBrowserSeatAsync(view, host, token, Exercise);
                    else
                        await Exercise(view, () => Task.CompletedTask, () => Task.FromResult("/ws?" + StreamingQuery));
                    await FlushGameThreadAsync(token);
                    check(host.Rate == (seat ? 40 : 24),
                        "the final browser departure restores the host cap and retains a seat's cap");
                }, seat: seat);

                async Task Exercise(CouchCoopBrowserServer server, Func<Task> startSeat, Func<Task<string>> browserPath)
                {
                    async Task<(ClientWebSocket Socket, Task Done)> Browser()
                    {
                        var link = await ConnectSessionAsync(server, token, secure: false, origin: null,
                            path: await browserPath());
                        using var initial = await ReadSessionAsync(link.Socket);
                        var record = initial.RootElement;
                        check((record.TryGetProperty("settingsInUse", out var flag) && flag.GetBoolean()) == !browserFirst,
                            $"the browser's first session reports whether a session device is there: {record.GetRawText()}");
                        if (!browserFirst)
                            check(record.GetProperty("refreshRate").GetInt32() == 30
                                && record.GetProperty("streamFreezeSpines").GetBoolean(), "browser inherits the changed settings");
                        await SendWatchAsync(link.Socket, true);
                        await Ping(link.Socket);
                        return link;
                    }
                    async Task Ping(ClientWebSocket socket)
                    {
                        await SendControlAsync(socket, """{"type":"ping","t0":1}""");
                        _ = await ReadNextWsMessageOfTypeAsync(socket, "pong");
                    }
                    async Task<(ClientWebSocket Socket, Task Done)> Native()
                    {
                        var link = await ConnectSessionAsync(server, token);
                        await SendControlAsync(link.Socket, ProfileJoinText[..^1] + ",\"minor\":1}");
                        await startSeat();
                        _ = await ReadNextWsMessageOfTypeAsync(link.Socket, "stream");
                        var record = await NextSettingsAsync(link.Socket);
                        check((record.TryGetProperty("inUse", out var flag) && flag.GetBoolean()) == browserFirst,
                            "the browser's prior watch counts for inUse");
                        var values = record.GetProperty("values");
                        check(values.GetProperty("refresh_rate").GetInt32() == (browserFirst ? 30 : 24)
                            && values.GetProperty("stream_freeze_spines").GetBoolean() == browserFirst,
                            "native join keeps the screen's values");
                        return link;
                    }
                    async Task ToldBrowser(ClientWebSocket socket, int rate, bool freeze, bool inUse)
                    {
                        while (true)
                        {
                            using var message = await ReadSessionAsync(socket);
                            var record = message.RootElement;
                            if (record.TryGetProperty("refreshRate", out var fps) && fps.GetInt32() == rate
                                && record.TryGetProperty("streamFreezeSpines", out var stills) && stills.GetBoolean() == freeze
                                && (record.TryGetProperty("settingsInUse", out var flag) && flag.GetBoolean()) == inUse)
                                break;
                        }
                        check(true, "the watching browser receives the screen's settings and sharing state without a request");
                    }
                    async Task NativeChange(ClientWebSocket socket, string values)
                    {
                        await SendControlAsync(socket, SettingsRequest(values));
                        _ = await NextSettingsAsync(socket);
                    }

                    (ClientWebSocket Socket, Task Done) browser, native;
                    if (browserFirst)
                    {
                        browser = await Browser();
                        await SendControlAsync(browser.Socket, """{"type":"settings","refreshRate":30,"streamFreezeSpines":true}""");
                        await Ping(browser.Socket);
                        native = await Native();
                        await ToldBrowser(browser.Socket, 30, true, true);
                    }
                    else
                    {
                        native = await Native();
                        await NativeChange(native.Socket, "\"refresh_rate\":30,\"stream_freeze_spines\":true");
                        browser = await Browser();
                    }
                    using var old = browser.Socket;
                    using var device = native.Socket;
                    await NativeChange(device, "\"refresh_rate\":40");
                    await ToldBrowser(old, 40, true, true);
                    await SendControlAsync(old, """{"type":"settings","streamFreezeSpines":false}""");
                    var news = await NextSettingsAsync(device);
                    check(SameJson(news, SettingsRecord("\"stream_freeze_spines\":false"))
                        && host.Rate == 40 && !host.Freeze, "one browser edit reaches the session device and keeps the other settings");
                    await ToldBrowser(old, 40, false, true);
                    await SendControlAsync(device, """{"type":"leave","viewGeneration":1}""");
                    await native.Done.WaitAsync(token);
                    await ToldBrowser(old, 40, false, false);
                    old.Abort();
                    await browser.Done.WaitAsync(token);
                }
            }
        }
        finally
        {
            SessionTouch.Process = prior;
        }
    }

    private static async Task SharedSessionSettingsAsync(CancellationToken token, Action<bool, string> check)
    {
        var prior = SessionTouch.Process;
        var mod = new FakeTouchMod { Settings = TouchEntries, Unavailable = "\"larger_text\"" };
        var host = new SessionHost { Rate = 24 };
        var joinB = ProfileJoinText[..^1] + ",\"minor\":1}";
        var joinC = SessionJoinText[..^1] + ",\"minor\":1}";
        const string own = ""","unavailable":[""" + SoundKeys + ""","larger_text"],"sharedScreen":true""";
        const string leave = """{"type":"leave","viewGeneration":1}""";
        try
        {
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                var control = SessionTouch.Process = new TouchModControl(seat: false, _ => { });
                await OnGameThread(() => control.Decide(InstalledTouchMod.Loaded, () => mod, () => null));

                async Task<(ClientWebSocket Socket, Task Done)> Join(string join)
                {
                    var link = await ConnectSessionAsync(server, token);
                    await SendControlAsync(link.Socket, join);
                    _ = await ReadNextWsMessageOfTypeAsync(link.Socket, "stream");
                    return link;
                }
                async Task End((ClientWebSocket Socket, Task Done) link)
                {
                    using var socket = link.Socket;
                    await SendControlAsync(socket, leave);
                    await link.Done.WaitAsync(token);
                    await FlushGameThreadAsync(token);
                }
                async Task Told(ClientWebSocket socket, string record, string label)
                {
                    var actual = await NextSettingsAsync(socket);
                    check(SameJson(actual, record), $"{label}: {actual.GetRawText()}");
                }
                async Task Ask(ClientWebSocket socket, string values, string record)
                {
                    await SendControlAsync(socket, SettingsRequest(values));
                    await Told(socket, record, "answer");
                }

                var a = await Join(joinB);
                using var first = a.Socket;
                await Told(first, SettingsRecord(
                    "\"refresh_rate\":24,\"stream_freeze_spines\":false,\"still_particles\":false,\"confirm_tap\":true,\"larger_text\":false",
                    own + Tapping), "the first viewer starts with the defaults");
                await Ask(first, "\"confirm_tap\":false,\"refresh_rate\":30,\"stream_freeze_spines\":true",
                    SettingsRecord("\"confirm_tap\":false,\"refresh_rate\":30,\"stream_freeze_spines\":true", OneTap));

                var b = await Join(joinB);
                using var second = b.Socket;
                await Told(second, SettingsRecord(
                    "\"refresh_rate\":30,\"stream_freeze_spines\":true,\"still_particles\":false,\"confirm_tap\":false,\"larger_text\":false",
                    own + ""","inUse":true""" + OneTap), "the second viewer inherits the running settings");
                check(mod.Begun.Count == 1, "only one mod session begins");

                await OnGameThread(() => mod.Press("larger_text", true));
                foreach (var socket in new[] { first, second })
                    await Told(socket, SettingsRecord("\"larger_text\":true"), "no input yet, no chosen");
                await Ask(second, "\"confirm_tap\":true,\"refresh_rate\":18",
                    SettingsRecord("\"confirm_tap\":true,\"refresh_rate\":18", Tapping));
                await Told(first, SettingsRecord("\"confirm_tap\":true,\"refresh_rate\":18", Tapping),
                    "another viewer's request is news");
                runtime.OnAction = () => mod.Press("confirm_tap", false);
                await SendControlAsync(first, """{"type":"input","viewGeneration":1,"requestId":1,"sequence":1,"displayedRevision":5,"action":{"kind":"key","key":"Space","pressed":true}}""");
                await Told(first, SettingsRecord("\"confirm_tap\":false", ""","chosen":["confirm_tap"]""" + OneTap),
                    "choice belongs to the viewer whose input executes");
                await Told(second, SettingsRecord("\"confirm_tap\":false", OneTap), "other viewer hears only the value");
                runtime.OnAction = null;
                runtime.ActionSucceeds = false;
                await SendControlAsync(second, """{"type":"input","viewGeneration":1,"requestId":1,"sequence":1,"displayedRevision":5,"action":{"kind":"key","key":"Space","pressed":true}}""");
                var refused = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(second, "result")).RootElement;
                check(refused.GetProperty("outcome").GetString() == "refused", "the second viewer's press failed");
                runtime.ActionSucceeds = true;
                await OnGameThread(() => mod.Press("larger_text", false));
                await Told(first, SettingsRecord("\"larger_text\":false", ""","chosen":["larger_text"]"""),
                    "a failed press leaves the prior viewer's choice attribution");
                await Told(second, SettingsRecord("\"larger_text\":false"), "a failed press does not earn a choice");
                access.Set(false);
                foreach (var socket in new[] { first, second })
                    _ = await ReadNextWsMessageOfTypeAsync(socket, "access");
                access.Set(true);
                foreach (var socket in new[] { first, second })
                    await Told(socket, SettingsRecord(
                        "\"refresh_rate\":18,\"stream_freeze_spines\":true,\"still_particles\":false,\"confirm_tap\":false,\"larger_text\":false",
                        own + OneTap), "access restored reports everything without inUse");
                await End(a);
                check(mod.InSession && mod.Ended == 0 && mod.Get("confirm_tap") == "false",
                    "the first viewer's departure leaves the shared session running");

                var initialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                host.SettingsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
                host.SettingsGate = initialGate;
                var c = await Join(joinC);
                using var plain = c.Socket;
                await host.SettingsWritten.Task.WaitAsync(token);
                access.Regrant();
                initialGate.SetResult();
                await Told(plain, SettingsRecord("\"refreshRate\":18,\"streamFreezeSpines\":true",
                    ""","sharedScreen":true,"inUse":true""" + OneTap), "C inherits the same held values after the first grant moved");
                await Ask(plain, "\"refreshRate\":32", SettingsRecord("\"refreshRate\":32", ""","sharedScreen":true""" + OneTap));
                await Told(second, SettingsRecord("\"refresh_rate\":32"), "C's frame rate reaches B");
                await Ask(second, "\"refresh_rate\":40", SettingsRecord("\"refresh_rate\":40"));
                // Only C's names can appear here.
                var news = await NextSettingsAsync(plain);
                check(news.GetProperty("values").GetRawText() == """{"refreshRate":40}""" && !news.TryGetProperty("chosen", out _),
                    $"B's frame rate reaches C: {news.GetRawText()}");

                await SendControlAsync(second, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                await Ask(second, "\"refreshRate\":24", SettingsRecord("\"refreshRate\":24", ""","sharedScreen":true""" + OneTap));
                _ = await NextSettingsAsync(plain);
                await Ask(plain, "\"refreshRate\":36", SettingsRecord("\"refreshRate\":36", ""","sharedScreen":true""" + OneTap));
                news = await NextSettingsAsync(second);
                check(news.GetProperty("values").GetRawText() == """{"refreshRate":36}""", "frame rate reaches a fallback to C");
                await End(b);
                check(host.Rate == 36, "the departing viewer leaves the shared host cap in place");
                await End(c);
                check(host.Rate == 24, "the last viewer restores the host's original cap");
                check(host.FrameCapWriteThread == await GameMainThread.InvokeAsync(() =>
                    Task.FromResult(Environment.CurrentManagedThreadId)), "the frame cap is restored on the game thread");
                check(mod.Ended == 1 && !mod.InSession, "the last viewer ends the shared mod session");
                a = await Join(joinB);
                using var again = a.Socket;
                await Told(again, SettingsRecord(
                    "\"refresh_rate\":24,\"stream_freeze_spines\":true,\"still_particles\":false,\"confirm_tap\":true,\"larger_text\":false",
                    own + Tapping), "a new session starts with the restored cap, touch defaults and no inUse");

                // Change the setting immediately before the new feed subscribes. Its first record must read the
                // new value even though the notification could only reach the already connected viewer.
                host.BeforeObserveSettings = () => OnGameThread(() =>
                {
                    host.Rate = 40;
                    control.NotifySettingsChanged();
                }).GetAwaiter().GetResult();
                var old = await Join(SessionJoinText);
                using var oldSocket = old.Socket;
                await Told(oldSocket, SettingsRecord("\"refreshRate\":40,\"streamFreezeSpines\":true"),
                    "the viewer without a minor reads its first settings after subscribing");
                await Told(again, SettingsRecord("\"refresh_rate\":40"), "the existing viewer hears the change during join");
                await Ask(again, "\"confirm_tap\":false", SettingsRecord("\"confirm_tap\":false", OneTap));
                check(mod.InSession && mod.Suppressors == 0 && mod.Get("confirm_tap") == "false",
                    "a minorless viewer joining second leaves the session's touch options on");
                await End(a);
                check(!mod.InSession && mod.Suppressors == 1, "only the minorless viewer remains, so touch is off");
                a = await Join(joinB);
                using var returned = a.Socket;
                await Told(returned, SettingsRecord(
                    "\"refresh_rate\":40,\"stream_freeze_spines\":true,\"still_particles\":false,\"confirm_tap\":true,\"larger_text\":false",
                    own + ""","inUse":true""" + Tapping), "joining after a minorless viewer begins with touch defaults and inUse");
                check(mod.InSession && mod.Suppressors == 0, "the returning session viewer lifts suppression");
                await End(old);
                check(mod.InSession && mod.Suppressors == 0, "the leaving minorless viewer leaves the session on");
                await End(a);

                // The old browser's watch also counts even though it never opens the session control socket.
                using var oldRoot = new TempStaticRoot();
                using var oldAccess = new TestHostBrowserAccess();
                await using var oldServer = new CouchCoopBrowserServer(new StaticSpaFileProvider(oldRoot.Path),
                    new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                    headlessManagerFactory: () => null, hostBrowserAccess: oldAccess);
                await oldServer.StartAsync();
                var legacy = await ConnectLegacyAsync(oldServer, token, watch: true);
                using var legacySocket = legacy.Socket;
                await SendWatchAsync(legacySocket, true);
                await SendControlAsync(legacySocket, """{"type":"ping","t0":1}""");
                _ = await ReadNextWsMessageOfTypeAsync(legacySocket, "pong");
                a = await Join(joinB);
                using var withLegacy = a.Socket;
                await Told(withLegacy, SettingsRecord(
                    "\"refresh_rate\":40,\"stream_freeze_spines\":true,\"still_particles\":false,\"confirm_tap\":true,\"larger_text\":false",
                    own + ""","inUse":true""" + Tapping), "the browser's prior watch counts for inUse");
                check(mod.InSession && mod.Suppressors == 0, "a session beside a browser keeps touch on");
                await End(a);
                check(mod.Suppressors == 1, "a browser alone suppresses touch again");
                legacySocket.Abort();
                await legacy.Done.WaitAsync(token);
                await FlushGameThreadAsync(token);
                check(mod.Suppressors == 0, "the browser's departure restores the host's touch options");

                foreach (var pcRate in new[] { 120, 30 })
                foreach (var laterDeviceEdit in new[] { false, true })
                {
                    await OnGameThread(() => host.Rate = host.ConfiguredRate = 60);
                    a = await Join(joinB);
                    _ = await NextSettingsAsync(a.Socket);
                    await Ask(a.Socket, "\"refresh_rate\":30", SettingsRecord("\"refresh_rate\":30"));
                    await OnGameThread(() => host.Rate = host.ConfiguredRate = pcRate);
                    if (laterDeviceEdit)
                        await Ask(a.Socket, "\"refresh_rate\":36", SettingsRecord("\"refresh_rate\":36"));
                    await End(a);
                    check(host.Rate == pcRate, "the player's changed cap survives the last viewer leaving");
                }

                foreach (var laterSet in new[] { false, true })
                {
                    var cap = host.HostFrameCap;
                    await OnGameThread(() =>
                    {
                        host.Rate = host.ConfiguredRate = 48;
                        cap.ChangeViewers(1);
                        cap.Set(30);
                        Task.Run(() => { cap.ChangeViewers(-1); cap.ChangeViewers(1); }).GetAwaiter().GetResult();
                        if (laterSet) cap.Set(36);
                    });
                    await FlushGameThreadAsync(token);
                    check(host.Rate == (laterSet ? 36 : 48), "a replacement watch restores the PC cap unless it sets its own");
                    cap.ChangeViewers(-1);
                    await FlushGameThreadAsync(token);
                    check(host.Rate == 48, "the replacement's departure restores the original cap");
                }

                async Task Focus(bool focused, int rate)
                {
                    var restore = false;
                    await OnGameThread(() =>
                    {
                        var before = host.Rate;
                        host.Rate = rate;
                        restore = host.HostFrameCap.FocusChanged(focused, before, rate);
                    });
                    if (restore) await OnGameThread(host.HostFrameCap.Restore);
                }

                foreach (var deviceRate in new[] { 24, 30, 40 })
                {
                    await OnGameThread(() => host.Rate = host.ConfiguredRate = 60);
                    a = await Join(joinB);
                    _ = await NextSettingsAsync(a.Socket);
                    await Ask(a.Socket, $"\"refresh_rate\":{deviceRate}", SettingsRecord($"\"refresh_rate\":{deviceRate}"));
                    await Focus(false, 30);
                    await End(a);
                    await Focus(true, deviceRate);
                    check(host.Rate == 60, "the last viewer's cap cannot return when the PC regains focus");
                }

                await OnGameThread(() => host.Rate = host.ConfiguredRate = 60);
                await Focus(false, 30);
                a = await Join(joinB);
                _ = await NextSettingsAsync(a.Socket);
                await Ask(a.Socket, "\"refresh_rate\":60", SettingsRecord("\"refresh_rate\":60"));
                await Focus(true, 60);
                await End(a);
                check(host.Rate == 60, "a device joining the backgrounded PC never captures the background cap as original");

                a = await Join(joinB);
                _ = await NextSettingsAsync(a.Socket);
                await Ask(a.Socket, "\"refresh_rate\":40", SettingsRecord("\"refresh_rate\":40"));
                await Focus(false, 40);
                await End(a);
                check(host.Rate == 60, "losing focus without a background cap does not delay restoration");
                await Focus(true, 60);
            });
        }
        finally
        {
            SessionTouch.Process = prior;
        }
    }

    // What the host's own view and a view without controls are told, through the real connection.
    private static async Task TouchModRecordRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        const string leave = """{"type":"leave","viewGeneration":1}""";
        const string defaults = "\"refresh_rate\":24,\"stream_freeze_spines\":false,\"still_particles\":false,\"confirm_tap\":true,\"larger_text\":false";
        const string plain = "\"refreshRate\":24,\"streamFreezeSpines\":false";
        const string own = ""","unavailable":[""" + SoundKeys + ""","larger_text"],"sharedScreen":true""";
        var joinC = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"C\",\"minor\":1");
        var joinB = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"B\",\"minor\":1");
        var plainB = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"B\"");
        var prior = SessionTouch.Process;
        var host = new SessionHost();
        async Task Decided(FakeTouchMod? mod)
        {
            var control = SessionTouch.Process = new TouchModControl(seat: false, _ => { });
            await GameMainThread.InvokeAsync(() =>
            {
                if (mod is null) control.DecideNothing("test");
                else control.Decide(InstalledTouchMod.Loaded, () => mod, () => null);
                return Task.FromResult(true);
            });
        }
        static FakeTouchMod Mod() => new() { Settings = TouchEntries, Unavailable = "\"larger_text\"" };

        try
        {
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                var attempt = "";
                async Task<(ClientWebSocket Socket, Task Done)> View(string join)
                {
                    host.Rate = 24;
                    host.Freeze = false;
                    host.Applied.Clear();
                    var link = await ConnectSessionAsync(server, token);
                    await SendControlAsync(link.Socket, join);
                    using (var told = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(link.Socket, "attempt")))
                        attempt = told.RootElement.GetProperty("attemptId").GetString()!;
                    _ = await ReadNextWsMessageOfTypeAsync(link.Socket, "stream");
                    return link;
                }
                async Task End((ClientWebSocket Socket, Task Done) link)
                {
                    using var socket = link.Socket;
                    await SendControlAsync(socket, leave);
                    await link.Done.WaitAsync(token);
                }
                async Task Told(ClientWebSocket socket, string expected, string label)
                {
                    var record = await NextSettingsAsync(socket);
                    check(SameJson(record, expected), $"{label}: {record.GetRawText()}");
                }
                async Task Asked(ClientWebSocket socket, string values, string expected, string label)
                {
                    await SendControlAsync(socket, SettingsRequest(values));
                    await Told(socket, expected, label);
                }
                // In one item of the game thread, as one moment of the game.
                Task OnGame(Action change) => GameMainThread.InvokeAsync(() =>
                {
                    change();
                    return Task.FromResult(true);
                });
                // Time for a record that should not be sent; the next one asked for then shows there was none.
                async Task Settle()
                {
                    await FlushGameThreadAsync(token);
                    await Task.Delay(100, token);
                    await FlushGameThreadAsync(token);
                }
                async Task Refused(string join, string values, FakeTouchMod? mod, string label)
                {
                    var link = await View(join);
                    using var socket = link.Socket;
                    _ = await NextSettingsAsync(socket);
                    await SendControlAsync(socket, SettingsRequest(values));
                    var reply = await NextControlAsync(socket, token);
                    check(reply.GetProperty("type").GetString() == "denied" && host.Applied.IsEmpty
                        && mod?.Get("confirm_tap") != "false", $"{label} is refused and nothing applied: {reply.GetRawText()}");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
                    await link.Done.WaitAsync(token);
                }

                var mod = Mod();
                await Decided(mod);
                var view = await View(joinB);
                var socket = view.Socket;
                await Told(socket, SettingsRecord(defaults, own + Tapping), "the first record of the host's own view");
                await Asked(socket, "\"confirm_tap\":false,\"refresh_rate\":12",
                    SettingsRecord("\"refresh_rate\":12,\"confirm_tap\":false", OneTap),
                    "an answer has the values that hold and the gestures it changed");
                await Settle();
                await Asked(socket, "\"stream_freeze_spines\":true", SettingsRecord("\"stream_freeze_spines\":true"),
                    "and the request's own change is not told twice");
                await OnGame(() =>
                {
                    mod.SetSession("confirm_tap", "true");
                    mod.SetSession("larger_text", "true");
                });
                await Told(socket, SettingsRecord("\"confirm_tap\":true,\"larger_text\":true", Tapping),
                    "two changes in one moment are one record");
                await OnGame(() =>
                {
                    mod.Lift = 0;
                    mod.RaiseChanged("handGestures");
                });
                await Told(socket, SettingsRecord("", ""","gestures":{"peekLift":0,"oneTapActs":false}"""),
                    "gestures alone");
                await OnGame(() => mod.RaiseChanged("confirm_tap"));
                await Settle();
                await Asked(socket, "\"larger_text\":true", SettingsRecord("\"larger_text\":true"),
                    "nothing is told that the client already has");

                access.Set(false);
                var next = await NextControlAsync(socket, token);
                check(next.GetProperty("type").GetString() == "access" && !next.GetProperty("allowed").GetBoolean(),
                    "access taken");
                await OnGame(() => mod.SetSession("larger_text", "false"));
                await Settle();
                access.Set(true);
                next = await NextControlAsync(socket, token);
                check(next.GetProperty("type").GetString() == "access" && next.GetProperty("allowed").GetBoolean(),
                    $"nothing is told while access is refused: {next.GetRawText()}");
                next = await NextControlAsync(socket, token);
                check(SameJson(next, SettingsRecord(
                    "\"refresh_rate\":12,\"stream_freeze_spines\":true,\"still_particles\":false,\"confirm_tap\":true,\"larger_text\":false",
                    own + ""","gestures":{"peekLift":0,"oneTapActs":false}""")), $"then everything: {next.GetRawText()}");

                await SendControlAsync(socket, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                // An answer in C's names shows that the fallback has been read.
                await Asked(socket, "\"refreshRate\":20", SettingsRecord("\"refreshRate\":20", ""","sharedScreen":true"""
                    + ""","gestures":{"peekLift":0,"oneTapActs":false}"""), "the first answer after a fallback to C");
                await OnGame(() =>
                {
                    mod.Lift = 120;
                    mod.SetSession("larger_text", "true");
                });
                await Settle();
                await Asked(socket, "\"refreshRate\":30", SettingsRecord("\"refreshRate\":30",
                    ""","sharedScreen":true""" + Tapping), "after a fallback to C, only an answer, in C's names");
                await End(view);

                // A record of the profile that is still on its way when the view falls back is not sent: the client
                // reads C's names by then. Told by the host, and as an answer.
                foreach (var asked in new[] { false, true })
                {
                    mod = Mod();
                    await Decided(mod);
                    view = await View(joinB);
                    socket = view.Socket;
                    _ = await NextSettingsAsync(socket);
                    TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    host.SettingsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    host.Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    host.SettingsGate = gate;
                    if (asked) await SendControlAsync(socket, SettingsRequest("\"confirm_tap\":false"));
                    else await OnGame(() => mod.SetSession("confirm_tap", "false"));
                    await host.SettingsWritten.Task.WaitAsync(token);
                    await SendControlAsync(socket, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                    // The receipt comes after it, so once that is seen the fallback has been read.
                    await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1,
                        attemptId = attempt }));
                    await host.Seen.Task.WaitAsync(token);
                    gate.SetResult();
                    await SendControlAsync(socket, SettingsRequest("\"refreshRate\":20"));
                    var first = await NextSettingsAsync(socket);
                    check(first.GetProperty("values").TryGetProperty("refreshRate", out _)
                        && !first.GetProperty("values").TryGetProperty("confirm_tap", out _),
                        $"a record written before the fallback is not sent, asked {asked}: {first.GetRawText()}");
                    await End(view);
                }

                // A record still on its way when access is lost is not sent with access back: the full record says
                // what holds by then. Told by the host, and as an answer.
                foreach (var asked in new[] { false, true })
                {
                    mod = Mod();
                    await Decided(mod);
                    view = await View(joinB);
                    socket = view.Socket;
                    _ = await NextSettingsAsync(socket);
                    TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    host.SettingsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    host.SettingsGate = gate;
                    if (asked) await SendControlAsync(socket, SettingsRequest("\"refresh_rate\":12"));
                    else await OnGame(() => mod.SetSession("confirm_tap", "false"));
                    await host.SettingsWritten.Task.WaitAsync(token);
                    foreach (var allowed in new[] { false, true })
                    {
                        if (allowed) host.Rate = 45;
                        access.Set(allowed);
                        var turn = await NextControlAsync(socket, token);
                        check(turn.GetProperty("type").GetString() == "access"
                            && turn.GetProperty("allowed").GetBoolean() == allowed, $"access {allowed}: {turn.GetRawText()}");
                    }
                    gate.SetResult();
                    await Told(socket, SettingsRecord("\"refresh_rate\":45,\"stream_freeze_spines\":false,\"still_particles\":false,"
                        + (asked ? "\"confirm_tap\":true" : "\"confirm_tap\":false") + ",\"larger_text\":false",
                        own + (asked ? Tapping : OneTap)),
                        $"a record written before access was lost is not sent, asked {asked}");
                    await End(view);

                    // The same where the loss was never heard of: the dropped record is made up for all the same.
                    mod = Mod();
                    await Decided(mod);
                    view = await View(joinB);
                    socket = view.Socket;
                    _ = await NextSettingsAsync(socket);
                    gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    host.SettingsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    host.SettingsGate = gate;
                    if (asked) await SendControlAsync(socket, SettingsRequest("\"confirm_tap\":false"));
                    else await OnGame(() => mod.SetSession("confirm_tap", "false"));
                    await host.SettingsWritten.Task.WaitAsync(token);
                    access.Regrant();
                    gate.SetResult();
                    await Told(socket, SettingsRecord(
                        "\"refresh_rate\":24,\"stream_freeze_spines\":false,\"still_particles\":false,\"confirm_tap\":false,\"larger_text\":false",
                        own + OneTap), $"a record of a grant that moved unheard is replaced, asked {asked}");
                    await End(view);
                }

                // A cap the profile cannot express.
                mod = Mod();
                await Decided(mod);
                host.Applied.Clear();
                var uncapped = await ConnectSessionAsync(server, token);
                (host.Rate, host.Freeze) = (0, false);
                await SendControlAsync(uncapped.Socket, joinB);
                await Told(uncapped.Socket, SettingsRecord(
                    "\"stream_freeze_spines\":false,\"still_particles\":false,\"confirm_tap\":true,\"larger_text\":false", own + Tapping),
                    "an uncapped refresh rate is left out");
                await Asked(uncapped.Socket, "\"refresh_rate\":30", SettingsRecord("\"refresh_rate\":30"),
                    "and can be changed");
                await End(uncapped);
                await FlushGameThreadAsync(token);
                check(host.Rate == 0, "the last viewer restores an unlimited host cap");

                view = await View(joinC);
                await Told(view.Socket, SettingsRecord(plain, ""","sharedScreen":true""" + Tapping),
                    "the first record of a view that starts in C");
                await OnGame(() => mod.SetSession("larger_text", "true"));
                await Settle();
                await Asked(view.Socket, "\"refreshRate\":30", SettingsRecord("\"refreshRate\":30",
                    ""","sharedScreen":true""" + Tapping), "which is then told in answers only");
                await End(view);
                await Refused(joinC, "\"confirm_tap\":false", mod, "a mod setting in C");

                await Refused(joinB, "\"refresh_rate\":40,\"nope\":true", mod, "an unknown key beside a good one");
                await Refused(joinB, "\"every_click_is_touch\":true", mod, "a setting that is not offered");
                await Refused(joinB, "\"confirm_tap\":false,\"larger_text\":1", mod, "a wrong type beside a good one");
                await Refused(plainB, "\"confirm_tap\":false", mod, "a mod setting without a minor");

                // Without a minor, every record is today's.
                view = await View(plainB);
                await Told(view.Socket, SettingsRecord("\"refresh_rate\":24,\"stream_freeze_spines\":false"),
                    "the first record without a minor");
                await Asked(view.Socket, "\"refresh_rate\":12", SettingsRecord("\"refresh_rate\":12"),
                    "a session client without a minor");
                await End(view);
                view = await View(SessionJoinText);
                await Told(view.Socket, SettingsRecord(plain), "and in C");
                await Asked(view.Socket, "\"refreshRate\":12", SettingsRecord("\"refreshRate\":12"),
                    "and one in C");
                await End(view);

                await Decided(null);
                view = await View(joinB);
                await Told(view.Socket, SettingsRecord("\"refresh_rate\":24,\"stream_freeze_spines\":false,\"still_particles\":false",
                    ""","unavailable":[""" + SoundKeys + """],"sharedScreen":true"""), "without the mod");
                await Asked(view.Socket, "\"refresh_rate\":12", SettingsRecord("\"refresh_rate\":12"), "its answer");
                await End(view);
                view = await View(joinC);
                await Told(view.Socket, SettingsRecord(plain, ""","sharedScreen":true"""), "without the mod in C, first");
                await Asked(view.Socket, "\"refreshRate\":30", SettingsRecord("\"refreshRate\":30",
                    ""","sharedScreen":true"""), "without the mod in C");
                await End(view);
            });
        }
        finally { SessionTouch.Process = prior; }
    }

    // What the player chooses with the mod's button in the game, as the view's records name it.
    private static async Task TouchModChoiceRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        const string leave = """{"type":"leave","viewGeneration":1}""";
        const string fallback = """{"type":"fallback","viewGeneration":1,"layer":"C"}""";
        const string own = ""","unavailable":[""" + SoundKeys + ""","larger_text"],"sharedScreen":true""";
        const string pressed = ""","chosen":["confirm_tap"]""";
        var joinB = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"B\",\"minor\":1");
        var joinC = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"C\",\"minor\":1");
        static string Everything(bool tap) => "\"refresh_rate\":24,\"stream_freeze_spines\":false,\"still_particles\":false,\"confirm_tap\":"
            + (tap ? "true" : "false") + ",\"larger_text\":false";
        static TaskCompletionSource Source() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task OnGame(Action change) => GameMainThread.InvokeAsync(() =>
        {
            change();
            return Task.FromResult(true);
        });
        var prior = SessionTouch.Process;
        var host = new SessionHost();
        try
        {
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                var mod = new FakeTouchMod();
                var attempt = "";
                async Task<(ClientWebSocket Socket, Task Done)> View(string join, TaskCompletionSource? held = null)
                {
                    mod = new() { Settings = TouchEntries, Unavailable = "\"larger_text\"" };
                    var control = SessionTouch.Process = new TouchModControl(seat: false, _ => { });
                    await OnGame(() => control.Decide(InstalledTouchMod.Loaded, () => mod, () => null));
                    (host.Rate, host.Freeze) = (24, false);
                    (host.SettingsWritten, host.Seen, host.SettingsGate) = (Source(), Source(), held);
                    var link = await ConnectSessionAsync(server, token);
                    await SendControlAsync(link.Socket, join);
                    using (var told = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(link.Socket, "attempt")))
                        attempt = told.RootElement.GetProperty("attemptId").GetString()!;
                    _ = await ReadNextWsMessageOfTypeAsync(link.Socket, "stream");
                    return link;
                }
                async Task End((ClientWebSocket Socket, Task Done) link)
                {
                    using var socket = link.Socket;
                    await SendControlAsync(socket, leave);
                    await link.Done.WaitAsync(token);
                }
                async Task Told(ClientWebSocket socket, string expected, string label)
                {
                    var record = await NextSettingsAsync(socket);
                    check(SameJson(record, expected), $"{label}: {record.GetRawText()}");
                }
                async Task Asked(ClientWebSocket socket, string values, string expected, string label)
                {
                    await SendControlAsync(socket, SettingsRequest(values));
                    await Told(socket, expected, label);
                }
                // Holds the next record between its composing and its sending.
                async Task<TaskCompletionSource> Held(Func<Task> cause)
                {
                    var gate = Source();
                    host.SettingsWritten = Source();
                    host.SettingsGate = gate;
                    await cause();
                    await host.SettingsWritten.Task.WaitAsync(token);
                    return gate;
                }
                async Task Turned(ClientWebSocket socket, bool allowed)
                {
                    access.Set(allowed);
                    var turn = await NextControlAsync(socket, token);
                    check(turn.GetProperty("type").GetString() == "access"
                        && turn.GetProperty("allowed").GetBoolean() == allowed, $"access {allowed}: {turn.GetRawText()}");
                }
                // An answer that names nothing shows that no record with a choice came before it.
                Task NothingElse(ClientWebSocket socket, string label)
                    => Asked(socket, "\"refresh_rate\":30", SettingsRecord("\"refresh_rate\":30"), label);

                var view = await View(joinB);
                var socket = view.Socket;
                _ = await NextSettingsAsync(socket);
                await OnGame(() => mod.Press("confirm_tap", false));
                await Told(socket, SettingsRecord("\"confirm_tap\":false", pressed + OneTap),
                    "a choice and its change are one record");
                await NothingElse(socket, "which names it once");
                await OnGame(() => mod.SetSession("confirm_tap", "true"));
                await Told(socket, SettingsRecord("\"confirm_tap\":true", Tapping), "a change that was not chosen");
                await OnGame(() =>
                {
                    mod.Press("confirm_tap", false);
                    mod.Press("larger_text", true);
                    mod.Press("confirm_tap", true);
                });
                await Told(socket, SettingsRecord("\"confirm_tap\":true,\"larger_text\":true",
                    ""","chosen":["larger_text","confirm_tap"]"""), "every key once, also one that is back where it was");

                // The record of a press is on its way.
                var gate = await Held(() => OnGame(() => mod.Press("confirm_tap", false)));
                await SendControlAsync(socket, SettingsRequest("\"confirm_tap\":true"));
                gate.SetResult();
                await Told(socket, SettingsRecord("\"confirm_tap\":false", pressed + OneTap), "the press before the change");
                await Told(socket, SettingsRecord("\"confirm_tap\":true", Tapping), "a panel change is not a choice");
                await NothingElse(socket, "and nothing follows");
                gate = await Held(() => OnGame(() => mod.Press("confirm_tap", false)));
                await OnGame(() => mod.Press("confirm_tap", true));
                gate.SetResult();
                await Told(socket, SettingsRecord("\"confirm_tap\":false", pressed + OneTap), "the first of two choices");
                await Told(socket, SettingsRecord("\"confirm_tap\":true", pressed + Tapping),
                    "a choice made after a record was composed goes in the next");
                await End(view);

                // A choice that no record has named yet, and the view's own change of the same key: the request
                // waits behind a record on its way, so its answer is the next to be composed.
                view = await View(joinB);
                socket = view.Socket;
                _ = await NextSettingsAsync(socket);
                gate = await Held(() => OnGame(() => mod.SetSession("larger_text", "true")));
                host.Queued = Source();
                host.Resume = Source();
                host.Resume.SetResult();
                await SendControlAsync(socket, SettingsRequest("\"confirm_tap\":true"));
                await host.Queued.Task.WaitAsync(token);
                host.Resume = null;
                await Task.Delay(100, token);
                await OnGame(() => mod.Press("confirm_tap", false));
                gate.SetResult();
                await Told(socket, SettingsRecord("\"larger_text\":true"), "the record on its way");
                await Told(socket, SettingsRecord("\"confirm_tap\":true"), "the view's change clears the choice before it");
                await NothingElse(socket, "which is never named");
                await End(view);

                // The same with a change that the mod refuses: the choice still holds, so it is named.
                view = await View(joinB);
                socket = view.Socket;
                _ = await NextSettingsAsync(socket);
                gate = await Held(() => OnGame(() => mod.SetSession("larger_text", "true")));
                host.Queued = Source();
                host.Resume = Source();
                host.Resume.SetResult();
                await SendControlAsync(socket, SettingsRequest("\"confirm_tap\":true,\"refresh_rate\":30"));
                await host.Queued.Task.WaitAsync(token);
                host.Resume = null;
                await Task.Delay(100, token);
                await OnGame(() =>
                {
                    mod.Press("confirm_tap", false);
                    mod.Refusing = true;
                });
                gate.SetResult();
                await Told(socket, SettingsRecord("\"larger_text\":true"), "the record on its way, again");
                // The rate shows that this is the answer, and not news that came before it.
                await Told(socket, SettingsRecord("\"confirm_tap\":false,\"refresh_rate\":30", OneTap),
                    "a refused change is answered");
                await Told(socket, SettingsRecord("\"confirm_tap\":false", pressed),
                    "and the choice before it is named after that");
                await End(view);

                // Chosen in the same moment the mod's session begins, before the connection goes on.
                mod = new() { Settings = TouchEntries, Unavailable = "\"larger_text\"" };
                var early = new TouchModControl(seat: false, _ => { });
                await OnGame(() => early.Decide(InstalledTouchMod.Loaded, () => mod, () => null));
                SessionSettingsFeed? feed = null;
                using (var session = early.ModSession(it => feed = new(it, true, () => new("settings"))))
                {
                    await OnGame(() => mod.Press("confirm_tap", false));
                    Dictionary<string, object> first = [];
                    await OnGame(() => first = feed!.Full(1));
                    check(first.TryGetValue("chosen", out var named) && named is string[] and ["confirm_tap"],
                        "a choice made as the session begins is in the first record");
                }

                // Ended by whoever listens, before the mod's session begins: it never does.
                var ended = new TouchModControl(seat: true, _ => { });
                mod = new() { Settings = TouchEntries };
                await OnGame(() => ended.Decide(InstalledTouchMod.Loaded, () => mod, () => null));
                await OnGame(() => ended.ModSession(it => it.Dispose()));
                await OnGame(() => check(!mod.InSession && mod.Begun.IsEmpty,
                    "a view that ended before its session began has none"));

                // Dropped before it leaves: the next record names it.
                view = await View(joinB);
                socket = view.Socket;
                _ = await NextSettingsAsync(socket);
                gate = await Held(() => OnGame(() => mod.Press("confirm_tap", false)));
                access.Regrant();
                gate.SetResult();
                await Told(socket, SettingsRecord(Everything(tap: false), own + pressed + OneTap),
                    "a dropped record does not use its choice up");
                await NothingElse(socket, "and the one sent does");

                // Chosen without access: with everything, once access is back.
                await Turned(socket, false);
                await OnGame(() => mod.Press("confirm_tap", true));
                await Turned(socket, true);
                await Told(socket, SettingsRecord(Everything(tap: true).Replace("24", "30"), own + pressed + Tapping),
                    "a choice made without access");

                // Still without access when the view ends.
                await Turned(socket, false);
                await OnGame(() => mod.Press("confirm_tap", false));
                await End(view);
                access.Set(true);
                view = await View(joinB);
                await Told(view.Socket, SettingsRecord(Everything(tap: true), own + Tapping), "a choice ends with its view");
                await End(view);

                // Chosen while the first record is on its way.
                gate = Source();
                view = await View(joinB, gate);
                socket = view.Socket;
                await host.SettingsWritten.Task.WaitAsync(token);
                await OnGame(() => mod.Press("confirm_tap", false));
                gate.SetResult();
                await Told(socket, SettingsRecord(Everything(tap: true), own + Tapping), "the first record");
                await Told(socket, SettingsRecord("\"confirm_tap\":false", pressed + OneTap), "then the choice");
                await End(view);

                // A fall back to C with a choice noted: C is told of none.
                view = await View(joinB);
                socket = view.Socket;
                _ = await NextSettingsAsync(socket);
                gate = await Held(() => OnGame(() => mod.Press("confirm_tap", false)));
                await SendControlAsync(socket, fallback);
                // The receipt comes after it, so once that is seen the fallback has been read.
                await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1,
                    attemptId = attempt }));
                await host.Seen.Task.WaitAsync(token);
                gate.SetResult();
                await Asked(socket, "\"refreshRate\":20", SettingsRecord("\"refreshRate\":20",
                    ""","sharedScreen":true""" + OneTap), "C's answer names no choice");
                await End(view);
                view = await View(joinC);
                socket = view.Socket;
                _ = await NextSettingsAsync(socket);
                await OnGame(() => mod.Press("confirm_tap", false));
                await Asked(socket, "\"refreshRate\":20", SettingsRecord("\"refreshRate\":20",
                    ""","sharedScreen":true""" + OneTap), "nor does a view that starts in C");
                await End(view);
            });

            // What the host relays of a seat's record that names a choice.
            var full = JsonDocument.Parse(SettingsRecord("\"refresh_rate\":24,\"confirm_tap\":false",
                ""","unavailable":[""" + SoundKeys + """],"sharedScreen":false""" + pressed)).RootElement;
            string Relayed(bool profile) => JsonSerializer.Serialize(new SeatSettingsRelay().Told(full, profile));
            check(Relayed(profile: true).Contains("\"chosen\":[\"confirm_tap\"]")
                && !Relayed(profile: false).Contains("chosen"), $"a record turned into C's names no choice: {Relayed(false)}");
        }
        finally { SessionTouch.Process = prior; }
    }

    // The same through the host's relay, for seats that have all, some or none of the settings the host declares.
    private static async Task TouchModSeatRecordRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        const string leave = """{"type":"leave","viewGeneration":1}""";
        const string held = "\"refresh_rate\":60,\"stream_freeze_spines\":false,\"still_particles\":true";
        const string seated = ""","sharedScreen":false""";
        var prior = SessionTouch.Process;
        static FakeTouchMod Mod(string settings = TouchEntries) => new() { Settings = settings };
        Task OnGame(Action change) => GameMainThread.InvokeAsync(() =>
        {
            change();
            return Task.FromResult(true);
        });
        async Task<TouchModControl> Decided(FakeTouchMod? mod, bool seat)
        {
            var control = new TouchModControl(seat, _ => { });
            await OnGame(() =>
            {
                if (mod is null) control.DecideNothing("test");
                else control.Decide(InstalledTouchMod.Loaded, () => mod, () => null);
            });
            return control;
        }
        async Task Seats(FakeTouchMod? first, FakeTouchMod? second,
            Func<(ClientWebSocket Socket, JsonElement? First), (ClientWebSocket Socket, JsonElement? First),
                (SessionHost First, SessionHost Second), Task> body)
        {
            var controlA = await Decided(first, seat: true);
            var controlB = await Decided(second, seat: true);
            (SessionHost A, SessionHost B) hosts = default;
            await SessionSeatsAsync(token, profile: true, minor1: true, prepare: (a, b) =>
            {
                (a.Touch, b.Touch) = (controlA, controlB);
                hosts = (a, b);
            }, instead: async (a, b) =>
            {
                await body(a, b, hosts);
                await SendControlAsync(a.Socket, leave);
                await SendControlAsync(b.Socket, leave);
                await Task.WhenAll(hosts.A!.Released.Task, hosts.B!.Released.Task).WaitAsync(token);
            });
        }
        async Task Asked(ClientWebSocket socket, string values, string expected, string label)
        {
            await SendControlAsync(socket, SettingsRequest(values));
            var record = await NextSettingsAsync(socket);
            check(SameJson(record, expected), $"{label}: {record.GetRawText()}");
        }

        try
        {
            await WithSessionServerAsync(new SessionHost(), async (_, _, _) =>
            {
                SessionTouch.Process = await Decided(Mod(), seat: false);
                const string defaults = held + ",\"confirm_tap\":true,\"larger_text\":false";

                var relay = new SeatSettingsRelay();
                string? Relayed(string values) => relay.Request(JsonDocument.Parse(SettingsRequest(values)).RootElement) is { } sent
                    ? Encoding.UTF8.GetString(sent) : null;
                const string both = "\"confirm_tap\":false,\"refresh_rate\":12";
                string[] Waited() => [.. relay.Waiting().Select(Encoding.UTF8.GetString)];
                void Tells(string values) => relay.Complete(
                    JsonDocument.Parse(SettingsRecord(values, ""","unavailable":[]""")).RootElement);
                const string rate = "\"refresh_rate\":12";
                check(Relayed(rate) == SettingsRequest(rate), "the seat's own settings need not wait");
                check(Relayed(both) is null && Relayed(rate) is null && Waited().Length == 0,
                    "a request with a mod setting waits until the seat tells what it lacks, and the next one behind it");
                Tells(defaults);
                check(Waited().SequenceEqual([SettingsRequest(both), SettingsRequest(rate)]) && Waited().Length == 0,
                    "then they go to a seat that has it, unchanged, in order and once");
                check(Relayed(both) == SettingsRequest(both), "and later ones pass");
                relay = new();
                check(Relayed("\"confirm_tap\":false") is null && Relayed(both) is null, "both wait");
                Tells(held);
                check(Waited() is [var rest]
                    && SameJson(JsonDocument.Parse(rest).RootElement, SettingsRequest(rate)), "a seat without it gets the rest");
                relay = new();
                _ = Relayed(both);
                relay.Forget();
                Tells(defaults);
                check(Waited().Length == 0, "what was asked before access ended is not asked later");

                var late = Mod();
                late.Reads.Reset();
                var (lateSeat, otherSeat) = (await Decided(late, seat: true), await Decided(Mod(), seat: true));
                await SessionSeatsAsync(token, profile: true, minor1: true, prepare: (a, b) =>
                {
                    a.Touch = lateSeat;
                    b.Touch = otherSeat;
                }, early: (SettingsRequest("\"confirm_tap\":false"), late.Reads.Set), instead: async (a, b) =>
                {
                    check(a.First!.Value.GetProperty("values").GetProperty("confirm_tap").GetBoolean()
                        && late.Get("confirm_tap") == "false", "a change sent before the seat's first record holds after it");
                    await SendControlAsync(a.Socket, leave);
                    await SendControlAsync(b.Socket, leave);
                });

                // Without a minor the seat judges the whole request.
                SessionHost? judge = null;
                await SessionSeatsAsync(token, profile: true, prepare: (a, _) => judge = a, instead: async (a, b) =>
                {
                    judge!.Applied.Clear();
                    await SendControlAsync(a.Socket, SettingsRequest(both));
                    var reply = await NextControlAsync(a.Socket, token);
                    check(reply.GetProperty("type").GetString() == "denied" && judge.Applied.IsEmpty,
                        $"a mod setting without a minor is refused by a seat too: {reply.GetRawText()}");
                    await SendControlAsync(b.Socket, leave);
                });

                var mine = Mod();
                var theirs = Mod();
                await Seats(mine, theirs, async (a, b, _) =>
                {
                    var expected = SettingsRecord(defaults, ""","unavailable":[""" + SoundKeys + """]""" + seated + Tapping);
                    var (firstA, firstB) = (a.First!.Value, b.First!.Value);
                    check(SameJson(firstA, expected) && SameJson(firstB, expected),
                        $"a seat's first record: {firstA.GetRawText()}");
                    // Each seat was sent a refresh rate as its fence.
                    await Asked(a.Socket, "\"larger_text\":true", SettingsRecord("\"larger_text\":true"), "one seat changes");
                    check(mine.Get("larger_text") == "true" && theirs.Get("larger_text") == "false", "and only its mod");
                    await OnGame(() => mine.SetSession("confirm_tap", "false"));
                    var news = await NextSettingsAsync(a.Socket);
                    check(SameJson(news, SettingsRecord("\"confirm_tap\":false", OneTap)),
                        $"a change by the mod reaches its seat's viewer: {news.GetRawText()}");
                    await Asked(b.Socket, "\"stream_freeze_spines\":true",
                        SettingsRecord("\"stream_freeze_spines\":true"), "the other seat's viewer heard neither");
                    await OnGame(() => mine.Press("larger_text", false));
                    var chosen = await NextSettingsAsync(a.Socket);
                    check(SameJson(chosen, SettingsRecord("\"larger_text\":false", ""","chosen":["larger_text"]""")),
                        $"a choice made in the game reaches its seat's viewer: {chosen.GetRawText()}");
                });

                // A seat declares a setting that the host does not.
                var fewer = TouchEntries[..TouchEntries.IndexOf(",{\"key\":\"larger_text\"", StringComparison.Ordinal)];
                SessionTouch.Process = await Decided(Mod(fewer), seat: false);
                var (knowing, other) = (await Decided(Mod(), seat: true), await Decided(Mod(), seat: true));
                await SessionSeatsAsync(token, profile: true, minor1: true, prepare: (a, b) =>
                {
                    (a.Touch, b.Touch) = (knowing, other);
                    judge = a;
                }, instead: async (a, b) =>
                {
                    judge!.Applied.Clear();
                    await SendControlAsync(a.Socket, SettingsRequest("\"larger_text\":true,\"refresh_rate\":12"));
                    var reply = await NextControlAsync(a.Socket, token);
                    check(reply.GetProperty("type").GetString() == "denied" && judge.Applied.IsEmpty,
                        $"a setting outside the host's profile is refused: {reply.GetRawText()}");
                    await SendControlAsync(b.Socket, leave);
                });
                SessionTouch.Process = await Decided(Mod(), seat: false);

                // One seat lacks a setting the host declares, the other has no copy at all.
                var partial = Mod(TouchEntries[..TouchEntries.IndexOf(",{\"key\":\"larger_text\"", StringComparison.Ordinal)]);
                await Seats(partial, null, async (a, b, hosts) =>
                {
                    check(SameJson(a.First!.Value, SettingsRecord(held + ",\"confirm_tap\":true",
                        ""","unavailable":[""" + SoundKeys + ""","larger_text"]""" + seated + Tapping)),
                        $"the host names what a seat lacks: {a.First.Value.GetRawText()}");
                    check(SameJson(b.First!.Value, SettingsRecord(held,
                        ""","unavailable":[""" + SoundKeys + ""","confirm_tap","larger_text"]""" + seated)),
                        $"every key, for a seat without the mod: {b.First.Value.GetRawText()}");
                    await Asked(a.Socket, "\"larger_text\":true,\"confirm_tap\":false",
                        SettingsRecord("\"confirm_tap\":false", OneTap), "a seat is asked only for what it has");
                    hosts.Second.Applied.Clear();
                    await Asked(b.Socket, "\"confirm_tap\":false,\"refresh_rate\":12",
                        SettingsRecord("\"refresh_rate\":12"), "the rest of a request still reaches the seat");
                    await SendControlAsync(b.Socket, SettingsRequest("\"confirm_tap\":false,\"larger_text\":true"));
                    await Asked(b.Socket, "\"refresh_rate\":20", SettingsRecord("\"refresh_rate\":20"),
                        "a request with nothing left is not relayed");
                    check(hosts.Second.Applied.Count == 2, "nor applied");
                });

                // The viewer falls back while its seat still writes for the profile. The host has read the fallback
                // by then; the seat has not.
                const string plain = "\"refreshRate\":60,\"streamFreezeSpines\":false";
                const string fallback = """{"type":"fallback","viewGeneration":1,"layer":"C"}""";

                // The first record, which the viewer is still told, in C's names.
                var falling = Mod();
                var fallingSeat = await Decided(falling, seat: true);
                TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await SessionSeatsAsync(token, profile: true, minor1: true, prepare: (a, _) =>
                {
                    a.Touch = fallingSeat;
                    a.SettingsGate = gate;
                }, joined: async (socket, attempt, host, seat) =>
                {
                    await seat.SettingsWritten.Task.WaitAsync(token);
                    await SendControlAsync(socket, fallback);
                    // The receipt comes after it, so once that is seen the host has read the fallback.
                    await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "firstFrame",
                        viewGeneration = 1, attemptId = attempt }));
                    await host.Seen.Task.WaitAsync(token);
                    gate.SetResult();
                    await SendControlAsync(socket, SettingsRequest("\"refreshRate\":30"));
                    var record = await NextSettingsAsync(socket);
                    check(SameJson(record, SettingsRecord(plain, seated + Tapping)),
                        $"the first record across a fallback is told in C's names: {record.GetRawText()}");
                    record = await NextSettingsAsync(socket);
                    check(SameJson(record, SettingsRecord("\"refreshRate\":30", seated + Tapping)),
                        $"then C's own answer: {record.GetRawText()}");
                    await SendControlAsync(socket, leave);
                    await seat.Released.Task.WaitAsync(token);
                });

                // A later record: an answer, a change, and a change of the gestures alone, which has no value.
                foreach (var held in new[] { "answer", "change", "gestures" })
                {
                    var mod = Mod();
                    var control = await Decided(mod, seat: true);
                    await SessionSeatsAsync(token, profile: true, minor1: true, prepare: (a, _) => a.Touch = control,
                        joined: async (socket, _, _, seat) =>
                        {
                            TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
                            // Holds the seat's next record; the result tells once that record has been written.
                            (TaskCompletionSource Gate, Task Written) Next()
                            {
                                var gate = Gate();
                                seat.SettingsWritten = Gate();
                                seat.SettingsGate = gate;
                                return (gate, seat.SettingsWritten.Task);
                            }
                            _ = await NextSettingsAsync(socket);
                            var record = Next();
                            if (held == "answer")
                                await SendControlAsync(socket, SettingsRequest("\"confirm_tap\":false"));
                            else await OnGame(() =>
                            {
                                if (held == "change") mod.SetSession("larger_text", "true");
                                else
                                {
                                    mod.Lift = 0;
                                    mod.RaiseChanged("handGestures");
                                }
                            });
                            await record.Written.WaitAsync(token);
                            var fallen = Gate();
                            seat.FallbackGate = fallen;
                            await SendControlAsync(socket, fallback);
                            await seat.FallbackArrived.Task.WaitAsync(token);
                            // Records leave a seat in order: once another is written, the held one has been sent.
                            var after = Next();
                            record.Gate.SetResult();
                            await OnGame(() => mod.SetSession(held == "change" ? "confirm_tap" : "larger_text",
                                held == "change" ? "false" : "true"));
                            await after.Written.WaitAsync(token);
                            fallen.SetResult();
                            after.Gate.SetResult();
                            // A request for nothing: C's answer has no value either, and still passes.
                            await SendControlAsync(socket, SettingsRequest(""));
                            var answer = await NextSettingsAsync(socket);
                            check(answer.GetProperty("values").GetRawText() == "{}"
                                && answer.TryGetProperty("sharedScreen", out _)
                                && !answer.TryGetProperty("unavailable", out _),
                                $"no later record of the profile follows a fallback, {held}: {answer.GetRawText()}");
                            await SendControlAsync(socket, leave);
                            await seat.Released.Task.WaitAsync(token);
                        });
                }

                var once = new SeatSettingsRelay();
                var full = JsonDocument.Parse(SettingsRecord(defaults, ""","unavailable":[""" + SoundKeys + """]""" + seated)).RootElement;
                check(once.Told(full, profile: true) is not null && once.Told(full, profile: false) is null,
                    "a full record across a fallback is dropped once the viewer has been told one");
                var changedRate = JsonDocument.Parse(SettingsRecord("\"refresh_rate\":40,\"confirm_tap\":false",
                    ""","chosen":["confirm_tap"]""" + OneTap)).RootElement;
                var crossed = JsonSerializer.SerializeToElement(once.Told(changedRate, profile: false));
                check(SameJson(crossed, SettingsRecord("\"refreshRate\":40", seated)),
                    $"a rate change crossing the fallback survives in C's names: {crossed.GetRawText()}");
                check(once.Told(changedRate, profile: false) is null, "a rate already heard by C is not news");
                var older = new SeatSettingsRelay();
                var initial = JsonDocument.Parse(SettingsRecord("\"refresh_rate\":30,\"stream_freeze_spines\":false")).RootElement;
                check(SameJson(JsonSerializer.SerializeToElement(older.Told(initial, profile: false, minor: false)),
                    SettingsRecord("\"refreshRate\":30,\"streamFreezeSpines\":false")), "a minorless first record crosses the fallback");
                var later = JsonDocument.Parse(SettingsRecord("\"refresh_rate\":40")).RootElement;
                check(SameJson(JsonSerializer.SerializeToElement(older.Told(later, profile: false, minor: false)),
                    SettingsRecord("\"refreshRate\":40")), "a minorless rate change crosses the fallback too");
            });
        }
        finally { SessionTouch.Process = prior; }
    }

    private static string InputRequest(uint sequence, string action)
        => $$"""{"type":"input","viewGeneration":1,"requestId":{{sequence}},"sequence":{{sequence}},"displayedRevision":5,"action":{{action}}}""";

    private static string Move(string marks = "") => $$"""{"kind":"move","x":2,"y":3{{marks}}}""";

    private static string Press(string marks = "") => $$"""{"kind":"button","x":2,"y":3,"button":"left","pressed":true{{marks}}}""";

    private static string Release(string marks = "") => $$"""{"kind":"button","x":2,"y":3,"button":"left","pressed":false{{marks}}}""";

    private const string Touched = ""","pointer":"touch" """;
    private const string Gestured = ""","pointer":"touchGesture" """;
    private const string Cancelled = ""","pointer":"touchGesture","cancelled":true""";

    private static void TouchModPointerMarkParserChecks(Action<bool, string> check)
    {
        BrowserInputRequestEnvelope? Read(string action, bool marks)
        {
            var record = SessionWire.Parse(Encoding.UTF8.GetBytes(InputRequest(1, action)));
            try { return SessionWire.Input(record, 0, false, marks: marks); }
            catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException) { return null; }
        }

        foreach (var (action, device, canceled) in new (string, int, bool)[]
        {
            (Move(Touched), -1, false), (Move(Gestured), -3, false),
            (Press(Touched), -1, false), (Press(Gestured), -3, false),
            (Release(Touched), -1, false), (Release(Gestured), -3, false), (Release(Cancelled), -3, true),
        })
        {
            var input = Read(action, marks: true);
            check(input?.PointerDevice == device && input.PointerCanceled == canceled, "an accepted mark: " + action);
            check(Read(action, marks: false) is null, "no mark before the view was told: " + action);
        }
        foreach (var action in new[] { Move(), Press(), Release() })
            check(Read(action, marks: true) is { PointerDevice: null, PointerCanceled: false }
                && Read(action, marks: false) is not null, "no mark stays no mark: " + action);
        foreach (var action in new[]
        {
            Move(""","pointer":"mouse" """), Move(""","pointer":1"""), Move(""","pointer":null"""),
            Move(""","pointer":true"""), Release(Gestured + ""","cancelled":false"""),
            Release(Gestured + ""","cancelled":1"""), Release(Gestured + ""","cancelled":null"""),
            Press(Cancelled), Move(Cancelled), Release(""","cancelled":true"""),
            Release(Touched + ""","cancelled":true"""), Move(Gestured + ""","later":1"""),
            """{"kind":"wheel","x":2,"y":3,"ticks":1,"pointer":"touch"}""",
            """{"kind":"wheel","x":2,"y":3,"ticks":1,"cancelled":true}""",
            """{"kind":"key","key":"KeyA","pressed":true,"pointer":"touch"}""",
            """{"kind":"key","key":"KeyA","pressed":false,"cancelled":true}""",
            """{"kind":"pad","input":"faceSouth","pressed":false,"pointer":"touchGesture"}""",
        })
            check(Read(action, marks: true) is null, "a refused mark: " + action);
    }

    // Pointer marks from a view to the request the game is given: the host's own view, a seat through the relay,
    // and the old web client's messages, which carry none.
    private static async Task TouchModPointerMarkRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var joinC = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"C\",\"minor\":1");
        var joinB = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"B\",\"minor\":1");
        var plainB = SessionJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"B\"");
        var prior = SessionTouch.Process;
        var host = new SessionHost();
        async Task<TouchModControl> Decided(FakeTouchMod? mod, bool seat)
        {
            var control = new TouchModControl(seat, _ => { });
            await GameMainThread.InvokeAsync(() =>
            {
                if (mod is null) control.DecideNothing("test");
                else control.Decide(InstalledTouchMod.Loaded, () => mod, () => null);
                return Task.FromResult(true);
            });
            return control;
        }
        static FakeTouchMod Mod() => new() { Settings = TouchEntries };
        static bool Marks(EmbeddableActionRequest request, int? device, bool canceled = false)
            => request.PointerDevice == device && request.PointerCanceled == canceled;
        static EmbeddableActionRequest Unmarked(EmbeddableActionRequest request)
            => request with { PointerDevice = null, PointerCanceled = false };

        try
        {
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                uint sequence = 0;
                async Task<(ClientWebSocket Socket, Task Done)> View(string join)
                {
                    sequence = 0;
                    var link = await ConnectSessionAsync(server, token);
                    await SendControlAsync(link.Socket, join);
                    _ = await ReadNextWsMessageOfTypeAsync(link.Socket, "stream");
                    _ = await NextSettingsAsync(link.Socket);
                    return link;
                }
                async Task End((ClientWebSocket Socket, Task Done) link)
                {
                    using var socket = link.Socket;
                    await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                    await link.Done.WaitAsync(token);
                }
                async Task<EmbeddableActionRequest> Sent(ClientWebSocket socket, string action)
                {
                    runtime.ResetActionProbe();
                    await SendControlAsync(socket, InputRequest(++sequence, action));
                    using var result = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "result"));
                    Expect(result.RootElement.GetProperty("outcome").GetString() == "ok", "the input ran: " + action);
                    return runtime.LastActionRequest! with { RequestId = "" };
                }
                async Task Refused((ClientWebSocket Socket, Task Done) link, string action, string label)
                {
                    using var socket = link.Socket;
                    runtime.ResetActionProbe();
                    await SendControlAsync(socket, InputRequest(++sequence, action));
                    var reply = await NextControlAsync(socket, token);
                    check(reply.GetProperty("type").GetString() == "denied" && runtime.LastActionRequest is null,
                        $"{label} refuses a mark: {reply.GetRawText()}");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
                    await link.Done.WaitAsync(token);
                }

                // What each action asks of the game without any mark, taken from a view that has no mod session.
                var view = await View(plainB);
                var move = await Sent(view.Socket, Move());
                var press = await Sent(view.Socket, Press());
                var release = await Sent(view.Socket, Release());
                check(Marks(move, null) && Marks(press, null) && Marks(release, null), "no minor, no marks");
                await Refused(view, Move(Touched), "a session client without a minor");
                await Refused(await View(SessionJoinText), Move(Touched), "and one in C");

                var mod = Mod();
                SessionTouch.Process = await Decided(mod, seat: false);
                view = await View(joinB);
                var socket = view.Socket;
                check(await Sent(socket, Move()) == move && await Sent(socket, Press()) == press
                    && await Sent(socket, Release()) == release, "without a mark the request is today's");
                foreach (var (action, unmarked, device) in new (string, EmbeddableActionRequest, int)[]
                {
                    (Move(Touched), move, -1), (Move(Gestured), move, -3), (Press(Touched), press, -1),
                    (Release(Touched), release, -1), (Release(Gestured), release, -3),
                    (Release(Cancelled), release, -3),
                })
                {
                    var request = await Sent(socket, action);
                    check(Marks(request, device) && Unmarked(request) == unmarked, "the game is given " + action);
                }
                mod.ReturnsCanceled = true;
                var canceled = await Sent(socket, Release(Cancelled));
                check(Marks(canceled, -3, canceled: true) && Unmarked(canceled) == release,
                    "a cancelled release, where the mod puts the target back");
                check(Marks(await Sent(socket, Release(Gestured)), -3), "and one that was not cancelled");

                // It counts as the game is when the input runs, not when it arrives.
                mod.ReturnsCanceled = false;
                runtime.ResetActionProbe();
                host.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await SendControlAsync(socket, InputRequest(++sequence, Release(Cancelled)));
                await host.Queued.Task.WaitAsync(token);
                mod.ReturnsCanceled = true;
                host.Resume.SetResult();
                _ = await ReadNextWsMessageOfTypeAsync(socket, "result");
                host.Resume = null;
                check(Marks(runtime.LastActionRequest!, -3, canceled: true), "asked when the release runs");

                await SendControlAsync(socket, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                check(Marks(await Sent(socket, Release(Cancelled)), -3, canceled: true), "after a fallback to C");
                await End(view);

                view = await View(joinC);
                check(Marks(await Sent(view.Socket, Move(Touched)), -1), "a view that starts in C");
                await Refused(view, """{"kind":"wheel","x":2,"y":3,"ticks":1,"pointer":"touch"}""", "a wheel");

                // Only a record that had gestures lets the view mark its input.
                mod = Mod();
                mod.Silent = true;
                SessionTouch.Process = await Decided(mod, seat: false);
                await Refused(await View(joinB), Move(Touched), "a view that was not told gestures yet");
                view = await View(joinB);
                check(Marks(await Sent(view.Socket, Move()), null), "its unmarked input runs");
                await GameMainThread.InvokeAsync(() =>
                {
                    mod.Silent = false;
                    mod.RaiseChanged("handGestures");
                    return Task.FromResult(true);
                });
                check((await NextSettingsAsync(view.Socket)).TryGetProperty("gestures", out _), "gestures follow");
                check(Marks(await Sent(view.Socket, Move(Touched)), -1), "and from then on marks are read");
                await End(view);

                // Gestures without a session: the marks are accepted and do nothing.
                mod = Mod();
                SessionTouch.Process = await Decided(mod, seat: false);
                mod.ReturnsCanceled = true;
                mod.Failure = new InvalidOperationException("no session today");
                view = await View(joinB);
                check(await Sent(view.Socket, Release(Cancelled)) == release, "no session, today's request");
                await End(view);

                SessionTouch.Process = await Decided(null, seat: false);
                await Refused(await View(joinB), Move(Touched), "a view without the mod");
                await Refused(await View(joinC), Move(Touched), "and in C");

                // The old web client's messages are deserialized: nothing in them is a mark. No renderer swap
                // here, which would have it reload for another renderer.
                SessionTouch.Process = await Decided(Mod(), seat: false);
                using var oldRoot = new TempStaticRoot();
                await using var bare = new CouchCoopBrowserServer(new StaticSpaFileProvider(oldRoot.Path),
                    new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), preferredPort: 0,
                    headlessManagerFactory: () => null, isHeadlessClient: false, hostBrowserAccess: access);
                await bare.StartAsync();
                var old = await ConnectLegacyAsync(bare, token, watch: true);
                using var legacy = old.Socket;
                async Task<EmbeddableActionRequest> Legacy(string kind, string more)
                {
                    runtime.ResetActionProbe();
                    await SendControlAsync(legacy,
                        $$"""{"type":"input","requestId":"old","kind":"{{kind}}","coordX":2,"coordY":3,"button":"left","pressed":false,"ack":true{{more}}}""");
                    _ = await ReadNextWsMessageOfTypeAsync(legacy, "input-result");
                    return runtime.LastActionRequest!;
                }
                const string injected = Cancelled + ""","pointerDevice":-3,"pointerCanceled":true,"PointerDevice":-3""";
                foreach (var kind in new[] { "click", "hover" })
                {
                    var plain = await Legacy(kind, "");
                    check(Marks(plain, null) && await Legacy(kind, injected) == plain,
                        "a mark in an old web client's message has no effect: " + kind);
                }
                legacy.Abort();
                await old.Done.WaitAsync(token);
            });

            // A seat's process reads the marks its host relays unread.
            await WithSessionServerAsync(new SessionHost(), async (_, _, _) =>
            {
                SessionTouch.Process = await Decided(Mod(), seat: false);
                var mod = Mod();
                mod.ReturnsCanceled = true;
                var seated = await Decided(mod, seat: true);
                var without = await Decided(null, seat: true);
                (SessionHost A, SessionHost B) seats = default;
                await SessionSeatsAsync(token, profile: true, minor1: true, prepare: (a, b) =>
                {
                    (a.Touch, b.Touch) = (seated, without);
                    seats = (a, b);
                }, instead: async (a, b) =>
                {
                    await SendControlAsync(a.Socket, InputRequest(1, Release(Cancelled)));
                    _ = await ReadNextWsMessageOfTypeAsync(a.Socket, "result");
                    check(Marks(seats.A.Sink!.LastActionRequest!, -3, canceled: true), "a seat's marked release");
                    await SendControlAsync(b.Socket, InputRequest(1, Move(Touched)));
                    _ = await ReadNextWsMessageOfTypeAsync(b.Socket, "denied");
                    check(seats.B.Sink!.LastActionRequest is null, "a seat without the mod refuses a mark");
                });
            });
        }
        finally { SessionTouch.Process = prior; }
    }

    private static async Task<(ClientWebSocket Socket, Task Done)> ConnectLegacyAsync(CouchCoopBrowserServer server,
        CancellationToken token, bool watch)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new ClientWebSocket();
        var query = watch ? StreamingQuery : StreamingQuery.Replace("watch=1", "watch=0");
        var connecting = socket.ConnectAsync(new Uri($"ws://{listener.LocalEndpoint}/ws?{query}"), token);
        var peer = await listener.AcceptTcpClientAsync(token);
        async Task Serve()
        {
            using (peer) await server.ServeAsync(peer.GetStream(), false, IPAddress.Loopback, token);
        }
        var serving = Serve();
        await connecting;
        using (await ReadSessionAsync(socket)) { }
        return (socket, serving);
    }
}
