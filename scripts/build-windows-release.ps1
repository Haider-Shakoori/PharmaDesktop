param(
    [string]$Version = "1.0.13",
    [ValidateSet("win-x64")]
    [string]$RuntimeIdentifier = "win-x64",
    [string]$Configuration = "Release",
    [string]$OutputDirectory = "artifacts/windows",
    [switch]$RequireProductionKeys,
    [switch]$RequireAuthenticode,
    [switch]$RequireLicensingV2ReleasePins,
    [switch]$SkipDashboardScreenshot,
    [switch]$ConnectedOnlineOnly
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$expectedSigner = ([string]$env:DARMALTOON_SIGNING_CERT_THUMBPRINT).Trim()
$publisherSha256 = ([string]$env:DARMALTOON_SIGNING_CERT_SHA256).Trim().ToLowerInvariant()
if (($RequireLicensingV2ReleasePins -or $publisherSha256 -ne '') -and $publisherSha256 -notmatch '\A[0-9a-f]{64}\z') {
    throw 'A canonical independently approved Windows publisher SHA-256 certificate pin is required.'
}
if ($RequireAuthenticode -and (
    [string]::IsNullOrWhiteSpace($env:DARMALTOON_SIGNING_PFX_BASE64) -or
    $expectedSigner -notmatch '\A[0-9a-fA-F]{40}\z'
)) {
    throw 'Signed release packaging requires the signing identity and an independently configured signer thumbprint.'
}

# Public verification pins are independently approved build inputs, not
# private signing material. Never silently enable v2 with incomplete pins.
$releaseKey = ([string]$env:DARMALTOON_RELEASE_PUBLIC_KEY_B64).Trim()
$releaseMinimum = ([string]$env:DARMALTOON_RELEASE_MINIMUM_VERSION).Trim()
$releasePins = @()
. (Join-Path $PSScriptRoot 'release-trust-pins.ps1')
if ($RequireLicensingV2ReleasePins -or $releaseKey -ne '' -or $releaseMinimum -ne '') {
    $committedSettings = Get-Content (Join-Path $PSScriptRoot '../src/BusinessOS.Pharmacy.Desktop/appsettings.json') -Raw | ConvertFrom-Json
    Assert-IndependentReleasePins -ReleaseKey $releaseKey -MinimumVersion $releaseMinimum -BuildVersion $Version -LicenseKey ([string]$committedSettings.BusinessOS.Licensing.SigningPublicKey)
    $releasePins = @(
        "-p:DarmaltoonReleasePublicKey=$releaseKey",
        "-p:DarmaltoonReleaseMinimumVersion=$releaseMinimum",
        "-p:DarmaltoonPublisherSha256=$publisherSha256"
    )
}
if ($RequireLicensingV2ReleasePins -and -not $RequireAuthenticode) {
    throw 'A production v2 release requires independently verified Authenticode signing.'
}

$connectedPins = @()
if ($ConnectedOnlineOnly) {
    if (-not $RequireLicensingV2ReleasePins -or -not $RequireAuthenticode -or $Configuration -ne 'Release') {
        throw 'Connected-only packaging requires approved release trust, Authenticode, and Release configuration.'
    }
    $connectedKey = ([string]$env:DARMALTOON_CONNECTED_SIGNING_PUBLIC_KEY_B64).Trim()
    try { $connectedBytes = [Convert]::FromBase64String($connectedKey) }
    catch { throw 'Independently approved connected licensing public key must be Base64.' }
    if ($connectedBytes.Length -ne 32 -or [Convert]::ToBase64String($connectedBytes) -cne $connectedKey -or $connectedKey -ceq $releaseKey) {
        throw 'Connected licensing key must be a canonical 32-byte public key independent of release signing.'
    }
    if ($OutputDirectory -eq 'artifacts/windows') { $OutputDirectory = 'artifacts/windows-connected' }
    $connectedPins = @('-p:DarmaltoonEnableConnectedOnline=true', '-p:DarmaltoonConnectedOnly=true', "-p:DarmaltoonConnectedSigningPublicKey=$connectedKey")
}
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$desktopProject = Join-Path $repoRoot "src/BusinessOS.Pharmacy.Desktop/BusinessOS.Pharmacy.Desktop.csproj"
$serverProject = Join-Path $repoRoot "src/BusinessOS.Pharmacy.LocalServer/BusinessOS.Pharmacy.LocalServer.csproj"
$updaterProject = Join-Path $repoRoot "src/BusinessOS.Pharmacy.Updater/BusinessOS.Pharmacy.Updater.csproj"
$installerScript = Join-Path $repoRoot "packaging/windows/Darmaltoon.iss"
$appIcon = Join-Path $repoRoot "src/BusinessOS.Pharmacy.Desktop/Assets/Darmaltoon.ico"
$serviceRegistrationScript = Join-Path $repoRoot "scripts/register-darmaltoon-local-server-service.ps1"
$outputRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot $OutputDirectory))
$workRoot = Join-Path $outputRoot "_work"
$publishRoot = Join-Path $workRoot "publish"
$desktopPublish = Join-Path $publishRoot "desktop"
$serverPublish = Join-Path $publishRoot "server"
$updaterPublish = Join-Path $publishRoot "updater"

