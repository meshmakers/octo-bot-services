using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.Jobs.Tests.CkModels;

/// <summary>
///     AB#8593 (Feature AB#5697 F4.3): System.Bot 3.6.0 is the first ckLanguage 2 release of the model and a MINOR
///     against the published 3.5.0. The tests read the compiled model the service embeds (the one it imports into every
///     tenant) and guard the three properties the Minor depends on.
/// </summary>
public class SystemBotCkLanguage2Tests
{
    private static async Task<CkCompiledModelRoot> LoadEmbeddedSystemBotAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRuntimeEngine();
        services.AddCkModelSystemBotV3();
        await using var provider = services.BuildServiceProvider();

        var embedded = provider.GetServices<ICkEmbeddedModel>().Single(m => m.ModelId.Name == "System.Bot");
        var operationResult = new OperationResult();
        var root = await embedded.GetCompiledModelRootAsync(operationResult);
        await Assert.That(operationResult.HasErrors).IsFalse();
        return root;
    }

    /// <summary>
    ///     The System model the engine packages of this build ship (AddCkModelSystemV2), the same System the CK compile of
    ///     System.Bot resolves against: the compiled model stamps the highest minEngineVersion of itself and that dependency.
    /// </summary>
    private static async Task<CkCompiledModelRoot> LoadEmbeddedSystemAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRuntimeEngine();
        services.AddCkModelSystemV2();
        await using var provider = services.BuildServiceProvider();

        var embedded = provider.GetServices<ICkEmbeddedModel>().Single(m => m.ModelId.Name == "System");
        var operationResult = new OperationResult();
        var root = await embedded.GetCompiledModelRootAsync(operationResult);
        await Assert.That(operationResult.HasErrors).IsFalse();
        return root;
    }

    [Test]
    public async Task EmbeddedModel_IsSystemBot_3_11_0_OnCkLanguage2_WithTheCkV2MinEngineVersion()
    {
        var root = await LoadEmbeddedSystemBotAsync();

        // 3.7.0 (AB#8445) adds TenantRepository.Dump-1, 3.8.0 (AB#8447) Restore-1 and the archive data methods, 3.9.0
        // the ClearCacheRequired member of the restore result, 3.10.0 (AB#10950) ImportCk-1, ImportFromCatalog-1, ImportRt-1
        // and the extended restore result, 3.11.0 the index upgrade methods; still ckLanguage 2 within 3.x.
        await Assert.That(root.ModelId.ToString()).IsEqualTo("System.Bot-3.11.0");
        await Assert.That(root.CkLanguage).IsEqualTo(2);
        // A ckLanguage 2 model always carries a minEngineVersion, so an engine without CK v2 refuses it (message 126)
        // instead of reading it as a classic model; the compiler stamps it, the sources never set it.
        // The model's own minimum is pinned exactly: a higher value means every service below it can no longer import
        // System.Bot. 3.7.0 (AB#8445) raised it from 3.5.1 to 3.5.67: the async method declares execution.mode, which the
        // compiler stamps with the engine version that reads the field (AB#6925/AB#6926). 3.8.0 (AB#8447) adds methods
        // with the same fields and keeps it. 3.11.0 keeps it too: the index upgrade methods do not declare
        // allowParentTenantAdministration, which would raise it to 3.5.108. A further raise of the model's own minimum is
        // a deliberate rollout decision: an older engine cannot load a tenant that holds the model.
        var ownMinimum = CkEngineVersion.GetRequiredMinEngineVersion(root);
        await Assert.That(ownMinimum).IsEqualTo(CkEngineVersion.ExecutionModeMinEngineVersion);
        // The stamped value is the highest minimum of the model and its resolved System dependency (AB#10613): since
        // System 2.11.0 (AB#10583, writeAccess blocks) that is CkEngineVersion.WriteAccessMinEngineVersion, which asks nothing
        // of an engine beyond what System in the same tenant already asks. The expectation is derived from the System the
        // build resolved, so a deliberate raise of System's minimum does not break this test; the model's own minimum
        // above stays pinned.
        var system = await LoadEmbeddedSystemAsync();
        var resolvedSystem = (root.Dependencies ?? []).SingleOrDefault(d => d.Name == "System");
        await Assert.That(resolvedSystem).IsEqualTo(system.ModelId);
        await Assert.That(root.MinEngineVersion).IsNotNull();
        await Assert.That(root.MinEngineVersion)
            .IsEqualTo(CkEngineVersion.Max([ownMinimum, system.MinEngineVersion]));
    }

    /// <summary>
    ///     ckLanguage 2 changes the default of <c>derivable</c> from Any to Model (row T6 of ck-semver-rules.md). Without
    ///     the explicit <c>derivable: Any</c> every pre-existing type would be a MAJOR change (OCTO-CK200), and a model
    ///     deriving from it would stop compiling (message 113).
    /// </summary>
    [Test]
    public async Task EveryPreExistingType_StaysDerivableEverywhere()
    {
        var root = await LoadEmbeddedSystemBotAsync();
        var types = root.Types ?? [];

        foreach (var typeId in new[] { "AttributeAggregateConfiguration", "Fixup" })
        {
            var type = types.SingleOrDefault(t => t.TypeId.Name == typeId);
            await Assert.That(type).IsNotNull();
            await Assert.That(type!.Derivable).IsEqualTo(CkDerivableDto.Any);
        }
    }

    /// <summary>
    ///     No attribute is tightened in 3.6.0: tightening an attribute that is not <c>securitySensitive</c> is a MAJOR
    ///     (row T7), and the Fixup attributes are written through the generic GraphQL API by Refinery Studio and octo-cli.
    ///     Tightening one of them later is a deliberate, versioned decision that must update this test.
    /// </summary>
    [Test]
    public async Task NoAttributeAssignment_IsTightened()
    {
        var root = await LoadEmbeddedSystemBotAsync();

        var tightened = (root.Types ?? [])
            .SelectMany(t => (t.Attributes ?? []).Select(a => (Type: t.TypeId.Name, Attribute: a)))
            .Where(x => x.Attribute.Access is not null && x.Attribute.Access != CkAttributeAccessDto.ReadWrite)
            .Select(x => $"{x.Type}.{x.Attribute.AttributeName}")
            .ToList();

        await Assert.That(tightened).IsEmpty();
    }

    /// <summary>
    ///     AB#8445 (F3.6): <c>TenantRepository.Dump-1</c> is a static, asynchronous, service-handled method for tenant
    ///     administrators (<c>TenantManagement</c>) with the result record <c>RepositoryDumpResult</c> and two declared
    ///     errors. The new type keeps the ckLanguage 2 default <c>derivable: Model</c> (no model derives from it).
    /// </summary>
    [Test]
    public async Task TenantRepository_DeclaresTheAsyncDumpMethod()
    {
        var root = await LoadEmbeddedSystemBotAsync();

        var type = (root.Types ?? []).SingleOrDefault(t => t.TypeId.Name == "TenantRepository");
        await Assert.That(type).IsNotNull();
        await Assert.That(type!.Derivable ?? CkDerivableDto.Model).IsEqualTo(CkDerivableDto.Model);
        var method = (type.Methods ?? []).SingleOrDefault(m => m.MethodId == "Dump-1");
        await Assert.That(method).IsNotNull();
        await Assert.That(method!.Kind).IsEqualTo(CkMethodKindDto.Static);
        await Assert.That(method.Execution!.Mode).IsEqualTo("async");
        await Assert.That(method.Authorization!.Roles!).IsEquivalentTo(new[] { "TenantManagement" });
        await Assert.That(method.Result!.ValueType).IsEqualTo(AttributeValueTypesDto.Record);
        await Assert.That((method.Errors ?? []).Select(e => e.Code).ToArray())
            .IsEquivalentTo(new[] { "DUMP_FAILED", "DUMP_INTERRUPTED" });
        await Assert.That((root.Records ?? []).Any(r => r.RecordId.Name == "RepositoryDumpResult")).IsTrue();
    }

    /// <summary>
    ///     AB#8447 (F3.6): <c>Restore-1</c>, <c>ExportArchiveData-1</c> and <c>ImportArchiveData-1</c> are static,
    ///     asynchronous, service-handled methods for tenant administrators with their result records and declared errors;
    ///     the import mode is the enum <c>ArchiveImportMode</c> with the keys of the REST enum.
    /// </summary>
    [Test]
    [Arguments("Restore-1", "RepositoryRestoreResult", new[] { "UPLOAD_NOT_FOUND", "RESTORE_FAILED", "RESTORE_INTERRUPTED" })]
    [Arguments("ExportArchiveData-1", "ArchiveDataExportResult",
        new[] { "ARCHIVE_EXPORT_FAILED", "ARCHIVE_EXPORT_INTERRUPTED" })]
    [Arguments("ImportArchiveData-1", "ArchiveDataImportResult",
        new[] { "UPLOAD_NOT_FOUND", "ARCHIVE_IMPORT_FAILED", "ARCHIVE_IMPORT_INTERRUPTED" })]
    public async Task TenantRepository_DeclaresTheAsyncJobMethods(string methodId, string resultRecord, string[] errors)
    {
        var root = await LoadEmbeddedSystemBotAsync();

        var type = (root.Types ?? []).Single(t => t.TypeId.Name == "TenantRepository");
        var method = (type.Methods ?? []).SingleOrDefault(m => m.MethodId == methodId);
        await Assert.That(method).IsNotNull();
        await Assert.That(method!.Kind).IsEqualTo(CkMethodKindDto.Static);
        await Assert.That(method.Execution!.Mode).IsEqualTo("async");
        await Assert.That(method.Execution.Handler).IsEqualTo("service");
        await Assert.That(method.Authorization!.Roles!).IsEquivalentTo(new[] { "TenantManagement" });
        await Assert.That(method.Result!.ValueType).IsEqualTo(AttributeValueTypesDto.Record);
        await Assert.That(method.Result.ValueCkRecordId!.ToString()).Contains(resultRecord);
        await Assert.That((method.Errors ?? []).Select(e => e.Code).ToArray()).IsEquivalentTo(errors);
        await Assert.That((root.Records ?? []).Any(r => r.RecordId.Name == resultRecord)).IsTrue();
    }

    /// <summary>
    ///     AB#10950 (F6.1): the import methods gate exactly as their REST endpoints (abuse cases 1-3): ImportCk-1 and
    ///     ImportFromCatalog-1 need DataModelManagement (also with forceBreakingUpdate, which is a parameter, not a gate of
    ///     its own); ImportRt-1 needs DataModelManagement or TenantManagement, the handler adds the caller identity.
    /// </summary>
    [Test]
    [Arguments("ImportCk-1", "CkImportResult", new[] { "DataModelManagement" },
        new[] { "UPLOAD_NOT_FOUND", "CK_MODEL_COMPILE_FAILED", "CK_SERVICE_MANAGED_MODEL", "CK_UPGRADE_BLOCKED",
            "CK_IMPORT_INVALID", "CK_IMPORT_FAILED", "CK_IMPORT_INTERRUPTED" })]
    [Arguments("ImportFromCatalog-1", "CkImportResult", new[] { "DataModelManagement" },
        new[] { "CK_SERVICE_MANAGED_MODEL", "CK_SYSTEM_INCOMPATIBLE", "CK_UPGRADE_BLOCKED", "CK_CATALOG_MODEL_NOT_FOUND",
            "CK_IMPORT_INVALID", "CK_IMPORT_FAILED", "CK_IMPORT_INTERRUPTED" })]
    [Arguments("ImportRt-1", "RtImportResult", new[] { "DataModelManagement", "TenantManagement" },
        new[] { "UPLOAD_NOT_FOUND", "CALLER_IDENTITY_REQUIRED", "RT_IMPORT_FAILED", "RT_IMPORT_INTERRUPTED" })]
    public async Task TenantRepository_DeclaresTheImportMethodsWithTheRestRoles(string methodId, string resultRecord,
        string[] roles, string[] errors)
    {
        var root = await LoadEmbeddedSystemBotAsync();

        var type = (root.Types ?? []).Single(t => t.TypeId.Name == "TenantRepository");
        var method = (type.Methods ?? []).SingleOrDefault(m => m.MethodId == methodId);
        await Assert.That(method).IsNotNull();
        await Assert.That(method!.Kind).IsEqualTo(CkMethodKindDto.Static);
        await Assert.That(method.Execution!.Mode).IsEqualTo("async");
        await Assert.That(method.Execution.Handler).IsEqualTo("service");
        await Assert.That(method.Authorization!.Roles!).IsEquivalentTo(roles);
        await Assert.That(method.Result!.ValueCkRecordId!.ToString()).Contains(resultRecord);
        await Assert.That((method.Errors ?? []).Select(e => e.Code).ToArray()).IsEquivalentTo(errors);
    }

    /// <summary>
    ///     AB#10950 (F6.1, criterion 2): the declared roles decide through the evaluator every method call passes
    ///     (CkMethodAuthorizationEvaluator), for a user token and a service token of the call tenant: one allowed and one
    ///     refused caller per method and token kind, and TenantManagement alone opens only ImportRt-1 (as the REST
    ///     ImportRt; the REST ImportCk needs DataModelManagement).
    /// </summary>
    [Test]
    [Arguments("ImportCk-1", "DataModelManagement", true)]
    [Arguments("ImportCk-1", "TenantManagement", false)]
    [Arguments("ImportCk-1", "UserManagement", false)]
    [Arguments("ImportFromCatalog-1", "DataModelManagement", true)]
    [Arguments("ImportFromCatalog-1", "TenantManagement", false)]
    [Arguments("ImportFromCatalog-1", "UserManagement", false)]
    [Arguments("ImportRt-1", "DataModelManagement", true)]
    [Arguments("ImportRt-1", "TenantManagement", true)]
    [Arguments("ImportRt-1", "UserManagement", false)]
    public async Task ImportMethods_TheEvaluatorAllowsExactlyTheDeclaredRoles_ForUserAndServiceTokens(string methodId,
        string role, bool allowed)
    {
        var root = await LoadEmbeddedSystemBotAsync();
        var method = (root.Types ?? []).Single(t => t.TypeId.Name == "TenantRepository").Methods!
            .Single(m => m.MethodId == methodId);
        var evaluator = new Meshmakers.Octo.Services.Methods.Authorization.CkMethodAuthorizationEvaluator(
            Microsoft.Extensions.Options.Options.Create(new Meshmakers.Octo.Services.Methods.Authorization.CkMethodAuthorizationOptions()));
        var call = new Meshmakers.Octo.Services.Methods.Authorization.CkMethodCallContext("tenant-a", methodId);
        var user = new Meshmakers.Octo.Services.Methods.Authorization.CkMethodPrincipal("user-1", [role], ["octo_api"], null, "tenant-a") { IsFromAccessToken = true };
        var service = new Meshmakers.Octo.Services.Methods.Authorization.CkMethodPrincipal(null, [role], ["octo_api"], "client-1", "tenant-a") { IsFromAccessToken = true };
        var withoutScope = new Meshmakers.Octo.Services.Methods.Authorization.CkMethodPrincipal("user-1", [role], [], null, "tenant-a") { IsFromAccessToken = true };

        await Assert.That(evaluator.Evaluate(method.Authorization, method.Kind, null, user, call).Allowed)
            .IsEqualTo(allowed);
        await Assert.That(evaluator.Evaluate(method.Authorization, method.Kind, null, service, call).Allowed)
            .IsEqualTo(allowed);
        await Assert.That(evaluator.Evaluate(method.Authorization, method.Kind, null, withoutScope, call).Allowed)
            .IsFalse();
    }

    /// <summary>
    ///     AB#10950 abuse case 9: the ownership override is an optional parameter of Restore-1, whose gate stays
    ///     TenantManagement - the role of the REST restore-from-upload endpoint that offers the same override.
    /// </summary>
    [Test]
    public async Task Restore_OverrideForeignOwnership_HasTheRoleOfTheRestEndpoint()
    {
        var root = await LoadEmbeddedSystemBotAsync();

        var type = (root.Types ?? []).Single(t => t.TypeId.Name == "TenantRepository");
        var method = (type.Methods ?? []).Single(m => m.MethodId == "Restore-1");
        await Assert.That((method.Parameters ?? []).Any(p => p.Name == "overrideForeignOwnership" && p.IsOptional))
            .IsTrue();
        await Assert.That(method.Authorization!.Roles!).IsEquivalentTo(new[] { "TenantManagement" });
    }

    /// <summary>
    ///     The index upgrade methods (3.11.0) are static and synchronous, need <c>TenantManagement</c> and name
    ///     another tenant only by the optional <c>targetTenantId</c>. They must not declare the caller keys, which raise the
    ///     minimum engine.
    /// </summary>
    [Test]
    [Arguments("GetIndexUpgradeState-1", "IndexUpgradeStateResult", new string[0])]
    [Arguments("StartIndexUpgrade-1", "IndexUpgradeStartResult",
        new[] { "INDEX_UPGRADE_WINDOW_CLOSED", "INDEX_UPGRADE_SWITCHED_OFF" })]
    public async Task TenantRepository_DeclaresTheIndexUpgradeMethods(string methodId, string resultRecord,
        string[] errors)
    {
        var root = await LoadEmbeddedSystemBotAsync();

        var method = (root.Types ?? []).Single(t => t.TypeId.Name == "TenantRepository").Methods!
            .Single(m => m.MethodId == methodId);
        await Assert.That(method.Kind).IsEqualTo(CkMethodKindDto.Static);
        await Assert.That(method.Execution!.Handler).IsEqualTo("service");
        await Assert.That(method.Execution.Mode).IsNotEqualTo("async");
        await Assert.That(method.Authorization!.Roles!).IsEquivalentTo(new[] { "TenantManagement" });
        await Assert.That(method.Authorization.AllowParentTenantAdministration).IsFalse();
        await Assert.That(method.Authorization.AnyTenantCaller).IsFalse();
        await Assert.That((method.Parameters ?? []).Select(p => $"{p.Name}|{p.IsOptional}").ToArray())
            .IsEquivalentTo(new[] { "targetTenantId|True" });
        await Assert.That(method.Result!.ValueCkRecordId!.ToString()).Contains(resultRecord);
        await Assert.That((method.Errors ?? []).Select(e => e.Code).ToArray()).IsEquivalentTo(errors);
    }

    [Test]
    public async Task ArchiveImportMode_HasTheKeysOfTheRestEnum()
    {
        var root = await LoadEmbeddedSystemBotAsync();

        var mode = (root.Enums ?? []).Single(e => e.EnumId.Name == "ArchiveImportMode");
        var values = mode.Values.ToDictionary(v => v.Name, v => v.Key);

        await Assert.That(values["InsertOnly"])
            .IsEqualTo((int)Communication.Contracts.DataTransferObjects.ArchiveImportMode.InsertOnly);
        await Assert.That(values["Upsert"])
            .IsEqualTo((int)Communication.Contracts.DataTransferObjects.ArchiveImportMode.Upsert);
    }
}
