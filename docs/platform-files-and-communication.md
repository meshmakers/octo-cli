---
description: Platform file system commands, adapter pool queue, adapters, pipelines, triggers, pools and data flows.
applies_to: **/Implementations/{Communication,Ai}/**, **/Asset/PlatformFiles/**
---

# Platform files and communication commands

## Platform file system commands

`GetFiles`, `UploadFile` and `DownloadFile` (`Commands/Implementations/Asset/PlatformFiles/`) wrap the typed
`IAssetServicesClient.Files` client of the SDK (System.Files: bytes over REST `/{tenant}/v1/files`,
metadata over GraphQL). Files are addressed by root well-known name (default `Files`) plus `/`-separated path,
`DownloadFile` also by `-id <rtId>`. `UploadFile -c fail|replace|keepBoth` maps to `FileConflictMode`;
`DownloadFile` streams to a `.part` file and moves it into place, and refuses to overwrite an existing local file
without `-o`. No tenant feature must be enabled; the MCP counterparts are `list_files`, `upload_file`,
`download_file` (octo-mcp-service). Their reference pages are generated from the command classes like all others.

## Adapter pool queue

`GetAdapterPoolQueue -id <adapterPoolRtId>` and `CancelQueuedExecution -id <adapterPoolRtId> -eid
<executionId>` are the CLI third of the queue surface concept §5 asks for — the same view Refinery
Studio and the MCP server show, all three read one endpoint
(`GET {tenantId}/v1/adapterPool/{id}/queue`; the cancel runs the method `AdapterPool.CancelQueuedExecution-1`). Three things about them are
deliberate and must survive future edits:

- **There is no global queue position and printing one would be wrong.** The pool serves borrowing
  tenants round-robin, so the truthful answer is the pair *position inside its own tenant* +
  *tenants ahead in the rotation*: item 1 of the tenant whose turn is next runs before item 2 of the
  tenant being served now. `AdapterPoolQueueCommandTests` pins that the pair is printed and that the
  word "rank" appears nowhere.
- **`CancelQueuedExecution` cancels a QUEUE entry, never a running pipeline.** An execution that
  already holds a lease comes back as the declared method error `EXECUTION_ALREADY_LEASED` (REST: 409)
  and is reported as its own case — *nothing was cancelled, interrupting it is a different
  operation* — not as a generic failure and never as a success. Collapsing the two verbs would leave
  the operator unsure which one they just performed.
- **An empty queue is an idle pool, not an error**, and the route tenant is the **lending** tenant:
  the pool is its entity, while every entry belongs to a borrowing tenant.

Manual (non-pooled) adapters have no queue at all and therefore no equivalent command — that
asymmetry is intended.

## Communication Services Commands

All communication commands accept plain runtime object IDs (e.g. `69cfa838092b710403248acd`). The SDK client internally constructs composite RtEntityId strings where the server requires them.

### Write commands run the System.Communication methods

The write commands below call the CK methods of `System.Communication` through the method clients generated in
`GraphQlDtos` (`construction-kits.yaml`: `System.Communication-[4.19,5.0)`, together with `System-[2.7,3.0)`, whose
`Configuration` DTOs the communication types derive from). The call goes to the asset repository of the context's tenant
(GraphQL mutation `runtime.systemCommunication<Type>s.<method>`), and the communication controller runs the handler. Command
names, arguments, confirmations and output are unchanged; the reads (`Get*`), `EnableCommunication`,
`DisableCommunication`, `Get/SetCommunicationLifecycle`, `UpdateWorkloadResources` and
`SwitchServiceAccountsToImpersonation` stay REST.

| Command | CK method (`System.Communication/…`) | Notes |
|---|---|---|
| `DeployPipeline` | `Pipeline.Deploy-1` | target = the pipeline; the definition is a sensitive parameter |
| `ExecutePipeline` | `Pipeline.Execute-1` | prints the execution id as before |
| `SetPipelineDebug` | `Pipeline.SetDebugging-1` | |
| `MovePipelinesToAdapter` | `Pipeline.MoveToAdapter-1`, once per pipeline | each pipeline is reported on its own; a declared or platform error of one pipeline (unknown pipeline, `METHOD_TIMEOUT`, ...) is a failed item and the rest still move; only `METHOD_FORBIDDEN` (the caller) ends the command |
| `DeployDataFlow` / `UndeployDataFlow` | `DataFlow.Deploy-1` / `Undeploy-1` | |
| `DeployDeploymentSite` / `UndeployDeploymentSite` | `DeploymentSite.Deploy-1` / `Undeploy-1` | |
| `DeployTriggers` / `UndeployTriggers` | `PipelineTrigger.DeployAll-1` / `UndeployAll-1` | static: every trigger of the tenant, or with `-tids` / `-pid` / `-dfid` only the selected ones (parameters `triggerRtIds` / `pipelineRtId` / `dataFlowRtId`, System.Communication 4.24.0, AB#9387); without an option the 4.19-shaped document without input |
| `DeployWorkload` / `UndeployWorkload` | `DeployableWorkload.Deploy-1` / `Undeploy-1` | on the client of the workload's concrete type |
| `UpdateWorkloadChartVersion` | `DeployableWorkload.SetChartVersion-1` | on the client of the workload's concrete type |
| `CancelQueuedExecution` | `AdapterPool.CancelQueuedExecution-1` | `EXECUTION_ALREADY_LEASED` / `QUEUED_EXECUTION_NOT_FOUND` are reported as before (warning, exit 0) |
| `RotateAdapterServiceAccountSecret` | `Adapter.RotateServiceAccountSecret-1` | the result carries no secret |

`CommunicationMethodCall` (in `Commands/Implementations/Communication/`) runs every call:

- **Role.** Every method requires the role `CommunicationManagement` (and the scope `octo_api`). The REST endpoints let any
  `octo_api` caller through, so a user or client credentials client without the role that used these commands before now
  gets `METHOD_FORBIDDEN` (exit -3). Grant the role before switching a client (for example a CD client) to this octo-cli
  version.
- **Workload type.** The workload methods are declared on the abstract `DeployableWorkload` and run through the client of
  the concrete type (`Adapter`, `AdapterPool` or `Application`). The command reads the workload's `ckTypeId` first
  (`GraphQlConstants.GetDeployableWorkloadCkTypeById`) and compares its version-less form: the server answers
  element-versioned ids such as `System.Communication/Adapter-1`, and a newer model may answer `-2`. An unknown workload
  ends the command before any write (`Workload '<id>' not found.`).
- **Runtime ids.** An argument that is no runtime id ends the command before any call (`<Name> '<value>' is not a valid
  id.`); otherwise the asset repository would refuse the variable in GraphQL validation, which reads like a service
  without the method. The same holds for every id of the trigger selection (`-tids` entries, `-pid`, `-dfid`: `TriggerRtId`,
  `PipelineRtId`, `DataFlowRtId`), and an empty `-tids` list (`-tids ","` or a blank value) is refused locally
  (`TriggerRtIds is empty: ...`), never read as "all triggers". So the 4.24.0 message of a selection only appears when
  the server really lacks the selection parameters (AB#9387).
- **No REST fallback.** A service without the method (the asset repository rejects the document in GraphQL validation, or
  `METHOD_HANDLER_NOT_AVAILABLE`) ends the command with a message that names communication controller services with
  System.Communication 4.19.0. Nothing was changed in that case. Roll out the communication controller with these methods
  before this octo-cli version. With `METHOD_HANDLER_NOT_AVAILABLE` the message also names a controller restart: the
  handler is missing for a moment while the communication controller restarts.
- **Errors.** A declared error of the method prints `CODE: message (parameters)` and exits with -3, as the refused REST call
  did. Platform errors (`METHOD_FORBIDDEN`, `METHOD_VALIDATION_FAILED`, `METHOD_TARGET_NOT_FOUND`, `METHOD_TIMEOUT`) print
  their code and parameters and exit with -3. A success without the result record of `ExecutePipeline`,
  `SetPipelineDebug` or `RotateAdapterServiceAccountSecret` ends with -3 too (`returned no result`).
- **Deployment pipelines.** The workload rollout pipelines run `GetWorkloadsByChart` (REST read, unchanged),
  `UpdateWorkloadChartVersion` and `DeployWorkload`; they judge the two writes by their exit code and only log their
  output. Both commands log the same lines as before; the warning a deploy may return (an explicit Helm value overrode a
  typed sizing setting) is logged at debug level only and stays readable on the workload (`lastDeploymentWarning`).

Tests: `CommunicationWave3MethodCommandTests` (every command: method path, no REST write, refusal, version message,
workload type with element versions `-1`/`-2`, the log lines of the two CD commands), `AdapterPoolQueueCommandTests`,
`RotateAdapterServiceAccountSecretCommandTests`.

### Adapters

| Command | Parameters | Description |
|---------|-----------|-------------|
| `GetAdapters` | `--json` (optional) | List all adapters for the tenant |
| `GetAdapter` | `--identifier <rtId>`, `--json`, `--show-secrets` (optional) | Get adapter configuration; credentials masked unless `--show-secrets` |
| `GetAdapterNodes` | | List available pipeline nodes from connected adapters |
| `GetPipelineSchema` | `--adapterId <rtId>`, `--outputFile` (optional) | Get pipeline JSON schema for an adapter |
| `RotateAdapterServiceAccountSecret` | `--identifier <rtId>`, `--yes` (optional) | Rotate the secret of the adapter's pipeline service account (destructive — prompts) |
| `SwitchServiceAccountsToImpersonation` | `--apply` (optional, default dry run), `--redeployDataFlows <true\|false>` (default true), `--yes`, `--json` | Dry-run or apply the switch of the tenant's pipeline service accounts to impersonation (apply is destructive — prompts) |

#### `RotateAdapterServiceAccountSecret`

Runs the CK method `System.Communication/Adapter.RotateServiceAccountSecret-1` (`RtAdapterMethodClient`, see "Write
commands run the System.Communication methods" above; it needs the role `CommunicationManagement`). Before, it called
`POST {tenantId}/v1/adapter/{adapterRtId}/serviceAccount/rotateSecret`, whose facade runs the same handler. Three
properties of it are deliberate and easy to undo by accident:

- **It is the only supported rotation path.** The secret attribute is runtime state, so a blueprint
  can no longer change a live secret — an attempt fails confusingly. The controller owns both halves
  of the credential (identity client + the tenant's `ServiceAccountConfiguration`), which is why
  neither the CLI nor Studio may reproduce the rotation themselves.
- **The redeploy hint is printed, not swallowed** — as a `Warning`, and the controller's own message
  is relayed verbatim so CLI output and the tenant's audit event cannot drift apart. The adapter
  freezes the credentials into the pipeline's `GlobalConfiguration` at *pipeline registration* and
  never refreshes them, so until `DeployDataFlow` / `DeployPipeline` runs, every pipeline still
  presents the withdrawn secret. Skipping it is what produces "rotation done, still broken".
  When the adapter had no service account at all (`WasCreated`), nothing was invalidated and no
  warning is emitted — a redeploy demand nobody needs is how the real one gets ignored later.
- **No secret is printed**, because the response carries none. Both the controller and
  `Communication.Contracts.Tests` pin that.

#### `SwitchServiceAccountsToImpersonation`

Backs `POST {tenantId}/v1/serviceAccount/switchToImpersonation` via
`ICommunicationServicesClient.SwitchServiceAccountsToImpersonationAsync`. Dry run is the default and
changes nothing; `-a/--apply` runs it after a confirmation (`-y` skips it). Prints one line per
account and a count per outcome (`-j` prints the server report as JSON). Exit codes: server 409
(`OCTO_SERVICEACCOUNTIMPERSONATION__ALLOWSECRETCLEARING` not set) and any `Failed` account or failed
data-flow redeploy give `-5` (the full report is printed first); `SwitchedPendingInvalidation` only
warns that a re-run with `--redeployDataFlows true` completes the switch. The report carries no
secret or token and the command prints only report fields (pinned by tests).

### Pipelines

| Command | Parameters | Description |
|---------|-----------|-------------|
| `GetPipelineStatus` | `--identifier <rtId>`, `--json` (optional) | Get deployment state of a pipeline |
| `DeployPipeline` | `--adapterId <rtId>`, `--pipelineId <rtId>`, `--file <path>` | Deploy pipeline definition (YAML/JSON file) |
| `ExecutePipeline` | `--identifier <rtId>`, `--inputFile <path>` (optional) | Execute a pipeline, returns execution ID |
| `GetPipelineExecutions` | `--identifier <rtId>`, `--json` (optional) | List pipeline execution history |
| `GetLatestPipelineExecution` | `--identifier <rtId>`, `--json` (optional) | Get the most recent pipeline execution; `FailureKind` is shown as `OutcomeUnknown` / `Failed` / `null` |
| `GetPipelineDebugPoints` | `--identifier <rtId>`, `--executionId <guid>`, `--json` (optional) | Get debug points for a specific execution |
| `SetPipelineDebug` | `--identifier <rtId>`, `--enabled <true\|false>` | Enable or disable debug capture for a pipeline |
| `GetPipelineDebug` | `--identifier <rtId>`, `--json` (optional) | Get the debug state of a pipeline |

`GetPipelineExecutions` and `GetLatestPipelineExecution` print the execution JSON through `PipelineExecutionOutput`:
`FailureKind` (octo-sdk `PipelineExecutionDataDto`, kind of the controller) appears as its name - `"OutcomeUnknown"` when a
write was not acknowledged and may have taken effect, `"Failed"` for an ordinary failure, `null` otherwise (no failure, an adapter
that reported no kind, interrupted or offline-buffered executions) - instead of the enum number. Other members keep their
rendering (`Status` stays the number). Tests: `PipelineExecutionFailureKindOutputTests`.

### Triggers

| Command | Parameters | Description |
|---------|-----------|-------------|
| `DeployTriggers` | `-tids` / `-pid` / `-dfid` (optional, at most one) | Deploy all pipeline triggers of the tenant, or only the selected ones |
| `UndeployTriggers` | `-tids` / `-pid` / `-dfid` (optional, at most one) | Undeploy all pipeline triggers of the tenant, or only the selected ones |

### Pools

| Command | Parameters | Description |
|---------|-----------|-------------|
| `GetDeploymentSites` | `--json` (optional) | List all deployment sites for the tenant |
| `DeployDeploymentSite` | `-id <deploymentSiteRtId>` | Trigger deployment-site deploy (operator creates the DeploymentSite CR); workloads deploy separately |

### Data Flows

| Command | Parameters | Description |
|---------|-----------|-------------|
| `DeployDataFlow` | `--identifier <rtId>` | Deploy a data flow |
| `UndeployDataFlow` | `--identifier <rtId>` | Undeploy a data flow |
| `GetDataFlowStatus` | `--identifier <rtId>`, `--json` (optional) | Get aggregated execution status of a data flow |

### Examples

```bash
# List all adapters
octo-cli -c GetAdapters

# Get adapter config as compact JSON
octo-cli -c GetAdapter --identifier 69cfa838092b710403248acd --json   # credentials masked; add --show-secrets for clear text

# Deploy a pipeline from YAML file
octo-cli -c DeployPipeline --adapterId 69cfa838092b710403248acd --pipelineId cc0000000000000000000003 --file pipeline.yaml

# Execute a pipeline and capture the execution ID
octo-cli -c ExecutePipeline --identifier cc0000000000000000000003

# Check data flow status
octo-cli -c GetDataFlowStatus --identifier cc0000000000000000000002

# Enable debug capture for a pipeline
octo-cli -c SetPipelineDebug --identifier cc0000000000000000000003 --enabled true

# Disable debug capture for a pipeline
octo-cli -c SetPipelineDebug --identifier cc0000000000000000000003 --enabled false

# Get pipeline debug state as formatted JSON
octo-cli -c GetPipelineDebug --identifier cc0000000000000000000003

# Get pipeline debug state as compact JSON
octo-cli -c GetPipelineDebug --identifier cc0000000000000000000003 --json
```

## Pipeline state around an update: SavePipelineState, ComparePipelineState

Code: `Commands/Implementations/Communication/PipelineState/`. An update keeps the states, and the comparison proves it. Both
commands only read.

- **File** (`PipelineStateFile`): JSON, `formatVersion` 1, header (tenant, context, asset repository, time), then
  `dataFlows`, `pipelines` and `triggers` sorted by runtime id. No definition, configuration value or secret; the
  definition only as SHA-256. Another format version is refused. Raise the version when a reader of version 1 would
  misread the file.
- **Reads** (`PipelineStateReader`): typed GraphQL queries in pages of 100, so they pass the runtime query guard in
  `Enforce`. An item that appears twice, a `totalCount` that changes between two pages or differs from the number of items
  read ends the command: the data changed while it was read.
- **Missing read right**: with `DataPermissions:DefaultReaders:Mode=Enforce` the asset repository hides the rows from a
  caller without a reader role (`TenantReader`, for example), counts 0 and reports no error, so an empty tenant and a
  missing right look the same. Save and compare therefore stop (`-5`) when not a single data flow, pipeline or trigger is
  readable, and compare refuses a file without items; `--allowEmpty` says that the tenant is empty. `totalCount` is filtered
  too: when a data policy hides only a part, the commands cannot notice it. Save and compare with the same account.
- **Correcting commands** (`PipelineStateCorrections`): below a difference the comparison shows the existing commands that
  correct it. It never runs them. They encode these rules of the communication controller:
  - a pipeline is undeployed only with its whole data flow, so the commands that start its other pipelines again stand below
    `UndeployDataFlow`: the ones saved as running, also when they are stopped now, and running ones the file does not decide
    about (new ones, or saved as Pending, Error or Disabled);
  - `MovePipelines -rd` with the adapter a pipeline already has deploys its stored definition; `DeployPipeline` needs a file
    and stores it, so it is shown for a changed definition only. The controller pushes nothing when the adapter has the same
    configuration in its cache (`AdapterService.DeployPipelineAsync`): a pipeline that only reads Undeployed or Error then
    keeps its state, and its data flow has to be undeployed first. `DeployTriggers` before the pipelines read Deployed sets
    the trigger Undeployed;
  - the undeploy of a flow removes the schedules of its triggers and the deploy of a pipeline adds none, so a trigger that
    still reads Deployed is deployed again as well;
  - the deploy of a pipeline ignores `Enabled` and starts it, so a pipeline saved as switched off is never deployed; one that
    is switched on again has to be, because its adapter has not loaded it;
  - `DeployTriggers` sets a trigger Undeployed when it is switched off or none of its pipelines is deployed. An enabled
    trigger of a deployed pipeline cannot be set Undeployed, so no command is shown.
- **Changed adapter after an undeploy**: the commands below `UndeployDataFlow` start a pipeline on its current adapter, not on
  the saved one, and it can read Undeployed afterwards. Compare names these pipelines; the next comparison shows the
  commands for the adapter.
- **Pending**: the adapter has not confirmed the deployment, most likely because it is offline. Compare names the adapter.
- **No command**: `Enabled` (changed in Refinery Studio, the line says so), name, type, data flow, cron expression, missing and
  new items, saved states Pending, Error and Disabled, a pipeline that is Pending or Disabled now, and one saved as Undeployed
  that is in Error now.
- **Limits**: the states are what the platform stored. A pipeline that reads Undeployed while its adapter did not get the new
  configuration, or Deployed while its adapter does not run it, shows no difference.
- **Exit code** `-10`: differences. Git Bash on Windows shows every negative code as 127; PowerShell shows the code itself.
- **Tests**: `PipelineStateCommandTests` against `PipelineStateTestTenant`, a simulated tenant with the query guard in
  `Enforce`.

## Agent host commands (host side): EnrolAgentHost, SendAgentHostHeartbeat, GetAgentHostStatus, RemoveAgentHost, InstallAgentHostService, UninstallAgentHostService

These commands run **on the host** and need no user sign-in; the owner's side (`CreateAgentHostCode`, `RevokeAgentHost`,
`SetAgentHostTranscriptPublishing`) uses the signed-in user's token.

- **One host per context.** `AgentHostService` binds the context's AI service URL, identity service URL and tenant at
  enrolment and writes the non-secret settings to `agent-hosts/<context>.json` next to `contexts.json` (mode 0600).
  `RemoveContext` refuses while a host is enrolled for the context (a context name that cannot name a settings file has
  no host and is removed as before). `RemoveAgentHost` also removes a settings file that holds no valid settings, after
  its confirmation (`-y`); the Keychain or Credential Manager entry of that host may then remain.
- **Machine (Mac).** `EnrolAgentHost -w wks-1` redeems the one-time code (anonymous `POST {tenant}/v1/agentHosts/enrol`) and
  keeps the returned secret in the macOS Keychain (service `octo-cli.agent-host`, account
  `<tenant>/<workstation>/<hash of context name and identity URL>`, the context as item comment, so contexts never share
  an item); `--keychain` selects a separate keychain file (a local test stack).
- **Machine (Windows, `-k Pc`).** The secret goes to the Windows Credential Manager of the current user
  (`WindowsCredentialAgentHostSecretStore`, generic credential `octo-cli.agent-host/<account>`, persisted for this user on
  this machine, the context as comment) through the Win32 API (`IWindowsCredentialApi`, `NativeWindowsCredentialApi`),
  never as a process argument or environment variable; it is read only for a token request. The kind must match the
  machine (`IAgentHostMachine.DefaultKind`: Mac on macOS, Pc elsewhere), otherwise exit -1 before the code is read; a
  Pc host takes no `--keychain`. Linux has no store (`UnsupportedAgentHostSecretStore`): enrolment is refused.
- **Container.** `EnrolAgentHost -k Container --client-file <path> --host-id <workload rtId>` takes a client-credentials
  token of the per-workload client in the mounted file and calls `POST {tenant}/v1/agentHosts/enrol` with
  `{hostKind: "Container", hostId, osFamily, capabilities, pluginVersion}`; the AI service answers with the host's
  `workstationId`. Nothing is stored but the path. The client file must be owner-only, no group or other permission
  bits (e.g. 0400 or 0600; a Secret volume with `defaultMode: 0400` and no fsGroup on that mount); a file with any
  group or other bit is refused.
- **Heartbeat.** `SendAgentHostHeartbeat` discovers the token endpoint, takes the host client's token and posts
  `{pluginVersion, capabilities, freeDiskShare}` to `{tenant}/v1/agentHosts/heartbeat`.
- **Background job.** `InstallAgentHostService` (`AgentHostJobInstaller`, definitions in `AgentHostJobDefinition`)
  installs a user-level job that runs `<octo-cli> --context <context> -c SendAgentHostHeartbeat` at login and every 300
  seconds; `--print` prints the definition and installs nothing. macOS: LaunchAgent
  `io.meshmakers.octo-cli-agent-host.<context>` in `~/Library/LaunchAgents` (0600), `launchctl bootout` then
  `bootstrap gui/<uid>`, PATH `/usr/bin:/bin`, log `~/Library/Logs/octo-cli-agent-host/<context>.log` (folder 0700,
  refused when open to others or a link); the binary (`Environment.ProcessPath`, links resolved, file name `octo-cli`)
  and every folder above it must belong to the user or root and not be writable by group or others (a root-owned sticky
  folder aside), checked with `/usr/bin/stat`. On Windows the binary is checked by its access control list
  (`AgentHostWindowsBinaryRule`, read through `IAgentHostFileSecurity` over `FileSystemAclExtensions`): from the binary
  up to and including the first folder owned by Administrators, SYSTEM or TrustedInstaller every path must belong to
  the user or one of those three, and no Allow entry that applies to the path itself (inherit-only entries skipped,
  Deny entries ignored, generic write/all count as every right) may give Users, Everyone or Authenticated Users on the
  binary WriteData, AppendData, Delete, ChangePermissions or TakeOwnership, on its folder also CreateFiles,
  CreateDirectories or DeleteSubdirectoriesAndFiles, on a higher folder DeleteSubdirectoriesAndFiles, Delete,
  ChangePermissions or TakeOwnership; an unreadable list is refused too. The refusal (exit -2) names the path, the
  principal and the fix. `SendAgentHostHeartbeat` runs the same check of the running binary (macOS and Windows) before
  it reads the host secret, only when the process is the `octo-cli` binary itself. Windows: Scheduled Task `\OctoMesh Agent Host <context>` in the
  root folder of the Task Scheduler (a user without administrator rights may not create a folder there), registered with `schtasks /Create /XML` from a UTF-16 file that is deleted again, principal the user's SID with
  `InteractiveToken` and `LeastPrivilege` (a system account is refused), logon and time triggers repeated every 5
  minutes, then `schtasks /Run`. The action starts `%SystemRoot%\System32\conhost.exe --headless "<octo-cli>" --context
  <context> -c SendAgentHostHeartbeat`: the headless console host (Windows 10 1809 and later) gives octo-cli a console
  without a window, so no console window flashes every 5 minutes. The definition holds only the launcher, the binary
  path, the context name and the command - never a secret, code or token. Install refuses without an enrolled host (exit -9, nothing written or started), for a container
  host (exit -1), on Linux (exit -1) and from a binary that is not `octo-cli` (exit -2). `UninstallAgentHostService`
  removes only the job of the context (never the octo-claude-pm plugin's `io.meshmakers.octo-agent-host*` jobs) and
  needs no enrolment; on Windows it lists the tasks with `schtasks /Query /FO CSV /NH` and fails when that list cannot
  be read, instead of reporting "not installed" for a task that may still run; on macOS it deletes the plist only when
  `launchctl bootout` unloaded the job or found it not loaded (exit 3 or 113) - any other failure (for example an SSH
  session without the desktop login domain) keeps the plist, fails and names the manual step. Child processes get only PATH and HOME (Windows: PATH, SystemRoot, USERPROFILE).
- **Live connection.** `RunAgentHostLive` (`Services/AgentHostLive/**`) runs in the foreground until stopped. It holds
  one outbound WebSocket connection to `{aiServiceUrl}/{tenant}/agentHostHub` with the host client's token in the
  `Authorization` header (never the query string; fetched again for every connect through
  `AgentHostService.HostTokenAsync`). It opens a Unix socket `live.sock` (0600) in an owner-only folder (0700;
  `--socket-dir`, default `~/.octo-cli/agent-host-live/<context>`; an existing folder of another user - also at 0700 -, open to group or others, or a
  link, is refused (checked with lstat: owner uid against getuid, type and mode); a socket path longer than the system's limit - 103 bytes on macOS, 107 on Linux - is refused
  before the folder is created, with a message naming the length and `--socket-dir`), and closes every connection whose peer user id (getpeereid / SO_PEERCRED) is not its own before
  reading it. The socket takes one JSON batch per line (`{sessionId, fromSeq, entries, sessionName}`, already redacted
  and sequenced by the session publisher; the host forwards these four fields as they are, plus `hostSentAt`) and answers one line: the hub's
  answer verbatim with `forwarded: true`; `forwarded: false` (503 `live-unavailable`, 400, 413) when nothing reached the
  hub, so the publisher may send the batch itself; `forwarded: null` (`live-lost`) when the outcome is unknown. A line
  without its newline is never forwarded. The hub's content-free "message waiting" push makes `wake/<session id>` exist
  as a new, empty file (0600): after both folders passed the owner and mode check, an old entry is unlinked and the
  file created with O_CREAT|O_EXCL, so a planted link is never followed and no existing file is ever truncated; the log line names session, hub send time and receive time, never content. A lost hub (network,
  sleep, a restart of the AI service, or a close by the hub that the client's own reconnect does not cover) is
  connected again by `LiveHubSupervisor` with backoff, 1 s doubling to 30 s with up to 20 % jitter, for as long as the
  command runs; the backoff starts again at 1 s only after a connection stayed up for 30 s, so a hub that closes every
  connection right after the handshake (e.g. its database is down) is not retried every second. Meanwhile the socket
  answers `forwarded: false` and the publisher uses REST. The SignalR client's own reconnect after a lost connection
  (`LiveHubRetryPolicy`) uses the same backoff, never 0 s, and its count restarts only after a connection stayed
  admitted for 30 s, so a hub that drops the connection after every handshake is retried with the growing backoff; it
  gives up on a refusal too - a host revoked while its connection was lost ends with -10 at its first reconnect.
- **Hub contract v1 (AB#11434, AB#11435).** The hub's refusals are recognised by their code, never by free text: a hub
  error holding `[agent-host:host-refused]` stops the host agent (-10), `[agent-host:host-check-unavailable]` (the hub
  could not check the host, the HTTP equivalent of 503) is retried with the backoff, an unknown code is retried; the
  milestone-0 text without a code still stops it (fallback for an M0 hub). After the handshake the host agent invokes
  `ConfirmAdmissionAsync` and logs `Live hub: connected` (and prints its stdout line) only after the hub answered
  `{admitted: true, protocol: 1}`; an M0 hub without that method counts as admitted with one log line. Batch answers
  carry `status` and one `reason` of a fixed list (400 `invalid`; 403 `no-caller`, `tenant`, `disabled`, `not-publisher`,
  `not-enrolled`, `publishing-off`; 404 `not-found`; 409 `gap`, `conflict`, `session-ended`; 413 `batch-entries`,
  `entry-size`, `batch-size`; 429 `rate-limited`; 503 `unavailable`; 507 `session-quota`, `tenant-quota`). The fixture
  `tests/ManagementTool.Tests/Fixtures/agent-host-hub-contract.v1.json` is byte-identical in octo-ai-services; a contract
  test on each side pins it.
- **One instance per context, own socket only (AB#11434, AB#11438).** Before it touches the folder the host agent
  takes an exclusive, non-blocking `flock` on the per-context lock `~/.octo-cli/agent-host-live/<context>.lock` (the
  same for every `--socket-dir`; a context name that is no file name gets `ctx-<16 hex digits of its SHA-256>.lock`) and
  then on `live.lock` in the folder (both 0600, never removed); a second one for the same context or the same folder
  ends with -11 and removes nothing, the first one's socket stays reachable. A stale `live.sock` of an earlier run is replaced only when lstat
  shows a socket. On stop the host agent unlinks the socket path only when it still holds the socket this run bound
  (same device and inode); a refused folder - open to group or others, a link, a file, another user's - is left exactly
  as it was. An invocation the hub cancelled by a clean close answers `forwarded: null` (`live-lost`), never an EOF.
  A persistent accept error backs off 100 ms doubling to 5 s; a message-waiting hint of another shape (not an object, no
  string session id) is ignored with one log line, a `sentAt` that is no date string is dropped.
- **Exit codes of `RunAgentHostLive`.** 0 stopped; -4 the identity service answered the first token request without a
  token for another reason than a refusal (e.g. HTTP 503); -5 the identity service or the AI service could not be
  reached or answered unexpectedly (discovery failed, connection refused); -9 no host enrolled for this context; -10 the
  hub or the identity service refused this host (HTTP 401/403 at the connect, the hub's `host-refused` - from an M0
  hub without a code its refusal text, also when the admission call then fails -, or the identity
  service refusing the host client with 400/401/403, also at the first token request before the socket is opened; the
  message names the HTTP status or the hub's code); -11 another live host agent runs for this context; -12 the socket
  folder is refused (another user's, open to group or others, a link, a file, a path over the system limit).
- **Token scope.** A container host requests its token with scope `octo_agent_host` (AB#11225): the per-workload client
  `octo-agent-host-workload-*` holds only that scope, which the AI service accepts on the agent host channel routes and
  every other platform API refuses. It needs identity-services with `System.Identity.Bootstrap` 1.17.0 (the scope) and an
  ai-services that accepts it. A machine host keeps scope `octo_api` until its own narrowing.
- **Output and exit codes.** The four commands are in `MachineReadableOutput.CommandNames`: standard output holds only the
  result line (status: the settings JSON), log lines go to standard error. Exit codes: 0 ok, -1 invalid argument, -2
  context incomplete, -3 the AI service refused, -4 the identity service refused the host client, -5 any other refusal,
  **-9 not enrolled**; never 2.
- **Server-side prerequisites (deployment, not octo-cli).** Enrolment works only when the target environment has both:
  1. **ai-services** with System.Ai 4.38.0 or later (AB#11552): a tenant administrator switched the tenant's agent host
     channel on in Refinery Studio, AI > Machines (settings change only from a sign-in in a creator client, Refinery
     Studio by default; `PUT agentHosts/settings` with an octo-cli token is refused with 403, "agent host settings and
     command marks are changed only in Refinery Studio (AI > Machines)"); the person creates the code in Refinery
     Studio and becomes the owner. On System.Ai 4.38.x `CreateAgentHostCode` from octo-cli is refused (403, "enrolment
     codes are created only in Refinery Studio"); from System.Ai 4.39.0 on it issues a code to the signed-in user's own
     device login under the octo-cli limits of the tenant (AB#11675, see [Secrets and output](secrets-and-output.md)); the
     deployment list `AgentHosts:AllowedHosts` of older versions no longer decides anything. Other refusals answer 403
     with the service's message, which octo-cli prints: the channel is off, the person lacks the tenant's enrol role, the
     id is taken (the other owner is not named), or the person reached the host cap. The reason codes go only to the
     service's audit log. While the channel is off an
     enrolled host's heartbeats and live connection are refused too; it stays enrolled.
  2. **identity-services** `Identity:ClientProvisioning:AllowedClientIdPrefixes` contains `agent-host-`: the AI service
     provisions the host client `agent-host-<workstation>` through the identity service. Without the prefix the
     provisioner step is refused with `METHOD_FORBIDDEN` and the enrolment ends with HTTP **502** (seen on the lane stack
     of AB#11177). The Helm values of every cluster that runs agent hosts need both (AB#11114, AB#11118).
- **Command reference.** The four pages are generated, not committed: the CI step `devops-build/createCommandReference.ps1`
  writes them to `bin/Release/documentation/technologyGuide/tools/octo-cli/command-reference/ai-services/<Verb>.md`
  (`AgentHostCommandReferenceTests` renders them from the command source).

## Session registry commands: ReportAgentSession, SetAgentSessionHandover, GetAgentSessionHandover, GetAgentSessionInbox, AcknowledgeAgentSessionMessage

Code: `Commands/Implementations/Ai/AgentSessions/`, `Services/AgentSessions/` (`AgentSessionRules`,
`AgentSessionBodies`, `AgentSessionHook`, `AgentSessionService`). Tests: `AgentSessionRulesTests`,
`AgentSessionCommandsTests`.

- **Channel.** The session registry of the AI service, `{AiServiceUrl}/{tenant}/v1/agentSessions`: `PUT /{session}`
  (report), `POST /{session}/handovers`, `GET /handovers/latest` with the query `featureRef` (the Feature, escaped),
  `GET /{session}/messages/inbox`, `POST /{session}/messages/{id}/state`. The commands call it only with the agent host
  enrolled for the context (`AgentHostService.HostTokenAsync`: the host client's own token; the AI service gave that
  client the role AgentSessionReporter at enrolment). There is no fallback: without an enrolment nothing is sent (exit
  -9) and the user login of the context is never used.
- **Invariant.** Only ids and states leave the machine. A report body holds only the keys of
  `AgentSessionRules.BodyKeys` (publisher allow list, checked again right before the call by `CheckedBody`); every value
  matches its closed pattern (`Checked`: the pattern and no path, URL, IPv4 address, host name or run of 24 letters and
  digits). The two free texts, the status sentence (at most 140 characters) and the session name (at most 80), pass
  `StatusProblem`: one line, NFKC-stable, Latin letters only, no command output, markup, absolute/home/Windows path,
  URL, host name, IP address, token-like run, secret shape (the content guard's list, `SecretShapes`; an empty list
  drops every sentence, fail closed) or credential assignment. A sentence that breaks a rule is left out and the report
  goes without it; a session name is replaced by `Session name withheld`. Standard error names the rule, never the
  value. The rules are those of the octo-claude-pm client (`agent_session.py`); the tests port its cases with the same
  verdict.
- **Hooks.** `ReportAgentSession --hook claude|codex` reads the hook payload of Claude Code or Codex from standard input
  and takes only `session_id` (a UUID) and `hook_event_name` from it: SessionStart -> Waiting; UserPromptSubmit,
  PreToolUse, PostToolUse -> Working; PermissionRequest, Stop -> Waiting; SessionEnd -> Stopped; any other event reports
  nothing (exit 0). Prompt, tool input and output, transcript path and working directory are never read into a value.
  In hook mode standard output stays empty (Claude Code adds the output of SessionStart and UserPromptSubmit hooks to
  the model's context) and no outcome exits with 2 (a blocking hook error); logs and notes go to standard error.
  When the AI service refuses the report or the identity service refuses the host client, hook mode writes exactly one
  line to standard error (`ReportAgentSession: the server refused the report (code -3|-4); the hook goes on`, never the
  service's answer or the payload) and exits 0. A service that cannot be reached at all (connection refused, DNS) also
  exits 0 with one fixed line (`ReportAgentSession: the service could not be reached; the report was given up and the
  hook goes on`, without the address or the exception text); so does an answer outside the contract (a redirect, a
  failed discovery). A local setup error of this machine (settings file, credential store, client file) has a line of
  its own, also exit 0, nothing sent: `ReportAgentSession: the agent host setup on this machine could not be used
  (settings, credential store or client file); run SendAgentHostHeartbeat to see why; the report was given up and the
  hook goes on` (one line; `SendAgentHostHeartbeat` names the reason outside the hook).
- **Hook cost.** A hook fires on every tool call (PreToolUse and PostToolUse both mean Working). An identical report of
  the same session within `--dedup-window` seconds (default 60, 0 = off, at most 3600) is sent only once: no token
  request, no call, one line on standard error, exit 0. `AgentSessionHookWindow` keeps one owner-only file per session,
  `agent-sessions/<session>.last` next to `contexts.json` (folder 0700, file 0600 on Unix), with only the SHA-256 of
  the report body and the time it was about to be sent; a changed value (state, Feature, sentence ...) goes at once, a
  Stopped report removes the file, files older than a day (and temporary files a killed run left) are removed, and an I/O problem only means the report goes.
  The time is recorded before the call (so an identical hook call running at the same time is not sent twice) and
  removed again on every path on which the report surely did not arrive (refused, not reachable, local setup error, not
  enrolled): the next identical report is sent again. After a timeout it stays: the report may have arrived late, and a
  silent service must not cost every following tool call the full timeout again. The whole report (host secret, discovery, token and `PUT`) gives up
  after `--hook-timeout` seconds (default 5, 1..60) with one line on standard error
  (`ReportAgentSession: no answer within <n> s; the report was given up and the hook goes on`) and exit 0. Both options
  apply only with `--hook`.
- **Hand-over.** `SetAgentSessionHandover` checks Feature, next action, lane, branches (`<repo>=<branch>[@<sha>]`, at
  most 20; a branch is `[A-Za-z0-9][A-Za-z0-9._/#-]{0,199}`, so our own names `<user>/AB#<id>_<desc>` pass, a control
  character, blank or invisible character does not) and work items (`AB#<id>=<State>`, at most 20). Both commands
  print the hand-over the server answers (`GetAgentSessionHandover` the newest of a Feature); every printed value is
  checked against the rule of its field first and printed as `?` when it breaks it (a line break, an escape sequence,
  markup, a path or host in an answer never reaches the agent's context). In a session the octo-claude-pm session commander started
  (`OCTO_SESSION_COMMANDER=1` and `OCTO_SESSION_FEATURE`) only its own Feature, branch, repositories
  (`OCTO_SESSION_REPOS`, or a real git checkout in `OCTO_SESSION_LANE_DIRS`), work items (`OCTO_SESSION_WORK_ITEMS`) and
  lane (`OCTO_SESSION_LANE`) are accepted, and `--session` is refused. octo-cli does not write the plugin's local focus
  file.
- **Inbox.** `GetAgentSessionInbox` prints `{"messages":[{messageId,text,sentAt}],"refused":[ids]}`; a message is shown
  only when its id is an object id and its text is plain text of 1 to 2000 characters with fewer than 40 line breaks,
  without control (but line break and tab), invisible or direction-changing characters and without markup; at most 20
  per read.
- **Exit codes.** 0 done; -1 a value outside its rule (nothing was sent); -9 not enrolled (nothing was sent); -3 the AI
  service refused; -4 the identity service refused the host client (with `--hook` both exit 0, see Hooks); -13 `GetAgentSessionHandover`: no hand-over yet.
  Never 2. Standard output is machine readable (`MachineReadableOutput`).

## Knowledge MCP server: ServeKnowledgeMcp

`ServeKnowledgeMcp` is a stdio MCP server for Claude Code, Codex and other MCP clients in front of the MCP service of the
context's tenant (`<McpServiceUrl>/<tenant>/mcp`). Invariant: the access and refresh token exist only in the octo-cli
process (and octo-cli's own login of the context); the session that starts it never sees them; only the knowledge tools
reach the service.

- **Sign-in.** Without `--host` the token is the user's login of the context (`LogIn`), exchanged for the context's
  tenant like every command (`AuthenticationService.TokenForContextTenantAsync`) and renewed by
  `UserKnowledgeMcpTokenSource`; a 401 of the service renews it once and retries once. The proxy runs for hours while
  other octo-cli processes use the same context and may rotate its refresh token, so before every renewal it reads the
  context's login from `contexts.json` again under the context lock (`IContextManager.ReadStoredAuthentication`): tokens
  another process stored are taken over instead of refreshing with a refresh token that was rotated away. It refreshes
  only while the file still holds its own tokens, writes the result only over the refresh token it used
  (`IContextManager.TryReplaceStoredAuthentication`, compared under the lock), and after a rejected refresh reads the
  file once more before it asks for `LogIn`. It never takes the client-credentials fallback of
  `AuthenticationService.EnsureAuthenticated` (`OCTO_CLI_CLIENT_ID`/`OCTO_CLI_CLIENT_SECRET`), so it never replaces the
  context's interactive login; a context without a refresh token is not renewed by the proxy. With `--host` it is a
  client-credentials token of the agent host enrolled for the context (`AgentHostService.HostTokenAsync`, secret from the
  Keychain or the client file only when a token is due), fetched again after 30 minutes or after a 401
  (`HostKnowledgeMcpTokenSource`); the host must be enrolled in the context's tenant and the MCP service must be on the
  host's cluster: its host name is exactly `mcp.<cluster>`, where `<cluster>` is the AI service's host name without its
  first label and has at least two labels (`mcp.prod-1.octo-mesh.com` next to `ai.prod-1.octo-mesh.com`), or both are on
  this machine.
- **Policy** (`KnowledgeMcpPolicy`). Only `initialize`, `ping`, `tools/list`, `tools/call` and notifications pass; no
  batches. Only JSON-RPC `2.0`; a request needs an id, a notification has none, and a message without a method passes
  only as an answer of the client (an id and either `result` or `error`). A member that differs from `jsonrpc`, `id`,
  `method`, `params`, `result` or `error` (or, in `tools/call` params, from `name`, `arguments` or `_meta`) only in its
  casing is refused, and so is a message with a duplicate key at any level. What passes is never forwarded as the
  session sent it: the proxy forwards a new message of only these members in their exact spelling (`KnowledgeMcpPolicy.Rebuild`). `tools/list` shows and `tools/call` reaches only `knowledge_search`, `knowledge_get`, `knowledge_context` and
  `knowledge_upsert_page`, in exactly this spelling. A `tenantId` argument (any casing) other than the context's tenant
  is refused. `knowledge_context` takes at most 20 repository names and `maxChars` 1000 to 16000 (an integer), and the
  two arguments only in this spelling. `knowledge_upsert_page` needs a slug of lower-case words joined by hyphens, is
  refused when any key ending in `state` or `status` (any depth) holds anything but `Draft`, takes only the arguments of
  the MCP service's tool (`slug`, `title`, `sections`, `citations`, `hallucinationFlags`, `summary`, `kind`, `origin`,
  `sourceRtIds`, `linksTo`, `changeNote`, `expectedVersion`, the run metadata, the scope and evidence fields
  `scopeTeam`, `scopePerson`, `scopeRepositories`, `scopeSoftwarePart`, `scopeFeature`, `reviewBy`, `evidenceCommits`,
  `evidenceWorkItems`, and `tenantId`), each only in this
  spelling, so a page is never addressed by anything but the checked slug (a new argument of the service is refused until
  the proxy lists it), and passes only when `knowledge_get` answers `NotFound` or a page whose
  current status is `Draft`. That check runs over a second MCP session of the server with the same token but the claims
  of `KnowledgeMcpClaims.ForPageCheck` (no session id, agent type `octo-cli-check`), so the server never records it as a
  read of the session. A write that passes is pinned to what was checked: `expectedVersion` is set to the checked
  Draft's `currentVersion` (a client value must equal it), or to 0 for a new page (a client value is refused there), so
  the server refuses the write with `VersionConflict` when the page changed or was created between the check and the
  write. Every refusal is a JSON-RPC error (`-32000`) and nothing is forwarded; a refused
  notification is dropped.
- **Where the token goes** (`KnowledgeMcpChannel`). Only to the tenant route built from the context's MCP service URL
  (https, plain http only to a loopback host, no user info); no redirect is followed (a 3xx is a refusal); no cookies.
  The host token's identity calls follow the agent host rules (token endpoint on the identity service's origin).
- **Session claims** (`KnowledgeMcpClaims`). `X-Octo-Agent-Session-Id` (`--session-id`, else `CLAUDE_CODE_SESSION_ID`,
  a UUID), `X-Octo-Agent-Type` (`--agent-type`, else `OCTO_AGENT_TYPE`, else `main`) and `X-Octo-Agent-Run-Target`
  (`--run-target`, else `OCTO_AGENT_RUN_TARGET`, else `machine`); a value outside its pattern is not sent. The client
  cannot add headers: it controls only the JSON-RPC body.
- **Standard output.** The command is in `MachineReadableOutput.CommandNames` (banner and log lines to standard error),
  and `KnowledgeMcpStdio` points `Console.Out` at standard error before serving, so standard output carries protocol
  messages only. Error texts are fixed and name an HTTP status or an exception type, never a token or a response body.
- **Exit codes.** 0 the client closed standard input; -1 an invalid argument; -2 no MCP service URL or tenant, a URL
  that breaks the rule, a host of another tenant or cluster; -4 not logged in (without `--host`); -9 `--host` and no host
  enrolled for the context. Never 2.

## Agent commands: CreateAgent, UpdateAgent, EnableAgent, DisableAgent, GetAgents

`Ai/Agents/*AgentCommand.cs`, `GetAgentsCommand.cs`, shared part `AgentMcp.cs`.

```bash
octo-cli -c CreateAgent -n "Knowledge curator" -if ./curator.md -g "knowledge_*:Medium" -rc Medium [-d] [-r <role>]...
octo-cli -c UpdateAgent -a "Knowledge curator" [-n|-i|-if|-m|-cm|-al|-rk|-su|-mid|-g...|-cg|-rc|-cb|-wm|-ct...|-cct|-r...|-cr]
octo-cli -c EnableAgent  -a "Knowledge curator"
octo-cli -c DisableAgent -a "Knowledge curator"
octo-cli -c GetAgents [-a "Knowledge curator"] [--json]
```

- **The checks stay in the MCP service.** Each command calls one agent tool of octo-mcp-service — `create_agent`,
  `update_agent`, `set_agent_enabled`, `list_agents`, `get_agent` — through the MCP client of the knowledge
  platform-update commands (`Services/McpToolClient.cs`, `KnowledgePlatformUpdatesMcp`), with the signed-in user's own
  token (exchanged for another tenant with `-tid`, as every command). The writing tools (`create_agent`, `update_agent`, `set_agent_enabled`) allow tenant administrators only (role
  `TenantManagement` or `UserManagement`) and refuse an agent's own token; a refusal stops with the tool's code, e.g.
  `NotTenantAdministrator`. The reads (`GetAgents`) are checked by the engine against the caller's roles. There is no REST endpoint for agents.
- **URL only from the context.** The endpoint is `<McpServiceUrl of the context>/<tenant>/mcp` (`AddContext -msu`,
  `Config -msu`). The agent commands have no per-call URL option, so the token goes only to the URL stored in the context.
- **No client secret on the command line.** `create_agent` generates the secret of the agent's service-account client
  and never returns it; `CreateAgent` has no option for it, so no secret lands in a shell history or process list.
- **Grants.** `-g <toolPattern>[:<maxRisk>[:<argumentConstraints JSON>]]`, repeatable (`knowledge_*:Medium`,
  `query_entities:Low:{"ckTypeId":["System.Ai/KnowledgePage"]}`). In `UpdateAgent` the given grants, CK types (`-ct`) and
  roles (`-r`) replace the list; `-cg`, `-cct`, `-cr` clear it, `-cm` goes back to the tenant default model. Defaults of a
  new agent are narrow: no grants, risk ceiling Low, change budget 0, write mode Propose.
- **Refusals.** A refusal ends with the tool's code and message. A refusal of `update_agent` or `set_agent_enabled`
  can follow a partial change; a refusal of `create_agent` after its first write (`IdentityFailed`, `Failed`) can leave a
  client, agent or mandate when its rollback failed too, and the message names it. Only refusals before any write say
  "Nothing was changed by this command."
- **Listing runs** is not part of these commands yet: it needs the run orchestrator.
- **Output.** One line per agent (name, id, enabled, version, autonomy, client, mandate summary); `GetAgents -a` and the
  write commands add model, runner, sponsor, client state, grants, writable CK types and the first line of the
  instructions. `--json` prints the tool's answer. The token is never logged or printed, at any log level.
- Tests: `AgentCommandsTests` (tool, endpoint and token per command, every option, clear flags, invalid input before any
  call, no URL override, refusal of a non-administrator, partial refusals, token never in logs or output).
