# Plan PR 15 — Authorization fields in patient registration and chart entry

**Implemented** for R029 and R030 on `codex/plan-15-authorization-placement`. The combined implementation uses the insurance editor merged in #169 and the patient-chart foundation merged in #167. Its base is `main` at `f8c3de11f1694abf68826b56fc56460111df16fb`. [PR #171](https://github.com/BlackHouseDeveloper/PTDoc/pull/171) · [Original plan brief](https://github.com/BlackHouseDeveloper/PTDoc/blob/codex/plan-01-session-verification/docs/client-review/source/implementation-plan.md#pr-15)

## Current evidence and changes

Add Patient collects the usual demographics, insurance and referring-provider details. Registration omits the authorization number from the create request and omits the requirement, status and number from payer JSON. A registration with insurance can create a policy with zero authorization children.

The chart’s single **Insurance & Authorization** link opens the consolidated policy editor. Staff can access existing authorization and referral entries, including dates and utilization, under their existing permissions. The additional saved insurance section still uses the embedded legacy panels with the patient version captured at load. Its number and history fields are accessible without a requirement selector. A historical number held separately on the patient record is shown read-only when it differs from the payer number, including when payer JSON is empty.

## Dependencies, blockers and owners

#169 and #167 are included in the base, as are #164–#166 and #200–#203. The remaining checks are physical iPhone installation, Mac installer validation, VoiceOver and client sign-off.

## Decisions and options

The October 26 placement decision removed Authorization Required from intake/chart entry. R029 removes the authorization number from initial registration. Plan 35 owns future benefit-enforcement policy.

## Development specification

### User Problem

Staff enter new patients before they have verified benefit and referral information.

### Confirmed Requirement

Initial registration collects neither an authorization decision nor a number. Existing authorization data must remain available to authorized staff.

### Expected Behavior

Registration leaves authorization unknown. Later policy and referral management remains available from the chart, including when older patient records have no recorded requirement.

### Scope

The change covers the shared Add Patient form, the optional create-request number, the saved-insurance panels and their regression coverage.

### Out of Scope

Benefit calculations, exhaustion rules, override permissions, data migration and native deployment.

### Implementation Guidance

The payer compatibility model treats the retired requirement as extension data. System.Text.Json round-trips the original property name and JSON value through the existing extension dictionary. The structured editor continues to save policies and their edited children atomically.

### Data and Migration Considerations

Unrelated chart saves retain the payer authorization number, the separate patient-record number and unknown payer properties. An absent requirement stays absent. Explicit null, strings and Boolean or numeric legacy values retain their types. The change requires no schema or data conversion.

### Security and Privacy Considerations

Existing server authorization, clinic scoping and version checks still govern saves. Browser evidence uses a disposable Development SQLite database and synthetic patients.

### Acceptance Criteria

- [x] **AC1** — The registration modal omits both authorization controls, and the saved chart form omits the requirement selector.
- [x] **AC2** — Synthetic registration persisted a SQL NULL patient number, no authorization keys in payer JSON and zero child authorization records.
- [x] **AC3** — Historical numbers and requirement states survived unrelated chart saves and reloads. A failed save retained the user's edits.

### Rollout and Regression Risks

The previous implementation serialized the retired selector through a nullable string. Explicit JSON null could disappear, and a Boolean stored by an older client could prevent the form from loading. The regression matrix below covers both paths.

## Verification performed

The October 26 results on the prior implementation (72 focused tests, 16 modal tests and a synthetic browser run) are historical. December 8 checks on the combined implementation are recorded below.

