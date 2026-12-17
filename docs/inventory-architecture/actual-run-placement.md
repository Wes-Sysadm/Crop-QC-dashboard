# Actual Run placement and accounting

Wes Cusick approved automatic LIFO with manual override in the December 16, 2026 Actual Run request, Parts 1–5. See [ADR-012](../governance/ARCHITECTURAL_DECISIONS.md) and [the treatment rule](../governance/CROP_QC_BUSINESS_RULES.md#trt-002--treatment-conservation). On December 17 the owner authorized integration and release preparation. Production release remains separate.

## Affected records and proof

The evidence reader, fallback normalization and Actual Run preview share the same signed ledger. Preserve every receipt, override, adjustment, application, movement, revision and audit. A read cannot repair a projection. No inventory origin, receipt reassignment or balancing credit is added. A supported shared operation may lack exact receipt ancestry. Receipt-specific commands retain their independent proof requirements.

The December 16 read-only EBS investigation traced two separate defects.

* An earlier 24-bin receipt and full transfer with missing grower key polluted the later 44-bin receipt and 11-bin incoming transfer. Check the unique origin, source closure and complete paired placement. Leave the earlier identity unresolved. Never infer the key from the lot text.
* An audited increment from 20 to 24 had no separate incoming treatment movement. Along with 24 already present it left in a fully documented 48-bin shared untreated transfer. Match the revision, before and after snapshots, actor, audit, signed effect, chronology and complete exit. The exit documents what left. No treatment is assigned retrospectively to the increment. Replaying the subsequent arrivals retains the separate four incoming transfers and five receipt applications.

The loader admits only these narrowly proved leading histories. A partial exit, competing origin, reversal, contradictory transfer, missing audit or crossing treatment cannot qualify. Preserve both clocks and the evidence watermark. Full origin verification remains in the command transaction. Positive balances outside these proofs still require normal treatment evidence.

## Allocation and recovery

Replay in recorded order. Use effective placement time from the original ReceiptAdd, TransferIn, verified facility placement or inter-crew destination placement. Carry surviving arrival intervals through applications and shared withdrawals. Do not use a correction, an unverified assignment, an application's timestamp or a reversal date as an arrival. Group overlapping intervals. If the next partial tier spans different treatment groups, stop for a known split. When placement is unknown, allow only a treatment-independent result or an explicit supported split. Within a known manual treatment total, consume supported arrivals newest first.

Preview once per complete room identity. The command rechecks the selected position, exact post-restoration availability, split and quantities within the Serializable transaction. Existing authorized legacy explicit-slice clients retain their workflow. Signed effects, segment links and revision history remain authoritative. The journal and ActualRunPacking audits retain each accounting portion and mode. History labels the split as an accounting allocation. A reversal uses the original movements and saved portions. A metadata-only correction retains the existing depletion revision.

No migration, startup action or historical backfill. Before first use an application revert is sufficient. After use preserve all committed journal, audit and movement records. Use a compatible recovery build that reads saved allocations, or suspend new packing and revisions pending a forward fix. Never restore an old backup over later activity. Rehearse on the frozen release candidate under normal safeguards before release.

## Effective time and edits

Wes Cusick approved the following changes in the December 16, 2026 continuation of #296, sections 1 and 2. The earlier preview used present balances. It also selected Manual for any mixed edit and changed the selection on quantity input.

* Load the complete committed evidence at the current read watermark. For an earlier packing time, cut the physical ledger at the destination placement time and the application history at the treatment time. Keep recording order inside that set, including late-entered physical arrivals. Exclude proved closed histories and voided run legs. A correction can credit only its own current revision. The full recorded replay still includes all debit and reversal evidence.
* Match proposed quantities to current surviving receipt or shared cohort, arrival interval and signature. A later withdrawal or treatment may leave insufficient matching stock. Stop at that tier, identify the ledger or application and reconcile before saving. Never silently take an older group to cover the shortfall. The current transaction independently checks the proposal after exact restoration.
* The time input refreshes the proposal against the same inventory fingerprint. It preserves the exact stored instant on an unchanged minute. An outstanding or stale preview cannot authorize a save. Date changes use the allocation editor. Notes alone retain the original revision, portions and method. A method switch creates a new revision even for identical quantities. An older explicit selection without evidence of the method remains labelled unknown.

## Integration and recovery gates

Main adopted historical receipt reconciliation (#293, ADR-010) and then non-inventory sample corrections (#295, ADR-011), reaching 1.5.0 at `a9e4ee4`. The integrated 1.6.0 catalog adds ADR-012. The reader retains validated receipt compensation pairs and closed histories in the authoritative evidence and fingerprints. It excludes both from operating replay and reconstructs transfer ancestry from proved departures. Packing restorations use saved movements first. A sample edit changes QC associations only.

A development compatibility check used one disposable PostgreSQL database. After four revisions, the allocation-aware reader at `441a594` opened it in read-only mode. It read four automatic and four manual allocation records, six linked restorations, 210 untreated and 30 treated bins on hand and 400 with own-revision credit. A snapshot comparison proved no changes. The candidate then completed the time and method corrections and canceled twice with one net restoration to 400. The earlier build lacks the new date and edit protections.

### Packaged rehearsal, December 17, 2026

The repository Dockerfile and Truck Receipt entrypoint ran on Linux amd64 (Ubuntu 24.04.5, ASP.NET Core and .NET 9.0.23, PostgreSQL client 18.7). Candidate source tree `src` was `aad718b7a09b5cd027b45ab8cd1862ec836f83ef`. The following SHA-256 values identify the specific local images and exported archives.

| Package | Image ID | Docker save archive |
| --- | --- | --- |
| Candidate | `3b8bae299297c27c5969df6d0b4baa373cafa7de712535ce0a8308d0baa81290` | `1A5431DA7CB801C9038C8930A68AAA981728DED7A6412189C89440782E8F9A2E` |
| Recovery | `d2e0d8908c4a3a64b6736a76dc6cdf242eb8c05e4f4b43e207ac8ce4b31e3eee` | `774AB866BDB398B00BCAD15B9C2182BBAEF9316EA6A9EFD413048915B81AD016` |

Recovery used main `a9e4ee49896d3b58c25da586de451b9592fae0fb` with the candidate evidence loader and closed-history proof, run correction reader, packing types, availability types and resolver, command contracts and event replay. It blocks BinsRun mutations and edit requests and rejects packing, run, reversal and legacy dump commands in the executor. Its source archive SHA-256 is `72EA3ADF0EA37B5F4CE0078B935E248026354E93DDA0858FB5657D49FF85DEE7`. Use this compatible package after adoption. The unmodified previous release lacks the protections.

The three web containers used one isolated PostgreSQL 18.4 instance, system identifier `7720284705927626795`, database `packing296_test` (OID 16384). The current model, applicable migration functions and writer fences and synthetic data were prepared once. No reseed, restore or database restart occurred. An isolated test principal used a signed cookie, real authorization, rendered forms and antiforgery over HTTP. External integrations, startup seeding and scheduled work were disabled. This exercise covers application compatibility with committed transactions. It does not test production sign-in or backup restoration.

| Stage | Observed result |
| --- | --- |
| Candidate | Held 19 receipt bins at the facility. Packed 100 treated and 50 untreated automatically. Reopened and revised to 70 treated and 90 untreated manually. Room stock was 30 treated and 210 untreated. |
| Recovery | Health, run list and receipt forms returned 200. Run edit, create, update and cancel returned 409 without writes. An audited Lot Sample change from 32 to 729 represented bins retained the QC sample and all 25 readings, with zero stock effect. Placed the held 19 in the destination room. Room stock totaled 259 with 160 packed. |
| Candidate again | Reopened Manual 90 + 70. A notes edit kept revision 2 and its portions. A December 2 preview and automatic correction used 180 December 1 untreated bins and left all 100 December 5 treated bins. Cancellation created revision 4. Five debit records across three packing revisions each had exactly one linked reversal. Final stock was 300 untreated, 100 treated and 19 in the destination room. |

SHA-256 over ordered table-content digests matched across each switch, first `763F0D6BBB8E4664FE2B5487EFA06F61D6E08CABDA1D7A402654635B6B98873E`, then `826AEC86BA6DFF108A0CC0692A8308C23159C728BC2263C33637604D7A2AE243`. Both packaged readers agreed. Duplicate create, manual, sample, notes, historical and cancellation submissions left table contents unchanged. Final digest `47BD83F0F9F83304D986D7A911DA7F502FF4B6E861F9B3D42B636FFBC9808FD9` retained six command keys, five allocation audits, four revisions with actor and reason and 22 total audit rows. Ledger difference stayed zero. Current projections reconciled to all 419 bins. Keep these archives with the release evidence. If the runtime or release inputs change, verify the replacement packages before deployment.

## After a separately authorized deployment

Recheck history, corrections and reversals for the December 2 EBS run before posting. If it is still missing and entry is authorized, open Actual Runs, select EBS and EVANS-8 (EVANCA08), crop 2026 conventional GALA. Enter the supported December 2 Pacific business time. Keep the actual record time. Select the three lots together.

| Lot | Eligible | Pack | Expected remainder |
| --- | ---: | ---: | ---: |
| 3032 | 55 | 55 | 0 |
| 3050 | 275 | 274 | 1 |
| 9092 | 184 | 61 | 123 |
| Total | 514 | 390 | 124 |

The synthetic test uses the August 25–26 shared transfers before the August 27–28 MCP receipts, the August 29 and September 1 replenishment for 3032, and the August 22 and 26 placements for 9092. The December 2 noon Pacific cutoff and intraday ordering markers are test values. No later receipt or treatment is needed for these totals. For 3050 expect the five MCP quantities 12, 20, 28, 20 and 18, followed by 176 untreated. The remaining untreated bin is an accounting inference. Use manual allocation only with actual group knowledge. If evidence, balances or duplicate checks differ, stop and reconcile. Save once and confirm one current 390-bin run, all eight group deductions and the three remainders. Do not enter another receipt or split the run to bypass a hold.
