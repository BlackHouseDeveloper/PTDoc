# Plan PR 16: Create appointments from empty clinician slots and enforce schedulable roles

**Implemented for review in [PR #172](https://github.com/BlackHouseDeveloper/PTDoc/pull/172).**

- Requirements R032–R035
- Branch `codex/plan-16-empty-schedule-slots`, base `main`
- Integrated base `cbbd9971d0ac347942419f8821d227c3fdbdd51e` includes Settings, organization and clinic memberships, MAUI routing, intake, patient-chart editing, consolidated insurance, and the patient-entry authorization change from #171.
- [Original Plan 16 brief](https://github.com/BlackHouseDeveloper/PTDoc/blob/codex/plan-01-session-verification/docs/client-review/source/implementation-plan.md#pr-16)

## Current evidence and changes

Today builds clinician columns from the authorized roster, including clinicians with zero bookings. Week retains all seven days for a selected clinician. A native slot button opens the existing form with the clinician ID, date, and time. Appointment cards follow the display filters. Slot occupancy uses all authorized bookings returned for the window, including bookings hidden by a filter.

The overview supplies the clinic time zone. If learning the zone changes the initial date window, the page fetches that window before displaying its bookings. Display and form values use clinic-local time. The API persists UTC instants and rejects ambiguous or nonexistent clinic times. The patient timeline continues to use the viewer’s local time.

The roster, assignment endpoint, and Settings schedule blocks use the active clinic grant’s PT/PTA role and existing clinical aliases. Active account, clinic, organization, and organization membership checks apply to organization-backed clinics. An administrator with an explicit PT grant in a second clinic can be scheduled there. An organization title or license alone supplies no clinical grant. Revoking a grant removes the clinician from new assignments and preserves the prior booking and its clinician attribution. Full appointment edits validate the assignee again.

The existing Save path enforces visit-type restrictions, configured durations, clinic hours, lunch, schedule blocks, buffers, conflicts, and authorized overlap. Cancel returns keyboard focus to the originating slot. A successful slot booking returns focus to its card, with the schedule region available if filters hide the card.

## Dependencies, blockers and owners

The required integration foundations are on the base branch. Product acceptance of off-duty visibility and default-view examples remains with the client.

## Decisions and options

Existing view defaults and visibility permissions apply. An explicit active clinic grant determines eligibility in the selected clinic. The database schema and historical assignments require no migration.

## Development specification

### User Problem

Empty schedules hide useful clinician columns and users cannot create a prefilled appointment from a blank slot.

### Confirmed Requirement

Admin Today shows clinician columns, Week can focus a clinician, empty slots remain usable, and selecting a slot prepopulates clinician/date/time. Schedulable clinicians are PT/PTA. Horizontal scrolling was accepted.

### Expected Behavior

Eligible clinicians are shown independently of bookings, empty slots launch the appointment form and UI/API agree on eligible assignees.

### Scope

Empty-grid population, accessible slot action, prefill and server-enforced role filtering.

### Out of Scope

Schedule faxing, drag-and-drop, availability optimization, or assuming every administrator is a treating clinician.

### Implementation Guidance

**Technical Recommendation:** derive columns from authorized clinic roster and schedule rules, not appointment keys. Use clinic time-zone conversion and existing appointment validation. Permit an admin who also has an eligible clinical role only under the approved role matrix.

### Data and Migration Considerations

No bulk reassignment of old appointments. Historical appointments with now-ineligible assignees remain readable; future edits follow an explicit compatibility rule.

### Security and Privacy Considerations

**Technical Recommendation:** reject ineligible/cross-clinic clinician IDs at API boundaries; UI filtering alone is insufficient.

### Acceptance Criteria

- [x] **AC1:** Given a day with no bookings and eligible clinicians, when Admin opens Today, then usable clinician/time columns are visible.
- [x] **AC2:** Given an empty slot, when activated by click or keyboard, then the form has the slot’s clinician/date/time and allows completion.
- [x] **AC3:** Given Week view, when an individual clinician is selected, then that clinician’s schedule appears without requiring a pre-existing booking.
- [x] **AC4:** Given an admin-only or other-clinic assignee, when submitting directly to the API, then creation is rejected.
- [x] **AC5:** Given a daylight-saving boundary, when selecting a slot, then the saved instant and displayed clinic time agree.

### Rollout and Regression Risks

The revocation regression checks historical attribution and eligibility separately. The second-clinic grant regression checks users whose home and selected clinic roles differ.

## Verification performed

### Current-main verification

| Check | Result |
| --- | --- |
| Release build | SDK 8.0.417, workflow test project and its API, Web and shared UI dependencies. Zero warnings and zero errors. |
| Focused Release tests | 435 passed, zero failed or skipped. |
| Release CoreCi | 2958 passed, zero failed or skipped. |
| Project formatting | `dotnet format --verify-no-changes --verbosity diagnostic` passed on Core, Application, Infrastructure, API, shared UI, MAUI and Tests. |
| Native compilation | Release `-t:Compile` passed for Android, iOS and Mac Catalyst. Packaging, installation and native interaction were outside this pass. |
| Time-zone transitions | HTTP/SQLite regressions cover the March gap and November fold in New York, including valid 10 AM clinic bookings stored at 14:00 and 15:00 UTC respectively. A fixed UTC clock exercises a Los Angeles Saturday on a host already on Sunday. |
| Synthetic Chrome | Development null email and SMS senders, disposable SQLite, UTC hosts, Tokyo browser, Los Angeles clinic. Empty Today and seven-day Week showed eligible clinicians. Enter and Space prefilled the selected ID, date and time. A configured block rejected Save with zero rows created. Two bookings on December 7 at 9 AM and 11 AM persisted at 17:00 and 19:00 UTC and reloaded into the correct slots. |
| Keyboard and responsive layout | The form focused invalid input. Cancel restored the slot and Save focused the new card on repeated opens. The page widths were 390, 768 and 1440 px. The schedule viewport scrolled independently at all three widths. |

The focused filter includes appointment, scheduling, schedule-block, authorization, RBAC, and tenancy tests. CoreCi used the workflow’s serialized xUnit collection setting. In the first focused run, two visit-type fixture cases lacked a roster and two DST cases attempted to insert a second Sunday-hours row. The fixtures now use an eligible clinician and the clinic’s existing Settings row. The synthetic browser pass also identified and verified the slot focus correction.

### Review against published head `a2ab4c5f`

| Review finding | Classification and disposition |
| --- | --- |
| [Clinic week on first load](https://github.com/BlackHouseDeveloper/PTDoc/pull/172#discussion_r4377169069) | Outdated and resolved. The page refetches when the clinic date changes the initial window. `InitialWeek_RefetchesBookingsWhenClinicIsStillOnSaturday` passed on the published revision and checks the Monday card and its disabled creation slot. |
| [Filtered booking occupancy](https://github.com/BlackHouseDeveloper/PTDoc/pull/172#discussion_r4377169119) | Outdated and resolved. The scheduler receives the full authorized booking list for occupancy and the filtered list for cards. `FilteredBooking_StillOccupiesItsCliniciansSlot` passed on the published revision and checks both the occupied 9 AM slot and the free 10 AM slot. |
| [DST end time and card height](https://github.com/BlackHouseDeveloper/PTDoc/pull/172#discussion_r4850924356) | Valid on the published revision. The API returns both UTC endpoints. The fix converts the end instant for both the card-click and route detail paths, keeps elapsed duration for the visit, and uses clinic-clock endpoints for card height. The single-row repeated hour uses a minimum-height marker when its visual span collapses. |
| [October summary](https://github.com/BlackHouseDeveloper/PTDoc/pull/172#pullrequestreview-5651880972) and [December summary](https://github.com/BlackHouseDeveloper/PTDoc/pull/172#pullrequestreview-6253328170) | Duplicate references to the inline findings. The two remaining review submissions have empty bodies. The accessible reviews, discussions and two Copilot job logs exposed no additional suppressed or Previously missed finding. |

The DST fix adds three scheduler cases and two route-detail cases. On December 9, the maintainer confirmed the build and tests passed for this change. The earlier test counts above apply to `a2ab4c5f`.

### Historical verification

The October PR head `32b8aca1` recorded 170 focused tests, a 72-test component subset, scoped whitespace checks, and an earlier synthetic browser pass. Those counts describe the original branch before the membership and patient-entry changes landed on main.

## Remaining acceptance work

Native device interaction, screen-reader acceptance, and client sign-off remain open. Off-duty visibility and default-view changes require a separate product decision.

## Publication and merge boundary

PR #172 is for review. Deployment and merge are separate release actions.
