# Multi-Branch Management 2.0: Desktop integration

Separate from Licensing 2.0. The initial desktop base is a433f52; initial backend
is Pharmacy 09b1fa3. No production operation or branch restrictions are enabled.

The optional `BranchAssignmentPreview` build with
`--branch-assignment-preview` reads assignments using an existing protected,
signed desktop session. It displays only assigned branch metadata in English,
Dari and Pashto, chooses the single branch automatically, and allows switching
only within the returned set. It never starts the operational host, database,
LAN service or synchronization. Shipped configurations omit it. It requires
an authorized, signed-in test user, and an available test branch catalog endpoint;
do not enable a production feature flag to exercise it.

The offline signature verifier binds metadata to its signed Windows activation,
exact session, tenant, user, license, revision, current trusted time, authorized
branch-to-location mapping and permission set. The protected store records authoritative denial and a trusted-time high-water mark.
A previously issued offline grant cannot clear denial after restart. The opt-in
SQLite read workspace enforces scope, but the normal desktop host does not yet run
with that authority. Branch authorization remains separate from the Windows
activation lease: after branch grant expiry, a valid activation alone cannot
open the protected branch workspace.

The authenticated desktop client also understands opt-in branch financial totals
and a transfer status list. It includes the exact selected branch and scope
revision, discarding replies after a branch change. These are read-only
contracts, not a transfer writer or an operational dashboard.

## Release gates

- Verify the installed Windows application with the native, signed branch scope:
  a single-branch account opens the correct branch; multi-branch switching
  never displays data from the old selection, including delayed responses.
- Hold one synthetic transaction under its original outbox ID, actor, branch,
  and idempotency key. Remove its assignment before retrying. No unauthorized
  send or local deletion may occur. If the branch becomes authorized again,
  retry the original transaction and verify one remote posting and one local
  acknowledgement across an interrupted response. Do not reattribute queued
  work to the new active branch.
- Disconnect while the Windows activation remains valid and let the short
  branch grant expire. Reject connected-mode operations requiring that grant
  while preserving queued data. Verify that ordinary standalone licensing and
  local workflows are unaffected.
- Verify transaction-level branch/location checks on real inventory, POS,
  purchases, accounting, and stock transfer entry points, including posting
  and reversals. Do not assign historical rows without branch evidence.
- Verify a paired LAN terminal can read or write only where its own active
  user and branch permit. Host privileges are not terminal privileges.
  Operational routes remain off until both native and backend acceptance pass.
- Confirm English, Dari, and Pashto layout and branch switching on an installed
  test build. Run no acceptance writes against customer or production data.

## December 7 continuation: approval and balance boundary

The detached Desktop commits through `90bdad8b6e6eb116efba6162eead3628dbe4fe17`
and backend candidate `cde8ea149eb2fe4cdb1ba69f3ba2f59ffe0ac5d1` were retrieved
and preserved by fast-forwarding the existing feature branches.

`SignedScopedBatchApprovalStore` now persists independently signed approval
payloads, checks the signature again on every use, and binds tenant/database,
actor, activation, device, branch/location, revision, exact local/server batch
and medicine identities, source record, remote bytes, and local batch digest.
The live approval authority must serialize permission/selection changes and
supply currently active approval records. A local row does not confer authority.
Renewal can extend a five-minute approval but cannot change its approved facts;
previous signed documents are retained and older replay is rejected.

The approved product decision is to use the **existing tenant administrator
permission** for ambiguous-mapping approval. In the backend's current branch
assignment implementation this means an active pharmacy-wide administrator
with `users.manage`, not simply a role display name. Default-off administrator
issuance/revocation and the live adapter are implemented as described below.
The signed store is not registered in normal startup. The signature adapter uses the existing
pinned Ed25519 public key and accepts the backend OfflineLeaseSigner's v1 envelope;
the approval payload has its own protocol discriminator and identity checks.

