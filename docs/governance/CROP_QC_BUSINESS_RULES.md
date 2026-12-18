# Crop QC business rules

Specification version: **1.8.0**. ADR-014 records the December 18, 2026 owner approval for chronological accounting revisions and pending production. ADR-013 adds the owner-approved exception policy of December 17, 2026. ADR-012 records Wes Cusick’s December 16, 2026 approval of effective-time Actual Run LIFO, manual override and preservation of committed allocations and methods. ADR-011 records the owner-approved non-inventory sample exception of 2026-12-16. ADR-010 records the approved sealed-room accounting exception for already-held inventory. See the [historical reconciliation record](../inventory-architecture/historical-receipt-room-reconciliation.md). ADR-009 records Wes's explicit owner-approved direct transfer and unverified source-assignment policy of 2026-11-05. The Actual Run change takes effect on adoption on main. Preparation alone authorizes no release or inventory repair. ADR-008 continues outside the limited ADR-011 exception. ADR-007 release safeguards remain unchanged. See the [direct-transfer approval and implementation record](../inventory-architecture/direct-location-transfers.md) and [release approval record](RELEASE_AUTHORIZATION.md). Changes follow [the change procedure](CHANGE_PROCEDURE.md). [Traceability](traceability.json) records implementation, executable evidence and gaps, not universal certification.

This is the single normative business-rule catalog. Existing inventory phase documents remain detailed technical contracts and historical evidence, not competing business-policy owners. Their dated implementation/release status is not current production status. A more specific compatible constraint still applies; contradictions require resolution, not a silent override.

**Business rules define the system. Authoritative transactions establish physical truth. Code implements those rules. Tests verify the implementation. Historical projections never redefine authoritative inventory.**

See the [source inventory and precedence](README.md) and [decision register](ARCHITECTURAL_DECISIONS.md).

## INV-001 — Inventory origin

Every physical bin entering tracked inventory needs a recorded, authorized inventory-origin operation: an authoritative receipt or explicitly supported opening balance/addition. A transferred bin retains its prior physical origin; transfer custody proves its location and does not originate more stock. Projections cannot originate stock. Supported manual additions must record their authorized quantity and unknown provenance/treatment where applicable, never invent a receipt.

## INV-002 — Authoritative containers and custody

Ledger, committed transaction and custody evidence determine quantity and location. Account for each quantity exactly once across room-held, in-transit, receipt-held, unresolved, consumed or explicitly disposed states. A transfer evidence receipt is not a second ReceiptAdd. Room deductions into outside/processor/inter-crew custody are not automatically physical disappearance.

For new direct transfers, confirmation atomically assigns custody to the destination;
no transit, acknowledgement or receiving step intervenes. A missing-quantity
correction defaults custody back to the original source even without independent
confirmation of physical presence. Record that as an **unverified assignment**,
separately from the actual evidence and any later physical verification. Assignment
does not assert a physical count, invent receipt ancestry, or originate stock.
Retain the original uncertainty when a later verified movement/correction resolves
the assignment; never rewrite the earlier record as verified.

## INV-003 — Physical conservation

Debits reconcile to credits, held/transit quantities, or legitimate recorded exits. Corrections need authoritative compensating evidence. No invented bins, silent loss, duplicate deduction or unexplained negative availability. Preserve a negative legacy balance as a blocked diagnostic, not a clamped or invented physical zero. Receiving reconciliation is per current-crop active non-test Truck receipt; opposite discrepancies cannot cancel into PASS. See the detailed [accounting procedure](../receipt-inventory-conservation-gates.md).

## INV-004 — Derived projections

Room projections and treatment segments represent authoritative inventory; they are not independent physical sources. Excess/stale projections never increase available stock. Reconstruct only from proven recorded events, retaining supersession evidence. Never edit authoritative quantities to fit a projection. Read paths cannot normalize or grant repair authorization.

## INV-005 — Recorded replay

