namespace Dastarkhwan.Web.Media;

/// <summary>
/// Startup probe for the media root (Phase 2 Lane C): writes, reads back
/// and deletes one probe object through the real <see cref="IFileStorage"/>
/// seam, so a persistent volume mounted read-only or with the wrong
/// ownership fails the deploy at boot with a clear message instead of
/// failing the first tenant upload. The probe key lives outside every
/// tenant scope and is deleted before startup completes; a leftover from
/// a crashed boot is overwritten and removed by the next one.
/// </summary>
internal sealed class MediaStorageStartupCheck : IHostedService
{
    private const string ProbeKey = ".startup-probe/probe.txt";
    private static readonly byte[] ProbeContent = "dastarkhwan-media-probe"u8.ToArray();

    private readonly IFileStorage _storage;
    private readonly ILogger<MediaStorageStartupCheck> _logger;

    public MediaStorageStartupCheck(IFileStorage storage, ILogger<MediaStorageStartupCheck> logger)
    {
        _storage = storage;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            // Presence is proven via the purpose sidecar: ReadAsync
            // re-derives the content type from magic bytes and returns
            // null for the probe's plain-text bytes by design.
            await _storage.SaveAsync(ProbeKey, ProbeContent, "startup-probe", ct);
            var purpose = await _storage.ReadPurposeAsync(ProbeKey, ct);
            if (purpose != "startup-probe")
                throw new InvalidOperationException("media probe read-back did not match what was written");
            await _storage.DeleteAsync(ProbeKey, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "Media storage is not writable. Check Media:StoragePath (env Media__StoragePath) " +
                "points at the persistent media volume and that the app user owns it " +
                "(compose volume web-media mounted at /app/media).", ex);
        }

        var root = (_storage as LocalFileStorage)?.RootPath ?? "(custom IFileStorage)";
        _logger.LogInformation("Media storage ready at {MediaRoot} (write probe passed).", root);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
