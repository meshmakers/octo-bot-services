---
description: "Dump, restore and archive export and import as asynchronous CK methods: host, handlers, shared job pieces, at-most-once, operation records, restore warnings."
applies_to: ["src/BotServices/Methods/**", "src/Jobs/Jobs/Operations/**", "src/Jobs/Jobs/*Repository*.cs", "src/Jobs/Jobs/ArchiveData/**"]
---

# Repository dump, restore and archive data as async CK methods

## Async repository dump as a CK method (System.Bot 3.7.0)

`System.Bot/TenantRepository.Dump-1` (static, `execution.mode: async`, `handler: service`, roles `TenantManagement`) is the first CK
method this service hosts. User documentation: README "Repository dump as an asynchronous CK method"; method runtime:
`octo-common-services/docs/method-handler-sdk-async.md`.

- **Host**: `src/BotServices/Methods/BotMethodHost.cs` (`AddBotCkMethodHost`, called from `Program.cs`; `AddCkMethodHandlerDiscovery` on the
  event hub). It registers the handler, the caller token validation (authority = `Bot:AuthorityUrl`), the MongoDB operation store
  (system database, `MethodOperations`), the operation runtime (`AddCkMethodOperations`: runner, heartbeat, sweep) and
  `IDumpOperationGate`. A new bot method = one handler class + one `Handle<>` line there.
- **Handler** `TenantRepositoryDumpHandler`: `HandleAsync` only accepts (no side effect); the work enqueues
  `IDumpRepositoryJob.RunForOperation` (same job type as REST, `AutomaticRetry(Attempts = 0)`, `OnAttemptsExceeded = Delete`),
  records the starter (`JobStarterRecorder.Record(…, subject, clientId, …)` from the validated `CallerPrincipal`, never from
  `CkMethodRequest.Caller`) and the job parameter `OctoMethodOperationId`, then polls the job (`IJobStorageAccessor`) and relays
  `OctoDumpProgress` into the operation. Result `RtRepositoryDumpResultRecord { JobId, DownloadPath }`, errors `DUMP_FAILED` /
  `DUMP_INTERRUPTED` (both with `jobId`). A `Deleted` job is a failed one (the job deletes itself after a failure).
- **At most once (OD-5)**: Hangfire requeues a job whose server stopped (graceful: the shutdown token cancels it and it is requeued;
  killed: after the invisibility timeout). `AutomaticRetry` does not cover that, so `RunForOperation` sets `OctoDumpStarted` at the first
  start and fails a second start with `OctoDumpOutcome = interrupted`; it also refuses when the operation is no longer `Accepted` /
  `Running` (`operation-closed`). The operation of a stopped host ends `METHOD_OUTCOME_UNKNOWN` / `handler-lost` (runtime of the method operations).
- **Replicas**: the work and the job may run on different replicas (shared Hangfire storage, job parameters as the channel). If the
  replica of the work dies, the operation ends `handler-lost` while the job may still finish; the dump is then reachable through
  `system/v1/jobs` only (outcome unknown by design).
- **`DisableConcurrentExecution(600)`** locks per job method: a REST dump and a method dump may run in parallel, and method dumps wait
  for each other **at most 10 minutes** (same timeout as the REST `Run`). A method dump that waited longer fails before it starts
  (`DistributedLockTimeoutException`, job deleted, nothing dumped); the handler answers `DUMP_FAILED` with `reason`
  `another-dump-running`, and the caller tries again later. Raising the timeout would keep a Hangfire worker blocked for as long.
- **Result JSON**: the generated `RtRecord` would serialize its attribute dictionary; `src/SystemBotCkModel/RtRepositoryDumpResultRecord.Json.cs`
  adds a System.Text.Json converter so the wire form is the bare `{"jobId","downloadPath"}` object (method wire contract).
- **CK model**: 3.7.0 adds `TenantRepository` (`derivable: Model`), the record `RepositoryDumpResult` and two attributes - a Minor.
  `minEngineVersion` rises from 3.5.1 to **3.5.67** (`execution.mode`): publish only where every
  service runs that engine.
- Tests: `Jobs.Tests/Methods/TenantRepositoryDumpHandlerTests` (accept without side effect, one enqueue with operation id and starter,
  progress relay, result, declared errors, cancellation, wire form of the result), `Jobs.Tests/Jobs/Operations/DumpRepositoryJobForOperationTests`
  (Attempts = 0, classic `Run` signature unchanged, progress, second start refused, closed operation refused),
  `Jobs.Tests/CkModels/SystemBotCkLanguage2Tests` and `Jobs.IntegrationTests/SystemBotCkLanguage2PersistenceTests` (method survives the
  round trip).