| Check | Result |
| --- | --- |
| Release build of `tests/PTDoc.Tests/PTDoc.Tests.csproj`, including API, Web and shared UI | Passed with zero warnings and zero errors. |
| Focused Release regressions for registration, chart, policies, authorization, serialization, concurrency, navigation, intake, consent and outcomes | 1,193 passed, zero failed. One PostgreSQL-only policy/child version test skipped on the local provider. |
| Full CoreCi category with xUnit collection parallelism disabled | 2,942 passed, zero failed or skipped. |
| Project-wide format verification on Core, Application, Infrastructure, Api, Tests and UI | All six passed. |
| Local Chrome registration and SQLite readback | Registration succeeded. SQLite held a NULL patient number, zero authorization children and no requirement, status or number in payer JSON. |
| Historical chart edit and reload | Ten cases exercised missing, explicit null, empty string, Yes, No, Unknown, padded legacy text, true, false and zero. Both historical numbers and a nested vendor extension survived. |
| Structured policy and referral save | Saved and reloaded a policy and its child. An invalid carrier preserved the draft and stored policy. Two tabs produced a stale save that retained its draft while the winning group, child identity, reference and usage survived. A stale legacy save also preserved its draft, the current policy and stored payer JSON. |
| Keyboard and responsive layout | Tab advanced between registration fields. Enter opened the chart link, editor and legacy disclosure and activated save. Registration and the policy editor fit at 390, 768 and 1440 CSS pixels. |
| Incremental Git diff against main | Inspected for duplicate chart entry points, old policy code and changes to server enforcement. Working and staged whitespace checks passed. |
| Full solution build | `PTDoc.sln` built in Debug and Release with .NET 8.0.417. Both builds reported zero warnings and zero errors. Only the Release iOS simulator target used `UseInterpreter=true` and `MtouchUseLlvm=false` to fit the available disk space. |
| Unfiltered solution tests | The Debug run with serialized xUnit collections passed 3,515 tests with zero failures. SQLite skipped three PostgreSQL-only tests covering encounter saves, policy and child versions, and patient updates. All three passed on the same revision in the [PostgreSQL job](https://github.com/BlackHouseDeveloper/PTDoc/actions/runs/48063894172/job/147468752477). |

### Native verification on December 8

All 15 hosted PR checks passed on the revision used for the following native checks. Registration used a disposable local API database and synthetic patient. [Verified revision `e516dcc2`](https://github.com/BlackHouseDeveloper/PTDoc/commit/e516dcc231dc3e93a63b5979caae177e9fcd1548)

| Target | Observed result |
| --- | --- |
| Android Release | The development-signed APK installed and launched on a Pixel 7 emulator (API 34). Staff signed in and registered a patient without authorization fields. SQLite held a NULL patient authorization number, empty payer JSON (`{}`) and zero authorization rows for that patient. |
| Android TalkBack | Speech events identified the Add New Patient dialog and first field, announced all four required-field errors and read the historical patient-record authorization number in Insurance & Authorization. Closing the dialog returned focus to Add new patient. The speech log repeated the dialog title on entry. This check used TalkBack speech output on the emulator. |
| Mac Catalyst Release | A clean universal publish produced an unsigned `.pkg`. The extracted app exited during startup with `MissingEntitlement` when SecureStorage accessed Keychain. A separately development-signed arm64 app installed and displayed sign-in. |
| iPhone 16e simulator | Debug and a clean Release build with the interpreter enabled and LLVM disabled both installed and displayed sign-in. The user independently confirmed simulator verification. The default Release simulator compilation was stopped when available disk space fell below 1 GiB. |

### Review findings

At `e516dcc2`, GitHub exposed two Copilot review summaries, zero conversation comments and zero inline threads. The December review repeated the October native and client acceptance findings and added screen-reader validation. Neither review nor its accessible job log identified additional suppressed or Previously missed findings. [October review](https://github.com/BlackHouseDeveloper/PTDoc/pull/171#pullrequestreview-5651597153) · [December review](https://github.com/BlackHouseDeveloper/PTDoc/pull/171#pullrequestreview-6246827672)

| Source | Classification | Disposition |
| --- | --- | --- |
| Copilot review, client acceptance | Valid | External acceptance is pending. |
| Copilot reviews, native publish/install | Valid | Android emulator, iPhone simulator and development-signed Mac app checks passed. Physical iPhone and Mac installer checks remain pending. |
| December Copilot review, screen-reader validation | Valid | Android TalkBack speech and focus were verified. VoiceOver remains pending. |
| Prior Plan 15 evidence, pending Plan 14 integration | Outdated | The combined branch retains #169’s editor, embedded compatibility fields, patient-version guard, policy versions and child saves. |
| Rebase inspection, explicit null and non-string requirements | Valid | The retired field is preserved by the extension-data round trip. Component and browser coverage assert the exact value and presence. |
| Rebase inspection, historical patient-column number | Valid | The chart exposes a distinct patient-record number read-only, without creating another editor or writing it into payer JSON. |

## Remaining acceptance work

- [ ] **Physical iPhone** — Publish the Release IPA with a current PTDoc iOS provisioning profile, then install and launch on a paired iPhone. The publish stopped at signing, and no paired device was available.
- [ ] **Mac installer** — Install a distribution-signed `.pkg` and verify that the installed app reaches sign-in. The successful arm64 check used a development-signed app bundle.
- [ ] **VoiceOver** — Check the registration dialog, field errors, focus after closing, and historical authorization number with VoiceOver.
- [ ] **Client sign-off** — Obtain the client’s acceptance of registration and historical authorization access.

## Publication and merge boundary

PR #171 targets `main`. Publication is for review. Merge and deployment require a separate decision.
