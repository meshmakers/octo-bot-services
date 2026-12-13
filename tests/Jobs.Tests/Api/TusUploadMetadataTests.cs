using Meshmakers.Octo.Backend.BotServices;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Api;

/// <summary>
///     AB#10950: the tus endpoint accepts the upload of a CK/RT model file for <c>ImportCk-1</c> / <c>ImportRt-1</c>
///     (metadata <c>fileName</c>), next to the restore and the archive data import. Found on the lane stack: the SDK's
///     model upload was refused with 400 before this.
/// </summary>
public class TusUploadMetadataTests
{
    [Test]
    [Arguments("databaseName")]
    [Arguments("archiveRtId")]
    [Arguments("fileName")]
    public async Task EachUploadFlow_IsAccepted(string key)
    {
        await Assert.That(TusUploadEndpoint.MissingPurposeError([key, "tenantId"])).IsNull();
    }

    [Test]
    public async Task ModelUploadOfTheSdk_IsAccepted()
    {
        // The metadata BotServicesClient.UploadModelFileWithTusAsync sends.
        await Assert.That(TusUploadEndpoint.MissingPurposeError(["tenantId", "fileName", "contentType"])).IsNull();
    }

    [Test]
    public async Task UploadWithoutAFlow_IsRefused()
    {
        var error = TusUploadEndpoint.MissingPurposeError(["tenantId", "contentType"]);

        await Assert.That(error).IsNotNull();
        await Assert.That(error!).Contains("fileName");
    }

    /// <summary>AB#10950: a DataModelManagement-only caller creates model uploads, never restore or archive uploads.</summary>
    [Test]
    [Arguments("databaseName")]
    [Arguments("archiveRtId")]
    public async Task TenantDataUpload_WithoutTenantManagement_IsForbidden_WithIt_IsAccepted(string key)
    {
        var refusal = TusUploadEndpoint.FlowRefusal([key, "fileName"], 10, mayUploadTenantData: false);

        await Assert.That(refusal).IsNotNull();
        await Assert.That(refusal!.Value.Status).IsEqualTo(System.Net.HttpStatusCode.Forbidden);
        await Assert.That(TusUploadEndpoint.FlowRefusal([key], 10, mayUploadTenantData: true)).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ModelUpload_IsAcceptedForEveryAdmittedCaller_UpToTheRtImportLimit(bool mayUploadTenantData)
    {
        await Assert.That(TusUploadEndpoint.FlowRefusal(["fileName", "tenantId"],
            Meshmakers.Octo.Backend.Jobs.Services.UploadPurposeMetadata.RtImportMaxBytes, mayUploadTenantData)).IsNull();

        var tooLarge = TusUploadEndpoint.FlowRefusal(["fileName"],
            Meshmakers.Octo.Backend.Jobs.Services.UploadPurposeMetadata.RtImportMaxBytes + 1, mayUploadTenantData);
        var deferred = TusUploadEndpoint.FlowRefusal(["fileName"], -1, mayUploadTenantData);

        await Assert.That(tooLarge!.Value.Status).IsEqualTo(System.Net.HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(deferred!.Value.Status).IsEqualTo(System.Net.HttpStatusCode.RequestEntityTooLarge);
    }
}