if (Test-Path $outputRoot) { Remove-Item $outputRoot -Recurse -Force }
New-Item -ItemType Directory -Path $outputRoot, $workRoot, $publishRoot | Out-Null

function Find-Iscc {
    if (-not [string]::IsNullOrWhiteSpace($env:INNO_SETUP_COMPILER) -and (Test-Path $env:INNO_SETUP_COMPILER)) {
        return $env:INNO_SETUP_COMPILER
    }
    $candidates = @(
        (Join-Path $env:ProgramFiles "Inno Setup 7\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        (Join-Path ([Environment]::GetFolderPath("ProgramFilesX86")) "Inno Setup 6\ISCC.exe"),
        (Join-Path ([Environment]::GetFolderPath("ProgramFilesX86")) "Inno Setup 7\ISCC.exe")
    )
    return $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

function Assert-ReleaseVerificationKeys($settings) {
    $licenseKey = [string]$settings.BusinessOS.Licensing.SigningPublicKey
    $updateKey = [string]$settings.BusinessOS.Updater.SigningPublicKeyPem

    if ([string]::IsNullOrWhiteSpace($licenseKey) -or [string]::IsNullOrWhiteSpace($updateKey)) {
        throw "Release packaging requires the committed Darmaltoon license and update verification public keys."
    }

    try {
        $licenseBytes = [Convert]::FromBase64String($licenseKey.Trim())
    }
    catch {
        throw "BusinessOS:Licensing:SigningPublicKey in appsettings.json is not valid Base64."
    }

    if ($licenseBytes.Length -ne 32) {
        throw "BusinessOS:Licensing:SigningPublicKey must decode to exactly 32 bytes."
    }

    try {
        $rsa = [Security.Cryptography.RSA]::Create()
        $rsa.ImportFromPem($updateKey.Trim())
        $rsa.Dispose()
    }
    catch {
        throw "BusinessOS:Updater:SigningPublicKeyPem in appsettings.json is not a valid RSA public key."
    }
}

function Set-ReleaseConfiguration([string]$payloadRoot) {
    $settingsPath = Join-Path $payloadRoot "appsettings.json"
    $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json

    # These are public verification keys, not secrets. They are intentionally pinned
    # in the released appsettings.json. Do not let CI secret values silently replace
    # them, because an incorrectly pasted repository secret can make the desktop app
    # fail before the activation screen is shown.
    Assert-ReleaseVerificationKeys $settings

    $settings | ConvertTo-Json -Depth 12 | Set-Content -Path $settingsPath -Encoding utf8

    # Re-read the exact file that will be packaged and validate it again.
    $writtenSettings = Get-Content $settingsPath -Raw | ConvertFrom-Json
    Assert-ReleaseVerificationKeys $writtenSettings
    if ($releasePins.Count -gt 0) {
        Assert-IndependentReleasePins -ReleaseKey $releaseKey -MinimumVersion $releaseMinimum -BuildVersion $Version -LicenseKey ([string]$writtenSettings.BusinessOS.Licensing.SigningPublicKey)
    }
}

function Find-SignTool {
    $kits = Join-Path ([Environment]::GetFolderPath("ProgramFilesX86")) "Windows Kits/10/bin"
    if (-not (Test-Path $kits)) { return $null }
    return Get-ChildItem $kits -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "\\x64\\signtool\.exe$" } |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}

function Sign-File([string]$path) {
    if ([string]::IsNullOrWhiteSpace($env:DARMALTOON_SIGNING_PFX_BASE64)) { return }
    $signTool = Find-SignTool
    if ([string]::IsNullOrWhiteSpace($signTool)) { throw "Windows SignTool was not found." }
    $pfxPath = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllBytes($pfxPath, [Convert]::FromBase64String($env:DARMALTOON_SIGNING_PFX_BASE64))
        & $signTool sign /fd SHA256 /td SHA256 /tr "http://timestamp.digicert.com" /f $pfxPath /p $env:DARMALTOON_SIGNING_PFX_PASSWORD $path
        if ($LASTEXITCODE -ne 0) { throw "Code signing failed for $path" }

        & $signTool verify /pa /all /tw $path
        if ($LASTEXITCODE -ne 0) { throw "Authenticode verification failed for $path" }

        if ($RequireAuthenticode) {
            $signature = Get-AuthenticodeSignature -LiteralPath $path
            if ($signature.Status -ne 'Valid' -or
                $null -eq $signature.SignerCertificate -or
                $null -eq $signature.TimeStamperCertificate -or
                $signature.SignerCertificate.Thumbprint -ne $expectedSigner) {
                throw "Authenticode verification did not find the expected timestamped publisher for $path"
            }
            if ($publisherSha256 -ne '' -and [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($signature.SignerCertificate.RawData)).ToLowerInvariant() -cne $publisherSha256) {
                throw "Authenticode certificate SHA-256 pin differs for $path"
            }
        }
    }
    finally {
        Remove-Item -LiteralPath $pfxPath -Force
    }
}

