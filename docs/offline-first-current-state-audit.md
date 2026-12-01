# Darmaltoon offline-first current-state audit

Date: 2026-12-01 (Asia/Kabul)

## Repository reconciliation

- Desktop checkout: `build/unsigned-standalone-1.0.13`, `HEAD` was `8db58e8` before this audit, tracking `origin/build/unsigned-standalone-1.0.12` and 57 commits ahead.
- Desktop source comparison: `origin/feat/batch-21-windows-installer` is an ancestor of the release checkout (`merge-base` is `108c619584030f2e368f5c9ec61435aee8529809`); no newer source-branch commit is missing.
- The desktop history includes the requested synchronization lineage, including `729620d`, and the later packaging/icon/version commits through `8db58e8`.
- Desktop version files consistently report `1.0.13` in the build properties, Windows packaging script, installer definition, test script, and sidebar label.
- Laravel checkout: `D:\Projects\PharmacyCloud`, branch `feat/master-data-last-update-wins`, latest local commit `8644217` (`Test desktop sales pull contract`), followed by `61f256f` (`Expose sales stream for desktop sync`). Its `main` is a separate grafted history at `878e792`.

## Evidence matrix

| Area | Evidence found | Status | Remaining evidence or work |
| --- | --- | --- | --- |
| Desktop offline local operation | Native WPF project, local persistence, entitlement/session checks, outbox sync | Implemented in source | Full release/UAT run still required |
| Desktop LAN/Main Server and Client Terminal | Dedicated routing and client-terminal sync policy/tests exist in the desktop solution | Partially verified | Needs real multi-PC/LAN acceptance with two terminals |
| Desktop cloud pull | Pull streams include master data, inventory, sales, sale lines, and payments; cursor persistence and page rollback logic are present | Implemented in source | End-to-end cloud run requires a configured environment |
| Desktop push safety | Stable idempotency keys, duplicate protection, conflict acknowledgements, bounded retry handling | Implemented in source | Cross-client concurrency test still required |
| Stock conflict handling | Before pushing pending sales, desktop now pulls branches, locations, medicines, and inventory; stock conflicts are requeued for retry | Hardened in this audit | Validate against live cloud inventory and FEFO rules |
| Laravel desktop API | Authenticated status, push, pull, access, tenant/license checks; sales pull includes lines/payments and cursor progression tests | Implemented in source | PHPUnit cannot start because `vendor/autoload.php` is missing |
| Laravel idempotency/tenant isolation | Feature tests cover duplicate sale/master-data pushes, access boundaries, mobile-token rejection, and stale master-data edits | Implemented in source | Run after restoring Composer dependencies |
| Browser offline mode | Laravel is Blade-first with API/mobile sync infrastructure | Not evidenced as complete | Requires a separate frontend/PWA/IndexedDB audit before implementation |
| Production deployment | No deployment performed | Not deployed | Backups, preflight, approval, and production credentials are still required |

## Checks run

- Desktop focused sync tests: **12 passed, 0 failed**.
- Desktop Release build: **succeeded, 0 warnings, 0 errors**.
- Laravel `php artisan test --filter=DesktopSyncApiTest`: **blocked before test discovery** because `D:\Projects\PharmacyCloud\vendor\autoload.php` is absent.

## Scope boundary

This audit makes no production changes, database resets, tenant-data changes, cPanel deployment, or release publication. The next safe step is to restore the Laravel Composer dependencies, run the focused and full relevant test suites, then continue with the shared contract and cross-client integration checks.
