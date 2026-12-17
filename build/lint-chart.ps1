#!/usr/bin/env pwsh
#Requires -Version 7.3
<#
.SYNOPSIS
  helm lint (strict) and kubeconform validation of the rendered chart, for every value combination
  that changes which objects render, plus checks of the one-install-per-cluster safeguards.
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
    'everything-on'     = @('--set', 'metrics.serviceMonitor.enabled=true', '--set', 'networkPolicy.enabled=true', '--set', 'nodeLossRecovery.enabledByDefault=true', '--set', 'nodeLossRecovery.timeoutSeconds=60', '--set', 'podAntiAffinity=hard', '--set', 'image.digest=sha256:0000000000000000000000000000000000000000000000000000000000000000')
    'network-policy-narrowed' = @('--set', 'networkPolicy.enabled=true', '--set', 'networkPolicy.apiServer.cidrs={10.0.0.10/32,fd00::10/128}', '--set', 'networkPolicy.apiServer.ports={6443}', '--set-json', 'networkPolicy.dns.to=[]', '--set-json', 'networkPolicy.metrics.from=[{"namespaceSelector":{"matchLabels":{"kubernetes.io/metadata.name":"monitoring"}},"podSelector":{"matchLabels":{"app.kubernetes.io/name":"prometheus"}}}]')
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
# Splits a rendered stream into documents and returns those of one kind. Wrap calls in @(): a
# single document comes back as a string, and indexing a string gives its first character.
function Get-RenderedDocs([string[]] $templateArgs, [string] $kind) {
    $rendered = (helm template test $ChartDir --namespace singleton-system @common @templateArgs) -join "`n"
    @($rendered -split '(?m)^---\s*$' | Where-Object { $_ -match "(?m)^kind:\s*$kind\s*$" })
}

# Leader election: the Role grants get/update on one Lease name only, and that name must be the one
# KubeOps derives from OPERATOR_NAME ("<OPERATOR_NAME>-leader", KubernetesLeaderElectorFactory).
# If the two drift apart the operator can never acquire the Lease and no replica ever leads.
Write-Step 'leader-election Role matches the Lease the operator uses'
foreach ($naming in @(@(), @('--set', 'fullnameOverride=custom'), @('--set', 'nameOverride=renamed'))) {
    $deployment = @(Get-RenderedDocs $naming 'Deployment')
    $operatorName = [regex]::Match($deployment[0], '(?m)-\s*name:\s*OPERATOR_NAME\s*\n\s*value:\s*"?([^"\s]+)"?').Groups[1].Value
    if (-not $operatorName) { throw "OPERATOR_NAME not found in the Deployment ($($naming -join ' '))." }
    $role = @(Get-RenderedDocs $naming 'Role' | Where-Object { $_ -match 'leader-election' })
    if ($role.Count -ne 1) { throw "Expected one leader-election Role, found $($role.Count)." }
    $rules = [regex]::Matches($role[0], '(?ms)^\s*-\s*apiGroups:.*?verbs:\s*\[[^\]]*\]')
    $scoped = @($rules | Where-Object { $_.Value -match 'resourceNames' })
    $unscoped = @($rules | Where-Object { $_.Value -notmatch 'resourceNames' })
    if ($rules.Count -ne 2 -or $scoped.Count -ne 1) { throw "Expected one unscoped and one name-scoped lease rule, got:`n$($role[0])" }
    if ($unscoped[0].Value -notmatch 'verbs:\s*\["create"\]') { throw "The unscoped lease rule must grant create only:`n$($unscoped[0].Value)" }
    if ($scoped[0].Value -notmatch 'verbs:\s*\["get",\s*"update"\]') { throw "The name-scoped lease rule must grant get and update only:`n$($scoped[0].Value)" }
    $leaseName = [regex]::Match($scoped[0].Value, 'resourceNames:\s*\["([^"]+)"\]').Groups[1].Value
    if ($leaseName -ne "$operatorName-leader") { throw "Role names Lease '$leaseName' but the operator uses '$operatorName-leader' ($($naming -join ' '))." }
}

