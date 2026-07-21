param([string]$Version = '0.2.4')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$packages = Join-Path $root '.packages'
$target = Join-Path $packages "OFS.Sdk.$Version.nupkg"
$expected = '5c9c5dd27c36ddf3218b9274654cc287e0b23bd41024d958e50078a1c7a5b6cf'
New-Item -ItemType Directory -Path $packages -Force | Out-Null
if (-not (Test-Path -LiteralPath $target)) {
    $url = "https://github.com/OFS-Modding/ofs-sdk/releases/download/v$Version/OFS.Sdk.$Version.nupkg"
    Invoke-WebRequest -Uri $url -OutFile $target
}
$actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expected) { throw "OFS SDK package digest mismatch: $actual" }
Write-Host "OFS SDK $Version ready."