Nonzero import additionally requires `reconcileNewBalances: true` (default false).
It only creates a new exactly approved batch, writes its immutable imported
balance baseline atomically with the linkage, and does not synthesize a local
receipt or enqueue a duplicate cloud movement. Unresolved legacy queue work or
unacknowledged scoped inventory work defers the import. Existing unlinked rows,
medicine conflicts and natural-key collisions require reconciliation; balances,
existing stock movements and queues are never overwritten. This does **not**
merge an existing divergent balance or import arbitrary server movement history.
The authenticated page decoder still rejects unsupported supplier/purchase/
receipt/movement relationships rather than guessing their local identities.

### Outstanding closure work

- Integrate the administrator review UI and normal host registration with the
  implemented approval issuance/revocation API and live authority adapter.
- Integrate authenticated normal startup, branch selection/refresh/switch/logout
  with all operational service/database boundaries and normal scoped sync.
- Wire real LAN host/terminal operations and signed offline grant enforcement;
  preserve standalone cloud isolation and pending work across access changes.
- Complete stock transfer commands, financial report workflows and their English,
  Dari and Pashto UI/RTL acceptance in the normal Desktop host.
- Exercise installed Windows and paired LAN behavior with synthetic data in
  Actions. Existing CI builds the previews and runs unit/integration tests; it
  does not establish those installed acceptance scenarios.

No local build or test runner was used for this continuation. No rollout flag
was enabled, installer published, deployment performed or customer license changed.

## Administrator approval continuation

The backend now exposes default-off explicit approval, current-read and revocation
endpoints under `/api/v1/desktop/branches/{branch}/batch-import-approvals`.
They require a current Windows session, current scope header, and an active
pharmacy-wide administrator with `users.manage` (plus `inventory.adjust` for
issuance/read). The approval records and signed issuance history are durable in
the tenant database. Repeated requests retain their original request key and
mapping; revocation never removes history or adjusts stock.

The server checks both reviewed JSON snapshots against exact server batch and
medicine IDs. It never resolves a medicine name or batch number into an identity.
Unsupported purchasing/movement relationships are rejected. Current reads
revalidate the approved identities and permissions but retain historical snapshot
bytes, allowing linkage checks after an interrupted adjustment changes stock.
The importer still compares the current scoped inventory bytes against the
approved snapshot before materialization.

`ConnectedBranchAdjustmentSession.ImportApprovedBranchBatchAsync` and
`ProcessApprovedAsync` now connect the authenticated transport, live approval
reads, durable signature verifier, and exact linkage ledger. Every use performs
a fresh read; there is no cached-success fallback on denial or disconnection.
Scope generation is checked before and after that read. These entry points remain
opt-in and unregistered in normal startup. `DescribeImport` supplies deterministic
review bytes, normalizing decimal scale without changing amounts.

The earlier outstanding items for approval issuance and its live adapter are
implemented at these explicit entry points. Administrator review UI and normal
host registration remain part of the unfinished Desktop workflow integration.

## Batch 7A — authenticated startup checkpoint

The dedicated `BranchAssignmentPreview` configuration now routes normal launch through verified cached connected activation, the existing staff login and the session-bound scoped catalog selector. The branch-only entry never initializes an operational database or starts the host, sync worker, LAN service or unrestricted MainWindow. Client terminals and isolated standalone v2 installations are rejected in this build. Normal Release configuration is unchanged. The selected catalog is invalidated on refresh/close; closing the signed-in staging entry logs out. The command-line metadata preview remains a separate developer entry. This is a guarded startup foundation, not operational branch switching. Operational database services and actual branch writes remain Batch 7B/7C gates. Practical testing is deferred until final acceptance.

## Batch 7B — shared transaction authority foundation