# NetworkPolicy: absent by default; when on, it selects exactly the operator pods, denies everything
# else in both directions, and opens only the metrics port (ingress) and API server/DNS (egress).
Write-Step 'NetworkPolicy'
if (Get-RenderedDocs @() 'NetworkPolicy') { throw 'NetworkPolicy must not render by default (networkPolicy.enabled=false).' }
$selector = [regex]::Match(@(Get-RenderedDocs @() 'Deployment')[0], '(?ms)^  selector:\s*\n\s*matchLabels:\s*\n(.*?)\n  \S').Groups[1].Value.Trim()
function Assert-Policy([string] $name, [string[]] $templateArgs, [scriptblock] $check) {
    $docs = @(Get-RenderedDocs $templateArgs 'NetworkPolicy')
    if ($docs.Count -ne 1) { throw "NetworkPolicy case '$name': expected one NetworkPolicy, found $($docs.Count)." }
    $doc = $docs[0]
    $podSelector = [regex]::Match($doc, '(?ms)^  podSelector:\s*\n\s*matchLabels:\s*\n(.*?)\n  \S').Groups[1].Value.Trim()
    if (($podSelector -replace '\s+', ' ') -ne ($selector -replace '\s+', ' ')) { throw "NetworkPolicy case '$name': podSelector does not match the Deployment selector:`n$podSelector`nvs`n$selector" }
    if ($doc -notmatch '(?m)^  policyTypes:\s*\n\s*- Ingress\s*\n\s*- Egress') { throw "NetworkPolicy case '$name': must restrict both Ingress and Egress." }
    if ($doc -notmatch '(?ms)port: 53\s*\n\s*protocol: UDP\s*\n\s*- port: 53\s*\n\s*protocol: TCP') { throw "NetworkPolicy case '$name': DNS (53 UDP/TCP) egress missing." }
    & $check $doc
}
Assert-Policy 'defaults' @('--set', 'networkPolicy.enabled=true') {
    param($doc)
    if ($doc -notmatch '(?m)^  ingress: \[\]') { throw "NetworkPolicy case 'defaults': ingress must be empty (deny) when metrics.from is empty." }
    if ($doc -notmatch '(?ms)- ports:\s*\n\s*- port: 443\s*\n\s*protocol: TCP\s*\n\s*- port: 6443\s*\n\s*protocol: TCP') { throw "NetworkPolicy case 'defaults': API server egress (TCP 443, 6443) missing." }
    if ($doc -match 'ipBlock') { throw "NetworkPolicy case 'defaults': no ipBlock expected without apiServer.cidrs." }
    if ($doc -notmatch 'k8s-app: kube-dns') { throw "NetworkPolicy case 'defaults': DNS egress must default to kube-dns." }
}
Assert-Policy 'narrowed' @('--set', 'networkPolicy.enabled=true', '--set', 'metrics.port=9090', '--set', 'networkPolicy.apiServer.cidrs={10.0.0.10/32}', '--set-json', 'networkPolicy.metrics.from=[{"ipBlock":{"cidr":"192.168.0.0/16"}}]') {
    param($doc)
    if ($doc -notmatch '(?ms)^  ingress:\s*\n\s*- from:\s*\n\s*- ipBlock:\s*\n\s*cidr: 192\.168\.0\.0/16\s*\n\s*ports:\s*\n\s*- port: 9090\s*\n\s*protocol: TCP') { throw "NetworkPolicy case 'narrowed': ingress must allow only metrics.from on the metrics port (9090):`n$doc" }
    if ($doc -notmatch '(?ms)- port: 6443\s*\n\s*protocol: TCP\s*\n\s*to:\s*\n\s*- ipBlock:\s*\n\s*cidr: "10\.0\.0\.10/32"') { throw "NetworkPolicy case 'narrowed': API server egress must be limited to apiServer.cidrs:`n$doc" }
}

