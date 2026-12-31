# Changelog

All notable changes to octo-cli are listed here. Newest first.

## Unreleased

- AB#11302 New: `PreviewBlueprintUpdate`, `UpdateBlueprint` (also `--dry-run`) and `InstallBlueprint` say whether the change can
  be undone: yes, no with one line per cause, or not known when the asset repository gives no verdict. They also name the
  attributes whose old value cannot be restored and the id of the snapshot with the overwritten values. `--allow-without-snapshot`
  (`-aws`) at `UpdateBlueprint` and `InstallBlueprint` runs also when the values cannot be saved. `ListBlueprintSnapshots` lists the
  snapshots of the tenant, `GetBlueprintSnapshot -id <id>` shows the old and the new value per entity and attribute (both
  with `-j` for JSON). Snapshots need an asset repository that offers them and an installation that saves them; elsewhere
  `InstallBlueprint` gives no verdict and says that there is no way back to overwritten values. The output calls the values saved
  only when the verdict proves it: a snapshot can exist and hold none or only a part of them. Control characters in names and texts
  of the service are shown as `\uXXXX`.

- AB#5373 New: `GetIndexStates` lists the indexes declared by the CK models of the tenant that failed or are missing in the
  database (`-m <model>`, `-t <type>`, `-all` for every index, `-j` for JSON). Exit code `-14`: at least one index failed or is
  missing; `-15`: none is known to be, but at least one state is unknown. `LibraryStatus` has a new column INDEXES with the
  number of failed and missing indexes per model. An index whose state is not known, also because the asset repository is
  older, shows as `unknown`, never as 0. Needs an asset repository with the index states.

- AB#10698 Fix: `RegisterAiCredentials` and `RevokeAiCredentials` explain a `403` of the AI service: registering or
  revoking the tenant's AI credential needs the tenant role TenantManagement in the tenant (tenant owner or administrator)
  and a login for that tenant. Existing leases are unaffected. `RevokeAiCredentials` says nothing was revoked.

- AB#11743 New: every build publishes `setup/octo-cli-<version>-<runtime>.zip.sha256` next to each zip (sha256sum
  format, lower-case hex). The plugin's host setup (octo-claude-pm `setup_agent_host.py`) checks a downloaded zip against
  it and refuses a release build without it.

- AB#11675 New: `CreateAgentHostCode` works for the signed-in user against System.Ai 4.39.0 (decision 5e = B): help and
  docs describe the octo-cli path, its limits (1 open octo-cli code, 3 per 24 hours; `cli-code-open`,
  `cli-code-daily-cap`, `cli-codes-off`; 409 `cli-code-busy` for two codes of one owner at the same moment), the
  badge "via octo-cli" in Studio, and say never to log the code, which is printed to standard output.

- AB#9301 New: `GetIndexUpgradeState` (tenant of the context, `-tid <tenant>` or `-all`, `-j` for JSON) shows per collection
  whether the paging indexes are upgraded, how the last upgrade ended and whether a job is pending or running;
  `StartIndexUpgrade -tid <tenant>` starts the upgrade of one tenant and returns the job id. Both call CK methods of
  `System.Bot/TenantRepository` in the tenant of the context, with its own token, and name another tenant as a parameter the
  service checks. The tenant of the context needs System.Bot 3.11.0; without it the commands say so. A tenant `-all` cannot
  read is listed with its reason and the command ends with exit code -3. Do not start by hand on a shared staging or production
  cluster before an octo-mesh chart with the value `services.bot.indexUpgrade.maxConcurrent` is deployed there.

- AB#11592 Fix: octo-cli reads the optional `appsettings.json` (only used by NLog) from the folder of the binary instead
  of the working directory, and no longer reloads it on change. Run from launchd with the working directory `/`
  (`RunAgentHostLive`), the file watcher over `/` made macOS ask for OneDrive access again and again. An
  `appsettings.json` placed in the working directory is no longer read; `nlog.config` next to the binary is unchanged.

