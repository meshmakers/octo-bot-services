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
}