## Restore and archive data as async CK methods (System.Bot 3.8.0)

**Restore-1 extension (System.Bot 3.10.0, AB#10950).** `overrideForeignOwnership` (optional) is passed to the second
`IRestoreRepositoryJob.RunForOperation` overload (the shorter overload stays, so jobs an older bot enqueued still run); the
job logs the override at WARN as the REST restore does. The gate stays `TenantManagement`, the role of the REST
`restore-from-upload` endpoint (abuse case 9). The result record gets `failedArchives`, `notCheckedRollups` and `warnings`,
built by `RestoreOperationSummary.From` with the rules of the job API's `Controllers/RestoreOutcome` (reconcile list first,
then failed archive outcomes; one blocking `ReconcileFailed` entry when the reconcile did not finish; non-empty notification
warnings). The summary therefore carries archive ids, redacted reasons and warning texts since 3.10.0 - the same audience
as the job API (the caller of the operation). A summary of an older job has no lists, so the members are `null`. Tests:
`TenantRepositoryJobMethodHandlerTests.Restore_*` (`Restore_Work_ReportsTheDetailsOfTheJobApi` compares both paths),
`JobsForOperationTests.RestoreSummary_*`, `SystemBotCkLanguage2Tests.Restore_OverrideForeignOwnership_*`.

`TenantRepository.Restore-1`, `ExportArchiveData-1`, `ImportArchiveData-1` (static, async, `TenantManagement`). User docs: README
"Restore and archive data export/import as asynchronous CK methods".

- **Shared pieces** (use them for the next job method): `Methods/JobOperationRelay` (records starter + operation id, relays
  progress, reports the end: Succeeded / Failed / Interrupted / LockTimeout / Missing), `Methods/BotJobMethodErrors` (`UPLOAD_NOT_FOUND`
  reasons, `jobId` / `reason` parameters, `BotJobMethodOptions` = `Methods:BotJobs`), `Services/StagedUploadCheck` (same upload rule
  as the REST routes), `Jobs/Operations/OperationJobGuard` (at most once; generic parameter names `OctoOperation*`; the dump keeps its
  `OctoDump*` names through `OperationJobParameterNames.Dump`), `Jobs/Operations/OperationSummaries` (stage codes, count summary
  written as `OctoOperationResult`). The dump handler now uses the relay too.
- Handlers validate synchronously (upload, ids, window) and enqueue only inside the work. Results are bare camel-case records
  (`SystemBotCkModel/RtJobResultRecords.Json.cs`, generic `RtRecordWireJsonConverter<T>`; the dump keeps its own converter).
- Row-pump progress has **no percentage** (`DumpProgress.Percent = -1` → stored without percent).
- Restore: the operation record is in the system database, never touched by the restore. Deleted tenant: `TenantManagementConsumer`
  purges via `ICkMethodOperationTenantPurge` (common-services) on **`PosDeleteTenant`** (after the drop, sent from a `finally` also when the drop fails; `PreDeleteTenant`
  only removes the recurring jobs), failures only logged. **The delete events are also sent by a restore (`TenantBackupService`
  drops and re-attaches the tenant) and a detach** — purge only when `ITenantLifecycleStore` shows `Deleting` (the delete endpoint
  marks it before it starts); without that gate a method restore deleted its own record (local E2E 2026-11-11).
- **Recreated tenant id (security)**: the purge can fail and a call admitted before the delete can write its record after the
  purge. `AddCkMethodMongoOperationStore()` wraps the store in `CkMethodTenantGenerationOperationStore` (common-services), so every read
  (`DumpOperationGate`, the gateway) ignores records accepted before the current tenant's `TenantLifecycleRecord.CreatedUtc`.
  `DefaultConfigurationCreatorService.StartTenantAsync` runs `Methods/OperationRecordGenerationCleanup` (removes those records via
  `DeleteTenantAcceptedBeforeAsync`; nothing while the generation is unknown; never throws). A restore keeps `CreatedUtc`, so its own record
  stays. Tests `tests/Jobs.Tests/Methods/OperationRecordGenerationCleanupTests.cs`.