- AB#11179 New: `ReportAgentSession`, `SetAgentSessionHandover`, `GetAgentSessionHandover`, `GetAgentSessionInbox` and
  `AcknowledgeAgentSessionMessage` (AI Services) report a Claude Code or Codex session's start, state and hand-over to
  Studio and read the owner's messages, with the agent host enrolled for the context only (never the user login; not
  enrolled: nothing is sent, exit -9). `ReportAgentSession --hook claude|codex` reads the engine's hook payload from
  standard input and uses only its session id and event; standard output stays empty and no outcome exits with 2; a
  report the server refuses, or a service that cannot be reached, writes one fixed line to standard error and exits 0,
  and a local setup error of the host (settings file, credential store, client file) has a fixed line of its own, also
  exit 0, never a path or value. Hook mode stays cheap on every tool call:
  an identical report of the same session within `--dedup-window` seconds (default 60, 0 = off) is sent only once
  (an owner-only file per session in the octo-cli folder holds only the report's hash and time), and the whole report
  gives up after `--hook-timeout` seconds (default 5) with one line on standard error and exit 0. Only
  ids and states leave the machine (publisher allow list, closed pattern per field); the status sentence and the
  session name pass the same guard as the octo-claude-pm client (140/80 characters, no URL, path, host, IP, token-like
  value, secret shape, credential assignment, markup or command output); a status sentence that breaks a rule is left
  out, a session name that breaks one is replaced by `Session name withheld`, and neither is sent. `GetAgentSessionHandover` exits -13 when the Feature has no hand-over yet. The printed
  hand-over shows every server value only after its own rule, otherwise `?`; a hook report the server refused or that could
  not be sent is sent again within the dedup window (after a timeout it is not).

- AB#11178 New: `InstallAgentHostService` / `UninstallAgentHostService` (AI Services) install and remove a user-level
  background job that sends the heartbeat of the agent host of the context at login and every 5 minutes, so the host
  shows as online in Studio without Python: on macOS a LaunchAgent `io.meshmakers.octo-cli-agent-host.<context>`
  (loaded into the user's `gui/<uid>` domain, log `~/Library/Logs/octo-cli-agent-host/<context>.log`, refused when the
  octo-cli binary or a folder above it belongs to another user or is writable by group or others), on Windows a
  Scheduled Task `\OctoMesh Agent Host <context>` in the root folder of the Task Scheduler, of the current user (`InteractiveToken`, `LeastPrivilege`, no
  administrator rights, no stored password), started through `conhost.exe --headless` so no console window opens every
  5 minutes, refused when, from the binary up to the first folder owned by Administrators, SYSTEM or TrustedInstaller,
  a path belongs to another user or Users, Everyone or Authenticated Users may change it. `SendAgentHostHeartbeat`
  repeats the binary check (macOS and Windows) on every run before it reads the host secret (exit -2). The job definition holds only the octo-cli path, the context name and the
  command, never a secret, code or token (`--print` shows it); install refuses without an enrolled machine host (exit
  -9, nothing written) and for a container host (exit -1). On Windows `EnrolAgentHost --kind Pc` now stores the host
  secret in the Windows Credential Manager of the current user (generic credential `octo-cli.agent-host/<account>`,
  through the Win32 API only, read only when a token is due; `RemoveAgentHost` deletes it); the kind must match the
  machine. Linux still has no supported store and is refused.

- AB#11181 New: `ServeKnowledgeMcp` (AI Services) runs a stdio MCP server for Claude Code and Codex in front of the MCP
  service of the context's tenant, replacing the Python proxy of the agent tooling. Sign-in is the user's login of the
  context, or with `--host` the client-credentials token of the agent host enrolled for the context; the token stays in
  the octo-cli process and goes only to `<MCP service URL>/<tenant>/mcp` (https, plain http only to this machine, no
  redirects). Only `initialize`, `ping`, `tools/list`, `tools/call` and notifications pass; only `knowledge_search`,
  `knowledge_get`, `knowledge_context` (at most 20 repositories, `maxChars` 1000-16000) and `knowledge_upsert_page`
  (only Draft, only for a new page or a page whose current version is Draft, pinned with `expectedVersion` to the checked
  version so a change between check and write is refused; `slug` and `expectedVersion` only in this spelling) reach the
  service, never with another `tenantId`; everything else is a JSON-RPC error and is never forwarded. A case variant of a
  JSON-RPC member (`Method`, `Params`, `Name`, `Arguments`, ...), a duplicate key at any level, a request without an id
  and a notification with one are refused; what passes is forwarded as a new message of only the checked members. With
  `--host` the MCP service must be exactly `mcp.<cluster>` of the host's AI service. `knowledge_upsert_page` takes only
  the arguments of the service's tool, so a page is addressed only by the checked slug. The page check
  before an upsert is sent without the session id and as agent type `octo-cli-check`, so it is not recorded as a read of the session.
  The proxy keeps the context it started with for its whole run (a `UseContext` in another process does not switch it; a tenant another process sets on the context ends the call
  with an error, never a token for that tenant). With the user login, the proxy reads the context's tokens from `contexts.json` again before every renewal and takes
  over tokens another octo-cli process stored, writes a renewed login only over the refresh token it used, and never
  uses the `OCTO_CLI_CLIENT_ID`/`OCTO_CLI_CLIENT_SECRET` fallback that would replace the interactive login. Session
  claims (session id, agent type, run target) are sent only when they match their patterns. Standard output carries
  protocol messages only; exit codes 0, -1, -2, -4 and -9, never 2.
- AB#11438 Fix: `RunAgentHostLive` runs once per context, whatever `--socket-dir`: the lock is
  `~/.octo-cli/agent-host-live/<context>.lock` (besides `live.lock` in the folder), a second run of the same context with
  another folder ends with -11. A host an M0 hub (no contract code) refuses at the admission ends with -10 instead of
  retrying for ever (AB#11410 M1).
- AB#11434 Fix: `RunAgentHostLive` hardening (AB#11410 milestone M1). A refused start removes nothing: the host agent
  unlinks only the socket it bound itself (device and inode compared), never a file in a refused folder or through a
  link; a foreign or open folder ends with -12 and its message instead of a stack trace. One live host agent per
  context: an exclusive lock on `live.lock`, a second one ends with -11 and the first one's socket stays. An invocation
  the hub cancelled answers `live-lost` instead of an EOF. Hub contract v1 (shared with octo-ai-services): refusals by
  code (`[agent-host:host-refused]` stops with -10, `[agent-host:host-check-unavailable]` is retried), `Live hub:
  connected` only after `ConfirmAdmissionAsync`, the -10 message names the HTTP status or the hub's code; the SignalR
  client's own reconnect uses the supervisor backoff instead of 0 s. A persistent accept error backs off; a
  message-waiting hint of another shape is ignored. Exit codes documented as implemented (-4, -5, -9, -10, -11, -12).
- AB#11410 New: `RunAgentHostLive` holds the enrolled agent host's one live connection to the AI service's
  `agentHostHub` (host client token in the `Authorization` header, fetched for every connect) and an owner-only local
  Unix socket (folder 0700 and owned by the user - a folder another user created first is refused even at 0700 -, socket
  0600, peer user id checked) for the session publisher's redacted batches; the hub's content-free "message waiting"
  hint creates a new, empty wake file (old entry unlinked, then O_CREAT|O_EXCL: no link followed, no file truncated). A lost hub is connected again with backoff (1 s
  doubling to 30 s, with jitter; it starts again at 1 s only after a connection stayed up for 30 s) for as long as the
  command runs; it exits only when stopped (0) or when the host is refused (-10), also when the refusal comes during the
  client's own reconnect (a host revoked while its connection was lost) or at the first token request. A socket path over the system limit is refused with a message naming `--socket-dir`.
- AB#11411 Test: the Keychain service `octo-cli.agent-host`, the account of an enrolled Mac host and the JSON names of
  its settings file are pinned as the contract the octo-claude-pm plugin reads, so a host enrolled with
  `EnrolAgentHost` reports sessions through the plugin's hooks with the same Keychain item. No behaviour change.
- AB#11253 Fix: `ExportRtByDeepGraph` accepts the semicolon separated lists its help text and samples show: every value
  of `-id` and `-far` is split on `;`, trimmed, and empty entries are dropped, so `-id "rtId1;rtId2"` and
  `-far "roleA:Inbound;roleB:Inbound"` work (quote the list: an unquoted `;` ends the command in bash, zsh and
  PowerShell); space separated values keep working. `-id "rtId1;rtId2"` used to fail with an unhandled
  `FormatException`, and two `-far` rules in one value were sent as one wrong rule. An invalid RtId or follow rule now
  ends with an error naming the value, and an `-id` or `-far` that holds only separators is refused. Help text
  unchanged (its samples are already rendered in quotes).
- AB#11304 New: `SavePipelineState` and `ComparePipelineState` for the pipeline state around a tenant update. Save writes
  the enabled and deployment state of all data flows, pipelines and pipeline triggers to a JSON file (format version 1,
  sorted, no definition and no secret; the definition only as a SHA-256 hash). Compare lists every difference, names the
  octo-cli commands that correct it where there are any, and ends with exit code **-10** when there are differences. Both
  change nothing in the tenant. A file of another tenant or cluster is refused unless `--sourceTenant` names its tenant.
  Both stop when not a single item is readable (the platform hides rows from a caller without a reader role and reports no
  error) unless `--allowEmpty` says that the tenant is empty, and when fewer items were read than the tenant counts.
- AB#11225 Fix (tests only): the tests that redirect the console or replace the global NLog configuration (collection
  `NLog configuration`) now run alone, after all parallel collections. A static NLog logger of a parallel test (the
  tenant token exchange of `AuthenticationService`) wrote into the redirected console of
  `Heartbeat_AfterEnrolment_SendsTheHostTokenFromTheStoredSecret` and turned CI 176707 (tag r3.5.114) red. A guard test
  keeps every such test file in the collection.
- AB#11225 New: a container agent host (`EnrolAgentHost -k Container`, `SendAgentHostHeartbeat` of a container host)
  requests its client-credentials token with scope `octo_agent_host` instead of `octo_api`; the workload client holds only
  that scope, which opens the agent host channel of the AI service and no other platform API. Machine hosts keep
  `octo_api`. Needs identity-services with `System.Identity.Bootstrap` 1.17.0 and an ai-services that accepts the scope.
- AB#11177 New: the host side of the agent host channel in octo-cli, in the AI Services group: `EnrolAgentHost`,
  `SendAgentHostHeartbeat`, `GetAgentHostStatus` and `RemoveAgentHost`. One host per context; no user sign-in needed. A
  Mac enrols with the owner's one-time code from standard input or a hidden prompt (never an argument) and keeps the host
  secret only in the macOS Keychain (secret passed to `security` on standard input, child environment PATH and HOME only);
  without a supported credential store enrolment is refused, and `--kind Pc` is refused (exit -1) until the Windows
  store exists (AB#11178). The Keychain account is bound to tenant, workstation and a hash of context name and identity
  URL, so two contexts never share an item; enrolment is refused when an item of another context holds the account. A container enrols with `--kind Container --client-file
  <path> --host-id <workload id>`: the client file is read on every call, must be owner-only, no group or other
  permission bits (e.g. 0400 or 0600), and is never copied. Calls go only to the configured AI and identity services,
  over https (plain http only to this machine), never through a redirect. Standard output holds only the result line; exit codes 0, -1, -2, -3, -4, -5 and the new
  **-9 not enrolled**. `RemoveContext` refuses while a host is enrolled for the context; `RemoveAgentHost` removes a
  settings file that holds no valid settings after its confirmation. A settings file that cannot be written after the
  enrolment (exit -5, with the revoke hint) and a JSON answer of a service that is no object (exit -3, -4 or -5) end
  with a one-line refusal, never a stack trace. Deployments need ai-services
  `AgentHosts:AllowedHosts` and the identity `ClientProvisioning` prefix `agent-host-` (without it enrolment fails with
  502); see `docs/platform-files-and-communication.md`.
- AB#11118 New: `DeployWorkload`, `UndeployWorkload` and `UpdateWorkloadChartVersion` handle an `AgentHostWorkload`
  (System.Communication 4.29.0) through its own CK method client; before, such a workload was refused as an unknown type. Their
  help texts name AgentHost (host client rotated on deploy, EnableAi first; revoked on undeploy). GraphQlDtos imports
  `System.Communication-[4.29,5.0)`, the first range with `AgentHostWorkload`.
- AB#11136 Fix: `BackfillRollup -w` exits with the documented code also when the backfill operation fails before it named
  its job: a lost outcome (`METHOD_OUTCOME_UNKNOWN`, the asset repository restarted) within the first minute exits with
  **-7** (249 on Linux and macOS), a `STREAMDATA_RECOMPUTE_FAILED` without a job id with **-6** (250). Both exited with -3.
  Without `-w` nothing changes.
- AB#8620 Fix: `BackfillRollup -w` exits with 0 only when the backfill job ends `Completed` (or the backfill is a no-op
  because the source archive holds no data). It used to exit with 0 in every case but an exception. Now a job that ended
  `Failed` exits with **-6**, a wait that timed out (30 minutes, or the operation lost its outcome before it named a job)
  with **-7**, and a job that is no longer listed or ended without a job snapshot with **-8** (Linux and macOS shells show
  250, 249 and 248, as for every negative octo-cli exit code). **Behaviour change for
  scripts** that call `BackfillRollup -w` and ignored a failed backfill. Without `-w` nothing changes. The codes are in
  the command's help notes and the generated command reference.
- AB#10950 Fix: a `CK_SERVICE_MANAGED_MODEL` refusal of `ImportCk-1` / `ImportFromCatalog-1` prints the line of the REST 403
  ("Service-managed CK models cannot be imported: <message>") instead of the coded method error. Found on the lane stack.
- AB#10950 Fix: `ImportCk` and `ImportRt` choose the import methods by capability, before the upload: only a tenant
  whose `System.Bot` is 3.10.0 or newer (it declares `ImportCk-1` / `ImportRt-1`) uses the method path; an older one
  uses the REST import. When the method exists, a refused upload (400, 403, 413) or a refused method call
  (`METHOD_FORBIDDEN`) is shown and the REST import is not tried.
- AB#10950 Fix: an import or restore operation that fails after the method accepted it ends with exit code -5, like a
  failed job of the job API (it was -3).
- AB#10950 Fix: `Restore -w` against a bot service with System.Bot 3.9.0 (failed archives counted, not listed) fails
  closed with exit -5 instead of reporting the tenant as restored.
- AB#10950 Fix: the warnings of `Restore -w` through Restore-1 print as `Job '<id>' warning: <text>`, the line of the job
  API.
### Fixed

- AB#10950: `Restore` uses `Restore-1` only when the tenant's `System.Bot` is 3.10.0 or newer; below it (or when the
  CK models cannot be read) the job API restores from the same upload with its exit codes. `ImportCk` keeps exit -3
  for `CK_MODEL_COMPILE_FAILED` on both paths. Any failed read of the capability query (GraphQL error, HTTP
  401/403/5xx, network) takes the REST path.

