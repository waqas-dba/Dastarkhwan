using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Media;

/// <summary>
/// Media storage configuration (D-1xx, completion program A1): uploaded files
/// live on local disk under <see cref="StoragePath"/> — free and self-hosted,
/// no paid service, no API keys and NO database table (the returned URL is
/// stored by the existing features in their existing URL fields, exactly like
/// an externally hosted URL was before). Relative paths resolve against the
/// host's content root. Env: Media__StoragePath / Media__MaxBytes.
/// </summary>
public sealed class MediaOptions
{
    public const string SectionName = "Media";

    /// <summary>Root directory for stored files. Default: "media" under the content root.</summary>
    public string StoragePath { get; set; } = "media";

    /// <summary>Per-file size ceiling in bytes (default 5 MB, mirroring the frontend's MAX_UPLOAD_BYTES).</summary>
    public long MaxBytes { get; set; } = 5L * 1024 * 1024;

    /// <summary>MVP-03 per-tenant total media quota in bytes (originals +
    /// variants, all purposes). DEFAULT 500 MB per tenant — chosen as a
    /// generous menu/logo/cover/proof allowance (about a hundred maximum
    /// -size photos plus variants) that still bounds one tenant's share
    /// of the single VPS disk; the owner confirms or changes it via
    /// Media__TenantQuotaBytes. There is deliberately NO "unlimited"
    /// value: zero/negative fails startup validation instead of silently
    /// failing open unbounded.</summary>
    public long TenantQuotaBytes { get; set; } = 500L * 1024 * 1024;

    /// <summary>Media lifecycle Phase D: optional WHOLE-ROOT (global)
    /// media quota in bytes across every tenant on this VPS.
    /// 0/unset = NOT CONFIGURED: no global cap is enforced, the
    /// platform dashboard shows global quota/percent/warning as not
    /// configured (null), and the per-tenant quota above still
    /// applies. The value is never derived from disk size and no
    /// percentage-of-disk is hardcoded — the owner sets an explicit
    /// byte budget (env Media__GlobalQuotaBytes) when they want one.
    /// A negative value is a misconfiguration and fails startup.</summary>
    public long GlobalQuotaBytes { get; set; }

    /// <summary>The configured global quota, or null when not
    /// configured (0/unset).</summary>
    public long? ConfiguredGlobalQuotaBytes
        => GlobalQuotaBytes > 0 ? GlobalQuotaBytes : null;
}

/// <summary>
/// The file-storage seam (D-1xx): endpoints and validation depend only on this
/// abstraction, so the local-disk implementation can later be swapped for an
/// S3-compatible object store without any endpoint or contract change.
/// Keys are server-generated relative paths ("{tenantScope}/{guid}.{ext}") —
/// never client-supplied names.
/// </summary>
public interface IFileStorage
{
    /// <summary>Persists content under the given storage key, creating directories as needed.</summary>
    Task SaveAsync(string key, byte[] content, CancellationToken ct = default);

    /// <summary>C-A02/E-02: persists content plus its upload purpose as a
    /// sidecar, so serving can distinguish a private payment proof from a
    /// public logo/menu photo. Default: purpose ignored (test doubles).</summary>
    Task SaveAsync(string key, byte[] content, string purpose, CancellationToken ct = default)
        => SaveAsync(key, content, ct);

