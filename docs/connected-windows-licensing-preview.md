# Connected Windows licensing preview

The non-distributed `ConnectedLicensingPreview` build plus the explicit
`--connected-licensing-preview` command opens a localized activation and sign-in
window before the operational host initializes. Shipped configurations do not
compile the preview. The command returns without starting the normal host in a
shipped build. The preview stores only connected activation in a dedicated
Windows-user development profile and shows whether online authentication was
verified. It does not open or create a pharmacy database, start sync, grant
offline operational authority or save a signed-in session.

Do not distribute this configuration or enable the production activation
endpoint to test it. Use disposable subscriptions and keys against a separately
authorized test authority. This source slice does not supply a staging endpoint
or change routing. For native acceptance, arrange a disposable authority and
verify all three languages, first activation, restart and verification without
re-entering the key, blocked wrong mode, no database or queue creation, and
normal/shipped builds not exposing the preview.