- AB#10731: `UpdateUser -un <user>` without `-nun` keeps the user's name and changes only the given fields (e.g. `-e`).
  It used to send an empty new user name, which the identity service refused with HTTP 400 `InvalidUserName`. The
  command now reads the stored user and sends it back with only `-nun` and `-e` applied, because the service's update
  replaces every field: first name, last name, e-mail address and the reset-password flag are no longer cleared when
  their value is not given. When `-un` resolves to a user with another name (the lookup also matches an e-mail
  address or an id), the command refuses with an error naming both values and changes nothing.

- AB#9630 (help text only, no octo-cli behaviour change): the `Restore` help states that a restore keeps the tenant's
  position in the tenant tree (a child stays under its parent; a new tenant id goes under the system tenant; an
  unregistered parent refuses the restore before anything is dropped). **Requires bot services with
  octo-construction-kit-engine-mongodb including AB#9630**; older bot services re-attach a restored child under the
  system tenant.

### Added

- AB#10970: `SetAgentHostTranscriptPublishing -w <workstation> --on|--off` turns conversation sharing (transcript
  publishing) of your enrolled agent host on or off (`PUT /{tenant}/v1/agentHosts/{workstation}/transcriptPublishing`,
  with your token). Only an interactive user login: a client-credentials context is refused before anything is sent;
  the AI service accepts only the host's owner (everybody else gets HTTP 404). **Requires AI services with AB#10973.**

