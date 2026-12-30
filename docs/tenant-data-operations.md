---
description: Large uploads, restore outcome, rollup validate and repair, dump through the operation handle, scratch tenants.
applies_to: **/Asset/{Tenants,TimeSeries,Operations}/**, ChildTenantAccess.cs
---

# Tenant data operations

## Large uploads: Restore and ImportArchiveData

`Restore` (`Asset/Tenants/RestoreTenant.cs`) and `ImportArchiveData` (`Asset/TimeSeries/ImportArchiveData.cs`) upload through
the SDK's `RestoreRepositoryWithTusAsync` / `StartImportArchiveDataWithTusAsync`, which send the file in parts of 50 MiB by default
(up to 90 MiB with `--part-size-mib`; SDK `BotServiceClientOptions.TusPartSizeBytes`), so a backup of several GB passes the ingress body limit (100 MiB on
the shared environments; before, one PATCH of the whole file was refused with 413 and the command failed later on an
"empty (0 bytes)" file). MCP uses the same SDK methods.

- **`-ps/--part-size-mib <n>`** (both commands, 1 to 90, default 50) sets the part size for this run. The commands receive
  `IOptions<BotServiceClientOptions>` and assign the value before the upload (the bot client reads the same options object);
  `TusUploadSupport.ApplyPartSize` turns an out-of-range value into a `ToolException` before anything is sent. There is no
  config-file or environment setting.
- **A refused upload** surfaces as the SDK's `TusUploadException` (status, part number, offset, e.g. "Upload of part 3 of 70
  (offset 104857600, at most 52428800 bytes) was refused: 413 RequestEntityTooLarge"). `Runner` logs the message (exit -3);
  no job is started. A lost connection is retried by the SDK from the server's offset.
- **Progress** is logged by `UploadProgressLogger`: one line per 5 percent or after 30 quiet seconds, with sent / total size
  and the average rate (the SDK reports about once per MiB).
- Tests: `TusUploadCommandTests` (fake `IBotServicesClient`: part size option, refusal, progress). The tus test server lives in
  the SDK tests (internal there); the wire behaviour (parts, 413, resume) is tested in the SDK, not repeated here.

## Restore outcome

`Restore -w` reads the finished job (`JobDto`: `Outcome`, `FailedArchives`, `NotCheckedRollups`, derived `HasWarnings`) and does not print a
plain "restored" when the restore only partly succeeded. `RestoreOutcome.ThrowIfWarnings` logs every failed archive and every blocking
not-checked rollup as an error and ends with a `ToolException` (exit -5): `Tenant 'x' (database 'y') restored with N failed archive(s): <ids>;
M rollup(s) not checked: <id> [Cause]. The tenant is not fully restored.` (`restored with warnings` when only rollups are blocking).
Informational not-checked rollups (never activated) are logged as `not checked (info)` and do not change the result. A bot without these
fields (older bot, no `-w`) behaves as before.

Every job command that waits (`JobOctoCommand.WaitForJob`: `Restore`, `Dump` through the job API and the other `-w` job commands) prints
each warning of the finished job as a warning line `Job '<id>' warning: <text>` (`JobWarnings.Of`): the entries of `JobDto.Warnings`, or,
from a bot that does not send that list, `JobDto.Reason` of a job whose outcome is `SucceededWithWarnings`. A restore whose only warnings
are such texts (for example "run ClearCache for the tenant" after a failed tenant notification) is not a failure: after the warnings it
logs `Tenant 'x' (database 'y') restored with N warning(s); do what the warning(s) above say` instead of the generic `restored with
warnings` and exits **0** (`RestoreOutcome.ThrowIfNotFullyRestored` returns `true`), when the bot sent `JobDto.Warnings`. From a bot that
puts the text into `Reason` only, the warning is printed, but the restore ends as before (generic `restored with warnings`, exit -5): such a
bot reports a failed rollup reconcile without a not-checked entry, so the CLI cannot tell it apart. A failed archive or a blocking not-checked rollup (also the bot's entry with cause
`ReconcileFailed` for a rollup reconcile that failed) still ends with the `ToolException` above and exit -5, also when warnings were printed. The `ReconcileFailed` entry names no rollup; it is printed as `Rollup reconcile FAILED [ReconcileFailed]: <failed step>` and listed in the exception as `rollup reconcile failed: <failed step>`. Tests: `RestoreOutcomeTests` (`*Warning*`, exit
codes through the real `Runner`), `DumpMethodCommandTests` (`Dump_ThroughTheJobApi_*`); `RestoreOutcomeContractTests` feeds the wire JSON captured in the bot tests (failed archive, clean, informational) through the real `BotServicesClient` into the command.

## Archive commands run the System.StreamData methods

The archive write commands of `Asset/TimeSeries/` call the CK methods of `System.StreamData` through the method clients
generated in `GraphQlDtos` (`construction-kits.yaml`: `System.StreamData-[1.30,2.0)`). The call goes to the asset repository
of the context's tenant (GraphQL mutation `runtime.systemStreamData<Type>s.<method>`), which runs the handler. Command names,
arguments, confirmations and output are unchanged. The reads (`ListRollupsForArchive`, `ListRecomputeJobs`), the rollup check
and repair (`ValidateRollups`, `RepairRollups`, `GetRollupRepairStatus`), `EnableStreamData` / `DisableStreamData` and
`ExportArchiveData` / `ImportArchiveData` (bot services) stay REST.

| Command | CK method (`System.StreamData/…`) | Notes |
|---|---|---|
| `ActivateArchive` / `DisableArchive` / `EnableArchive` / `RetryArchiveActivation` | `Archive.Activate-1` / `Disable-1` / `Enable-1` / `RetryActivation-1` | on the client of the archive's concrete type |
| `DeleteArchive` | `Archive.DeleteArchive-1` | confirmation as before; a result other than `true` ends the command (exit -3) |
| `AddArchiveColumn` | `Archive.AddColumn-1` | |
| `AddComputedColumn` / `RemoveComputedColumn` / `UpdateComputedColumnFormula` | `Archive.AddComputedColumn-1` / `RemoveComputedColumn-1` / `UpdateComputedColumnFormula-1` | `-r` takes `Boolean`, `Int`, `Int64`, `Double`, `DateTime` (case-insensitive); another value ends the command before any call; `-w` follows the backfill in the job list as before |
| `RetryComputedColumnBackfill` | `Archive.RetryComputedColumnBackfill-1` | prints the queued job as before |
| `FreezeRollupArchive` / `UnfreezeRollupArchive` / `RewindRollupWatermark` | `RollupArchive.Freeze-1` / `Unfreeze-1` / `RewindWatermark-1` | |
| `RecomputeArchive` | `RollupArchive.Recompute-2` | asynchronous; the command follows the operation (below) |
| `BackfillRollup` | `RollupArchive.BackfillFromSource-2` | asynchronous; the command follows the operation (below) |

`ArchiveMethodCall` (in `Commands/Implementations/Asset/TimeSeries/`) runs every call:

- **Role.** Every method requires the role `StreamDataAdmin` (scope `octo_api`), the same rule as the REST endpoints; a caller
  without it gets `METHOD_FORBIDDEN` (exit -3).
- **Archive type.** The lifecycle and column methods are declared on the abstract `Archive` and run through the client of the
  concrete type (`RawArchive`, `TimeRangeArchive`, `RollupArchive`). The command reads the archive's `ckTypeId` first
  (`GraphQlConstants.GetArchiveCkTypeById`) and compares its version-less form (`System.StreamData/RollupArchive-1` is a
  rollup). An unknown archive ends the command before any write (`Archive '<id>' not found.`), an entity of another type
  too (`Archive '<id>' is of type '<ckTypeId>', which is no RawArchive, TimeRangeArchive or RollupArchive.`). The three
  generated clients implement `IArchiveMethodClient` (`GraphQlDtos/ArchiveMethodClients.cs`, partial declarations over the
  generated code). The rollup commands call `RtRollupArchiveMethodClient` directly; an id that is no rollup ends with
  `METHOD_TARGET_NOT_FOUND`. A value that is no runtime id ends the command before any call.
- **No REST fallback.** A service whose tenant lacks the methods (GraphQL validation fails, or `METHOD_HANDLER_NOT_AVAILABLE`)
  ends the command with a message that names System.StreamData 1.30.0 and that nothing was changed (exit -3).
- **Errors.** A declared error ends the command with `CODE: message (parameters)`, e.g.
  `STREAMDATA_INVALID_TRANSITION: … (archiveRtId=…, attemptedTransition=disable, fromStatus=Created, message=Cannot disable
  archive '…' from status Created.)` (exit -3). Other refusals (`METHOD_FORBIDDEN`, `METHOD_TARGET_NOT_FOUND`,
  `METHOD_TIMEOUT`) end the same way through the Runner.
- **RecomputeArchive** starts `Recompute-2` (an operation handle at once) and waits for the operation, as the blocking REST call
  did (at most 30 minutes; the tenant token is refreshed before every read). It prints the same job line as before
  (`Recompute job <id>: state=…, rows=…, windows=…, duration=…ms, lastProgress=…, error=…`). A job that ended Failed
  (`STREAMDATA_RECOMPUTE_FAILED`, also a refused precondition such as a rollup that is not activated) is read from the archive's
  recompute jobs and printed with `state=Failed`; the command still exits with 0, as with REST (decided 2026-11-28; a stricter
  exit code is a later decision). After the 30 minutes the command ends with exit -3 and names the operation id and
  `ListRecomputeJobs`; the recompute goes on.
- **BackfillRollup** starts `BackfillFromSource-2` and reads the operation until it names the queued job (progress stage
  `QUEUED`, parameter `jobRtId`, at most one minute), then prints the queued line as before. A source archive without data
  prints the no-op line; a backfill that already ended before the first read prints its final job line instead of the queued
  one. When no job is named within the minute the command warns (operation id, `ListRecomputeJobs`); with `-w` it then keeps
  waiting on the operation. With `-w` it follows the operation (30 minutes) and prints the final job line; when the
  operation ends as `METHOD_OUTCOME_UNKNOWN` (the asset repository restarted, the queued work goes on) the wait continues on
  the job list (`PollUntilTerminalAsync`), with the stream data client's token refreshed before every poll.
- **BackfillRollup exit codes.** Without `-w` the command exits with 0 once the backfill is queued (also when it already
  ended, whatever its state). With `-w` it exits with 0 only when the job ends `Completed` (or the backfill is the no-op of
  a source archive without data); otherwise it ends through `CommandExitException` with a code of its own, so scripts can
  tell the cases apart: `-6` the job ended `Failed` (or in another state than `Completed`; the final job line is printed
  first), or the operation failed with `STREAMDATA_RECOMPUTE_FAILED` without a `jobRtId` parameter (no job to print),
  within the first minute as well as later;
  `-7` the wait timed out after 30 minutes or the operation lost its outcome (`METHOD_OUTCOME_UNKNOWN`) before it named a
  job, within the first minute as well as later (the job may still run; the message names `ListRecomputeJobs`); `-8` the
  followed job is no longer listed for the rollup or the operation ended without a job snapshot. Other errors keep the
  general codes (`-3` refused call, `-4` authentication); without `-w` an operation that fails before it named a job is
  such an error (`-3`).
  Like all octo-cli exit codes they are negative: Linux and macOS shells report them modulo 256 (`-6` = 250, `-7` = 249,
  `-8` = 248); Windows reports the negative value.
  The codes are constants of `BackfillRollupCommand` (`ExitCodeJobFailed`, `ExitCodeWaitTimedOut`,
  `ExitCodeJobNotFound`) and are listed in its help notes. Tests: `RecomputeBackfillMethodCommandTests` (`ExitCode_*`,
  through the real `Runner`).
- **Archive type query.** A tenant without the archive query (no stream data, or no System.StreamData) ends the command with
  the same version message as a missing method (exit -3), before any write; another error of that query (authorization,
  server error) is reported as it is (`Reading the type of archive '<id>' failed: …`, exit -3).

Tests: `StreamDataArchiveMethodCommandTests` (every command sends its method by runtime id and no REST write; the documents
validate against the snapshot of a stream-data tenant, `Fixtures/asset-repo-schema.local-system-streamdata-1.30.json.gz`;
`METHOD_FORBIDDEN`, missing methods, the recorded declared error through the Runner with exit -3, archive type resolution,
result types), `RecomputeBackfillMethodCommandTests` (recorded accepted, succeeded and failed operations,
`Fixtures/assetrepo-streamdata-answer-*.json` from octo-sdk), `AddArchiveColumnCommandTests`,
`ComputedColumnBackfillCommandTests`.

## Rollup validate and repair

`ValidateRollups`, `RepairRollups` and `GetRollupRepairStatus` (`Asset/TimeSeries/`) are the operator check for the rollup state after a
CrateDB restore (DR runbook: `ValidateRollups`, then `RepairRollups` as a dry run, then `RepairRollups --apply --wait`). They call
`IStreamDataServicesClient` (`ValidateRollupsAsync`, `PlanRollupRepairAsync`, `EnqueueRollupRepairAsync`, `GetRollupRepairRequestAsync`;
asset repository `streamdata/rollups/validate|repair`).

- **`ValidateRollups`** is read only: `-id` (optional comma list, default all rollups), `-j` JSON, `-ff/--failOnFindings` (exit -5 when a
  rollup is inconsistent; without it findings are printed and the exit code stays 0). Checks: pointer without rows, rows above the
  pointer, watermark ahead of the rows, missing generation map.
- **`RepairRollups`** is a **dry run by default** (lists the planned steps per rollup, asks nothing, changes nothing). `-a/--apply`
  asks for confirmation (`-y` skips it) and **requests** the repair: the server executes it in the background (nothing runs inside the
  call, so an ingress timeout cannot cut a long recompute) and answers with a request id. `-w/--wait` polls the request (5 s, up to 4 h)
  until Done or Failed and prints the final report incl. the validation after the repair; exit -5 when the request failed, a step failed
  or the tenant still does not validate ok. Without `--wait` the request id is printed. A second `--apply` while a repair is active
  returns the active request. Idempotent.
- **`GetRollupRepairStatus -rid <requestId>`** shows the state (Pending, Running, Done, Failed) and, once ended, the final report;
  `-ff/--failOnFailed` makes a failed request exit -5; `-j` JSON. Read only.
- **NotChecked:** a rollup the validator could not check is never printed as OK. A blocking gap (NoLiveTable, SourceMissing; `isBlocking`) is listed in `Not checked (N):` with `[Cause] reason`, the summary says `N NOT CHECKED`, and `-ff` exits -5 (it follows the report's `IsOk`). A never-activated rollup (NeverActivated, informational) has no data: it is listed separately as `Not checked (informational, N):` / `not checked (info)`, the summary adds `N not checked (info)`, and it neither fails the report nor `-ff`. `RepairRollups` (dry run and applied) prints the rollups it skipped under `Skipped, not repaired because they could not be checked:`.
- Output goes through `RollupConsistencyFormatter` (only report fields are printed). Tests: `RollupConsistencyCommandTests`.

## Dump through the operation handle; GetOperation / ListOperations

`Dump` (`Asset/Tenants/DumpTenant.cs`) runs, for the tenant of the context, the asynchronous CK method
`System.Bot/TenantRepository.Dump-1` (System.Bot 3.7.0, bot services) through `TenantRepositoryDumpClient` and the
SDK's `CkOperationsClient` (`octo-sdk/docs/method-clients.md`, "Asynchronous methods"):

- **Flow**: authenticate the tenant client (it has its own token), call `DumpAsync` (handle), log
  `Dump operation '<id>' accepted`, `WaitForOperationAsync` with `OperationProgressLogger` (one line per change: state,
  stage, percent, `jobId`), refresh the token before every read (`BeforeReadAsync`), download the result's `JobId` with
  `JobOctoCommand.DownloadWithCurrentTokenAsync`. The wait honours `retryAfterSeconds` (1-30 s), no `Thread.Sleep`.
- **Download with a current token** (`JobOctoCommand.DownloadWithCurrentTokenAsync`, used by `Dump`, `DownloadDump`,
  `ExportArchiveData` and the runtime model exports): the wait refreshes only the tenant client's token, while the
  download (`IBotServicesClient.DownloadDumpToFileAsync`, tenant route `{tenantId}/v1/jobs/download` since AB#10948) sends
  the bot client's token. So the bot client's current token
  is applied right before the download request (`EnsureAuthenticated` refreshes it only when it is about to expire); a
  `401 Unauthorized` applies the current token once more and retries the download once (a warning says so); a second 401
  or any other status is thrown. A token the server revoked before it expired is not refreshed, so the retry fails again. Without this a dump longer than the token lifetime
  succeeded on the server and failed in the download.
- **`DownloadDump -id <operationId> -f <file>`** (`Asset/Tenants/DownloadDump.cs`, group Bot Services) downloads the
  file of a dump that already finished, without starting a new one; read only. It reads the operation
  (`CkOperationsClient.GetOperationAsync`) in the tenant of the context and downloads the job of its result only when
  the method is `System.Bot/TenantRepository.Dump-1` and the state is `SUCCEEDED` with a `jobId`; otherwise it ends with a
  `ServiceClientException` (not a dump, not finished yet (`ACCEPTED`/`RUNNING`) with the hint `GetOperation -id <id> -w`,
  a state this client does not know (`CkOperationState.Unknown`) with the hint `GetOperation -id <id>` and no wait, failed
  with the error, no job id) and downloads nothing. An unknown or expired id is `OPERATION_NOT_FOUND` (exit -3). A dump of
  another tenant (`Dump -tid <other>`) runs through the job API and has no operation id, so `DownloadDump` cannot fetch it.
- **Fallback to the job API** (`CkMethodFallback`, shared with the user role commands): only when the call
  was certainly not executed — every GraphQL error carries `extensions.number` (document rejected by validation: asset
  repository without the Dump support or tenant without System.Bot 3.7.0) or the code is `METHOD_HANDLER_NOT_AVAILABLE`; and always for `-tid` other than the context's
  tenant (the method runs only with a token of its own tenant). `METHOD_FORBIDDEN` and other refusals are thrown (Runner,
  exit -3), no fallback. A failed operation (`DUMP_FAILED`, `DUMP_INTERRUPTED`: `ServiceClientException` with the code, a
  readable text and the parameters; `METHOD_OUTCOME_UNKNOWN`: `CkMethodCallException`) downloads nothing.
- **`TenantRepositoryDumpClient`** has exactly the shape the SDK generator emits for the method (`DumpDocument` is pinned
  by `DumpMethodCommandTests` to the generator's text); keep it in step with the generator or replace it by the generated
  `RtTenantRepositoryMethodClient` of GraphQlDtos.
- **`GetOperation -id <operationId> [-w] [-j]`** and **`ListOperations [-m <methodId>] [-s <state>] [--since <time>] [-a]
  [-sk <n>] [-t <n>] [-j]`** (`Asset/Operations/`) read `runtime.operations` of the tenant of the context; text output via
  `OperationText`. Both are in `MachineReadableOutput.CommandNames`: standard output carries only the answer, logs (incl.
  the `-w` progress) go to standard error. `-w` waits until final (exit -3 when FAILED). `Runner` maps `CkOperationQueryException`
  (`OPERATION_NOT_FOUND`, `OPERATION_QUERY_REFUSED`) to one error line, exit -3.
- Tests: `DumpMethodCommandTests` (also the token refresh before the download, the 401 retry and `DownloadDump`; real SDK `TenantClient` against a local listener with answers recorded on a shared test environment;
  every sent document validated against `Fixtures/asset-repo-schema.test-2-system-bot-3.7.json.gz` with
  `AssetRepositoryGraphQlSchema.ValidateAgainstSystemBotAsync`).

## ExportArchiveData and ImportArchiveData through the operation handle (AB#10948)

The bot job API `system/v1/jobs` is deprecated (REST wave `BotJobs1`). `ExportArchiveData` and `ImportArchiveData` run, for
the tenant of the context, the asynchronous CK methods `System.Bot/TenantRepository.ExportArchiveData-1` and
`ImportArchiveData-1` (System.Bot 3.8, the generated `RtTenantRepositoryMethodClient` of GraphQlDtos) through
`Commands/TenantRepositoryMethodRunner.cs` (start, `CkOperationsClient` wait with `OperationProgressLogger`, token refresh
before every read), the same way as `Dump`:

- **Upload once.** `ImportArchiveData` uploads the file first (`UploadArchiveDataWithTusAsync`, tenant tus route) and passes
  the tus file id to the method; when the job API has to be used it starts the job from the same upload
  (`StartImportArchiveDataFromUploadAsync`), never a second upload.
- **Without `-w`** `ImportArchiveData` prints the operation id and ends (read it with `GetOperation -id <id>`);
  `ExportArchiveData` always waits and downloads the result's `JobId` (tenant download route, octo-sdk).
- **Fallback to the job API** (`CkMethodFallback`): a method the service does not offer (validation error or
  `METHOD_HANDLER_NOT_AVAILABLE`) and a tenant other than the context's (`-tid <child>`: the method runs only with a token of
  its own tenant, so parent-tenant administration of a child stays on the job API). `METHOD_FORBIDDEN` and other refusals
  are thrown.
- **`Restore` runs through `Restore-1`** for the tenant of the context since AB#10950 (section "Restore through the
  operation handle").
- **Deprecation warning.** `JobOctoCommand.PreValidate` subscribes to `IBotServicesClient.DeprecatedEndpointUsed` and logs
  one warning per deprecated endpoint the command calls (`GET system/v1/jobs` of a job type without an operation handle,
  or a download that fell back to `system/v1/jobs/download`). Only the running command subscribes: every command is
  constructed at startup and shares the singleton bot client.
- **Still on the job API** (no operation handle yet): `ExportRtByQuery`, `ExportRtByDeepGraph`,
  `RunFixupScripts`, `ReprotectSecrets`, `RestoreSecretSweepDump`. The imports and `Restore` moved to methods with AB#10950
  (next sections).
- Tests: `RepositoryMethodCommandTests` (method path without job API, without `-w`, declared error, fallback without a second
  upload, another tenant, mode mapping, one warning per deprecated endpoint); `TusUploadCommandTests` covers the job API
  path of `ImportArchiveData` (context tenant `parent`).

## ImportCk, ImportRt, ImportFromCatalog and FixAll through the operation handle (AB#10950)

The four import commands run the asynchronous CK methods of `System.Bot/TenantRepository` (System.Bot 3.10) through
`TenantRepositoryMethodRunner`, always in the tenant of the context (they take no `-tid`):

| Command | Method | Upload |
|---------|--------|--------|
| `ImportCk -f <file> [-fbu]` | `ImportCk-1` (`tusFileId`, `fileName`, `forceBreakingUpdate`) | `UploadModelFileWithTusAsync` (tenant tus route of the bot) |
| `ImportRt -f <file> [-r]` | `ImportRt-1` (`tusFileId`, `importStrategy` InsertOnly/Upsert) | same |
| `ImportFromCatalog -cn <c> -m <ids> [--force]` | `ImportFromCatalog-1` (`catalogName`, `modelIds` in dependency order, `forceBreakingUpdate`) | none |
| `FixAll` | `ImportFromCatalog-1`, never forced | none |

- **Without `-w`** the command prints the operation id and ends (`GetOperation -id <id>`); with `-w` it prints the progress
  and the imported model ids (`CkImportResult.ModelIds`) or the job id (`RtImportResult`).
- **Same refusal text as REST.** The runner throws `CkMethodRefusedException` (a `ServiceClientException` that keeps the
  `CkMethodError`) for a declared error. `CkMethodRefusedException.TranslateRefusalAsync` turns a
  `CK_UPGRADE_BLOCKED` with the structured parameters `blockers` / `updateSet` into the `CkUpgradeBlockedException` of the
  REST 409 (`CkUpgradeBlockedException.FromMethodError`, octo-sdk), so `UpgradeGuardReport.LogBlockers`, the joint command
  of `ImportFromCatalog` and the final message are the same for both paths. A bot service without the structured
  parameters (older than AB#10950) reports the one-line `CK_UPGRADE_BLOCKED: ... (details=...)` instead.
  The same holds for `CK_MODEL_COMPILE_FAILED` of `ImportCk` (a source draft that does not compile): the parameters
  `errors` / `warnings` / `fileName` become the `CkModelCompileFailedException` of the REST 400
  (`CkModelCompileFailedException.FromMethodError`), and `CompileFindingsReport.LogFindings` prints one line per finding
  (`[number] file element: text`, errors at ERROR, warnings at WARN) for both paths; before AB#10950 the REST path printed
  the raw problem body. The exception is rethrown after the findings, so both paths still exit -3 (a
  `ServiceClientResultException` in `Runner`), as the REST 400 did before.
- **Fallback to REST by capability, never by HTTP status** (Odin 2026-12-13). `ImportCk` and `ImportRt` first read the
  tenant's CK models (`BotImportMethodCapability`): only a `System.Bot` of 3.10.0 or newer declares `ImportCk-1` /
  `ImportRt-1`; with an older one (or none, or any failed read of the models: GraphQL error, HTTP 401/403/5xx, network or
  HTTP timeout; REST enforces its own role gate) the command uses the REST import before
  anything is uploaded, so an older bot never sees the `fileName`-only tus upload. When the method exists, a refused
  upload (`ServiceClientResultException` 400/403/413, octo-sdk) or a refused call (`METHOD_FORBIDDEN`) is shown and REST
  is not tried. The REST import also runs when no handler is live after the upload (`CkMethodFallback.IsMethodUnavailable`;
  the upload expires on the bot). `ImportFromCatalog` and `FixAll` upload nothing and fall back only on
  `IsMethodUnavailable`. The REST paths are `POST {tenantId}/v1/models/ImportCk`, `.../ImportRt` or
  `.../ImportFromCatalogBatch`, as before, followed by the job status poll.
- **Exit codes.** A refusal at the start exits -3 as the REST refusal does; an operation that fails after the start
  (`CkMethodRefusedException.AfterStart`, e.g. `CK_IMPORT_FAILED`) exits -5 like a failed job of the job API. The command logs one deprecation warning per endpoint (`JobOctoCommand.ReportDeprecatedEndpoint`, the
  same per-run set as the bot client's warnings).
- `CatalogImportMethod` holds the catalog import shared by `ImportFromCatalog` and `FixAll`.
- Tests: `CkImportMethodCommandTests` (method path without REST and job status, force flag, same blockers and message as
  the REST refusal, declared error of the operation, REST fallback with one warning, strategy mapping, FixAll never forces).
  The REST-path tests (`ImportConstructionKitModelTests`, `ImportFromCatalogCommandTests`, `FixAllCommandTests`,
  `JointImportCommandTests`, `CkUpgradeGuardImportCommandTests`) run against `LegacyTenantRepository`, a tenant whose
  services answer every method call with `METHOD_HANDLER_NOT_AVAILABLE`.


## Restore through the operation handle (AB#10950)

`Restore` in the tenant of the context uploads the file to the tenant tus route of the bot (`UploadRestoreFileWithTusAsync`)
and runs `System.Bot/TenantRepository.Restore-1` with that upload id.

- **Without `-w`** the command prints the operation id and ends (`GetOperation -id <id>`).
- **With `-w`** it waits for the operation and maps its result (`RtRepositoryRestoreResultRecordDto`) to the job shape
  (`RestoreTenant.ToJob`), so `RestoreOutcome` judges it exactly as a job of the job API: failed archives and blocking
  not-checked rollups end with exit -5, warnings are printed with their summary (section "Restore outcome").
- **The 404 window.** While the restore drops and re-attaches the tenant of the context, the asset repository answers the
  operation poll with HTTP 404 `Tenant '<id>' does not exist.` (`TenantAuthorizationMiddleware`). The wait reads through
  exactly that answer for exactly that tenant (`CkOperationReadFailures.IsTenantDoesNotExist`, octo-sdk), at most
  `CkOperationWaitOptions.ReadFailureTolerance` (10 minutes, counted from the first failed read in a row; a successful read
  starts the count again). A longer gap ends the wait with `CkOperationReadFailureToleranceExceededException` ("state is
  unknown"; read it later with `GetOperation`). Every other 404, another tenant's message and every other status fail at
  once. The final state comes only from the operation: a restore whose operation ends `FAILED` after the window is a failure.
- **Restore-1 only from System.Bot 3.10.0** (Odin 2026-12-13). `Restore-1` exists in 3.9.0 too, but its result lacks the
  rollup and warning lists. After the upload the command reads the tenant's CK models (`BotImportMethodCapability`); below
  3.10.0, without `System.Bot` or when the read fails, the job API restores from the same upload and `RestoreOutcome`
  judges the job with its exit codes, as before AB#10950.
- **Fallback to the job API** from the same upload (`StartRestoreFromUploadAsync`, no second upload, the foreign-ownership
  override passed through) when the service lacks the method (`METHOD_HANDLER_NOT_AVAILABLE`). Another tenant (`-tid`)
  uses the job API as before (`RestoreRepositoryWithTusAsync`).
- Tests: `RestoreMethodCommandTests` (operation result without job API, without `-w`, the 404 window then success, the 404
  window then `FAILED`, other 404 / other tenant / 503 fail, the bound, the fallback without a second upload, failed archives
  and warnings through `RestoreOutcome`, System.Bot 3.9.0 / none / failed read to the job API with the same upload). `RestoreOutcomeTests`, `RestoreOutcomeContractTests` and `TusUploadCommandTests`
  run in context `system` and so cover the job API path.

## Index upgrade state and start

`GetIndexUpgradeState [-tid <tenant> | -all] [-j]` and `StartIndexUpgrade -tid <tenant>` run the synchronous CK methods
`System.Bot/TenantRepository.GetIndexUpgradeState-1` and `StartIndexUpgrade-1` (System.Bot 3.11.0, generated
`RtTenantRepositoryMethodClient`) through `IndexUpgradeMethodCall`.

- **One token, one tenant.** Every call goes to the tenant of the context with its own token. Another tenant travels only as
  the parameter `targetTenantId`; the bot service checks it. There is no token exchange and no `ChildTenantAccess` here: after
  an exchange the caller is no longer a user of the system tenant, who alone can start while the build window is closed.
- **`-all`** reads the tenants of the installation (`GetAllTenantsAsync`, answered by the system tenant only; on a 403 the
  direct children, `GetTenantsAsync`) and calls once per tenant, the tenant of the context first. A tenant that cannot be
  read is listed with its reason, the others are still read, exit -3 at the end. A failed login ends the command.
- **No fallback.** A context tenant without the methods, or without a running handler, ends with one message that names
  System.Bot 3.11.0 (`IndexUpgradeUnavailableException`, exit -3); `-all` makes no further call then.
- **Who reaches which tenant** is decided by the service: a user the own tenant and its direct children, a user of the system
  tenant every tenant, a client-credentials login or a delegated token only the tenant of the context. Every other target gets
  the same `METHOD_FORBIDDEN (reason=not-authorized)`, whether it exists or not, so the CLI cannot say more.
- **Manual start on a shared cluster.** Do not start by hand on a shared staging or production cluster before an octo-mesh chart
  with the value `services.bot.indexUpgrade.maxConcurrent` is deployed there: only the value 0 stops a job started by hand, and
  an older chart cannot set it. The command help says so; the CLI cannot check it.
- **Refusals** print code, text and parameters (exit -3), e.g. `INDEX_UPGRADE_WINDOW_CLOSED` with `reason=window-closed`.
- `GetIndexUpgradeState` is in `MachineReadableOutput.CommandNames`; the shape of its JSON is defined in `IndexUpgradeText`.
- A tenant without any paging index (empty or missing database) is `upgraded` with 0 of 0 collections; the text output says so.
- These commands show only the paging index upgrade, not every index a model declares; that is `GetIndexStates`
  ([ck-models-and-blueprints.md](ck-models-and-blueprints.md)).
- Tests: `IndexUpgradeCommandTests` (real SDK `TenantClient` against a local listener; every call must go to the tenant of the
  context).

## Create with a blueprint

`Create --blueprint <Name>-<version>` (`-b`) sends `blueprintId` with the create call
(`IAssetServicesClient.CreateTenantAsync(child, db, scratch, blueprintId)`). The asset repository creates the tenant and applies
the catalog blueprint in one transaction: when the blueprint is unknown or fails, it aborts, leaves no tenant behind and answers
400 ("Blueprint application failed: ..."), which `Runner` prints as one error line with exit -3; the current user is then not
provisioned. Without `--blueprint` the command makes exactly the calls it made before (the SDK sends no `blueprintId`
parameter). It combines with `--database`, `--scratch` and `--no-provision`. Tests: `CreateTenantBlueprintCommandTests`
(argument wiring, order create-then-provision, failure path through the real SDK client against a local listener and `Runner`).

### Starter tenant: default LLM cap (AB#8452)

When the context's tenant is the system tenant (`octosystem`, or `system`, case ignored) and the blueprint is
`System.Ai.Starter-<version>`, `Create` then calls `IAiServicesClient.ApplyStarterDefaultSpendCapAsync(child)`
(AI service, `POST system/v1/aiSpendCaps/<child>/starterDefault`), as MCP `create_tenant starter=true` does. The order is
create (with the blueprint), cap, then the provisioning of the current user. The cluster configuration decides the amount
(`StarterSpendCap:DefaultTenantSpendCapEur`); the outcome is logged: `created` (key source and EUR per month), `exists`
(an existing cap is never changed) or `notConfigured` (warning, nothing written). Rules:

- Other blueprints, other parent tenants and `Create` without `--blueprint` make no AI call.
- The endpoint takes only a person login of the system tenant with `TenantManagement`. In a client-credentials session
  (no refresh token, e.g. `--scratch`) the command does not call it and warns, naming `SetAiSpendCap`.
- With a person login the context needs the AI service URL; without it the command stops before the tenant is created. A
  client-credentials session makes no AI call and needs none.
- When the cap call fails, the tenant exists: the error names `SetAiSpendCap -t <child> -c <EUR> -ks CentralKey -r <reason>`
  (and `ProvisionCurrentUser -ttid <child>`, which then did not run) and the command keeps the call's exit code.

Tests: `CreateTenantStarterCapCommandTests`.

The same rules apply to `InstallBlueprint System.Ai.Starter-<version> --child-tenant-id <child>` from a context of the
system tenant: after a successful install into the child, the command calls `starterDefault` for the child (the
endpoint creates the cap once, so a repeated install changes nothing). Until a starter tenant can be created with its
blueprint in one call (AB#10065: the System.Communication model reaches a new tenant only after the create commits), the
CLI path of a starter tenant is `Create -tid <child>` followed by this install. `--child-tenant-id` checks that the tenant
is a descendant of the context's tenant (`ChildTenantCheck`, shared with the client role commands) and installs with the
caller's token for the child (`IChildTenantAccess`: a user session exchanges the context's token, a client-credentials
session uses the client's mirror there). An install without `--child-tenant-id`, into a child of another parent or of
another blueprint sets no cap. Tests: `InstallBlueprintStarterCapCommandTests`.

## Scratch tenants: an agent works in and cleans up what it creates

An agent that creates throw-away child tenants with a client-credentials client no longer needs a human device-code login per tenant.

- **`Create --scratch` (`-sc`)** creates the tenant as a scratch tenant (`scratch=true` to the asset repository, `ScratchTenantMarker` in the system tenant
  configuration): the creating client's **mirror** in the child becomes administrator (`TenantOwners`). The current user is not provisioned (a service
  token has no user). The service accepts it only for a client-credentials token of the direct parent with `TenantManagement`; the client must be
  flagged `AutoProvisionInChildTenants` (`AddClientCredentialsClient -apic`), or it has no mirror there and gets nothing. **There is no `Restore --scratch`**: restore into a tenant created with `Create --scratch` using the child (mirror) token - the scratch record lives
  outside the tenant database and survives the restore; a plain restore writes no scratch record. `GetTenants` shows `isScratch`, `scratchCreatorClientId`,
  `scratchCreatedAtUtc`, `scratchAccessRevoked`.
- **Working in the child:** a context for the child tenant plus `LogInClientCredentials` with `OCTO_CLI_CLIENT_ID` / `OCTO_CLI_CLIENT_SECRET` of the
  mirror (its own secret from `RotateMirrorSecret`, or - while the child still accepts the inherited parent secret - the parent client's secret) gives the usual
  child token; all existing verbs and the MCP tools then work in the tenant.
- **`Delete --disable-features` (`-df`, requires `-y`)** switches off every capability the tenant has enabled - AI Services, Communication, Reporting,
  Stream Data, in that order - with *the caller's token for that child tenant*, prints what it disabled, then deletes the tenant. The capability
  endpoints belong to the tenant's own administrator (a parent token is refused there), so `ChildTenantAccess` gets the child token: a
  client-credentials session with `OCTO_CLI_CLIENT_ID` and `OCTO_CLI_CHILD_CLIENT_SECRET` (the mirror's own secret; else `OCTO_CLI_CLIENT_SECRET`, the inherited parent
  secret, which stops working once the child no longer accepts it) requests `client_credentials` with `acr_values=tenant:<child>`
  (`IAuthenticatorClient.RequestClientCredentialsTokenForTenantAsync`); a user session exchanges its token (RFC 8693). The context's own token is never
  the fallback. It never deletes archives: when Stream Data stays enabled because archives are activated, the command lists them, does **not**
  delete the tenant and fails (`DisableArchive` keeps the data, `DeleteArchive` removes the archive). The orchestration is the SDK's
  `TenantFeatureDisabler`, shared with the MCP tool `delete_tenant` (`disableFeatures`).
- Tests: `ScratchTenantCommandTests` (Create flag, Delete with and without `--disable-features`, order, archives, child token for service and user sessions).
