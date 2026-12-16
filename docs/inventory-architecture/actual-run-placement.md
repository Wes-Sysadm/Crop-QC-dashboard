# Actual Run placement and accounting

Wes Cusick approved automatic LIFO with manual override in the December 16, 2026 Actual Run request, Parts 1–5. See [ADR-011](../governance/ARCHITECTURAL_DECISIONS.md) and [the treatment rule](../governance/CROP_QC_BUSINESS_RULES.md#trt-002--treatment-conservation). This approval covers implementation and PR creation only.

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

## After a separately authorized deployment

Recheck history, corrections and reversals for the December 2 EBS run before posting. If it is still missing and entry is authorized, open Actual Runs, select EBS and EVANS-8 (EVANCA08), crop 2026 conventional GALA. Enter the supported December 2 Pacific business time. Keep the actual record time. Select the three lots together.

| Lot | Eligible | Pack | Expected remainder |
| --- | ---: | ---: | ---: |
| 3032 | 55 | 55 | 0 |
| 3050 | 275 | 274 | 1 |
| 9092 | 184 | 61 | 123 |
| Total | 514 | 390 | 124 |

For 3050 expect the five MCP quantities 12, 20, 28, 20 and 18, followed by 176 untreated. The remaining untreated bin is an accounting inference. Use manual allocation only with actual group knowledge. If evidence, balances or duplicate checks differ, stop and reconcile. Save once and confirm one current 390-bin run, all eight group deductions and the three remainders. Do not enter another receipt or split the run to bypass a hold.