$iscc = Find-Iscc
if ([string]::IsNullOrWhiteSpace($iscc)) { throw "Inno Setup compiler ISCC.exe was not found." }

if (-not [string]::IsNullOrWhiteSpace($env:INNO_SETUP_LICENSE_KEY)) {
    New-Item -Path "HKCU:\Software\Jordan Russell\Inno Setup" -Force | Out-Null
    Set-ItemProperty -Path "HKCU:\Software\Jordan Russell\Inno Setup" -Name LicenseKey -Value $env:INNO_SETUP_LICENSE_KEY
}

dotnet publish $desktopProject -c $Configuration -r $RuntimeIdentifier --self-contained true -p:Version=$Version -p:PublishReadyToRun=true -p:PublishSingleFile=false @releasePins @connectedPins -o $desktopPublish
if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed." }
if (-not $ConnectedOnlineOnly) {
dotnet publish $updaterProject -c $Configuration -r $RuntimeIdentifier --self-contained true -p:Version=$Version -p:PublishReadyToRun=true -p:PublishSingleFile=false -o $updaterPublish
if ($LASTEXITCODE -ne 0) { throw "Updater publish failed." }
$embeddedUpdater = Join-Path $desktopPublish "Updater"
New-Item -ItemType Directory -Path $embeddedUpdater | Out-Null
Copy-Item (Join-Path $updaterPublish "*") $embeddedUpdater -Recurse -Force
dotnet publish $serverProject -c $Configuration -r $RuntimeIdentifier --self-contained true -p:Version=$Version -p:PublishReadyToRun=true -p:PublishSingleFile=false -o $serverPublish
if ($LASTEXITCODE -ne 0) { throw "Local server publish failed." }
}

$requiredFiles = @((Join-Path $desktopPublish "Darmaltoon.exe"))
if (-not $ConnectedOnlineOnly) {
    $requiredFiles += (Join-Path $updaterPublish "BusinessOS.Pharmacy.Updater.exe"), (Join-Path $serverPublish "BusinessOS.Pharmacy.LocalServer.exe")
}
foreach ($required in $requiredFiles) {
    if (-not (Test-Path $required)) { throw "Required Windows publish artifact is missing: $required" }
}

$modes = @(
    @{ Mode = "Standalone"; Label = "Standalone"; File = "Standalone" },
    @{ Mode = "Server"; Label = "Main Pharmacy Server"; File = "MainServer" },
    @{ Mode = "Client"; Label = "Client Terminal"; File = "ClientTerminal" }
)
if ($ConnectedOnlineOnly) { $modes = @(@{ Mode = 'ConnectedOnline'; Label = 'Connected Online'; File = 'ConnectedOnline' }) }
$releaseFiles = @()