Begin investigations with authoritative system transactions. Reconstruct complete recorded receipts, transfers, corrections, reversals, packing and losses before suggesting physical counts or outside paperwork. Preserve recorded/commit chronology separately from effective business time. Neither a correction reason nor a receipt label substitutes for transaction evidence. Revised receipt metadata alone is not the original arrival. When proof is insufficient, identify the exact missing or contradictory event and affected operation; a technical replay limitation does not change policy.

## INV-006 — Shared pools versus receipt ancestry

Proven shared quantity does not imply exact surviving receipt ancestry. Preserve both confidence levels. Do not invent receipt allocations or reject a valid shared-pool operation solely for unavailable exact ancestry. Receipt-scoped operations still require exact provenance; treatment-specific operations require their treatment proof. Name the unsupported operation and missing evidence, not the entire quantity as unknown.

## TRT-001 — Point-in-time treatment

Only fruit present at the recorded application is treated. Treatment does not linger in rooms; later arrivals and newly added correction bins do not inherit it. History follows the affected allocation. Unknown never silently becomes untreated.

## TRT-002 — Treatment conservation

Splits, merges, moves, custody changes, corrections and consumption preserve applicable application/movement lineage. No treatment leaks between unrelated branches. Balanced quantities alone do not prove treatment membership. Reversal preserves original application/source/movement evidence.

### Actual Run packing allocation (ADR-012, amended by ADR-014)

Previously operators supplied individual treatment quantities. For a supported room, crop, grower lot, variety and production identity, accept one whole-bin total. Default to Last In, First Out (LIFO) by supported physical placement into that room. A transfer uses its destination arrival. Preserve distinct arrivals, including those of the same treatment. Applications, metadata edits, recording time and subsequent reversals never establish a new physical arrival. Keep the effective run time separate from the entry time.

Show eligible, requested, proposed and remaining quantities. Allow a known manual split within proven groups only. For exact physical ties use the accounting order in ADR-014. Where that order remains indeterminate, require a supported split or retain unresolved demand. A full tier can be taken without choosing among its members. Neither mode can fill a gap in quantity, identity, custody or treatment proof. Independently validate all groups, limits, total and freshness in the authoritative transaction. Commit the complete run, movements, mode, accounting portions, revision and audit together. Reverse the exact recorded allocation once before revising. Label accounting allocations separately from verified physical observations. Preserve earlier explicit selections and their evidence.

Wes Cusick approved two additional decisions in the December 16, 2026 PR #296 continuation, sections 1–2. Previously allocation could use present stock and an edit could infer Manual from a mixed row. Both modes must use physical room eligibility, placement order and treatment **at effective packing time**, including supported late-recorded placements. Refresh the preview on time changes. Independently check the full recorded custody and surviving quantities. A later commitment or application that conflicts with the proposed portions requires event-specific reconciliation. Never silently substitute an older tier, inherit a later application, spend historical stock twice or overwrite a subsequent transaction. ADR-014 permits linked accounting compensation.

On an unrelated edit retain the exact allocation and its established method. Recalculate Automatic on quantity, source or effective time changes. Keep Manual quantities until deliberately revised and require the new total to reconcile against eligible groups. Audit intentional method changes even at identical quantities, with prior and revised evidence, actor and reason. Leave an undocumented historical method unknown. A linked reversal restores the committed portions once, without rerunning LIFO.

### Chronological accounting and pending production (ADR-014)

**Delivery status.** Stage A implements supported automatic packing, including recalculation after administrative cancellation and correction of either source or time. Transfers remain protected pending affirmative method evidence and revision support. The approved pending, partial, completion and delivery behavior below belongs to later stages. No release or activation is implied.

