using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Loader;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task HotReloadProtocolAssertions()
    {
        using var hotReloadRoot = new TempHotReloadRoot();
        CouchCoopHotReloadProtocol.Initialize(hotReloadRoot.Path);

        var accepted = await RequestHotReloadAsync(hotReloadRoot.ArtifactPath, expectedContractVersion: 1);
        Expect(accepted.GetProperty("accepted").GetBoolean(), "hot reload accepts valid layout artifact");
        var acceptedStatus = accepted.GetProperty("status");
        var activeGeneration = acceptedStatus.GetProperty("activeGeneration").GetUInt32();
        Expect(activeGeneration > 0, "hot reload reports active generation after valid load");
        Expect(accepted.GetProperty("report").GetProperty("status").GetString() == "loaded", "hot reload reports loaded status");
        Expect(accepted.GetProperty("report").GetProperty("previousGeneration").ValueKind == JsonValueKind.Number, "loaded report exposes previous generation");
        Expect(!accepted.GetProperty("report").GetProperty("previousRemainsActive").GetBoolean(), "loaded report marks previous generation inactive");
        Expect(accepted.GetProperty("report").GetProperty("previousDisposed").GetBoolean(), "loaded report marks previous generation disposed");
        Expect(accepted.GetProperty("report").GetProperty("previousUnloadRequested").GetBoolean(), "loaded report marks previous unload requested");
        Expect(accepted.GetProperty("report").GetProperty("previousCollected").GetBoolean(), "loaded report marks previous generation collected");

        var activeLayout = CouchCoopHotReloadProtocol.GetOverlayLayoutJson();
        using (var statusDocument = JsonDocument.Parse(CouchCoopHotReloadProtocol.DescribeSpirectlHotReloadStatusJson()))
        {
            var status = statusDocument.RootElement;
            Expect(status.GetProperty("activeGeneration").GetUInt32() == activeGeneration, "status JSON exposes active generation");
            Expect(status.GetProperty("lastReloadReport").GetProperty("status").GetString() == "loaded", "status JSON exposes last reload report");
            Expect(!status.GetProperty("restartRequired").GetBoolean(), "status JSON exposes shell restart-required flag");
            Expect(status.GetProperty("lastReloadReport").TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Null, "successful status report exposes null error");
        }

        var rejected = await CouchCoopHotReloadProtocol.RequestSpirectlHotReloadJsonAsync("{");
        using (var rejectedDocument = JsonDocument.Parse(rejected))
        {
            var root = rejectedDocument.RootElement;
            Expect(!root.GetProperty("accepted").GetBoolean(), "invalid hot reload request is rejected");
            Expect(root.GetProperty("notices")[0].GetProperty("code").GetString() == "hot-reload-request-invalid", "invalid hot reload request uses structured notice code");
            var rejectedReport = root.GetProperty("report");
            Expect(rejectedReport.GetProperty("status").GetString() == "failed", "invalid hot reload request includes failed report");
            Expect(rejectedReport.GetProperty("previousGeneration").GetUInt32() == activeGeneration, "invalid request report preserves previous generation");
            Expect(rejectedReport.GetProperty("previousRemainsActive").GetBoolean(), "invalid request keeps previous generation active");
            Expect(!rejectedReport.GetProperty("previousDisposed").GetBoolean(), "invalid request does not dispose previous generation");
            Expect(!rejectedReport.GetProperty("previousUnloadRequested").GetBoolean(), "invalid request does not request previous unload");
            Expect(!rejectedReport.GetProperty("previousCollected").GetBoolean(), "invalid request does not collect previous generation");
            Expect(!rejectedReport.GetProperty("error").GetProperty("restartRequired").GetBoolean(), "invalid request does not require restart");
        }

        var missingPath = Path.Combine(hotReloadRoot.Path, "hot-reload", "missing.dll");
        var missing = await RequestHotReloadAsync(missingPath, expectedContractVersion: 1);
        Expect(!missing.GetProperty("accepted").GetBoolean(), "missing hot reload artifact fails structurally");
        var missingReport = missing.GetProperty("report");
        Expect(missingReport.GetProperty("status").GetString() == "failed", "missing artifact report is failed");
        Expect(missingReport.GetProperty("previousGeneration").GetUInt32() == activeGeneration, "missing artifact report preserves previous generation");
        Expect(missingReport.GetProperty("previousRemainsActive").GetBoolean(), "missing artifact keeps previous generation active");
        Expect(!missingReport.GetProperty("previousDisposed").GetBoolean(), "missing artifact does not dispose previous generation");
        Expect(!missingReport.GetProperty("previousUnloadRequested").GetBoolean(), "missing artifact does not request previous unload");
        Expect(!missingReport.GetProperty("previousCollected").GetBoolean(), "missing artifact does not collect previous generation");
        Expect(!missingReport.GetProperty("error").GetProperty("restartRequired").GetBoolean(), "missing artifact does not require restart");
        Expect(missing.GetProperty("status").GetProperty("activeGeneration").GetUInt32() == activeGeneration, "failed missing reload preserves active status generation");
        Expect(CouchCoopHotReloadProtocol.GetOverlayLayoutJson() == activeLayout, "failed missing reload preserves active overlay layout");

        var mismatch = await RequestHotReloadAsync(hotReloadRoot.ArtifactPath, expectedContractVersion: 999);
        Expect(!mismatch.GetProperty("accepted").GetBoolean(), "contract-version mismatch fails structurally");
        var mismatchError = mismatch.GetProperty("report").GetProperty("error");
        Expect(mismatchError.GetProperty("code").GetString() == "reload_contract_version_mismatch", "contract-version mismatch is structured");
        Expect(mismatchError.GetProperty("restartRequired").GetBoolean(), "contract-version mismatch requires restart");
        Expect(mismatch.GetProperty("status").GetProperty("restartRequired").GetBoolean(), "contract-version mismatch surfaces restart-required status");
        Expect(mismatch.GetProperty("status").GetProperty("activeGeneration").GetUInt32() == activeGeneration, "contract mismatch preserves active generation");
        Expect(CouchCoopHotReloadProtocol.GetOverlayLayoutJson() == activeLayout, "contract mismatch preserves active overlay layout");

        var legacyWildcard = await RequestHotReloadAsync(hotReloadRoot.ArtifactPath, expectedContractVersion: 0);
        Expect(!legacyWildcard.GetProperty("accepted").GetBoolean(), "contract-version zero is rejected rather than treated as a wildcard");
        Expect(
            legacyWildcard.GetProperty("report").GetProperty("error").GetProperty("code").GetString()
                == "reload_contract_version_mismatch",
            "contract-version zero rejection is structured");

        OverlayLayoutValidationAssertions(activeLayout);
    }

    private static void OverlayLayoutValidationAssertions(string activeLayout)
    {
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(activeLayout) is null, "the shipped overlay layout passes shell validation");

        using (var layoutDocument = JsonDocument.Parse(activeLayout))
        {
            var layout = layoutDocument.RootElement;
            foreach (var field in new[]
            {
                "left", "top", "right", "bottom", "qrDialogExtent", "quietZoneModules", "titleFontScale",
                "urlFontScale", "buttonFontScale",
                "panelPadding", "panelCornerRadius", "panelBorderWidth", "panelColor", "panelBorderColor"
            })
            {
                Expect(layout.TryGetProperty(field, out _), $"overlay layout exposes {field}");
            }

            Expect(layout.GetProperty("right").GetSingle() > layout.GetProperty("left").GetSingle(), "overlay layout rect has positive width");
            Expect(layout.GetProperty("bottom").GetSingle() > layout.GetProperty("top").GetSingle(), "overlay layout rect has positive height");
            Expect(layout.GetProperty("quietZoneModules").GetInt32() == 0, "overlay layout adds no quiet zone on top of QRCoder's embedded one");
            Expect(layout.GetProperty("panelPadding").GetSingle() > 0f, "overlay layout insets the dialog card's content");

            AssertShippedRectClearsLobbyUi(layout);
        }

        // The lobby's lower-left gap, measured from the live NCharacterSelectScreen node rects in
        // 1920x1080 design space. Every neighbour is a painted-descendant union that includes the
        // currently-hidden children (left ascension arrow, ready-and-waiting panel, unready button),
        // so the shipped rect stays clear in every lobby state rather than just the solo idle one.
        // The rect is now the QR BUTTON rather than the old always-on overlay, and it is SHORTER
        // (bottom 1072 -> 868) — so it clears strictly more than it used to, including the character
        // card row it previously only just missed horizontally.
        static void AssertShippedRectClearsLobbyUi(JsonElement layout)
        {
            var left = layout.GetProperty("left").GetSingle();
            var top = layout.GetProperty("top").GetSingle();
            var right = layout.GetProperty("right").GetSingle();
            var bottom = layout.GetProperty("bottom").GetSingle();

            foreach (var (name, x0, y0, x1, y1) in new[]
            {
                ("character info panel", 209f, 321f, 909f, 723f),
                ("ascension strip", 586f, 738f, 1326f, 874f),
                ("character card row", 619f, 870.6f, 1302f, 1025.4f),
                ("back button", -64f, 710f, 218f, 875f),
                ("unready button", -244f, 710f, 38f, 875f),
                ("confirm button", 1704f, 710f, 1986f, 875f),
                ("player list", 36f, 44f, 465f, 145.8f),
                ("ready-and-waiting panel", 592f, 885f, 1328f, 1007f)
            })
            {
                var overlaps = left < x1 && x0 < right && top < y1 && y0 < bottom;
                Expect(!overlaps, $"the shipped overlay rect stays clear of the lobby {name}");
            }

            Expect(right <= 1920f && bottom <= 1080f, "the shipped overlay rect stays inside the design viewport");
        }

        static string Layout(
            float left = 226f,
            float top = 732f,
            float right = 578f,
            float bottom = 868f,
            float qrDialogExtent = 620f,
            int quietZoneModules = 0,
            float titleFontScale = 1.75f,
            float urlFontScale = 1.375f,
            float buttonFontScale = 1.75f,
            float panelPadding = 24f,
            float panelCornerRadius = 16f,
            float panelBorderWidth = 3f,
            string panelColor = "#0e1117f7",
            string panelBorderColor = "#ffffff33")
            => JsonSerializer.Serialize(new
            {
                left,
                top,
                right,
                bottom,
                qrDialogExtent,
                quietZoneModules,
                titleFontScale,
                urlFontScale,
                buttonFontScale,
                panelPadding,
                panelCornerRadius,
                panelBorderWidth,
                panelColor,
                panelBorderColor
            }, BrowserJson.Options);

        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout()) is null, "a well-formed overlay layout is accepted");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout("{") is not null, "malformed overlay layout JSON is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout("null") is not null, "null overlay layout JSON is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout("{}") is not null, "an empty overlay layout rect is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(left: -1f)) is not null, "a negative overlay rect origin is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(top: -1f)) is not null, "a negative overlay rect top is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(right: 100f)) is not null, "an inverted overlay rect width is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(bottom: 400f)) is not null, "an inverted overlay rect height is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(right: 99999f)) is not null, "an out-of-range overlay rect is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(qrDialogExtent: 0f)) is not null, "a non-positive QR dialog extent is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(qrDialogExtent: 40f)) is not null, "a QR dialog extent below one 1:1 version-1 code is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(buttonFontScale: 0f)) is not null, "a zero button font scale is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(buttonFontScale: 1000f)) is not null, "an absurd button font scale is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(quietZoneModules: -1)) is not null, "a negative quiet zone is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(quietZoneModules: 1000)) is not null, "an absurd quiet zone is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(titleFontScale: 0f)) is not null, "a zero title font scale is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(urlFontScale: -2f)) is not null, "a negative URL font scale is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(titleFontScale: 1000f)) is not null, "an absurd title font scale is rejected");
        // The rect is the BUTTON now, so the fit question is whether its own caption fits inside it —
        // a clipped caption on the only entry point to the join flow is worse than a rejected reload.
        Expect(
            CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(top: 0f, bottom: 30f, buttonFontScale: 3f)) is not null,
            "a button too short for its scaled label line is rejected");
        Expect(
            CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(panelPadding: 600f)) is not null,
            "padding that swallows the dialog card's content column is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(panelPadding: -1f)) is not null, "negative panel padding is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(panelCornerRadius: -1f)) is not null, "a negative panel corner radius is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(panelBorderWidth: -1f)) is not null, "a negative panel border width is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(panelColor: "not-a-colour")) is not null, "a malformed panel colour is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(panelBorderColor: "#12345")) is not null, "a wrong-length panel border colour is rejected");
        Expect(CouchCoopHotReloadProtocol.ValidateOverlayLayout(Layout(panelColor: "0e1117eb")) is null, "a panel colour without the leading hash is accepted");
    }

    private static async Task<JsonElement> RequestHotReloadAsync(string artifactPath, int expectedContractVersion)
    {
        var request = JsonSerializer.Serialize(new
        {
            requestId = "test-reload",
            projectId = "couchcoop",
            shellModId = "couchcoop",
            logicArtifactPath = artifactPath,
            expectedContractVersion,
            waitForCompletion = true,
            timeoutMs = 5000
        }, BrowserJson.Options);
        using var document = JsonDocument.Parse(await CouchCoopHotReloadProtocol.RequestSpirectlHotReloadJsonAsync(request));
        return document.RootElement.Clone();
    }

    private static async Task AssertHotReloadableServerHostSwapAsync(string rootPath)
    {
        var preferred = TestPorts.ReserveEphemeralPort();
        await using (var host = new HotReloadableBrowserServerHost(
            new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime())),
            rootPath,
            IPAddress.Loopback,
            preferred))
        {
            var baseUri = await host.StartAsync();
            var builtInResponse = await GetAsync(baseUri, "/");
            Expect(builtInResponse.Body.Contains("spa-index", StringComparison.Ordinal), "hot server host serves built-in generation before hot reload");

            var first = new TestHotGeneration("generation-one");
            await host.ReplaceGenerationAsync(first, 1);
            var firstResponse = await GetAsync(baseUri, "/");
            Expect(firstResponse.Body.Contains("generation-one", StringComparison.Ordinal), "hot server host dispatches to active generation");

            var second = new TestHotGeneration("generation-two");
            await host.ReplaceGenerationAsync(second, 2);
            Expect(host.BaseUri == baseUri, "hot server host preserves listener URI across generation swap");
            Expect(first.StopCount == 1, "hot server host stops previous generation during swap");
            var secondResponse = await GetAsync(baseUri, "/");
            Expect(secondResponse.Body.Contains("generation-two", StringComparison.Ordinal), "hot server host dispatches to swapped generation");
        }
    }

    private sealed class TempHotReloadRoot : IDisposable
    {
        public TempHotReloadRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "couchcoop-hot-reload-" + Guid.NewGuid().ToString("N"));
            var hotReloadPath = System.IO.Path.Combine(Path, "hot-reload");
            Directory.CreateDirectory(hotReloadPath);
            var sourceArtifact = System.IO.Path.Combine(AppContext.BaseDirectory, "CouchCoop.Mod.HotReload.dll");
            if (!File.Exists(sourceArtifact))
            {
                throw new FileNotFoundException("Hot-reload test artifact was not copied to the validation output.", sourceArtifact);
            }

            ArtifactPath = System.IO.Path.Combine(hotReloadPath, "CouchCoop.Mod.HotReload.dll");
            File.Copy(sourceArtifact, ArtifactPath);
            CopyIfPresent(sourceArtifact, ".pdb");
            CopyIfPresent(sourceArtifact, ".deps.json");
            CopyIfPresent(sourceArtifact, ".runtimeconfig.json");
        }

        public string Path { get; }
        public string ArtifactPath { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);

        private void CopyIfPresent(string sourceArtifact, string suffix)
        {
            var source = System.IO.Path.ChangeExtension(sourceArtifact, null) + suffix;
            if (File.Exists(source))
            {
                File.Copy(source, System.IO.Path.ChangeExtension(ArtifactPath, null) + suffix);
            }
        }
    }

    private sealed class TestHotGeneration(string body) : ICouchCoopHotGeneration
    {
        private readonly string _body = body;

        public int StopCount { get; private set; }

        // A VALID layout on the current schema — the point of this double is to stand in for a healthy
        // generation, and a stale schema here would silently make it a rejected one instead.
        public string DescribeOverlayLayoutJson()
            => """{"left":226,"top":732,"right":578,"bottom":868,"qrDialogExtent":620,"quietZoneModules":0,"titleFontScale":1.75,"urlFontScale":1.375,"buttonFontScale":1.75,"panelPadding":24,"panelCornerRadius":16,"panelBorderWidth":3,"panelColor":"#0e1117f7","panelBorderColor":"#ffffff33"}""";

        public async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using var disposeClient = client;
            await using var stream = client.GetStream();
            _ = await CouchCoopHttpRequest.TryReadAsync(stream, cancellationToken).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(_body);
            await HttpResponseWriter.WriteBytesAsync(
                stream,
                200,
                "OK",
                bytes,
                "text/plain",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        public Task StopAsync(HotReloadShutdownContext context, CancellationToken cancellationToken)
        {
            StopCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
