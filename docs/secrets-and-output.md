---
description: Output redaction, passwords and secrets never on the command line, credentials only in request bodies.
applies_to: {ErrorOutputRedactor,RedactedLogOutput,SecretInput,SecretConsole,StandardStreams,SecretMasker}.cs, **/Identity/{Users,ApiSecrets}/**
---

# Secrets and credentials in input and output

## No credentials in output: ErrorOutputRedactor

A failed server call surfaces as an SDK exception whose message is the **response body** (`ServiceClientResultException`:
`"<Status>: <body>"`). A service on the local stack runs with `UseDeveloperExceptionPage()`; its plain-text 500 page ends
with a `HEADERS` section that echoes the request headers, `Authorization: bearer …` and cookies included. That text used
to reach the console and the log file unchanged.

- **Central, not per command.** `Services/ErrorOutputRedactor.Redact` removes the developer page's header section
  (`[request headers removed by octo-cli]`), the values of credential headers (`Authorization`, `Proxy-Authorization`,
  `Cookie`, `Set-Cookie`, API key / auth token headers), bearer tokens, JWTs and credential-named JSON or form fields
  (`SecretMasker.IsSecretName`: `password`, `clientSecret`, `client_secret`, `access_token`, …) — `[REDACTED]`. Status,
  the server's message, method and URL stay.
- **Where it applies.** `Services/RedactedLogOutput.Enable()` (first line of `Program.Main`) wraps the layout of every
  NLog target (console, log file, counters) in a `RedactingLayout`, also for every later or reloaded configuration
  (`LogManager.ConfigurationChanged`), so a custom `nlog.config` at `Trace` level is redacted too. `StandardStreams.WriteError`
  (the GraphQL error body) redacts as well. Commands and `Runner` keep logging `ex.Message` as before; do not add
  per-command redaction, and do not print response bodies through `Console` directly.
- Tests: `ErrorOutputRedactionTests` (real `ResetPassword` + real `IdentityServicesClient` against a local listener that
  answers 500 with a developer page echoing the `Authorization` header and the request body - now to the user
  lookup that precedes the method call - through the real `Runner` and the `nlog.config` console layout; Info and Trace
  level; fake values only).

## Credentials in the request body: Delete/UpdateApiSecret*

`DeleteApiSecretClient` / `DeleteApiSecretApiResource` / `UpdateApiSecretClient` / `UpdateApiSecretApiResource` go through the SDK
`IIdentityServicesClient`, which now sends the stored secret hash (`POST apiSecrets/{client|apiResource}/{id}/delete` and
`.../lookup`, body `{ valueEncrypted }`) only in the JSON body - never in the URL, where request logs, traces and proxy access logs
capture it. No command code changed; the behaviour comes with the SDK package. Tests: `CredentialsInRequestBodyTests` (real
command + real SDK client against a local listener: method, URL without the value, body). The test found that the SDK's
`UpdateApiSecret*` sent `POST` (the create endpoint) instead of `PUT`, so `UpdateApiSecretClient` / `UpdateApiSecretApiResource`
created an additional secret; fixed in the SDK.

Since the identity wave 2 methods the writes run CK methods instead
([identity commands](identity-commands.md#identity-administration-commands-run-the-systemidentity-methods)): the stored value
travels only as a parameter in the variables of the GraphQL method call (`RemoveSecret`, `UpdateSecret`); the REST `lookup` of
`UpdateApiSecret*` still sends it in the body. A refusal is scrubbed of the value. `Create*ApiSecret*` run `AddSecret`: the
request carries no secret, the method returns the generated clear text once, and the command prints it once in the secret DTO
(stored value computed as the identity service stores it) and never logs it. `CredentialsInRequestBodyTests`,
`ApiSecretValueLoggingTests` and `CreateApiSecretCommandsTests` pin this.

`ResetPassword` used the same REST body form (`POST users/ResetPassword`) and recognized identity services before 3.5.55; it now runs the CK method instead ([identity commands](identity-commands.md#createuser-and-resetpassword-run-the-user-password-methods)), so that REST path and its older-identity detection are gone.

## Passwords and secrets never on the command line

A value on the command line ends up in the shell history and in the process list (`ps`), where every user of the machine and
every process monitor can read it. The commands that take a password or secret therefore read it through
`Services/SecretInput` (`ISecretConsole` = console + environment, faked in tests by `FakeSecretConsole`). Sources, first match
wins:

1. the old argument (`-p`, `-s`, `-cs`) - **deprecated, still works in this release** (removal date to be announced),
   logs a warning naming the alternatives, never the value; it is no longer mandatory in the parser;
2. the stdin flag (`--password-stdin` / `-ps`, `--secret-stdin` / `-ss`, `--client-secret-stdin` / `-css`): standard input to its
   end, one trailing line break removed; empty input is an error; together with the old argument it is refused;
3. the environment variable;
4. a hidden prompt (no echo, prompt on stderr) - only for a **required** secret and only when standard input is a terminal; a
   secret that is set (new password, new client secret, identity-provider secret) is asked twice. Redirected input without a
   source fails and names the stdin flag and the variable.

| Command | Old argument | Stdin flag | Environment variable | Prompt |
|---|---|---|---|---|
| `ResetPassword` | `-p` | `--password-stdin` | `OCTO_CLI_NEW_PASSWORD` | yes, twice |
| `Setup` | `-p` | `--password-stdin` | `OCTO_CLI_NEW_PASSWORD` | yes, twice |
| `CreateUser` | `-p` | `--password-stdin` | `OCTO_CLI_NEW_PASSWORD` | no (password optional: without a source the user has none) |
| `AddClientCredentialsClient`, `AddDeviceCodeClient` | `-s` | `--secret-stdin` | `OCTO_CLI_NEW_CLIENT_SECRET` | yes, twice |
| `AddOAuthIdentityProvider`, `AddAzureEntryIdIdentityProvider` | `-cs` | `--client-secret-stdin` | `OCTO_CLI_IDP_CLIENT_SECRET` | yes, twice |
| `UpdateIdentityProvider` | `-cs` | `--client-secret-stdin` | `OCTO_CLI_IDP_CLIENT_SECRET` | no (without a source the stored secret is kept) |
| `LogInClientCredentials` | `-s` | `--secret-stdin` | `OCTO_CLI_CLIENT_SECRET` (as before) | yes, once |

- Help-text samples and these docs never show a password as an argument: `ResetPassword`, `CreateUser` and
  `Setup` show the prompt or `--password-stdin`; their notes name `-p/--password` as deprecated with the removal date to be
  announced; the interactive samples say they prompt only when `OCTO_CLI_NEW_PASSWORD` is not set. Checks, both find nothing:
  `git grep -nE 'octo-cli.*-c +(ResetPassword|CreateUser|Setup)( |$).*( -p( |$)|--password( |=|$))'` (rendered commands in
  docs) and `git grep -nE 'CodeSampleArgument\(_[A-Za-z]*([Pp]assword|[Ss]ecret)Arg[,)]' -- src` (structured
  help samples, which become commands only in the generated reference).
- `ResetPassword` asks for confirmation **before** it reads the password; with `--password-stdin` standard input is a pipe, so
  `ConfirmationService` cannot ask and `-y` is needed.
- Not changed: `Update/DeleteApiSecret*` `-s` take the stored secret **hash** as an identifier (not the secret; logged masked); `Create*ApiSecret*` generate the secret. `ContextManager`/`contexts.json` tokens are not arguments.
- Generator constraint: `CommandReferenceGenerator` reads argument help only from collection literals (`["…", $"…{Constants.X}"]`)
  and resolves `Constants.*` only inside interpolations, so the help texts are written inline, not built by a helper.
- Tests: `SecretInputTests` (order, trimming, conflicts, prompt, redirected input), `SecretArgumentCommandTests` (every command
  above: stdin, environment, prompt, deprecated argument with warning and without the value in any log line).

## One-time codes: CreateAgentHostCode

`CreateAgentHostCode -w <workstation>` prints the one-time enrolment code of an agent host on purpose: once, as a line of its own on
standard output (the banner and the log lines go to standard output too), so the output can be piped straight into the
enrolment on the machine, which takes the one line that is a code; no log line and no error text names it. The code is valid at most 15 minutes and enrols once; the AI service
stores only its hash. `RevokeAgentHost` prints no credential.

**Never log the code** (AB#11675): because it is on standard output it can end up in a log, a chat or an agent
transcript; keep it out of all of them and pipe it straight into `EnrolAgentHost`. Since System.Ai 4.39.0 the AI service
issues codes to the signed-in user's own octo-cli device login (decision 5e = B on AB#11552), under the same rules as in
Studio (channel on, owner from the token, first come, host cap, 15 minutes, single use) plus the octo-cli limits of the
tenant (at most 1 open octo-cli code and 3 per 24 hours per owner). A refusal answers 403 (409 when two octo-cli codes
of one owner are created at the same moment) with the service's message, which octo-cli prints; the reason codes go
only to the service's audit log: `cli-code-open`, `cli-code-daily-cap`, `cli-codes-off`, `cli-code-busy`, and for a
client-credentials context or a host's own client `not-a-person`, for every other client `not-a-creator`. Studio (AI > Machines) shows each such code and machine with the badge "via octo-cli" and its time and
revokes it with one click; a machine enrolled this way accepts no remote session start until a tenant administrator marks
it in Studio.

## Agent host secret: EnrolAgentHost, SendAgentHostHeartbeat

The host side of the agent host channel keeps one invariant: the one-time code and the host secret exist only on standard
input or a hidden prompt (code), in the operating system's credential store (machine) or in the client file the operator
mounts (container, read only) - never in an argument, the environment of a child process, standard output or error, a log
line, the settings file or an exception text.

- `EnrolAgentHost` refuses `--code <value>` (exit -1) and reads the code with `AgentHostCodeInput` from standard input
  (exactly one line must be a code, so the output of `CreateAgentHostCode` can be piped in) or a hidden prompt. It checks
  the settings folder and the credential store **before** it reads the single-use code.
- macOS: `MacKeychainAgentHostSecretStore` passes the secret to `/usr/bin/security -i` on standard input, deletes an
  existing item first and never adds `-A` or `-T`. `AgentHostProcessRunner` starts every child with an environment of
  PATH and HOME only. Without a supported store (`UnsupportedAgentHostSecretStore`) enrolment is refused; there is no
  plain-text fallback. `-k Pc` is refused (exit -1) on every platform until the Windows store exists (AB#11178).
- The Keychain account is `<tenant>/<workstation>/<hash>`, the hash taken over the context name and the identity
  service URL, so two contexts with the same tenant and workstation never share an item; the item carries its context
  as comment, and enrolment is refused (before the code is read) when an item of another context holds the account.
- **Residual:** the item's access list trusts `/usr/bin/security`, which created it. Any process of the same macOS user
  can therefore read the secret with `security find-generic-password -w` without a prompt. The Keychain protects the
  secret at rest and from other users, not from code that already runs as the host's user; treat the host user account
  as the trust boundary.
- Container: `AgentHostClientFile` reads `{clientId, clientSecret}` on every call, refuses a file readable by group or
  others (Unix) and copies nothing.
- `AgentHostChannel` never follows a redirect, sends only to the origin of the configured AI and identity services, binds
  the discovered token endpoint to the identity service's origin, allows plain http only to a loopback host, and prints a
  service's `detail` only when it is plain text without a run of 20 or more base64url characters.
- No host command reads a secret from an environment variable.
- Tests: `AgentHostEnrolmentTests` (through `Runner` with the console and file layouts of `nlog.config`: every refusal of a
  stub that echoes the issued code, secret and token leaves none of them in standard output, standard error, the log lines
  or the log file), `AgentHostKeychainTests`.
