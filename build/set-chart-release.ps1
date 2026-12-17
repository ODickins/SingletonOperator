#!/usr/bin/env pwsh
#Requires -Version 7.3
<#
.SYNOPSIS
  Stamps a release into a copy of the chart: version and appVersion, the published image as the
  default image.repository, and the image pin (repository and digest of the signed multi-arch
  index) as Chart.yaml annotations.
.DESCRIPTION
  Used by the release workflow before it packages the chart, and by build/lint-chart.ps1 on scratch
  copies to test the result. The pin goes into Chart.yaml, not values.yaml, so that it always
  belongs to the chart version being installed (see the image helper in templates/_helpers.tpl).
  Every edit replaces one exact line of the source chart; the script fails rather than produce a
  chart where any of them is missing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Chart,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Image,
    [Parameter(Mandatory)] [string] $Digest
)

. "$PSScriptRoot/common.ps1"

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$') { throw "Not a SemVer version: '$Version'." }
if ($Image -cnotmatch '^[a-z0-9]+([._-][a-z0-9]+)*(:[0-9]+)?(/[a-z0-9]+([._-][a-z0-9]+)*)+$') { throw "Not an image repository: '$Image'." }
if ($Digest -cnotmatch '^sha256:[a-f0-9]{64}$') { throw "Not a sha256 digest: '$Digest'." }

# Replaces each pattern in the file exactly once; any pattern matching no line or several lines is
# an error. Patterns are anchored, whole-line regexes.
function Set-Lines([string] $path, [System.Collections.Specialized.OrderedDictionary] $edits) {
    $lines = [string[]] (Get-Content -LiteralPath $path)
    foreach ($pattern in $edits.Keys) {
        $hits = @(for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match $pattern) { $i } })
        if ($hits.Count -ne 1) { throw "Expected exactly one line matching '$pattern' in $path, found $($hits.Count)." }
        $lines[$hits[0]] = $edits[$pattern]
    }
    Set-Content -LiteralPath $path -Value $lines
}

Set-Lines (Join-Path $Chart 'Chart.yaml') ([ordered]@{
        '^version: .*$'                                  = "version: $Version"
        '^appVersion: .*$'                               = "appVersion: `"$Version`""
        '^  odickins\.github\.io/image-repository: ""$' = "  odickins.github.io/image-repository: `"$Image`""
        '^  odickins\.github\.io/image-digest: ""$'     = "  odickins.github.io/image-digest: `"$Digest`""
    })
Set-Lines (Join-Path $Chart 'values.yaml') ([ordered]@{
        '^  repository: ""$' = "  repository: $Image"
    })

# Read the result back the way Helm does, so a YAML slip cannot go unnoticed.
$metadata = (helm show chart $Chart) -join "`n"
foreach ($expected in @(
        "version: $Version",
        "appVersion: $Version",
        "odickins.github.io/image-repository: $Image",
        "odickins.github.io/image-digest: $Digest")) {
    if ($metadata -notmatch "(?m)^\s*$([regex]::Escape($expected))\s*$") { throw "helm show chart does not report '$expected' after stamping:`n$metadata" }
}
