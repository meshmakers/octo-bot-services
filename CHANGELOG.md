# Changelog

## Unreleased

- AB#11695 Docs: `docs/index-upgrade.md` names the chart value of the emergency stop of the index upgrade
  (`services.bot.indexUpgrade.maxConcurrent: 0`, octo-mesh chart 3.5.119 or later) with the steps to set and check it, and
  says what a running job does: `Interrupted` only when its collection ends within about 15 s, otherwise `Running` for
  about 5 minutes and then `Deferred`.

- AB#11755 Refactor: the bot runs on the hub package `Meshmakers.Octo.Common.DistributionEventHub` without MassTransit
  (Wolverine for events, RabbitMQ.Client for the bot commands `import-ck`, `import-rt`, `export-rt-*`,
  `remove-recurring-jobs-by-schedule-group`, Hangfire scheduler on the command host with the MassTransit job type names, so
  existing recurring jobs keep firing and a rollback can run new ones). Wire format and queue names are unchanged. Only a
  test changed in this repository: the topology guard `HangfireSchedulerTopologyGuardTests` reads
  `HangfireSchedulerEndpointOptions`.

- AB#9301 New (System.Bot 3.11.0): `TenantRepository.GetIndexUpgradeState-1` reads the paging index upgrade of a tenant and
  `StartIndexUpgrade-1` starts it for one tenant; a system administrator also builds while the window is closed. The optional
  `targetTenantId` reaches direct children (every tenant for a system administrator); one shared check refuses every other
  target with the identical answer and logs calls across tenants. Service tokens and delegated or impersonated tokens stay
  in their own tenant and never count as a system administrator. CK imports also go first while the window is off. The
  minimum engine of System.Bot does not change. Docs: `docs/index-upgrade.md`. Tests:
  `TenantRepositoryIndexUpgradeHandlerTests`, `IndexUpgradeIntegrationTests.WindowOff_*`.

- AB#10950 Fix: the tus endpoint admits callers with `DataModelManagement` (without `TenantManagement`) for the model
  upload of `ImportCk-1` / `ImportRt-1`, as the REST `ImportCk` / `ImportRt` admit them; before, such a caller got 403
  on the upload (and so on the CLI and MCP imports). Such a caller can only create a model upload (metadata `fileName`
  without `databaseName`/`archiveRtId`, at most 300,000,000 bytes); the restore and the archive import refuse a model
  upload as their input (`StagedUploadPurpose.TenantData`, answered as not found). Tests: `UploadCreation_PerRoleAndFlow`,
  `ModelOnlyUpload_IsRefusedAsTenantData_AndAcceptedAsModelImport`.
- AB#10950 New: `ImportCk-1` refuses an upload above 30,000,000 bytes and `ImportRt-1` one above 300,000,000 bytes with
  `UPLOAD_NOT_FOUND` reason `too-large`, before anything is copied (REST parity: the Kestrel limit of `ImportCk`, the
  `RequestSizeLimit` of `ImportRt`).
- AB#10950 Test: the declared roles of `ImportCk-1`, `ImportFromCatalog-1` and `ImportRt-1` allow and refuse user and
  service tokens through `CkMethodAuthorizationEvaluator` (`ImportMethods_TheEvaluatorAllowsExactlyTheDeclaredRoles_*`).
- AB#10950 Fix: a failed job of a job method (`CK_IMPORT_FAILED`, `RT_IMPORT_FAILED`, `RESTORE_FAILED`,
  `ARCHIVE_*_FAILED`) carries the error parameter `message` with the job's exception message (at most 2000 characters),
  as the REST job status returns it; before, the method only named the job id. Found on the lane stack (a model compiled
  against an older System). Tests: `ImportCk_Work_FailedJob_*`.
- AB#10950 Fix: the tus endpoint `{tenantId}/v1/tus-upload` accepts the model file upload of `ImportCk-1` / `ImportRt-1`
  (metadata `fileName`, as the SDK sends it); before, it refused every upload without `databaseName` or `archiveRtId` with
  400, so the import methods could not get a `tusFileId`. Found on the lane stack. Tests: `TusUploadMetadataTests`.
