[Русский](README.ru.md)

<p align="center">
  <a href="https://dinext.pro"><img src="docs/assets/readme/dinext-logo.png" alt="Dinext" width="128"></a>
</p>
<h1 align="center">Dinext — Microsoft Project integration</h1>

<hr>

<p align="center">Integration of Dinext project schedules with Microsoft Project Desktop. The development branch provides a task exchange API and a native MPP compatibility probe.</p>

<p align="center">
  <img src="docs/assets/readme/overview.png" alt="Dinext project management context. The integration is in development." width="960">
</p>
<p align="center"><sub>Project management in Dinext. The integration is in development.</sub></p>

<p align="center">
  <a href="https://dinext.pro">Website</a> · <a href="https://docs.dinext.ru">Documentation</a>
</p>

## Development

The Frappe app is `dinext_msproject`. The V1 API reads the tasks a caller is allowed to see and accepts task title changes through standard Task saves with version checks. A repeated request returns its original receipt. The portable C# client targets .NET Standard 2.0 for use from a .NET Framework add-in.

Use Python 3.10 or later, .NET 8 SDK and an isolated Frappe/ERPNext v15 bench. In the bench, obtain this repository on `feat/dinext_ms_project`, then install the app on the test site.

```sh
bench get-app --branch feat/dinext_ms_project https://github.com/Dinext-pro/dinext-ms-project.git
bench --site msproject.test install-app dinext_msproject
bench --site msproject.test set-config allow_tests true
bench --site msproject.test run-tests --app dinext_msproject --skip-test-records
```

Run the portable tests from the app repository.

```sh
python -m unittest discover -s dinext_msproject/tests
python -m unittest discover -s tests
dotnet test tests/Dinext.Project.Tests --configuration Release
```

### Exchange API

Use the site's authenticated user session over HTTPS. The Frappe prefix is `/api/method/dinext_msproject.api.v1.`.

| Method | Input | Result |
|---|---|---|
| GET `snapshot` | `project_id` | `schemaVersion`, scoped tasks with IDs/title/versions, and a revision |
| POST `apply_batch` | `project_id` and `batch` with `schemaVersion`, `batchId`, `baseRevision` and `operations` | Each operation uses `opId`, `taskId`, `expectedVersion` and `title`. A receipt confirms a completed transaction. |
| GET `receipt` | `project_id` and `batch_id` | The original receipt for the authenticated user. An explicit `receipt_missing` response means the client can retry the exact request. |
| POST `preview_profile` | A `profile` draft with schema version, template and mappings | A System Manager can check field types, duplicate destinations, access and the default external allowlist. The response contains a hash for a valid draft and diagnostics for invalid mappings. |

After accepting a receipt, fetch a new snapshot for subsequent edits. The current API profile supports projects with up to 5,000 tasks and batches with up to 100 title changes. It returns task data within the user's permissions. Check the error code on HTTP 409 before preparing a new batch.

The two-connection replay test seeds sample data on a disposable site. Run it from the bench's `sites` directory.

```sh
../env/bin/python ../apps/dinext_msproject/tests/bench/check_replay.py --site msproject.test
```

For browser acceptance, use Docker, Python with `build`, and Node. The runner creates a disposable site on loopback and writes JUnit results to `TestResults`. It uses the Chromium bundled with Cypress by default.

```sh
bash tests/bench/run_cypress.sh
```

### MS Project profiles in Desk

Open `/app/ms-project-profiles`. Assign `MS Project Profile Editor` to users who prepare drafts and `MS Project Profile Publisher` to users who approve publication and rollback. System Managers can use both. Users need the relevant native Project and Task permissions to select samples and validate field mappings.

Create a profile from a purpose-specific template and choose the local Task field, the Project column and the direction for each logical key. Select a sample Project to include its visible task count and revision in the preview. Publication activates a numbered version and records the review. Restoring an earlier version preserves the draft and the publication history.

Download a draft as JSON to move its mappings to another site. Set the scope and rebind local fields on the destination site before publishing. The effective profile API and `ExchangeClient.GetEffectiveProfileAsync` resolve an explicit profile, a default for the project type or the general default for the purpose. Results include the profile ID, version, template version and hash. The current editor validates field mappings. Catalog bindings, scheduling comparisons and MPP acceptance are tracked in the central OpenSpec change.

### Native MPP test M01

The `m01-windows-probe` artifact from a feature-branch `Dinext validation` push contains self-contained x64 and x86 Windows packages. Extract the package matching Project's architecture and run `Start-M01.cmd`. Build the same packages with `python tools/package_m01.py TestResults/m01` from a checkout with Python 3.10+ and the .NET 8 SDK.

