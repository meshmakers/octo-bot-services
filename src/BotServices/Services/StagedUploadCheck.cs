using Meshmakers.Octo.Backend.Jobs.Services;

namespace Meshmakers.Octo.Backend.BotServices.Services;

/// <summary>What is wrong with an upload a restore or archive import should read (AB#8447).</summary>
public enum StagedUploadProblem
{
    /// <summary>The upload is usable.</summary>
    None,

    /// <summary>No upload with this id exists for the tenant (also: it belongs to another tenant).</summary>
    NotFound,

    /// <summary>The tus upload exists but is not complete.</summary>
    Incomplete,

    /// <summary>The upload is empty (0 bytes).</summary>
    Empty,

    /// <summary>
    ///     The upload was created for another flow: a CK/RT model upload (metadata <c>fileName</c> only, AB#10950) read
    ///     as restore or archive import input. Answered like <see cref="NotFound" /> (no oracle for other flows' ids).
    /// </summary>
    WrongPurpose,

    /// <summary>The upload is larger than the consuming flow accepts (AB#10950: REST parity of the model imports).</summary>
    TooLarge
}

/// <summary>Which flow reads an upload (AB#10950).</summary>
public enum StagedUploadPurpose
{
    /// <summary>
    ///     A CK or RT model import (<c>ImportCk-1</c>, <c>ImportRt-1</c>). Every upload of the tenant qualifies; callers
    ///     with <c>DataModelManagement</c> but without <c>TenantManagement</c> can only create such uploads.
    /// </summary>
    ModelImport,

    /// <summary>
    ///     A restore or an archive data import (tenant data, <c>TenantManagement</c>). An upload created for a model import
    ///     only (tus metadata without <c>databaseName</c> and <c>archiveRtId</c>) does not qualify, so a caller with only
    ///     <c>DataModelManagement</c> cannot plant restore input.
    /// </summary>
    TenantData
}

/// <summary>
///     Checks that an upload is usable for a tenant and not empty, without copying it (AB#8736: the job does that, on
///     whichever replica runs it): a staged file in the artifact store (<c>restore-staging/&lt;tenant&gt;/&lt;id&gt;</c>,
///     AB#5561), else a complete tus upload in the shared store, else a file on the local disk received before AB#8736.
///     The store key carries the tenant like the local directory does, so a foreign id is <see cref="StagedUploadProblem.NotFound" />
///     either way (AB#5060: "no such upload" and "another tenant's upload" are not told apart). Shared by the REST job
///     endpoints and the async methods of AB#8447.
/// </summary>
public static class StagedUploadCheck
{
    /// <summary>
    ///     Checks the upload <paramref name="tusFileId" /> of <paramref name="tenantId" /> for <paramref name="purpose" />,
    ///     and that it holds at most <paramref name="maxBytes" /> bytes, without copying it.
    /// </summary>
    public static async Task<StagedUploadProblem> CheckAsync(ISharedUploadStore sharedUploads,
        IBackupFileStorageService backupFileStorage, string tenantId, string tusFileId, StagedUploadPurpose purpose,
        CancellationToken ct, long maxBytes = long.MaxValue)
    {
        var staged = await sharedUploads.FindStagedAsync(tenantId, tusFileId, ct);
        long size;
        if (staged != null)
        {
            size = staged.Value.Size;
        }
        else if (await sharedUploads.GetAsync(tenantId, tusFileId, ct) is { } upload)
        {
            if (purpose == StagedUploadPurpose.TenantData && !UploadPurposeMetadata.IsTenantDataUpload(upload.Metadata))
            {
                return StagedUploadProblem.WrongPurpose;
            }

            if (!await sharedUploads.IsCompleteAsync(tenantId, tusFileId, ct))
            {
                return StagedUploadProblem.Incomplete;
            }

            size = upload.UploadLength;
        }
        else
        {
            string filePath;
            try
            {
                filePath = backupFileStorage.GetTusUploadFilePath(tenantId, tusFileId);
            }
            catch (ArgumentException)
            {
                return StagedUploadProblem.NotFound;
            }

            if (!File.Exists(filePath))
            {
                return StagedUploadProblem.NotFound;
            }

            size = new FileInfo(filePath).Length;
        }

        if (size == 0)
        {
            return StagedUploadProblem.Empty;
        }

        return size > maxBytes ? StagedUploadProblem.TooLarge : StagedUploadProblem.None;
    }
}