# Image reference precedence (templates/_helpers.tpl): explicit digest > explicit tag > the
# release's pin from the Chart.yaml annotations (only on the annotated repository) > appVersion tag.
# The pin is stamped into scratch copies of the chart by build/set-chart-release.ps1, the script the
# release workflow runs, so these cases also test that script. Two releases are stamped to prove
# that values from an older release (helm upgrade --reuse-values, or a values file copied from
# helm show values) cannot carry the older release's digest into a newer chart.
Write-Step 'image reference precedence'
$publishedRepo = 'ghcr.io/example/singleton-operator'
$userRepo = 'registry.example.com/singleton-operator'
$userDigest = 'sha256:' + ('1' * 64)
$oldDigest = 'sha256:' + ('2' * 64)
$newDigest = 'sha256:' + ('3' * 64)
$releaseScratch = Join-Path ([IO.Path]::GetTempPath()) "singleton-release-$([guid]::NewGuid().ToString('N'))"
try {
    function New-ReleaseChart([string] $version, [string] $digest, [string] $image = $publishedRepo) {
        $dir = Join-Path $releaseScratch $version
        New-Item -ItemType Directory -Path $dir | Out-Null
        Copy-Item -Recurse (Join-Path $ChartDir '*') $dir
        & (Join-Path $PSScriptRoot 'set-chart-release.ps1') -Chart $dir -Version $version -Image $image -Digest $digest
        $dir
    }
    $oldChart = New-ReleaseChart '0.2.0' $oldDigest
    $newChart = New-ReleaseChart '0.3.0' $newDigest

    # OCI references are lowercase; PowerShell's -match ignores case, so the script must use -cmatch.
    $badCases = @(
        @{ Version = '0.0.1'; Image = 'GHCR.io/example/singleton-operator'; Digest = $newDigest }
        @{ Version = '0.0.2'; Image = $publishedRepo; Digest = 'sha256:' + ('A' * 64) }
    )
    foreach ($bad in $badCases) {
        $rejected = $false
        try { New-ReleaseChart $bad.Version $bad.Digest $bad.Image | Out-Null }
        catch { $rejected = $_.Exception.Message -match '^Not an image repository|^Not a sha256 digest' }
        if (-not $rejected) { throw "set-chart-release.ps1 accepted an upper-case reference: $($bad.Image)@$($bad.Digest)." }
    }

    # All of 0.2.0's values, as helm show values prints them. helm upgrade --reuse-values of a 0.2.0
    # release renders the newer chart with these same values (0.2.0's defaults plus the user's).
    $oldValues = Join-Path $releaseScratch 'values-0.2.0.yaml'
    helm show values $oldChart | Set-Content $oldValues

    function Get-RenderedImage([string] $chart, [string[]] $templateArgs) {
        $rendered = helm template test $chart --namespace singleton-system --show-only templates/deployment.yaml @templateArgs
        $lines = @($rendered | Where-Object { $_ -match '^\s+image: ' })
        if ($lines.Count -ne 1) { throw "Expected one image line, found $($lines.Count)." }
        $lines[0].Trim()
    }
    $imageCases = @(
        @{ Name = 'release default: the pin'; Chart = $newChart; Args = @(); Expect = "$publishedRepo@$newDigest" }
        @{ Name = 'digest wins over tag and pin'; Chart = $newChart; Args = @('--set', "image.digest=$userDigest", '--set', 'image.tag=v9'); Expect = "$publishedRepo@$userDigest" }
        @{ Name = 'tag wins over pin'; Chart = $newChart; Args = @('--set', 'image.tag=v9'); Expect = "${publishedRepo}:v9" }
        @{ Name = 'own repository and tag ignore pin'; Chart = $newChart; Args = @('--set', "image.repository=$userRepo", '--set', 'image.tag=dev'); Expect = "${userRepo}:dev" }
        @{ Name = 'pin not used for another repository'; Chart = $newChart; Args = @('--set', "image.repository=$userRepo"); Expect = "${userRepo}:0.3.0" }
        @{ Name = 'older release values reused: newer pin'; Chart = $newChart; Args = @('-f', $oldValues); Expect = "$publishedRepo@$newDigest" }
        @{ Name = 'source chart (no pin): appVersion'; Chart = $ChartDir; Args = @('--set', "image.repository=$publishedRepo"); Expect = "${publishedRepo}:$(([regex]::Match((Get-Content (Join-Path $ChartDir 'Chart.yaml') -Raw), '(?m)^appVersion:\s*"?([^"\s]+)"?')).Groups[1].Value)" }
    )
    foreach ($case in $imageCases) {
        $actual = Get-RenderedImage $case.Chart $case.Args
        $expected = "image: `"$($case.Expect)`""
        if ($actual -ne $expected) { throw "Image case '$($case.Name)': expected '$expected', got '$actual'." }
    }
}
finally {
    Remove-Item -Recurse -Force $releaseScratch -ErrorAction SilentlyContinue
}

# One install per cluster: every cluster-scoped object must have the same name whatever the release
# name, namespace or name overrides, so a second install collides with the first (Helm refuses to
# adopt another release's object) instead of adding a second pod policy that locks both out.
Write-Step 'cluster-scoped object names are release-independent'
$clusterScoped = 'ClusterRole', 'ClusterRoleBinding', 'ValidatingAdmissionPolicy', 'ValidatingAdmissionPolicyBinding', 'CustomResourceDefinition'
function Get-ClusterScopedNames([string[]] $templateArgs) {
    $rendered = (helm template @templateArgs $ChartDir @common) -join "`n"
    $names = foreach ($doc in $rendered -split '(?m)^---\s*$') {
        $kind = [regex]::Match($doc, '(?m)^kind:\s*(\S+)').Groups[1].Value
        if ($kind -notin $clusterScoped) { continue }
        $name = [regex]::Match($doc, '(?m)^metadata:\s*\n(?:[ ]{2,}.*\n)*?[ ]{2}name:\s*(\S+)').Groups[1].Value
        if (-not $name) { throw "No metadata.name found in a rendered $kind." }
        "$kind/$name"
    }
    @($names | Sort-Object)
}
$reference = Get-ClusterScopedNames @('singleton-operator', '--namespace', 'singleton-system')
foreach ($other in @(
        @('other', '--namespace', 'team-a'),
        @('x', '--namespace', 'singleton-system', '--set', 'fullnameOverride=custom'),
        @('y', '--namespace', 'team-b', '--set', 'nameOverride=renamed'))) {
    $names = Get-ClusterScopedNames $other
    if (Compare-Object $reference $names) {
        throw "Cluster-scoped names depend on the release ($($other -join ' ')):`n  expected $($reference -join ', ')`n  got      $($names -join ', ')"
    }
}
if ($reference.Count -lt 9) { throw "Expected at least 9 cluster-scoped objects, found: $($reference -join ', ')" }

# The install-time guard against a second install reads the cluster with lookup, which returns
# nothing under helm template. Its decision is a separate helper: render it in a scratch chart
# with fake lookup results and check which objects count as another install.
Write-Step 'second-install guard decision'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "singleton-guard-$([guid]::NewGuid().ToString('N'))"
try {
    New-Item -ItemType Directory -Path (Join-Path $scratch 'templates') | Out-Null
    Set-Content (Join-Path $scratch 'Chart.yaml') "apiVersion: v2`nname: guard-test`nversion: 0.0.0"
    Copy-Item (Join-Path $ChartDir 'templates/_helpers.tpl') (Join-Path $scratch 'templates/')
    Set-Content (Join-Path $scratch 'templates/result.yaml') @'
# result=[{{ include "singleton-operator.foreignInstall" (dict "objects" .Values.objects "releaseName" .Release.Name "releaseNamespace" .Release.Namespace) }}]
'@
    function New-FakeObject([string] $kind, [string] $name, [string] $partOf, [string] $release, [string] $namespace) {
        $metadata = [ordered]@{ name = $name }
        if ($partOf) { $metadata.labels = @{ 'app.kubernetes.io/part-of' = $partOf } }
        if ($release) { $metadata.annotations = @{ 'meta.helm.sh/release-name' = $release; 'meta.helm.sh/release-namespace' = $namespace } }
        [ordered]@{ kind = $kind; metadata = $metadata }
    }
    $own = New-FakeObject 'ClusterRole' 'singleton-operator' 'singleton-operator' 'mine' 'ops'
    $unrelated = New-FakeObject 'ClusterRole' 'admin' '' '' ''
    $unrelatedHelm = New-FakeObject 'ClusterRole' 'cert-manager' 'cert-manager' 'cm' 'cert-manager'
    $cases = @(
        @{ Name = 'empty cluster'; Objects = @(); Expect = '' }
        @{ Name = 'own release (upgrade, or a reinstall that left nothing)'; Objects = @($own, $unrelated, $unrelatedHelm); Expect = '' }
        @{ Name = 'other release name'; Objects = @($own, (New-FakeObject 'ValidatingAdmissionPolicy' 'singleton-operator-singleton-pods' 'singleton-operator' 'b' 'ops')); Expect = 'ValidatingAdmissionPolicy singleton-operator-singleton-pods belongs to Helm release b in namespace ops' }
        @{ Name = 'same release name, other namespace'; Objects = @((New-FakeObject 'ClusterRoleBinding' 'singleton-operator' 'singleton-operator' 'mine' 'elsewhere')); Expect = 'ClusterRoleBinding singleton-operator belongs to Helm release mine in namespace elsewhere' }
        @{ Name = 'not installed by Helm'; Objects = @((New-FakeObject 'ClusterRole' 'singleton-operator-edit' 'singleton-operator' '' '')); Expect = 'ClusterRole singleton-operator-edit was not installed by Helm' }
    )
    foreach ($case in $cases) {
        $valuesFile = Join-Path $scratch 'values-case.json'
        @{ objects = $case.Objects } | ConvertTo-Json -Depth 10 | Set-Content $valuesFile
        $out = (helm template mine $scratch --namespace ops -f $valuesFile) -join "`n"
        $actual = [regex]::Match($out, 'result=\[(.*)\]').Groups[1].Value
        if ($actual -ne $case.Expect) { throw "Guard case '$($case.Name)': expected '$($case.Expect)', got '$actual'." }
    }
}
finally {
    Remove-Item -Recurse -Force $scratch -ErrorAction SilentlyContinue
}

Write-Host 'Chart lint and schema validation passed.' -ForegroundColor Green
