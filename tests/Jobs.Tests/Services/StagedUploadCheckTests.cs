using Meshmakers.Octo.Backend.BotServices.Services;
using Meshmakers.Octo.Backend.Jobs.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Services;

/// <summary>
///     AB#8447 review: the upload check of the REST job routes and the async restore/import methods never looks outside the
///     calling tenant's upload directory — an id that walks into another tenant's directory is "not found", even when the
///     file exists there.
/// </summary>
public class StagedUploadCheckTests
{
    [Test]
    public async Task UploadIdWalkingIntoAnotherTenant_IsNotFound()
    {
        var root = Directory.CreateTempSubdirectory("l2ab8447-tus-");
        try
        {
            var storage = new BackupFileStorageService(Path.Combine(root.FullName, "tus"), Path.Combine(root.FullName, "dumps"),
                NullLogger<BackupFileStorageService>.Instance);
            var foreign = storage.GetTusUploadFilePath("tenant-b", "abc.tus-info");
            Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
            await File.WriteAllTextAsync(foreign, "not empty");
            var store = Substitute.For<ISharedUploadStore>();

            var traversal = await StagedUploadCheck.CheckAsync(store, storage, "tenant-a", "../tenant-b/abc.tus-info",
                StagedUploadPurpose.TenantData, CancellationToken.None);
            var own = await StagedUploadCheck.CheckAsync(store, storage, "tenant-b", "abc.tus-info",
                StagedUploadPurpose.TenantData, CancellationToken.None);

            await Assert.That(traversal).IsEqualTo(StagedUploadProblem.NotFound);
            await Assert.That(own).IsEqualTo(StagedUploadProblem.None);
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static string B64(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));

    private static ISharedUploadStore StoreWith(string metadata, long length)
    {
        var store = Substitute.For<ISharedUploadStore>();
        store.FindStagedAsync("tenant-a", "u1", Arg.Any<CancellationToken>())
            .Returns(((string FileName, long Size)?)null);
        store.GetAsync("tenant-a", "u1", Arg.Any<CancellationToken>()).Returns(new SharedUpload("u1", length, metadata));
        store.IsCompleteAsync("tenant-a", "u1", Arg.Any<CancellationToken>()).Returns(true);
        return store;
    }

    /// <summary>
    ///     AB#10950: a model upload (metadata fileName only, which a DataModelManagement-only caller may create) is no
    ///     restore or archive import input; the model import reads it.
    /// </summary>
    [Test]
    public async Task ModelOnlyUpload_IsRefusedAsTenantData_AndAcceptedAsModelImport()
    {
        var store = StoreWith($"fileName {B64("model.yaml")},tenantId {B64("tenant-a")}", 10);
        var backup = Substitute.For<IBackupFileStorageService>();

        await Assert.That(await StagedUploadCheck.CheckAsync(store, backup, "tenant-a", "u1",
            StagedUploadPurpose.TenantData, CancellationToken.None)).IsEqualTo(StagedUploadProblem.WrongPurpose);
        await Assert.That(await StagedUploadCheck.CheckAsync(store, backup, "tenant-a", "u1",
            StagedUploadPurpose.ModelImport, CancellationToken.None)).IsEqualTo(StagedUploadProblem.None);
    }

    [Test]
    [Arguments("databaseName")]
    [Arguments("archiveRtId")]
    public async Task TenantDataUpload_IsAcceptedAsTenantData(string key)
    {
        var store = StoreWith($"{key} {B64("x")},filename {B64("dump.tar.gz")}", 10);

        await Assert.That(await StagedUploadCheck.CheckAsync(store, Substitute.For<IBackupFileStorageService>(),
            "tenant-a", "u1", StagedUploadPurpose.TenantData, CancellationToken.None)).IsEqualTo(StagedUploadProblem.None);
    }

    /// <summary>AB#10950 (criterion 4, REST parity): the size is checked before anything is copied.</summary>
    [Test]
    public async Task UploadAboveTheLimit_IsTooLarge_AtTheLimit_IsAccepted()
    {
        var backup = Substitute.For<IBackupFileStorageService>();
        var atLimit = StoreWith($"fileName {B64("m.zip")}", UploadPurposeMetadata.CkImportMaxBytes);
        var above = StoreWith($"fileName {B64("m.zip")}", UploadPurposeMetadata.CkImportMaxBytes + 1);

        await Assert.That(await StagedUploadCheck.CheckAsync(atLimit, backup, "tenant-a", "u1",
                StagedUploadPurpose.ModelImport, CancellationToken.None, UploadPurposeMetadata.CkImportMaxBytes))
            .IsEqualTo(StagedUploadProblem.None);
        await Assert.That(await StagedUploadCheck.CheckAsync(above, backup, "tenant-a", "u1",
                StagedUploadPurpose.ModelImport, CancellationToken.None, UploadPurposeMetadata.CkImportMaxBytes))
            .IsEqualTo(StagedUploadProblem.TooLarge);
    }
}
