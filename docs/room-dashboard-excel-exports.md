# Room dashboard Excel exports

Read-only reporting on canonical specification 1.3.0 and the approved PR #290 room-quality analytics.

## User workflow

These three controls are shared by Dashboard and Rooms. Aggregate exports require
both Dashboard View and Rooms View; individual-room exports require Rooms View,
matching the existing controller policies. [Unified room cards](unified-room-cards.md)
describes the shared presentation; export calculations and workbook generation are unchanged.

- **Export All Rooms** ignores the dashboard filters and uses its active all-room scope, including empty rooms.
- **Export Filtered Rooms** uses the filters actually applied to the page: facility, EBS location, canonical variety and room status. Unsaved selector changes do not change the export link. A mixed room appears once with its full composition. No matches produces a labeled empty workbook.
- **Export This Room** identifies the card's room independently of filters or expansion state. Existing details/summary and navigation remain intact.

Each download has four editable sheets: Room Summary, Grower-Lot Details, Size Distributions and Receiving Starch. All sheets show scope, applied filters, a Pacific/UTC as-of timestamp and the statistical-attribution caveat. Headers are frozen, columns filterable, counts/measurements/percentages/dates are typed Excel values, and absent measurements say `No data`. A valid empty profile says `No sample data` and has no fabricated chart.

Single-room workbooks include native Excel column/bar charts for the aggregate and up to six sampled lots, alongside complete tabular profiles for every current lot. Chart references and caches use the same worksheet percentages; commercial classes remain numerically ordered with the approved zero-count gaps. Wide sheets freeze the first three identity columns. Names are fixed and download filenames are sanitized; user text is literal text, never executable formulas.

## Data and security

`DashboardDataService.RoomExport.cs` reuses the dashboard's authoritative inventory snapshots, room inclusion/order/filter logic, current-lot reader and existing quality loaders. The PR #290 size and receiving-only starch algorithms are unchanged. Quality profiles are fetched once per export batch and shared between room aggregates and lot rows. Existing operational receiving-pressure calculations also supply the lot receiving-pressure column. Other existing lot pressure indicators remain separately labeled.

The export uses a PostgreSQL repeatable-read, read-only MVCC transaction, with no row locks. All room, lot and QC queries share that snapshot. The transaction closes before workbook formatting or download, so concurrent operational commits can proceed. Each request reads fresh data; no browser payload, persisted report, job or cache supplies inventory. Grower labels use an uncached read-only resolution path, avoiding legacy alias seeding during a download. If room and lot quantities disagree, no workbook is issued.

The controller retains existing authorization: Rooms View for detailed room data, plus Dashboard View for all/filtered dashboard exports. No Export Tools Admin permission or new role is introduced. Controls are shown to users with room visibility. Facility scope follows the same existing dashboard readers; filters are not substitutes for authorization. Inactive/missing room IDs return 404. Responses are noncacheable Excel downloads, with bounded operational logging and no database audit/history rewrite, consistent with the existing read-only receiving export pattern.

## Rule assessment and blast radius

Applicable rules: INV-001–006, ROOM-001, QC-001, FIELD-001, TRT-001/002, MOV-001, AUD-001, OPS-001 and GOV-001. Applicable decisions: ADR-001/002/003/005/006/009. Canonical quantities, custody, treatment membership, receipt ancestry, historical sample readings and audits are preserved. No foundational rule change, migration, new inventory authority or command writer is introduced.

Changed area: room dashboard controls, batched report reads, Excel presentation, and the optional reuse of already loaded QC data. The small grower-resolution entrypoint only bypasses seeding/cache for this report; existing callers retain their behavior. Validation covers snapshot consistency under a real concurrent PostgreSQL transfer, current-bin weights, no unintended writes, applied filters, invalid/unauthorized routes, Open XML validation, a standard spreadsheet reader and native chart references. Shared room-quality and adjacent dashboard tests remain in scope; unrelated station, photo, email and operational writer certification is not required.

## Validation and release handoff

`RoomDashboardExportTests` runs in the required room-quality CI step with the existing affected dashboard suites. Synthetic large-history coverage measures export query count, time and workbook bytes with 120 current lots, 600 samples and 30,000 valid size readings. Detailed run results and browser evidence are recorded in the PR.

Local validation on 2026-12-02: all 8 new export tests and 49 affected dashboard tests passed on disposable PostgreSQL, together with 10 inventory architecture checks, 2 governance architecture checks and 29 Node governance tests. Initial failures exposed a font-element ordering defect (corrected) and test-fixture/reader setup issues (corrected); final targeted reruns passed. Solution restore/build, EF pending-model check, scoped formatting and whitespace checks passed. Existing dependency advisories and nullable/analyzer warnings remain; no new package was introduced.

The final synthetic export used 27 database commands: 1,319 ms for reading, 1,575 ms including workbook generation, and 71,502 XLSX bytes. The measured process allocation delta was 181,839,800 bytes (total allocations, not peak retained memory). Other local runs took 1.60–2.34 seconds. These figures do not predict production latency or memory; fresh production-shaped measurement remains a release gate.

Authenticated local browser verification downloaded all-room, applied-filter, single-room and empty-filter workbooks. Corrected download packages passed Open XML validation: two all-scope rooms, one selected mixed room with all three lots, and three editable charts in its single-room file. ExcelDataReader opened generated workbooks. Card expansion/collapse and room navigation remained functional; a 390-pixel viewport kept export and navigation buttons usable. Only synthetic data and the approved isolated local session fixture were used.

This development request authorizes one PR only. Nothing may be merged, deployed or changed in production at this stage. During an authorized release, freeze the reviewed candidate and perform the established fresh production-shaped rehearsal, including export timing and memory on realistic history, workbook opening and affected browser downloads. Preserve the verified predeployment backup, readiness, protected history, rollback and independent live verification gates. PR #290's slower all-facilities page remains a measured observation; this feature is not a general dashboard optimization project.
