# Room quality analytics

Owner-requested read-only dashboard enhancement, 2026-12-02. Canonical specification 1.3.0 remains unchanged.

## Authority and attribution

Dashboard and Rooms now share the same listing loader, filters, ordering and card
partials. See [unified room cards](unified-room-cards.md) for the presentation and
refresh-state contract. The calculations below remain unchanged.

The main dashboard and room details reuse their reconciled current inventory snapshots and `CanonicalQcFruitIdentity`. All receipt-backed sample types, including Receiving, Door, Lot and Line QC, are matched using established grower-lot, crop-year and fruit-profile identity rules. Field Samples and deleted samples are excluded. Organic/conventional identity remains distinct. Analytics do not establish sample-to-bin ancestry, custody, treatment membership or movement eligibility.

The canonical variety selector filters whole room cards after attention ordering. A mixed room appears once under each matching variety, retaining all of its quantities and composition. Facility, EBS location and occupied/empty/all-room filters remain independent. Links to room detail and back retain these selections. Existing attention scoring still uses its established operational QC inputs; the new all-reading profile is attached afterward and cannot change rankings.

The selected variety remains an option even when a facility has no matching inventory. The empty result therefore displays its applied filter accurately, and returning to a matching facility restores the whole room without resetting the selection. Final review reproduced and corrected the previous mismatch where the browser displayed All Varieties while the server still applied a now-absent selected option. A PostgreSQL regression covers both facility transitions, unchanged 57-bin room totals, and unchanged database fingerprints.

## Calculations

- Lot size: count each stored fruit-reading row once across all matching valid samples. A recorded commercial size must occur in `ProjectionDistributionMath.SizeDisplayOrder`, the existing approved box-count list. Existing capture/conversion continues to establish these classifications; this reader adds no conversion formula. Blank placeholders and invalid sizes do not enter the size denominator. Samples with unequal fruit counts contribute in proportion to actual measurements.
- Lot receiving starch: pool valid scale-linked readings from original Receiving Samples only, dividing their sum by their count. Door/storage readings never replace this baseline. Partial samples contribute entered valid measurements.
- Room size: for each commercial class, sum each represented lot's unrounded percentage multiplied by its current room bins, then divide by current bins with valid size data.
- Room starch: sum each represented lot's unrounded receiving average multiplied by its current room bins, then divide by current bins with valid receiving starch.
- Size and starch have independent represented/missing-bin denominators. Missing data remains null/absent, never zero. Valid commercial classes between the observed minimum and maximum appear with zero values. Only display formatting rounds results.
- Repeated inventory rows for the same QC identity combine their current bins but count measured-fruit evidence once. Evidence counts describe samples, not physical fruit quantities in storage. Transferred portions share their lot's statistical profile; they do not acquire fabricated sample ancestry.

The shared chart and accessible table use the same calculated points. Native details/summary controls support keyboard expansion without a request; explicit links open full room details. Existing grower, variety, lot, receipt and QC navigation remains available. Latest/storage metrics are labeled separately from receiving starch.

## Architecture and scope

`DashboardDataService.RoomQuality.cs` performs one sample-header query and one grouped fruit-reading query per batch, not a query per room or lot. It deliberately avoids the capped latest-sample candidate loader: old valid measurements still contribute. Room details use bounded batches for the room aggregate and current lot profiles. No persistent analytics tables, synchronization jobs, cache, new inventory origin or writer are introduced. The existing dashboard service's reviewed-source fingerprint is refreshed after reviewing its read-only diff; its writer classification and all physical command paths remain unchanged.

Current inventory readers already account for receiving, transfers, corrections, runs, reversals and losses. These analytics recalculate from their output on each request. An empty room has no current QC profile even when historical samples remain accessible elsewhere. No sample, ledger, custody, treatment, audit or transaction history is rewritten.

Applicable rules: INV-001 through INV-006 (authority, custody and conservation), QC-001 (sample integrity), FIELD-001 (Field Sample isolation), TRT-001/002 (unchanged lineage), MOV-001 (unchanged movement authorization), AUD-001 (history preservation), OPS-001 (release safety), GOV-001 (policy preservation). Applicable decisions: ADR-001/002/003/005/006/009. This implements the approved display behavior without changing foundational policy. Existing controller permission policies remain in place.

## Focused validation

