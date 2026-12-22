# Changelog

## 3.11.0 - 2026-12-22

_Required bump level: minor._

### Added

- `TenantRepository` gets two static synchronous methods (`handler: service`, roles `TenantManagement`;
  AB#9301, Feature AB#10603). The optional parameter `targetTenantId` names the tenant to act on, default the tenant of the
  call; the handler allows a user of the direct parent tenant or of the system tenant and refuses every other target:
  - `GetIndexUpgradeState-1`, result record `IndexUpgradeStateResult`: the paging index upgrade per
    collection, the last run, and the pending or running job of the tenant;
  - `StartIndexUpgrade-1`, result record `IndexUpgradeStartResult` (`JobId`, `IsNew`), declared errors
    `INDEX_UPGRADE_WINDOW_CLOSED` and `INDEX_UPGRADE_SWITCHED_OFF`.
- Records `IndexUpgradeStateResult`, `IndexUpgradeCollection`, `IndexUpgradeLastRun`, `IndexUpgradeStartResult`;
  attributes `IndexUpgrade.*`.

### Compatibility

- Additions only: no element removed or renamed, `ckLanguage` stays 2, dependency `System-[2.5,3.0)` unchanged.
- `minEngineVersion` as in 3.10.0 (own minimum 3.5.67, 3.5.71 through `System`). The methods do not declare
  `allowParentTenantAdministration` on purpose: the key would raise it to 3.5.108, and an older engine cannot load a tenant
  that holds such a model.

## 3.10.0 - 2026-12-13

_Required bump level: minor._

### Added

- `TenantRepository` gets three static methods (`execution.mode: async`, `handler: service`; AB#10950, Feature AB#5706
  F6.1), each returning an operation handle:
  - `ImportCk-1` (`tusFileId`, optional `fileName`, optional `forceBreakingUpdate`), roles `DataModelManagement`, result
    record `CkImportResult`, declared errors `UPLOAD_NOT_FOUND`, `CK_MODEL_COMPILE_FAILED`, `CK_SERVICE_MANAGED_MODEL`,
    `CK_UPGRADE_BLOCKED`, `CK_IMPORT_INVALID`, `CK_IMPORT_FAILED`, `CK_IMPORT_INTERRUPTED`;
  - `ImportFromCatalog-1` (`catalogName`, `modelIds`, optional `forceBreakingUpdate`), roles `DataModelManagement`,
    result record `CkImportResult`, declared errors `CK_SERVICE_MANAGED_MODEL`, `CK_SYSTEM_INCOMPATIBLE`,
    `CK_UPGRADE_BLOCKED`, `CK_CATALOG_MODEL_NOT_FOUND`, `CK_IMPORT_INVALID`, `CK_IMPORT_FAILED`, `CK_IMPORT_INTERRUPTED`;
  - `ImportRt-1` (`tusFileId`, optional `importStrategy`), roles `DataModelManagement` or `TenantManagement`, result
    record `RtImportResult`, declared errors `UPLOAD_NOT_FOUND`, `CALLER_IDENTITY_REQUIRED`, `RT_IMPORT_FAILED`,
    `RT_IMPORT_INTERRUPTED`.
- `Restore-1`: optional parameter `overrideForeignOwnership` (row M2, Minor); its result record `RepositoryRestoreResult`
  gets the optional members `FailedArchives` (`RestoreFailedArchive`: `ArchiveRtId`, `Reason`), `NotCheckedRollups`
  (`RestoreNotCheckedRollup`: `RollupRtId`, `Cause`, `Reason`, `IsBlocking`) and `Warnings`.
- Records `CkImportResult`, `RtImportResult`, `RestoreFailedArchive`, `RestoreNotCheckedRollup`; attributes
  `CkImport.ModelIds`, `RepositoryRestore.FailedArchives`, `RepositoryRestore.NotCheckedRollups`,
  `RepositoryRestore.Warnings`, `RepositoryRestore.ArchiveRtId`, `RepositoryRestore.RollupRtId`,
  `RepositoryRestore.Cause`, `RepositoryRestore.Reason`, `RepositoryRestore.IsBlocking`; enum `RtImportStrategy`
  (`InsertOnly` = 0, `Upsert` = 1).

### Compatibility

- Additions only: no element removed or renamed, `ckLanguage` stays 2, dependency `System-[2.5,3.0)` unchanged,
  `minEngineVersion` unchanged. Dependents (`System.Communication` 4.x, `System.Ai` 4.x, `Loxone` 5.x) resolve as before.

## 3.9.0 - 2026-11-17

_Required bump level: minor._

### Added

- Attribute `RepositoryRestore.ClearCacheRequired` (Boolean) and the member `ClearCacheRequired` of the record
  `RepositoryRestoreResult`: true when `Restore-1` restored the tenant, but a tenant notification failed after the commit,
  so the services may not have set the restored tenant up. The recovery is a ClearCache of the tenant.

## 3.8.0 - 2026-11-11

_Required bump level: minor._

### Added

- `TenantRepository` gets three static methods (`execution.mode: async`, `handler: service`, roles `TenantManagement`;
  AB#8447, Feature AB#5694 F3.6), each returning an operation handle:
  - `Restore-1` (`tusFileId`, `databaseName`, optional `oldDatabaseName`, optional `restoreArchiveData`), result record
    `RepositoryRestoreResult`, declared errors `UPLOAD_NOT_FOUND`, `RESTORE_FAILED`, `RESTORE_INTERRUPTED`;
  - `ExportArchiveData-1` (`archiveRtId`, optional `fromUtc` / `toUtc`), result record `ArchiveDataExportResult`, declared
    errors `ARCHIVE_EXPORT_FAILED`, `ARCHIVE_EXPORT_INTERRUPTED`;
  - `ImportArchiveData-1` (`tusFileId`, `archiveRtId`, optional `mode`), result record `ArchiveDataImportResult`, declared
    errors `UPLOAD_NOT_FOUND`, `ARCHIVE_IMPORT_FAILED`, `ARCHIVE_IMPORT_INTERRUPTED`.
- Records `RepositoryRestoreResult`, `ArchiveDataExportResult`, `ArchiveDataImportResult`; attributes
  `RepositoryRestore.ArchiveCount`, `RepositoryRestore.FailedArchiveCount`, `RepositoryRestore.SecretsToReEnterCount`,
  `ArchiveData.RowCount`; enum `ArchiveImportMode` (`InsertOnly` = 0, `Upsert` = 1).

### Compatibility

- Additions only: no element removed or changed, `ckLanguage` stays 2, dependency `System-[2.5,3.0)` unchanged,
  `minEngineVersion` unchanged (3.5.67, `execution.mode` was introduced by 3.7.0). Dependents (`System.Communication` 4.x,
  `System.Ai` 4.x, `Loxone` 5.x) resolve as before (range retention).

## 3.7.0 - 2026-11-10

_Required bump level: minor._

### Added

- Type `TenantRepository` (derived from `System/Entity`, no attributes, `derivable: Model`) with the static method
  `Dump-1` (`execution.mode: async`, `handler: service`, roles `TenantManagement`): starts a repository dump of the
  tenant of the call and returns an operation handle (AB#8445, Feature AB#5694 F3.6). Optional parameter
  `includeArchiveData` (Boolean); result record `RepositoryDumpResult` (`JobId`, `DownloadPath`); declared errors
  `DUMP_FAILED` and `DUMP_INTERRUPTED`.
- Record `RepositoryDumpResult` and the attributes `RepositoryDump.JobId` and `RepositoryDump.DownloadPath`.

### Compatibility

- Additions only: no element removed or changed, `ckLanguage` stays 2, dependency `System-[2.5,3.0)` unchanged.
  Dependents (`System.Communication` 4.x, `System.Ai` 4.x, `Loxone` 5.x) resolve as before (range retention).

## 3.6.0 - 2026-11-09

_Required bump level: minor._

### Changed

- Model 'System.Bot': ckLanguage changed '1' → '2' _(minor — CK language version raised; older engines reject the model
  with a clear error)_ (AB#8593, Feature AB#5697 F4.3).
- `AttributeAggregateConfiguration` and `Fixup` declare `derivable: Any` explicitly. ckLanguage 2 changes the default to
  `Model`; without the explicit value both types would be a MAJOR change (row T6, `OCTO-CK200`).

### Compatibility

- The compiled model equals 3.5.0 after the version, `ckLanguage`, `minEngineVersion`, `derivable` and the resolved
  dependency closure are removed (same normalised SHA-256). Ids, attributes, defaults, ownership and the association
  role are unchanged; `visibility` stays `Public` and attribute `access` stays `ReadWrite`.
- `minEngineVersion` 3.5.1 (the CK v2 minimum), published under `ck-models/v3/` only.
- Dependents: `System.Communication` 4.x, `System.Ai` 4.x and `Loxone` 5.x are Compatible (range retention, no rebuild or
  bump). The exact-pinned legacy majors (`System.Communication` 2.x/3.x, `System.Ai` 3.x, `Loxone` 4.x) stay pinned to
  3.4.0 or 3.1.0 as before.
- Not in this release: the System interfaces (`Named-1`, `Enableable-1`) need `System` 2.7, and raising the floor of
  `System-[2.5,3.0)` is a MAJOR (row D1, the published 3.5.0 resolved System 2.5.0). No attribute is tightened: no
  System.Bot attribute is `securitySensitive`, so a tightening would be a MAJOR (row T7).