foreach ($item in $modes) {
    $mode = $item.Mode
    $label = $item.Label
    $fileLabel = $item.File
    $modeRoot = Join-Path $workRoot $fileLabel
    $payloadRoot = Join-Path $modeRoot "payload"
    New-Item -ItemType Directory -Path $payloadRoot | Out-Null
    Copy-Item (Join-Path $desktopPublish "*") $payloadRoot -Recurse -Force
    Set-Content -Path (Join-Path $payloadRoot "deployment-default.txt") -Value $mode -Encoding ascii

    if ($mode -eq "Server") {
        $serverTarget = Join-Path $payloadRoot "Server"
        New-Item -ItemType Directory -Path $serverTarget | Out-Null
        Copy-Item (Join-Path $serverPublish "*") $serverTarget -Recurse -Force
        Copy-Item $serviceRegistrationScript (Join-Path $serverTarget "register-service.ps1") -Force
    }

    Set-ReleaseConfiguration $payloadRoot
    if ($mode -eq "Server") {
        $desktopConfig = Get-Content (Join-Path $payloadRoot "appsettings.json") -Raw | ConvertFrom-Json
        $serverConfig = Get-Content (Join-Path $serverTarget "appsettings.json") -Raw | ConvertFrom-Json
        if ($serverConfig.BusinessOS.Licensing.SigningPublicKey -cne $desktopConfig.BusinessOS.Licensing.SigningPublicKey) {
            throw "Packaged LAN and Desktop license verification public keys must match."
        }
    }
    Get-ChildItem $payloadRoot -Filter *.exe -Recurse | ForEach-Object { Sign-File $_.FullName }

    $setupBase = "Darmaltoon-$fileLabel-Setup-$Version-$RuntimeIdentifier"
    & $iscc "/DMyAppVersion=$Version" "/DSourceDir=$payloadRoot" "/DDeploymentMode=$mode" "/DModeLabel=$label" "/DOutputDir=$outputRoot" "/DOutputBaseFilename=$setupBase" "/DAppIconFile=$appIcon" $installerScript
    if ($LASTEXITCODE -ne 0) { throw "Installer compilation failed for $mode." }

    $setup = Join-Path $outputRoot "$setupBase.exe"
    if (-not (Test-Path $setup)) { throw "Installer did not produce $setup" }
    Sign-File $setup

    $releaseFiles += $setup
    # Do not create a connected self-update ZIP until edition-aware updater
    # manifests and migration/rollback checks have been verified.
    if ($ConnectedOnlineOnly) { continue }

    $portable = Join-Path $outputRoot "Darmaltoon-$fileLabel-$Version-$RuntimeIdentifier.zip"
    Compress-Archive -Path (Join-Path $payloadRoot "*") -DestinationPath $portable -CompressionLevel Optimal
    $releaseFiles += $portable
}

$checksums = foreach ($file in $releaseFiles) {
    "$((Get-FileHash $file -Algorithm SHA256).Hash)  $([IO.Path]::GetFileName($file))"
}
$checksums | Set-Content (Join-Path $outputRoot "SHA256SUMS.txt") -Encoding ascii

$manifest = [ordered]@{
    product = "Darmaltoon"
    publisher = "Darmaltoon"
    version = $Version
    runtime = $RuntimeIdentifier
    self_contained = $true
    release_pins_configured = ($releasePins.Count -gt 0)
    authenticode_required = [bool]$RequireAuthenticode
    connected_online_only = [bool]$ConnectedOnlineOnly
    production_ready = $false
    generated_at = [DateTimeOffset]::UtcNow.ToString("O")
    artifacts = $releaseFiles | ForEach-Object {
        $info = Get-Item $_
        [ordered]@{ file = $info.Name; bytes = $info.Length; sha256 = (Get-FileHash $_ -Algorithm SHA256).Hash }
    }
}
$manifest | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $outputRoot "release-manifest.json") -Encoding utf8

if (-not $SkipDashboardScreenshot -and -not $ConnectedOnlineOnly) {
    # Render the real current WPF dashboard on Windows and package it as a CI artifact.
    $dashboardScreenshot = Join-Path $outputRoot "dashboard-real.png"
    $dashboardScreenshotZip = Join-Path $outputRoot "dashboard-real.zip"
    dotnet run --project (Join-Path $repoRoot "tools/DashboardScreenshot/DashboardScreenshot.csproj") -c Release -- $dashboardScreenshot
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $dashboardScreenshot)) {
        throw "Real dashboard screenshot capture failed."
    }
    Compress-Archive -Path $dashboardScreenshot -DestinationPath $dashboardScreenshotZip -CompressionLevel Optimal -Force
}

Get-ChildItem $outputRoot -File | Sort-Object Name | Format-Table Name, Length -AutoSize
