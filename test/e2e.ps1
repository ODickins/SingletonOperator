#!/usr/bin/env pwsh
#Requires -Version 7.3
<#
.SYNOPSIS
  End-to-end tests on kind. Builds the image, loads it into kind, installs the operator with the
  Helm chart only, and checks the Singleton guarantees against a real cluster.
.PARAMETER ClusterName
  kind cluster to use. Created from test/kind-config.yaml if it does not exist.
.PARAMETER SkipBuild
  Use the already-built image instead of running docker build.
.PARAMETER DeleteCluster
  Delete the kind cluster when done (also on failure).
.PARAMETER WithExample
  Also run examples/uptime-kuma.yaml for real (pulls a ~150 MB image). By default the example is
  only validated with a server-side dry run.
#>
[CmdletBinding()]
param(
    [string] $ClusterName = 'singleton-e2e',
    [string] $Image = 'singleton-operator',
    [string] $Tag = 'e2e',
    [switch] $SkipBuild,
    [switch] $DeleteCluster,
    [switch] $WithExample
)

. "$PSScriptRoot/../build/common.ps1"
# Kubernetes JSON omits empty fields (deletionTimestamp, ownerReferences, ...). Strict mode would
# turn every probe of an optional field into an exception, which Wait-Until reads as "not yet".
Set-StrictMode -Off
foreach ($tool in 'docker', 'kind', 'kubectl', 'helm') { Assert-Tool $tool }

$Release = 'singleton-operator'
$OperatorNs = 'singleton-system'
$TestNs = "e2e-$([Guid]::NewGuid().ToString('N').Substring(0, 6))"
$Context = "kind-$ClusterName"
$Lease = "$Release-leader"
$script:Results = [System.Collections.Generic.List[object]]::new()

# ---- helpers ------------------------------------------------------------------------------------

function kc {
    # kubectl against the e2e cluster only; throws on non-zero exit. Pipeline input (manifests)
    # is forwarded to kubectl's stdin explicitly: a function does not do that by itself.
    if ($MyInvocation.ExpectingInput) { $input | & kubectl --context $Context @args }
    else { & kubectl --context $Context @args }
}

function Invoke-AllowFailure([scriptblock] $Command) {
    # Runs a native command that is expected to fail; returns @{ ExitCode; Output }.
    $PSNativeCommandUseErrorActionPreference = $false
    $output = & $Command 2>&1 | Out-String
    return @{ ExitCode = $LASTEXITCODE; Output = $output }
}

function Wait-Until([scriptblock] $Condition, [string] $Description, [int] $TimeoutSeconds = 120, [double] $IntervalSeconds = 1) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        try { if (& $Condition) { return } } catch { Write-Verbose $_ }
        Start-Sleep -Seconds $IntervalSeconds
    }
    throw "Timed out after ${TimeoutSeconds}s waiting for: $Description"
}

function Assert-True([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "Assertion failed: $Message" }
}

function Invoke-Test([string] $Name, [scriptblock] $Body) {
    Write-Step "TEST: $Name"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try {
        & $Body
        $script:Results.Add([pscustomobject]@{ Test = $Name; Result = 'PASS'; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1); Detail = '' })
        Write-Host "PASS: $Name" -ForegroundColor Green
    }
    catch {
        $script:Results.Add([pscustomobject]@{ Test = $Name; Result = 'FAIL'; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1); Detail = $_.Exception.Message })
        Write-Host "FAIL: $Name - $($_.Exception.Message)" -ForegroundColor Red
        Write-Diagnostics
    }
}

function Write-Diagnostics {
    Write-Host '--- diagnostics ---' -ForegroundColor Yellow
    $PSNativeCommandUseErrorActionPreference = $false
    kubectl --context $Context get sgl,pods,pvc -n $TestNs -o wide 2>&1 | Out-Host
    kubectl --context $Context get events -n $TestNs --sort-by=.lastTimestamp 2>&1 | Select-Object -Last 15 | Out-Host
    kubectl --context $Context logs -n $OperatorNs -l app.kubernetes.io/name=singleton-operator --tail=30 --prefix 2>&1 | Out-Host
}

function Get-Json([string[]] $KubectlArgs) {
    kc @KubectlArgs -o json | ConvertFrom-Json -Depth 64
}

function Get-SingletonPods([string] $Name) {
    @((Get-Json @('get', 'pods', '-n', $TestNs, '-l', "odickins.github.io/singleton=$Name")).items)
}

function Get-Phase([string] $Name) {
    kc get sgl $Name -n $TestNs -o 'jsonpath={.status.phase}'
}

function Wait-SingletonRunning([string] $Name, [int] $TimeoutSeconds = 180) {
    Wait-Until -Description "Singleton $Name Running with a ready pod" -TimeoutSeconds $TimeoutSeconds -Condition {
        if ((Get-Phase $Name) -ne 'Running') { return $false }
        $pods = Get-SingletonPods $Name
        $pods.Count -eq 1 -and -not $pods[0].metadata.deletionTimestamp -and
            ($pods[0].status.conditions | Where-Object { $_.type -eq 'Ready' -and $_.status -eq 'True' })
    }
}

function New-SingletonManifest([string] $Name, [string] $Message = 'v1', [bool] $Retain = $true, [int] $Grace = 8, [switch] $ExtraVolume, [string] $ClaimName) {
    $retainOnDelete = if ($Retain) { 'true' } else { 'false' }
    # spec.storage: the operator creates each claim and mounts it at mountPath in every container.
    $extraClaim = if ($ExtraVolume) { "`n    - name: cache`n      size: 32Mi`n      mountPath: /cache`n      retainOnDelete: $retainOnDelete`n      accessModes: [ReadWriteOnce]" } else { '' }
    $claimNameLine = if ($ClaimName) { "`n      claimName: $ClaimName" } else { '' }
    # The container ignores SIGTERM, so every pod takes the full grace period to terminate.
    # That makes any overlap between old and new pod observable.
    @"
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: $Name
  namespace: $TestNs
spec:
  storage:
    - name: data
      size: 64Mi
      mountPath: /data
      retainOnDelete: $retainOnDelete
      accessModes: [ReadWriteOnce]$claimNameLine$extraClaim
  template:
    metadata:
      labels:
        app: $Name
    spec:
      terminationGracePeriodSeconds: $Grace
      containers:
        - name: main
          image: busybox:1.37
          env:
            - name: MESSAGE
              value: "$Message"
          command: ["sh", "-c", "trap '' TERM; echo `$MESSAGE > /data/message; while true; do sleep 1; done"]
          resources:
            requests: { cpu: 5m, memory: 8Mi }
            limits: { memory: 32Mi }
"@
}

function Apply([string] $Manifest) {
    $Manifest | kc apply -f - | Out-Host
}

# ---- setup --------------------------------------------------------------------------------------

