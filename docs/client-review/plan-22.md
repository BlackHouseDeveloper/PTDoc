# Plan 22 — Separate MMT and joint-mobility grades

[PR #178](https://github.com/BlackHouseDeveloper/PTDoc/pull/178) targets `main` from `codex/plan-22-mmt-joint-mobility`. R056 calls for distinct grading. R065 reuses ROM selections for strength observations. [Source plan](source/implementation-plan.md#pr-22-separate-mmt-from-joint-mobility-and-reuse-rom-movement-selections) · [Requirement ledger](source/requirement-ledger.json)

## Implementation

Plan 21 landed in `38c84154` via [#177](https://github.com/BlackHouseDeveloper/PTDoc/pull/177). The reconstruction applies the two Plan 22 changes after `d4f9a688`. The local and remote Plan 22 ranges had the same aggregate patch ID. The merger of the original Plan 21 branch is complete.

- The shared editor seeds empty MMT rows by movement, region and side. Active and passive ROM share the strength row. Edits and explicit removals use stable editor row IDs. Strength rows become removable once the final matching ROM observation is gone.
- The workspace metric enum adds `JointMobility = 5`. The Daily API retains its own `JointMobility = 3` value and maps explicitly in both directions. The measurement schema marker stays at 2 after removing the final graded row.
- Grade validation runs against the original note before normalization and storage. Historical MMT and Other rows retain their recorded data and multiplicity. Workspace, generic, Daily and offline writes preserve their existing note-access, signing and concurrency rules.
- Separate signing-review and export sections display side-specific grades. Exports retain normal-limits status, previous grades and source information. The original Plan 21 migrations already provide the storage fields for SQLite, SQL Server and PostgreSQL.

## Review findings

The [first review](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#pullrequestreview-5654952965) targeted `fe4c40f7`. All five findings are outdated and resolved at `9057affe`. GitHub marks the validation, export and signing-review locations as outdated. The Daily mapping and joint removal fixes are present even though their original locations remain current.

| Original finding | Evidence at `9057affe` |
| --- | --- |
| [Grade identity validation](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4379391033) | Compare unclassified entries against saved observations, including duplicates. Reject new or modified unidentified MMT and incompatible values. Exercise direct, workspace, generic and offline writes. |
| [Daily API mapping](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4379391128) | Round-trip both enums, grades, sides, previous values and source through the Daily DTO, JSON and typed storage. |
| [Exported normal-limits status](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4379391225) | Retain the recorded status and provenance in the clinical hierarchy. Cover structured and historical observations and the Daily PDF. |
| [Signing review](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4379391284) | Show separate summaries for strength, joint mobility and unclassified entries. Cover distinct sides and an unsided spine assessment. |
| [Joint removal](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4379391346) | Remove one editable joint row by editor ID. Exercise stale events, save/reload and preservation of sibling grades. |

### Follow-up review at `9057affe`

The December 20 review pass found nine threads, five replies, seven review submissions and zero conversation comments. Both substantive review summaries duplicate inline findings. The [second review](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#pullrequestreview-6382683468) repeats the four valid open findings below and the five resolved findings above. All pages were complete. GitHub returned no minimized comments, suppressed findings or “Previously missed” entries. The unreviewed CSS file has no associated finding.

| Finding at `9057affe` | Verified cause and correction |
| --- | --- |
| [Other observation edits and deletion](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4955166316) | The direct delete guard and saved-row validator treated every Other measurement as historical. The note JSON now records explicit Other authorship on new API observations. Daily saves preserve historical copies from legacy JSON and typed storage, counting shared copies once. The direct API rejects edits and additions that would make two rows indistinguishable. Older unmarked rows stay protected. |
| [Direct graded creation](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4955166371) | The create DTO omitted the identity required by grade validation. POST now accepts the movement or assessment ID, records grading provenance, checks the complete revision and writes schema v2 for graded observations. Promotion copies recorded metadata onto uniquely matched legacy rows so their original IDs remain usable. The editor and export show the movement ID when a name is absent. |
| [Paired grade legends](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4955166427) | Left and right previously appeared outside the fieldset legend. Each legend now includes the side or the unsided designation. |
| [Orphaned strength rows](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4955166470) | The editor only offered joint removal. A strength row can now be removed explicitly when no ROM row matches its region, movement and side. The callback checks the current rows again before removing it. |

The persisted authored-Other flag is omitted when false. The parent JSON supplies this distinction for direct edits and the workspace mapper carries it through save/reload. This uses the existing database schema. Prior to this flag an ordinary Other measurement and an ambiguous historical observation could be identical. Existing rows retain their classification.

### Follow-up review at `f9e82db3`

All three new Copilot findings were valid. The review summary repeats the inline findings. The nine earlier threads were resolved on published revisions.

| Finding | Evidence and correction |
| --- | --- |
| [MMT with a Plan 21 movement ID](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4995927700) | Plan 21 did not validate the grade catalog. The editor and validator used the ID alone to infer structured strength. Schema-v1 MMT now stays unclassified. An identified row carries its origin in the note JSON through promotion. Writes must match each historical copy exactly. Only confirmed schema-v2 strength values supply prior grades. |
| [Mixed JSON and typed history](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4995927751) | A nonempty JSON list excluded typed-only observations before workspace replacement. Load, validation, Daily projection and export now reconcile unversioned grades one copy at a time. Versioned lists remain authoritative, including an empty list. |
| [Authored Other observations](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4995927780) | The editor grouped authored rows with read-only history. Drafts now support editing the name and prior and current values, plus explicit removal by editor ID. Signed notes and historical observations stay read-only. |

The JSON flag `isLegacyMmt` is omitted when false. It preserves classification when a draft acquires new graded observations. No database column, conversion or catalog change is needed.

### Follow-up review at `c56e92d8`

The [metadata-only update finding](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r4998336595) was valid. When an unversioned note contained an Other observation in JSON and another historical observation only in typed storage, a metadata update could incorrectly fail the history check. PUT and sync keep typed rows in place when content is unchanged. They now skip the typed snapshot for an exact JSON match and still validate the note. Workspace saves that replace typed rows retain their full history check.

### Review at `adec9a5a`

The [latest review](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#pullrequestreview-6440320698) brings the total to 14 distinct findings across 14 threads, including eight outdated diff locations. The five substantive review summaries duplicate inline findings. The other 13 review submissions are replies. GitHub returned no conversation comments, minimized comments, suppressed findings or “Previously missed” entries. The generated CSS exclusion contains no finding.

The 13 earlier findings above are outdated on this head. The following regressions support keeping those fixes in place.

| Fix | Evidence on the current branch |
| --- | --- |
| `9057affe` | `OnlyExactSavedCopiesOfUnclassifiedMmtCanRoundTrip` checks historical identity and multiplicity. `GradedDailyReadAndSavePreserveBothEnumsGradesAndProvenanceInJsonAndTypedRows` exercises both Daily mappings. `GradedPdfRetainsStatusSourceAndLegacyClassificationAndHonorsAnEmptyVersionedList`, `SigningReviewShowsJointAssessmentSideAndGradeSeparatelyFromHistoricalAndStrengthRows` and `QueuedJointEditIgnoresRemovedAssessment` cover export status, signing review and removal. |
| `f9e82db3` | `ExplicitOtherCanBeEditedAndDeletedAlongsideAProtectedHistoricalOther` checks the direct API. `ExplicitDailyOtherRemainsEditableAndRemovableAfterReload` covers Daily-only saves. `DirectGradedCreationPersistsItsIdentityAndRejectsADuplicate` exercises both grade kinds. `GradedObservationEditorTests` checks side-specific legends and rechecks matching ROM on delayed strength removal. |
| `c56e92d8` | `IdentifiedV1MmtStaysUnclassifiedThroughEditsAndPromotionAndCannotBeForged`, `UnversionedWorkspaceReconcilesSharedAndTypedOnlyGradesBeforeReplacingRows` and `AuthoredOtherEditsAndRemovalLeaveBothKindsOfHistoryReadOnly` verify the legacy marker, workspace reconciliation and editor permissions. |
| `adec9a5a` | `MetadataOnlyPutPreservesMixedLegacyGradesAndStillRejectsIncompletePromotion` and `ReceiveClientPushAsync_MetadataOnlyUpdatePreservesMixedLegacyGrades` cover omitted and identical content. |

**Valid — [Daily edit or removal after a workspace save](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r5001270633).** The workspace mirrors unversioned measurements in typed storage. A subsequent Daily save previously changed only JSON, so the next read could restore an obsolete typed value as history. The earlier Daily-only test never created this workspace mirror. The shared write path now reconciles Other measurements in the note transaction when an existing authored set changes. An empty replacement still checks saved history. Exact matches retain their IDs, and the update leaves ROM and other metric kinds alone. No schema change is required.

### Follow-up at `c576edee`

The [review summary](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#pullrequestreview-6442802096) confirmed the Daily fix and raised a separate comparison issue without opening a thread. A schema-v2 note can preserve an unclassified MMT observation alongside a confirmed grade with identical dimensions and value. Both typed copies passed the same confirmation check, so the next draft displayed a blank previous grade. The lookup now counts each confirmed grade once per note. It leaves the source rows unchanged and still requires a single candidate on the latest date.

`PreviousStrengthCountsOneConfirmedGradeAlongsideAnIdenticalLegacyCopy` passed in both the focused and Core CI suites. The test confirms that the draft shows the previous grade, both source rows remain intact and the comparison stays blank when two distinct notes qualify on the same date.

### Review at `47625cea`

The [latest review](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#pullrequestreview-6449148450) added two valid findings. The complete review history contains 16 threads, including nine outdated diff locations, 14 replies, 21 review submissions and no conversation comments. The seven substantive summaries link to inline findings 30 times. Those links are duplicates. The separate prior-grade concern in the preceding summary brings the total to 17 unique findings. No minimized comments, suppressed findings or “Previously missed” items appeared in the retrieved pages. The generated CSS exclusion contains no finding.

The 14 resolved findings and the prior-grade concern are outdated on this head. The evidence above covers the first 13. Commit `c576edee` reconciles authored Other rows on Daily and offline saves. Commit `47625cea` counts each confirmed prior grade once. Both sets of regressions passed on the published baseline.

| Valid finding | Evidence and correction |
| --- | --- |
| [Extra unmarked Other copies](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r5008373939) | Once validation consumed the last saved copy, another unmarked row without movement or mode could bypass the duplicate check. Each unmarked Other now requires its own exact saved match. The direct API marks explicit Other inputs for validation after checking the stored JSON on edits. Historical rows remain protected. |
| [Joint grades stored only in typed rows](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r5008374000) | Daily, PUT and sync omitted joint mobility from the saved snapshot. Including it alone would still allow deletion because a structured joint can normally be removed. Before replacing all typed rows, the workspace and versioned writers now require each typed-only joint to survive the first replacement with its recorded values and provenance. A missing previous grade can be filled. Once the note is at schema v2, explicit removal remains available. |

### Review at `41cd0437`

The [new review](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#pullrequestreview-6451441361) brings the total to 19 inline threads, including 11 outdated locations, and one distinct prior-grade concern in a summary. All 35 links in the eight substantive summaries point to those inline findings. The other 16 review submissions are replies. The complete pages returned no conversation comments, minimized comments, suppressed findings or “Previously missed” items. Copilot excluded generated CSS without raising a finding.

The 17 earlier findings are outdated on this head. The evidence above covers the first 15. Commit `41cd0437` rejects excess historical copies and protects typed-only joints during replacement. The four regression cases recorded below passed before this review.

| Finding | Classification and evidence |
| --- | --- |
| [Direct metric PUT changes a grade to Other](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r5010334381) | Invalid for structured grades. `ObjectiveMetricResponse.FromMetric` snapshots the kind and movement ID before assignment. `UpdateMeasurementJsonAsync` compares the original and updated keys, including kind, and returns a conflict before writing the authorship flag or saving changes. This guard dates to `38c84154`. The direct API regression now checks HTTP 409 and unchanged JSON and typed storage for both grade kinds. |
| [Whole-note reclassification with a changed unit](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r5010334416) | Valid. The full measurement key included the unit. Revision validation now compares region, normalized movement ID and side. An independently saved Other observation can round-trip unchanged. Tests cover changed units and labels, distinct sides and regions, generic PUT and offline replay. |
| [History present only in unversioned JSON](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r5010334448) | Valid for older JSON without a workspace schema marker. For workspace notes, `ValidateJsonRevision` already passes the original JSON and typed rows to `SavedMeasurements`. The earlier reader missed pre-envelope `objective.metrics` and generic PUT and sync missed Daily `objectiveMeasures`. The reader now shares the Daily enum mapping, preserves duplicate counts and carries the measurements through legacy normalization. |

### Review at `b03e92ab`

The [December 22 review](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#pullrequestreview-6454106445) brings the total to 20 inline threads, 19 replies and 28 review submissions. Eleven thread locations are outdated. All 39 inline references in the nine substantive summaries duplicate thread findings. The prior-grade comparison in review `6442802096` remains the only separate summary finding. All pages were complete. There were no conversation comments, minimized comments, suppressed findings or “Previously missed” items. The generated CSS exclusion raised no finding.

Of 21 distinct findings, 19 are outdated, one is invalid and one is valid. The earlier evidence covers the first 17 outdated findings. Commit `b03e92ab` addresses the other two through stable assessment identity and pre-envelope history preservation. The direct PUT claim remains invalid because the endpoint checks the original key before saving. No finding needs a product decision.

**Valid — [Unversioned MMT with a matching typed copy](https://github.com/BlackHouseDeveloper/PTDoc/pull/178#discussion_r5012520679).** The v1 fix required an explicit version. When the version was absent, `SavedMeasurements` kept the matching JSON row and skipped the typed copy. Only unmatched typed rows received the historical marker. Workspace and Daily readers now mark identified MMT observations from before the separate scales as unclassified before reconciliation. An unchanged historical row can round-trip without a version. The saved snapshot must still match exactly, including the number of copies. Promotion to v2 retains the marker, so the editor, export and previous-grade lookup keep the original observation separate from confirmed strength grades.

## Development specification

### User Problem

Combined strength and joint-mobility controls obscure different measurement meanings and force duplicate movement selection.

### Confirmed Requirement

Give MMT and joint mobility separate sections/grades; seed MMT movement selections from ROM-selected movements, preserving applicable side comparisons. Joint mobility also preserves the requested applicable left/right distinction; the spine exception applies to artificial sides.

### Expected Behavior

MMT and joint mobility retain distinct values and grading choices. Selecting a ROM movement makes its corresponding MMT choice available without copying degrees into strength grades.

### Scope

Separate editor/serialization semantics, selection synchronization and legacy compatibility.

### Out of Scope

Copying ROM numbers, inventing conversion formulas or automatically deleting clinician-entered MMT when ROM selection changes.

### Implementation Guidance

share movement IDs and map selection only. The runtime catalog supplies separate MMT and joint-mobility choices. Preserve independent observations and typed/JSON mapping; no new grade definitions are required for this slice.

### Data and Migration Considerations

Legacy combined entries need explicit classification or retained legacy display; ambiguous values must not be guessed into one category.

### Security and Privacy Considerations

enforce metric-kind validation and note ownership server-side, including offline/sync replay.

### Acceptance Criteria

- [x] **AC1:** Given ROM movement selection, when MMT opens, then corresponding movement choices are seeded with empty strength values.
- [x] **AC2:** Given an entered MMT grade and ROM degrees, when saving/reloading, then each retains its own type and value.
- [x] **AC3:** Given a joint-mobility grade, when editing MMT, then joint-specific grades are unavailable in MMT and vice versa.
- [x] **AC4:** Given a removed ROM selection with existing MMT data, when selections refresh, then that clinical value is not silently erased.
- [x] **AC5:** Given a paired joint-mobility assessment, when left/right values are entered, then both remain distinct after reload; spine is not forced into artificial paired sides.

### Rollout and Regression Risks

Combined historical records may be ambiguous. Preserve them with explicit legacy rendering until classified.

## Historical evidence

The former stack reported 203 and later 217 focused tests, a Web Debug build, synthetic browser checks and 15 passing GitHub checks at `0dfa6f24`. Those results predate the merged ROM foundation and the five review fixes.

## Verification handoff

**Baseline at `9057affe`.** The reconstructed branch passed whitespace and syntax inspection. Playwright discovery lists one Chromium case at each of 390, 768 and 1440 px. The Release build passed. The isolated Release recheck passed all six cases. The focused Release suite passed all 649 tests. The full Debug suite passed 3,695 tests with zero failures and skipped three PostgreSQL-specific cases. The Release Core CI TRX recorded 3,103 passes with zero failures or skips. The Release category runs passed 82 RBAC, 89 Tenancy, 132 OfflineSync and 132 Compliance tests. All eight source projects passed formatting. The test-project format gate reported 28 whitespace diagnostics across six test files. After correcting the line breaks, the test-project format recheck passed. SQLite showed no model drift, applied migrations and passed both applicable smoke tests. Three PostgreSQL-only cases were skipped. The SQL Server and PostgreSQL migration rehearsals subsequently passed. SQL Server passed its two applicable smoke tests and PostgreSQL passed all five. The final Chromium run passed all three widths (390, 768 and 1440 px) in 22.5 seconds. It covered save/reload, typed and JSON values, ROM removal, keyboard edits, autosave focus, signing review and read-only behavior. The commands below reproduce the local checks. See the PR checks for published-head CI. Native device installation and assistive-technology acceptance have separate evidence requirements.

**December 16 follow-up.** The Release build completed and the saved TRX files record 658 focused passes and 3,112 Core CI passes, both with zero failures or skips. The fail-fast sequence reached PostgreSQL after the category, format, SQLite and SQL Server steps. Following a disk-space interruption, the saved retry completed with no PostgreSQL model drift, successful migration, five passing smoke tests and all three Chromium widths passing in 38.7 seconds.

**December 20 baseline at `f9e82db3`.** The Release build passed with all 659 focused tests and 3,113 Core CI tests. These cover mixed legacy Daily storage, direct Other collisions, metadata preservation during schema promotion and the movement ID display fallback. RBAC passed 82 tests, Tenancy 89, OfflineSync 132 and Compliance 132. All nine format checks passed.

SQLite, SQL Server and PostgreSQL showed no model drift and applied their migrations. SQLite and SQL Server each passed both applicable smoke tests. The three PostgreSQL-specific cases skipped on those providers ran successfully as part of the five PostgreSQL passes. The Debug API and Web builds passed. Chromium passed at 390, 768 and 1440 px in 25.5 seconds, including side-specific group names and explicit MMT removal followed by save and reload. Manual screen-reader and native device testing remain separate acceptance checks.

**December 21 baseline at `c56e92d8`.** The Release build passed, with 668 focused tests and 3,121 Core CI tests passing and no skips. RBAC passed 82 tests, Tenancy 89, OfflineSync 133 and Compliance 132. After correcting whitespace in three test files, all nine format checks passed. The regression suites cover schema promotion, mixed storage, direct API and Daily writes, offline sync, prior grades, signing review and export. Component tests cover editing and removing authored Other rows, delayed callbacks and read-only historical observations.

All three providers applied migrations with no model drift. SQLite and SQL Server each passed two applicable smoke tests. The three PostgreSQL-only cases skipped on those providers passed as part of the five PostgreSQL tests. The Debug API and Web builds passed. Synthetic Chromium checks passed at 390, 768 and 1440 px in 23.5 seconds. Native device and manual screen-reader checks remain separate.

**December 21 baseline at `adec9a5a`.** All four PUT and sync cases passed for omitted and identical content. Metadata changes persisted, the original typed observations kept their IDs and values, and the API rejected incomplete schema promotion. The Release build passed with 672 focused tests and 3,123 Core CI tests passing, with no skips. RBAC passed 82 tests, Tenancy 89, OfflineSync 135 and Compliance 132. All nine format checks passed.

SQLite, SQL Server and PostgreSQL applied migrations with no model drift. SQLite and SQL Server each passed both applicable smoke tests. PostgreSQL passed all five, including the three provider-specific cases skipped elsewhere. The Debug API and Web builds passed. Chromium passed all three synthetic cases at 390, 768 and 1440 px in 24.3 seconds.

**December 21 workspace-to-Daily verification.** Both cases of `DailyEditAndDeleteAfterUnversionedWorkspaceSaveKeepOtherRowsInSync` passed. Edits and deletions survived reload, protected history could not be dropped and unrelated ROM stayed intact. `ReceiveClientPushAsync_UnversionedOtherRemovalKeepsOneMatchingHistoricalCopy` confirmed that deleting an authored observation by offline sync preserves one identical historical copy.

The Release build and the Debug API and Web builds passed. All 675 focused tests and 3,125 Core CI tests passed. RBAC passed 82 tests, Tenancy 89, OfflineSync 136 and Compliance 132. All nine format checks passed. Each provider applied migrations without model drift. SQLite and SQL Server each passed both applicable tests. PostgreSQL passed all five, including the three provider-specific cases skipped elsewhere. Chromium passed at 390, 768 and 1440 px in 25.0 seconds.

**December 21 prior-grade follow-up.** The Release test build and Debug API and Web builds passed. All 676 focused tests, 3,126 Core CI tests, 82 RBAC tests, 89 Tenancy tests, 136 OfflineSync tests and 132 Compliance tests passed. All nine format checks passed. SQLite, SQL Server and PostgreSQL applied migrations with no model drift. SQLite and SQL Server each passed both applicable tests. All five PostgreSQL tests passed, including the three skipped on other providers. Chromium passed at 390, 768 and 1440 px in 25.2 seconds.

**December 21 verification of the two findings at `47625cea`.** All four new cases passed. `UnmarkedOtherRequiresOneSavedCopyPerIncomingObservation` checks extra and missing copies and explicit authorship. `JointPromotionAllowsAFilledComparisonButCannotEraseStoredValuesOrProvenance` checks current and previous grades and source retention. `TypedOnlyJointSurvivesWorkspacePutAndDailyPromotionChecks` checks rejected incomplete writes, complete promotion and later removal. `ReceiveClientPushAsync_MixedLegacyUpgradeRequiresTheTypedOnlyObservation` covers offline joint promotion as well as Other history.

The Release test build passed with 680 focused tests, 3,129 Core CI tests, 82 RBAC tests, 89 Tenancy tests, 137 OfflineSync tests and 132 Compliance tests passing. Eight format checks passed on the first run. After a whitespace-only correction in the endpoint test, the test project passed the ninth check. The resumed run applied migrations without model drift on all three providers. SQLite and SQL Server each passed both applicable tests. PostgreSQL passed all five, including the three provider-specific cases skipped elsewhere. The Debug API and Web builds passed. Chromium passed at 390, 768 and 1440 px in 26.2 seconds.

**December 22 verification after the review at `41cd0437`.** The direct endpoint rejected kind changes for both graded types with HTTP 409. Whole-note updates and offline replay rejected reclassification despite a changed label or unit. PUT and Daily retained JSON-only history, and sync preserved duplicate counts. The passing regressions include `DirectGradedCreationPersistsItsIdentityAndRejectsADuplicate`, `OtherCannotReuseGradedIdentityByChangingTheLabelOrUnit`, `PutCannotDropJsonOnlyHistoryWithOrWithoutWorkspaceEnvelope`, `DailyCannotRedesignateOrRemoveAHistoricalOtherAlongsideANewOne`, `ReceiveClientPushAsync_PreservesJsonOnlyDailyHistoryWithRepeatedRows` and `ReceiveClientPushAsync_SeparateGradesRejectsCrossKindReplayWithoutMutatingSnapshot`.

The Release test build and Debug API and Web builds passed. All 684 focused tests, 3,132 Core CI tests, 82 RBAC tests, 89 Tenancy tests, 138 OfflineSync tests and 132 Compliance tests passed. All nine format checks passed. All three providers applied migrations without model drift. SQLite and SQL Server each passed both applicable tests. PostgreSQL passed all five, including the three provider-specific tests skipped elsewhere. Chromium passed at 390, 768 and 1440 px in 24.7 seconds.

**December 22 verification of the unversioned MMT fix.** All nine focused cases across four regressions passed. `IdentifiedLegacyMmtStaysUnclassifiedThroughEditsAndPromotionAndCannotBeForged` checks the editor mapping, history guard and export. `DailyReadAndPromotionKeepAnIdentifiedLegacyMmtUnclassified` checks both Daily formats with matching typed rows. `PreviousStrengthRequiresAConfirmedV2GradeEvenWhenTheLegacyValueMatchesTheCatalog` checks the workspace before and after promotion. `ReceiveClientPushAsync_PreservesJsonOnlyDailyHistoryWithRepeatedRows` checks offline copy counts with and without a movement ID.

The Release test build and Debug API and Web builds passed. The Debug API build reported one nullable-reference warning (CS8602) at `DailyNoteService.cs:778` when appending typed observations. All 689 focused tests, 3,136 Core CI tests, 82 RBAC tests, 89 Tenancy tests, 139 OfflineSync tests and 132 Compliance tests passed. All nine formatting checks passed. Migrations applied without model drift on all three providers. SQLite and SQL Server each passed both applicable tests. PostgreSQL passed all five, including the three PostgreSQL-only cases skipped elsewhere. Chromium passed at 390, 768 and 1440 px in 25.4 seconds.

### Release build, regressions and formatting

The initial macOS arm64 restore hit a `SIGBUS` in CoreCLR 8.0.23 under SDK 8.0.417. The retry completed restore and the Release build. The focused suite passed 647 of 648 tests. That run did not save its failed assertion. A separate Debug run passed 3,691 tests, failed three and skipped three PostgreSQL cases. One bUnit test dispatched input to a discarded handler after removing a joint. The revised regression queues the real editor callbacks and delivers the edit after removal. The overlapping-sync test and empty-PIN login test also failed around the HTTP timeout interval. The serialized Release recheck recorded six passes in `pr178-recheck.trx`: both queued-edit tests, the overlapping-sync test and all three invalid-PIN cases. The subsequent 649-case focused Release pass is recorded in `tests/PTDoc.Tests/TestResults/pr178-focused.trx`.

```bash
(
  set -e
  cd "$(git rev-parse --show-toplevel)"
  export Jwt__SigningKey="$(openssl rand -hex 32)"
  export IntakeInvite__SigningKey="$(openssl rand -hex 32)"
  tests=tests/PTDoc.Tests/PTDoc.Tests.csproj
  dotnet restore "$tests" --disable-build-servers --disable-parallel -m:1 -p:BuildInParallel=false --verbosity normal
  dotnet build "$tests" --no-restore --configuration Release
  dotnet test "$tests" --no-build -c Release --verbosity normal \
    --results-directory tests/PTDoc.Tests/TestResults --logger 'trx;LogFileName=pr178-focused.trx' \
    --filter 'FullyQualifiedName~GradedObservation|FullyQualifiedName~SoapReviewPageTests|FullyQualifiedName~ObjectiveMetric|FullyQualifiedName~RomMetricEndpointTests|FullyQualifiedName~RomObservationEditorTests|FullyQualifiedName~StructuredWorkspaceEditorsTests|FullyQualifiedName~NoteWorkspacePayloadMapperTests|FullyQualifiedName~NoteWorkspaceApiServiceTests|FullyQualifiedName~NoteWorkspaceV2ServiceTests|FullyQualifiedName~NoteWorkspacePageTests|FullyQualifiedName~NoteWriteServiceNormalizationTests|FullyQualifiedName~DailyNoteServiceTests|FullyQualifiedName~PdfIntegrationTests|FullyQualifiedName~SyncClientProtocolTests|FullyQualifiedName~LocalSyncOrchestratorTests|FullyQualifiedName~HashServiceTests|FullyQualifiedName~SignatureServiceTests|FullyQualifiedName~NoteHandoff|FullyQualifiedName~EncounterIntake|FullyQualifiedName~IntakeOutcome' \
    -- xUnit.ParallelizeTestCollections=false
  results_dir=$(mktemp -d "${TMPDIR:-/tmp}/ptdoc-pr178-coreci.XXXXXX")
  echo "CoreCi results directory: $results_dir"
  dotnet test "$tests" --no-build -c Release --filter 'Category=CoreCi' --verbosity normal \
    --results-directory "$results_dir" --logger 'trx;LogFileName=coreci.trx' \
    -- xUnit.ParallelizeTestCollections=false
  for category in RBAC Tenancy OfflineSync Compliance; do
    dotnet test "$tests" --no-build -c Release --filter "Category=$category" --verbosity normal -- xUnit.ParallelizeTestCollections=false
  done
  for owner in Core Application Infrastructure Api UI Infrastructure.Migrations.Sqlite Infrastructure.Migrations.SqlServer Infrastructure.Migrations.Postgres; do
    dotnet format "src/PTDoc.$owner/PTDoc.$owner.csproj" --verify-no-changes --verbosity diagnostic
  done
  dotnet format "$tests" --verify-no-changes --verbosity diagnostic
)
```

Expected results are a successful Release build, passing focused and category tests, a nonempty Core CI result, and a clean format check in each listed project.

### Disposable database verification

The Bash block below uses the merged Plan 21 migration rehearsal with a temporary SQLite database and disposable SQL Server and PostgreSQL containers. Run it with Docker available and the Release build above complete. Expected results are no model drift, successful migration application, and a passing provider smoke suite for each provider.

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

The harness copies the committed development fixture and uses local Debug hosts. Enter the local fixture PIN at the hidden prompt. At each width the test verifies independent current/prior grades, ROM removal, a keyboard-triggered joint removal, autosave focus, signing review, exact values in JSON and typed rows, and the signed fixture. Expect three passing Chromium cases, zero failures or skips, and no horizontal overflow.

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
  PTDOC_UI_QA_REQUIRE_FULL_FIXTURES=false npm run test:branch-live-unblock -- --grep 'Plan 22 grading' --workers=1 --headed
)
```
