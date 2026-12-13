using System.Text;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.ArtifactStorage;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.Jobs.Services;

/// <summary>
///     Copies a completed tus upload of a tenant into the tenant's distributed cache, for the import methods of
///     <c>System.Bot/TenantRepository</c> (AB#10950): the import jobs read their file from the cache, as for the REST
///     endpoints, so the method path queues the same job types. The upload is read where the tus endpoint put it: a staged
///     file in the artifact store, the parts of a shared upload (AB#8736), or the local tus file of an older replica.
/// </summary>
public sealed class MethodUploadCopy(
    ISharedUploadStore sharedUploads,
    IBotArtifactStorage artifactStorage,
    IBackupFileStorageService backupFileStorage,
    IDistributedCacheService distributedCache,
    ILogger<MethodUploadCopy> logger)
{
    /// <summary>How long a copied upload stays in the cache (as the REST endpoints' cache entries).</summary>
    public static readonly TimeSpan CacheExpiry = TimeSpan.FromHours(1);

    /// <summary>
    ///     The file name and content type the client sent in the tus metadata (<c>filename</c>, <c>filetype</c> or
    ///     <c>contentType</c>); <c>null</c> members when the upload has none or is not a shared upload.
    /// </summary>
    public async Task<(string? FileName, string? ContentType)> ReadMetadataAsync(string tenantId, string tusFileId,
        CancellationToken cancellationToken)
    {
        var upload = await sharedUploads.GetAsync(tenantId, tusFileId, cancellationToken);
        if (upload == null)
        {
            return (null, null);
        }

        var metadata = ParseMetadata(upload.Metadata);
        metadata.TryGetValue("filename", out var fileName);
        if (!metadata.TryGetValue("filetype", out var contentType))
        {
            metadata.TryGetValue("contentType", out contentType);
        }

        return (fileName, contentType);
    }

    /// <summary>
    ///     Copies the upload into the tenant's distributed cache and returns the cache key, or <c>null</c> when the upload
    ///     is gone (expired, deleted, never complete). The upload itself is left in place; see
    ///     <see cref="DeleteUploadAsync" />.
    /// </summary>
    public async Task<string?> CopyToCacheAsync(string tenantId, string tusFileId, string contentType, string fileName,
        CancellationToken cancellationToken)
    {
        string? scratchPath = null;
        try
        {
            string sourcePath;
            var staged = await sharedUploads.FindStagedAsync(tenantId, tusFileId, cancellationToken);
            if (staged != null)
            {
                scratchPath = artifactStorage.CreateScratchFilePath(".method-import");
                if (!await artifactStorage.TryWritePlainToFileAsync(ArtifactCategories.RestoreStaging, tenantId,
                        staged.Value.FileName, scratchPath, cancellationToken))
                {
                    return null;
                }

                sourcePath = scratchPath;
            }
            else if (await sharedUploads.IsCompleteAsync(tenantId, tusFileId, cancellationToken))
            {
                scratchPath = artifactStorage.CreateScratchFilePath(".method-import");
                await using (var scratch = OwnerOnlyFiles.CreateNew(scratchPath))
                {
                    if (!await sharedUploads.TryCopyCompleteUploadAsync(tenantId, tusFileId, scratch,
                            cancellationToken))
                    {
                        return null;
                    }
                }

                sourcePath = scratchPath;
            }
            else if (ResolveLocalUpload(tenantId, tusFileId) is { } localPath && File.Exists(localPath))
            {
                sourcePath = localPath;
            }
            else
            {
                return null;
            }

            await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length == 0)
            {
                return null;
            }

            var key = await distributedCache.CreateStreamAsync(tenantId, source, contentType, fileName, CacheExpiry);
            logger.LogInformation(
                "Upload '{UploadId}' of tenant '{TenantId}' ({Size} bytes) copied into the cache for a method import",
                tusFileId, tenantId, source.Length);
            return key;
        }
        finally
        {
            artifactStorage.DeleteScratchFile(scratchPath);
        }
    }

    /// <summary>Deletes the upload (staged file, parts and description, or the local tus file); failures only log.</summary>
    public async Task DeleteUploadAsync(string tenantId, string tusFileId)
    {
        try
        {
            var staged = await sharedUploads.FindStagedAsync(tenantId, tusFileId);
            if (staged != null)
            {
                await artifactStorage.DeleteAsync(ArtifactCategories.RestoreStaging, tenantId, staged.Value.FileName);
            }

            await sharedUploads.DeleteAsync(tenantId, tusFileId);
            if (ResolveLocalUpload(tenantId, tusFileId) is { } localPath && File.Exists(localPath))
            {
                File.Delete(localPath);
            }
        }
        catch (Exception e)
        {
            // It expires with the retention of the category.
            logger.LogWarning(e, "Could not delete upload '{UploadId}' of tenant '{TenantId}'", tusFileId, tenantId);
        }
    }

    /// <summary>
    ///     Parses tus <c>Upload-Metadata</c> (<c>key base64,key2 base64</c>); unreadable pairs are skipped. Keys compare
    ///     case-insensitively.
    /// </summary>
    internal static Dictionary<string, string> ParseMetadata(string? metadata)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(metadata))
        {
            return result;
        }

        foreach (var pair in metadata.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0)
            {
                continue;
            }

            try
            {
                result[parts[0]] = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
            }
            catch (FormatException)
            {
                // not base64: skipped
            }
        }

        return result;
    }

    private string? ResolveLocalUpload(string tenantId, string tusFileId)
    {
        if (string.IsNullOrWhiteSpace(tusFileId) || tusFileId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            tusFileId.Contains(Path.DirectorySeparatorChar) || tusFileId.Contains(Path.AltDirectorySeparatorChar) ||
            tusFileId is "." or "..")
        {
            return null;
        }

        try
        {
            return backupFileStorage.GetTusUploadFilePath(tenantId, tusFileId);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
