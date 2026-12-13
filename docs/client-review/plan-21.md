# Plan PR 21: Represent ROM by movement, side and active/passive measurement

**The three fixes from the review of `6aa1553f` passed the December 11 Release CoreCi rerun (3,065/3,065). The isolated Debug rerun passed all five cases.**

- Requirements: R053, R054, R055, R057
- Original plan status: Ready for Development
- Branch: `codex/plan-21-rom-dimensions`
- Base: `main`
- Expected GitHub number: #175; actual: [#177](https://github.com/BlackHouseDeveloper/PTDoc/pull/177)
- [Authoritative plan brief](https://github.com/BlackHouseDeveloper/PTDoc/blob/codex/plan-01-session-verification/docs/client-review/source/implementation-plan.md#pr-21)
- Historical implementation base: `6276027251609df64ffbbfa883f66e2d83dd57e4` (2026-10-26); this supersedes the source plan’s earlier repository snapshot.

## Review of published head 1faea3b6

The December 12 review covered 26 threads, 50 inline comments including replies, 33 review submissions and no PR conversation comments. Two threads were open, 16 had outdated line locations and no inline comments were minimized. The nine review summaries contain no separate *Previously missed* section. The ninth session stored two findings. Its measurement POST report duplicates the new inline thread. Its exercise editor report appears only in the session. [Review summary](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#pullrequestreview-6314362842) · [Ninth review session](https://github.com/BlackHouseDeveloper/PTDoc/sessions/3fa4c5a0-58bb-417e-a6d6-b6ea0954368d)

| Finding | Classification and evidence |
| --- | --- |
| [Metric POST accepts an overlong unit](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4899690358) | Valid. POST checked for a value but skipped the shared field limits before updating the note. The fix validates the trimmed measurement before updating either representation. The endpoint regression checks rejection at 51 characters, preservation of the existing JSON and row, and a successful workspace save at the 50-character limit. |
| Exercise editor ID lost after whitespace normalization | Valid, session only. The client compared the submitted text with the server’s normalized response. The fix normalizes the submitted copies for ID matching after the response arrives. The save-response regression covers multiline notes, repeated spaces in dosage and assistance, tab-separated cueing, reordered rows and two rows that become identical. |
| [Historical null-marker signature](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4889271441) | Ambiguous remedy. The original six-field digest cannot distinguish never-populated typed metadata from later erasure. Fixed-digest regressions cover both partial and complete absence. Positive verification requires independent authenticated evidence. Clinical/compliance acceptance of the unverified result is pending. |

The 25 previously addressed code findings remain outdated. The only published change since the preceding code review was Mac Catalyst evidence. The tables below record each earlier finding, including the session-only SOAP/discharge dimension labels and duplicates. Mac Catalyst online save/reopen, sync completion and signed read-only behavior passed. Disconnected replay remains pending. All 15 GitHub checks passed for `1faea3b6`. On December 13, the developer confirmed that the Release build, focused tests, CoreCi and formatting passed for both fixes.

## Mac Catalyst verification

On December 12, 2026, the developer confirmed these results in the signed Mac Catalyst app for PR #177 at `6edbccec`.

| Check | Observed result |
| --- | --- |
| Save and reopen | All six ROM rows retained their expected previous and current values. The four knee flexion rows remained distinct by side and active/passive mode. Both cervical flexion rows remained unsided. |
| Online sync | Selecting **Sync Now** displayed “Sync completed.” |
| Signed note | The signed note remained read-only. |

**Pending:** Offline replay of a ROM edit made while disconnected still needs a separate reconnect test.

## Review of published head b34c5c00

On December 12, local HEAD, the tracking branch and PR #177 matched `b34c5c00aa2b82f613c73ce70b263b29cc895319`. All 15 GitHub checks passed for that revision. The developer subsequently confirmed that the Release build, focused tests, CoreCi and formatting passed locally for both fixes below.

The paginated review data contained 25 threads, 47 inline comments including replies, 29 reviews and zero conversation comments. Three threads were open, 14 had outdated locations and no inline comments were minimized. The seven review summaries repeat the inline findings. None contained a separate *Previously missed* section. The seventh session’s stored MMT comment duplicates its inline thread. The earlier sessions’ withdrawn/reposted read-projection report, WNL read/write/storage reports, mixed-storage mutation report and AI input report also overlap published findings. The earlier session-only SOAP/discharge dimension finding is included in the count. The three excluded generated designers were file exclusions. [Review summary](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#pullrequestreview-6313523412) · [Seventh review session](https://github.com/BlackHouseDeveloper/PTDoc/sessions/9580d57b-3856-4249-a265-978f0a9f09dd)

| Finding | Classification | Evidence and disposition |
| --- | --- | --- |
| [WNL omitted from SOAP review](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4899046978) | Valid | The editor records WNL independently of the numeric value. SOAP formatted only value and norm. The discharge card also skipped rows with empty values. Both displays now use the recorded result, including WNL alongside a value when both exist. Component cases cover WNL alone, WNL with a number, and a reference with no patient result. |
| [Legacy non-ROM Other region](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4899046998) | Valid | The dropdown’s empty option means “Use primary body part.” It has no Other option. Loading a literal Other bypassed both the existing draft-save fallback and the assessment-input fallback. The mapper now loads non-ROM Other into the empty option. Tests cover MMT with an inherited or recorded region, ROM with an explicitly unknown region, and the actual inputs passed to the assessment component. |
| [Historical null-marker signature](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4889271441) | Ambiguous | The six-field digest and signed JSON cannot distinguish an untouched legacy row from one whose later metadata was erased. The fixed-digest null-marker cases cover both partial and complete absence. Verification reports that the historical digest matches but the metadata cannot be verified. A positive result requires authenticated original typed fields or trustworthy writer/backfill evidence. Leave open. |

The other 23 distinct findings are outdated. Twenty are mapped to current code and tests in the preceding pass’s evidence table below. Of the remaining three, `VerifyHash_AbsentMarkerCannotAuthenticateErasedDirectEdit` covers partial and complete erasure, `AssessmentInputs_UseCurrentMeasurementsForSelectedRegion` covers stale and cross-region ROM inputs, and `ReviewAndDischarge_ShowTheDimensionsOfEachRomReading` covers the session-only four-cell display issue. These fixes shipped in `b34c5c00`. The new WNL finding concerns displaying the patient result after successful persistence. The new MMT finding concerns a legacy region sentinel in a separate metric type.

Only the two newly fixed inline threads are eligible for reply and resolution after verification and authorized publication.

### Verification for the WNL and primary-region fixes

The Release test project builds the shared UI. Run the focused tests, serial CoreCi and the UI and test-project formatting checks from the checkout root.

```bash
(
  set -e
  export Jwt__SigningKey="$(openssl rand -hex 32)"
  export IntakeInvite__SigningKey="$(openssl rand -hex 32)"
  tests=tests/PTDoc.Tests/PTDoc.Tests.csproj
  dotnet restore "$tests"
  dotnet build "$tests" -c Release --no-restore
  dotnet test "$tests" -c Release --no-build --verbosity normal \
    --filter 'FullyQualifiedName~SoapReviewPageTests|FullyQualifiedName~DischargeDocumentationComponentsTests|FullyQualifiedName~NoteWorkspacePayloadMapperTests|FullyQualifiedName~AssessmentInputs_UseCurrentMeasurementsForSelectedRegion|FullyQualifiedName~ObjectiveTab_RomPinsRegionWhileLegacyMmtRetainsPrimaryFallback|FullyQualifiedName~DailyRoundTrip_PreservesWnlOnlyObservationWithoutInferringDimensions' \
    -- xUnit.ParallelizeTestCollections=false
  dotnet test "$tests" -c Release --no-build --filter 'Category=CoreCi' --verbosity normal -- xUnit.ParallelizeTestCollections=false
  dotnet format src/PTDoc.UI/PTDoc.UI.csproj --verify-no-changes --verbosity diagnostic
  dotnet format "$tests" --verify-no-changes --verbosity diagnostic
)
```

## Review of published head b0233531

Local HEAD, the tracking branch and PR #177 matched `b0233531da9995c5e9d6c942dc71c3c85db575e3` on December 11. All 15 GitHub checks passed for that commit. On December 12 the developer confirmed that the Release build, focused tests, CoreCi, Compliance and formatting passed for all three subsequent fixes below.

GitHub returned 23 threads, 43 inline comments including replies, 26 reviews and zero conversation comments. Twenty threads were resolved, three open and twelve had outdated line locations. Pagination was exhausted and no comments were minimized. The six review summaries repeat inline issues. The latest session contains two stored findings. The AI finding repeats an inline comment. The SOAP/discharge finding appears only in the session. The earlier sessions include the withdrawn/reposted note-read finding, separate Daily read/write and typed-storage WNL reports, and the mixed-storage PUT/DELETE report. These are duplicates of their respective published findings. No separate *Previously missed* section appeared in the review bodies. The three excluded generated designers were file exclusions. [Latest review](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#pullrequestreview-6307823301) · [Stored findings](https://github.com/BlackHouseDeveloper/PTDoc/sessions/b49be129-b3bc-4b38-87aa-509fec8e85ee)

| Finding | Classification at published head | Current evidence and disposition |
| --- | --- | --- |
| [Absent schema marker and erased metadata](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4894889376) | Valid | The old digest still matched after clearing name and previous value. The verifier accepted an empty or partial subset of recorded metadata. It now compares the counts and contents of signed and stored observations sharing the original six fields. A matching old digest with unsupported metadata yields an explicit unverified result through both signature lookup paths. This also applies to relational-only historical measurements with no signed JSON counterpart. The message confirms the original digest. Fixed-digest regressions cover partial and complete erasure, duplicate evidence, and a changed original value. |
| [Assessment AI region and dimensions](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4894889431) | Valid | The page assigned the selected region to all live rows and also appended the last saved snapshot. The AI service trusts that region for filtering. The page now filters the fully hydrated editor rows by their own region and includes recorded ROM dimensions. A rendered assessment case uses two knee cells with equal readings, a cervical cell, and a stale saved value. |
| [SOAP review and discharge summaries](https://github.com/BlackHouseDeveloper/PTDoc/sessions/b49be129-b3bc-4b38-87aa-509fec8e85ee) | Valid, session only | Both consumers rendered multiple cells with the same movement name. Both now show the recorded region, movement, side, mode and unit. A component regression pairs each label with its current value on both surfaces and its prior value on the discharge card. It also covers an unsided cervical observation with no recorded mode. |
| [Historical null-marker signature](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4889271441) | Ambiguous remedy for a confirmed false rejection | A metadata-only generic save and a workspace backfill can produce identical signed JSON and six-field digests. Subsequent partial or complete erasure is indistinguishable from never-populated columns. The verification endpoint now reports that historical metadata cannot be verified. A positive attestation still requires independent authenticated evidence identifying the writer or the original typed fields. Leave this thread open. |

The other twenty unique findings are outdated at this head. The tables for the preceding passes below give each original thread link and its evidence. The following checks establish their disposition in the current code.

| Findings | Evidence in this revision |
| --- | --- |
| PostgreSQL drops in Up, SQL Server drops in Up, duplicate SQL Server template index (3) | Each provider’s dimension migration adds seven columns in Up and drops them in Down. SQL Server creates no index in that migration. `ObjectiveMetricMigrationTests` inspects the operations. |
| Metadata-only save, incomplete note/chart reads (2) | `ObjectiveMetricEndpoints` updates JSON with typed edits. The note, chart, CRUD and write projections use `ObjectiveMetricResponse.FromMetric`. `DirectMetricWritesAndMetadataOnlySavesAgreeAcrossAllNoteReads` crosses those endpoints. |
| Daily blank cells, WNL-only observations (2) | Both Daily mappings retain dimensioned blanks and recognize WNL independently of a numeric value. `ObjectiveMetricPersistence.ReplaceAsync` uses the same recorded-data rule. Daily round-trip tests inspect both JSON and typed data. |
| Duplicate ROM key without ID, prior value missing on save, broad history query, unnamed non-ROM history (4) | The dimension validator falls back to movement name. `FillComparisonsAsync` projects just the required fields for the same clinic, patient, regions and earlier dates. It enriches only missing values and permits unnamed non-ROM fallback only for unambiguous matches. Dimension, signed-load, six-cell and non-ROM regression cases cover these rules. |
| Workspace list omission, raw Daily list conversion (2) | Workspace binding tracks list presence. Daily validates the raw JSON before mapping. Omitted-list, explicit-clear and malformed-mode tests exercise both write paths. |
| PUT side casing, legacy row matching, mixed-storage mutations (3) | PUT applies the shared validator. Direct edits reconcile the pre-edit snapshot for unversioned notes and reject ambiguity. `RomMetricEndpointTests` covers side casing, unique/ambiguous legacy rows, POST/PUT/DELETE with a later workspace save, and versioned empty lists. |
| Queued callbacks, editor IDs after save (2) | Objective handlers resolve the currently rendered row by ID. Save acknowledgement restores IDs of emitted measurements, tests and exercises. `ObjectiveTab_QueuedCallbacksEditCurrentRowsAndIgnoreRemovedRows` and `SaveDraftAsync_RestoresAllKeyedObjectiveRowsAfterFilteringAndNormalization` exercise both boundaries. |
| Seven fields omitted from new signatures (1) | The current hash writes all seven fields, and signing and verification load the metrics. `VerifySignature_DetectsChangeToEachTypedClinicalField` changes each field independently. The historical six-field issues above concern older signatures. |
| Mixed-storage PDF reads (1) | The export reader and hierarchy builder both use `HasAuthoritativeRom`. `RomExport_SelectsStoredRomOnlyForLegacyObjectivesWithoutJsonRom` covers stored ROM and authoritative versioned selections. |

The absent-marker and assessment AI threads are eligible for reply and resolution once the fixes are published. The SOAP/discharge finding has no inline thread. The historical null-marker thread stays open.

### Verification for this review pass

Run in the existing branch checkout. The first two exports supply ephemeral test-host secrets, as in Core CI.

```bash
(
  set -e
  cd /Users/calvinccarter/Projects/PTDoc
  export Jwt__SigningKey="$(openssl rand -hex 32)"
  export IntakeInvite__SigningKey="$(openssl rand -hex 32)"
  tests=tests/PTDoc.Tests/PTDoc.Tests.csproj
  dotnet restore "$tests"
  dotnet build "$tests" --no-restore -c Release
  dotnet test "$tests" --no-build -c Release --verbosity normal \
    --filter 'FullyQualifiedName~HashServiceTests|FullyQualifiedName~SignatureServiceTests|FullyQualifiedName~AssessmentInputs_UseCurrentMeasurementsForSelectedRegion|FullyQualifiedName~SoapReviewPageTests|FullyQualifiedName~DischargeDocumentationComponentsTests' \
    -- xUnit.ParallelizeTestCollections=false
  for category in CoreCi Compliance; do
    dotnet test "$tests" --no-build -c Release --verbosity normal --filter "Category=$category" -- xUnit.ParallelizeTestCollections=false
  done
  for owner in Core Application Infrastructure Api UI; do
    dotnet format "src/PTDoc.$owner/PTDoc.$owner.csproj" --verify-no-changes --verbosity diagnostic
  done
  dotnet format "$tests" --verify-no-changes --verbosity diagnostic
)
```

## Review of published head ca5fffca

The developer confirmed that the Release build, focused tests, CoreCi and owning-project formatting passed for the mixed-storage mutation fix.

GitHub returned 21 threads, 40 inline comments including replies, 24 review submissions and zero conversation comments. Eleven diff locations were outdated. Two threads were open. All pages were retrieved and no comments were minimized. The five review summaries repeat the inline findings. The latest session's stored PUT/DELETE finding is part of the published mixed-storage mutation thread. The earlier sessions' repeated note-read projection and WNL findings are recorded below. No additional accessible suppressed or *Previously missed* finding appeared. [Review session](https://github.com/BlackHouseDeveloper/PTDoc/sessions/9744aedc-6218-4318-ab8d-1f946bfcee9d)

| Finding | Classification | Evidence and disposition |
| --- | --- | --- |
| [Direct mutations of mixed-storage drafts](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4893962956) | Valid, fixed locally | POST appended only the new JSON row. PUT and DELETE required a JSON match even for a relational-only observation. Because workspace save replaces typed rows from the submitted list, the omitted observations could then be deleted. Direct mutations now reconcile unversioned rows using the persisted pre-edit values, preserve JSON-only fields, and reject ambiguous matches before saving. Endpoint regressions cover POST, PUT and DELETE followed by workspace save, two typed candidates for one JSON observation, and a versioned empty selection with a stale typed row. |
| [Old signature with a null schema marker](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4889271441) | Valid false rejection, remedy ambiguous | The old digest authenticates JSON and six typed fields. It cannot establish whether metadata missing from the other seven fields was erased or was never populated. The fixed-digest cases in `VerifyHash_NullMarkerCannotAuthenticateErasedHistoricalMetadata` cover partial and complete erasure. This thread needs authenticated historical evidence or a product decision on displaying an unverifiable historical projection. |

The remaining 19 findings are outdated. The previous review tables below link each thread and its regression. In particular, `ca5fffca` fixed the read-only PDF selection in the API and integration export paths. The current mutation finding concerns the snapshot those paths receive after a write. The earlier direct-edit fix covers legacy rows that already have one identifiable JSON counterpart.

## Review of published head 1fec73bb

The developer confirmed that the Release build, focused tests, CoreCi, Compliance and owning-project formatting passed for the mixed-storage PDF fix and historical signature regression cases.

GitHub returned 20 threads, 38 inline comments including replies, 22 review submissions and zero conversation comments. Ten diff locations were outdated, 18 threads were resolved and two were open. All pages were exhausted. No comments were minimized. The four review summaries and the available stored session findings repeat the inline issues, including the separate Daily read, Daily write and typed-storage reports for WNL. There were no additional accessible suppressed or *Previously missed* items. The three excluded generated designers were file exclusions. [Latest review](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#pullrequestreview-6300671627) · [Latest review session](https://github.com/BlackHouseDeveloper/PTDoc/sessions/6eab7772-6851-4197-951b-ed4641ad83ea)

| Finding | Classification | Evidence and disposition |
| --- | --- | --- |
| [Mixed-storage PDF](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4889271511) | Valid, fixed locally | Both the API and integration export call `ReadLegacyRomForExportAsync`. It and the hierarchy builder selected the entire JSON list when even one MMT observation existed. Both now use the same ROM-specific selection rule. A SQLite-backed export regression covers unversioned MMT with stored ROM, JSON ROM with conflicting stored ROM, and versioned MMT-only or empty selections. |
| [Old signature with a null schema marker](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4889271441) | Valid false rejection, remedy ambiguous | A metadata-only generic save can normalize the marker to null while retaining old typed rows. A workspace save can write the same JSON and populate the typed metadata. The old digest covers that JSON and six typed fields. Erasing the seven added fields from a populated row leaves precisely the evidence available for a never-populated row. The verifier has no authenticated writer or per-row backfill record. A fixed digest regression demonstrates this for one erased row and for both. Historical verification remains fail-closed. Resolving this requires authenticated historical evidence or a product decision on representing an unverifiable historical projection. |

The 18 earlier findings are outdated on this head. The three most recent repairs are in `1fec73bb`: new signatures cover the seven typed fields, both Daily mappings and the typed writer retain WNL-only rows, and save acknowledgements restore keyed Objective editor rows. Their regressions and the individual dispositions of the previous 15 findings appear below. The null-marker compatibility issue above is distinct from coverage of newly signed measurements.

## Review of published head 6aa1553f

On December 11, GitHub returned 18 inline threads with 33 comments, 18 review submissions and no conversation comments. Three threads were open, eight had outdated diff locations and none of the comments were minimized. The three review summaries repeated the inline findings. The signed-in review sessions also recorded overlapping findings. The first recorded the note-read projection issue twice. The latest recorded separate WNL issues for the Daily read mapper, Daily write mapper and typed writer, all covered by one published thread. No additional suppressed or “Previously missed” issue appeared. The three generated migration designers listed as excluded had no findings. [First session](https://github.com/BlackHouseDeveloper/PTDoc/sessions/a5b3b04f-8c8f-4b42-a740-680fbd377a9a) · [Second session](https://github.com/BlackHouseDeveloper/PTDoc/sessions/5edb48fc-d358-44b3-8eab-e21a2a0c9ff4) · [Latest session](https://github.com/BlackHouseDeveloper/PTDoc/sessions/15b46387-6ca1-4958-82b3-de2364759ed1) · [Latest review](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#pullrequestreview-6280733410)

| Finding | Classification on this head | Evidence and local regression |
| --- | --- | --- |
| [Typed measurement signature](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4873045791) | Valid | Signing and verification load typed metrics. The old hash covered six fields and omitted seven fields exposed by note and chart reads. New signatures cover all seven. Historical verification uses the original digest and signed JSON. A direct edit to a pre-migration note could populate just one typed row. Each populated row in that format requires its own matching signed observation. Fixed digest fixtures cover untouched, partially populated and versioned notes. Seven signature-service cases change each new field independently. |
| [WNL-only observations](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4873045864) | Valid | Daily medical-necessity checks recognize a within-normal-limits observation as measured data. Both Daily mappers and the typed writer could discard it when value, mode and movement ID were absent. The regression saves a WNL observation alongside an empty placeholder, reads it through Daily, posts it again and checks the prior value, reference and provenance in typed storage and JSON. Both side and mode stay unknown. |
| [Editor IDs after a save acknowledgement](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4873045950) | Valid | A quiet save applies the returned payload. Only ROM IDs were restored, although the Objective tab also keys MMT, special tests and exercises. Mapping now captures IDs for emitted rows before HTTP and restores them after filtering, reordering, prior-value enrichment or catalog normalization. Coverage includes duplicate rows, wire JSON without IDs and browser focus followed by another saved edit. |

The 15 previously resolved findings are outdated on this head. The two dated review tables below identify every original thread and its regression. The six fixes from `6aa1553f` cover omitted workspace lists, Daily validation before conversion, direct PUT side validation, legacy PUT/DELETE, unambiguous non-ROM history and callbacks after a parameter render. The nine earlier dispositions cover the two provider upgrades, SQL Server index ownership, metadata-only saves, dimensioned blanks on Daily round trips, read projections, duplicate named cells, persistence of prior values and history-query projection. The additional WNL and save-acknowledgement cases above exercise distinct paths.

## December 10 review of published head 60007dc8

The GitHub review on this head contains six new findings and repeats the nine previously resolved findings. The API returned 15 threads, 24 inline comments including replies, 11 review submissions and no conversation comments. Nine submissions accompanied replies and had empty review bodies. Both overview bodies and their expanded sections were inspected. No accessible review body contained additional suppressed or “Previously missed” findings, and no inline comments were marked minimized. The latest overview identifies three generated migration designers excluded from automated review. [Latest review](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#pullrequestreview-6279489847)

| Thread | Classification at 60007dc8 | Verified fix and regression |
| --- | --- | --- |
| [Workspace omitted list](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4872058315) | Valid | Typed HTTP binding defaulted an omitted list to empty before save validation. The save contract now distinguishes omission from an explicit array. An HTTP test checks that omission preserves JSON and typed rows, and that an explicit empty list clears them. |
| [Daily JSON conversion](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4872058418) | Valid | The JSON overload converted input before validation. It now checks workspace measurements before normalization and checks the public Daily list before mapping. Tests cover omitted lists and unreadable modes on first save and on update. |
| [Direct PUT side casing](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4872058473) | Valid | The comparison key is case-insensitive, while paired measurements require canonical side labels. PUT now uses the shared validator. The HTTP regression checks both stored representations retain `Left` after a rejected `left` update. |
| [Direct writes to legacy rows](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4872058512) | Valid | The pre-migration workspace writer omitted name, prior and reference fields from typed rows. For an unversioned note with all seven new columns null, CRUD matches on the recorded legacy fields, requires exactly one JSON candidate and restores recorded metadata on edit. Tests exercise unique and ambiguous PUT and DELETE. |
| [Non-ROM history](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4872058578) | Valid | An old unnamed typed MMT row could not match a named current row. When an exact match is absent, the fallback requires one current cell and one unnamed latest historical cell with the retained dimensions. The regression covers ambiguity in either direction. ROM still requires its complete key. |
| [Queued Objective callbacks](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4872058653) | Valid | Parent renders clone the model while older callbacks can still reference detached rows. MMT, special-test and exercise handlers now resolve current rows by editor ID. A bUnit test holds the earlier render, edits all three row types and sends a late edit after deletion. |

The nine earlier findings are outdated on this head. The table below gives each original thread, its classification on the older published head and its repair. The two review summaries duplicate the linked threads.

## December 9 review against current main

PR #177 targets `main`. The verification candidate layers only the four published Plan 21 changes and the review fixes on `d83e3141788ec3d764a8d05b01250e827ff544c4` (#174). Both the local October history and the published head `d4f9a6885c46f12de38362049f8ca89d91964568` were preserved before replay. Fifteen checks succeeded on the latter SHA. The current candidate’s local results are recorded in the verification handoff below.

The three provider chains now place `20261210010000_AddObjectiveMetricDimensions` after `20261209010000_AddNoteHandoffs`. Each snapshot and migration target model retains the current main model plus seven nullable properties on ObjectiveMetric. Earlier migration files, including encounter, organization, insurance and handoff migrations, retain their existing IDs and contents. For a disposable database that ran the October branch migrations, start with a fresh main-based fixture. The rehearsal below starts from main's schema.

| GitHub review finding | Classification on published head | Disposition in candidate |
| --- | --- | --- |
| [PostgreSQL drops in Up](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018123) | Outdated | The published repair moved all seven drops into Down. The rebased migration retains that split. |
| [SQL Server drops in Up](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018199) | Outdated | Same provider-specific check on the SQL Server migration. |
| [Duplicate SQL Server template index](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018268) | Outdated | Up contains only nullable additions to ObjectiveMetrics. The enterprise migration still owns the index. |
| [Metadata save reverses metric edits](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018339) | Valid | Direct add/update/delete now edit the corresponding versioned JSON in the same save. Ambiguous rows fail closed. A metadata-only generic update preserves relational row IDs. |
| [Daily loses blank cells](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018398) | Valid | Both Daily mappings retain partially filled cells, WNL, prior values and reference metadata. A blank reference-only row supplies no measured value for medical necessity. |
| [Incomplete API read projections](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018462) | Valid | Note, chart, direct metric and write responses share one mapping. The HTTP regression edits, deletes and rereads metrics across these routes. |
| [Duplicate mode and name without an ID](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018544) | Valid | Duplicate detection uses the dimension key with movement-name fallback for mode-bearing rows. Unclassified legacy duplicates remain readable. |
| [Previous value appears only on load](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018605) | Valid | Draft writes fill only missing comparisons with an unambiguous matching prior measurement before writing JSON and typed rows. Signed reads use recorded ROM evidence. |
| [History query loads whole notes](https://github.com/BlackHouseDeveloper/PTDoc/pull/177#discussion_r4379018674) | Valid | The lookup restricts patient, clinic, earlier service dates and required regions. It selects the cell dimensions, value and date. |
| Review overview | Duplicate | Its nine links point to the nine threads above. The API returned one review, zero conversation comments and no additional “Previously missed” section. |

The editor carries row identity through cloned renders and successful save acknowledgements. Clinical DTOs exclude this identity. Changing the selected region preserves previously unknown regions. Shared runtime catalog data supplies the reference and provenance. The MMT/joint-mobility separation belongs to #178.

The updated tests exercise versioned blank cells, the complete comparison key, direct CRUD/metadata-only writes, stored comparisons, serialization boundaries and all provider migration cycles. Generic writes and offline sync check incoming measurement lists before legacy normalization. A regression checks that an unreadable first offline write preserves the draft and its typed rows. The browser case edits six cells, checks their JSON and typed representations, reloads, and reads an already-signed synthetic evaluation. Main includes the navigation/focus fix from #157. The ROM browser cases passed their tab-navigation and labeled-input assertions at 390, 768 and 1440 pixels. The October focus-trap observation is historical.

## October implementation and historical evidence

Implemented R053/R054/R055/R057. Paired-region selections produce four empty Left/Right × Active/Passive cells. Spine produces two unsided modes. Each observation pins its own region; switching the catalog retains all entered rows. The existing combined limb catalog is filtered by its explicit movement prefixes. Reference values and provenance come from the existing runtime catalog, and appear before current measurements. No missing normal values or legacy modes are inferred.

Workspace JSON and typed metrics retain the same identity and values; legacy Daily reads and sync pulls now carry dimensions. Workspace, generic note, legacy Daily and offline writes share validation. Older writers cannot erase a versioned measurement payload. Removed/reordered rows no longer inherit another row's values through positional fallback. Prior comparisons require the complete region/type/movement/side/mode/unit key; ambiguous same-date history is not guessed. Existing signature, clinic, ownership and stale-write checks remain enforced.

Seven nullable columns are added for each provider; existing Side and Unit now flow through all projections. SQLite was upgraded, downgraded and upgraded with populated legacy data: identity, note relationship, value, side, units and timestamp survived, and newly re-added dimensions remained null. SQLite rollback explicitly rebuilds the table because the preceding handwritten migration has no target model. SQL Server/Postgres generated DDL and model-drift checks passed; live engine execution remains a rollout check. Their snapshot helper materialization is required EF scaffolding; indexes already created by the enterprise migration are not recreated.

The PDF ROM table identifies region/movement, side, mode, reference, previous, current, unit and source; historical missing mode is explicitly labelled. Tests cover dimensions, selection, exact-cell persistence, missing units, unknown legacy data, deletion/reorder, older-client protection, stale writes, offline projection and existing PDF regressions.

Rapid browser edits also verified an editor callback issue: stale cloned row references could drop queued changes. The editor now resolves updates/removals by an editor-only row identity retained through render clones; identical-looking legacy observations remain distinct. This identity is deliberately absent from clinical JSON and typed storage. CI provider validation identified that SQL Server/PostgreSQL dimension removals had been included in Up instead of an implemented Down. The migration now keeps all seven nullable dimensions after upgrade and removes them only on downgrade, without recreating an unrelated existing NoteTemplates index. Provider-operation regressions cover both assemblies; SQLite behavior is unchanged.

## Dependencies, blockers and owners

No unresolved implementation prerequisite for the bounded changes; remaining acceptance work is listed below.

## Decisions and options

Use existing runtime-canonical catalog values and provenance. Missing region-specific references remain absent until the clinical owner approves additional content. No optional catalog additions are implemented.

## Development specification

### User Problem

ROM entry does not provide the side and active/passive comparisons needed for clinical documentation.

### Confirmed Requirement

Show relevant movements for selected body regions while allowing additional regions; show normal before current; support applicable left/right comparisons and active/passive current, normal and prior measurements. Spine does not acquire artificial left/right sides.

### Expected Behavior

Each ROM observation has unambiguous region/movement/side/mode context and preserves current/prior values without conflation.

### Scope

Extend the existing metric representation and editor; reuse current region filtering where it already satisfies the request.

### Out of Scope

Inventing normal ranges, inferring active/passive values from legacy data, or interpreting spine side exception as removal of active/passive.

### Implementation Guidance

**Technical Recommendation:** use explicit stable dimensions and units; preserve unknown mode for old records. Coordinate typed metrics and workspace JSON mapping, export and sync. Reference values require approved catalog provenance.

### Data and Migration Considerations

Potential additive metric mode/side mapping across provider migrations and JSON snapshots. Never duplicate a legacy value into both active and passive as measured facts.

### Security and Privacy Considerations

**Technical Recommendation:** maintain clinic/note scope and draft/signature immutability; no patient identifiers in diagnostics.

### Acceptance Criteria

- [ ] **AC1:** Given a paired region, when entering left/right active/passive measurements, then each value survives save/reload in its exact cell.
- [ ] **AC2:** Given spine, when entering ROM, then no artificial bilateral requirement is imposed and applicable active/passive data remains representable.
- [ ] **AC3:** Given a selected region plus another added region, when switching between them, then movements and saved values remain correct.
- [ ] **AC4:** Given a legacy metric without mode, when displayed, then it is not falsely labeled as both active and passive.
- [ ] **AC5:** Given a ROM row, when viewed, then approved normal/reference information precedes current measurement.

### Rollout and Regression Risks

Clinical mislabeling and legacy data duplication are primary risks. Use additive migration and verify representative old notes.

## Historical verification before the December rebase

| Command/check | Result |
| --- | --- |
| dotnet test tests/PTDoc.Tests/PTDoc.Tests.csproj --no-restore --filter 'FullyQualifiedName~ObjectiveMetricDimensionsTests&#124;FullyQualifiedName~RomObservationEditorTests&#124;FullyQualifiedName~NoteWorkspacePayloadMapperTests&#124;FullyQualifiedName~NoteWorkspaceV2ServiceTests&#124;FullyQualifiedName~SyncClientProtocolTests&#124;FullyQualifiedName~DailyNoteServiceTests&#124;FullyQualifiedName~NoteWriteServiceTests&#124;FullyQualifiedName~PdfIntegrationTests' --verbosity minimal -m:1 | 184 passed, 0 failed, 0 skipped. |
| dotnet build src/PTDoc.Web/PTDoc.Web.csproj --no-restore -m:1; dotnet build src/PTDoc.Api/PTDoc.Api.csproj --no-restore -m:1 | Both succeeded with 0 warnings and 0 errors. |
| EF_PROVIDER=<sqlite&#124;sqlserver&#124;postgres> dotnet ef migrations has-pending-model-changes -p src/PTDoc.Infrastructure.Migrations.<Sqlite&#124;SqlServer&#124;Postgres> -s src/PTDoc.Api --no-build | All three provider model-drift checks passed; generated provider DDL inspected. |
| EF_PROVIDER=sqlite dotnet ef database update <AddObjectiveMetricDimensions&#124;preceding migration&#124;AddObjectiveMetricDimensions> -p src/PTDoc.Infrastructure.Migrations.Sqlite -s src/PTDoc.Api --no-build (isolated synthetic databases) | Upgrade/rollback/re-upgrade passed; populated legacy observation, foreign key and index preserved; newly re-added dimensions null. |
| Task-local Playwright CLI: synthetic Knee/Cervical ROM save/reload; typed/JSON comparison; 390/768/1440 widths; mobile screenshot inspection | All six current/prior cells retained exact region/side/mode; typed rows match JSON; no horizontal overflow; normal/reference precedes current and mobile inputs remain visible. |
| python3 workflow.py check 21; git diff --check | Requirement/section/local-link/sensitive-path and whitespace checks passed. |
| dotnet test tests/PTDoc.Tests/PTDoc.Tests.csproj --no-restore --filter 'FullyQualifiedName~StructuredWorkspaceEditorsTests' --verbosity minimal -m:1 | 10 passed after updating inherited ROM assertions for four cells, fixed region identity and read-only reference values; existing MMT behavior unchanged in this lower layer. |
| dotnet test tests/PTDoc.Tests/PTDoc.Tests.csproj --no-restore --filter 'FullyQualifiedName~RomObservationEditorTests&#124;FullyQualifiedName~StructuredWorkspaceEditorsTests&#124;FullyQualifiedName~NoteWorkspacePayloadMapperTests&#124;FullyQualifiedName~ObjectiveMetricDimensionsTests' --verbosity minimal -m:1 | 57 passed after the rapid-edit correction; includes duplicate legacy row independence across cloned renders. Counts overlap prior suites. |
| Task-local Playwright CLI: twelve rapid ROM input changes, save, database verification and reload | All six previous/current pairs retained; keyboard Tab works without the pre-existing incomplete-navigation modal; editor-only row identity is absent from clinical JSON. |
| dotnet test tests/PTDoc.Tests/PTDoc.Tests.csproj --no-restore --filter 'FullyQualifiedName~ObjectiveMetric&#124;FullyQualifiedName~NoteWorkspaceV2ServiceTests&#124;FullyQualifiedName~NoteWorkspacePageTests&#124;FullyQualifiedName~NoteWriteServiceNormalizationTests&#124;FullyQualifiedName~PdfIntegrationTests' --verbosity minimal | PASS 116, including SQL Server/PostgreSQL migration-operation regressions. Live provider CI rerun follows publication. |

## Historical acceptance and rollout notes

AC1–AC5 are verified for the bounded existing-catalog implementation. Reviewer/client confirmation of any additional normal-range sources remains separate. SQL Server/Postgres live migration execution and device publish/install were not performed. Combine model snapshots carefully when integrating the independent Plan 14 and Plan 18 migrations; retain their tables/columns. No merge or deployment performed. Browser keyboard testing reproduced an existing incomplete-note modal focus-trap cleanup race after quick Continue; tracked in Plan 02 navigation follow-up, not claimed fixed here.

## Original publication and merge boundary

No merges, deployments, production-data changes, external messages or review-thread replies/resolutions are authorized. A planning-only PR may be reviewed as documentation; merging it does not complete the feature. Shared subject matter alone does not create a Git stack dependency.

## Current verification handoff

The saved December 11 rerun reports confirm five passes in the isolated Debug run (three test methods) and 3,065 passes in Release CoreCi. CoreCi includes the WNL-only Daily round trip and the Objective editor identity regression. The reruns did not exercise the full Compliance suite, provider migration cycles, browser matrix or owning-project formatting. The provider and browser passes recorded below apply to earlier revisions.

For the fixes from the review of `6aa1553f`, the December 11 verification run reported 3,055 passes and ten failures. The supplied summary omitted their names and errors. A separate unfiltered Debug run reported 3,647 passes, three failures and three PostgreSQL-only skips. The login and logout requests exceeded their 100-second HTTP timeouts. The concurrent-sync test rejected the second request as expected, then its held first request returned false. The relationship between the two runs' failures is unknown. Core CI uses serial xUnit collections for HTTP test-host contention. The Release rerun below saves its TRX in the printed results directory so individual failures can be inspected.

The current handoff covers the Release build, focused tests, CoreCi, Compliance, owning-project formatting, disposable database verification and three Chromium widths. The browser cases also exercise MMT input focus after autosave and persistence of the next keystrokes. Local SQLite verification can run alone with `PTDOC_VERIFY_PROVIDERS=sqlite`. GitHub's provider jobs run the populated migration cycle on SQL Server and PostgreSQL after publication.

For the six December 10 fixes, the developer confirmed that the Release build, focused regressions, CoreCi and owning-project formatting passed. The disposable SQLite, SQL Server and PostgreSQL checks passed, as did the three Chromium cases at 390, 768 and 1440 pixels.

The detailed results in the following paragraphs describe the earlier run on `60007dc8`.

The Release build and focused regressions passed, and all 3,050 CoreCi tests passed. The first formatting run found seven whitespace diagnostics in the Infrastructure history projection. After line-break fixes there and in three regression files, the developer confirmed all owning-project formatting checks passed. The C# syntax trees were equivalent before and after those edits.

The Debug API and Web builds each reported zero warnings and zero errors. The developer confirmed model-drift checks and populated legacy upgrade, downgrade and re-upgrade coverage passed on SQLite, SQL Server and PostgreSQL. All three headed Chromium cases passed at 390, 768 and 1440 pixels. Each case checked six sided or unsided cells, rapid edits, region switching, previous and current values after reload, labels, Tab order, horizontal overflow and an existing signed note.

The initial Release build uses the test project from Core CI, which references Web, API, shared UI and the provider assemblies. The focused filter includes the integration points touched by the replay. The project formatting loop includes all five Core CI owners, shared UI and the three migration projects.

The December 11 lightweight checks passed for whitespace in the incremental diff, the tracked configuration secret scan, C# 12 syntax parsing of all 46 changed C# files against main, and discovery of three Chromium cases. Each new migration designer has the same model body as its provider snapshot. Removing exactly the seven new property blocks from each snapshot produces the corresponding main snapshot byte-for-byte.

### Release build, regressions and formatting

```bash
(
  set -e
  cd "$(git rev-parse --show-toplevel)"
  export Jwt__SigningKey="$(openssl rand -hex 32)"
  export IntakeInvite__SigningKey="$(openssl rand -hex 32)"
  tests=tests/PTDoc.Tests/PTDoc.Tests.csproj
  dotnet restore "$tests"
  dotnet build "$tests" --no-restore --configuration Release
  dotnet test "$tests" --no-build -c Release --verbosity normal \
    --filter 'FullyQualifiedName~ObjectiveMetric|FullyQualifiedName~RomMetricEndpointTests|FullyQualifiedName~RomObservationEditorTests|FullyQualifiedName~StructuredWorkspaceEditorsTests|FullyQualifiedName~NoteWorkspacePayloadMapperTests|FullyQualifiedName~NoteWorkspaceApiServiceTests|FullyQualifiedName~NoteWorkspaceV2ServiceTests|FullyQualifiedName~NoteWorkspacePageTests|FullyQualifiedName~NoteWriteServiceNormalizationTests|FullyQualifiedName~DailyNoteServiceTests|FullyQualifiedName~PdfIntegrationTests|FullyQualifiedName~SyncClientProtocolTests|FullyQualifiedName~LocalSyncOrchestratorTests|FullyQualifiedName~HashServiceTests|FullyQualifiedName~SignatureServiceTests|FullyQualifiedName~NoteHandoff|FullyQualifiedName~EncounterIntake|FullyQualifiedName~IntakeOutcome' \
    -- xUnit.ParallelizeTestCollections=false
  results_dir=$(mktemp -d "${TMPDIR:-/tmp}/ptdoc-pr177-coreci.XXXXXX")
  echo "CoreCi results directory: $results_dir"
  dotnet test "$tests" --no-build -c Release --filter 'Category=CoreCi' --verbosity normal \
    --results-directory "$results_dir" --logger 'trx;LogFileName=coreci.trx' \
    -- xUnit.ParallelizeTestCollections=false
  dotnet test "$tests" --no-build -c Release --filter 'Category=Compliance' --verbosity normal \
    -- xUnit.ParallelizeTestCollections=false
  for owner in Core Application Infrastructure Api UI Infrastructure.Migrations.Sqlite Infrastructure.Migrations.SqlServer Infrastructure.Migrations.Postgres; do
    dotnet format "src/PTDoc.$owner/PTDoc.$owner.csproj" --verify-no-changes --verbosity diagnostic
  done
  dotnet format "$tests" --verify-no-changes --verbosity diagnostic
)
```

### Disposable database verification

Run this block in Bash. Set `PTDOC_VERIFY_PROVIDERS=sqlite` for SQLite alone or `PTDOC_VERIFY_PROVIDERS=servers` for SQL Server and PostgreSQL. The default runs all three. SQLite uses a temporary file and the smoke test uses an in-memory database. Only the server providers need a running local Docker engine. Each server runs in its own disposable container on a dynamically assigned loopback port. The provider suite's ROM regression seeds an observation at the handoff migration, upgrades, writes new dimensions, downgrades to handoffs and upgrades again. It checks the preserved legacy primary key, parent note, region, type, timestamp, side, units and value, and verifies all seven new fields are null after re-upgrade. **Downgrade removes newly introduced dimension values. Run this only on disposable databases. Never target production or a working database.** The existing provider suite also rehearses earlier schema rollbacks.

```bash
(
  set -eu
  cd "$(git rev-parse --show-toplevel)"
  dotnet tool restore
  export Jwt__SigningKey="$(openssl rand -hex 32)"
  export IntakeInvite__SigningKey="$(openssl rand -hex 32)"
  export PTDoc_DB_PATH="$(mktemp -d)/rom-cycle.db"
  tests=tests/PTDoc.Tests/PTDoc.Tests.csproj
  pw="Qa1_$(openssl rand -hex 18)"
  case "${PTDOC_VERIFY_PROVIDERS:-all}" in
    all) providers=(sqlite sqlserver postgres) ;;
    sqlite) providers=(sqlite) ;;
    servers) providers=(sqlserver postgres) ;;
    *) echo 'Choose all, sqlite or servers.' >&2; exit 2 ;;
  esac
  sql_id=''
  pg_id=''
  trap 'if [ -n "$pg_id" ]; then docker rm -f "$pg_id" >/dev/null; fi; if [ -n "$sql_id" ]; then docker rm -f "$sql_id" >/dev/null; fi' EXIT
  sqlcmd() { docker exec -e SQLCMDPASSWORD="$pw" "$sql_id" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -Q "$1"; }
  for provider in "${providers[@]}"; do
    export EF_PROVIDER="$provider" DB_PROVIDER="$provider"
    unset CI_DB_MIGRATIONS_ALREADY_APPLIED
    echo "Verifying $provider"
    case "$provider" in
      sqlite)
        assembly=Sqlite
        conn="Data Source=$PTDoc_DB_PATH"
        ;;
      sqlserver)
        docker info --format '{{.ServerVersion}}'
        assembly=SqlServer
        sql_id=$(docker run --rm -d --platform linux/amd64 -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$pw" \
          -p 127.0.0.1::1433 mcr.microsoft.com/mssql/server:2022-latest)
        for attempt in {1..90}; do
          if sqlcmd 'SELECT 1' >/dev/null 2>&1; then break; fi
          sleep 2
        done
        sqlcmd 'CREATE DATABASE rom_qa'
        sqlcmd 'ALTER DATABASE rom_qa SET READ_COMMITTED_SNAPSHOT ON'
        sql_port=$(docker port "$sql_id" 1433/tcp | cut -d: -f2)
        conn="Server=127.0.0.1,$sql_port;Database=rom_qa;User Id=sa;Password=$pw;TrustServerCertificate=True"
        ;;
      postgres)
        assembly=Postgres
        pg_id=$(docker run --rm -d -e POSTGRES_USER=ptdoc_ci -e POSTGRES_PASSWORD="$pw" -e POSTGRES_DB=rom_qa \
          -p 127.0.0.1::5432 postgres:16-alpine)
        for attempt in {1..60}; do
          if docker exec "$pg_id" pg_isready -U ptdoc_ci -d rom_qa >/dev/null; then break; fi
          sleep 1
        done
        pg_port=$(docker port "$pg_id" 5432/tcp | cut -d: -f2)
        conn="Host=127.0.0.1;Port=$pg_port;Database=rom_qa;Username=ptdoc_ci;Password=$pw"
        ;;
    esac
    export ConnectionStrings__DefaultConnection="$conn" Database__ConnectionString="$conn"
    ef() { dotnet tool run dotnet-ef "$@" -p "src/PTDoc.Infrastructure.Migrations.$assembly" -s src/PTDoc.Api --context PTDoc.Infrastructure.Data.ApplicationDbContext --no-build --configuration Release; }
    ef migrations has-pending-model-changes
    ef database update
    if [ "$provider" != sqlite ]; then export CI_DB_MIGRATIONS_ALREADY_APPLIED=true; fi
    dotnet test "$tests" --no-build -c Release --filter 'Category=DatabaseProvider' --verbosity normal
  done
)
```

### Synthetic browser verification

The branch harness uses Debug builds. Use the seeded development PT login for the committed fixture and enter its PIN locally. The harness copies the fixture into a second disposable SQLite database, boots its own hosts and retains the Playwright report. The test edits Knee and Cervical observations and inspects an already-signed seeded evaluation through read-only endpoints. It checks Tab after leaving Subjective, field labels, exact typed/JSON cell values, reload and viewport overflow at 390, 768 and 1440 pixels.

```bash
(
  set -e
  cd "$(git rev-parse --show-toplevel)"
  dotnet build src/PTDoc.Api/PTDoc.Api.csproj -c Debug
  dotnet build src/PTDoc.Web/PTDoc.Web.csproj -c Debug
  export PTDOC_LIVE_SOURCE_DB="$(mktemp -d)/synthetic-seed.db"
  git show HEAD:src/PTDoc.Api/PTDoc.db > "$PTDOC_LIVE_SOURCE_DB"
  cd tests/PTDoc.Web.UiQa
  npm ci
  npm run install:browsers
  printf 'Seeded local PT PIN (input hidden): ' >/dev/tty
  IFS= read -rs PTDOC_UI_QA_PIN </dev/tty
  printf '\n' >/dev/tty
  export PTDOC_UI_QA_PIN
  PTDOC_UI_QA_REQUIRE_FULL_FIXTURES=false npm run test:branch-live-unblock -- --grep 'Plan 21 ROM' --headed
)
```

The confirmed browser run covers Chromium at three viewport widths. Native device publishing and screen reader acceptance remain unverified. #178 requires a separate replay of its MMT/joint-mobility changes and verification against the published foundation.
