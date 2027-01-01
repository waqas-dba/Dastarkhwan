using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dastarkhwan.Web.Media;

/// <summary>
/// The ".meta.json" sidecar stored beside every new media original
/// ("{guid}.{ext}.meta.json"): display name, descriptive purpose,
/// pixel dimensions and upload time. It is DISPLAY bookkeeping only —
/// the ".purpose" sidecar remains authoritative for serving/privacy,
/// and a missing or malformed ".meta.json" (legacy files, partial
/// writes, hand edits) never breaks listing/serving: readers fall
/// back to a computed tenant-prefixed display name. Written
/// atomically (temp file + rename, same discipline as the content
/// and ".purpose" writes) and included in backups automatically
/// because the backup archives the whole media directory.
/// </summary>
public sealed record MediaFileMetadata(
    string DisplayName,
    string DescriptivePurpose,
    int? Width,
    int? Height,
    // Null when the sidecar carries no (sane) upload time —
    // missing is reported as missing, never as year 1 or as the
    // file's modification time dressed up as an upload time.
    DateTime? UploadedAtUtc)
{
    /// <summary>Serializes to the sidecar JSON shape (camelCase,
    /// stable field names — backup/restore and future tooling read
    /// this file directly).</summary>
    public byte[] ToJsonBytes()
        => JsonSerializer.SerializeToUtf8Bytes(new SidecarJson(
            DisplayName, DescriptivePurpose, Width, Height, UploadedAtUtc));

    /// <summary>Tolerant parse: null for empty/malformed/foreign
    /// JSON, missing/unsafe display name, or an unknown descriptive
    /// purpose. The display name must match the generator's exact
    /// ASCII safe-filename shape (review M4) — a tampered sidecar
    /// carrying quotes, CR/LF, separators or Unicode reads as
    /// legacy, so it can never reach a Content-Disposition header
    /// or a list response; readers compute the fallback name (and
    /// additionally verify purpose-segment/extension coherence
    /// against the physical file). Dimensions/upload time are
    /// field-coherent: insane or missing values read null.
    /// Never throws — legacy safety depends on it.</summary>
    public static MediaFileMetadata? TryParse(ReadOnlySpan<byte> json)
    {
        if (json.IsEmpty) return null;
        try
        {
            var parsed = JsonSerializer.Deserialize<SidecarJson>(json);
            if (parsed is null
                || !MediaFileNameGenerator.IsSafeDisplayName(parsed.DisplayName)
                || !MediaFileNameGenerator.IsKnownDescriptivePurpose(parsed.DescriptivePurpose))
                return null;
            // Field coherence (review M4): dimensions are a pair
            // within the same caps uploads decode under — one
            // missing/insane leg nulls both, never a half-trusted
            // size. Upload time must be present and sane (not
            // year 1, not the future); missing/insane reads null.
            var dimensionsSane = parsed.Width is > 0 and <= MediaImageVariants.MaxDimension
                && parsed.Height is > 0 and <= MediaImageVariants.MaxDimension
                && (long)parsed.Width.Value * parsed.Height.Value
                    <= MediaImageVariants.MaxPixels;
            DateTime? uploadedAtUtc = null;
            if (parsed.UploadedAtUtc is { } uploaded
                && uploaded.Year >= 2000
                && uploaded <= DateTime.UtcNow.AddDays(1))
                uploadedAtUtc = uploaded.Kind == DateTimeKind.Utc
                    ? uploaded
                    : DateTime.SpecifyKind(uploaded, DateTimeKind.Utc);
            return new MediaFileMetadata(
                parsed.DisplayName!,
                parsed.DescriptivePurpose!,
                dimensionsSane ? parsed.Width : null,
                dimensionsSane ? parsed.Height : null,
                uploadedAtUtc);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException
            or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record SidecarJson(
        [property: JsonPropertyName("displayName")] string? DisplayName,
        [property: JsonPropertyName("descriptivePurpose")] string? DescriptivePurpose,
        [property: JsonPropertyName("width")] int? Width,
        [property: JsonPropertyName("height")] int? Height,
        [property: JsonPropertyName("uploadedAtUtc")] DateTime? UploadedAtUtc);
}