Wes Cusick approved “Backdated Actual Runs, automatic accounting reconciliation and pending production management” on December 18, 2026, sections 1–20. Previously any later conflict blocked the whole save and a partial mixed-treatment tie required a known manual split. Accept legitimate production in any entry order. Preserve physical and recorded chronology. At identical supported physical placement instants use lowest receipt ID first, or lowest original placement ledger ID when receipt IDs are unavailable. Apply across known treatment groups without merging application histories. No fabricated arrival, receipt assignment or assertion of physical picking order. Preserve shared stock with unresolved ancestry and raise a nonblocking exception. Unknown treatment or unresolved ordering cannot authorize a debit.

Recompute dependent Automatic packing and transfer accounting in physical order around protected commitments. Preserve original and revised allocations, explicit predecessor, method, date, actor, quantity, audit and frozen reporting. Never override Manual, unknown historical methods, actual transfers, destination custody, treatment membership, receipts, losses or corrections. Validate the full dependency set, conserve each quantity and treatment, commit atomically under concurrency control and deduplicate by intent. Show the changes and queue owner notification. This specific accounting authority amends ADR-012 and is separate from ADR-013 derived repair.

Persist authorized reported production, fully deduct each supported lot and retain unresolved lots without deduction, reservation or new stock. Reject invalid or unauthorized submissions. Show reported, deducted and outstanding totals consistently across history, reporting, exports and operational demand warnings. Preserve previous snapshots. Existing facility-scoped entry permission allows pending review, edits, resolution and cancellation with a reason. Version and audit changes. Completed lots retain administrator protections.

After relevant evidence changes revalidate pending lines in effective order against their original time. Complete only supported outstanding quantities exactly once with independent verification, parent status, exception resolution and deduplicated notices to Wes and the original operator. This durable intent is distinct from retrying a failed submission. Preserve unresolved records until verified completion or authorized cancellation. Do not infer activation, deployment or delivery approval. See [boundaries and evidence](../inventory-architecture/chronological-accounting.md).

## REC-001 — Receipt correction history

Corrections, voids and reversals preserve original evidence, actors and timestamps through authorized audited operations. Quantity changes use the established correction mechanism, not ordinary metadata edits; no metadata-only correction while current relevant custody remains without proof. Corrections must not attach historical treatment to new bins. Except for the following ADR-011 sample correction, existing receipt edits (metadata, quantity, identity and location) require the established Receipts Admin permission, regardless of receipt age, and an operator-entered reason. Create-only and Edit-only permission is insufficient. The existing Edit page offers one Save action dispatched to established audited commands; unsupported combinations fail before any write. Creation, QC sampling, receiving treatment and dedicated custody acknowledgements keep their existing permissions. A date correction must preserve opening-balance eligibility and point-in-time treatment evidence. This permission policy supersedes the earlier receiver quantity-correction exception; see ADR-008.

ADR-011 permits Receipts Edit or Admin within authorized facility scope to correct an existing, server-verified, non-inventory Lot Sample or Door Sample. Require one operator reason, one atomic Save, a reviewed version and retry protection. Grower and grower lot, active variety/production profile, room within the same facility and represented bin count may change together. Reject conflicting physical origin or custody and any conversion. Preserve receipt reference, sample ownership, measurements, media, documents, original audits and historical email snapshots. Record structured before/after evidence, actor and time. Refresh live QC associations exactly once under the corrected identity. Do not resend communications. Represented bins describe the sample only and never affect physical inventory, treatment, custody or weighting. See [the approval record](RECEIPT_EDIT_AUTHORIZATION.md).

## REC-002 — Partial receipt custody

Dispatched, acknowledged, held, placed and unresolved quantities stay distinct. A 50-bin load acknowledged as 49 retains one unresolved bin. No manufactured stock, discarded shortage or falsely completed reconciliation. Compensation changes the recorded custody state, not an assumed physical return. **Implementation status: PR #271 merged into approved main as `3002d0774f52ee5e94aaef81dbd0d62c6bed335b` on 2026-10-14 and was deployed. Main includes partial acknowledgements, held custody, placement, reversals and compensation-aware writer safeguards.**

## MOV-001 — Transfer integrity

