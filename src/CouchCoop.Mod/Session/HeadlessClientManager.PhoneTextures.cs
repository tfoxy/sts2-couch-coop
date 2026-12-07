using CouchCoop.Mod.Server;
using CouchCoop.Mod.Runtime;

namespace CouchCoop.Mod.Session;

internal sealed record PhoneTexturePrepareActivity(bool Cancelling, CouchCoopPhoneTextureManifest? Progress);

public sealed partial class HeadlessClientManager
{
    private readonly CouchCoopPhoneTexturePrepareJob _phoneTexturePrepare = new();
    private readonly CancellationTokenSource _phoneTexturePrepareStop = new();
    private CancellationTokenSource? _activePhoneTextureStop;

    internal PhoneTexturePrepareActivity? PhoneTexturePrepareActivity { get; private set; }
    internal string? PhoneTexturePrepareFailedPath { get; private set; }
    internal event Action? PhoneTexturePrepareChanged;

    internal CouchCoopPhoneTexturePrepareRequest? PhoneTexturePrepareRequest()
    {
        if (_gameExe is null || _streamingConfig is null
            || _captureLoadProbe.CaptureRefusal(_streamingConfig.Extension) is not null
            || CouchCoopCacheRoot.DefaultWritableTextureRoot() is not { } directory
            || CouchCoopCacheRoot.DirectoryNameFor(CouchCoopCacheRoot.Content.GameVersion) is not { } version)
            return null;

        var selection = SeatModSelectionService.Shared;
        var inventory = selection.Inventory();
        var disabled = selection.HostChosenSeatRows(inventory);
        var selected = inventory.Rows.Except(disabled);
        return new(directory, version, CouchCoopPhoneTextureManifest.ModsetHash(selected), disabled);
    }

    internal void StartPhoneTexturePreparation(CouchCoopPhoneTexturePrepareRequest request)
    {
        if (_activePhoneTextureStop is not null || _phoneTexturePrepareStop.IsCancellationRequested) return;

        var stop = new CancellationTokenSource();
        _activePhoneTextureStop = stop;
        PhoneTexturePrepareActivity = new(false, null);
        PhoneTexturePrepareFailedPath = null;
        PhoneTexturePrepareChanged?.Invoke();
        _ = RunPhoneTexturePreparationAsync(request, stop);
    }

    internal void CancelPhoneTexturePreparation()
    {
        if (_activePhoneTextureStop is not { IsCancellationRequested: false } stop
            || PhoneTexturePrepareActivity is not { } activity)
            return;

        stop.Cancel();
        PhoneTexturePrepareActivity = activity with { Cancelling = true };
        PhoneTexturePrepareChanged?.Invoke();
    }

    private async Task RunPhoneTexturePreparationAsync(
        CouchCoopPhoneTexturePrepareRequest request, CancellationTokenSource stop)
    {
        var progress = new PhoneTextureProgress(snapshot => DispatchPhoneTextureNotification(() =>
        {
            if (ReferenceEquals(_activePhoneTextureStop, stop) && PhoneTexturePrepareActivity is { Cancelling: false })
            {
                PhoneTexturePrepareActivity = new(false, snapshot);
                PhoneTexturePrepareChanged?.Invoke();
            }
        }));
        var failed = false;
        try
        {
            var result = await PreparePhoneTexturesAsync(request, progress, stop.Token).ConfigureAwait(false);
            failed = !result.Finished;
            if (failed) CouchCoopLog.Warn($"phone texture prepare finished with {result.Failures} failures");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || _phoneTexturePrepareStop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failed = true;
            CouchCoopLog.Stderr($"phone texture prepare failed: {exception.Message}");
        }
        finally
        {
            using (stop)
            {
                DispatchPhoneTextureNotification(() =>
                {
                    _activePhoneTextureStop = null;
                    PhoneTexturePrepareActivity = null;
                    PhoneTexturePrepareFailedPath = failed ? request.ManifestPath : null;
                    PhoneTexturePrepareChanged?.Invoke();
                });
            }
        }
    }

    internal static void DispatchPhoneTextureNotification(Action notify)
    {
        using var permit = ZeroClientGuard.Permit(ZeroClientAllowances.PhoneTexturePrepare);
        GameMainThread.Invoke(() =>
        {
            notify();
            return true;
        });
    }

    private sealed class PhoneTextureProgress(Action<CouchCoopPhoneTextureManifest> report)
        : IProgress<CouchCoopPhoneTextureManifest>
    {
        public void Report(CouchCoopPhoneTextureManifest value) => report(value);
    }

    internal Task<CouchCoopPhoneTextureManifest> PreparePhoneTexturesAsync(
        CouchCoopPhoneTexturePrepareRequest request, IProgress<CouchCoopPhoneTextureManifest>? progress,
        CancellationToken cancellationToken)
    {
        if (_gameExe is null || _streamingConfig is null)
            throw new InvalidOperationException("The new renderer is unavailable.");

        // Resolve the game's command line on its main thread, then keep profile copying and process I/O off it.
        var forceSteam = _hostForceSteam.Value;
        return Task.Run(async () =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _phoneTexturePrepareStop.Token);
            return await _phoneTexturePrepare.RunAsync(
                _gameExe, forceSteam, _streamingConfig, request, progress, stop.Token).ConfigureAwait(false);
        });
    }
}