    /// <summary>The stored purpose for a key, or null when unknown
    /// (legacy files uploaded before purpose metadata existed).</summary>
    Task<string?> ReadPurposeAsync(string key, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    /// <summary>Opens stored content for the key, or null when it does not exist.</summary>
    Task<(byte[] Content, string ContentType)?> ReadAsync(string key, CancellationToken ct = default);

    /// <summary>Deletes the stored content for the key (D-146B). Idempotent:
    /// deleting a key that does not exist is a no-op success, so cleanup
    /// retries never fail on an already-removed file.</summary>
    Task DeleteAsync(string key, CancellationToken ct = default);

    /// <summary>MVP-03: total stored bytes for one tenant scope
    /// (originals + variants; purpose sidecars and temp files excluded).
    /// Null = usage unknown; the upload endpoint refuses rather than
    /// guessing (fail-safe). Default: unknown (test doubles).</summary>
    Task<long?> GetTenantUsageBytesAsync(string tenantScope, CancellationToken ct = default)
        => Task.FromResult<long?>(null);

    /// <summary>MVP-03 disk-alerting hook: whole-root usage for the
    /// platform operations health surface (total bytes, tenant scopes,
    /// largest tenant). Null = unknown. Default: unknown.</summary>
    Task<MediaRootUsage?> GetRootUsageAsync(CancellationToken ct = default)
        => Task.FromResult<MediaRootUsage?>(null);

    /// <summary>Media lifecycle: every stored original of one tenant
    /// scope (variant bytes folded into their original), for the
    /// photo library. Null = listing unknown (caller answers 503,
    /// never an empty library guess). Default: unknown.</summary>
    Task<IReadOnlyList<MediaStoredFile>?> ListTenantFilesAsync(
        string tenantScope, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MediaStoredFile>?>(null);

    /// <summary>Media lifecycle Phase A: persists content + purpose +
    /// ".meta.json" display metadata in one act (each leg atomic;
    /// any failure rolls the earlier legs back, so a stored file
    /// never lingers without its authoritative purpose sidecar).
    /// Default: metadata ignored (test doubles).</summary>
    Task SaveAsync(string key, byte[] content, string purpose,
        MediaFileMetadata? metadata, CancellationToken ct = default)
        => SaveAsync(key, content, purpose, ct);

    /// <summary>The ".meta.json" display metadata for a key, or null
    /// when missing/malformed (legacy files). Never throws for bad
    /// sidecar content. Default: none (test doubles).</summary>
    Task<MediaFileMetadata?> ReadMetadataAsync(string key, CancellationToken ct = default)
        => Task.FromResult<MediaFileMetadata?>(null);

    /// <summary>Atomically replaces the ".meta.json" sidecar (rename
    /// path; the physical key/URL never changes). Default: not
    /// supported (test doubles).</summary>
    Task WriteMetadataAsync(string key, MediaFileMetadata metadata,
        CancellationToken ct = default)
        => throw new NotSupportedException("Metadata sidecars are not supported by this storage.");

    /// <summary>Existence without reading the content (serving and
    /// reference verification must not pull whole originals into
    /// memory to answer yes/no).</summary>
    async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
        => await ReadAsync(key, ct) is not null;

    /// <summary>Cheap stat for serving: length, magic-byte content
    /// type (header bytes only), last-write time for the ETag —
    /// never a full original read. Null when missing/unreadable
    /// type. Default: derived from a full read (test doubles).</summary>
    async Task<MediaFileStat?> StatAsync(string key, CancellationToken ct = default)
    {
        var read = await ReadAsync(key, ct);
        return read is null ? null
            : new MediaFileStat(read.Value.Content.LongLength,
                read.Value.ContentType, DateTime.UtcNow);
    }

    /// <summary>Opens the stored content as a stream for serving.
    /// The caller owns/disposes the stream. Null when missing.
    /// Default: in-memory copy (test doubles).</summary>
    async Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        var read = await ReadAsync(key, ct);
        return read is null ? null : new MemoryStream(read.Value.Content, writable: false);
    }

    /// <summary>Deletes the content FIRST and ".purpose"/
    /// ".meta.json" only once the content is gone, reporting
    /// exactly what happened so a partial failure is answered
    /// accurately instead of as success (a kept file keeps its
    /// sidecars and classification). Default: wraps
    /// <see cref="DeleteAsync"/> (test doubles).</summary>
    async Task<MediaDeleteResult> DeleteWithResultAsync(string key,
        CancellationToken ct = default)
    {
        await DeleteAsync(key, ct);
        return new MediaDeleteResult(true, true, true);
    }
}

/// <summary>One stored original in a tenant scope. Metadata is the
/// parsed ".meta.json" sidecar when present and well-formed; null
/// for legacy files (the endpoint computes a fallback display
/// name — legacy files are never bulk-renamed).</summary>
public sealed record MediaStoredFile(
    string FileName, long SizeBytes, string? Purpose,
    string ContentType, DateTime? ModifiedAtUtc,
    MediaFileMetadata? Metadata = null);

/// <summary>Cheap serving stat: no full-content read.</summary>
public sealed record MediaFileStat(long Length, string ContentType, DateTime LastWriteUtc)
{
    /// <summary>Weak ETag from length + last-write ticks. Physical
    /// names are GUIDs and content under a name is effectively
    /// immutable; the weak validator still changes if the bytes are
    /// ever replaced out of band. Compared weakly per RFC 9110.</summary>
    public string ETag => $"W/\"{Length:x}-{LastWriteUtc.Ticks:x}\"";
}

/// <summary>Exact outcome of one delete act (original / purpose
/// sidecar / metadata sidecar), so partial failure is reported
/// accurately. "Removed" includes already-absent (idempotent).</summary>
public sealed record MediaDeleteResult(
    bool ContentRemoved, bool PurposeRemoved, bool MetadataRemoved)
{
    public bool FullyRemoved => ContentRemoved && PurposeRemoved && MetadataRemoved;
}

/// <summary>One tenant scope's usage inside the media root, split
/// public/private by the authoritative ".purpose" sidecar (unknown/
/// legacy counts as private — private by default, as serving).</summary>
public sealed record MediaTenantRootUsage(
    string TenantScope, long UsedBytes, long PublicBytes, long PrivateBytes,
    int FileCount);

/// <summary>MVP-03 + media lifecycle Phase D: media-root usage
/// snapshot for ops health/alerting — totals, public/private split,
/// original file count, and per-tenant usage. Byte counts exclude
/// sidecars (".purpose"/".meta.json") and temp files, matching the
/// quota accounting.</summary>
public sealed record MediaRootUsage(long TotalBytes, int TenantCount, long LargestTenantBytes,
    long PublicBytes = 0, long PrivateBytes = 0, int FileCount = 0,
    IReadOnlyList<MediaTenantRootUsage>? Tenants = null);

/// <summary>Local-disk <see cref="IFileStorage"/>: one directory per tenant scope under the configured root.
///
/// Durability discipline (Phase 2 Lane C): in production the root is a
/// persistent volume (compose: <c>web-media</c> at <c>/app/media</c>), so
/// uploads survive container recreation and ride the backup scripts.
/// Writes are atomic — content lands in a temp file in the same directory
/// and is renamed over the target — so a crash or power loss mid-upload
/// can never leave a truncated file at a URL the database already
/// references. On Unix, directories are 0750 and files 0640: payment
/// proofs share this root with public images, so nothing here is
/// world-readable; the app user owns the volume. Keys and URLs are
/// unchanged ("{tenantScope}/{guid}.{ext}" at /media/files/…).</summary>
public sealed class LocalFileStorage : IFileStorage
{
    private readonly string _root;

