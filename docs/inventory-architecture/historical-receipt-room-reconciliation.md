# Historical receipt identity and room reconciliation

## Authority and scope

Owner: Wes. Request: “Crop QC Dashboard — Historical Receipt Identity and Room
Reconciliation”, attachment `5addd0ed-1a70-420d-b4e9-9380b4b87653`, December 4,
2026 (America/Los_Angeles). Development and one PR only. No merge, deployment,
automatic conversion or production inventory repair is authorized.

Applicable rules: INV-001–006, TRT-001/002, REC-001/002, MOV-001, ROOM-001,
AUD-001 and OPS-001. Existing origin, ancestry, compensation and unresolved
custody rules remain intact. ADR-010 adds the specifically approved seal distinction.

## Explicit seal decision

Previous behavior: the receipt identity writer required an unsealed room even
when changing only the identity of already-held inventory.

On December 4, Wes answered **“Allow accounting corrections in sealed rooms”** to:

> May audited identity corrections and reconciliation of an earlier misposted
> quantity reduction update accounting for fruit already assigned to a sealed
> room, while physical room moves and new placements still require unsealed rooms?

Approval reference: conversation question `call_a7d69dbd2ba94bebab8fa7cf77a0cc5e`.
Those two accounting operations require active facility/room records and complete
origin, custody, treatment, revision and concurrency evidence, but do not require
opening the room. Physical movement, unresolved-room withdrawal and subsequent
placement retain their unsealed-room requirements. No permission, audit,
conservation or release protection is waived. Effective upon reviewed adoption
on main; this decision grants no production correction authority.

## Read-only TR508720 findings

Receipt 1001: crop 2026, McDougall, original room 60 (MCD-08), stored lot 1538 /
grower 477 (OMAK AIR-B BAW ORG CHIL), profile 29 RDAN. Current quantity 23;
original quantity 41. The complete matching ledger has four rows:

| Ledger | Event | Room | Quantity |
|---|---|---|---:|
| 1669 | ReceiptAdd, August 26 | MCD-08 | +41 |
| 1756 | TransferOut, transfer 257, August 27 | MCD-08 | −41 |
| 1757 | TransferIn, transfer 257, August 27 | MCD-07 | +41 |
| 1910 | ReceiptAdminOverride, August 28 | MCD-08 | −18 |

Facility total **23**; authoritative rooms **MCD-08 −18, MCD-07 +41**. Transfer
257, movement 158 and audit 81120 document the complete move to MCD-07 (“Final
Room”). Movement 158 and segments 235/236 retained untreated membership but no
receipt ID. MCD-07 is now sealed.

Quantity override `1e4fe799-beab-4d73-acf7-9227c6fe2907` and audit 84992 preserve
41-to-23 and “Wrong number recorded.” The reduction was posted to the depleted
original room after its complete transfer. Its inventory snapshots did not
incorporate that transfer. This is an authoritative posting conflict.

The actual attached truck receipt was read: QcPhoto 4930, QcSample 979, Drive
file `1DQGnLmz_ARIDEUkTxdmPrO4k14hf_iJI`, MS Truck LLC receipt 4503. It records
August 26, 2026, **23 packages**, **Red Danjou**, received from **“Highland Harvest /
Omak”**, delivered to **“McDougall / Monitor”**. Numeric lot **1272 is not written**
on the document; it comes from active grower record 433 (HIGHLAND HARVEST CONV)
and the owner's proposed correction. The separate top-of-truck photo does not
establish documentary identity.

Zero attributable inventory was not proof of zero facility stock. The reader
missed complete legacy transfer ancestry when an existing movement omitted its
receipt ID. Independently, the negative source balance correctly blocked the
identity command before reclassification. That command normally appends balanced
old/new identity entries; it cannot silently correct a previous room posting.

## Supported operations

* Legacy attribution follows only a validated transfer and complete source replay
  agreeing with immutable movement treatment quantities. Shared ancestry remains
  shared. Read paths never change records.
* Quantity-posting reconciliation requires one complete receipt chain, one
  depleted negative room and one remaining same-facility treatment pool. It
  appends a credit cancelling the misplaced debit's room effect and an equal
  debit in the proven destination. Immutable links identify original, cancellation
  and applied entries. Replay cancels only that validated pair. Original receipt
  quantity, correction, transfer and audits remain unchanged.