Run the probe in licensed interactive Windows sessions. Start with Project 2019. Run the applicable acceptance tests on 2019 before testing 2021 and 2024. Produce one source file on each edition. Use separate clean reader profiles without the Dinext add-in or site access. Close Project before running the probe.

```powershell
dotnet run --project client/Dinext.Project.DesktopProbe -- write 2019 fixture-2019.mpp writer-2019.json
dotnet run --project client/Dinext.Project.DesktopProbe -- verify 2019 fixture-2019.mpp writer-2019.json pair-2019-2019.json
```

The commands above check the 2019 → 2019 pair. The full matrix covers all nine writer/reader pairs between 2019, 2021 and 2024 with separate output names. Confirm the edition displayed in Project under File → Account. The probe records the build and executable architecture. The reader edits a private copy, verifies the downstream date and repeats the same assertion after saving and reopening. Record whether Project displayed a recovery or conversion prompt. Keep the source and its writer evidence together.

```sh
python tools/verify_desktop_matrix.py --edition 2019 pair-2019-2019.json
python tools/verify_desktop_matrix.py pair-*.json
```

### Read-only MPP inspection M02

Run `Dinext.Project.DesktopProbe.exe inspect 2019 source.mpp inspection.json` in the interactive Project session. The probe identifies a renamed format, damaged container, unsupported MPP format or password protection before asking Project to open the file. Exit code 3 means the probe rejected the source. The report records the reason.

### Project 2019 development checks

`write-f14` creates the synthetic schedule used to check links, signed minute lags, calendars, constraints, resources and progress. `verify-f14` opens a copy and records dates before calculation, after calculation and after editing and reopening. It reports derived fields that differ before calculation.

```powershell
Dinext.Project.DesktopProbe.exe write-f14 2019 f14.mpp f14-writer.json
Dinext.Project.DesktopProbe.exe verify-f14 2019 f14.mpp f14-writer.json f14-reader.json
Dinext.Project.DesktopProbe.exe extract 2019 f14.mpp f14-preview.json
Dinext.Project.DesktopProbe.exe write-draft 2019 frozen-draft.json draft.mpp draft-report.json
Dinext.Project.DesktopProbe.exe export-schedule 2019 frozen-schedule.json plan.mpp export-report.json
Dinext.Project.DesktopProbe.exe export-contractor 2019 frozen-contractor.json contractor.mpp contractor-report.json
```

`extract` produces the review input for `api.mpp.preview_import`. The server binds confirmation to the source hash, current permissions and the published profile. For flat unscheduled tasks, any dates supplied by the site require `accept_default_dates`. To import a supported hierarchy and day-level schedule into native tasks, pass `schedule_projection: true` to both preview and commit. The revision retains the minute-resolution source schedule and reports the limits of the native Task projection.

Open the project task tree and click **Export MPP** to download the current saved schedule. **MPP export options** lets you select a saved revision or request a contractor copy according to your permissions. Dinext uses the signed-in user's OAuth session and verifies new files with Project 2019 before delivery.

Download the Windows installer from **Actions → Download add-in for Project 2019** in the same task tree. After installing, open the internal MPP in Project, select **Dinext → Link MPP**, and sign in through Dinext. The add-in identifies the project and applies its published managed-plan profile.

### Diagnostic and compatibility export APIs

`api.mpp_export.start_schedule_export` accepts the project, request ID, schedule revision ID, source revision, and optional internal export profile. Save the returned `manifest` as UTF-8 and check it against `manifestSha256`. The native writer builds a fresh plan, reopens it read-only, recalculates, and checks the schedule before it moves the MPP to the requested path. Its report identifies the frozen revision and hashes the manifest and the resulting MPP. If a Desk edit supersedes the revision, the export API rejects it. `api.mpp_export.start_draft_export` freezes task names for the separate unscheduled draft route.

For protected internal delivery, configure a dedicated enabled verifier account in `ms_project_internal_verifier_user` and its RSA PEM public key in `ms_project_internal_verifier_public_key`. Use an RSA key of at least 2048 bits. On the Project 2019 verification station set `DINEXT_MPP_INTERNAL_VERIFIER_PRIVATE_KEY_PATH` to the verifier's private PEM file. Keep the key and working files in the verifier account's private directory.

The issuer calls `api.mpp_export.start_internal_schedule_export` with the same revision parameters. As the verifier, POST the returned `exportId` as `export_id` to `api.mpp_export.load_internal_export_manifest`. Check `manifestSha256`, save the manifest as UTF-8 and run `export-schedule` to obtain a signed report. POST `export_id`, `artifact_base64` and the signed `report` to `api.mpp_export.finish_internal_export`. The issuer uses GET `api.mpp_export.download_internal_export` with `export_id` and `part=mpp` or `part=report`. Dinext checks the current profile, Task export permissions and source access throughout the process.