    public LocalFileStorage(IOptions<MediaOptions> options, IHostEnvironment environment)
    {
        var path = options.Value.StoragePath;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException(
                "Media:StoragePath must be configured (env Media__StoragePath). " +
                "In production point it at the persistent media volume, e.g. /app/media.");
        _root = Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, path));
        CreateDirectoryRestricted(_root);
    }

    /// <summary>The resolved absolute storage root (startup diagnostics).</summary>
    public string RootPath => _root;

    public async Task SaveAsync(string key, byte[] content, CancellationToken ct = default)
    {
        var full = ResolveFullPath(key);
        CreateDirectoryRestricted(Path.GetDirectoryName(full)!);
        await WriteAtomicallyAsync(full, content, ct);
    }

    public async Task SaveAsync(string key, byte[] content, string purpose, CancellationToken ct = default)
    {
        await SaveAsync(key, content, ct);
        var full = ResolveFullPath(key);
        try
        {
            // Sidecar second, also atomically: a crash between the two writes
            // leaves a file with no purpose, which serving treats as PRIVATE
            // (review R3 H-1) — the safe direction, never a public proof.
            await WriteAtomicallyAsync(full + ".purpose",
                System.Text.Encoding.UTF8.GetBytes(purpose), ct);
        }
        catch
        {
            // Partial-save rollback: a file whose purpose could not be
            // recorded must not linger as an undiscoverable orphan
            // eating quota — remove both legs and surface the failure.
            try { if (File.Exists(full)) File.Delete(full); } catch { /* best effort */ }
            try { if (File.Exists(full + ".purpose")) File.Delete(full + ".purpose"); } catch { /* best effort */ }
            throw;
        }
    }

    public async Task SaveAsync(string key, byte[] content, string purpose,
        MediaFileMetadata? metadata, CancellationToken ct = default)
    {
        // Content + purpose first (purpose remains authoritative);
        // the display metadata sidecar last, also atomically. A
        // metadata failure rolls the whole save back — the upload
        // answers save-failed and leaves no orphan — rather than
        // storing a file the library cannot name. (A crash between
        // legs still leaves a legacy-shaped file, which every reader
        // tolerates; only a reported failure rolls back.)
        await SaveAsync(key, content, purpose, ct);
        if (metadata is null) return;
        var full = ResolveFullPath(key);
        try
        {
            await WriteAtomicallyAsync(full + ".meta.json", metadata.ToJsonBytes(), ct);
        }
        catch
        {
            try { if (File.Exists(full)) File.Delete(full); } catch { /* best effort */ }
            try { if (File.Exists(full + ".purpose")) File.Delete(full + ".purpose"); } catch { /* best effort */ }
            try { if (File.Exists(full + ".meta.json")) File.Delete(full + ".meta.json"); } catch { /* best effort */ }
            throw;
        }
    }

    public async Task<MediaFileMetadata?> ReadMetadataAsync(string key, CancellationToken ct = default)
    {
        var full = ResolveFullPath(key) + ".meta.json";
        try
        {
            if (!File.Exists(full)) return null;
            // Bounded: a sidecar is a few hundred bytes; anything
            // huge is foreign/corrupt and reads as legacy (null).
            var info = new FileInfo(full);
            if (info.Length is <= 0 or > 64 * 1024) return null;
            return MediaFileMetadata.TryParse(await File.ReadAllBytesAsync(full, ct));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task WriteMetadataAsync(string key, MediaFileMetadata metadata,
        CancellationToken ct = default)
    {
        var full = ResolveFullPath(key);
        await WriteAtomicallyAsync(full + ".meta.json", metadata.ToJsonBytes(), ct);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
        => Task.FromResult(File.Exists(ResolveFullPath(key)));

    public async Task<MediaFileStat?> StatAsync(string key, CancellationToken ct = default)
    {
        var full = ResolveFullPath(key);
        var info = new FileInfo(full);
        if (!info.Exists) return null;
        // Magic bytes from the header only — serving/ETag never
        // reads the whole original.
        var header = new byte[12];
        int read;
        try
        {
            await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 4096, useAsync: true);
            read = await stream.ReadAsync(header.AsMemory(0, header.Length), ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Vanish race (concurrent delete between the existence
            // check and the open): missing, i.e. 404 at the
            // endpoint — never a 500.
            return null;
        }
        var kind = MediaFileValidator.Detect(header.AsSpan(0, read));
        return kind is { } k
            ? new MediaFileStat(info.Length, MediaFileValidator.ContentTypeOf(k),
                info.LastWriteTimeUtc)
            : null;
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        var full = ResolveFullPath(key);
        if (!File.Exists(full)) return Task.FromResult<Stream?>(null);
        try
        {
            Stream stream = new FileStream(full, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 81920, useAsync: true);
            return Task.FromResult<Stream?>(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Vanish race: deleted between check and open -> null
            // (404), never a 500.
            return Task.FromResult<Stream?>(null);
        }
    }

    private static async Task WriteAtomicallyAsync(string fullPath, byte[] content, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        var temp = Path.Combine(directory, $".tmp-{Guid.NewGuid():N}");
        try
        {
            // 0640 from CREATION (review R1-07a): the temp file holds the
            // same bytes as the target (payment proofs included), so it
            // must never exist world-readable under the default umask
            // while it is being written. RestrictFile after the write
            // stays as belt-and-braces.
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 81920,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.GroupRead;
            await using (var stream = new FileStream(temp, streamOptions))
            {
                await stream.WriteAsync(content, ct);
                await stream.FlushAsync(ct);
            }
            RestrictFile(temp);
            File.Move(temp, fullPath, overwrite: true);
        }
        finally
        {
            // No temp litter on failure/cancellation; after a successful
            // move the temp path no longer exists.
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void CreateDirectoryRestricted(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute); }
            catch (UnauthorizedAccessException) { /* pre-existing shared root: leave its mode alone */ }
            catch (IOException) { /* best-effort hardening, never fail an upload over it */ }
        }
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead); }
            catch (UnauthorizedAccessException) { /* best-effort hardening */ }
            catch (IOException) { /* best-effort hardening */ }
        }
    }

    public async Task<string?> ReadPurposeAsync(string key, CancellationToken ct = default)
    {
        var full = ResolveFullPath(key) + ".purpose";
        try
        {
            if (!File.Exists(full)) return null;
            var purpose = (await File.ReadAllTextAsync(full, ct)).Trim();
            return purpose.Length == 0 ? null : purpose;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Vanished/unreadable sidecar reads as unknown purpose:
            // private by default at every reader, never a 500 and
            // never accidentally public.
            return null;
        }
    }

    public async Task<(byte[] Content, string ContentType)?> ReadAsync(string key, CancellationToken ct = default)
    {
        var full = ResolveFullPath(key);
        if (!File.Exists(full)) return null;
        byte[] content;
        try { content = await File.ReadAllBytesAsync(full, ct); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // vanish race -> missing, never a 500
        }
        // The content type is re-derived from the stored bytes' magic numbers,
        // never from the extension or a stored claim — a renamed file cannot
        // change what it is served as.
        var kind = MediaFileValidator.Detect(content);
        return kind is { } k ? (content, MediaFileValidator.ContentTypeOf(k)) : null;
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
        => await DeleteWithResultAsync(key, ct);

    public Task<MediaDeleteResult> DeleteWithResultAsync(string key,
        CancellationToken ct = default)
    {
        // Content FIRST; ".purpose"/".meta.json" are removed only
        // once the content is actually gone (review M3). Removing
        // sidecars first would strand a kept file as an
        // unknown-purpose legacy file — private by default, but
        // misclassified in the library and stripped of its display
        // name. Each leg is reported exactly, so a partial failure
        // (locked file, permission) is answered accurately by the
        // caller instead of masquerading as a clean delete.
        // Already-absent counts as removed (idempotent retries).
        var full = ResolveFullPath(key);
        static bool Remove(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                // A directory squatting at the content path is NOT
                // removed (File.Exists is false for directories) —
                // report it kept so sidecars stay with it.
                return !File.Exists(path) && !Directory.Exists(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        var contentRemoved = Remove(full);
        if (!contentRemoved)
            return Task.FromResult(new MediaDeleteResult(false, false, false));
        return Task.FromResult(new MediaDeleteResult(
            true, Remove(full + ".purpose"), Remove(full + ".meta.json")));
    }

    public Task<long?> GetTenantUsageBytesAsync(string tenantScope, CancellationToken ct = default)
    {
        // Scope shape is the server-generated 32-hex folder; anything
        // else is unknown usage, never a path outside the root.
        if (tenantScope.Length != 32 || !tenantScope.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return Task.FromResult<long?>(null);
        var directory = Path.Combine(_root, tenantScope);
        try
        {
            return Task.FromResult<long?>(Directory.Exists(directory) ? DirectoryBytes(directory) : 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Quota edge: unreadable storage is UNKNOWN usage (503 at
            // the endpoint), never a 500 and never a guessed zero.
            return Task.FromResult<long?>(null);
        }
    }

    public async Task<IReadOnlyList<MediaStoredFile>?> ListTenantFilesAsync(
        string tenantScope, CancellationToken ct = default)
    {
        if (tenantScope.Length != 32 || !tenantScope.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return null;
        var directory = Path.Combine(_root, tenantScope);
        if (!Directory.Exists(directory)) return Array.Empty<MediaStoredFile>();
        try
        {
            var originals = new Dictionary<string, (long Size, DateTime Modified)>(StringComparer.Ordinal);
            var variants = new Dictionary<string, (string Stem, long Size, DateTime Modified)>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".purpose", StringComparison.Ordinal)
                    || name.EndsWith(".meta.json", StringComparison.Ordinal)
                    || name.StartsWith(".tmp-", StringComparison.Ordinal)) continue;
                long length;
                DateTime modified;
                try
                {
                    var info = new FileInfo(file);
                    length = info.Length;
                    modified = info.LastWriteTimeUtc;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Vanished/unreadable mid-scan (a concurrent
                    // delete): skip that file, never fail the whole
                    // library over one racing removal.
                    continue;
                }
                if (MediaImageVariants.TryParseVariant(name, out var stem, out _))
                {
                    variants[name] = (stem, length, modified);
                    continue;
                }
                originals[name] = (length, modified);
            }
            // A dotless or leading-dot stray file in the scope (media
            // review: list answered 500) has no extension to strip —
            // its stem is its whole name. It lists as an unknown-type
            // original (the client drops non-media shapes) instead of
            // crashing the library for every real picture.
            static string StemOf(string name)
            {
                var dot = name.LastIndexOf('.');
                return dot > 0 ? name[..dot] : name;
            }
            var originalStems = originals.Keys
                .Select(StemOf).ToHashSet(StringComparer.Ordinal);
            var result = new List<MediaStoredFile>();
            foreach (var (name, (size, modified)) in originals)
            {
                var stem = StemOf(name);
                var purpose = await ReadPurposeAsync($"{tenantScope}/{name}", ct);
                result.Add(new MediaStoredFile(name,
                    size + variants.Values.Where(v => v.Stem == stem).Sum(v => v.Size), purpose,
                    ContentTypeForExtension(name), modified,
                    await ReadMetadataAsync($"{tenantScope}/{name}", ct)));
            }
            // Variant-only orphans (original removed out of band) stay
            // discoverable/deletable under their own name and size.
            foreach (var (name, (stem, size, modified)) in variants)
            {
                if (originalStems.Contains(stem)) continue;
                result.Add(new MediaStoredFile(name, size,
                    await ReadPurposeAsync($"{tenantScope}/{name}", ct),
                    "image/webp", modified));
            }
            return result.OrderByDescending(x => x.ModifiedAtUtc).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ContentTypeForExtension(string fileName)
        => Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            _ => "application/octet-stream",
        };

    public Task<MediaRootUsage?> GetRootUsageAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_root))
            return Task.FromResult<MediaRootUsage?>(new MediaRootUsage(0, 0, 0,
                Tenants: Array.Empty<MediaTenantRootUsage>()));
        try
        {
            long total = 0, largest = 0, publicBytes = 0, privateBytes = 0;
            var fileCount = 0;
            var tenants = new List<MediaTenantRootUsage>();
            foreach (var directory in Directory.EnumerateDirectories(_root))
            {
                var scope = Path.GetFileName(directory);
                long used = 0, tenantPublic = 0, tenantPrivate = 0;
                var tenantFiles = 0;
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".purpose", StringComparison.Ordinal)
                        || name.EndsWith(".meta.json", StringComparison.Ordinal)
                        || name.StartsWith(".tmp-", StringComparison.Ordinal)) continue;
                    long length;
                    try { length = new FileInfo(file).Length; }
                    catch (IOException) { continue; /* vanished mid-scan */ }
                    used += length;
                    // Public/private split by the authoritative
                    // ".purpose" sidecar; unknown/legacy is private,
                    // exactly as serving treats it. Variants carry
                    // their own sidecar, so they split correctly.
                    string? purpose = null;
                    try
                    {
                        var sidecar = file + ".purpose";
                        if (File.Exists(sidecar))
                            purpose = File.ReadAllText(sidecar).Trim();
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        purpose = null;
                    }
                    if (MediaFileValidator.IsPublicPurpose(purpose)) tenantPublic += length;
                    else tenantPrivate += length;
                    if (!MediaImageVariants.TryParseVariant(name, out _, out _))
                        tenantFiles++;
                }
                total += used;
                largest = Math.Max(largest, used);
                publicBytes += tenantPublic;
                privateBytes += tenantPrivate;
                fileCount += tenantFiles;
                tenants.Add(new MediaTenantRootUsage(scope, used,
                    tenantPublic, tenantPrivate, tenantFiles));
            }
            return Task.FromResult<MediaRootUsage?>(new MediaRootUsage(
                total, tenants.Count, largest, publicBytes, privateBytes,
                fileCount, tenants));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Unknown root usage stays unknown (null) — never a
            // guessed zero on the platform health surface.
            return Task.FromResult<MediaRootUsage?>(null);
        }
    }

    private static long DirectoryBytes(string directory)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(file);
            // Sidecars are bookkeeping, temp files are in-flight writes;
            // neither is tenant media the quota governs.
            if (name.EndsWith(".purpose", StringComparison.Ordinal)
                || name.EndsWith(".meta.json", StringComparison.Ordinal)
                || name.StartsWith(".tmp-", StringComparison.Ordinal)) continue;
            try { total += new FileInfo(file).Length; }
            catch (IOException) { /* vanished mid-scan (delete): counts as gone */ }
        }
        return total;
    }

    /// <summary>
    /// Resolves a storage key to a full path and guarantees the result stays
    /// under the storage root: any traversal ("..", rooted paths, separators
    /// beyond the one scope separator) is refused, so a crafted URL can never
    /// read outside the media root.
    /// </summary>
    private string ResolveFullPath(string key)
    {
        var full = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Media key escapes the storage root.");
        return full;
    }
}