The protected Windows branch workspace now provides a lock-bound immutable operation scope, explicit stock-location selection and generation rotation on branch/location change. `ConnectedBranchTransactionAuthority` adapts that scope to existing POS, purchase receipt, expense and inventory authorities, checks the signed grant and current staff identity/permission and rejects stale commits. Purchasing fails closed when secondary purchase payment/inventory privileges are absent from the signed grant. This adapter remains unregistered: host session replacement, database identity verification, scoped service construction and safe outbox routing still require integration. No tenant records are migrated or modified by this commit.

The explicit `ConnectedBranchReadServices` composition now connects protected scope and current staff permissions to the existing branch database queries. It exposes no legacy service, raw DbContext, or write operations. Transaction-adapter tests cover stale branch/location commits and staff logout. Production/normal host registration and mutation exposure remain blocked until scoped synchronization and session lifecycle are wired. No existing data or pending outbox rows are rewritten.

## Batch 7C — scoped sync generation fence

The signed workspace now exposes its verified revision. `ConnectedBranchSyncScope` derives a generation from the live signed branch and current staff session. The sidecar's active authority includes the generation; its durable checkpoint key remains unchanged. A delayed page from before A→B→A cannot overwrite the new selection. Duplicate server identities reject an entire page. Regression fixtures exercise same-branch re-selection and preserve checkpoints. This does not authorize operational pushes or modify the tenant-wide outbox; operational materialization and exact acknowledgement integration remain outstanding. Legacy preview scopes without a generation remain only for compatibility with existing isolated fixtures.

### Exact original sale acknowledgement

`BranchOriginalSaleOutbox` selects only pending completed sales whose exact persisted actor, tenant, local sale, location and key match the current signed scope and active database. It preserves the original payload and rejects altered, unowned or unsupported work. Acknowledgement checks the exact outbox record again in a SQLite write transaction and commits while holding the workspace lock. No deletion, legacy repair or reattribution is performed. It remains explicitly composed rather than registered in normal startup; verified transport/token binding, end-to-end scoped push/pull orchestration and operational materialization are still required.

### Explicit sale push composition

`ConnectedBranchSalePush` captures the signed workspace generation, checks the protected bearer digest and exact actor/device/activation, reads original eligible events through `IBranchOriginalSaleOutbox`, and routes only scoped sale pushes through `BranchCloudSync`. It rechecks the pinned session before acknowledgement. The push-only adapter rejects all operational pull methods. Synthetic regressions cover lost-response retry and token/generation replacement. Operational pull materialization, live host registration and non-sale events remain separate gates; no production startup or legacy outbox migration is enabled.

### Scoped incoming stock-location metadata

`ConnectedBranchStockMetadataPull` pins the exact protected bearer, branch generation and inventory read permission before requesting the fixed stock-location stream. `ConnectedBranchStockMetadataStore` independently revalidates the local database identity, current staff and signed grant, then commits through the existing atomic metadata writer. The opt-in writer can provision only its dedicated cursor table inside that transaction. New stock-location creation, stock quantity updates, financial materialization and unsupported streams remain blocked; no legacy bulk materializer is invoked. Added first-page regression coverage. This is an isolated pull component, not the normal operational host integration.

### Linked inventory balance review

`ScopedBranchBalanceReconciliation` checks the current signed generation, verified local database and independently corroborated batch linkage, compares exact local/remote quantities, and classifies matches, unresolved local work or differences requiring explicit review. Unknown/ambiguous or deleted remote records are rejected. Pending or conflicting events and staged adjustments block a clear reconciliation result. This is a read-only snapshot, not approval to change stock; the existing approved baseline importer remains the only opt-in creation path. No financial materialization or automated inventory balance overwrites are enabled. Added classification regressions; full scoped end-to-end acceptance is pending.

### Financial header reconciliation checkpoint

`ScopedBranchFinancialReconciliation` provides read-only comparison of sale headers by original idempotency key, exact location, date, status, currency, total, paid and due. The local query validates current staff, signed workspace, database identity and generation; unresolved local outbox work blocks clean results. Header equality deliberately does not certify payment lines, journal entries or full accounting reconciliation. The authenticated remote-header adapter, expense/payment and journal reconciliation, safe operational materialization, and host integration remain open. No financial records or cursors are modified. Inventory review commit 2fd53d208116c97ce7c6691a946f90e03be8867b passed desktop-ci run 48009569590.

