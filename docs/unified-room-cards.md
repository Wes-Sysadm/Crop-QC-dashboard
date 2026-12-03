# Unified room cards and refresh stability

Owner-requested UI consolidation, 2026-12-03. Canonical specification 1.3.0 is
unchanged. Dashboard (`/`) and Rooms (`/Rooms`) remain separate routes with one
room listing implementation; unrelated Dashboard sections remain intact.

## Shared read and presentation

`DashboardDataService.LoadRoomListingAsync` loads the existing authoritative
Dashboard inventory snapshots, room summaries and batched QC profiles once per
request. Home reuses those snapshots for its other totals. Both routes now use
the established Dashboard attention order and default to `WithFruit`. Explicit
`Empty` and `All` filters use the same reader, without the previous alternate
Rooms summary path. No additional per-room or per-grower query was introduced.

`_RoomFilters`, `_RoomCards` and `_RoomCard` are shared Razor partials. They own
facility/EBS-location/canonical-variety/status filters, facility/location groups,
complete variety composition, QC indicators, expandable profiles, exports and
operational links. Mixed rooms are selected as whole rooms; their quantities and
profiles are never trimmed to the selected variety. Unavailable selected varieties
remain visible options. Listing links, navigation, brand link, room detail and
the detail back link preserve applied filters. The detail return destination is
allowlisted to Dashboard or Rooms.

Count Breakdown and individual export retain Rooms View. Aggregate exports retain
both Dashboard View and Rooms View. Treatment and seal controls use the existing
access service and sealing permission, and continue to target existing endpoints.
Scheduled seal edit/cancel remains available. Endpoint authorization is unchanged.

## Reproduced collapse and correction

Before editing, a grower on restored-data room WP-8 was opened in the browser.
It collapsed about 11 seconds later as Last updated changed from 08:20:33 to
08:20:56 Pacific. The room and Current Grower Lots views opt into the layout's
20-second auto-refresh. That handler performed a full `location.reload()` after
saving only scroll position. Native `details` elements were therefore recreated
with their initial open/closed state. There was no partial DOM replacement or
grower-specific collapse timer.

`expansion-state.js` captures marked `details` immediately before the existing
automatic/manual refresh. Stable room IDs and canonical grower grouping keys
identify the sections. Both open and closed states are stored, so manually closed
default-open sections stay closed. Restore consumes the snapshot once, requires
the exact same URL, ignores missing/new sections and restores summary keyboard
focus without moving the scroll position. Ordinary navigation does not capture
state. Navigation-menu disclosures and editable form data are not captured.
Storage failure cannot block refresh. Refresh timing and dirty-form safeguards
remain unchanged, so inventory/QC content continues updating.

## Integrity and validation scope

Applicable rules: INV-001–006, ROOM-001, QC-001, FIELD-001, TRT-001/002, MOV-001,
AUD-001, OPS-001 and GOV-001; decisions ADR-001/002/003/005/006/009. This changes
read/presentation/navigation code only. PR #290 quality algorithms and PR #291
export service, workbook formulas and charts are unchanged. No writer, schema,
migration, receipt ancestry, custody, treatment, QC sample or audit change is made.
The reviewed write-candidate hash records this scoped reader refactor; existing
canonical dispatch and fenced legacy writes remain unchanged.

`UnifiedRoomCardsTests` compares entire models and rendered cards across routes,
tests filter round trips and action permissions, and fingerprints protected
PostgreSQL records before/after reads. Existing quality/export tests retain
quantity, attribution, read-only snapshot and workbook/chart evidence. Navigation
and affected view contracts now reference the shared partials. One obsolete CSS
assertion was narrowed to the organic-stripe declaration because the established
quality chart grid also uses a repeating gradient; CSS behavior was not changed.

`tests/js/expansion-state.test.cjs` executes the actual layout refresh handler with
controlled timers and document replacement. It covers multiple independent groups,
reordered/new groups, manual collapse, focus, changed URLs and unavailable storage.
The required governance job runs it; the required contracts job includes the
PostgreSQL shared-listing tests. Browser verification uses the disposable restored
database with session-level `default_transaction_read_only=on`, disabled email
and backups, and the established isolated local authentication fixture.

Local validation: 116 distinct focused .NET tests, 10 inventory architecture checks,
2 governance architecture checks, 29 Node governance tests and 4 refresh tests
passed. Failed legacy view assertions were updated for the shared partials; the
permission fixture uses the established persisted `Create` level for Edit access.
Both changed service files have current reviewed-source hashes. Solution restore,
build/publish and EF consistency passed; there is no migration.

Restored-data browser verification confirmed identical Dashboard/Rooms cards for
WP/D'Anjou (2,957-bin WP-8 and 436-bin WP-6), complete mixed-room composition,
detail/back filter retention, and the unavailable Autumn Glory selection retained
at DH on both routes. The empty Evans Backside room shows zero bins and no QC data.
Two room growers remained open for 35 seconds across refreshes; two Current Grower
Lots sections remained open for 58 seconds. Manual collapse persisted independently
through subsequent refresh, with Enter/Space keyboard controls and a 390-pixel
mobile viewport without page overflow. Last updated continued advancing.

All six browser downloads (all/filtered/single room from each listing) passed the
existing Open XML validator against the restored authoritative snapshots: worksheet
counts, room bins, size percentages, receiving starch/coverage and native chart
references/caches matched. Each WP-8 workbook retained seven charts. No workbook
implementation changed, and no production connection or mutation was used.

Final formatting, whitespace and CI results are recorded in the PR. Existing
PR #290/#291 evidence remains intact; unrelated application suites and hardware
certification are outside this change. Final review is the next lifecycle stage.
Any later release requires separate owner authorization and the established fresh
backup, production-shaped rehearsal, readiness and independent verification gates.
