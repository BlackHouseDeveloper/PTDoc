# PTDoc Web UI QA

This project contains browser-based responsive checks for PTDoc Web. It is intentionally separate from the .NET test project so Playwright browser dependencies do not affect normal CoreCi runs.

## Install

```bash
cd tests/PTDoc.Web.UiQa
npm install
npm run install:browsers
```

## Run Locally

Start PTDoc API/Web first, then run:

```bash
PTDOC_WEB_BASE_URL=http://localhost:5145 \
PTDOC_UI_QA_USERNAME=<dev-or-beta-user> \
PTDOC_UI_QA_PIN=<pin> \
PTDOC_UI_QA_ADMIN_USERNAME=<settings-capable-admin-user> \
PTDOC_UI_QA_ADMIN_PIN=<admin-pin> \
npm run test:responsive
```

`PTDOC_WEB_BASE_URL` defaults to `http://localhost:5145`.
The responsive Settings checks require either an Admin/Owner-authenticated
`PTDOC_UI_QA_STORAGE_STATE`, or `PTDOC_UI_QA_ADMIN_USERNAME` plus
`PTDOC_UI_QA_ADMIN_PIN` (or the shared `PTDOC_UI_QA_PIN` when the PIN is the same).
Generic authenticated credentials are not assumed to have Settings access, and
the Roles heading assertion rejects a storage state for an unauthorized role.

## Isolated Branch Live-Unblock Harness

The `branch-live-unblock` suite is a single-worker localhost verification harness for the
fixture- and failure-dependent checks in `docs/BRANCH_LIVE_VERIFICATION_CHECKLIST.md`.
Independent scenarios continue after a failure. Fault rules are cleared between
tests. The runner starts its own local hosts and uses a disposable database.

- copies `src/PTDoc.Api/PTDoc.db` into a temporary directory;
- allocates isolated loopback ports for API, fault proxy, and Web;
- signs in the PT and two independent Admin editors on demand. The runner keeps
  local sessions in memory across worker restarts and replaces them after 11
  minutes of reuse, before the Web inactivity deadline.
  The separate session-boundary suite uses fresh Web sign-ins for each case;
- uses the existing Development null email/SMS senders and communication diagnostics;
- forwards Web API traffic through a nonce-protected, route-allowlisted fault proxy;
- writes sanitized evidence under `output/playwright/branch-live-verification/`;
- stops only its own processes and removes the disposable database in `finally`.

Run the lightweight infrastructure tests first:

```bash
npm run test:branch-live-harness
```

After the application has been built and its focused tests pass, supply the seeded
local PIN out of band and run:

```bash
PTDOC_UI_QA_PIN=<local-seeded-pin> npm run test:branch-live-unblock -- --headed
```

The runner uses prebuilt Debug binaries by default. If the passing build used
`-c Release`, add `--release` after the npm separator to select the Release
binaries for both API and Web. Both still run locally in Development. The
runner prints the evidence directory and records the configuration in
`RUN_METADATA.json`. Check `playwright.log` for test counts and
`EVIDENCE_INDEX.md` for blocked cases even when Playwright exits successfully.

Optional role overrides use the existing `PTDOC_UI_QA_ADMIN_USERNAME`,
`PTDOC_UI_QA_PT_USERNAME`, and `PTDOC_UI_QA_PTA_USERNAME` variables. The runner
creates its own synthetic patients, unsigned note drafts, appointments, providers,
policies, intakes, and templates in the disposable database. Do not source the
hosted-beta `.env` for this command.

The fault controller binds to loopback, requires a per-run nonce, matches exact
methods and paths, consumes bounded one-shot rules, and cannot target arbitrary
endpoints. It emits no request headers or bodies. Retained process logs redact
tokens, PIN-like query values, email addresses, and phone numbers.

## Hosted Beta E2E Gate

Run the deployed-beta gate only against the hosted beta site:

```bash
PTDOC_WEB_BASE_URL=https://ptdoc.bhdevsites.com \
PTDOC_UI_QA_PIN=<current-out-of-band-beta-pin> \
npm run test:beta-e2e
```

The gate verifies the Web/API health endpoints, seeded Admin/PT/PTA/Patient login UX, patient search and chart refresh behavior, route-backed chart tabs and browser history, patient role boundaries, keyboard-operated theme persistence, and—when explicitly supplied—a reversible Evaluation-draft save/reload/cleanup flow.

Use `PTDOC_UI_QA_ADMIN_USERNAME`, `PTDOC_UI_QA_PT_USERNAME`, `PTDOC_UI_QA_PTA_USERNAME`, and `PTDOC_UI_QA_PATIENT_USERNAME` only when the seeded beta usernames differ from the documented defaults. Role-specific PIN overrides are also supported. Set `PTDOC_UI_QA_EVALUATION_DRAFT_PATH=/patient/<patient-id>/note/<note-id>` only for an approved reversible PT Evaluation draft; without it, the one intentionally mutating persistence check is skipped. `PTDOC_UI_QA_PATIENT_CHART_PATH` can target a different safe seeded chart, and `PTDOC_UI_QA_API_BASE_URL` can override the API health origin.

