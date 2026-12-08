# Branch stock metadata acceptance contract

The default-off, unregistered materializer changes only display name and
last-updated metadata of already-mapped active stock locations in an exact
authorized branch. A missing or ambiguous location, newer local metadata,
stale permission generation, or stale cursor rejects the entire page.
The materializer opens the existing immediate SQLite write transaction and
revalidates the standalone write guard during the branch authority commit.
The raw checkpoint command is enlisted in that exact transaction.
It never changes inventory quantities, branch assignments, receipt history,
or the pending sales outbox.

An explicitly prepared disposable operational SQLite database needs:

```sql
CREATE TABLE branch_stock_metadata_checkpoints (
  scope_key TEXT PRIMARY KEY NOT NULL,
  cursor TEXT NULL
);
```

Do not provision this automatically. The eventual host must capture a verified
device/session/tenant-selected branch grant, immutable backend stock location IDs,
and a new generation for every authority transition before fetching a page.
CommitMetadata must serialize revalidation of that exact grant and generation
with signed scope, session and branch changes, including A-to-B-to-A. The
materializer is not installed in the operational composition and no operational
push is enabled. Inventory/receipt materialization still requires explicit
offline movement reconciliation and separate branch-owned identity proof.