/// <summary>The file kinds the upload surface can store, identified by magic bytes only.</summary>
public enum MediaKind { Jpeg, Png, WebP, Pdf }

/// <summary>The outcome of validating one upload: either the detected kind or one canonical refusal.</summary>
public sealed record MediaValidation(MediaKind? Kind, string? ErrorCode, string? ErrorMessage, int StatusCode)
{
    public bool IsValid => Kind is not null;
    public static MediaValidation Ok(MediaKind kind) => new(kind, null, null, StatusCodes.Status200OK);
    public static MediaValidation Fail(string code, string message, int status = StatusCodes.Status400BadRequest)
        => new(null, code, message, status);
}

/// <summary>
/// Pure upload validation (D-1xx): purpose vocabulary, size ceiling and —
/// the load-bearing rule — MAGIC-BYTE verification. The stored/served type is
/// whatever the bytes actually are; a claimed Content-Type or file extension
/// that disagrees with the bytes is rejected, so a renamed executable or HTML
/// file can never be stored and later served as an image. SVG is REJECTED
/// entirely for every purpose: SVG is XML that can carry script, and serving
/// tenant-supplied SVG same-origin would be a stored-XSS vector — raster
/// formats only. Kept static and dependency-free so it is unit-testable
/// without a host or a database.
/// </summary>
public static class MediaFileValidator
{
    public const string PurposeStoreLogo = "store-logo";
    public const string PurposeStoreCover = "store-cover";
    public const string PurposeMenuItem = "menu-item";
    public const string PurposePaymentProof = "payment-proof";