- AB#9631: `MoveTenant -tid <tenant> -np <new parent> [--dry-run]` moves a tenant under another parent tenant, keeping
  its database, data, capabilities, adapters and clients, in the tenant of the active context (it must administer both
  parents). Prints the registry changes, the descendants that move with it, the former ancestors and every identity
  provider and mirrored client relying on a former ancestor with its effect. Replaces the manual MongoDB recipe for
  re-parenting. **Requires asset-repo services with AB#9631.**

- AB#9631 (security): `MoveTenant` is refused (HTTP 409 `TenantMoveMirroredClientsTracked`) while a tenant that is no
  longer an ancestor after the move still tracks client mirrors in the moved tenants; the refusal names each mirror.
  `--dry-run` prints them as `BLOCKS THE MOVE` with the client id, the tracking tenant and the tenant; unprovision each
  first with `UnprovisionClientFromTenant -id <clientId> -ctid <tenantId>` in a context of the tracking tenant.

- AB#10676: `RegisterAiCredentials [-cp <claude path>]` registers a Claude subscription as the AI credential lease of the
  context's tenant in one command after `LogIn -i`. It runs `claude auth login --claudeai` with its own temporary
  `CLAUDE_CONFIG_DIR` (below `~/.octo-cli`), so the lease never shares your own Claude Code login (Anthropic rotates the
  refresh token on every refresh), reads the new login in full shape (tokens, expiry, scopes, subscription type,
  rate-limit tier, trusted-device token) from the macOS Keychain item Claude Code keys to that directory, or from
  `.credentials.json` there on Linux and Windows, posts it to `POST <tenant>/v1/credentials/register` with the context's
  token and deletes the Keychain item and the directory (never `claude auth logout`, which would revoke the lease's
  login). The clean-up runs on every path: Ctrl+C during the login cancels it (the child is ended, then the Keychain
  item and the directory are removed), and a failing Keychain delete never keeps the directory from being deleted.
  Output: lease status, generation, expiries, subscription type. No token is printed, logged, put on a command
  line or into a child process' environment. Clear errors for: not logged in to Claude Code, Claude Code not found, no
  stored login (names the expected Keychain item, verified against Claude Code 2.1.326), not logged in to OctoMesh (401),
  no permission (403), AI service unreachable. The refresh-token expiry is set to now + 30 days, the AI service's own
  default; with token refresh on, the first server refresh replaces it.

- `CreateAgentHostCode -w <workstation> [-k Mac|Pc]` creates a one-time enrolment code for an agent host of the
  signed-in owner (AI service, `POST <tenant>/v1/agentHosts/enrolmentCodes` with the context's own token) and prints
  only the code, once; `RevokeAgentHost -w <workstation> [-y]` revokes a host (its next heartbeat is refused, its
  client is disabled; a revoked host stays revoked). The AI service decides who may do either.
- AB#9387: `DeployTriggers` and `UndeployTriggers` take an optional selection: `-tids` (comma-separated trigger runtime
  ids), `-pid` (the triggers of one pipeline) or `-dfid` (the triggers of one data flow), at most one. Only the selected
  triggers change; every other trigger of the tenant keeps its schedule. A selection needs System.Communication 4.24.0
  (`PipelineTrigger.DeployAll-1` / `UndeployAll-1` parameters `triggerRtIds`, `pipelineRtId`, `dataFlowRtId`); without an
  option the commands send the document of 4.19 to 4.23 (`PipelineTriggerTenantWideMethodClient`), so they keep working
  against those servers. GraphQlDtos imports `System.Communication-[4.24,5.0)`. Every selection id must be a runtime id
  and `-tids` must name at least one; otherwise the command ends before any call (`<Name> '<value>' is not a valid id.`,
  `TriggerRtIds is empty: ...`) instead of naming an older server as the cause.
