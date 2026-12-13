namespace Meshmakers.Octo.Backend.Jobs.Services;

/// <summary>
///     The flow a tus upload was created for, read from its <c>Upload-Metadata</c> (AB#10950). The tus endpoint serves
///     the restore (<c>databaseName</c>), the archive data import (<c>archiveRtId</c>) and the CK/RT model import
///     (<c>fileName</c>).
/// </summary>
public static class UploadPurposeMetadata
{
    /// <summary>Metadata key of a restore upload.</summary>
    public const string DatabaseNameKey = "databaseName";

    /// <summary>Metadata key of an archive data import upload.</summary>
    public const string ArchiveRtIdKey = "archiveRtId";

    /// <summary>Metadata key of a CK/RT model import upload.</summary>
    public const string FileNameKey = "fileName";

    /// <summary>
    ///     The largest CK model file the import accepts: 30,000,000 bytes, the Kestrel request limit the REST
    ///     <c>ImportCk</c> runs under (decided 2026-12-13: REST parity).
    /// </summary>
    public const long CkImportMaxBytes = 30_000_000;

    /// <summary>
    ///     The largest RT model file the import accepts: 300,000,000 bytes, the <c>RequestSizeLimit</c> of the REST
    ///     <c>ImportRt</c> (decided 2026-12-13: REST parity). Also the largest model-only upload the tus endpoint creates.
    /// </summary>
    public const long RtImportMaxBytes = 300_000_000;

    /// <summary>Whether the keys name a tenant data flow (restore or archive data import).</summary>
    public static bool IsTenantDataUpload(IEnumerable<string> metadataKeys) =>
        metadataKeys.Any(k => string.Equals(k, DatabaseNameKey, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(k, ArchiveRtIdKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the raw tus <c>Upload-Metadata</c> names a tenant data flow (restore or archive data import).</summary>
    public static bool IsTenantDataUpload(string? rawMetadata) =>
        IsTenantDataUpload(MethodUploadCopy.ParseMetadata(rawMetadata).Keys);
}
