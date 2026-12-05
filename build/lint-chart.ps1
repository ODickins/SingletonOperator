#!/usr/bin/env pwsh
#Requires -Version 7.3
<#
.SYNOPSIS
  helm lint (strict) and kubeconform validation of the rendered chart, for every value combination
  that changes which objects render.
#>
[CmdletBinding()]
param(
    [string] $KubernetesVersion = '1.33.0'
)

. "$PSScriptRoot/common.ps1"
Assert-Tool helm
Assert-Tool kubeconform

# image.repository has no default (there is no public image); every variant sets one.
$common = @('--set', 'image.repository=registry.example.com/singleton-operator')
$variants = [ordered]@{
    'defaults'          = @()
    'everything-on'     = @('--set', 'metrics.serviceMonitor.enabled=true', '--set', 'nodeLossRecovery.enabledByDefault=true', '--set', 'nodeLossRecovery.timeoutSeconds=60', '--set', 'podAntiAffinity=hard', '--set', 'image.digest=sha256:0000000000000000000000000000000000000000000000000000000000000000')
    'everything-off'    = @('--set', 'crds.install=false', '--set', 'admissionPolicy.enabled=false', '--set', 'podDisruptionBudget.enabled=false', '--set', 'metrics.service.enabled=false', '--set', 'rbac.create=false', '--set', 'rbac.aggregateToUserRoles=false', '--set', 'serviceAccount.create=false', '--set', 'serviceAccount.name=existing')
}

foreach ($name in $variants.Keys) {
    $values = $common + $variants[$name]
    Write-Step "helm lint --strict ($name)"
    helm lint $ChartDir --strict @values | Out-Host

    Write-Step "kubeconform ($name)"
    # ServiceMonitor is a third-party CRD: validate it against the community CRD catalog.
    # CustomResourceDefinition is skipped: the kubeconform catalog has no standalone schema for it
    # (JSONSchemaProps is recursive). test/e2e.ps1 validates the CRD against a real API server.
    helm template test $ChartDir --namespace singleton-system @values |
        kubeconform -strict -summary -skip CustomResourceDefinition `
            -kubernetes-version $KubernetesVersion `
            -schema-location default `
            -schema-location 'https://raw.githubusercontent.com/datreeio/CRDs-catalog/main/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json' |
        Out-Host
}
Write-Host 'Chart lint and schema validation passed.' -ForegroundColor Green