- **AB#9926 — operators preview, set and read the roles a client hands to its mirrors.** `SetClientMirrorRoles -id <client>
  -r <role>[,<role>] | --clear [--apply] [-j]` runs `Client.SetMirrorRoles-1` (System.Identity 3.9.0) as a dry run unless
  `--apply` is given and prints one line per child tenant (status, roles before, roles after); a failed mirror, a refusal
  (`MIRROR_ROLE_NOT_ALLOWED`, `CLIENT_NOT_CONFIDENTIAL`, `MIRROR_ROLE_NOT_FOUND`, `CONCURRENT_CHANGE`, `METHOD_FORBIDDEN`) or an
  unknown client end non-zero. `GetClientMirrorRoles -id <client> [-j]` prints the list (`Client.MirrorRoleNames`). GraphQlDtos
  imports `System.Identity-[3.9,4.0)`. **Requires identity services with System.Identity 3.9.0.** Docs:
  `docs/identity-commands.md`, `docs/cli-usage-examples.md`.
- **AB#8452 — a starter tenant created from the system tenant gets its default LLM cap.** `Create --blueprint
  System.Ai.Starter-<version>` with a person login of the system tenant then calls the AI service's `starterDefault`
  endpoint for the new tenant (the cluster's default monthly cap on the central key, created once, never changed), as MCP
  `create_tenant starter=true` does. Other blueprints and other parent tenants make no AI call; a client-credentials session
  skips the call with a warning that names `SetAiSpendCap`. With a person login and without an AI service URL in the
  context the command stops before the tenant is created (a client-credentials session needs none); a failed cap call names `SetAiSpendCap` as the remedy. **Requires octo-sdk with
  `IAiServicesClient.ApplyStarterDefaultSpendCapAsync` and octo-ai-services with the endpoint (both AB#8452).**
- **AB#8452 — `InstallBlueprint --child-tenant-id` installs into a child tenant, and the starter gets its cap there too.**
  `InstallBlueprint -b <blueprint> -ctid <child>` installs into a child tenant (at any depth) of the context's tenant with
  the caller's token for that child (the token path of `Delete --disable-features`). From the system tenant with
  `System.Ai.Starter-<version>` a successful install then sets the child's default LLM cap (`starterDefault`) with the rules
  of `Create --blueprint`: person login only (a client-credentials session skips the call with a warning naming
  `SetAiSpendCap`), an existing cap is never changed, a person login without an AI service URL stops before the install.
  This is the second call of the starter path until a starter can be created with its blueprint in one call (AB#10065).
- **AB#9060 — archive commands run the System.StreamData methods.** `ActivateArchive`, `DisableArchive`, `EnableArchive`,
  `RetryArchiveActivation`, `DeleteArchive`, `AddArchiveColumn`, `AddComputedColumn`, `RemoveComputedColumn`,
  `UpdateComputedColumnFormula`, `RetryComputedColumnBackfill`, `FreezeRollupArchive`, `UnfreezeRollupArchive`,
  `RewindRollupWatermark`, `RecomputeArchive` and `BackfillRollup` call the CK methods of `System.StreamData` (generated from
  `System.StreamData-[1.30,2.0)`) through the asset repository instead of the REST endpoints; names, arguments and output are
  unchanged. The lifecycle and column methods run through the client of the archive's concrete type (one GraphQL read of the
  archive's type first). `RecomputeArchive` and `BackfillRollup` follow the operation of `Recompute-2` / `BackfillFromSource-2`
  by its handle; a recompute job that ended Failed prints its job line and exits with 0, as before. A refused call prints the
  declared code, message and parameters (exit -3). **Requires an asset repository whose tenant has System.StreamData 1.30.0**
  (no REST fallback) and the role `StreamDataAdmin`, as the REST endpoints did. The reads, the rollup check/repair, the stream
  data switches and the archive data export/import stay REST.
- **AB#8455 — Tenant administrators manage agents with octo-cli.** `CreateAgent`, `UpdateAgent`, `EnableAgent`,
  `DisableAgent` and `GetAgents` (list, or one agent with `-a`) call the agent tools of the MCP service (`create_agent`,
  `update_agent`, `set_agent_enabled`, `list_agents`, `get_agent`) on `<McpServiceUrl of the context>/<tenant>/mcp` with
  the signed-in user's token, so the checks stay in the MCP service (the write commands need a tenant administrator and
  refuse an agent's own token; a refusal ends with the tool's code, e.g. `NotTenantAdministrator`). No per-call URL option and no client-secret option; the token is never
  logged or printed. A refusal of `create_agent` after a write no longer claims that nothing changed. Listing agent runs
  is not part of this change (it needs the run orchestrator). **Requires octo-mcp-service with the
  agent tools (AB#8454) and the context field `McpServiceUrl` (AB#9647).**
- **AB#9872 — client role commands reach a child tenant.** `GetClientRoles`, `AddClientToRole` and `RemoveClientFromRole` take
  the optional `-ctid|--child-tenant-id <tenant>` (the option name of `ProvisionClientInTenant`): they act in that child tenant
  (at any depth) of the context's tenant with the caller's token for it, obtained like `Delete --disable-features` does (token
  exchange of a signed-in user, or the client's mirror in a client-credentials session), so a role grant on every tenant of a
  cluster needs only the parent context. A tenant that is not listed by `GetTenants -r` of the context, the context's own
  tenant and a caller without a token for the child end with a message naming the tenant and exit code -5; a refusal in the
  child keeps exit code -3. No token is printed. Same options and output as before; without the option nothing changes.
  Needs no new server version.
- **AB#9699 — `GetClientRoles` lists the roles of a client in a tenant.** `octo-cli -c GetClientRoles -id <clientId>` prints
  the roles assigned directly to the client in the tenant of the context as JSON (`Id`, `Name`; group-inherited roles are not
  listed), read-only through the existing identity REST reads, so operators can check a grant such as `CommunicationManagement`
  for the CD deploy clients before and after a change; standard output carries only the JSON (logs go to standard error), so
  scripts can pipe it. An unknown client or tenant ends with a message naming it and exit
  code -5 (a context whose tenant does not exist usually stops earlier, at sign-in, with -4). Needs no new server version.
- **AB#8690 — `SetAiSpendCap` and `GetAiSpend` (AI services group).** `SetAiSpendCap -t <tenant> -c <EUR> -r <reason>
  [-ks <key source>]` sets the monthly LLM spend cap of a tenant for the central-key LLM gateway
  (`PUT system/v1/aiSpendCaps/{tenant}`); without `-ks` the tenant keeps its stored key source (`CentralKey` when it has none yet); only a context of the system tenant with the role `AiBudgetAdmin` succeeds,
  every change is audited by the AI service. A cap that is not a decimal number of 0 or more (with `.`), an unknown key
  source or a missing reason is refused before any request. `GetAiSpend` shows key source, cap and the spend (spent,
  reserved, calls, reset) of the current and previous UTC month: of the context's own tenant, or with `-t` of another
  tenant through the cap administration.

### Removed

- AB#10676: `RedeemAiTicket` and the environment variables `OCTO_CLI_AI_ACCESS_TOKEN` / `OCTO_CLI_AI_REFRESH_TOKEN`. The
  AI service no longer has credential tickets; use `RegisterAiCredentials`.

### Changed

- AB#10950 (Feature AB#5706): `Restore` in the tenant of the context runs through the asynchronous CK method
  `System.Bot/TenantRepository.Restore-1` and no longer polls the deprecated bot job API: the file goes to the tenant tus
  route of the bot, without `-w` the command prints the operation id, with `-w` it reports failed archives, not-checked
  rollups and warnings exactly as before (same exit codes). The HTTP 404 `Tenant '<id>' does not exist.` the asset
  repository answers while the tenant is replaced no longer ends the wait as a failure; it is read through for at most
  10 minutes, and the final state comes only from the operation. The job API is used from the same upload when the
  service lacks the method, and for another tenant (`-tid`). **Requires octo-sdk and bot services with AB#10950 for the
  method path.**

- AB#10950 (Feature AB#5706): `ImportCk`, `ImportRt`, `ImportFromCatalog` and `FixAll` import through the asynchronous CK
  methods `System.Bot/TenantRepository.ImportCk-1`, `ImportRt-1` and `ImportFromCatalog-1` and no longer poll the
  deprecated bot job API: `ImportCk` and `ImportRt` upload the file to the tenant tus route of the bot service; without
  `-w` the command prints the operation id, with `-w` the progress and the imported model ids. A refusal of the tenant
  upgrade guard prints the same blocker list, joint command and message as before. A source draft that does not
  compile (`CK_MODEL_COMPILE_FAILED`) prints one line per finding (`[number] file element: text`) for the method and the
  REST path (the REST path printed the raw problem body before). The REST imports are used only when
  the service lacks the method, with one deprecation warning per endpoint. **Requires bot services and asset-repo
  services with AB#10950 for the method path; older services keep the REST path.**

- AB#10948 (Feature AB#5706): `ExportArchiveData` and `ImportArchiveData` run, for the tenant of the context, through the
  asynchronous CK methods `System.Bot/TenantRepository.ExportArchiveData-1` and `ImportArchiveData-1` and no longer poll
  the deprecated bot job API `system/v1/jobs`: the command prints the operation id and, while it waits, the progress;
  without `-w` `ImportArchiveData` ends after the start (read the operation with `GetOperation -id <id>`). The file is
  uploaded once; the job API is used, from the same upload, when the service lacks the method and for another tenant
  (`-tid <child>`). Downloads (`Dump`, `DownloadDump`, `ExportArchiveData`, `ExportRtByQuery`, `ExportRtByDeepGraph`) use
  the tenant route `{tenantId}/v1/jobs/download` (octo-sdk). A command that still calls the deprecated job API logs one
  deprecation warning per endpoint: `Restore` of another tenant (the context's own tenant uses Restore-1 since AB#10950),
  `ImportCk`, `ImportRt`, `ImportFromCatalog` and `FixAll` only on the fallback of an older bot service or another tenant
  (the import methods since AB#10950), and the job types without an operation handle (the runtime-model exports,
  `RunFixupScripts`, `ReprotectSecrets`, `RestoreSecretSweepDump`).
  **Requires octo-sdk with AB#10948.**

- **AB#10849 (Feature AB#10091) — `SetKnowledgePageStatus` calls the knowledge curator channel of the AI service.**
  Since System.Ai 4.23.0 a person no longer writes a knowledge page through GraphQL. The command now calls
  `POST <AiServiceUrl>/<tenant>/v1/knowledgePages/<slug>/status` (octo-sdk `IAiServicesClient.SetKnowledgePageStatusAsync`),
  which needs the person's own login of the tenant and the role `KnowledgeCurator`; the AI service writes the status and
  the page version. **Breaking:** the `-tid` argument is removed: the command works on the tenant of the context only
  (use `--context` for another tenant). New optional `-ev`/`--expectedVersion`: the change is refused (HTTP 409) when the
  page moved on since you read it. The command moved to the "AI Services" group. Refusals (403, 404, 409, 400) are
  printed with the service's detail. **Requires** octo-sdk with AB#10849 and AI services with System.Ai 4.23.0.

- **AB#10497 — HTTP stub tests start reliably in a full test run.** The loopback HTTP stubs of `ManagementTool.Tests`
  (`GraphQlListener`, `WireService`, the identity stubs of `ClientRolesChildTenantCommandTests` and
  `GetClientRolesCommandTests`, the fake services of the secret and password canary tests, `CreateTenantBlueprintCommandTests`
  and `ForbiddenRoleMessageTests`) start through `LoopbackHttpListener`: a new listener for every port attempt (a failed
  `Start()` disposes the listener, so a retry on the old one threw `ObjectDisposedException`), a random port per attempt and
  at most 20 attempts, instead of binding once to a port another test could take. Tests only, no `src` change.
- **AB#9286 — waited jobs print their warnings; a restore with warnings only exits 0.** Every `-w` job command prints each
  warning of the finished job (`JobDto.Warnings`; from an older bot `Reason` of a `SucceededWithWarnings` job), for example
  "run ClearCache for the tenant" after a restore whose tenant notification failed. Such a restore now ends with
  "restored with N warning(s)" and exit code **0** instead of the generic "restored with warnings … not fully restored" and
  exit -5, when the bot sends `JobDto.Warnings` (with an older bot the warning is printed and the restore still exits -5:
  it cannot be told apart from a failed rollup reconcile there); failed archives and blocking not-checked rollups (also a
  failed rollup reconcile, `ReconcileFailed`) still exit -5. Needs octo-sdk with `JobDto.Warnings`. Docs:
  `docs/tenant-data-operations.md`.
- **AB#9338 — CK import help on System models.** The help and the generated command reference of `ImportCk`, `ImportFromCatalog` and
  `CheckUpgrade` say that System and System.* models are service-managed and are upgraded by updating the services: `ImportCk` refuses them
  with `403 CK_SERVICE_MANAGED_MODEL` (also with the force option), `ImportFromCatalog` skips them in its dependency resolution (403 only
  when the catalog content behind another id is a System model); the phrase "also for System" is gone. `CheckUpgrade` is described as a
  read-only preview for them. Help text only, no behaviour change.
- **AB#9059 — tests ready for the obsolete stream-data REST methods.** `AddArchiveColumnCommandTests` and
  `ComputedColumnBackfillCommandTests` assert that the REST methods `AddArchiveColumnAsync` / `AddComputedColumnAsync`
  of `IStreamDataServicesClient` are not called; that assertion now suppresses `CS0618` for its own lines, so the test
  build stays green when octo-sdk marks the 15 replaced archive methods `[Obsolete]` (AB#9059 part 2). No `src` change:
  the commands call the System.StreamData method clients since AB#9060.
- **AB#7970 — `Setup` creates the first administrator of a child tenant.** New `-tid/--tenantId` calls `POST {tenant}/v1/setup` with a client-credentials token issued for that tenant (the context's own when it was signed in on that tenant, else one requested with `OCTO_CLI_CLIENT_ID`/`OCTO_CLI_CLIENT_SECRET`, e.g. of the client that created the tenant). A signed-in user is refused and pointed to `Create` / `ProvisionCurrentUser` and `CreateUser`, because the token exchange would create a user in the tenant and the setup runs only while it has none. Without `-tid` (or with `-tid octosystem`) `Setup` keeps the former `system/v1/setup` call without a token, whatever the tenant of the context.
- **AB#9609 — NuGet dependency pass.** Updated NLog.Extensions.Logging 6.3.0, System.IdentityModel.Tokens.Jwt 8.23.0 and Microsoft.CodeAnalysis.CSharp 5.12.0 and the test packages (coverlet.collector 10.1.1, Microsoft.NET.Test.Sdk 18.12.0, xunit.v3.mtp-off 4.0.3, xunit.runner.visualstudio 4.0.1); no behaviour change.
- **AB#9053 — Communication write commands run the System.Communication methods.** `DeployPipeline`, `ExecutePipeline`,
  `SetPipelineDebug`, `MovePipelinesToAdapter`, `Deploy/UndeployDataFlow`, `Deploy/UndeployDeploymentSite`,
  `Deploy/UndeployTriggers`, `Deploy/UndeployWorkload`, `UpdateWorkloadChartVersion`, `CancelQueuedExecution` and
  `RotateAdapterServiceAccountSecret` call the CK methods (method clients generated from `System.Communication-[4.19,5.0)`)
  instead of the REST endpoints; names, arguments and output are unchanged, the reads stay REST. A refused call prints the
  code and message of the method error and exits with -3. **Requires communication controller services with System.Communication
  4.19.0; roll them out before this CLI version.** **Every one of these commands now needs the role `CommunicationManagement`**
  (REST accepted any `octo_api` caller): grant it to the users and client credentials clients that run them, including the
  CD deploy clients, before they use this version. There is no REST fallback: against an older communication controller the
  commands stop with a message naming the needed version.
- **AB#9045, AB#9046 — Identity administration commands run the System.Identity methods.** The write commands of groups,
  clients (create, update, scopes, delete, roles, overlays, mirrors), API secrets, roles, API scopes and resources, data
  permissions and policies, e-mail domain group rules, external tenant user mappings, admin provisioning and identity providers
  call the CK methods (method clients generated from `System.Identity-[3.8,4.0)`) instead of the REST endpoints; names,
  arguments and output are unchanged. A refused call prints the code and message of the method error and exits with -3. A new
  secret is printed once and never logged. **Requires octo-identity-services with the wave 2 methods (System.Identity 3.8.0); roll
  out identity before this CLI version.** There is no REST fallback: against an older identity service the commands stop with a
  message naming the needed version (and, for the secret-carrying commands, `Methods:Identity:EnablePasswordMethods`).

### Fixed

- **AB#10670 — `UpdateIdentityProvider` and `DeleteIdentityProvider` work for every identity provider type.** Both
  read the provider first to pick the method of its type, and that read came back as the base type, so they ended with
  `Unsupported identity provider type` or `Unknown identity provider type.` (seen on OctoTenant providers). The cause
  was the identity client of octo-sdk; this release needs the octo-sdk package with that fix.

- **AB#10645 — `CreateFixupScript -r` updates an existing fixup script.** The replace path sent its item as `entities`,
  while the update mutation declares `$entity`, so the server refused it with "Variable '$entity' is invalid. No value
  provided for a non-null variable." and the script stayed unchanged. It now sends `entity`, like the create path, and
  prints "Fixup script with id '...' updated". Tests: `CreateFixupScriptCommandTests` validate the update and create
  mutations, with their variables as the SDK client serializes them, against the asset repository schema snapshot.

- **AB#10612 — `Dump` downloads with a current token; `DownloadDump` fetches the file of a finished dump.** A dump that
  ran longer than the access token lifetime succeeded on the server and then failed in the download with 401: the wait
  refreshed only the tenant client's token, the download sent the bot client's token from the start of the command. Every
  job download (`Dump`, `ExportArchiveData`, the runtime model exports) now applies the bot client's current token right
  before the request, refreshed only when it is about to expire, and on a 401 applies the current token once more and
  retries once; a token the server revoked before it expired is not refreshed, so that retry fails again with 401. New
  read-only command `DownloadDump -id <operationId> -f <file>` downloads the file of a dump operation that already
  succeeded (it refuses an unfinished, failed, unknown-state or non-dump operation and downloads nothing then). A dump of
  another tenant (`Dump -tid <other>`) runs through the job API and has no operation id, so `DownloadDump` cannot fetch it. Docs: `docs/tenant-data-operations.md`. Tests: the HTTP stubs of
  `ManagementTool.Tests` (`LoopbackHttpListener`) start on a loopback port the operating system reports free instead of
  a fixed port range per test class; on a workstation where another process held the whole range 37000-38999 the two
  `LoopbackHttpListenerTests` failed on `main` as well.

- **AB#8906 — octo-cli keeps working when the asset repository refuses unbounded queries.** The by-name lookups ask for
  one item (`first: 1`): `CreateFixupScript` (fixup by name), `GetClientMirrorRoles` (client by client id) and the API scope/resource runtime-id lookups of the identity method
  commands; `SetKnowledgePageStatus` asks for two pages by slug (`first: 2`), so a duplicate slug is still refused. The runtime query guard (AB#8898) refuses queries that select items without `first` once it runs in
  `Enforce`. `GraphQl` names the code and message of the first errors (at most three) in its error line, e.g.
  `ASSET1007: The query on CK type '...' was refused ...` with the limit; the response body stays on standard error.
  Every query of octo-cli is checked by `GraphQlQueryBoundsTests` (`first` <= 1000 or a key lookup).

- **AB#9266 — The help of the API secret commands and `AddClientCredentialsClient` names both role settings.** It said
  `TenantManagement` or `UserManagement` were only enough while `SecretManagementRoleEnforcement=Warn`; the identity service
  also lets them through while `RoleEnforcement=Warn` and refuses them only when `SecretManagementRoleEnforcement=Enforce` and
  `RoleEnforcement` is not `Warn`. Help text only, no behaviour change.

- **AB#9063 — `LogInClientCredentials` no longer replaces an interactive login without a word.** Context names are matched
  case-insensitively, so `--context local_octosystem` selected the stored context `local_OctoSystem` and its device-code login
  was overwritten by a client-credentials token. The command now refuses, names the matched context and changes nothing when the
  context holds an interactive login or the requested name matched the stored one only by case; `--replace-login` (`-rl`)
  replaces the login explicitly. Re-running the login on a client-credentials context with its exact name works as before. When a rejected refresh
  token is replaced through the client-credentials environment variables (AB#4754 fallback), octo-cli now warns and names the
  context instead of logging an info line.

- **AB#9103 — SetKnowledgePageStatus writes its version under the tenant key `<slug>@t<n>`.** `<slug>@<n>` belongs to the
  blueprint seed (decision Odin 2026-11-16, same rule as the knowledge tools of octo-mcp-service). Before, a status version
  could take the key of the blueprint's next version, and UpdateBlueprint then kept the tenant entity: the platform update
  was lost without a PlatformUpdateAvailable finding. The number continues the page's one sequence (history query
  `^<slug>@t?[0-9]+$`); existing plain tenant keys are counted as before.

### Added

- **AB#9647 - `ListKnowledgePlatformUpdates` and `AdoptKnowledgePlatformUpdates`.** Operators adopt newer Blueprint versions of unedited knowledge pages right away instead of waiting for the AI service's 15-minute pass, also where agents have no MCP client. Both commands call the MCP tools `knowledge_list_platform_updates` / `knowledge_adopt_platform_updates` on `<MCP service URI>/<tenant>/mcp` with the context's own token (exchanged for another tenant like every command), so the rules are the tool's: edited pages are never changed. `AdoptKnowledgePlatformUpdates --dryRun` only lists; `--runRef` is stored as `AdoptedByRun` (default `octo-cli:<UTC time>`). New context field `McpServiceUrl` (`AddContext -msu`, `Config -msu`, shown by `ListContexts`; https, http only for localhost); the commands take no per-call URL, so the token goes only to the MCP service of the context. A run that fails part-way prints the pages it already switched.

- **AB#9577 — `Create --blueprint` creates a tenant with a catalog blueprint applied in one call.** `--blueprint <Name>-<version>`
  (`-b`) sends `blueprintId` with the create; the asset repository applies it in the create transaction, so an unknown or failing
  blueprint ends the command with exit -3 and the service's message and leaves no tenant behind (the user is not provisioned).
  Combines with `--database`, `--scratch` and `--no-provision`; without it the calls are unchanged. Needs octo-sdk with the
  `CreateTenantAsync(…, blueprintId)` overload.

- **AB#8966 — `UninstallBlueprint --dry-run` and the kept entities.** `--dry-run` (`-dr`) lists the entities an uninstall would
  erase and the tenant-owned seed entities it would keep, with the reason (`Edited`, `Referenced` with the referencing rtIds,
  `NotComparable`, `EraseFailed`), without changing anything and without a prompt. It calls the asset repository's
  `POST blueprints/{name}/uninstall/preview`; an asset repository without AB#8966 answers an empty 404 and nothing happens ("not installed" is a 404
  with a message). With the new SDK a blocked uninstall (409) prints the `--cascade` hint again instead of an exception. A failed or blocked
  uninstall (or dry run) now ends with a non-zero exit code after printing the result. Both modes
  log one line per kept entity; the JSON output carries `DryRun`, `DeletedEntities` and `TenantOwnedKept`. The confirmation
  prompt now says that unedited tenant-owned seed entities are erased too.

### Changed

- **AB#9010 — Help never shows a password as an argument.** `Setup` gets help samples (hidden prompt and
  `--password-stdin`) and a note; the notes of `Setup`, `CreateUser` and `ResetPassword` name `-p/--password` as deprecated,
  removal date to be announced (AB#8861). Help text only, no behaviour change.

- **AB#8418 — CreateUser and ResetPassword run the User password methods.** Both commands now call the CK methods
  `System.Identity/User.CreateUser-1` / `User.ResetPassword-1` through GraphQL instead of the REST endpoints
  `POST users` / `POST users/ResetPassword`. Names, options, the confirmation prompt and the output are unchanged; the
  password is read from the hidden prompt, `--password-stdin` or `OCTO_CLI_NEW_PASSWORD` (`-p` keeps its deprecation
  warning) and travels only in the request body. Refusals are decided by the server and printed as code and message with
  exit code -3 (`USER_ALREADY_EXISTS`, `USER_NAME_RESERVED`, `PASSWORD_POLICY_VIOLATION` followed by the codes of the failed rules in brackets,
  `SHADOW_USER_PASSWORD_NOT_ALLOWED`, `METHOD_FORBIDDEN`, `METHOD_TARGET_NOT_FOUND`). **Needs** identity services 3.5.57
  (CreateUser) / 3.5.52 (ResetPassword) or newer with `Methods:Identity:EnablePasswordMethods` on; against an older
  service the command stops with a message naming that version - there is no REST fallback. This replaces the AB#8839
  detection of identity services before 3.5.55. Tests prove with a canary password that it appears in no log line (Trace
  included), no console output and no request URL.

### Added

- **AB#8778 — Tenant-owned seed refresh in the update output.** `PreviewBlueprintUpdate` and `UpdateBlueprint` (also
  `--dry-run`) log two more tenant-owned tables: the unedited entities that receive the changed seed
  (`tenant-owned, refreshed`) and the ones the update keeps although the seed changed because they differ from the installed
  seed (`tenant-owned, update available`). Information only; `--failOnBlanking` ignores them. Needs octo-sdk and asset repository with AB#8778.

- **AB#8446 — Dump follows the operation handle; GetOperation and ListOperations.** `Dump` for the tenant of the
  context runs the asynchronous CK method `System.Bot/TenantRepository.Dump-1` (bot services AB#8445): it prints the
  operation id and the progress (state, stage, percent, job id) read from `runtime.operations`, honours the service's
  `retryAfterSeconds` instead of polling every 2 seconds, refreshes the token before every read and downloads the job of
  the result as before. A declared error (`DUMP_FAILED`, `DUMP_INTERRUPTED`) and a lost handler
  (`METHOD_OUTCOME_UNKNOWN`, `reason=handler-lost`) end the command with exit -3 and nothing is downloaded. It uses the
  job API unchanged when the asset repository rejects the method document (no System.Bot 3.7.0 / no operation handles)
  or no handler is live (`METHOD_HANDLER_NOT_AVAILABLE`), and always for a tenant other than the context's. New commands
  `GetOperation -id <operationId> [-w] [-j]` and `ListOperations [-m] [-s] [--since] [-a] [--skip] [-t] [-j]` read the
  operations of asynchronous CK methods; `OPERATION_NOT_FOUND` / `OPERATION_QUERY_REFUSED` exit -3. Their standard output
  carries only the answer (logs on standard error), so `-j` can be piped. Needs the octo-sdk
  package with `CkOperationsClient` (octo-sdk AB#8446).

### Fixed

- **AB#8968 — SetKnowledgePageStatus keeps the version chain of a knowledge page.** The status version takes the next free
  number (above the current version and every existing version, e.g. a seeded Blueprint version not adopted yet) instead
  of `CurrentVersion + 1`, so a version name is never written twice, and records the replaced version as `BaseVersion`
  (System.Ai 4.11.0 or newer). A verify no longer cuts the ancestor chain of the platform-update rule (AB#8780): Blueprint
  versions the person already saw are not reported as `PlatformUpdateAvailable` again. A verified page counts as edited:
  a newer Blueprint version is reported, never adopted automatically.

- **AB#8838 — AddUserToRole / RemoveUserFromRole work against released 3.5.x servers again.** Since AB#8417 the commands
  run the CK methods `System.Identity/User.AddRole-1` / `RemoveRole-1`, which exist only from asset repository 3.5.43 and
  identity 3.5.52 on. An older server (e.g. OctoMesh 3.5.23) rejected the call with
  `The CK method call 'System.Identity/User.AddRole-1' failed: VARIABLES_ARE_INPUT_TYPES` and the role was not assigned.
  When the server's schema lacks the method (GraphQL validation error) or no handler is live, the commands now log one
  line and use the REST endpoint of those servers; other refusals are reported as before (exit -3). `AddUserToRole` with
  an unknown role now exits with -3 instead of 0. `AddClientToRole` / `RemoveClientFromRole` use REST and were not
  affected.
- **AB#8839 — ResetPassword against an identity service before 3.5.55 says what is wrong.** Since AB#8008 the new
  password travels only in the request body; older identity services accept it only in the URL and answered
  `BadRequest: … "password":["The password field is required."],"userName":["The userName field is required."]`, which
  read as if the CLI had sent neither. The command now recognizes that answer and exits with -3 and one message: the
  identity service is older than 3.5.55, the password was not changed, update the identity service or let the user reset
  the password with "Forgot password" on the sign-in page. Blank values keep the original validation errors (a current
  identity reports them as missing too). octo-cli still never sends the password in the URL.
- **AB#8570 — no credentials in error output.** A failed server call no longer prints the request's
  `Authorization` header, cookies, bearer tokens or credential fields of a request body. A service with the
  ASP.NET Core developer exception page (the local stack) answers a 500 with a page that echoes the request
  headers; that body reached the console and the log file as part of the error message. Every log line (console,
  log file, every level, exception texts included) and the GraphQL error body on standard error now pass through
  one central redaction (`ErrorOutputRedactor`, wired into the NLog layouts by `RedactedLogOutput`). Status and
  the server's error message stay visible; the developer page's header section is replaced by
  `[request headers removed by octo-cli]`, credential values by `[REDACTED]`. A custom `nlog.config` with a
  lower log level is redacted the same way.