The suite never creates records or sends communications. Its only server mutation is the approved Evaluation-draft marker, which it verifies and restores before completing. Do not place PINs, storage state, or patient identifiers in tracked files or reports.

## Strict Full-Fixture Run

Use strict mode when the acceptance target is the complete 51-test hosted-Beta run with no optional scenarios omitted. Copy `.env.example` to the ignored `.env`, replace every placeholder with an approved disposable fixture, then load it before running Playwright:

```bash
cd tests/PTDoc.Web.UiQa
cp .env.example .env
# Edit .env without committing credentials, storage state, or fixture identifiers.
set -a
source .env
set +a
npm test -- --headed --workers=1
```

`PTDOC_UI_QA_REQUIRE_FULL_FIXTURES=true` validates the complete credential/path contract while Playwright loads its configuration. Missing environment variables are reported together before any browser test starts. Runtime fixture gaps—such as no pagination boundary, no editable PT draft, or no PTA view boundary—fail as explicit precondition errors in strict mode. Without the flag, focused/local runs retain their optional-fixture skips.

Retries are disabled and the project is fixed at one worker. Run the same command twice after deploying the application change; acceptance is `51 passed`, `0 failed`, `0 skipped`, and no tests left unexecuted on both runs.

## Patient Document Upload QA

Run the focused patient document upload check with:

```bash
PTDOC_WEB_BASE_URL=http://localhost:5145 \
PTDOC_UI_QA_USERNAME=<dev-or-beta-user> \
PTDOC_UI_QA_PIN=<pin> \
npm run test:patient-documents
```

The upload test creates a synthetic non-PHI text file in Playwright's per-test output directory, uploads it through the patient chart Documents tab, verifies the uploaded row, reloads the patient chart, and verifies the row still renders from storage.

By default, the test opens `/patient/f9c2cb68-4ab4-4f57-a1db-73ed8e2da789`. Override this with `PTDOC_UI_QA_PATIENT_CHART_PATH=/patient/<patient-id>` when a different seeded patient should be used.

## Audit Remediation QA

Run the focused audit-remediation checks with:

```bash
PTDOC_WEB_BASE_URL=http://localhost:5145 \
PTDOC_UI_QA_USERNAME=<dev-or-beta-user> \
PTDOC_UI_QA_PIN=<pin> \
npm run test:audit-remediation
```

The suite covers login validation, protected `/dashboard`, dashboard Notes Due routing, keyboard menu activation at desktop/mobile widths, live-click Appointments Week View activation, Patients Add Patient modal activation, patient chart tab routing, PT Start New Note entry, PT/PTA note-action routing, notes pagination, exact Evaluation draft persistence, and two-session conflict handling. Set `PTDOC_UI_QA_PATIENT_CHART_PATH=/patient/<patient-id>` when the seeded patient chart differs from the default. Set `PTDOC_UI_QA_PT_USERNAME` and `PTDOC_UI_QA_PT_PIN` to override the PT-role credentials. Set `PTDOC_UI_QA_PTA_USERNAME` and optional `PTDOC_UI_QA_PTA_PIN` for PTA View/PDF Tools coverage. Set `PTDOC_UI_QA_INTAKE_PATH=/intake/<patient-id>` to include the editable intake validation/body-map keyboard check. Set `PTDOC_UI_QA_WRITABLE_NOTE_WORKSPACE_PATH=/patient/<patient-id>/notes/<note-id>` only for a safe PT-role draft note when verifying note autosave/CPT/HEP persistence. Set `PTDOC_UI_QA_EVALUATION_DRAFT_PATH=/patient/<patient-id>/note/<note-id>` for a reversible Evaluation draft used by exact-value reload and stale-write conflict checks.

## Authentication

The tests support either:

- `PTDOC_UI_QA_USERNAME` and `PTDOC_UI_QA_PIN` for local or beta seeded credentials.
- `PTDOC_UI_QA_ADMIN_USERNAME` and `PTDOC_UI_QA_ADMIN_PIN` for Settings routes that require Admin/Owner access; the shared PIN is accepted when the role-specific PIN is omitted.
- `PTDOC_UI_QA_STORAGE_STATE` pointing to a Playwright storage-state JSON file; responsive Settings coverage requires that session to belong to an Admin/Owner-capable fixture.

Do not commit credentials or generated storage-state files. If a route requires login and neither credentials nor a valid storage-state file establishes a session, the suite fails fast instead of reporting skipped tests.

For local `http://localhost:5145` runs, the harness signs in through the Web `/auth/login` endpoint and normalizes the returned auth cookie for HTTP browser automation. Deployed HTTPS runs keep the cookie behavior provided by the hosted app.

## Optional Note Workspace

Set `PTDOC_UI_QA_NOTE_WORKSPACE_PATH` to include a seeded note workspace route in the responsive matrix. If it is unset, the workspace scenario is skipped without failing the rest of the suite.

## Artifacts

Screenshots, video, traces, and HTML reports are written under Playwright output folders in this project:

- `test-results/`
- `playwright-report/`

These are runtime artifacts and should not be committed.