Direct transfers may occur between any valid Crop QC rooms, including across
facilities and companies. Separate Outside Warehouse custody retains the existing
outside-packing workflow, as clarified by the owner. Operators select source,
destination, inventory and whole-bin
quantities, then confirm immediate atomic completion. The committed transfer,
paired quantity effects and applicable treatment movements replace mandatory
separate Truck Receipt reconciliation for these new transfers. Preserve identity,
shared quantity, source/destination custody, actor/time and correction links.
Standard operator commands use whole bins; underlying allocation segmentation
preserves treatment history. No partial historical quantity is rounded away.

Corrections append audited compensating transactions with reason, actual evidence,
affected quantity and physical-verification state. Preserve original transfers,
conservation and treatment applicability. Default missing quantities to the original
source as an unverified assignment under INV-002; later evidence may relocate them.
Transfers and corrections never create bins or fabricate receipt ownership.
Retries bind the complete intent, conflicting keys fail, and concurrent operations
commit a valid serial order or roll back. Internal movement nets to zero globally.

Historical dispatch/receiving/Truck Receipt rules continue to describe their
original transactions. Convert only evidence-supported outstanding quantities
through an audited, idempotent operation with original references. Exclude already
placed quantities, preserve partial custody and leave unsupported quantities
unresolved. Deployment/startup never performs conversion. This supersedes the
previous blanket route restriction and required new cross-company dispatch/Truck
Receipt workflow, not historical records or unrelated operation checks.

## ROOM-001 — Consistent room eligibility

Valid fruit can enter eligible open rooms under the same supported evidence/eligibility contract. Enforce actual permission, facility, seal and operation constraints. An unrelated historical projection defect must not arbitrarily block a valid operation whose required authority/treatment evidence is sufficient. This does not waive strict release readiness or authorize bypassing an unresolved operation-specific proof.

Audited receipt identity correction of already-held fruit and evidence-backed
reconciliation of an earlier misposted quantity reduction may update accounting
in an active sealed room. These operations do not assert physical movement.
Physical room moves and new placements still require eligible unsealed rooms.
Origin, treatment, conservation, administrator, reason and audit requirements
remain in force. See ADR-010 and its explicit owner approval.

## AUD-001 — Historical evidence

Retain original receipts, transfers, ledger entries, treatment applications, corrections, movement links, actors, timestamps and audits. Use documented compensation or audited supersession, not erasure to make balances appear correct. Preserve immutable source evidence and record new before/after effects atomically with the operation. Separately authorized retention/purge procedures are not ordinary corrections.

## OPS-001 — Production safety

Authorization defines scope, never a waiver of verified backup, strict readiness, schema/rollback safeguards, canonical writer guards or immutable evidence. No unauthorized repair or synthetic production mutation. Execute the existing [release standard](../overnight-release-standard.md) and root backup procedure. After custody/schema use, rollback must be compatible with committed data, including compensation-aware readers/writers where required; preserving columns alone is insufficient. Do not restore old backups over newer business activity. A green CI check is not release approval.

## QC-001 — QC sampling

Preserve partial fruit saves and all supported fruit counts, including 10/25/50-fruit workflows. QC observation does not create physical inventory. Receipt-backed QC follows supported canonical fruit identity without recreation; preserve sample ownership and original readings. Do not invent readiness or email requirements for optional photos.

## FIELD-001 — Field Sample separation

Field Samples are receiptless preharvest observations, not Receiving inventory, Bins Run, room-card stock or Receiving email. Preserve dedicated list/create/edit/detail workflows, orchard/grower and canonical block, 30-day same-block size/starch/weight/pressure trends, partial supported fruit counts, manual entry, browser scale and station FTA pressure capture, and confirmation of suggested fuzzy matches. Reuse existing photo storage/audit patterns.

## DEV-001 — Station and device boundaries

Preserve verified station credentials, enrollment, pressure-only writes, unit conversion, FTA/scale protocols and installer/config separation. A station reading must not overwrite unrelated fruit/pressure fields. Secrets never enter installers, logs or source. Hardware behavior requires actual onsite proof, not a mock test claim. See [FTA contract](../qc-station-fta.md); its original POC status is historical.

