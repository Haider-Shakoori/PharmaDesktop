# Windows release integrity preflight

Run the Windows release builder with `-RequireProductionKeys -RequireAuthenticode` for a candidate that may later be approved for distribution. A builder run without those mandatory checks is a development artifact, not release evidence. Obtain the approved code-signing identity through the release process, and configure its independently checked public certificate thumbprint as `DARMALTOON_SIGNING_CERT_THUMBPRINT`. Use the authorized CI secret store for existing signer credentials. Do not put a private key, PFX, or password in source control or output artifacts.

The signed path signs every packaged Windows EXE and installer, verifies Windows trust, checks the approved publisher and a timestamp, and then builds the artifact checksums. Verify signatures and SHA-256 checksums again on the final bytes before approval. Test failure on missing configuration, an unintended publisher and a modified artifact. No real signing or installer verification is evidenced by this change.

## Automatic updater release blocker

Manifest signature validation and package SHA-256 constrain the download, not the final application. The existing elevated Windows apply agent consumes a local JSON plan and extracted filesystem staging; the signed package is not independently verified in that process. Do not approve this unattended apply mechanism until the trusted installed runner and its constrained destinations have been verified, including independently authenticated package intake into an elevated-process-only staging area. Until then, use an approved separately verified signed installer and preserve the normal local backup/restore procedure.

A local machine administrator can still replace binaries and local policy enforcement. These controls provide distribution integrity, not a tamper-proof offline system.

The Windows desktop and updater entry points now refuse automatic apply of the older mutable apply plan. Download and verification are not permission to install. Leave the current production release in place; for a future approved deployment use only the signed installer from the approved release channel after verifying publisher, package checksum, backup and rollback. Keep automatic Windows updates disabled until an authenticated, protected apply path passes native acceptance.

## Independent trust preflight

The build now rejects a release public key that equals the committed license public key, noncanonical keys or versions, and floors greater than the build version. The same validation runs on the final packaged configuration. Automated Windows CI tests the preflight with synthetic public bytes without invoking packaging or signing. The generated inventory manifest explicitly remains `production_ready: false`; only independently approved signed-artifact acceptance can authorize distribution. Automatic installer handoff remains disabled.

## Runtime publisher verification

The permission-gated local installer verification action now also requires `DARMALTOON_SIGNING_CERT_SHA256` as an independently approved public certificate fingerprint embedded at build time. The verifier authenticates the manifest and artifact bytes, uses the Windows system PowerShell Authenticode provider (no user profile, literal path, no artifact execution) to require valid Windows trust and timestamp evidence plus the expected SHA-256 of the signing certificate, and rehashes under the original open read-only file handle before persisting the accepted version. Windows may consult revocation services during this explicit action. Missing pins disable the action; an untrusted or unsigned installer fails. The final production signing workflow requires both existing thumbprint and SHA-256 identity pins. This is verification only, not a secure elevated installer handoff or permission to execute. Positive real-signature verification and installed acceptance remain release gates; neither a local administrator nor arbitrary system trust replacement is within the threat boundary.