    private static readonly string[] Purposes =
        { PurposeStoreLogo, PurposeStoreCover, PurposeMenuItem, PurposePaymentProof };

    public static bool IsKnownPurpose(string? purpose)
        => purpose is not null && Purposes.Contains(purpose, StringComparer.Ordinal);

    /// <summary>Review R3 (H-1): only these purposes are public storefront
    /// content. Everything else — payment-proof, unknown, or a legacy file
    /// with no purpose sidecar — is PRIVATE by default: legacy image
    /// payment proofs (bank-transfer screenshots uploaded before sidecars
    /// existed) must not remain anonymous capability URLs. Legacy public
    /// images regain public serving when their sidecar is backfilled
    /// (scripts/backfill-media-purpose-sidecars.sh) or re-uploaded.</summary>
    public static bool IsPublicPurpose(string? purpose)
        => purpose is PurposeStoreLogo or PurposeStoreCover or PurposeMenuItem;

    /// <summary>The fresh permission an upload for this purpose requires
    /// (audit C-A01/E-01): the same permission as the write that will
    /// reference the uploaded URL. Null for an unknown purpose, which the
    /// validator refuses before anything is stored.</summary>
    public static string? RequiredPermissionForPurpose(string? purpose) => purpose switch
    {
        PurposeStoreLogo or PurposeStoreCover => "store.manage",
        PurposeMenuItem => "catalog.manage",
        PurposePaymentProof => "subscription.payments.submit",
        _ => null,
    };