## SYNC-001 — Stale-write and retry safety

Browser/device retries and failures retain entered readings and reject stale overwrites of newer readings. Persist originating station where supported. The [offline design](../offline-sync-design.md) is future work, not evidence of a deployed durable offline queue: pending offline work must not be erased before acknowledged sync if that design is implemented. Never sync test data into production.

## PHOTO-001 — Storage and backup history

Use existing file-storage abstraction and stable metadata references; do not introduce a parallel storage implementation. Preserve approved original/presentation/deletion/audit behavior. The [active-photo backup contract](../active-photo-backup-contract.md) freezes active remote references while retaining deleted database history; a missing required active object fails verification. Do not restore removed blobs to satisfy obsolete manifest assumptions.

## EXC-001 — Detection, authorized resolution and independent verification

Apply across operational, reporting and platform workflows. Keep evidence checks consistent between selection and final validation. Revalidate in the transaction. Keep independently supported stock visible and usable. Distinguish missing proof from a physical loss, operator error or concurrent change. Explanations must identify impact, evidence, affected quantities and the permitted next step. Failed commands must retain their outcome. Persist eligible discoveries independently, grouped only by proven cause with unique observations, facility-scoped links and permanent event history. Replays, overlapping instances and restarts must not duplicate work.

ADR-014 separately authorizes chronological accounting revisions and completion of durable authorized demand. Neither permits a general automatic correction of physical evidence. Automatic repair is limited to individually approved, deterministic **derived** discrepancies proven by current authoritative evidence. Revalidate under concurrency control, apply atomically, audit actor, reason and before/after evidence, independently verify all effects including conservation and treatment, and notify. No changes to authoritative quantity, physical custody, receipt ancestry, treatment history, sample status or permissions. No fabricated revisions, historical rewrites, inferred treatment or suppressed readiness failures. A missing authoritative link is not derived. Physical corrections still require the existing authorization and production gates. Retry the original operation at most once after verified success, known prior outcome and complete validation of unchanged intent and idempotency. Preserve entered work and require review for material changes.

Enforce existing server-side workflow and facility permissions on every parent, link, count, action and deep link. Use established owner visibility. Authorized correction, assignment, comment and escalation confer no additional rights. Verify all affected records before closure. Scoped administrators may dismiss false positives only with actor, time, explanation and retained evidence. Reassess changed evidence. Dismissal never alters eligibility.

Default to a comprehensive 03:00 Pacific scan and a 05:00 Pacific daily report, configurable in Admin. Record missed, partial and failed scans separately from completed scans with or without open cases. Always report. Count distinct operator submissions by workflow and validation category over a rolling 24 hours, initially three per user or five overall, configurable. Isolated mistakes stay inline. Initial authorized activation is restart-safe and sends one consolidated report in place of individual messages for that scan alone. Thereafter notify once per new parent, each verified repair and escalation. Route only to Wes initially. Deduplicate delivery and isolate delivery failures. Require independent outage detection and tested independent email at zero additional recurring cost. No SMS activation.

See the [implementation sequence and acceptance gates](../inventory-architecture/exception-management.md). Development approval does not activate monitoring, notifications, repair, deployment or production reconciliation.

## GOV-001 — Rule ownership and verification

Every task identifies relevant rules, evidence, tests, gaps and production implications. Ordinary task instructions do not authorize changing foundational inventory, custody, treatment, conservation or audit invariants. Genuine policy changes require explicit documented business-owner approval of the previous/new rule and affected workflows, with identity, reference/date and versioned decisions/tests. Task-level workflow exceptions never silently waive these rules or production safeguards. Structural checks are not runtime proof; concurrency requires real independent PostgreSQL sessions. Test the affected blast radius under [change-scoped testing](../change-scoped-testing-standard.md), not unrelated domains. No test omission, early return, skip or historical run may be reported as executed current coverage.

