---
description: Tenant upgrade guard for catalog, file and blueprint imports, CK library status, declared index states, blueprint snapshots, empty-model checks.
applies_to: **/Asset/{CkModelLibraries,Models,Blueprints}/**, CkModelFileInspector.cs
---

# CK models, library status and blueprints

## CK model import and the tenant upgrade guard

`ImportFromCatalog` and `FixAll` (`Commands/Implementations/Asset/CkModelLibraries/`) import through `ResolveDependenciesBatchAsync` +
`ImportFromCatalogBatchAsync`. The asset repository judges the whole import set with the tenant upgrade guard and refuses a set that
would break an installed model with `409 CK_UPGRADE_BLOCKED` (SDK: `CkUpgradeBlockedException`, no partial import).

- **`ImportFromCatalog`**: when `ResolveDependenciesBatch` reports `IsBlocked`, the command prints every blocker (dependent, kind, pin,
  resolve hint via `UpgradeGuardReport`) and stops **before** the import with a `ToolException` that names `--force`. `-f/--force` sends
  `ForceBreakingUpdate = true` (the service logs the blockers and the caller at WARN) and warns first; the help text names the
  consequence (the broken models become `ResolveFailed`). A 409 from a service that did not preview the blockers is reported the same way.
- **`FixAll` never forces** (`ForceBreakingUpdate` is always `false`; there is no force option). Blocked `LibraryStatus` rows (they have
  `NeedsAction = false`) are skipped and printed with reason and resolve hint. If the resolved import set is blocked through a dependency,
  the requested models whose tree contains a blocking update are dropped and reported, the set is resolved again and the rest is imported;
  when no model can be left out, or the service refuses anyway, it fails with `ToolException` ("never forces") and imports nothing.
  A blocker can disappear after another update was imported, so `FixAll` may have to be run twice (update `Registration` first).
- **Joint import of mutually exact-pinned models**: `ImportFromCatalog -m A,B,C` (comma-separated, like `UpdateClientRoles -rids`)
  sends one `ResolveDependenciesBatch` with all roots and one `ImportFromCatalogBatch`; the service judges the list as one post-state, so
  exact pins of replaced versions stop blocking. The service imports ids in request order and concatenates the trees of the roots, so
  `JointImportPlanner.OrderByDependencies` orders the set in the CLI: a model follows every other model of the set whose name appears in
  its dependency tree (stable, resolver order for ties). A blocked import prints a ready-to-run joint command
  (`JointImportPlanner.BuildJointCommand`: requested models + every `suggestedDependentUpdate` of the blockers not yet in the set);
  `--force` keeps its meaning for the whole set. `FixAll` adds blocked rows with a compatible catalog update to the candidate set; the
  existing drop loop leaves out only what is still blocked in the joint set. Tests: `JointImportCommandTests` (octo-mesh-energy group of six).
- Tests: `tests/ManagementTool.Tests/CkUpgradeGuardImportCommandTests.cs`.

## ImportCk rejects empty and missing construction kit files

`ImportCk` (`Commands/Implementations/Asset/Models/ImportConstructionKitModel.cs`) checks the file with
`Services/CkModelFileInspector` before anything is uploaded. A CK model is **empty** when none of the top-level
keys `types`, `records`, `enums`, `attributes`, `associationRoles`, `interfaces` carries an entry (e.g. a file
with only `modelId` and `dependencies`). An empty model raises `ToolException.EmptyCkModel` — a clear message,
non-zero exit code, no request to the server. The check reads `.yaml`/`.yml`/`.json` files and the YAML/JSON
entries of a `.zip` (a zip is rejected only when every model entry in it is empty) with a light top-level scan,
without a YAML dependency; files that cannot be classified are passed through and judged by the server.
A **non-existent input file** also fails with `ToolException.FilePathDoesNotExist` (non-zero exit, no server call) —
it used to log an error and exit 0.
**Accepted files**: a compiled CK model (`.json`, `.yaml` or a `.zip` of one) or a `.zip` of the source `ConstructionKit/` folder.
A zip that holds `ckModel.yaml` is compiled by the asset repository on the path of `ValidateCk`; compile errors fail the
command with the service's `400` problem `CK_MODEL_COMPILE_FAILED` (its detail lists file and element of each error) and
nothing is imported. Source zips need an asset repository with source-zip support in `ImportCk`; an older one reads a file
of the zip as a compiled model and fails. The client-side empty check above also reads the YAML entries of a source zip
(`ckModel.yaml` alone has no content keys, so a source zip passes as soon as one file declares types, attributes, ...).
Tests: `tests/ManagementTool.Tests/CkModelFileInspectorTests.cs`, `ImportConstructionKitModelTests.cs`.

## CK library status: ACTION terms and the upgrade guard

`LibraryStatus` derives the ACTION column per row, first match wins: `Service-Managed`, `Incompatible`
(incompatible with the installed System models), **`Blocked`**, `Update` / `Fix` (needs action), `Install`, `-`.

- **`Blocked`** means the offered catalog version would break an installed dependent (tenant upgrade guard). The server row has `IsBlocked`, `HasUpdate = true`, `NeedsAction = false`; therefore
  **`--needs-action` does not list blocked rows** (it follows the server flag). REASON shows the first blocker
  (`<dependent>: <message>`), `(+N more)` and the resolve hint of the first blocker when the server proved one.
- The summary line appends `, N blocked` only when N > 0; below the table a **`Would break:`** section lists every
  blocker of every shown blocked row (dependent, pin/element message, `resolve:` hint).
- `CheckUpgrade` appends a `Would break:` section (one line per blocker) after the unchanged fields only when
  `IsBlocked`. **The exit code is unchanged** (0): both commands stay read-only reports; an unblocked update and an
  older server without the members (`IsBlocked`/`Blockers` default to `false`/empty) print exactly as before.
  A non-zero exit of `CheckUpgrade` was considered and left out (exit code unchanged); it stays an open point (possible later
  pre-flight switch).
- Rendering lives in `UpgradeBlockerFormatter` (null-safe). The commands print through the logger; there is no
  JSON output mode for these two commands. The SDK DTOs carry the new members, so MCP/GraphQL consumers see them.
- Tests: `LibraryStatusCommandTests`, `CheckUpgradeCommandTests`. The command reference page is generated from the
  `GetDocumentation()` samples.

### Declared index states: INDEXES column and GetIndexStates

A failed index build does not fail a model import, so the two commands make it visible. Both only read; the service counts
only the indexes of installed models in the state `Available`.

- **INDEXES column of `LibraryStatus`** (`LibraryIndexText`): `ok`, `<n> failed, <m> missing`, `unknown` or `-` (not installed or not
  `Available`). The counters are nullable: null is `unknown` (or `?` next to a known one), also against an older asset repository
  that does not send them, and never prints as 0. The summary line counts the models with a finding over the whole answer;
  ACTION, `--needs-action` and the exit code do not change, because the service does not make such a model "needs action".
- **`GetIndexStates [-m <model>] [-t <type>] [-all] [-j]`** (`IndexStateText`) reads the tenant of the context without a state filter
  and selects here: no filter value of the service returns an index whose state is not known. It is in
  `MachineReadableOutput.CommandNames`; the shape of its JSON is its own and has no null state (`unknown`, `noCollection`).
- **Exit codes** (constants of the command): 0 nothing found; `-14` at least one index failed or missing; `-15` none known to be, but at
  least one unknown. The output is printed in all three cases. No answer: `-5` no type was checked (wrong name, or no model
  `Available`; nothing on standard output), `-3` refused, or an older asset repository (`CkIndexStatesUnsupportedException`).
- **Never claim more than the service knows.** Its unknown count is 0 for an index that is failed or missing in one collection and
  unread in another; `allCollectionsRead` and the text line "could not be read" come from the affected collections of each index.
- Tests: `GetIndexStatesCommandTests`, `LibraryStatusCommandTests` (`Execute_ShowsTheIndexCounts_*`).

### Tenant upgrade guard for the file import (CK v2 F2.5)

`ImportCk -f <file>` is guarded by the service like `ImportFromCatalog`: a file that would break an installed model is refused with
`409 CK_UPGRADE_BLOCKED`, nothing is imported. A `System` / `System.*` model never gets that far: `ImportCk`,
`ImportFromCatalog` and its set form refuse service-managed models with `403 CK_SERVICE_MANAGED_MODEL` (any version, forced or not);
they are upgraded by updating the services. `ImportFromCatalog` does not even send them: its dependency resolution answers a System model
with action `none` or `incompatible`, so it is skipped (a set of only System models imports nothing); the 403 reaches the command only when the catalog
content behind another model id is a System model. The help of `ImportCk`, `ImportFromCatalog` and `CheckUpgrade` says so (text in
`Asset/CkModelLibraries/ServiceManagedModelHelp.cs`; `CheckUpgrade` answers for a System model like for any other, as a read-only preview). The command calls the additive SDK overload
`ImportCkModelAsync(tenantId, path, forceBreakingUpdate)`, logs the blockers (`UpgradeGuardReport`, level Error), and fails with a
`ToolException` whose message carries `CK_UPGRADE_BLOCKED` (non-zero exit code, as for `ImportFromCatalog`).

- **Override**: `--forceBreakingUpdate` (short `-fbu`, the same name as `InstallBlueprint` / `UpdateBlueprint`; `-f` is the file here, so
  `--force` was not reused). It logs a WARN and needs the data model management role (403 otherwise). A CLI without the option against an
  older service behaves as before (the older service does not guard); a new CLI against an older service sends a form member that is ignored.
- **CheckUpgrade** help now says that "Breaking Changes" is the migration view of the model itself and "Would break" (`isBlocked` /
  `blockers`) is the tenant upgrade guard; the service judges `System` too (before, `CheckUpgrade -m System-2.8.0` printed
  `Breaking Changes: False` and no blockers for a release that made the tenant unloadable).
- Tests: `ImportConstructionKitModelTests` (refused -> blockers printed + exit error, override sent + WARN, empty/missing file unchanged).

### Tenant upgrade guard for blueprints (CK v2 F2.5)

`InstallBlueprint`, `UpdateBlueprint` and `PreviewBlueprintUpdate` carry the guard of `ImportFromCatalog` to blueprints:
the CK models a blueprint installs or raises are judged against the installed models by the asset repository.

- `PreviewBlueprintUpdate` prints the unchanged JSON (now with `isBlocked`, `ckUpdateSet`, `blockers`) and, when blocked, a warning
  with every blocker (dependent, pin/element, update, resolve hint - the same lines as `ImportFromCatalog`, via
  `UpgradeGuardReport`). `--failOnBlocked` (`-fob`) ends with a `ToolException` for CI gates; without it the exit code is unchanged.
- `UpdateBlueprint --dry-run` lists the blockers as a warning and states that nothing was changed. A real update that the service
  refuses (`CkUpgradeBlockedException`, HTTP 409 `CK_UPGRADE_BLOCKED`) logs the blockers as errors and ends with a `ToolException`
  that names the override. `--force` (`-f`, alias `--forceBreakingUpdate` / `-fbu`) sends `forceBreakingUpdate`; the forced blockers
  of the result are printed as a warning (they become `ResolveFailed`). The caller needs the data model management role (403 otherwise).
- `InstallBlueprint`: `--forceBreakingUpdate` (`-fbu`). **`--force` keeps its meaning (re-apply seed data) and never overrides the
  guard** - that is why the override has a different name here than on `ImportFromCatalog` / `UpdateBlueprint`.
- Against a service without the guard the new DTO members are absent (`IsBlocked` false, `Blockers` empty) and nothing extra is printed.
- Tests: `BlueprintUpgradeGuardCommandTests`. The command reference pages are generated from the command classes.

### Blueprint snapshots: can an update be undone, which values did it overwrite

The asset repository judges whether a blueprint update can be undone and, where the installation has it switched on (off by
default), saves the values it overwrites. Nothing here undoes an update.

- **Verdict** (`BlueprintSnapshotReport`): `PreviewBlueprintUpdate` and `UpdateBlueprint` (also `--dry-run`) log yes, or no with one line
  per cause; `InstallBlueprint` does it per installed blueprint it changed, but only where values are saved. Elsewhere its answer is
  an empty list, which does not tell whether something was overwritten: the output says that there is then no way back, as a warning
  with `--force` or `--allow-without-snapshot`. Causes are printed as the service names them, so a new one
  needs no change here. The verdict changes no exit code.
- **A null verdict is "not known", never yes.** It comes from an older asset repository, or from a preview that was not judged. The JSON
  of the commands keeps the null. It is an information line, and a warning together with `--allow-without-snapshot`.
- **"Saved" needs a proof** (`HoldsOverwrittenValues`). A snapshot id alone is none: in `Migration` mode, and when a snapshot could
  not be completed with `--allow-without-snapshot`, the service returns an id although values are missing. The causes `NoSnapshot`,
  `MigrationMode` and `SnapshotTooLarge` read "holds none or only a part of the overwritten values"; no verdict, or a cause this
  version does not know, reads "not known". With `CkMigration` the values are saved except what the migration changed.
- Also logged: the attributes whose old value cannot be restored (identity only; an install names them only in its warnings) and,
  in the preview, why it could not make sure that the values can be saved.
- **`--allow-without-snapshot` (`-aws`)** at `UpdateBlueprint` and `InstallBlueprint` sends `snapshot: AllowWithout`. `Required` is not
  offered: it is the default where values are saved and a 400 elsewhere. An older asset repository ignores the option; the
  operation runs and the output says that the backup state is not known.
- **Stopped operations** (`BlueprintSnapshotException`: `BLUEPRINT_UPDATE_RUNNING`, `BLUEPRINT_SNAPSHOT_TOO_LARGE`,
  `BLUEPRINT_SNAPSHOT_FAILED`) end with a `ToolException` that repeats the detail of the service. Never add "nothing was changed" to it:
  the CK models can already be raised, and only the detail knows.
- **`ListBlueprintSnapshots [-n <name>] [-j]`** and **`GetBlueprintSnapshot -id <id> [-sk] [-t] [-j]`** (`BlueprintSnapshotText`) are in
  `MachineReadableOutput.CommandNames`. A value is printed in quotes and escaped; a missing one says why in brackets, so a withheld
  or unsaved value never looks empty. The texts of the service in the snapshot output, the verdict lines, the tables, the
  archive lines and the warnings go through `BlueprintSnapshotText.Visible`, which writes control and invisible format characters
  as `\uXXXX`; the JSON is not touched. The blockers of the upgrade guard (CK model names) are printed as they are.
  `isIncomplete` is printed as NOT SHOWN COMPLETELY. Values go to standard output only, never to a log line.
- An older asset repository has no such endpoints: `BlueprintSnapshotsUnsupportedException`, exit `-3`.
- Tests: `BlueprintSnapshotCommandTests`, `BlueprintArchiveActivationCommandTests`.
