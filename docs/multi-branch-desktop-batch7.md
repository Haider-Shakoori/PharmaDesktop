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
