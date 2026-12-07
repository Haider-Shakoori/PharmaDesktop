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
with `users.manage`, not simply a role display name. Approval issuance and its
live adapter are still required; the signed store is not registered in normal
startup and has no production issuer. Its current signature format uses a
separately supplied RSA public key; it is not the existing Ed25519 offline grant
protocol and must not be represented as an interoperable backend contract.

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

- Implement administrator approval issuance, revocation and the current-authority
  adapter against the existing authenticated backend contracts; align signature
  serialization before wiring a producer to the durable store.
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
