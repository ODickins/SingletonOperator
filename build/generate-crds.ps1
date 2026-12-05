#!/usr/bin/env pwsh
#Requires -Version 7.3
<#
.SYNOPSIS
  Generates the Singleton CRD and the operator ClusterRole rules from the C# types and copies
  them into the Helm chart.
.PARAMETER Check
  Generate into a temporary directory and fail if the chart differs (for CI).
#>
[CmdletBinding()]
param([switch] $Check)

. "$PSScriptRoot/common.ps1"
$dotnet = Get-Dotnet

$generated = @('templates/crd-singletons.yaml', 'files/clusterrole-rules.yaml')
$target = if ($Check) { Join-Path ([IO.Path]::GetTempPath()) "singleton-crdgen-$([Guid]::NewGuid().ToString('N'))" } else { $ChartDir }

try {
    Write-Step 'Building CRD generator'
    & $dotnet build (Join-Path $RepoRoot 'build/CrdGen/CrdGen.csproj') -c Release --nologo -v quiet | Out-Host

    Write-Step "Generating into $target"
    & $dotnet run --project (Join-Path $RepoRoot 'build/CrdGen/CrdGen.csproj') -c Release --no-build -- $target | Out-Host

    if (-not $Check) { return }

    $drift = @()
    foreach ($file in $generated) {
        $expected = Get-Content (Join-Path $target $file) -Raw
        $actualPath = Join-Path $ChartDir $file
        $actual = if (Test-Path $actualPath) { Get-Content $actualPath -Raw } else { '' }
        if ($expected -ne $actual) { $drift += $file }
    }
    if ($drift) {
        foreach ($file in $drift) {
            Write-Host "--- drift in charts/singleton-operator/$file" -ForegroundColor Red
            # git diff --no-index exits 1 when the files differ; that is the expected case here.
            $PSNativeCommandUseErrorActionPreference = $false
            git --no-pager diff --no-index -- (Join-Path $ChartDir $file) (Join-Path $target $file) | Out-Host
            $PSNativeCommandUseErrorActionPreference = $true
        }
        throw "Chart is out of date with the C# types. Run build/generate-crds.ps1 and commit the result."
    }
    Write-Host 'Chart CRD and RBAC rules match the C# types.' -ForegroundColor Green
}
finally {
    if ($Check -and (Test-Path $target)) { Remove-Item $target -Recurse -Force }
}
