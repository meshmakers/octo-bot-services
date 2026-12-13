using Meshmakers.Octo.Runtime.Contracts;
using Hangfire;
using Hangfire.Server;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Exchange;

namespace Meshmakers.Octo.Backend.Jobs.Jobs;

/// <summary>
///     Imports a construction kit model or a runtime object graph
/// </summary>
/// <remarks>
///     Retry policy (AB#7256): a failed job is never deleted, it stays <c>Failed</c> in Hangfire for diagnosis. CK
///     imports are retried three times (after 10, 30 and 60 seconds): importing the same CK model version again is
///     safe, and the cache streams are cleared only after a successful import. A refused import of a service-managed
///     model (<see cref="ServiceManagedCkModelImportRefusedException" />, code <c>CK_SERVICE_MANAGED_MODEL</c>) is not
///     retried: the refusal is final, the job goes to <c>Failed</c> at once. Runtime imports are not retried by
///     Hangfire because their import strategies are not idempotent; they only repeat the cache lookup in-process.
///     The variants for method operations (<c>…ForOperationAsync</c>, AB#10950) are never retried and run at most once
///     (<see cref="Operations.OperationJobGuard" />); they clear their cache streams whatever the outcome.
/// </remarks>
public interface IImportModelJob
{
    /// <summary>
    ///     Imports a CK model
    /// </summary>
    /// <param name="tenantId">The corresponding tenant id</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    /// <returns></returns>
    [JobDisplayName("Importing ConstructionKit Metadata to tenant '{0}'")]
    [AutomaticRetry(Attempts = 3, DelaysInSeconds = [10, 30, 60], OnAttemptsExceeded = AttemptsExceededAction.Fail,
        ExceptOn = [typeof(ServiceManagedCkModelImportRefusedException)])]
    Task ImportCkAsync(string tenantId, string key,
        IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports multiple CK models sequentially in dependency order.
    ///     This prevents race conditions where parallel imports fail because
    ///     dependencies are still in "Importing" state.
    /// </summary>
    /// <param name="tenantId">The corresponding tenant id</param>
    /// <param name="keys">Ordered list of cache keys (one per model, dependencies first)</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    [JobDisplayName("Importing ConstructionKit Metadata batch to tenant '{0}'")]
    [AutomaticRetry(Attempts = 3, DelaysInSeconds = [10, 30, 60], OnAttemptsExceeded = AttemptsExceededAction.Fail,
        ExceptOn = [typeof(ServiceManagedCkModelImportRefusedException)])]
    Task ImportCkBatchAsync(string tenantId, List<string> keys,
        IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports a runtime model
    /// </summary>
    /// <param name="tenantId">The corresponding tenant</param>
    /// <param name="importStrategy">The import strategy to use</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    /// <returns></returns>
    /// <remarks>
    ///     Kept for jobs that were enqueued before the initiating caller was passed along (AB#6392). It runs the
    ///     import with the blueprint-lock protection and an unknown caller - never as a system import.
    /// </remarks>
    [JobDisplayName("Importing Runtime Metadata to tenant '{0}'")]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key, IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports a runtime model on behalf of the caller that started the import through the API (AB#6392). The
    ///     import applies the blueprint-lock protection of CK types whose data policy opted in
    ///     (<c>ProtectBlueprintLocked</c>): it fails atomically, listing every locked entity, before anything is
    ///     written, and strips the blueprint bookkeeping attributes of the file.
    /// </summary>
    /// <param name="tenantId">The corresponding tenant</param>
    /// <param name="importStrategy">The import strategy to use</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="initiatedBySubjectId">Subject id of the caller; a missing one is still protected, never system</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    /// <returns></returns>
    [JobDisplayName("Importing Runtime Metadata to tenant '{0}'")]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key, string? initiatedBySubjectId,
        IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports a runtime model on behalf of the caller that started the import through the API, with the kind of
    ///     that caller (AB#8705): whether a signed-in person (<see cref="RtPrincipalKind.Interactive" />) or a service
    ///     client (<see cref="RtPrincipalKind.Client" />) started it. CK types with a <c>writeAccess</c> block (AB#8574)
    ///     admit or refuse the import by this kind; <see cref="RtPrincipalKind.Unknown" /> is refused by them (fail
    ///     closed) and ignored by every other type. The blueprint-lock protection applies as in the overload without the
    ///     kind.
    /// </summary>
    /// <param name="tenantId">The corresponding tenant</param>
    /// <param name="importStrategy">The import strategy to use</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="initiatedBySubjectId">Subject id of the caller; a missing one is still protected, never system</param>
    /// <param name="initiatedByPrincipalKind">Kind of the caller, as derived by the producer from its token</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    /// <returns></returns>
    /// <remarks>
    ///     The overloads without the kind stay for jobs enqueued before AB#8705; they run with
    ///     <see cref="RtPrincipalKind.Unknown" />.
    /// </remarks>
    [JobDisplayName("Importing Runtime Metadata to tenant '{0}'")]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key, string? initiatedBySubjectId,
        RtPrincipalKind initiatedByPrincipalKind, IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports a runtime model on behalf of the caller that started the import through the API, with the caller's
    ///     roles (AB#10108): the import applies the caller's data-permission write rules (a type the caller may not
    ///     write is refused; under an owned-only grant only the caller's own records with the caller as owner are
    ///     written), besides the blueprint-lock protection and the type write restriction.
    /// </summary>
    /// <param name="tenantId">The corresponding tenant</param>
    /// <param name="importStrategy">The import strategy to use</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="initiatedBySubjectId">Subject id of the caller; a missing one is still protected, never system</param>
    /// <param name="initiatedByPrincipalKind">Kind of the caller, as derived by the producer from its token</param>
    /// <param name="initiatedByRoleNames">
    ///     Role names of the caller from its token; null when the producer passed none (the engine then judges the
    ///     import as a caller without roles: fail closed for types with an enforced write policy)
    /// </param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    /// <returns></returns>
    /// <remarks>
    ///     The overloads without roles stay for jobs enqueued before AB#10108; they run without roles (fail closed).
    /// </remarks>
    [JobDisplayName("Importing Runtime Metadata to tenant '{0}'")]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key, string? initiatedBySubjectId,
        RtPrincipalKind initiatedByPrincipalKind, IReadOnlyList<string>? initiatedByRoleNames,
        IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports a runtime model on behalf of the caller that started the import through the API, as the overload with
    ///     roles does, and names the caller's OAuth client: the engine's write-guard log lines of the import
    ///     name the client by <paramref name="initiatedByClientId" />, never by the subject.
    /// </summary>
    /// <param name="tenantId">The corresponding tenant</param>
    /// <param name="importStrategy">The import strategy to use</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="initiatedBySubjectId">Subject id of the caller; a missing one is still protected, never system</param>
    /// <param name="initiatedByPrincipalKind">Kind of the caller, as derived by the producer from its token</param>
    /// <param name="initiatedByRoleNames">Role names of the caller from its token; null: judged without roles</param>
    /// <param name="initiatedByClientId">
    ///     The <c>client_id</c> of the caller's token; null (or a value the engine's rule refuses) names the client
    ///     <c>none</c>. Grants nothing.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    /// <remarks>
    ///     The overloads without a client id stay for jobs enqueued before the client id was passed; their lines name the client
    ///     <c>none</c>.
    /// </remarks>
    [JobDisplayName("Importing Runtime Metadata to tenant '{0}'")]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key, string? initiatedBySubjectId,
        RtPrincipalKind initiatedByPrincipalKind, IReadOnlyList<string>? initiatedByRoleNames,
        string? initiatedByClientId, IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports the CK models the asset repository judged for the asynchronous methods
    ///     <c>System.Bot/TenantRepository.ImportCk-1</c> and <c>ImportFromCatalog-1</c> (AB#10950), in the given order, as
    ///     <see cref="ImportCkBatchAsync" /> does. The job runs <b>at most once</b>: a second start (Hangfire requeues a job
    ///     whose server stopped) and a start after the operation was ended are refused without importing anything. The
    ///     cache streams of <paramref name="keys" /> are cleared whatever the outcome (there is no retry that needs them).
    /// </summary>
    /// <param name="tenantId">The corresponding tenant id</param>
    /// <param name="keys">Cache keys the pre-check of the asset repository answered, in import order</param>
    /// <param name="operationId">The operation id of the method call that enqueued the job</param>
    /// <param name="performContext">Injected by Hangfire; pass <c>null</c> when enqueuing</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    [JobDisplayName("Importing ConstructionKit Metadata to tenant '{0}' (method operation {2})")]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ImportCkForOperationAsync(string tenantId, List<string> keys, string operationId,
        PerformContext? performContext, IBotCancellationToken? cancellationToken);

    /// <summary>
    ///     Imports runtime data for the asynchronous method <c>System.Bot/TenantRepository.ImportRt-1</c> (AB#10950) on
    ///     behalf of the caller, as the overload with the client id does, and runs <b>at most once</b> (see
    ///     <see cref="ImportCkForOperationAsync" />). The cache stream is cleared whatever the outcome.
    /// </summary>
    /// <param name="tenantId">The corresponding tenant</param>
    /// <param name="importStrategy">The import strategy to use</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="initiatedBySubjectId">Subject id of the caller (required by the method)</param>
    /// <param name="initiatedByPrincipalKind">Kind of the caller, derived by the handler from its token</param>
    /// <param name="initiatedByRoleNames">Role names of the caller from its token</param>
    /// <param name="initiatedByClientId">The <c>client_id</c> of the caller's token; grants nothing</param>
    /// <param name="operationId">The operation id of the method call that enqueued the job</param>
    /// <param name="performContext">Injected by Hangfire; pass <c>null</c> when enqueuing</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    [JobDisplayName("Importing Runtime Metadata to tenant '{0}' (method operation {7})")]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ImportRtForOperationAsync(string tenantId, ImportStrategy importStrategy, string key,
        string initiatedBySubjectId, RtPrincipalKind initiatedByPrincipalKind,
        IReadOnlyList<string> initiatedByRoleNames, string? initiatedByClientId, string operationId,
        PerformContext? performContext, IBotCancellationToken? cancellationToken);
}