## Combined 7C/7D/7E development checkpoint

Previous financial header commit 23e1dcdb1cc664360c8ed571a00d4e607bab92c8 passed desktop-ci run 48010333436. Added a guarded expense header and exact two-line journal posting review; reversed or incomplete postings cannot certify a match. LAN assignment objects are now bound to the client session generation (even same-token re-login invalidates the old object), and server preview checks cloud expiry. The three-language report/transfer preview disables language changes during requests and clears both results on any request failure. This is still an isolated preview: full payment-line comparison, authenticated remote financial parsing, operational LAN writes, durable transfer command UI and host integration remain open. No production activation or financial mutations performed.

### Combined desktop startup and transfer UI integration

Previous combined commit 42472a3193c4a7dab3dc6f0606d9f4fce4de0a26 passed desktop-ci run 48012578018. Authenticated staging startup now offers actual existing-database scoped reads (inventory/sales/receipts/expenses/ledger) through a read-only SQLite connection, fresh signed grant, current staff permissions and verified identity. No database initializer or unrestricted host is started. Added explicit online approval/dispatch and protected pending-command recovery via the existing durable coordinator; no automatic submission or implicit retry with a new key. Legacy release startup is unchanged. Still open: full POS/purchase/expense write and sync host integration, LAN operational transaction authority, request and partial receive UI, full accounting materialization and practical acceptance. No production modifications made.

### Consolidated transfer controls and transaction composition

Previous commit 1e209dac43a6d071e728a376062ff0139006a24a passed desktop-ci run 48013856366. Added staging request and partial receive forms with explicit quantities, remaining-balance validation, exact intent review and durable original-key retry. A pending command must be explicitly selected before retry; new inputs cannot silently replace it. Request input currently requires verified server batch IDs; no automatic local-to-server ID inference. Added default-off narrow `ConnectedBranchTransactionServices` composition for POS checkout, complete purchase and expense posting only; existing transaction guards remain in force and expired staff sessions are rejected. It is not registered in normal startup and does not replace the requirement for durable transaction UI intents, verified database provisioning, LAN write enforcement or full financial/stock sync. Practical and production activation remain excluded.

### Durable local transaction submission checkpoint

Previous commit bfcdb87a2ace9d83da3ceb10bce7ccfecda87a12 passed desktop-ci run 48014615794. Added default-off `DurableBranchTransactionJournal` to persist exact POS, purchase and expense requests in a dedicated table in the verified operational database before any mutation. It binds actor/activation/device/database/branch/location/revision and derives stable keys from the original intent ID. Explicit retry reads the original request only and invokes the guarded transaction services through a pinned selection generation. A crash after posting but before recording confirmation leaves a retryable intent; no automatic submission or re-keying. This implementation needs CI and real SQLite regression tests for the journal itself, and is not yet bound to operational UI or LAN. No production database is changed by the source commit.

### Transaction recovery rehearsal and SQLite regression

Previous commit 945c1c381ee2dae8cc9903653b75cd11f6b7a964 passed desktop-ci 48015527889. Added a real SQLite expense regression that rejects modified intent reuse and cross-branch retry, interrupts confirmation after expense/journal commit, then reopens and retries the original key without duplicating posting. The authenticated preview now offers explicit pending-local-command recovery only if a separately provisioned `branch-transaction-rehearsal.sqlite` exists beside the normal DB and its verified instance ID differs from the normal DB. No automatic copy, migration, or creation of this rehearsal database, and no normal database write path. It requires fresh signed grants, current staff and exact location selection. Normal transaction entry UI, LAN writes and complete sync remain open. Latest CI and practical tests pending.