* Unresolved-room assignment removes an exact allocation from room availability
  and retains its facility custody through the linked debit and departure
  movement. No fake room or transfer receipt is created. Held quantity derives
  from the debit minus audited placement credits, never a second editable balance.
* Placement credits remaining held custody to an eligible unsealed room in the
  established facility, preserving receipt identity and effective treatment.

The existing Edit page retains one Save, Receipts Admin and entered reason.
Reconciliation additionally requires evidence. Cross-kind changes fail before
writing. The canonical executor owns Serializable transactions, full-intent
idempotency, version/fingerprint checks and atomic before/after audits.
Ambiguous chains remain blocked with identified balances; no receipt-specific
exception or automatic repair exists.

## Schema and recovery

Additive migration `20261204212932_HistoricalReceiptRoomReconciliation` adds
three relationship tables referencing existing overrides, ledger and treatment
movements. No historical rows are backfilled. PostgreSQL immutable-evidence and
writer fences reject incompatible old binaries after first use. Destructive
migration reversal is blocked after use. Recovery must retain schema and use a
reconciliation-aware application. Never restore an old backup over newer activity.

## Validation and next lifecycle stage

Synthetic PostgreSQL testing precedes production-shaped rehearsal. Affected
scope: receipt correction, recorded custody replay, facility-held custody,
origin validation, conservation, readiness and Edit form. Actual Run and packing
workflows remain unchanged. Final executed test/CI evidence belongs in the PR
closeout. Protected release rehearsal and any production correction are separate
later stages requiring applicable authority, backup and independent verification.

Local validation on December 4: 27 new PostgreSQL workflow cases and 13 writer
architecture cases passed on the final Release build. The cases cover the
administrator form, identity and variety changes, original and moved inventory,
prior quantity reductions, sealed accounting, facility hold/placement, shared
destinations, treatment isolation, subsequent identity changes and transfers,
conservation, duplicate/concurrent submission, rollback, unsupported evidence,
read-only history and strict readiness. Both the application conservation report
and read-only SQL release report recognize valid reconciliations and reject orphan
ledger/movement rows or missing audits. Migration execution on synthetic
PostgreSQL preserved existing rows, rejected incompatible writers after first
use and blocked destructive downgrade. The evidence-corruption cases alter only
detached copies after proving the committed PostgreSQL records ready.

Restore, Release solution build, EF model consistency, 29 governance metadata
tests and changed-file formatting passed. The affected receipt/custody regression
selection and mandatory governance contracts were run; discovered failures were
corrected and specifically retested. The PR's final CI supplies the complete
frozen-head contract result. No unrelated full application suite or MSI was run.

Three existing synthetic assertions now recognize the complete, single-receipt
56-bin transfer in their fixture rather than treating its null movement receipt
ID as irreducibly unknown. Exact receipt 100001 and unchanged treatment/quantity
are asserted. Partial multi-receipt departures remain unowned, including when an
unowned movement exists; mixed-scope tests assert that the carried proof retains
unknown ancestry. Ordinary room batches retain 11 queries. Reconciled positions add one bounded
proof query; empty facility-held reads avoid unnecessary identity/application queries.
The existing 180-query location-correction ceiling and equal counts for 100 versus
100000 bins remain enforced. The rendered-form test helper now checks
the option tag's selected attribute rather than the word in its display text.

Limits: automated authenticated HTTP form checks are not an interactive browser
rehearsal. Before any separately authorized release, freeze the reviewed SHA,
rehearse migration/readiness and the affected Edit workflow on a disposable
production-shaped restore, verify the predeployment backup and retain a
reconciliation-aware recovery candidate. Before any later TR508720 correction,
refresh authoritative evidence and obtain operation-specific repair authority.
The narrow posting plan intentionally rejects ambiguous multiple-origin,
multiple-treatment or unsupported downstream chains rather than guessing.

The final evidence-query optimization rerun passed 42 cases: all 27 new PostgreSQL cases, 13 architecture checks and both original performance bounds. The location test retains equal query counts for 100 and 100000 bins without increasing its 180-query ceiling.