GitHub's approved main is the shared knowledge authority. Every clone fetches and compares it before relying on local instructions. Identify repository, branch, local/fetched commits and specification version; report discrepancies and integrate safely. Never let local/global configuration or prior conversations silently supersede these rules. See [Windows synchronization](WINDOWS_SETUP.md).

Under ADR-007, explicit project-owner authorization to release an identified PR
is the normal human approval authority for its complete merge-and-release
lifecycle. An original owner instruction in the task is sufficient; the executing
agent records its source, identity, date, scope, exclusions and reviewed head
without requiring the owner to repeat approval in GitHub or another interface.
Merge-only authority remains narrower. Independent technical verification is
mandatory; a second human or code-owner sign-off is not the normal prerequisite.
An explicit additional review condition or effective repository protection must
still be satisfied and may not be bypassed. CI validates evidence structure, not
owner identity or permission. Technical safeguards in OPS-001 and all inventory,
custody, treatment and historical-audit rules remain mandatory regardless of
authorization. See [release authority](RELEASE_AUTHORIZATION.md) for scope changes,
revocation, recording, exclusions and adoption of this proposal.

### Foundational requirement index

These 27 stable requirement numbers preserve the owner's complete approved intent.
Rule IDs above are the canonical references used in code, decisions and tests.
The [test matrix](traceability.json) maps each rule to exact tests and explicit gaps;
this index does not imply every implementation path already satisfies the policy.

| Requirement | Established behavior | Rule IDs |
|---|---|---|
| 1 | Every physical bin originates through an authorized recorded inventory-origin operation. | INV-001 |
| 2 | Transfers move existing bins and do not create inventory. | MOV-001, INV-001 |
| 3 | Authoritative transactions, ledgers and custody records establish actual inventory. | INV-002 |
| 4 | Every bin must have defensible custody. | INV-002 |
| 5 | Inventory cannot be duplicated or silently lost. | INV-003 |
| 6 | Room inventory projections are derived from authoritative evidence. | INV-004 |
| 7 | Reconstruct incorrect projections instead of changing authoritative inventory to match. | INV-004 |
| 8 | Exact receipt ancestry and authoritative physical quantity are separate concepts. | INV-006 |
| 9 | Preserve ambiguous exact ancestry when shared inventory is proven. | INV-006 |
| 10 | Do not fabricate receipt allocations. | INV-006 |
| 11 | Do not unnecessarily block an otherwise proven shared pool. | INV-006, ROOM-001 |
| 12 | Operations genuinely requiring exact provenance must prove it. | INV-006 |
| 13 | Treatments apply only to fruit physically present at treatment time. | TRT-001 |
| 14 | Treatments do not linger in rooms. | TRT-001 |
| 15 | Later arrivals do not inherit earlier treatments. | TRT-001 |
| 16 | Treatment history follows affected fruit through movements. | TRT-002 |
| 17 | Unknown treatment history must not automatically become untreated. | TRT-001 |
| 18 | Receipt corrections preserve original records and audit history. | REC-001, AUD-001 |
| 19 | Corrections reconcile through authorized inventory operations. | REC-001, INV-003 |
| 20 | Partial receipts preserve acknowledged, placed and unresolved quantities. | REC-002 |
| 21 | Unresolved bins cannot be silently discarded or manufactured. | REC-002, INV-003 |
| 22 | Reversals and compensations preserve current custody and historical evidence. | REC-001, REC-002, AUD-001 |
| 23 | Begin investigations with authoritative system transactions. | INV-005 |
| 24 | Reconstruct complete recorded histories before suggesting counts or outside paperwork. | INV-005 |
| 25 | Distinguish quantity proof from exact receipt provenance. | INV-006 |
| 26 | Identify the exact missing or contradictory event when evidence is insufficient. | INV-005 |
| 27 | Historical projections never override authoritative physical inventory. | INV-004 |
