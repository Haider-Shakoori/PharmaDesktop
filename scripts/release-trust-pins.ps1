# Pure preflight; does not sign, build, read secrets, or modify files.
function Assert-IndependentReleasePins {
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$ReleaseKey,
        [Parameter(Mandatory)][AllowEmptyString()][string]$MinimumVersion,
        [Parameter(Mandatory)][AllowEmptyString()][string]$BuildVersion,
        [Parameter(Mandatory)][AllowEmptyString()][string]$LicenseKey
    )
    foreach ($key in @($ReleaseKey, $LicenseKey)) {
        try {
            $raw = [Convert]::FromBase64String($key)
            if ($raw.Length -ne 32 -or [Convert]::ToBase64String($raw) -cne $key) {
                throw 'Invalid key.'
            }
        }
        catch { throw 'Expected independently approved canonical Ed25519 public keys.' }
    }
    if ($ReleaseKey -ceq $LicenseKey) {
        throw 'Release and licensing public trust keys must differ.'
    }
    $canonical = '\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z'
    if ($MinimumVersion -notmatch $canonical -or $BuildVersion -notmatch $canonical -or
        [version]$BuildVersion -lt [version]$MinimumVersion) {
        throw 'Expected canonical trusted minimum version not greater than the build version.'
    }
}
