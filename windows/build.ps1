# Tests, publishes and packages Montage for Windows. Windows PowerShell 5.1 or PowerShell 7.
# See README.md.
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [ValidateSet('x64', 'arm64')]
    [string[]]$Arch = @('x64', 'arm64')
)
$ErrorActionPreference = 'Stop'

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $args failed with exit code $LASTEXITCODE." }
}

Push-Location -LiteralPath $PSScriptRoot # global.json applies from here
$staging = $null
try {
    $props = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props')
    if ($props -notmatch '<MontageVersion>([0-9.]+)<') { throw 'MontageVersion not found in Directory.Build.props.' }
    $version = $Matches[1]

    # Packages from an earlier run must not pass for the result of this one.
    $dist = Join-Path $PSScriptRoot 'dist'
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    Get-ChildItem -LiteralPath $dist -File |
        Where-Object { $_.Name -like 'Montage-Setup-*.exe' -or $_.Name -like 'Montage-*-windows-*.zip' -or
            $_.Name -eq 'SHA256SUMS' } |
        Remove-Item -Force

    if (-not $SkipTests) {
        Invoke-DotNet test tests/Montage.Core.Tests -c Release
        if ($env:OS -eq 'Windows_NT') { Invoke-DotNet test tests/Montage.Windows.Tests -c Release }
    }

    $staging = Join-Path $dist ('.staging-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $staging | Out-Null
    $sums = ''

    foreach ($target in $Arch) {
        $name = "Montage-Setup-$version-$target.exe"
        $published = Join-Path $staging "publish-$target"
        $setup = Join-Path $staging $name
        Invoke-DotNet publish src/Montage.Windows -c Release -r "win-$target" '-p:DebugType=none' -o $published
        Copy-Item -LiteralPath (Join-Path $published 'Montage.exe') -Destination $setup
        $hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
        $sums += "$hash  $name`n"
    }

    # Nothing reaches dist until every architecture has succeeded.
    [IO.File]::WriteAllText((Join-Path $staging 'SHA256SUMS'), $sums, [Text.Encoding]::ASCII)
    Get-ChildItem -LiteralPath $staging -File | Sort-Object Extension -Descending | Move-Item -Destination $dist
    Write-Host "Packages are in ${dist}:"
    Write-Host $sums
}
finally {
    if ($staging -and (Test-Path -LiteralPath $staging)) { Remove-Item -LiteralPath $staging -Recurse -Force }
    Pop-Location
}
