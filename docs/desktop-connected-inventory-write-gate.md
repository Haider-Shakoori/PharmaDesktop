# Default-off connected inventory write fence

An explicitly constructed branch-enabled InventoryService applies the same authenticated assignment, database, user and operation permission to opening stock, adjustments, and batch status updates at admission and SQLite commit. The signed scope must include the exact active stock location on the local branch. A changed scope rolls back business changes and the connected adjustment's pending record. The authority must serialize verified scope changes with the synchronous commit callback. It is not registered by any application host; normal and standalone behavior is unchanged.

Connected adjustments stage durable branch-labelled events in a separate SQLite table in the same transaction as their business rows and ledger. The legacy tenant-wide outbox never receives them. No uploader or automatic promotion is wired here, so connected adjustment sync is not yet enabled. Existing pending data is untouched. Opening stock and batch status retain their existing local-only behavior. Defaults provisioning and unscoped legacy reads remain explicitly denied in the branch-enabled service; use the separately scoped query surface.

This change is not a rollout switch. Validate all branch mutation, sync, reconciliation and forward/rollback paths before enabling it for any customer.
