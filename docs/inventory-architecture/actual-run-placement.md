# Actual Run placement and accounting

Wes Cusick approved automatic LIFO with manual override in the December 16, 2026 Actual Run request, Parts 1–5. See [ADR-012](../governance/ARCHITECTURAL_DECISIONS.md) and [the treatment rule](../governance/CROP_QC_BUSINESS_RULES.md#trt-002--treatment-conservation). This approval covers implementation and PR creation only.

## Affected records and proof

The evidence reader, fallback normalization and Actual Run preview share the same signed ledger. Preserve every receipt, override, adjustment, application, movement, revision and audit. A read cannot repair a projection. No inventory origin, receipt reassignment or balancing credit is added. A supported shared operation may lack exact receipt ancestry. Receipt-specific commands retain their independent proof requirements.

The December 16 read-only EBS investigation traced two separate defects.

* An earlier 24-bin receipt and full transfer with missing grower key polluted the later 44-bin receipt and 11-bin incoming transfer. Check the unique origin, source closure and complete paired placement. Leave the earlier identity unresolved. Never infer the key from the lot text.
* An audited increment from 20 to 24 had no separate incoming treatment movement. Along with 24 already present it left in a fully documented 48-bin shared untreated transfer. Match the revision, before and after snapshots, actor, audit, signed effect, chronology and complete exit. The exit documents what left. No treatment is assigned retrospectively to the increment. Replaying the subsequent arrivals retains the separate four incoming transfers and five receipt applications.

The loader admits only these narrowly proved leading histories. A partial exit, competing origin, reversal, contradictory transfer, missing audit or crossing treatment cannot qualify. Preserve both clocks and the evidence watermark. Full origin verification remains in the command transaction. Positive balances outside these proofs still require normal treatment evidence.

## Allocation and recovery

Replay in recorded order. Use effective placement time from the original ReceiptAdd, TransferIn or inter-crew destination placement. Carry surviving arrival intervals through applications and shared withdrawals. Do not use a correction, an unverified assignment, an application's timestamp or a reversal date as an arrival. Group overlapping intervals. If the next partial tier spans different treatment groups, stop for a known split. When placement is unknown, allow only a treatment-independent result or an explicit supported split. Within a known manual treatment total, consume supported arrivals newest first.

Preview once per complete room identity. The command rechecks the selected position, exact post-restoration availability, split and quantities within the Serializable transaction. Existing authorized legacy explicit-slice clients retain their workflow. Signed effects, segment links and revision history remain authoritative. The journal and ActualRunPacking audits retain each accounting portion and mode. History labels the split as an accounting allocation. A reversal uses the original movements and saved portions. A metadata-only correction retains the existing depletion revision.

No migration, startup action or historical backfill. Before first use an application revert is sufficient. After use preserve all committed journal, audit and movement records. Use a compatible recovery build that reads saved allocations, or suspend new packing and revisions pending a forward fix. Never restore an old backup over later activity. Rehearse on the frozen release candidate under normal safeguards before release. Review overlap with the independent historical receipt reconciliation PR #293 before integrating either later branch. Its proposed specification 1.4.0 and decision 010 are reserved. Reconcile reader changes, traceability and writer review on the combined tree.

## Effective time and edits

Wes Cusick approved the following changes in the December 16, 2026 continuation of #296, sections 1 and 2. The earlier preview used present balances. It also selected Manual for any mixed edit and changed the selection on quantity input.

* Load the complete committed evidence at the current read watermark. For an earlier packing time, cut the physical ledger at the destination placement time and the application history at the treatment time. Keep recording order inside that set, including late-entered physical arrivals. Exclude proved closed histories and voided run legs. A correction can credit only its own current revision. The full recorded replay still includes all debit and reversal evidence.
* Match proposed quantities to current surviving receipt or shared cohort, arrival interval and signature. A later withdrawal or treatment may leave insufficient matching stock. Stop at that tier, identify the ledger or application and reconcile before saving. Never silently take an older group to cover the shortfall. The current transaction independently checks the proposal after exact restoration.
* The time input refreshes the proposal against the same inventory fingerprint. It preserves the exact stored instant on an unchanged minute. An outstanding or stale preview cannot authorize a save. Date changes use the allocation editor. Notes alone retain the original revision, portions and method. A method switch creates a new revision even for identical quantities. An older explicit selection without evidence of the method remains labelled unknown.

## Integration and recovery gates

The reviewed base is main 1.3.0. As of December 16, #293 (1.4.0 / decision 010) and #295 (1.5.0 / decision 011) are open proposals. #296 reserves 1.6.0 / decision 012. Reconfirm order at integration. At #293 head `1a5fd2d`, its reconciliation loader adds compensated ledger IDs and uses recorded departures to validate incoming shared ancestry. Preserve those checks alongside the separate closed-history exclusions and saved packing movements. Re-run the combined custody, treatment, projection and reversal contracts before integration. This branch imports no pending policy or schema.

A development compatibility check used one disposable PostgreSQL database. After four revisions, the allocation-aware reader at `441a594` opened it in read-only mode. It read four automatic and four manual allocation records, six linked restorations, 210 untreated and 30 treated bins on hand and 400 with own-revision credit. A snapshot comparison proved no changes. The candidate then completed the time and method corrections and canceled twice with one net restoration to 400. The earlier build lacks the new date and edit protections.

Before release rehearse **candidate → compatible rollback → candidate** using the exact packaged builds and one disposable database without reseed or restore. Include automatic and manual runs, corrections, retries and reversals across the switch. Compare journal keys, saved portions, actor and reason, current revisions, application membership and ledger and projection balances after every step. Verify the rollback either enforces the same rules or disables incompatible writes. Return to the candidate and prove exact-once cancellation and further supported edits. A reader check alone does not certify a release rollback.

## After a separately authorized deployment

Recheck history, corrections and reversals for the December 2 EBS run before posting. If it is still missing and entry is authorized, open Actual Runs, select EBS and EVANS-8 (EVANCA08), crop 2026 conventional GALA. Enter the supported December 2 Pacific business time. Keep the actual record time. Select the three lots together.

| Lot | Eligible | Pack | Expected remainder |
| --- | ---: | ---: | ---: |
| 3032 | 55 | 55 | 0 |
| 3050 | 275 | 274 | 1 |
| 9092 | 184 | 61 | 123 |
| Total | 514 | 390 | 124 |

The synthetic test uses the August 25–26 shared transfers before the August 27–28 MCP receipts, the August 29 and September 1 replenishment for 3032, and the August 22 and 26 placements for 9092. The December 2 noon Pacific cutoff and intraday ordering markers are test values. No later receipt or treatment is needed for these totals. For 3050 expect the five MCP quantities 12, 20, 28, 20 and 18, followed by 176 untreated. The remaining untreated bin is an accounting inference. Use manual allocation only with actual group knowledge. If evidence, balances or duplicate checks differ, stop and reconcile. Save once and confirm one current 390-bin run, all eight group deductions and the three remainders. Do not enter another receipt or split the run to bypass a hold.
