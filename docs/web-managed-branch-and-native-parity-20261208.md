# Web-managed branch authority and native parity — 2026-12-08

Owner directive: branch creation, assignment and activation/deactivation belong to the web app. Native clients consume authoritative assignments and retain their operational branch selection, offline permission boundaries and pending transactions. Existing standalone branches and the initial default MAIN bootstrap are preserved. No automatic local branch creation beyond initial database bootstrap; existing records must not be removed or rewritten. Completely offline installations cannot acquire new web-managed branches until an independently authenticated provisioning/import design is implemented; do not invent a local branch or require operational cloud sync to work offline.

Recent web releases are separate source baselines:
- Pharmacy PR #135: 7a39dc4f85349adc409da59b6e25a291e1023660.
- Pharmacy PR #136: c9462f46cac36aff3c372e6fabb5b21793a85ffd (production reconciliation differs from main).
- Issue #134 tracks cross-platform parity.

Desktop/mobile parity remains open for these work packages:
1. Optional stock-only medicine POS grid/list, scoped and paginated, preserve old layout when off.
2. Upward walk-in total adjustment, audited original/adjusted totals, proportional minor-unit distribution, no required reason, preserve permissions.
3. Posted receipt corrections and partial/full supplier returns with exact batch ownership, closed-period checks, landed-cost allocations, refunds, liability/inventory/ledger reconciliation and idempotency. Batch/manufacture optional, internal identity retained.
4. Medicine CSV minimal template/import with duplicate validation and row errors.
5. Prefilled inventory CSV all active medicines including zero stock, blank optional batch/cost/sale/expiry/qty, exact branch scope, multiple batches and atomic accounting.
6. English/Dari/Pashto/RTL, local/offline and connected compatibility, end-to-end regression and performance.

Do not merge web hotfix code wholesale into licensing or overwrite deployed customizations. Refresh source heads and reconcile individual semantics; compare against current production package through authorized release process at final integration. Native work does not change web source or enable flags. Separate Codex Batch 7 remains responsible for normal connected startup, branch selection, operational scope and LAN enforcement. Practical tests and final builds deferred.