    /// <summary>Identifies the real type from the leading bytes, or null when they match nothing servable.</summary>
    public static MediaKind? Detect(ReadOnlySpan<byte> content)
    {
        // JPEG: FF D8 FF
        if (content.Length >= 3 && content[0] == 0xFF && content[1] == 0xD8 && content[2] == 0xFF)
            return MediaKind.Jpeg;
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (content.Length >= 8 && content[0] == 0x89 && content[1] == 0x50 && content[2] == 0x4E && content[3] == 0x47
            && content[4] == 0x0D && content[5] == 0x0A && content[6] == 0x1A && content[7] == 0x0A)
            return MediaKind.Png;
        // WebP: "RIFF" .... "WEBP"
        if (content.Length >= 12 && content[0] == (byte)'R' && content[1] == (byte)'I' && content[2] == (byte)'F'
            && content[3] == (byte)'F' && content[8] == (byte)'W' && content[9] == (byte)'E'
            && content[10] == (byte)'B' && content[11] == (byte)'P')
            return MediaKind.WebP;
        // PDF: "%PDF-"
        if (content.Length >= 5 && content[0] == (byte)'%' && content[1] == (byte)'P' && content[2] == (byte)'D'
            && content[3] == (byte)'F' && content[4] == (byte)'-')
            return MediaKind.Pdf;
        return null;
    }

