# Receipt edit authorization

## ADR-011 — Non-inventory sample correction

Wes Cusick explicitly authorized implementation and PR creation on 2026-12-16
in “Implement a dedicated audited correction workflow for non-inventory Lot
Samples and Door Samples” (request c5248d60-7546-404d-b569-5083f5b60b8d).
Effective on approved main only. No merge, deployment or data repair authorized.

Previously ADR-008 required Admin and rejected combined correction classes.
For a saved non-transfer Lot or Door Sample, permit the existing receipt-edit
grant with Receipts visibility or Receipts Admin, within the user's facility.
The shared numeric Edit/Create level on Receipts alone cannot distinguish these
permissions. A Create-only or View-only role does not qualify. WP covers WP/DH,
EBS covers EBS, Shared covers both and unassigned users have no facility.
Keep the warehouse fixed. The correctable room must belong to that warehouse.

One reasoned Save may change reviewed grower/lot, variety and production type
as one profile, room and represented count together. Lock and recheck persisted
eligibility, original version and physical links. Preserve the receipt reference,
sample IDs, observations, supporting files, original audit rows and sent reports.
Use the existing audit log for the correction and actor-bound retry intent.
Live reporting resolves the same observations from the updated receipt. Preserve
the original weighting rules and never treat a sample as a physical receipt.
Keep all Truck and transfer safeguards and never convert types. API metadata
and inventory override commands are not alternate sample correction routes.

After the first ADR-010 reconciliation, PostgreSQL checks every receipt write.
The web application identifies compatible non-posting saves only within the
transaction for a new sample, an unmatched transfer receipt with its variety
lines, or one verified sample correction with its audit. The canonical command
guard remains active. Other receipt or ledger changes cannot share that save.
The migration-backed Lot and Door tests hold physical stock, exercise these
writes, verify older writers remain blocked, then place the held stock.

No schema migration, backfill or message delivery. Rolling back the application
restores the prior access restriction and leaves corrected data and audits intact.
A reversal of a legitimate edit requires another reviewed correction.

## Admin receipt editing — ADR-008 adoption record

Status: owner-approved policy instruction implemented and human-reviewed in PR #282;
not effective on main until normal merge. Release is not authorized.

Owner: Wes. Reference: “PR #282 — Complete the Existing Admin Receipt Editing
Workflow”, CHANGES REQUESTED on b0aec08d3eb280f34d3d4d0b873c5357e6b1b63f,
2026-10-14 America/Los_Angeles, conversation
01a117ce-8381-7602-b396-3c44cc35402e. The instruction explicitly requires
“Use the established Receipts Admin permission for editing existing receipts”
and “Admins may initiate corrections without arbitrary age restrictions.”
This records the actual owner instruction, not another reviewer or a GitHub approval.

Previous policy/behavior: receiver Create permission could correct receipt counts;
Web metadata editing accepted receiving permission; the API metadata route accepted
receiving permission and imposed a same-day restriction. Identity/location corrections
required Admin. Separate review/apply controls and generic metadata reasons remained.

New policy: all existing receipt metadata, quantity, identity and location edits
require live Receipts Admin and an operator-entered reason. Age alone is not a block.
Use one Save on the existing Edit page. Compare with saved authority and dispatch
one established atomic operation. Metadata fields may share a metadata command;
structured identity fields may share an identity command. Cross-kind changes need
a future reviewed composite command, not sequential independent commits.

Affected adapters: Web Edit and compatibility AdminInventoryOverride POST, the
Dashboard metadata adapter, ReceiptInventoryOverrideService, API PUT
`/api/receipts/{id}/same-day-fields`, and canonical existing-receipt commands.
The persisted permission levels are None/View/Create/Admin; `PageAccessLevel.Edit`
is an alias of Create. The legacy receipt-edit area alone does not grant Receipts
Admin. Tests cover both Create and legacy Edit-only configurations.

The API route name and journal's `SameDayOnly` field remain for wire/replay
compatibility; their former age restriction is superseded. The field still selects
the API's existing QC review behavior on name changes. Repository search found no
station/WinForms callers of this PUT route; external Create/Edit-only clients must
use an authorized Admin session. Creation, QC sampling, receiving treatment and
dedicated transfer acknowledgement/placement permissions remain separate.

History/migration/rollback: no schema migration or production data conversion.
No history is rewritten by adoption. Unchanged displayed minute values retain the
saved precise timestamp. Date edits that cross opening inventory or relevant
treatment applications require explicit evidence review. Rollback to the prior
application would restore the previous permissive permission policy; release must
review that limitation and the existing compensation-aware rollback requirement.
Database restore over newer business activity is never an application rollback.

Safeguards: exact receipt ancestry where required, quantity/custody conservation,
point-in-time treatment, seals, required proof, antiforgery, operation keys,
concurrency, canonical writer fencing, strict readiness and all OPS-001 release
gates remain. A rejected save retains submitted values and reviewed tokens.

Validation ownership: REC-001 traceability names the PostgreSQL HTTP and permission
contracts. The #282 investigation report records actual outcomes and remaining
integration results. PR #283 resolved the formerly documented identity limitations;
its exact ownership and restoration assertions remain mandatory on the combined
branch. Passing tests do not approve merge, deployment or a repair.

Continuation: owner Wes, “PR #282 — Integrate PR #283 and Finish Admin Receipt
Editing”, 2026-10-15, same conversation, explicitly authorizes integration of main
`ea307b168e563d432dd4f513da6c06f4e5e54d5e`, scoped validation, commit/push to #282
and preparation for final human review. It does not authorize merge, deployment,
production correction or adoption of 1.2.0 on main.

Isolated rehearsal: on 2026-10-15 the owner explicitly replied "Approve isolated
local restore" for already-local backup #203 in a disposable Docker PostgreSQL
database, with no network access, published ports, production credentials or
production connection, followed by deletion. This clarified local test-data
authorization after automatic approval review rejected the attachment evidence;
it did not add production or release authority. The integration report and its
rehearsal evidence record forward/rollback validation and verified cleanup.

Final human review: owner Wes, "PR #282 — Final Review Approved / Production
Release Preparation", 2026-10-15, same conversation, reviewed head
`8aa4231a675d746f055a3200b7a284fa3957d5c0`. The owner reports no blocking
application defect and authorizes preparation, a factual REC-002 status update,
final-head checks and read-only live preflight. This is explicitly **not** merge,
deployment, correction or reconstruction authorization. The
[preparation report](../investigations/pr282-release-preparation-2026-10-15.md)
records the evidence-only continuation and operational rollback limitations.
