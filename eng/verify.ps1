param([string]$ManagerPath = '')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    & (Join-Path $PSScriptRoot 'resolve-sdk.ps1')
    dotnet build -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    if (-not [string]::IsNullOrWhiteSpace($ManagerPath)) {
        & ([IO.Path]::GetFullPath($ManagerPath)) mod validate (Join-Path $root 'artifacts\dist')
        if ($LASTEXITCODE -ne 0) { throw 'Manifest validation failed.' }
    }
    Write-Host 'Verification passed.'
}
finally { Pop-Location }