`RoomQualityProfileTests` runs against disposable PostgreSQL, using the existing command fixture and actual transfer/run/cancellation commands. It covers single/mixed variety membership without duplicated cards, combined filters and unchanged attention values, unequal sample sizes, commercial ordering/gaps, current-bin weights, partial/missing coverage, receiving-only starch, partial and cross-facility transfers, run depletion/cancellation, empty rooms and card/detail/lot agreement. A long-history case exceeds the existing latest-sample candidate limit. A math case verifies unrounded values and deduplicated identity evidence.

Read-only requests compare full database row fingerprints after standard master-data fixture initialization. Mutation scenarios compare immutable receiving/sample histories before and after established commands. The synthetic fixture intentionally contains stale projection quantities; displayed quantities continue to use authoritative inventory. Existing room depletion, operational QC/ranking and dashboard dataset tests cover adjacent regressions. CI runs this focused group with the repository's mandatory governance contracts; no unrelated local suite is required.

No EF schema migration, production correction, installer or hardware change is needed. Initial PR creation does not authorize merge or deployment. The next stage is review of the frozen candidate, followed by separately authorized protected release preparation and affected-route verification under the established release procedure.

Initial validation: 47 focused tests passed with no skips (six new PostgreSQL cases and one new math case, plus 40 adjacent dashboard/room checks). The mixed-variety fixture was then made internally consistent by updating its treatment identity key with its profile; that case passed again. A final source check added Line QC size inclusion and explicit Field Sample exclusion coverage; all eight analytics cases passed afterward, bringing focused coverage to 48 checks. Restore/build, pending EF model check, changed-file formatting verification, whitespace check and 29 governance tests passed. Existing package advisories remain outside this feature's scope.

Browser verification used a synthetic disposable PostgreSQL database with 57 authoritative bins, two varieties, unequal receiving samples and an unsampled lot. At 1366px desktop and 390px mobile, verified keyboard expansion, both matching variety filters, one mixed-room card, preserved 57-bin totals, 38 represented/19 missing bins, chart/table agreement (62.5% size 80, 37.5% size 125), room-detail agreement, lot profile (25%/75%, receiving starch 3.5), unsampled-lot labels, empty-room filtering, and return-navigation selections. Mobile document width stayed within the viewport. An inherited mobile rule hiding chart values was overridden within this profile so labels and bar alignment remain correct. Local fixture role/identity setup was corrected without changing application permissions or inventory writers.

Final review retained that completed validation. The selected-variety regression failed before the correction; all nine analytics cases then passed, with no skips, together with 10 inventory architecture checks, 29 governance checks, changed-file formatting and whitespace validation. The affected application rebuilt and published successfully. A targeted authenticated local browser check verified EBS/Evans retained GALA on its empty result and switching back to WP restored one mixed room with all 57 bins. Focused coverage is now 49 checks; the required CI group includes the additional case.

## Protected release handoff

Review does not authorize merge or deployment. At the next authorized stage, freeze the reviewed head and verify current main, mergeability and required checks; bind the merged SHA to that reviewed diff. No migration, production correction, inventory writer or treatment change is needed.

Use a fresh disposable production restore for a scoped rehearsal of the dashboard and room detail readers: representative mixed and organic/conventional identities, EBS locations, partially sampled and empty rooms, long sample histories, and rooms with many current lots. Independently reconcile displayed full-room quantities and size/starch coverage against authoritative inventory and applicable readings. Check filter return, the empty-facility transition, keyboard expansion and mobile layout; compare card/detail/lot calculations. Record request latency, query count and response size on the large-history shapes, and prove reads preserve relevant inventory, custody, treatment and sample history. No unrelated route catalog or production mutations are part of this rehearsal.

Before deployment, require the standard fresh production backup with durable upload, independent read-back, size/checksum, ZIP/manifest/dump validation, retention and released lease. Capture fresh live SHA, deploy ID, auto-deploy state and affected read-only readiness evidence. After deployment independently verify requested/built/live SHA, health/database health, authenticated dashboard and representative room details, current authoritative quantities and coverage, preserved history and changed-route logs, accounting for legitimate concurrent business activity. Record the prior application SHA for application-only rollback; retain the established critical HTTP 500 trigger and 15-minute troubleshooting bound. Keep auto-deploy off. Follow the release SOP for all remaining safeguards.
