<#
.SYNOPSIS
  Code signing for the Windows build (dot-sourced by package-windows.ps1). See docs/code-signing.md.
.DESCRIPTION
  Two ways, chosen by what is configured (parameters of package-windows.ps1 or environment variables):
    * Certificate in the Windows certificate store (OV/EV, also on a USB token):  -SignThumbprint / VODIA_SIGN_THUMBPRINT
    * Microsoft Azure Artifact Signing (formerly Trusted Signing):  -SignArtifactMetadata + -SignArtifactDlib
      / VODIA_SIGN_ARTIFACT_METADATA + VODIA_SIGN_ARTIFACT_DLIB (sign-in via az login / environment, not here)
  Nothing configured: the build stays unsigned (warning). No secret is passed or stored by this script.
#>

function New-SigningConfig {
    param([string]$Thumbprint, [string]$ArtifactMetadata, [string]$ArtifactDlib, [string]$TimestampUrl, [switch]$TestCertificate)
    $Thumbprint = ($Thumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant() # copied from certmgr with spaces / invisible chars
    if ($Thumbprint -and ($ArtifactMetadata -or $ArtifactDlib)) { throw "Signing: use either a certificate thumbprint or Artifact Signing, not both" }
    if (-not $Thumbprint -and -not $ArtifactMetadata -and -not $ArtifactDlib) { return $null }

    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    $signtool = Get-ChildItem $kits -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } | Sort-Object { [version]($_.Directory.Parent.Name -replace '[^0-9.]', '') } | Select-Object -Last 1
    if (-not $signtool) { throw "Signing: signtool.exe not found (install the Windows SDK signing tools)" }

    if ($Thumbprint) {
        if ($Thumbprint.Length -ne 40) { throw "Signing: certificate thumbprint must have 40 hex digits" }
        $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue | Where-Object Thumbprint -eq $Thumbprint | Select-Object -First 1
        if (-not $cert) { throw "Signing: certificate $Thumbprint not found in CurrentUser\My or LocalMachine\My" }
        if (-not $cert.HasPrivateKey) { throw "Signing: certificate $Thumbprint has no private key on this computer (token plugged in?)" }
        if (-not ($cert.EnhancedKeyUsageList.ObjectId -contains "1.3.6.1.5.5.7.3.3")) { throw "Signing: certificate $Thumbprint is not a code-signing certificate" }
        if ($cert.NotAfter -lt (Get-Date)) { throw "Signing: certificate $Thumbprint expired on $($cert.NotAfter)" }
        $machineStore = $cert.PSParentPath -like "*LocalMachine*"
        $signArgs = @("sign", "/sha1", $Thumbprint, "/fd", "SHA256", "/td", "SHA256", "/tr", $(if ($TimestampUrl) { $TimestampUrl } else { "http://timestamp.digicert.com" }), "/d", "4TS CTI für Vodia")
        if ($machineStore) { $signArgs += "/sm" }
        return [pscustomobject]@{ Tool = $signtool.FullName; Args = $signArgs; Mode = "certificate $Thumbprint ($($cert.Subject))"; Thumbprint = $Thumbprint; Test = [bool]$TestCertificate }
    }

    if (-not ($ArtifactMetadata -and $ArtifactDlib)) { throw "Signing: Artifact Signing needs both the metadata.json and the Azure.CodeSigning.Dlib.dll path" }
    if (-not (Test-Path -LiteralPath $ArtifactMetadata)) { throw "Signing: Artifact Signing metadata not found: $ArtifactMetadata" }
    if (-not (Test-Path -LiteralPath $ArtifactDlib)) { throw "Signing: Artifact Signing dlib not found: $ArtifactDlib" }
    $signArgs = @("sign", "/fd", "SHA256", "/td", "SHA256", "/tr", $(if ($TimestampUrl) { $TimestampUrl } else { "http://timestamp.acs.microsoft.com" }),
              "/d", "4TS CTI für Vodia", "/dlib", (Resolve-Path -LiteralPath $ArtifactDlib).Path, "/dmdf", (Resolve-Path -LiteralPath $ArtifactMetadata).Path)
    return [pscustomobject]@{ Tool = $signtool.FullName; Args = $signArgs; Mode = "Azure Artifact Signing"; Thumbprint = $null; Test = $false }
}

function Invoke-CodeSigning {
    param($Config, [string[]]$Files)
    if (-not $Config) { return }
    foreach ($f in $Files) { if (-not [IO.File]::Exists($f)) { throw "Signing: file not found: $f" } } # .NET: copes with 8.3 short paths
    Write-Host "Signing $($Files.Count) file(s) with $($Config.Mode)"
    & $Config.Tool @($Config.Args + $Files)
    if ($LASTEXITCODE) { throw "Signing failed (signtool exit $LASTEXITCODE)" }
    foreach ($f in $Files) {
        $sig = Get-AuthenticodeSignature -LiteralPath $f
        if (-not $sig.SignerCertificate) { throw "Signing: $f has no signature" }
        if ($Config.Thumbprint -and $sig.SignerCertificate.Thumbprint -ne $Config.Thumbprint) { throw "Signing: $f is signed by another certificate" }
        if (-not $sig.TimeStamperCertificate) { throw "Signing: $f has no timestamp (the signature would expire with the certificate)" }
        if ($Config.Test) {
            # Pipeline check with a self-signed certificate: present and from the right certificate is enough.
            Write-Host ("  {0}: signed (test certificate, {1})" -f (Split-Path $f -Leaf), $sig.Status)
        } elseif ($sig.Status -ne "Valid") {
            throw "Signing: $f signature is $($sig.Status): $($sig.StatusMessage)"
        } else {
            Write-Host ("  {0}: signed, valid, timestamped" -f (Split-Path $f -Leaf))
        }
    }
}