- Upload ids: `GetTusUploadFilePath` refuses anything but a single file name (review of PR #59, path traversal).
- `system/v1/jobs` (System API `JobsController`) carries `[OctoRestDeprecated(Wave = BotRestDeprecation.JobsWave1)]`; dates only from
  configuration. Keep the sunset unset until every job type has a handle.
- CK model: 3.8.0 = additions only (Minor), `minEngineVersion` stays 3.5.67; enum `ArchiveImportMode` keys = REST enum keys (test).
- `minEngineVersion` compiled against System 2.11.0 (AB#10583, writeAccess blocks) is 3.5.71: the compiler stamps the highest
  minimum of the model (still 3.5.67, `CkEngineVersion.ExecutionModeMinEngineVersion`) and its dependencies. The published 3.9.0
  keeps 3.5.67; the publish gate treats `minEngineVersion` as compiler-stamped metadata, so the rebuild is equivalent and not
  published again (AB#10613). The test pins the model's own minimum through the engine constant and derives the stamped one
  from the System the build resolved, not from literals.
- Tests: see README.

## CK, RT and catalog import as async CK methods (System.Bot 3.10.0, AB#10950)

`TenantRepository.ImportCk-1`, `ImportFromCatalog-1` and `ImportRt-1` (Feature AB#5706 F6.1) start the same Hangfire job type
as their REST endpoints (`IImportModelJob`), through the operation variants `ImportCkForOperationAsync` and
`ImportRtForOperationAsync`: `AutomaticRetry(Attempts = 0)`, at most once (`OperationJobGuard`: a second start or a start after
the operation ended imports nothing), and the job clears its cache streams whatever the outcome. Handlers:
`src/BotServices/Methods/TenantRepositoryImportHandlers.cs`.

- **Synchronous part** (`HandleAsync`): `ImportCk-1` and `ImportRt-1` check the upload (`StagedUploadCheck`, the store key carries
  the tenant: an upload of another tenant is not found) and answer `UPLOAD_NOT_FOUND` at once, with `reason=too-large` above
  30,000,000 bytes (`ImportCk-1`) or 300,000,000 bytes (`ImportRt-1`), the limits of the REST imports, before anything is
  copied. The upload itself (`{tenantId}/v1/tus-upload`) admits `DataModelManagement` or `TenantManagement`, as the REST
  imports; a caller with only `DataModelManagement` can create only a model upload (`fileName`, no `databaseName` /
  `archiveRtId`), and the restore and archive import never read a model upload (`StagedUploadPurpose.TenantData`). `ImportRt-1` refuses a caller
  without `sub` with `CALLER_IDENTITY_REQUIRED` (the role `DataModelManagement` or `TenantManagement` is always enforced by
  the method authorization, whatever the REST writer-rule mode). `ImportFromCatalog-1` validates `catalogName` and `modelIds`.
- **Work, CK** (`ImportCk-1`, `ImportFromCatalog-1`): `ImportCk-1` copies the upload (`MethodUploadCopy`: staged file, shared
  upload parts or the local tus file of an older replica) into the tenant's distributed cache under a staging key (content type
  from the file extension, then the tus `filetype`). Both send `CkImportPreCheckRequest` (octo-common-services,
  queue `octo::asset-repo::ck-import-pre-check`, timeout 5 min) to the asset repository, which runs the REST pre-checks and
  writes the judged (for a source draft: compiled) models under new keys. The staging key and the upload are deleted whatever
  the answer. A refusal ends the operation with its code (`CK_MODEL_COMPILE_FAILED`, `CK_SERVICE_MANAGED_MODEL`,
  `CK_UPGRADE_BLOCKED`, `CK_SYSTEM_INCOMPATIBLE`, `CK_CATALOG_MODEL_NOT_FOUND`, `CK_IMPORT_INVALID`; parameters `message` and
  `details`; `CK_UPGRADE_BLOCKED` also carries `blockers` and `updateSet` as JSON with the members of the REST refusal's
  `blockers` / `updateSet` - dependent, update, kind, subject, code, message, dependentIsInUpdateSet,
  suggestedDependentUpdate, resolveHint - so a caller prints the same blocker list as after a REST refusal; an older asset
  repository sends no structured blockers, then only `details` is set; `CK_MODEL_COMPILE_FAILED` also carries `errors` and
  `warnings` as JSON with the members of the REST refusal's findings - messageNumber, level, file, elementPath, message,
  parameters, every finding, not only the first ones of `details` - and `fileName`); a code the method does not declare becomes
  `CK_IMPORT_INVALID` with the original message. No answer is
  `CK_IMPORT_FAILED` with `reason=pre-check-unavailable`. Only an accepted answer enqueues the job, with exactly the keys of the
  answer (never the staging key or the upload). Result `CkImportResult` (`jobId`, `modelIds`).
- **Work, RT** (`ImportRt-1`): copies the upload into the cache, deletes the upload and enqueues `ImportRtForOperationAsync` with
  the caller as REST passes it: `sub`, roles, the token's `client_id`, principal kind `Client` for a delegated token
  (`CkMethodPrincipal.IsDelegated`) and `Interactive` otherwise (AB#8705). Result `RtImportResult` (`jobId`).
- Failed or interrupted jobs: `CK_IMPORT_FAILED` / `CK_IMPORT_INTERRUPTED`, `RT_IMPORT_FAILED` / `RT_IMPORT_INTERRUPTED`, with
  the parameter `jobId` (and `reason` as for the other job methods). A failed job also carries `message`: the exception
  message of its `Failed` state (at most 2000 characters), the text the REST job status `{tenantId}/v1/Jobs/{id}` returns
  to the same caller, e.g. "Model 'Basic-2.4.0' was compiled against 'System-2.5.0' but 'System-2.11.0' is installed".
  `BotJobMethodErrors.FailureParameters` adds it for every job method (`RESTORE_FAILED`, `ARCHIVE_*_FAILED` too).
- The asset repository side (the shared pre-check service and its consumer) follows in the same Feature; until it runs, the CK
  methods end with `CK_IMPORT_FAILED` `reason=pre-check-unavailable` and queue nothing.
- Tests: `TenantRepositoryImportHandlerTests` (abuse cases 2, 5-8 of AB#10950), `ImportModelJobForOperationTests`.

## Index upgrade state and start (System.Bot 3.11.0)

`GetIndexUpgradeState-1` and `StartIndexUpgrade-1` (`TenantRepositoryIndexUpgradeHandlers.cs`) are the synchronous methods of the
type: no operation record, no poll. They take an optional `targetTenantId`, checked by `IndexUpgradeTargetGuard`. **No other
method takes a target tenant**: a new method that opens to a parent tenant declares
`authorization.allowParentTenantAdministration` instead. Behaviour, permissions and the reason for the exception: "State and start
for an operator" in `docs/index-upgrade.md`.

## Restore refusal of service-managed CK models

The engine refuses a restore whose dump holds a service-managed CK model (`System`, `System.*`) that is not a genuine
published one, before the attach (repository octo-construction-kit-engine-mongodb, file ck-model-import.md, "Restore check of service-managed models").
Its failure `Error` starts with `RESTORE_SYSTEM_MODEL_REFUSED` and names model, version and reason, never content.
`JobFailedException.RestoreFailed` (used by `RestoreRepositoryJob` and `RestorePreSweepDumpJob`) logs that message in full
as an error and fails the job with `JobErrorText.RefusalCause`, an allow-list rebuild of it: the code and the job's
tenant id, then the cause of the embedded mongorestore output reduced by `JobErrorText.ToolCause` (dump's CK
models could not be read for the check), the fixed host-cannot-check sentence, or per refused model its id
(`System`/`System.*` with version) and its reason tag of the known set with a fixed text per reason; no other text of
the engine passes. That is followed by the tenant-notification warnings (`JobFailedException.NotificationWarning`): the engine checks
once before anything is dropped and once more before the attach, and a refusal of the second check comes after
`dropExistingTenant` dropped the existing tenant, possibly with a failed tenant-deleted notification. Any other restore
failure is `<operation> failed in step <tool>: <cause>` (`CommandExecutionFailed`) and logs the full command result.
`ToolCause` is an allow-list: the last clause of the tool's last `Failed:` line (also inside the engine's
staging-restore message), else of the last line of its error output with a letter or digit, with the clause before it
when that is one plain word, cut before the first word that could name an internal (a word with a path separator,
`~`, `@`, a quote, `%`, `=`, `:`, `<`, `>` or a dot between letters or digits, the word after `user`, `account`,
`username`, `login` or `principal`, also with the account glued to it in brackets as in `user(alice)`, an account the
command names); a dangling connective at the cut is dropped; when the clause before the cause ends with one of those
account keywords (`authenticate user: alice`) the cause is the account and is dropped; nothing left gives `the tool
reported an error, see the service log`, no output the exit code. The allow-list lives in `JobErrorText`
(`src/Jobs/JobErrorText.cs`); `JobFailedException` builds the job failures from it. `NotificationWarning` writes a
tenant-notification warning as a fixed text per notification (tenant-created, tenant-deleted, other) that ends with
`run ClearCache for the tenant`. Every other exception of `RestoreRepositoryJob`, `DumpRepositoryJob` and
`RestorePreSweepDumpJob`, including the `RunForOperation` entry with its `OperationJobGuard` check, becomes
`JobFailedException.InternalError` (`<operation> failed: internal error, see the service
log`, via `ForJobError`; a `JobFailedException` the job built and a cancellation stay), also as the first part of
`RestoreRepositoryJob.NotificationWarningsFailure`. A missing or empty uploaded backup file fails the job with the tus
file id only and logs the path. `DumpRepositoryJob.NativeDumpFailed` puts only `ToolCause` of the storage error into the
job error and logs the full text. The format-2 restore (`RestoreRepositoryJob.Native.cs`) never puts a reason of the
storage into the job error: a native copy that is not ready is named from its flags only
(`JobErrorText.ReadinessCause`: no native copy, or the job log filter cannot be confirmed, which also covers a storage
that could not be asked), insufficient disk headroom from its numbers only (`JobErrorText.HeadroomCause`: refused nodes
of all nodes, the watermark when it is a plain size or percentage, what a node needs, the room of the fullest; no node
name), and the staging-area reason and the error of a container that cannot be read by `JobErrorText.ReasonCause`
(`ToolCause` with `the reason is in the service log` as its fixed text); each logs the full reason as an error. Tests:
`RestoreRepositoryNativeTests.AbuseCase8_*`, `RestoreRepositoryJobTests.AbuseCase9_*`. The `Restore-1` method reports it as `RESTORE_FAILED` like every failed restore job, so System.Bot needs no new declared error. Tests:
`RestoreRepositoryJobTests.Run_SystemModelRefusal_*`, `PreSweepDumpRestoreJobTests.RestoreJob_SystemModelRefusal_*`.

## Restore jobs report failed tenant notifications (System.Bot 3.9.0)

A restore whose tenant-created or tenant-deleted notification failed after the engine's commit succeeds, but the services may
not know the restored tenant; the recovery is a ClearCache of the tenant. `TenantNotificationWarnings.From(CommandResult, tenantId)`
reads the warnings (output lines naming ClearCache, plus a fallback for `TenantCreatedNotificationFailed` without a line);
`RestoreRepositoryJob` and `RestorePreSweepDumpJob` put them into `NotificationWarnings` of their result and log them;
`Controllers/RestoreOutcome` turns them into `Outcome = SucceededWithWarnings`, `JobDto.Warnings` (one entry per warning; empty for a
repository restore without, `null` when the result has no restore fields) and `JobDto.Reason` (the warnings joined, for clients that do not read `Warnings`); `RestoreOperationSummary.ClearCacheRequired`
becomes `RepositoryRestoreResult.ClearCacheRequired` (optional record member, so 3.9.0 is a Minor). A failed restore already
carries the line in the job error (`JobFailedException.CommandExecutionFailed` appends the warnings); a job that
throws after a successful engine restore with warnings rethrows `RestoreRepositoryJob.NotificationWarningsFailure` (the job
error of the exception plus the warnings as `JobFailedException.NotificationWarning` writes them; cancellation is rethrown unchanged). The dump job never detaches, so it has no such warning. A rollup reconcile
with `Ok = false` and no failed archive or blocking not-checked rollup becomes one blocking `JobDto.NotCheckedRollups` entry
with cause `ReconcileFailed` (reason `FailedStep`), so a client never takes it for a warning-only restore. Details: README
"Restore: services that were not told about the tenant".

- **Split of a new async method (rule for the next one)**: the handler validates before it enqueues and uses
  `Methods/JobOperationRelay` and `Methods/BotJobMethodErrors`; the job enters `OperationJobGuard.EnterAsync` so it runs
  at most once (`DumpRepositoryJob.cs`, `RestoreRepositoryJob.cs`, `ArchiveData/ExportArchiveDataJob.cs`,
  `ArchiveData/ImportArchiveDataJob.cs`). Exception: the dump handler keeps its own declared errors
  (`TenantRepositoryDumpHandler.cs`).