- AB#10950 New: a `CK_MODEL_COMPILE_FAILED` refusal of `ImportCk-1` carries the error parameters `errors`, `warnings`
  (JSON, every finding with the members of the REST refusal) and `fileName` next to `details`. Additive.
- AB#10950 New: a `CK_UPGRADE_BLOCKED` refusal of `ImportCk-1` / `ImportFromCatalog-1` carries the error parameters
  `blockers` and `updateSet` (JSON, the members of the REST refusal) next to `details`, so method callers print the same
  blocker list as after a REST refusal. Additive.
- AB#10950 New (Feature AB#5706 F6.1): handlers of `ImportCk-1`, `ImportFromCatalog-1` and `ImportRt-1`. They enqueue the
  REST job type through the new operation variants `IImportModelJob.ImportCkForOperationAsync` /
  `ImportRtForOperationAsync` (no retry, at most once, cache streams cleared whatever the outcome). The CK methods queue the
  job only after the asset repository accepted the import (`CkImportPreCheckRequest`) and only with the keys it answered;
  the upload and the staging key are deleted whatever the answer. `ImportRt-1` passes subject, roles, client id and principal
  kind as REST and refuses a caller without `sub`. Docs: `docs/repository-methods.md`. Tests:
  `TenantRepositoryImportHandlerTests`, `ImportModelJobForOperationTests`.

- AB#10950 New (System.Bot 3.10.0, Feature AB#5706 F6.1): `TenantRepository` declares `ImportCk-1`,
  `ImportFromCatalog-1` and `ImportRt-1` (roles as the REST endpoints; handlers follow in the same Feature), and
  `Restore-1` gets the optional `overrideForeignOwnership` (gate `TenantManagement`, as REST) and the result members
  `failedArchives`, `notCheckedRollups` and `warnings` with the rules of the job API, so octo-cli and MCP can report a
  restore through the method exactly as through `system/v1/jobs`. Docs: `docs/repository-methods.md`. Tests:
  `TenantRepositoryJobMethodHandlerTests.Restore_*`, `JobsForOperationTests.RestoreSummary_*`,
  `SystemBotCkLanguage2Tests`.

- AB#10868 Fix (breaking: fixup scripts are off by default): `RunFixupScripts` runs no fixup script unless the operator
  sets `Bot:FixupScripts:Enabled` to `true` (environment `OCTO_BOT__FIXUPSCRIPTS__ENABLED`, chart value
  `services.bot.fixupScripts.enabled`). A fixup script runs with the service's MongoDB admin account, so a `Fixup` written
  by any principal allowed to write it could run with rights beyond its tenant on an administrator's routine run. While the
  switch is off, `POST {tenantId}/v1/jobs/run-fixup-scripts` answers `400 FixupScriptsDisabled` and enqueues nothing (the
  `TenantManagement` gate still answers first), and a fixup job that runs anyway (queued earlier) runs no script, changes
  no fixup and logs only the number of pending fixups. Missing, empty or malformed values count as off. Docs:
  `docs/system-bot-ck-model.md` ("Fixup scripts are off unless the operator switches them on"), README role table.
  Tests: `FixupScriptsSwitchApiTests`, `RepositoryFixupServiceSwitchTests`.