try {
    if (-not ((kind get clusters 2>$null) -contains $ClusterName)) {
        Write-Step "Creating kind cluster $ClusterName"
        kind create cluster --name $ClusterName --config (Join-Path $PSScriptRoot 'kind-config.yaml') --wait 180s | Out-Host
    }

    if (-not $SkipBuild) {
        & (Join-Path $RepoRoot 'build/build-image.ps1') -Image $Image -Tag $Tag
    }
    Write-Step "Loading $Image`:$Tag into kind"
    kind load docker-image "$Image`:$Tag" --name $ClusterName | Out-Host
    # Best effort: cache the test image on the nodes so pod starts are not dominated by pulls.
    # kind cannot import multi-platform indexes from Docker's containerd image store; the nodes
    # then pull busybox themselves.
    $preload = Invoke-AllowFailure { docker pull -q busybox:1.37; kind load docker-image busybox:1.37 --name $ClusterName }
    if ($preload.ExitCode -ne 0) { Write-Host 'busybox preload skipped; nodes will pull it.' }

    Write-Step 'Resetting cluster state from previous runs'
    $PSNativeCommandUseErrorActionPreference = $false
    helm --kube-context $Context uninstall $Release -n $OperatorNs --wait 2>&1 | Out-Null
    kubectl --context $Context delete ns -l odickins.github.io/e2e=true --wait=true --timeout=180s 2>&1 | Out-Null
    kubectl --context $Context delete crd singletons.odickins.github.io --wait=true 2>&1 | Out-Null
    $PSNativeCommandUseErrorActionPreference = $true

    $installArgs = @(
        'upgrade', '--install', $Release, $ChartDir,
        '--kube-context', $Context, '-n', $OperatorNs, '--create-namespace',
        '--set', "image.repository=$Image", '--set', "image.tag=$Tag", '--set', 'image.pullPolicy=Never',
        '--wait', '--timeout', '180s')
    Write-Step 'helm upgrade --install (the only install path)'
    helm @installArgs | Out-Host

    kc create namespace $TestNs | Out-Host
    kc label namespace $TestNs odickins.github.io/e2e=true | Out-Host

    # ---- tests ----------------------------------------------------------------------------------

    Invoke-Test 'operator: two ready replicas on different nodes, one leader' {
        Wait-Until -Description 'two ready operator pods' -Condition {
            $pods = @((Get-Json @('get', 'pods', '-n', $OperatorNs, '-l', 'app.kubernetes.io/name=singleton-operator')).items |
                Where-Object { $_.status.conditions | Where-Object { $_.type -eq 'Ready' -and $_.status -eq 'True' } })
            $pods.Count -eq 2
        }
        $pods = (Get-Json @('get', 'pods', '-n', $OperatorNs, '-l', 'app.kubernetes.io/name=singleton-operator')).items
        $nodes = @($pods | ForEach-Object { $_.spec.nodeName } | Select-Object -Unique)
        Assert-True ($nodes.Count -eq 2) "replicas share a node: $($nodes -join ',')"
        # A Lease left by an earlier install names a pod that no longer exists until it expires.
        Wait-Until -Description 'a current operator pod holds the leader Lease' -TimeoutSeconds 60 -Condition {
            $holder = kc get lease $Lease -n $OperatorNs -o 'jsonpath={.spec.holderIdentity}'
            $pods.metadata.name -contains $holder
        }
    }

    Invoke-Test 'admission policies type-check cleanly' {
        # The API server type-checks CEL asynchronously and reports problems in status.
        Wait-Until -Description 'type checking done' -TimeoutSeconds 30 -Condition {
            $checked = @((Get-Json @('get', 'validatingadmissionpolicies', '-l', "app.kubernetes.io/instance=$Release")).items |
                Where-Object { $_.status.observedGeneration -eq $_.metadata.generation })
            $checked.Count -eq 3
        }
        $warnings = kc get validatingadmissionpolicies -l "app.kubernetes.io/instance=$Release" -o 'jsonpath={.items[*].status.typeChecking.expressionWarnings}'
        Assert-True ([string]::IsNullOrWhiteSpace($warnings)) "admission policy type-check warnings: $warnings"
    }

    Invoke-Test 'create: exactly one pod named after the Singleton, PVC bound' {
        Apply (New-SingletonManifest -Name 'web' -ExtraVolume)
        Wait-SingletonRunning 'web'
        $pods = Get-SingletonPods 'web'
        Assert-True ($pods.Count -eq 1) "expected 1 pod, found $($pods.Count)"
        Assert-True ($pods[0].metadata.name -eq 'web') "pod name is $($pods[0].metadata.name)"
        Assert-True ($pods[0].spec.restartPolicy -eq 'Always') 'restartPolicy is not Always'
        Assert-True ([bool]$pods[0].metadata.annotations.'odickins.github.io/template-hash') 'template-hash annotation missing'
        $owner = $pods[0].metadata.ownerReferences | Where-Object { $_.kind -eq 'Singleton' -and $_.controller }
        Assert-True ([bool]$owner) 'pod has no controller owner reference to the Singleton'
        Wait-Until -Description 'PVC web-data Bound' -Condition { (kc get pvc web-data -n $TestNs -o 'jsonpath={.status.phase}') -eq 'Bound' }
        $pvcOwners = kc get pvc web-data -n $TestNs -o 'jsonpath={.metadata.ownerReferences}'
        Assert-True ([string]::IsNullOrEmpty($pvcOwners)) 'retained PVC must not have an owner reference'
        # A second storage entry: its own claim, mounted next to the first.
        Wait-Until -Description 'PVC web-cache Bound' -Condition { (kc get pvc web-cache -n $TestNs -o 'jsonpath={.status.phase}') -eq 'Bound' }
        $mounts = @($pods[0].spec.containers[0].volumeMounts | ForEach-Object { "$($_.name)=$($_.mountPath)" })
        Assert-True ($mounts -contains 'data=/data' -and $mounts -contains 'cache=/cache') "mounts: $($mounts -join ', ')"
        $status = (Get-Json @('get', 'sgl', 'web', '-n', $TestNs)).status
        Assert-True ($status.podName -eq 'web') "status.podName is $($status.podName)"
        # kubectl get -o wide: the pod's node and IP.
        Wait-Until -Description 'status.nodeName and status.podIP match the pod' -TimeoutSeconds 60 -Condition {
            $pod = (Get-SingletonPods 'web')[0]
            $now = (Get-Json @('get', 'sgl', 'web', '-n', $TestNs)).status
            $now.nodeName -eq $pod.spec.nodeName -and $now.podIP -eq $pod.status.podIP -and $now.podIP
        }
        $wide = kc get sgl web -n $TestNs -o wide
        Assert-True ($wide[0] -match 'NODE' -and $wide[0] -match '\bIP\b') "-o wide headings: $($wide[0])"
        foreach ($type in 'Ready', 'PodScheduled', 'StorageBound', 'ClaimOwnership') {
            Assert-True ([bool]($status.conditions | Where-Object { $_.type -eq $type -and $_.status -eq 'True' })) "condition $type is not True"
        }
        $events = kc get events -n $TestNs --field-selector 'involvedObject.kind=Singleton,involvedObject.name=web' -o 'jsonpath={.items[*].reason}'
        Assert-True ($events -match 'PodCreated' -and $events -match 'ClaimCreated') "events: $events"
    }

    Invoke-Test 'metrics: leader exports Singleton metrics' {
        $leader = kc get lease $Lease -n $OperatorNs -o 'jsonpath={.spec.holderIdentity}'
        Wait-Until -Description 'singleton_phase{phase="Running"} >= 1 on the leader' -TimeoutSeconds 60 -Condition {
            $metrics = kc get --raw "/api/v1/namespaces/$OperatorNs/pods/${leader}:8080/proxy/metrics"
            ($metrics -match 'singleton_reconcile_total\{') -and
                [bool]($metrics | Select-String -Pattern '^singleton_phase\{phase="Running"\} ([0-9.]+)' | Where-Object { [double]$_.Matches[0].Groups[1].Value -ge 1 })
        }
    }

    Invoke-Test 'self-heal: a deleted pod comes back' {
        $before = (Get-SingletonPods 'web')[0]
        $restarts = [int](Get-Json @('get', 'sgl', 'web', '-n', $TestNs)).status.restartCount
        kc delete pod web -n $TestNs --wait=false | Out-Host
        Wait-Until -Description 'replacement pod with a new UID' -TimeoutSeconds 180 -Condition {
            $pods = Get-SingletonPods 'web'
            $pods.Count -eq 1 -and $pods[0].metadata.uid -ne $before.metadata.uid
        }
        Wait-SingletonRunning 'web'
        $after = [int](Get-Json @('get', 'sgl', 'web', '-n', $TestNs)).status.restartCount
        Assert-True ($after -eq $restarts + 1) "restartCount $restarts -> $after"
    }

    Invoke-Test 'template change: Recreate with no overlap' {
        $old = (Get-SingletonPods 'web')[0]
        $oldHash = $old.metadata.annotations.'odickins.github.io/template-hash'
        # Record every pod watch event (type, uid, deletionTimestamp) while the change rolls out.
        # ProcessStartInfo.ArgumentList passes each argument verbatim (Start-Process would re-split
        # the jsonpath template on spaces).
        $psi = [Diagnostics.ProcessStartInfo]::new('kubectl')
        foreach ($a in @('--context', $Context, 'get', 'pods', '-n', $TestNs, '-l', 'odickins.github.io/singleton=web', '--watch', '--output-watch-events',
                '-o', 'jsonpath={.type}{" "}{.object.metadata.uid}{" "}{.object.metadata.deletionTimestamp}{"\n"}')) { $psi.ArgumentList.Add($a) }
        $psi.RedirectStandardOutput = $true
        $psi.UseShellExecute = $false
        $watcher = [Diagnostics.Process]::Start($psi)
        $watchOutput = $watcher.StandardOutput.ReadToEndAsync()
        try {
            Start-Sleep -Seconds 2
            $started = [DateTime]::UtcNow
            Apply (New-SingletonManifest -Name 'web' -Message 'v2' -ExtraVolume)
            Wait-Until -Description 'new pod with a new hash Running' -TimeoutSeconds 180 -Condition {
                $pods = Get-SingletonPods 'web'
                $pods.Count -eq 1 -and $pods[0].metadata.uid -ne $old.metadata.uid -and
                    $pods[0].metadata.annotations.'odickins.github.io/template-hash' -ne $oldHash -and $pods[0].status.phase -eq 'Running'
            }
            $elapsed = ([DateTime]::UtcNow - $started).TotalSeconds
        }
        finally {
            $watcher.Kill()
            $watcher.WaitForExit()
        }
        # Sanity check of the watch stream. The fixed pod name already prevents two pod objects at
        # once; the timing check below is what proves the operator waited for the old pod.
        $lines = @($watchOutput.GetAwaiter().GetResult() -split "`n" | Where-Object { $_ -match '\S' })
        $oldDeleted = [array]::FindIndex([string[]]$lines, [Predicate[string]] { param($l) $l -like "DELETED $($old.metadata.uid)*" })
        $newFirst = [array]::FindIndex([string[]]$lines, [Predicate[string]] { param($l) $l -notmatch [regex]::Escape($old.metadata.uid) })
        Write-Verbose ($lines -join "`n")
        Assert-True ($oldDeleted -ge 0) "never saw the old pod DELETED:`n$($lines -join "`n")"
        Assert-True ($newFirst -gt $oldDeleted) "new pod appeared before the old one was gone (overlap):`n$($lines -join "`n")"
        # The old container ignores SIGTERM: it can only be gone after its 8 s grace period,
        # so a fast replacement would mean the operator did not wait.
        Assert-True ($elapsed -ge 8) "replacement after only $([math]::Round($elapsed, 1))s; old pod's grace period is 8s"
        $message = kc exec web -n $TestNs '--' cat /data/message
        Assert-True ($message.Trim() -eq 'v2') "pod runs the old template: '$message'"
    }

    Invoke-Test 'kubectl scale is rejected (no scale subresource)' {
        $result = Invoke-AllowFailure { kubectl --context $Context scale sgl web -n $TestNs --replicas=2 }
        Assert-True ($result.ExitCode -ne 0) "kubectl scale succeeded: $($result.Output)"
        Assert-True ((Get-SingletonPods 'web').Count -eq 1) 'pod count changed after scale attempt'
    }

    Invoke-Test 'suspend: the pod is removed, claims kept, and resume brings it back with its data' {
        kc exec web -n $TestNs '--' sh -c 'echo kept > /data/marker' | Out-Host
        $restarts = [int](Get-Json @('get', 'sgl', 'web', '-n', $TestNs)).status.restartCount
        $restartEvents = { (Get-Json @('get', 'events', '-n', $TestNs, '--field-selector', 'involvedObject.kind=Singleton,involvedObject.name=web,reason=PodRestarted')).items | Measure-Object -Property count -Sum | Select-Object -ExpandProperty Sum }
        $restartEventsBefore = [int](& $restartEvents)
        kc patch sgl web -n $TestNs --type=merge -p '{"spec":{"suspend":true}}' | Out-Host
        # The CRD keeps the field (a CRD without it would prune it and the pod would keep running).
        $stored = kc get sgl web -n $TestNs -o 'jsonpath={.spec.suspend}'
        Assert-True ($stored -eq 'true') "spec.suspend was not stored: '$stored'"
        Wait-Until -Description 'pod gone and phase Suspended' -TimeoutSeconds 120 -Condition {
            (Get-SingletonPods 'web').Count -eq 0 -and (Get-Phase 'web') -eq 'Suspended'
        }
        $status = (Get-Json @('get', 'sgl', 'web', '-n', $TestNs)).status
        Assert-True ([string]::IsNullOrEmpty($status.podName)) "status.podName is '$($status.podName)' while suspended"
        $ready = $status.conditions | Where-Object { $_.type -eq 'Ready' }
        Assert-True ($ready.reason -eq 'Suspended') "Ready reason is $($ready.reason)"
        foreach ($claim in 'web-data', 'web-cache') {
            $phase = kc get pvc $claim -n $TestNs -o 'jsonpath={.status.phase}'
            Assert-True ($phase -eq 'Bound') "claim $claim is '$phase' while suspended"
        }
        Start-Sleep -Seconds 15
        Assert-True ((Get-SingletonPods 'web').Count -eq 0) 'a pod was created while suspended'
        $messages = kc get events -n $TestNs --field-selector 'involvedObject.kind=Singleton,involvedObject.name=web,reason=PodDeleted' -o 'jsonpath={.items[*].message}'
        Assert-True ($messages -match 'suspended') "no PodDeleted event for the suspend: $messages"

        kc patch sgl web -n $TestNs --type=merge -p '{"spec":{"suspend":false}}' | Out-Host
        Wait-SingletonRunning 'web'
        $marker = kc exec web -n $TestNs '--' cat /data/marker
        Assert-True ($marker.Trim() -eq 'kept') "data lost across suspend: '$marker'"
        $status = (Get-Json @('get', 'sgl', 'web', '-n', $TestNs)).status
        Assert-True ([int]$status.restartCount -eq $restarts) "restartCount $restarts -> $($status.restartCount); a resume is not a restart"
        Assert-True ($status.podName -eq 'web') "status.podName is '$($status.podName)' after resume"
        $restartEventsAfter = [int](& $restartEvents)
        Assert-True ($restartEventsAfter -eq $restartEventsBefore) "PodRestarted events $restartEventsBefore -> $restartEventsAfter; a resume is not a restart"
    }

    Invoke-Test 'admission: restartPolicy other than Always is rejected' {
        $bad = (New-SingletonManifest -Name 'bad') -replace 'terminationGracePeriodSeconds: 8', "terminationGracePeriodSeconds: 8`n      restartPolicy: Never"
        $result = Invoke-AllowFailure { $bad | kubectl --context $Context apply -f - }
        Assert-True ($result.ExitCode -ne 0) "Singleton with restartPolicy Never was accepted: $($result.Output)"
        Assert-True ($result.Output -match 'restartPolicy') "unexpected rejection: $($result.Output)"
    }

    Invoke-Test 'admission: hand-made pods with odickins.github.io/singleton are rejected' {
        $result = Invoke-AllowFailure {
            kubectl --context $Context run impostor -n $TestNs --image=busybox:1.37 --labels=odickins.github.io/singleton=web --restart=Never '--' sleep 60
        }
        Assert-True ($result.ExitCode -ne 0) "impostor pod was admitted: $($result.Output)"
        Assert-True ($result.Output -match 'singleton operator') "unexpected rejection: $($result.Output)"
        $relabel = Invoke-AllowFailure { kubectl --context $Context label pod web -n $TestNs odickins.github.io/singleton=other --overwrite }
        Assert-True ($relabel.ExitCode -ne 0) "relabelling the singleton pod was allowed: $($relabel.Output)"
        $unlabel = Invoke-AllowFailure { kubectl --context $Context label pod web -n $TestNs odickins.github.io/singleton- }
        Assert-True ($unlabel.ExitCode -ne 0) "removing the singleton label was allowed: $($unlabel.Output)"
        $setImage = Invoke-AllowFailure { kubectl --context $Context set image pod/web -n $TestNs main=busybox:1.36 }
        Assert-True ($setImage.ExitCode -ne 0) "editing the pod spec in place was allowed: $($setImage.Output)"
        $detach = Invoke-AllowFailure { kubectl --context $Context patch pod web -n $TestNs --type json -p '[{"op":"remove","path":"/metadata/ownerReferences"}]' }
        Assert-True ($detach.ExitCode -ne 0) "detaching the pod from its Singleton was allowed: $($detach.Output)"
        # Metadata-only edits by users stay possible.
        kc annotate pod web -n $TestNs e2e/note=hello --overwrite | Out-Null
        $rehash = Invoke-AllowFailure { kubectl --context $Context annotate pod web -n $TestNs odickins.github.io/template-hash=forged --overwrite }
        Assert-True ($rehash.ExitCode -ne 0) "editing the template hash was allowed: $($rehash.Output)"
        $uid = kc get sgl web -n $TestNs -o 'jsonpath={.metadata.uid}'
        $impostor = @"
apiVersion: v1
kind: Pod
metadata:
  name: impostor
  namespace: $TestNs
  ownerReferences:
    - apiVersion: odickins.github.io/v1
      kind: Singleton
      name: web
      uid: $uid
      controller: true
spec:
  containers:
    - name: main
      image: busybox:1.37
      command: ["sleep", "60"]
"@
        $forged = Invoke-AllowFailure { $impostor | kubectl --context $Context apply -f - }
        Assert-True ($forged.ExitCode -ne 0) "pod with a forged Singleton owner reference was admitted: $($forged.Output)"
        # Unrelated pods are unaffected.
        kc run bystander -n $TestNs --image=busybox:1.37 --restart=Never '--' true | Out-Null
        kc delete pod bystander -n $TestNs --wait=false | Out-Null
    }

    Invoke-Test 'validation: bad storage entries are rejected' {
        $bad = (New-SingletonManifest -Name 'badsize') -replace 'size: 64Mi', 'size: 1.2.3Gi'
        $result = Invoke-AllowFailure { $bad | kubectl --context $Context apply -f - }
        Assert-True ($result.ExitCode -ne 0) "Singleton with size 1.2.3Gi was accepted: $($result.Output)"
        $dup = (New-SingletonManifest -Name 'dupname' -ExtraVolume) -replace 'name: cache', 'name: data'
        $result = Invoke-AllowFailure { $dup | kubectl --context $Context apply -f - }
        Assert-True ($result.ExitCode -ne 0 -and "$($result.Output)" -match 'Duplicate value') "two storage entries with one name were accepted: $($result.Output)"
        $dupPath = (New-SingletonManifest -Name 'duppath' -ExtraVolume) -replace 'mountPath: /cache', 'mountPath: /data'
        $result = Invoke-AllowFailure { $dupPath | kubectl --context $Context apply -f - }
        Assert-True ($result.ExitCode -ne 0 -and "$($result.Output)" -match 'own mountPath') "two storage entries with one mountPath were accepted: $($result.Output)"
        $mode = (New-SingletonManifest -Name 'badmode') -replace 'accessModes: \[ReadWriteOnce\]', 'accessModes: [ReadWriteSometimes]'
        $result = Invoke-AllowFailure { $mode | kubectl --context $Context apply -f - }
        Assert-True ($result.ExitCode -ne 0 -and "$($result.Output)" -match 'accessModes') "unknown access mode was accepted: $($result.Output)"
        $shared = New-SingletonManifest -Name 'dupclaim' -ExtraVolume -ClaimName 'dupclaim-cache'
        $result = Invoke-AllowFailure { $shared | kubectl --context $Context apply -f - }
        Assert-True ($result.ExitCode -ne 0 -and "$($result.Output)" -match 'same claim name') "two storage entries on one claim were accepted: $($result.Output)"
        $clash = (New-SingletonManifest -Name 'clash') -replace '      containers:', "      volumes:`n        - name: data`n          emptyDir: {}`n      containers:"
        $result = Invoke-AllowFailure { $clash | kubectl --context $Context apply -f - }
        Assert-True ($result.ExitCode -ne 0 -and "$($result.Output)" -match 'adds that volume') "storage entry name matching a pod template volume was accepted: $($result.Output)"
        # A claim cannot move straight from one Singleton to another (two pods on one volume);
        # adding and removing the label stay allowed.
        @"
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: relabel-me
  namespace: $TestNs
  labels:
    odickins.github.io/singleton: alpha
spec:
  accessModes: [ReadWriteOnce]
  resources:
    requests:
      storage: 64Mi
"@ | kc apply -f - | Out-Null
        try {
            $result = Invoke-AllowFailure { kubectl --context $Context label pvc relabel-me -n $TestNs 'odickins.github.io/singleton=beta' --overwrite }
            Assert-True ($result.ExitCode -ne 0 -and "$($result.Output)" -match 'cannot be relabelled') "relabelling a claim from one Singleton to another was allowed: $($result.Output)"
            kc label pvc relabel-me -n $TestNs 'odickins.github.io/singleton-' | Out-Null
            kc label pvc relabel-me -n $TestNs 'odickins.github.io/singleton=beta' | Out-Null
        }
        finally {
            kc delete pvc relabel-me -n $TestNs --ignore-not-found --wait=false | Out-Null
        }
    }

    Invoke-Test 'storage: an entry without accessModes gets a ReadWriteOncePod claim no second pod can mount' {
        $manifest = (New-SingletonManifest -Name 'solo' -Grace 1) -replace '\r?\n      accessModes: \[ReadWriteOnce\]', ''
        Assert-True ($manifest -notmatch 'accessModes') 'the manifest still sets accessModes'
        try {
            Apply $manifest
            # Running with a ready pod means the claim bound: kind's local-path provisioner accepts
            # ReadWriteOncePod. A provisioner that does not leaves the claim Pending (ClaimPending).
            Wait-SingletonRunning 'solo'
            $pvc = Get-Json @('get', 'pvc', 'solo-data', '-n', $TestNs)
            $modes = @($pvc.spec.accessModes)
            Assert-True ($modes.Count -eq 1 -and $modes[0] -eq 'ReadWriteOncePod') "claim access modes: $($modes -join ', ')"
            Assert-True ($pvc.status.phase -eq 'Bound') "claim is '$($pvc.status.phase)'"
            $owner = (Get-SingletonPods 'solo')[0]

            # A pod outside the operator that mounts the claim: the scheduler must refuse it on
            # every node, including the Singleton pod's own (ReadWriteOnce would allow that one).
            Apply @"
apiVersion: v1
kind: Pod
metadata:
  name: solo-intruder
  namespace: $TestNs
spec:
  terminationGracePeriodSeconds: 0
  containers:
    - name: main
      image: busybox:1.37
      command: ["sleep", "3600"]
      resources:
        requests: { cpu: 5m, memory: 8Mi }
        limits: { memory: 32Mi }
      volumeMounts:
        - name: data
          mountPath: /data
  volumes:
    - name: data
      persistentVolumeClaim:
        claimName: solo-data
"@
            # VolumeRestrictions: "node has pod using PersistentVolumeClaim with the same name and
            # ReadWriteOncePod access mode".
            Wait-Until -Description 'second pod unschedulable because of ReadWriteOncePod' -TimeoutSeconds 60 -Condition {
                $pod = Get-Json @('get', 'pod', 'solo-intruder', '-n', $TestNs)
                $scheduled = $pod.status.conditions | Where-Object { $_.type -eq 'PodScheduled' }
                $pod.status.phase -eq 'Pending' -and $scheduled.status -eq 'False' -and $scheduled.reason -eq 'Unschedulable' -and
                    $scheduled.message -match 'ReadWriteOncePod'
            }
            # And it stays that way: the scheduler retries, and the Singleton's pod is untouched.
            Start-Sleep -Seconds 10
            $pod = Get-Json @('get', 'pod', 'solo-intruder', '-n', $TestNs)
            Assert-True ($pod.status.phase -eq 'Pending' -and -not $pod.spec.nodeName) "second pod is '$($pod.status.phase)' on '$($pod.spec.nodeName)'"
            $now = @(Get-SingletonPods 'solo')
            Assert-True ($now.Count -eq 1 -and $now[0].metadata.uid -eq $owner.metadata.uid -and -not $now[0].metadata.deletionTimestamp) 'the Singleton pod was replaced or deleted'
            Assert-True ((Get-Phase 'solo') -eq 'Running') "Singleton phase is $(Get-Phase 'solo')"
        }
        finally {
            Invoke-AllowFailure { kubectl --context $Context delete pod solo-intruder -n $TestNs --ignore-not-found --wait=false } | Out-Null
            Invoke-AllowFailure { kubectl --context $Context delete sgl solo -n $TestNs --ignore-not-found --wait=true --timeout=120s } | Out-Null
            # The entry has retainOnDelete: true, so the claim outlives the Singleton.
            Invoke-AllowFailure { kubectl --context $Context delete pvc solo-data -n $TestNs --ignore-not-found --wait=false } | Out-Null
        }
    }

    Invoke-Test 'takeover: claimName adopts a StatefulSet-style claim once labelled, data intact' {
        # Stand-in for a claim a deleted StatefulSet "legacy" left behind, with data on it.
        @"
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: data-legacy-0
  namespace: $TestNs
spec:
  accessModes: [ReadWriteOnce]
  resources:
    requests:
      storage: 64Mi
---
apiVersion: v1
kind: Pod
metadata:
  name: legacy-writer
  namespace: $TestNs
spec:
  restartPolicy: Never
  containers:
    - name: w
      image: busybox:1.37
      command: ["sh", "-c", "echo from-statefulset > /data/marker"]
      volumeMounts:
        - name: data
          mountPath: /data
  volumes:
    - name: data
      persistentVolumeClaim:
        claimName: data-legacy-0
"@ | kc apply -f - | Out-Host
        try {
            Wait-Until -Description 'writer pod Succeeded' -TimeoutSeconds 120 -Condition {
                (kc get pod legacy-writer -n $TestNs -o 'jsonpath={.status.phase}') -eq 'Succeeded'
            }
            kc delete pod legacy-writer -n $TestNs --wait=true | Out-Null

            Apply (New-SingletonManifest -Name 'legacy' -Grace 1 -ClaimName 'data-legacy-0')
            Wait-Until -Description 'unlabelled claim reported as a conflict' -Condition {
                $ready = (Get-Json @('get', 'sgl', 'legacy', '-n', $TestNs)).status.conditions | Where-Object { $_.type -eq 'Ready' }
                $ready.reason -eq 'ClaimNameConflict' -and $ready.message -match 'odickins.github.io/singleton=legacy'
            }
            Assert-True ((Get-SingletonPods 'legacy').Count -eq 0) 'a pod was started on a claim the Singleton does not manage'

            kc label pvc data-legacy-0 -n $TestNs 'odickins.github.io/singleton=legacy' | Out-Null
            Wait-SingletonRunning 'legacy'
            $pod = (Get-SingletonPods 'legacy')[0]
            $claim = ($pod.spec.volumes | Where-Object { $_.name -eq 'data' }).persistentVolumeClaim.claimName
            Assert-True ($claim -eq 'data-legacy-0') "pod mounts claim '$claim'"
            $marker = kc exec legacy -n $TestNs -c main '--' cat /data/marker
            Assert-True ($marker -eq 'from-statefulset') "data on the taken-over claim: '$marker'"
            $claims = @((Get-Json @('get', 'pvc', '-n', $TestNs)).items | ForEach-Object { $_.metadata.name })
            Assert-True ($claims -notcontains 'legacy-data') 'a default-named claim was created as well'
        }
        finally {
            kc delete sgl legacy -n $TestNs --ignore-not-found --wait=true | Out-Null
            kc delete pod legacy-writer -n $TestNs --ignore-not-found --wait=false | Out-Null
            kc delete pvc data-legacy-0 -n $TestNs --ignore-not-found --wait=false | Out-Null
        }
    }

    Invoke-Test 'crash loop: failing pods are replaced with back-off' {
        # activeDeadlineSeconds makes every pod end in phase Failed a few seconds after it starts.
        Apply @"
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: crashy
  namespace: $TestNs
spec:
  template:
    spec:
      activeDeadlineSeconds: 2
      terminationGracePeriodSeconds: 1
      containers:
        - name: main
          image: busybox:1.37
          command: ["sleep", "3600"]
          resources:
            requests: { cpu: 5m, memory: 8Mi }
            limits: { memory: 32Mi }
"@
        $started = Get-Date
        Wait-Until -Description 'four failures in a row' -TimeoutSeconds 240 -IntervalSeconds 2 -Condition {
            [int](Get-Json @('get', 'sgl', 'crashy', '-n', $TestNs)).status.consecutiveFailures -ge 4
        }
        $elapsed = ((Get-Date) - $started).TotalSeconds
        # Without back-off four failures take ~4 x (deadline + delete) = ~15 s; with it, at least
        # 10 s + 20 s of waiting are added.
        Assert-True ($elapsed -ge 30) "four failures after only $([int]$elapsed)s: no back-off"
        $events = kc get events -n $TestNs --field-selector 'involvedObject.kind=Singleton,involvedObject.name=crashy,reason=BackOff' -o name
        Assert-True ([bool]$events) 'no BackOff event'
        kc delete sgl crashy -n $TestNs --wait=true --timeout=60s | Out-Host
    }

    Invoke-Test 'leader failover: standby takes over and reconciles' {
        $holder = kc get lease $Lease -n $OperatorNs -o 'jsonpath={.spec.holderIdentity}'
        kc delete pod $holder -n $OperatorNs --wait=false | Out-Host
        Wait-Until -Description 'a different lease holder' -TimeoutSeconds 90 -Condition {
            $now = kc get lease $Lease -n $OperatorNs -o 'jsonpath={.spec.holderIdentity}'
            $now -and $now -ne $holder
        }
        $newHolder = kc get lease $Lease -n $OperatorNs -o 'jsonpath={.spec.holderIdentity}'
        Write-Host "leader: $holder -> $newHolder"
        $before = (Get-SingletonPods 'web')[0].metadata.uid
        kc delete pod web -n $TestNs --wait=false | Out-Host
        Wait-Until -Description 'new leader recreates the pod' -TimeoutSeconds 180 -Condition {
            $pods = Get-SingletonPods 'web'
            $pods.Count -eq 1 -and $pods[0].metadata.uid -ne $before -and $pods[0].status.phase -eq 'Running'
        }
        kc rollout status deploy/$Release -n $OperatorNs --timeout=120s | Out-Host
    }

    Invoke-Test 'delete Singleton: pod removed, PVC retained (retainOnDelete: true)' {
        kc delete sgl web -n $TestNs --wait=true | Out-Host
        Wait-Until -Description 'pod web gone' -TimeoutSeconds 120 -Condition { (Get-SingletonPods 'web').Count -eq 0 }
        $pvc = kc get pvc web-data -n $TestNs -o 'jsonpath={.metadata.name}'
        Assert-True ($pvc -eq 'web-data') 'retained PVC was deleted'
    }

    Invoke-Test 'delete Singleton: PVC removed with retainOnDelete: false' {
        Apply (New-SingletonManifest -Name 'scratch' -Retain $false -Grace 1)
        Wait-SingletonRunning 'scratch'
        $owner = kc get pvc scratch-data -n $TestNs -o 'jsonpath={.metadata.ownerReferences[0].kind}'
        Assert-True ($owner -eq 'Singleton') "PVC owner reference kind is '$owner'"
        # Flipping retainOnDelete releases and re-adopts the claim, without touching the pod.
        $podUid = (Get-SingletonPods 'scratch')[0].metadata.uid
        kc patch sgl scratch -n $TestNs --type json -p '[{"op":"replace","path":"/spec/storage/0/retainOnDelete","value":true}]' | Out-Null
        Wait-Until -Description 'claim released' -Condition {
            [string]::IsNullOrEmpty((kc get pvc scratch-data -n $TestNs -o 'jsonpath={.metadata.ownerReferences}'))
        }
        kc patch sgl scratch -n $TestNs --type json -p '[{"op":"replace","path":"/spec/storage/0/retainOnDelete","value":false}]' | Out-Null
        Wait-Until -Description 'claim adopted again' -Condition {
            (kc get pvc scratch-data -n $TestNs -o 'jsonpath={.metadata.ownerReferences[0].kind}') -eq 'Singleton'
        }
        Assert-True ((Get-SingletonPods 'scratch')[0].metadata.uid -eq $podUid) 'retainOnDelete flip restarted the pod'
        kc delete sgl scratch -n $TestNs --wait=true | Out-Host
        Wait-Until -Description 'pod and PVC garbage-collected' -TimeoutSeconds 120 -Condition {
            $claims = @((Get-Json @('get', 'pvc', '-n', $TestNs)).items | ForEach-Object { $_.metadata.name })
            (Get-SingletonPods 'scratch').Count -eq 0 -and $claims -notcontains 'scratch-data'
        }
    }

    Invoke-Test 'retain: a claim left behind by a renamed storage entry is released and kept' {
        Apply (New-SingletonManifest -Name 'renamed' -Retain $false -Grace 1)
        Wait-SingletonRunning 'renamed'
        kc patch sgl renamed -n $TestNs --type json -p '[{"op":"replace","path":"/spec/storage/0/name","value":"state"}]' | Out-Null
        Wait-Until -Description 'pod recreated on renamed-state' -TimeoutSeconds 120 -Condition {
            $pods = Get-SingletonPods 'renamed'
            $pods.Count -eq 1 -and -not $pods[0].metadata.deletionTimestamp -and
                ($pods[0].spec.volumes | Where-Object { $_.persistentVolumeClaim.claimName -eq 'renamed-state' }) -and
                ($pods[0].spec.containers[0].volumeMounts | Where-Object { $_.name -eq 'state' -and $_.mountPath -eq '/data' }) -and
                ($pods[0].status.conditions | Where-Object { $_.type -eq 'Ready' -and $_.status -eq 'True' })
        }
        # The entry that asked for deletion is gone: the old claim is released; the new one,
        # still retainOnDelete: false, is owned.
        Wait-Until -Description 'old claim released, new claim owned' -Condition {
            [string]::IsNullOrEmpty((kc get pvc renamed-data -n $TestNs -o 'jsonpath={.metadata.ownerReferences}')) -and
                (kc get pvc renamed-state -n $TestNs -o 'jsonpath={.metadata.ownerReferences[0].kind}') -eq 'Singleton'
        }
        kc delete sgl renamed -n $TestNs --wait=true | Out-Host
        Wait-Until -Description 'pod and renamed-state garbage-collected' -TimeoutSeconds 120 -Condition {
            $claims = @((Get-Json @('get', 'pvc', '-n', $TestNs)).items | ForEach-Object { $_.metadata.name })
            (Get-SingletonPods 'renamed').Count -eq 0 -and $claims -notcontains 'renamed-state'
        }
        $claims = @((Get-Json @('get', 'pvc', '-n', $TestNs)).items | ForEach-Object { $_.metadata.name })
        Assert-True ($claims -contains 'renamed-data') "claims after delete: $($claims -join ', ')"
        kc delete pvc renamed-data -n $TestNs --wait=false | Out-Null
    }

    Invoke-Test 'orphan delete: pod survives and is detached by the garbage collector' {
        # Proves the pod admission policy does not block the garbage collector.
        Apply (New-SingletonManifest -Name 'orphan' -Grace 1)
        Wait-SingletonRunning 'orphan'
        kc delete sgl orphan -n $TestNs --cascade=orphan --wait=true | Out-Host
        Wait-Until -Description 'owner reference removed by GC' -TimeoutSeconds 60 -Condition {
            [string]::IsNullOrEmpty((kc get pod orphan -n $TestNs -o 'jsonpath={.metadata.ownerReferences}'))
        }
        Assert-True ((kc get pod orphan -n $TestNs -o 'jsonpath={.status.phase}') -eq 'Running') 'orphaned pod is not running'
        kc delete pod orphan -n $TestNs --wait=false | Out-Null
    }

    Invoke-Test 'example: uptime-kuma manifest is valid' {
        $example = Join-Path $RepoRoot 'examples/uptime-kuma.yaml'
        if ($WithExample) {
            kc apply -n $TestNs -f $example | Out-Host
            Wait-SingletonRunning 'uptime-kuma' -TimeoutSeconds 600
            $endpoints = kc get endpointslices -n $TestNs -l kubernetes.io/service-name=uptime-kuma -o 'jsonpath={.items[*].endpoints[*].addresses[*]}'
            Assert-True (-not [string]::IsNullOrWhiteSpace($endpoints)) 'Service has no endpoints'
            kc delete -n $TestNs -f $example --wait=true | Out-Null
        }
        else {
            kc apply -n $TestNs --dry-run=server -f $example | Out-Host
        }
    }

    Invoke-Test 'node loss: opted-in Singleton moves to another node, default one waits' {
        # Stop the kind node (a docker container) that does not run the leader, so the test does not
        # also wait for a leader election.
        $leader = kc get lease $Lease -n $OperatorNs -o 'jsonpath={.spec.holderIdentity}'
        $leaderNode = kc get pod $leader -n $OperatorNs -o 'jsonpath={.spec.nodeName}'
        $target = @((Get-Json @('get', 'nodes', '-l', '!node-role.kubernetes.io/control-plane')).items.metadata.name |
            Where-Object { $_ -ne $leaderNode })[0]
        Assert-True ([bool]$target) 'no worker node without the leader'

        $podSpec = @"
      terminationGracePeriodSeconds: 1
      containers:
        - name: main
          image: busybox:1.37
          command: ["sleep", "infinity"]
          resources:
            requests: { cpu: 5m, memory: 8Mi }
            limits: { memory: 32Mi }
"@
        # roamer opts in and only prefers the target node; short not-ready/unreachable tolerations
        # make Kubernetes evict it within seconds instead of the default 300 s. anchor uses the chart
        # default (off) and the default tolerations, and can only run there, so it shows that
        # nothing is force-deleted without opting in.
        Apply @"
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: roamer
  namespace: $TestNs
spec:
  nodeLossRecovery:
    enabled: true
    timeoutSeconds: 5
  template:
    spec:
      affinity:
        nodeAffinity:
          preferredDuringSchedulingIgnoredDuringExecution:
            - weight: 100
              preference:
                matchExpressions: [{ key: kubernetes.io/hostname, operator: In, values: ["$target"] }]
      tolerations:
        - { key: node.kubernetes.io/unreachable, operator: Exists, effect: NoExecute, tolerationSeconds: 5 }
        - { key: node.kubernetes.io/not-ready, operator: Exists, effect: NoExecute, tolerationSeconds: 5 }
$podSpec
---
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: anchor
  namespace: $TestNs
spec:
  template:
    spec:
      nodeSelector:
        kubernetes.io/hostname: $target
$podSpec
"@
        Wait-SingletonRunning 'roamer'
        Wait-SingletonRunning 'anchor'
        $roamer = (Get-SingletonPods 'roamer')[0]
        $anchor = (Get-SingletonPods 'anchor')[0]
        Assert-True ($roamer.spec.nodeName -eq $target) "roamer scheduled on $($roamer.spec.nodeName), not $target"

        Write-Step "Stopping node $target"
        docker stop $target | Out-Null
        try {
            Wait-Until -Description 'roamer recreated on another node' -TimeoutSeconds 300 -IntervalSeconds 3 -Condition {
                $pods = Get-SingletonPods 'roamer'
                $pods.Count -eq 1 -and $pods[0].metadata.uid -ne $roamer.metadata.uid -and
                    $pods[0].spec.nodeName -and $pods[0].spec.nodeName -ne $target -and $pods[0].status.phase -eq 'Running'
            }
            $events = @((Get-Json @('get', 'events', '-n', $TestNs, '--field-selector', 'involvedObject.kind=Singleton,involvedObject.name=roamer,reason=NodeLost')).items)
            Assert-True ($events.Count -gt 0) 'no NodeLost event for roamer'
            # Order, not duration: the force-delete came no earlier than the evicted pod's
            # deletion deadline (in the event message) plus timeoutSeconds.
            $event = $events | Sort-Object { [DateTime]($_.firstTimestamp ?? $_.eventTime) } | Select-Object -Last 1
            Assert-True ($event.message -match 'deletion deadline (\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z)') "no deletion deadline in '$($event.message)'"
            $deadline = [DateTime]::ParseExact($Matches[1], "yyyy-MM-dd HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal)
            $forcedAt = ([DateTime]($event.firstTimestamp ?? $event.eventTime)).ToUniversalTime()
            Assert-True ($forcedAt -ge $deadline.AddSeconds(5)) "force-deleted at $forcedAt, before deadline $deadline + 5 s"

            Wait-Until -Description 'anchor reports NodeLost' -TimeoutSeconds 60 -Condition {
                $ready = (Get-Json @('get', 'sgl', 'anchor', '-n', $TestNs)).status.conditions | Where-Object type -eq 'Ready'
                $ready.reason -eq 'NodeLost'
            }
            $anchorNow = @(Get-SingletonPods 'anchor')
            Assert-True ($anchorNow.Count -eq 1 -and $anchorNow[0].metadata.uid -eq $anchor.metadata.uid) 'anchor pod was replaced without opting in'
        }
        finally {
            Write-Step "Starting node $target again"
            docker start $target | Out-Null
            try {
                Wait-Until -Description "node $target Ready" -TimeoutSeconds 240 -IntervalSeconds 3 -Condition {
                    (kc get node $target -o 'jsonpath={.status.conditions[?(@.type=="Ready")].status}') -eq 'True'
                }
                kc rollout status deploy/$Release -n $OperatorNs --timeout=240s | Out-Host
                # Back online, the kubelet is in charge again (if the outage outlasted anchor's
                # default 300 s unreachable toleration, it was evicted and is replaced the normal way).
                Wait-SingletonRunning 'anchor' -TimeoutSeconds 240
            }
            finally {
                Invoke-AllowFailure { kubectl --context $Context delete sgl roamer anchor -n $TestNs --wait=true --timeout=120s } | Out-Null
            }
        }
    }

    Invoke-Test 'helm: a second install is refused, an upgrade of the existing release is not' {
        # Another release name in another namespace: the chart's install-time guard must refuse it
        # while rendering, before anything is created. Helm alone would also refuse it (the fixed
        # cluster-scoped names belong to the first release), but with a different message, so the
        # message proves the guard ran.
        $second = "$Release-second"
        $secondArgs = @(
            'install', $second, $ChartDir, '--kube-context', $Context, '-n', $TestNs,
            '--set', "image.repository=$Image", '--set', "image.tag=$Tag", '--set', 'image.pullPolicy=Never',
            '--timeout', '60s')
        try {
            $result = Invoke-AllowFailure { helm @secondArgs }
            Assert-True ($result.ExitCode -ne 0) "second install succeeded: $($result.Output)"
            Assert-True ($result.Output -match 'singleton-operator is already installed in this cluster') "second install failed for another reason: $($result.Output)"
            Assert-True ($result.Output -match "belongs to Helm release $([regex]::Escape($Release)) in namespace $([regex]::Escape($OperatorNs))") "message does not name the existing release: $($result.Output)"
            # helm status finds a release record in any state (Helm 3 and 4; `helm list --all` is gone in Helm 4).
            $record = Invoke-AllowFailure { helm --kube-context $Context status $second -n $TestNs }
            Assert-True ($record.ExitCode -ne 0) "a release record was left behind: $($record.Output)"
        }
        finally {
            # If the guard let it through, remove the second release and re-apply the first, whose
            # cluster-scoped objects (fixed names) the second may have taken over or deleted. The
            # CRD survives either way (helm.sh/resource-policy: keep).
            $leftover = Invoke-AllowFailure { helm --kube-context $Context status $second -n $TestNs }
            if ($leftover.ExitCode -eq 0) {
                Invoke-AllowFailure { helm --kube-context $Context uninstall $second -n $TestNs --wait --timeout 120s } | Out-Null
                # Logged, not thrown, so a failed re-apply does not hide why the test failed.
                $reapply = Invoke-AllowFailure { helm @installArgs }
                if ($reapply.ExitCode -ne 0) { Write-Warning "Re-applying release $Release failed: $($reapply.Output)" }
            }
        }

        # Plain upgrade (no --install) of the existing release: IsInstall is false, so the guard is
        # skipped and the release's own objects do not count as another install.
        $revision = [int](helm --kube-context $Context status $Release -n $OperatorNs -o json | ConvertFrom-Json).version
        $upgradeArgs = @('upgrade', $Release, $ChartDir) + $installArgs[4..($installArgs.Count - 1)]
        helm @upgradeArgs | Out-Host
        $after = [int](helm --kube-context $Context status $Release -n $OperatorNs -o json | ConvertFrom-Json).version
        Assert-True ($after -eq $revision + 1) "release revision $revision -> $after"
        kc rollout status deploy/$Release -n $OperatorNs --timeout=120s | Out-Host
    }

    Invoke-Test 'helm upgrade applies a CRD change' {
        $tmpChart = Join-Path ([IO.Path]::GetTempPath()) "singleton-chart-$TestNs"
        Copy-Item $ChartDir $tmpChart -Recurse -Force
        try {
            $crdPath = Join-Path $tmpChart 'templates/crd-singletons.yaml'
            $crd = Get-Content $crdPath -Raw
            $marker = "    - jsonPath: .metadata.uid`n      name: E2EMarker`n      priority: 1`n      type: string`n"
            Assert-True ($crd.Contains("  - additionalPrinterColumns:`n")) 'unexpected CRD layout'
            $crd.Replace("  - additionalPrinterColumns:`n", "  - additionalPrinterColumns:`n$marker") | Set-Content $crdPath -NoNewline
            $upgradeArgs = $installArgs.Clone(); $upgradeArgs[3] = $tmpChart
            helm @upgradeArgs | Out-Null
            $columns = kc get crd singletons.odickins.github.io -o 'jsonpath={.spec.versions[0].additionalPrinterColumns[*].name}'
            Assert-True ($columns -match 'E2EMarker') "CRD not updated by helm upgrade: $columns"
        }
        finally { Remove-Item $tmpChart -Recurse -Force -ErrorAction SilentlyContinue }
        helm @installArgs | Out-Null
        $columns = kc get crd singletons.odickins.github.io -o 'jsonpath={.spec.versions[0].additionalPrinterColumns[*].name}'
        Assert-True ($columns -notmatch 'E2EMarker') "CRD not reverted by helm upgrade: $columns"
    }

    Invoke-Test 'helm uninstall keeps the CRD and existing Singletons' {
        Apply (New-SingletonManifest -Name 'survivor' -Grace 1)
        Wait-SingletonRunning 'survivor'
        helm --kube-context $Context uninstall $Release -n $OperatorNs --wait | Out-Host
        Wait-Until -Description 'operator pods gone' -TimeoutSeconds 120 -Condition {
            @((Get-Json @('get', 'pods', '-n', $OperatorNs, '-l', 'app.kubernetes.io/name=singleton-operator')).items).Count -eq 0
        }
        $crd = kc get crd singletons.odickins.github.io -o 'jsonpath={.metadata.name}'
        Assert-True ($crd -eq 'singletons.odickins.github.io') 'CRD was deleted by helm uninstall'
        $sgl = kc get sgl survivor -n $TestNs -o 'jsonpath={.metadata.name}'
        Assert-True ($sgl -eq 'survivor') 'Singleton was deleted by helm uninstall'
        Assert-True ((Get-SingletonPods 'survivor').Count -eq 1) "Singleton's pod was deleted by helm uninstall"
        # Reinstalling adopts the kept CRD and resumes management.
        helm @installArgs | Out-Null
        Wait-SingletonRunning 'survivor'
    }
}
finally {
    $PSNativeCommandUseErrorActionPreference = $false
    kubectl --context $Context delete ns $TestNs --wait=false 2>&1 | Out-Null
    if ($DeleteCluster) {
        Write-Step "Deleting kind cluster $ClusterName"
        kind delete cluster --name $ClusterName | Out-Host
    }
}

Write-Host ''
$script:Results | Format-Table -AutoSize -Wrap | Out-Host
$failed = @($script:Results | Where-Object Result -eq 'FAIL')
if ($failed.Count -gt 0 -or $script:Results.Count -eq 0) {
    Write-Host "$($failed.Count) of $($script:Results.Count) e2e tests failed." -ForegroundColor Red
    exit 1
}
Write-Host "All $($script:Results.Count) e2e tests passed." -ForegroundColor Green
