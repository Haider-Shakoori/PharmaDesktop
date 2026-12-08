# Branch inventory identity matching

This writer-free candidate is disabled by default and is not registered in the
desktop host. It checks an authenticated `branch_sync_v1` inventory row for
the same scope, revision, authority generation, tenant, branch and location.
The Laravel ProductBatch feed contributes the exact server `id`,
`branch_id`, `stock_location_id` and a non-deleted row. It cannot establish
which existing local batch corresponds to that server ID.

An independently verified local linkage is required from an audited
reconciliation or a receipt from exact original materialization. Include the
tenant, local database instance, exact branch/location, actual local batch ID,
exact server ULID and reconciliation reference. Equal IDs, batch numbers,
medicine IDs/codes and quantities are not proof. No legacy batch can be
linked automatically by this matcher. Existing mappings cannot be overwritten
or silently moved, and duplicate ledger matches fail closed.

For a future persistence implementation, enforce installation-wide unique
keys on (database_instance_id, local_batch_id) and on
(database_instance_id, server_batch_ulid), with ASCII case collision checks.
Load the local batch and verify its actual branch and location from the local
operational database. Revalidate the authority generation, linkage and current
mappings inside the same guarded transaction as any queue insertion; separate
matcher calls or a stale snapshot do not provide atomicity. Scope grants and
feed protocol context must come from authenticated transport, not editable
inputs. A remap would require a separate audited reconciliation workflow;
there is no override in the matcher. No stock, checkpoints, queue, network,
schema or pending records are changed here.
