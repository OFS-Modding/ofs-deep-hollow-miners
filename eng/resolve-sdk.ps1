param([string]$Version = '0.3.0')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$packages = Join-Path $root '.packages'
$target = Join-Path $packages "OFS.Sdk.$Version.nupkg"
$expected = '07ccdd42a28aee20462dabd62e474453d51c5f6b0aa011ec6b52bcb2c0a63563'
New-Item -ItemType Directory -Path $packages -Force | Out-Null
if (-not (Test-Path -LiteralPath $target)) {
    $url = "https://github.com/OFS-Modding/ofs-sdk/releases/download/v$Version/OFS.Sdk.$Version.nupkg"
    Invoke-WebRequest -Uri $url -OutFile $target
}
$actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expected) { throw "OFS SDK package digest mismatch: $actual" }
Write-Host "OFS SDK $Version ready."
