# Connected Windows licensing preview

The non-distributed `ConnectedLicensingPreview` build plus the explicit
`--connected-licensing-preview` command opens a localized activation and sign-in
window before the operational host initializes. Shipped configurations do not
compile the preview. The command returns without starting the normal host in a
shipped build. The preview stores only connected activation in a dedicated
Windows-user development profile and shows whether online authentication was
verified. It does not open or create a pharmacy database, start sync, grant
offline operational authority or save a signed-in session.

Do not distribute this configuration. Use a disposable authority via HTTPS at
`127.0.0.1` on an unprivileged port, with a test-only Ed25519 key and a local
TLS certificate whose SAN includes the IPv4 address. Place a
`connected-preview.json` configuration beside the preview executable:

```json
{
  "Port": 18443,
  "CertificateSha256": "<64 hex characters: SHA-256 of test TLS certificate DER>",
  "SigningPublicKey": "<base64 test Ed25519 public key>"
}
```

The preview refuses missing configuration and never falls back to production.
The test transport uses neither proxies nor redirects, verifies the certificate
name and validity period, and accepts a self-signed fixture only with its exact
certificate pin. It retains the existing signed activation and sign-in checks.
No test authority or certificates are installed by this source change.

Native acceptance remains: boot a disposable authority and verify all three
languages, first activation, restart and verification without re-entering the
key, rejection of wrong enrollment mode and wrong certificate, no database or
queue creation, and shipped builds not exposing the preview.