    public static string ContentTypeOf(MediaKind kind) => kind switch
    {
        MediaKind.Jpeg => "image/jpeg",
        MediaKind.Png => "image/png",
        MediaKind.WebP => "image/webp",
        MediaKind.Pdf => "application/pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string ExtensionOf(MediaKind kind) => kind switch
    {
        MediaKind.Jpeg => ".jpg",
        MediaKind.Png => ".png",
        MediaKind.WebP => ".webp",
        MediaKind.Pdf => ".pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Whether a detected kind may be stored for a purpose: images everywhere; PDF only as payment proof.</summary>
    public static bool IsAllowedFor(MediaKind kind, string purpose)
        => kind != MediaKind.Pdf || purpose == PurposePaymentProof;

    /// <summary>
    /// Validates one upload end to end. <paramref name="claimedContentType"/> is
    /// the multipart part's declared type: when present it must agree with the
    /// detected magic-byte type (a mismatch is a refusal, never a silent
    /// re-label). An SVG claim is refused with its own message so the reason
    /// is on record at the point of refusal.
    /// </summary>
    public static MediaValidation Validate(string? purpose, string? claimedContentType, ReadOnlySpan<byte> content, long maxBytes)
    {
        if (!IsKnownPurpose(purpose))
            return MediaValidation.Fail("media.invalid_purpose",
                "Purpose must be one of: store-logo, store-cover, menu-item, payment-proof.");
        if (content.Length == 0)
            return MediaValidation.Fail("media.empty_file", "The file is empty.");
        if (content.Length > maxBytes)
            return MediaValidation.Fail("media.file_too_large",
                $"The file exceeds the {maxBytes} byte limit.", StatusCodes.Status413PayloadTooLarge);
        if (string.Equals(claimedContentType?.Trim(), "image/svg+xml", StringComparison.OrdinalIgnoreCase))
            return MediaValidation.Fail("media.svg_not_allowed",
                "SVG files are not accepted; please upload a JPG, PNG or WebP image.");
        var kind = Detect(content);
        if (kind is null)
            return MediaValidation.Fail("media.unsupported_type",
                "Only JPG, PNG and WebP images are accepted (PDF also for payment proof).");
        if (!IsAllowedFor(kind.Value, purpose!))
            return MediaValidation.Fail("media.unsupported_type",
                "PDF files are accepted only as payment proof.");
        if (!string.IsNullOrWhiteSpace(claimedContentType)
            && !string.Equals(claimedContentType.Trim(), ContentTypeOf(kind.Value), StringComparison.OrdinalIgnoreCase)
            && !(kind.Value == MediaKind.Jpeg && string.Equals(claimedContentType.Trim(), "image/jpg", StringComparison.OrdinalIgnoreCase)))
            return MediaValidation.Fail("media.type_mismatch",
                "The file content does not match its declared type.");
        return MediaValidation.Ok(kind.Value);
    }
}
