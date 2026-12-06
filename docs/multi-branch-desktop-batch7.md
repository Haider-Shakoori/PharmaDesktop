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
branch-to-location mapping and permission set. It does not authorize an offline
operation by itself. A protected grant store with persistent trusted-time checks,
integration into the operational session, branch-aware transactional sync storage,
dimensionless/raw finance and purchasing writes, stock transfers, and LAN
authorization must be verified before enabling restrictions.

The authenticated desktop client also understands opt-in branch financial totals
and a transfer status list. It includes the exact selected branch and scope
revision, discarding replies after a branch change. These are read-only
contracts, not a transfer writer or an operational dashboard.