- AB#10656 Fix: a failed mongorestore or mongodump run no longer puts the command line, internal paths, the connection
  string or the database account into the job error (`errorMessage`): it names the step and the tool's own error text
  (`Restore failed in step mongorestore: …`), keeps the ClearCache warnings, and the full detail goes to the bot log.
  The same replacement covers the mongorestore error a `RESTORE_SYSTEM_MODEL_REFUSED` message embeds when the dump's
  CK models could not be read for the check. The replacement also covers URIs of any scheme, unquoted paths with spaces
  in a folder name, the account the command names and the appended tenant-notification warnings; a missing or empty
  uploaded backup file is reported with its tus file id instead of its path. The cause is chosen by an allow-list
  (`Restore failed in step mongorestore: <cause>`, the last clause of the tool's `Failed:` line cut before any word that
  could name a path, URI, host, port or account, else `the tool reported an error, see the service log`), the
  tenant-notification warnings are appended as fixed texts, and any other exception of a dump, restore or pre-sweep
  restore job (also at the `Restore-1`/`Dump-1` operation check) fails it with `<Restore|Dump> failed: internal error,
  see the service log`; a failed native archive dump names only the allow-listed cause of the storage error.
  Docs: README "Restore: refused service-managed CK models", `docs/repository-methods.md`. Tests:
  `RestoreRepositoryJobTests.Run_MongorestoreFailure*`, `RestoreRepositoryJobTests.Run_BackupFile*`,
  `RestoreRepositoryJobTests.AbuseCase*`, `DumpRepositoryJobTests.Run_FailedMongodump_*`,
  `DumpRepositoryJobTests.AbuseCase5_*`, `PreSweepDumpRestoreJobTests.RestoreJob_MongorestoreFails_*`,
  `PreSweepDumpRestoreJobTests.AbuseCase*`, `DumpRepositoryNativeTests.AbuseCase1_*`,
  `DumpRepositoryJobForOperationTests.AbuseCase5_*`, `JobsForOperationTests.AbuseCase5_*`.
  A `RESTORE_SYSTEM_MODEL_REFUSED` refusal is rebuilt by an allow-list too (`JobErrorText.RefusalCause`): code,
  tenant id, each refused `System`/`System.*` model id with its reason tag of the known set and a fixed text per reason,
  or the fixed host-cannot-check sentence; the engine's detail texts stay in the bot log. Tests:
  `RestoreRepositoryJobTests.AbuseCase6_*`, `PreSweepDumpRestoreJobTests.DumpKeyMissingMarker_*`,
  `JobErrorMessageApiTests` (a failed job's status and download return only the job error message, never Hangfire's
  `ExceptionDetails` or inner exceptions).
  A format-2 restore that cannot load its archive data no longer puts the storage's reason into the job error (it
  can name a storage node, host or address): readiness and disk headroom are named in fixed words from their flags
  and numbers, the staging-area reason and a container read error by the allow-list; the full reason is logged as
  an error. An account after `user`/`account` in the clause the cause drops (`authenticate user: alice`) or glued to
  the keyword (`user(alice)`) no longer passes. The allow-list moved to `JobErrorText`. Tests:
  `RestoreRepositoryNativeTests.AbuseCase8_*`, `RestoreRepositoryJobTests.AbuseCase9_*`.
- AB#10636 Fix (security): the log lines of `JobTenantAccessGuard` (tenant mismatch, parent-tenant grant, initiator-bound
  job of another user, service tokens) name the caller by its client id through the engine's `RtLoggableCaller`
  (sanitized, `none` when missing), never the subject (`sub`). Tests: `JobTenantAccessGuardNoSubjectLogTests`.
- **AB#10592** (security) — the RT import names the caller's client: the consumer enqueues
  `ImportRtCommandRequest.InitiatedByClientId` with a new `IImportModelJob.ImportRtAsync` overload (the older overloads
  stay for queued jobs and name the client `none`), the job hands it to the engine (`RtImportCallerContext.ClientId`),
  and the job's blueprint-lock summary line and the export jobs' preparation lines name `client '<id>'` instead of the
  subject. Export sessions carry the client id too (`ExportCallerContext.Require(..., clientId)`). Needs the engine and
  common-services packages of AB#10592. A rollback of bot-services strands queued imports that use the new
  signature (they fail without retry; run them again), as with the roles overload of AB#10108.
