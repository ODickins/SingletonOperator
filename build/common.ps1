#Requires -Version 7.3
# Shared helpers for the build and test scripts. Dot-source: . "$PSScriptRoot/common.ps1"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$script:ChartDir = Join-Path $RepoRoot 'charts/singleton-operator'

function Get-RequiredSdkVersion {
    (Get-Content (Join-Path $RepoRoot 'global.json') -Raw | ConvertFrom-Json).sdk.version
}

# Finds a dotnet host that has the SDK pinned in global.json. The distro dotnet on PATH may be
# older; a user-local install in ~/.dotnet (dotnet-install.sh) is tried next.
function Get-Dotnet {
    $required = Get-RequiredSdkVersion
    $major = $required.Split('.')[0]
    $candidates = @()
    if ($env:DOTNET_ROOT) { $candidates += (Join-Path $env:DOTNET_ROOT 'dotnet') }
    $onPath = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($onPath) { $candidates += $onPath.Source }
    $candidates += (Join-Path $HOME '.dotnet/dotnet')
    foreach ($candidate in $candidates | Select-Object -Unique) {
        if (-not (Test-Path $candidate)) { continue }
        $sdks = & $candidate --list-sdks 2>$null
        if ($sdks | Where-Object { $_ -match "^$major\." }) {
            $env:DOTNET_ROOT = Split-Path $candidate -Parent
            return $candidate
        }
    }
    throw ".NET SDK $required not found. Install it (https://dot.net/v1/dotnet-install.sh --channel $major.0) or set DOTNET_ROOT."
}

function Assert-Tool([string] $name) {
    if (-not (Get-Command $name -ErrorAction SilentlyContinue)) {
        throw "'$name' is required but was not found on PATH."
    }
}

function Write-Step([string] $message) {
    Write-Host "==> $message" -ForegroundColor Cyan
}