For a contractor draft, call `api.mpp_export.start_contractor_schedule_export` with the same revision parameters and `confirmed_draft: true`. The issuer needs the explicitly assigned `MS Project Contractor Exporter` role and read access to the project, all tasks and fields used by the schedule, the source file and any linked workers. Use a published `contractor-export` profile with empty mappings and rules. Dinext replaces names and identifiers with release-local labels while preserving the supported schedule.

For protected delivery, set `ms_project_contractor_verifier_user` to a dedicated enabled account without the issuer or System Manager role. Put the RSA PEM public key in `ms_project_contractor_verifier_public_key` in the site configuration. Use an RSA key of at least 2048 bits. On the controlled Project 2019 Click-to-Run station, set `DINEXT_MPP_VERIFIER_PRIVATE_KEY_PATH` to the PEM private key path. Keep the key and staging files in the verifier account's private directory.

The issuer receives `exportId`. As the verifier, POST it as `export_id` to `api.mpp_export.load_contractor_export_manifest`. Check `manifestSha256` and pass the UTF-8 manifest to `export-contractor`. The tool signs the report after reopening the file and checking its schedule and restricted fields. As the verifier, POST `export_id`, `artifact_base64` (the MPP bytes encoded as Base64) and `report` (the signed JSON object) to `api.mpp_export.finish_contractor_export`.

As the issuer, use GET `api.mpp_export.download_contractor_export` with `export_id` and `part=mpp` or `part=report` to download the result. Dinext checks the issuer's current permissions and the active profile when the verifier loads the manifest, when the verifier uploads the result, and when the issuer downloads it.

With both verifier settings omitted, the start endpoint returns the sanitized manifest for a local diagnostic run. An incomplete verifier configuration blocks contractor export.

Build `client/Dinext.Project.AddIn` with the Office/SharePoint Visual Studio tools, .NET Framework 4.8 targeting references and a development signing certificate. The diagnostic add-in reads `DINEXT_PROJECT_TRACE_CONFIG` from the test process. Run [Run-VstoTrace.ps1](tests/windows/Run-VstoTrace.ps1) with a signed local manifest, the native trace driver built from [InteropTraceSmoke.cs](tests/windows/InteropTraceSmoke.cs) and a synthetic plan. The script creates a temporary user registration and removes it after the run.

For U01–U14, compile [ProjectInputRoutes.cs](tests/windows/ProjectInputRoutes.cs) and [ProjectRoleEditor.cs](tests/windows/ProjectRoleEditor.cs) into one driver, with references to the Project interop assembly, `System.Web.Extensions`, and `System.Windows.Forms`. Run [Run-Project2019InputMatrix.ps1](tests/windows/Run-Project2019InputMatrix.ps1) with the Project executable, driver, signed local manifest, and an F14 fixture. Use `-Cases` for a subset. Supply a synthetic second MPP for U08 and the original title of the first automatic leaf as `-RetiredTitle` for U02 and U09. The runner prepares the native row-paste and leveling fixtures and opens a second copy of F14 for U11.

Each result records the tested native command, the cancellation events, and the state before and after. The runner requires confirmed protection for the tested U02 row paste, U04 baseline commands, and U11 document ownership. Strict-profile acceptance also covers the remaining UI paths and permitted manager commands. [Project 2019 evidence](https://github.com/Dinext-pro/dinext-docs/blob/docs/openspec/changes/add-ms-project-integration/evidence/windows-project-2019/u01-u14-2019.md)

Run the SQLite journal and managed transport tests with `dotnet test tests/Dinext.Project.Sync.Tests --configuration Release`.

For a candidate, the probe opens a read-only temporary copy with automatic calculation disabled and records task dates before and after an explicit calculation. The local JSON report leaves the authoring edition undetermined and asks for compatibility review.

Project compatibility, VSTO edit guards and application workflows are tracked in the central [OpenSpec change](https://github.com/Dinext-pro/dinext-docs/tree/docs/openspec/changes/add-ms-project-integration).

### Dinext development rules

Register the sibling `dinext-docs` OpenSpec Store and follow the repository `AGENTS.md`. Work flows from `feat/dinext_ms_project` to `develop` and through a release branch to `main`. Use [the Dinext development policy](https://github.com/Dinext-pro/dinext-docs/blob/docs/process/development-management/github-development-workflow.md) for the repository rulesets. Set `DINEXT_DEVELOPMENT_POLICY_SHA` to an approved Dinext policy commit containing the registry entry. `Dinext validation` runs the app suite and Desktop contract tests. Native Project checks run separately on the agreed Windows builds.

## License

GPL-3.0-only. [License text](license.txt)