- AB#9286 New: the job answer (`JobDto`) of a restore carries `warnings`, one entry per failed tenant notification (each
  naming the recovery, run ClearCache for the tenant), and an empty list for a repository restore without (`null` for a pre-sweep dump restore without warnings and other jobs); `reason` keeps the joined
  text for clients that do not read the list. A rollup reconcile that failed (`ok: false`) with no failed archive or
  blocking not-checked rollup to explain it is listed as one blocking not-checked entry with cause `ReconcileFailed`, so
  a client that lets notification-only warnings pass still treats such a restore as not fully restored. Needs octo-sdk
  with `JobDto.Warnings`. Docs: README "Restore: services that
  were not told about the tenant", `docs/repository-methods.md`. Tests: `RestoreOutcomeTests`.
- AB#10108 Fix (security): the RT import job hands the caller's roles from `ImportRtCommandRequest.InitiatedByRoleNames`
  to the engine (`RtImportCallerContext.Roles`), which applies the caller's data-permission write rules. New job overload
  `IImportModelJob.ImportRtAsync(…, initiatedByRoleNames, …)`; the older overloads stay for queued jobs and run without
  roles, which the engine judges as a caller without roles (fail closed for types with an enforced write policy). Needs
  the engine and octo-common-services of AB#10108; deploy together with octo-asset-repo-services of AB#10108 (an older
  asset-repo sends no roles, so caller imports into protected types are refused); a rollback of bot-services fails the
  queued imports enqueued with the new signature. Docs: `docs/export-jobs.md`. Tests:
  `ModelCommandsConsumerImportCallerTests` (incl. the Hangfire round trip of null, empty and listed roles),
  `ImportModelJobRtTests`.
- AB#9326 New: a restore the engine refuses because a service-managed CK model of the dump (System, System.*) is not a
  genuine published one fails the restore job (REST restore job, `Restore-1` method, pre-sweep dump restore) with the
  engine's message as it is (`RESTORE_SYSTEM_MODEL_REFUSED`, model, version and reason; never model content) instead of
  the generic mongorestore command details (`JobFailedException.RestoreFailed`). The `Restore-1` method answers
  `RESTORE_FAILED` as for every failed restore. The check itself runs in engine-mongodb; this service needs that engine
  version to refuse anything. Docs: README "Restore: refused service-managed CK models", `docs/repository-methods.md`.
  Tests: `RestoreRepositoryJobTests`, `PreSweepDumpRestoreJobTests`.

- AB#9339 Fix: CK, CK batch and RT imports of a zip with a `.json` entry import that entry as JSON instead of failing
  with "No file to extract"; a `.yml` entry is accepted like `.yaml`, JSON wins when a zip has both, and a zip without a
  model entry fails with a message naming `.json`, `.yaml` and `.yml`. Also fixes AB#8572.

- AB#9118 Docs: `docs/index-upgrade.md` records the staging measurement of the index upgrade (2026-11-25: whole run about
  16 minutes, largest tenant 14 minutes for one collection of 885,240 documents, about 15-16 s per index per 100,000
  documents, slower MongoDB for every tenant of the cluster, no errors). The production rollout procedure now derives
  from it the window length, the quiet time, the memory and disk check, the chart values per cluster, the Dash0 check
  and a stop procedure during a window.
- AB#9709 New: the index upgrade reports its runs at the shipped log level, so Dash0 shows them without a log level
  change. Each sweep (after-deploy or window) logs `IndexUpgrade run started:` and `IndexUpgrade run ended: {Result}` with
  the tenant count, the jobs enqueued and the duration; each tenant job that ends without a deferral retry logs
  `IndexUpgrade tenant ended: {Result}` with status, duration and index counts. Result is `Completed`, `Incomplete` or
  `Failed`; a `Failed` run logs one end line per Hangfire attempt. The events are informational but logged at Warning
  (Error for `Failed`), because bot-services ships Warn and above only: alert rules that count its warnings should exclude
  these prefixes. The names of legacy indexes left moved from the Warning line to an Information line (the run record
  keeps them); the tenant end line of a run that ends `Succeeded` or `NothingToDo` is now Warning instead of Information.
  Details: `docs/index-upgrade.md`.
