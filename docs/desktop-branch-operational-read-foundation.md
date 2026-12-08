# Desktop connected branch read foundation

The connected branch query surface intentionally is not registered by the legacy or standalone host. Its composition requires a connected authority that checks signed membership, selected branch, the app-owned access stamp, local database identity and a named operation permission on every call. Without this authority the caller must refuse connected operations, not fall back to legacy services.

Coverage: stock batches (consistent direct and stock-location branch), sale summaries and by-ID lookup, goods receipts, expenses and posted journal lines with location ownership. Unlabelled data does not appear. Query results are discarded if the authority changes during the read. The balances of mixed-branch journals are **not** derived from whole journal headers and must not be treated as a finished financial report.

Not yet covered: legacy operational screens, POS and other write transactions (including raw SQLite commands), records without a persisted branch fact such as purchase orders and supplier payments, stock transfers, full financial reports, LAN enforcement and permission-scoped sync. No restrictions should be enabled against a real installation from this foundation alone. Implement explicit dimension migrations, commit-time guards and end-to-end checks before enabling connected operational access.
