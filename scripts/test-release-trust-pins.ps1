$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'release-trust-pins.ps1')
$release = [Convert]::ToBase64String([byte[]](1..32))
$license = [Convert]::ToBase64String([byte[]](33..64))
Assert-IndependentReleasePins -ReleaseKey $release -MinimumVersion '2.0.4' -BuildVersion '2.0.5' -LicenseKey $license
Assert-IndependentReleasePins -ReleaseKey $release -MinimumVersion '2.0.5' -BuildVersion '2.0.5' -LicenseKey $license
$cases = @(
    @{ ReleaseKey = $license; MinimumVersion = '2.0.4'; BuildVersion = '2.0.5'; LicenseKey = $license },
    @{ ReleaseKey = ''; MinimumVersion = '2.0.4'; BuildVersion = '2.0.5'; LicenseKey = $license },
    @{ ReleaseKey = $release; MinimumVersion = ''; BuildVersion = '2.0.5'; LicenseKey = $license },
    @{ ReleaseKey = $release; MinimumVersion = '2.0.6'; BuildVersion = '2.0.5'; LicenseKey = $license },
    @{ ReleaseKey = $release; MinimumVersion = '2.00.4'; BuildVersion = '2.0.5'; LicenseKey = $license },
    @{ ReleaseKey = 'invalid'; MinimumVersion = '2.0.4'; BuildVersion = '2.0.5'; LicenseKey = $license },
    @{ ReleaseKey = $release; MinimumVersion = '2.0.4'; BuildVersion = '2.0.5'; LicenseKey = '' }
)
foreach ($case in $cases) {
    $rejected = $false
    try { Assert-IndependentReleasePins @case } catch { $rejected = $true }
    if (-not $rejected) { throw 'Invalid trust configuration was accepted.' }
}
Write-Host 'Independent public release trust pins: 9 cases passed; no packaging performed.'
