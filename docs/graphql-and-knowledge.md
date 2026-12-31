---
description: The GraphQl command, SetKnowledgePageStatus (AI service curator channel), and validating hand-written GraphQL documents against the asset repository schema.
applies_to: **/Asset/{GraphQl,Knowledge}/**, MachineReadableOutput.cs, **/Fixtures/**
---

# GraphQL command and knowledge page status

## GraphQl: run a GraphQL query against any tenant

`octo-cli -c GraphQl -tid <tenant> -q "<query>"` (`Asset/GraphQl/GraphQlCommand.cs`) sends one GraphQL query or mutation to
`tenants/<tenant>/GraphQL` and writes the response JSON, unmodified, to standard output. It replaces the scripts that read the
token out of `contexts.json` and call the route with curl or Python: the token is chosen by the SDK
(`IAssetServicesClient.SendGraphQlAsync`, see octo-sdk CLAUDE.md) with the same rule as every other tenant-addressed command: a token for the addressed tenant is used as is, a token of another tenant (the usual case: a root-tenant context,
`-tid` a child) is exchanged for a token of that tenant, cached per tenant in the context entry, and the context token is
**never** sent as a fallback.

- **Arguments:** `-tid/--tenantId` (default: the tenant of the context; lower-cased), the document from `-q/--query <text>`,
  `-f/--file <path>` or standard input (`-si/--stdin`, and also when nothing else is given and input is piped; only one source),
  `-vars/--variables <json object | @file>`, `-on/--operationName`. Works with `--context <name>` like every command.
- **Output for scripts:** standard output carries the answer and nothing else. The banner, context lines and all log output
  go to standard error for this command: `MachineReadableOutput` (pre-scan of the raw command line in `Program.Main`, like the
  context selection) switches the console log target to `StdErr`; its list `CommandNames` is the place to register another
  command with this property. The body is written as the service sent it plus a final line break if it had none, so
  `octo-cli ... | jq` and `ConvertFrom-Json` work. `GetOperation`, `ListOperations`, `GetIndexUpgradeState`, `GetIndexStates`, `ListBlueprintSnapshots` and `GetBlueprintSnapshot` are registered too, so their
  `-j` output can be piped, and `GetClientRoles` (AB#9699), whose role list scripts read before and after a grant. The other commands print JSON through `IConsoleService`/the logger on standard output with banner
  and log lines mixed in.
- **Exit codes:** 0 success. GraphQL errors (non-empty `errors`, HTTP 200 or 400) print the body to standard error, nothing to
  standard output, exit `-5`. The error line names the code and message of the first errors (at most three, the rest counted),
  e.g. `ASSET1007: The query on CK type '...' was refused ...` when the runtime query guard refuses an unbounded query in
  `Enforce` (AB#8898, AB#8906): add `first` (at most 1000) and page with `after`. A tenant where the operator is not provisioned, an exchange denial or a 403: the tenant-token message
  (tenant, cause, step `ProvisionCurrentUser -ttid <tenant>`), exit `-4`, no request is sent for a denied exchange.
  Missing/ambiguous document or invalid variables: exit `-5`. Transport/5xx: `-3`.
- **No token exposure:** the command logs the service URI and the tenant only; no token, header or request body is logged at any
  level, and exception texts do not contain token content (canary-token tests).
- **Tests:** `GraphQlCommandTests` (arguments, sources, stdout/stderr, exit behaviour, fake client), `GraphQlCommandPathTests`
  (real command, `AuthenticationService`, `AssetServicesClient`; loopback listener proves the tenant token, not the context
  token, reaches `/tenants/<t>/GraphQL`; canary context token appears in no output, log or exception; denials send nothing),
  `MachineReadableOutputTests`.
- The command is documented in the `octo` skill command reference (octo-claude-skills), not here.

## SetKnowledgePageStatus: the human path to a knowledge page status

`octo-cli -c SetKnowledgePageStatus -s <slug> -st <Draft|InReview|Verified|Rejected> [-n <note>] [-ev <version>]`
(`Asset/Knowledge/SetKnowledgePageStatusCommand.cs`, command group "AI Services"). Decision G2a: **Verified is never set
over MCP**; MCP callers are always AI clients, so octo-mcp-service `knowledge_set_status` refuses `Verified` for every
caller (`VerifiedNotAllowedOverMcp`). A person sets it with this command (later: the Refinery Studio review view).

- **Curator channel (AB#10849, Feature AB#10091).** Since System.Ai 4.23.0 a person no longer writes a knowledge page
  through GraphQL: `KnowledgePage` and `KnowledgePageVersion` are written only by the channels
  `System.Ai/KnowledgeTools` and `System.Ai/KnowledgeCuration`. The command calls
  `IAiServicesClient.SetKnowledgePageStatusAsync` (octo-sdk), i.e. `POST <AiServiceUrl>/<tenant>/v1/knowledgePages/<slug>/status`
  of the AI service with the context's token. The service admits only a person's own, undelegated token of that tenant
  with the role `KnowledgeCurator` (blueprint System.Ai.Knowledge) and refuses every other caller with 403 before it reads
  any page. It appends the page version itself (same content, author `user:<sub>`, the note or `status <Status>`, next
  free number `<slug>@t<n>`, `baseVersion`, content hash), so octo-cli no longer ports the render and hash of the
  knowledge tools.
- **Tenant of the context only.** The former `-tid` argument is gone: the AI service client is anchored at the context's
  tenant, and the channel takes no token of another tenant. For another tenant use a context of that tenant
  (`--context`).
- **User login only**: the context's access token must carry a `sub` claim (interactive `LogIn`). A client-credentials
  context (no `sub`) or no token is refused **before** anything is sent. The server check is the role above.
- **Concurrent writes**: `-ev <version>` sends the version the person reviewed; the service refuses the change with 409
  when the page is at another version ("Read the page again and set the status again"). Without `-ev` the status is set
  on the current version.
- **Refusals** are printed as one line with the service's detail: 403 (own login of the tenant and the role
  `KnowledgeCurator`), 404 (unknown page), 409 (stale `-ev`), 400 (invalid input). Other failures keep the runner's
  handling.
- **Limits**: the note (max. 500 characters) is not checked by the MCP content guard. Duplicate slugs are refused by the
  service.
- Tests: `SetKnowledgePageStatusCommandTests` (request to the curator channel, status spelling, note and expected version,
  client-credentials refusal, local input checks, no `-tid`, 403/404/409 texts, other failures).

## ListKnowledgePlatformUpdates / AdoptKnowledgePlatformUpdates: adopt Blueprint page versions now

`octo-cli -c ListKnowledgePlatformUpdates [-tid <tenant>] [--json]` and
`octo-cli -c AdoptKnowledgePlatformUpdates [-tid <tenant>] [--dryRun] [--runRef <id>] [--json]`
(`Asset/Knowledge/*KnowledgePlatformUpdatesCommand.cs`, shared part `KnowledgePlatformUpdatesMcp.cs`).

- **Why.** A blueprint update brings new Blueprint versions of knowledge pages but never refreshes an existing page. The AI
  service adopts unedited pages of every AI tenant by itself every 15 minutes; these commands are for adopting
  immediately (e.g. right after a blueprint update during a rollout), also on clusters where agents have no MCP client.
- **Same rules by construction.** The commands do not reimplement the rule: they call the MCP tools
  `knowledge_list_platform_updates` and `knowledge_adopt_platform_updates` of the MCP service. Only a page whose current
  version is a Blueprint version (never edited in the tenant) is switched; edited pages are listed as `Available` and keep
  their content. `--dryRun` calls only the list tool and writes nothing.
- **Endpoint and token.** `Services/McpToolClient.cs` is a minimal MCP Streamable HTTP client (`initialize`,
  `notifications/initialized`, `tools/call`; plain JSON or SSE answers) on `<MCP service URI>/<tenant>/mcp`; a trailing
  tenantless `/mcp` of the URI is cut. The URI comes only from the context field `McpServiceUrl` (`AddContext -msu`,
  `Config -msu`); there is deliberately no per-call override, so an instruction to "pass -msu <url>" cannot send the
  token elsewhere. The URL must be https; plain http is accepted only for a loopback host (`Services/McpServiceUrlRule.cs`,
  checked by `AddContext`, `Config` and before every call). Without a URL the command stops before anything is sent. The token is the context's
  own, or the one exchanged from it for another tenant (`ITenantTokenProvider`, as for every command; no fallback to a token
  of another tenant). It goes only into the `Authorization` header and is never logged or printed, at any log level
  (also Trace in `nlog.config`; octo-cli has no `--verbose` switch); `McpToolClient` redacts it from the error texts of
  the MCP service, and every exception text, the tool's own `errorMessage` included, passes the central
  `ErrorOutputRedactor` before it is written.
- **Run reference.** `--runRef` (1-200 characters) is stored on every switched page as `AdoptedByRun`; default
  `octo-cli:<UTC time>`. The AI service's own pass stores `ai-service/knowledge-platform-updates/<UTC time>`.
- **Errors.** A refused tool answer (`isSuccess: false`) stops with the tool's error code and message. When the adopt tool
  fails part-way (one transaction per page) its answer already lists the pages it switched: the command prints them (or
  the JSON) first and the error says how many were switched; "nothing was changed" only when none were. HTTP 401/403 names
  `LogIn` and the MCP service URI of the context.
- Tests: `KnowledgePlatformUpdatesCommandTests` (tool, endpoint, token, dry run, default run reference, no URI, refusal,
  part-way failure, no per-call URL, the https rule in `AddContext`, exchanged token for another tenant and no fallback
  when it is refused, token never in logs or output at any level) and `McpToolClientTests` (session, SSE, HTTP 401, tool error result, both
  without the token).

## GraphQL documents against the asset repository schema

Tests that fake `SendGraphQlAsync` accept any document; the asset repository validates it and answers HTTP 200 with
`errors`. `SetKnowledgePageStatus` shipped with `query knowledgePage($slug: String!)` for `fieldFilter.comparisonValue`
(type `SimpleScalar`) and failed on every real server ("Variable '$slug' of type 'String!' used in position expecting
type 'SimpleScalar'"). Hand-written GraphQL documents are therefore validated in the tests:

- `tests/ManagementTool.Tests/AssetRepositoryGraphQlSchema.cs` builds the schema from an introspection snapshot of a real
  asset repository (`Fixtures/asset-repo-schema.test-2-ai-sandbox.json.gz`: a shared test environment, a sandbox tenant, System models
  only, descriptions stripped; `ValidateAgainstSystemBotAsync` uses `Fixtures/asset-repo-schema.test-2-system-bot-3.7.json.gz`,
  a scratch tenant with System.Bot 3.7.0 and `runtime.operations`) with **GraphQL.NET 8.8.5, the library and version of the asset repository**, and runs its
  core validation rules on a document **with its variables** (field and argument names, variable types in their
  positions, input object fields and enum values). The repository's own scalars (`SimpleScalar`, `OctoObjectId`,
  `DateTime`, …) accept any value: their value formats are not checked.
- Use it for every hand-written GraphQL document: capture what the command sends from the fake and call
  `AssetRepositoryGraphQlSchema.ValidateAsync(document, variablesJson)`; expect no errors.
- **Bounded queries (AB#8906).** Every query that selects runtime entities carries `first` <= 1000 or is a key lookup
  (`rtId`/`rtIds`); the runtime query guard of the asset repository refuses anything else in `Enforce` (`ASSET1007`).
  A lookup by a unique name asks for `first: 1`; a lookup that can return several items pages (`first` + `after`).
  `GraphQlQueryBoundsTests` checks every query constant of `GraphQlConstants` (`SetKnowledgePageStatus` sends no GraphQL
  since AB#10849).
- **Refresh the snapshot** when a document needs a type it does not have (a newer System model, another CK model).
  Read-only, with any user context of a tenant that has the models:
  `octo-cli -c GraphQl --context <ctx> -tid <tenant> -f tests/ManagementTool.Tests/Fixtures/asset-repo-introspection.graphql > schema.json`,
  then `jq -c 'walk(if type=="object" then del(.description) else . end)' schema.json | gzip -9 -n > tests/ManagementTool.Tests/Fixtures/asset-repo-schema.<env>-<tenant>.json.gz`
  and adjust the file name in `AssetRepositoryGraphQlSchema`. Only System models belong in it: the repository is public.
- Limit: the snapshot is a point in time; a later breaking schema change on the server is not seen until the snapshot is
  refreshed.
