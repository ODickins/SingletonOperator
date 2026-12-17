using System.Globalization;
using k8s.Models;
using SingletonOperator.Core.Entities;
using static SingletonOperator.Core.SingletonConstants;

namespace SingletonOperator.Core.Reconciliation;

/// <summary>Pure status projection. The clock is a parameter so tests stay deterministic.</summary>
public static class StatusCalculator
{
    /// <summary>
    /// Status after <paramref name="executed"/> has been carried out successfully against the
    /// observed <paramref name="pod"/> and <paramref name="claims"/>.
    /// </summary>
    public static V1SingletonStatus Compute(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, ReconcileAction executed, DateTime now) =>
        Compute(singleton, pod, claims, new PodsListed([]), executed, now);

    /// <inheritdoc cref="Compute(V1Singleton, PodState, IReadOnlyList{ObservedClaim}, ReconcileAction, DateTime)"/>
    /// <param name="podsInNamespace">The pods Decide was given, to name the pod that holds a claim or say why they are unknown.</param>
    public static V1SingletonStatus Compute(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, PodsObservation podsInNamespace, ReconcileAction executed, DateTime now) =>
        Compute(singleton, pod, claims, podsInNamespace, [], [], executed, now);

    /// <inheritdoc cref="Compute(V1Singleton, PodState, IReadOnlyList{ObservedClaim}, PodsObservation, ReconcileAction, DateTime)"/>
    /// <param name="unreferenced">The unreferenced claims Decide was given, for the ClaimOwnership condition; null when they could not be listed.</param>
    /// <param name="refusedOwnership">The owner-reference patches the API server refused in this reconcile.</param>
    /// <param name="nodeForbidden">Set when the pod's node could not be read (HTTP 403) while node-loss recovery is on: Ready then says recovery cannot work.</param>
    public static V1SingletonStatus Compute(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, PodsObservation podsInNamespace, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, IReadOnlyList<OwnershipRefusal> refusedOwnership, ReconcileAction executed, DateTime now, NodeForbidden? nodeForbidden = null)
    {
        now = WholeSeconds(now);
        var previous = singleton.Status ?? new V1SingletonStatus();
        var name = singleton.Metadata.Name;

        var suspended = SingletonReconciler.IsSuspended(singleton);

        var phase = singleton.Metadata.DeletionTimestamp is not null
            ? Phases.Terminating
            : executed switch
            {
                CreatePod c => c.IsRestart ? Phases.Restarting : Phases.Pending,
                DeletePod => Phases.Restarting,
                ForceDeletePod => Phases.Restarting,
                CreatePvc => Phases.Pending,
                SetPvcOwnership => PhaseFromPod(pod, previous),
                Wait => PhaseFromPod(pod, previous),
                UpdateStatus => PhaseFromPod(pod, previous),
            };
        if (executed is DeletePod { Reason: DeleteReason.Suspended } && singleton.Metadata.DeletionTimestamp is null)
        {
            // Also when the copy this status is computed from (after a conflict) was already resumed.
            phase = Phases.Terminating;
        }
        else if (suspended && singleton.Metadata.DeletionTimestamp is null)
        {
            // CreatePod here means a reconcile decided from a copy read before the suspend (the
            // status is recomputed from a fresh copy on a conflict): the next reconcile deletes it.
            if (executed is DeletePod or ForceDeletePod or CreatePod)
            {
                phase = Phases.Terminating;
            }
            else if (pod is NoPod)
            {
                phase = Phases.Suspended;
            }

            // Otherwise the pod's own phase stands: a foreign pod is Failed, and a pod on a lost
            // node that nothing is deleting is not reported as stopping.
        }

        // A refused hand-over blocks the next pod until someone acts (the Decide rule never applies
        // while suspended or deleting).
        if (executed is Wait { Reason: WaitReason.ClaimOwnershipRejected })
        {
            phase = Phases.Failed;
        }

        // Spec errors win over everything else, suspended included.
        if (claims.Any(c => c.State.Value is PvcForeign)
            || (SingletonReconciler.HasDuplicateClaimNames(singleton) && singleton.Metadata.DeletionTimestamp is null))
        {
            phase = Phases.Failed;
        }

        // A terminating pod never sets PodName (it was set when the pod was created), so a pod
        // that is still going after a suspend does not make its replacement count as a restart.
        var ownsPod = executed is CreatePod || pod switch
        {
            NoPod => false,
            PodForeign => false,
            PodTerminating => false,
            PodFailed => true,
            PodRunning => true,
            PodDrifted => true,
        };

        var podObject = pod switch
        {
            NoPod => null,
            PodForeign => null,
            PodTerminating t => t.Pod,
            PodFailed f => f.Pod,
            PodRunning r => r.Pod,
            PodDrifted d => d.Pod,
        };

        // Suspending clears the crash-loop streak: resuming is a deliberate start.
        var (failures, backoffUntil, backoffHash, failedPodUid) = suspended ? (0, null, null, null) : Streak(singleton, previous, pod, executed, now);

        var conditions = new List<V1Condition>
        {
            Condition(previous, Conditions.Ready, ReadyCondition(singleton, pod, claims, podsInNamespace, refusedOwnership, executed, failures, suspended, nodeForbidden), singleton, now),
            Condition(previous, Conditions.PodScheduled, ScheduledCondition(executed is CreatePod ? null : podObject, suspended), singleton, now),
            Condition(previous, Conditions.StorageBound, StorageCondition(singleton, claims, suspended), singleton, now),
            Condition(previous, Conditions.ClaimOwnership, OwnershipCondition(singleton, claims, unreferenced, refusedOwnership, AppliedOwnershipChange(executed), previous), singleton, now),
        };

        // While suspended there is no current pod, and the next pod is not a restart
        // (CreatePod.IsRestart is "status.podName is set"). A suspend delete counts even when the
        // copy this status is computed from (after a conflict) has already been resumed.
        var clearPodName = suspended || executed is DeletePod { Reason: DeleteReason.Suspended };

        // Where the pod runs (kubectl get -o wide): our observed pod, while status names one. A pod
        // that is about to be created has no node or IP yet; a foreign pod is not ours to report.
        var podName = clearPodName ? null : ownsPod ? name : previous.PodName;
        var (restarted, restartTime, podUid) = Restart(previous, pod, executed, now);
        if (clearPodName)
        {
            podUid = null;
        }
        var foreignTerminating = pod is PodTerminating going && !SingletonReconciler.IsOwnPod(going.Pod.Metadata, singleton);
        var located = podName is not null && executed is not CreatePod && pod is not PodForeign && !foreignTerminating ? podObject : null;

        return new V1SingletonStatus
        {
            Phase = phase,
            PodName = podName,
            NodeName = located?.Spec?.NodeName,
            PodIP = located?.Status?.PodIP,
            ObservedGeneration = singleton.Metadata.Generation,
            RestartCount = previous.RestartCount + (restarted ? 1 : 0),
            LastRestartTime = restarted ? restartTime : previous.LastRestartTime,
            PodUid = podUid,
            ConsecutiveFailures = failures,
            BackoffUntil = backoffUntil,
            BackoffTemplateHash = backoffHash,
            LastFailedPodUid = failedPodUid,
            Conditions = conditions,
        };
    }

    /// <summary>
    /// Whether this status counts a restart, keyed by the pod's UID (status.podUID) so the count
    /// survives a lost status write and is never applied twice. A created replacement counts unless
    /// the copy this status is computed from already names it: that happens when the write that
    /// recorded it reached the API server but its response did not (a timeout), and the write is
    /// then recomputed from the stored copy. Our pod with a UID status does not know is a pod whose
    /// creation was never recorded, so it is counted now, at its creation time. A status without a
    /// UID (the first pod, after a suspend, or after a create whose response named no UID) adopts
    /// the pod without counting it, so nothing is counted twice. Two replacements in a row whose
    /// writes were both lost count once.
    /// </summary>
    private static (bool Restarted, DateTime When, string? PodUid) Restart(V1SingletonStatus previous, PodState pod, ReconcileAction executed, DateTime now)
    {
        if (executed is CreatePod c)
        {
            // The UID of the created pod, as the API server returned it; without one, count as before.
            var created = c.Pod.Metadata?.Uid;
            return (c.IsRestart && (created is null || created != previous.PodUid), now, created);
        }

        // Only pods ObservePod classified as ours (a terminating pod may be someone else's).
        var observed = pod switch
        {
            PodFailed f => f.Pod,
            PodRunning r => r.Pod,
            PodDrifted d => d.Pod,
            NoPod => null,
            PodForeign => null,
            PodTerminating => null,
        };
        if (observed?.Metadata?.Uid is { } uid && uid != previous.PodUid)
        {
            var missed = previous.PodUid is not null && previous.PodName is not null;
            var createdAt = observed.Metadata.CreationTimestamp is { } t ? WholeSeconds(t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t) : now;
            return (missed, createdAt, uid);
        }

        return (false, now, previous.PodUid);
    }

    /// <summary>
    /// The failure streak behind the restart back-off. Deleting a terminated pod extends it, unless
    /// that pod ran for at least <see cref="SingletonReconciler.HealthyUptime"/> or the streak belongs
    /// to an older spec, either of which starts a new one. A running pod that reaches that uptime
    /// clears it. Uptime is measured with the kubelet's own timestamps where it can be. Each failed
    /// pod counts once (status.lastFailedPodUID): the controller records the failure before it
    /// deletes the pod, so a delete that fails, or a status write that is retried after it reached
    /// the API server, does not count it again.
    /// </summary>
    private static (int Failures, DateTime? BackoffUntil, string? Hash, string? FailedPodUid) Streak(
        V1Singleton singleton, V1SingletonStatus previous, PodState pod, ReconcileAction executed, DateTime now)
    {
        var kept = (previous.ConsecutiveFailures, previous.BackoffUntil, previous.BackoffTemplateHash, previous.LastFailedPodUid);
        if (executed is DeletePod { Reason: DeleteReason.Terminated } d)
        {
            var uid = d.Pod.Metadata?.Uid;
            if (uid is not null && uid == previous.LastFailedPodUid)
            {
                return kept;
            }

            var hash = PodBuilder.TemplateHash(singleton);
            var sameSpec = PodBuilder.IsCurrentHash(singleton, previous.BackoffTemplateHash);
            var continues = sameSpec && Uptime(d.Pod, now) < SingletonReconciler.HealthyUptime;
            var failures = continues ? previous.ConsecutiveFailures + 1 : 1;
            var delay = SingletonReconciler.Backoff(failures);
            return (failures, delay > TimeSpan.Zero ? now + delay : null, hash, uid);
        }

        if (pod is PodRunning r && Uptime(r.Pod, now) >= SingletonReconciler.HealthyUptime)
        {
            return (0, null, null, null);
        }

        return kept;
    }

    /// <summary>
    /// From the kubelet's start time to the last container exit (or now while running). A pod the
    /// kubelet never started has no uptime.
    /// </summary>
    private static TimeSpan Uptime(V1Pod pod, DateTime now)
    {
        if (pod.Status?.StartTime is not { } started)
        {
            return TimeSpan.Zero;
        }

        return (EndedAt(pod) ?? now) - started;
    }

    /// <summary>
    /// When the pod ended, by the kubelet's timestamps: its last container exit; failing that (e.g.
    /// the deadline hit during init), for a pod in a terminal phase, its last condition change, which
    /// for a Failed pod is when it stopped being ready. Null while it runs, or when nothing says.
    /// </summary>
    public static DateTime? EndedAt(V1Pod pod)
    {
        if (pod.Status is not { } status)
        {
            return null;
        }

        var ended = (status.ContainerStatuses ?? []).Concat(status.InitContainerStatuses ?? [])
            .Select(c => c.State?.Terminated?.FinishedAt)
            .Max();
        if (ended is null && status.Phase is "Failed" or "Succeeded")
        {
            ended = (status.Conditions ?? []).Select(c => c.LastTransitionTime).Max();
        }

        return ended;
    }

    /// <summary>Status after the API server refused a create or patch (e.g. an invalid pod template).</summary>
    /// <param name="podGone">True when the refused request was a pod create: there is no pod, so no node or IP to report.</param>
    public static V1SingletonStatus Rejected(V1Singleton singleton, string message, DateTime now, bool podGone = false) =>
        Blocked(singleton, "Rejected", message, now, podGone, ownership: null);

    /// <inheritdoc cref="Rejected(V1Singleton, string, DateTime, bool)"/>
    /// <param name="claims">The claims Decide was given, for the ClaimOwnership condition.</param>
    /// <param name="unreferenced">The unreferenced claims Decide was given; null when they could not be listed.</param>
    /// <param name="refusedOwnership">
    /// Owner-reference patches refused earlier in the same reconcile. When there are any,
    /// ClaimOwnership reports them, so a later refusal (e.g. of the pod) does not hide them.
    /// </param>
    public static V1SingletonStatus Rejected(V1Singleton singleton, string message, DateTime now, bool podGone, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, IReadOnlyList<OwnershipRefusal> refusedOwnership) =>
        Blocked(singleton, "Rejected", message, now, podGone, refusedOwnership.Count == 0
            ? null
            : OwnershipCondition(singleton, claims, unreferenced, refusedOwnership, applied: null, singleton.Status ?? new V1SingletonStatus()));

    /// <summary>
    /// Status after the API server refused one of the reads the reconcile needs (HTTP 403, e.g. a
    /// trimmed role without <c>pods/get</c>). Nothing was observed, so nothing was decided or done:
    /// the pod, if any, is left alone and its last known node and IP stay. The phase is Failed
    /// because only someone fixing the operator's permissions can unblock it.
    /// </summary>
    /// <param name="message">What was refused and the API server's message; stable between attempts, so the status is not rewritten on every retry.</param>
    public static V1SingletonStatus Forbidden(V1Singleton singleton, string message, DateTime now) =>
        Blocked(singleton, "Forbidden", message, now, podGone: false, ownership: null);

    /// <param name="ownership">The ClaimOwnership condition when it is known; null keeps the last one.</param>
    private static V1SingletonStatus Blocked(V1Singleton singleton, string reason, string message, DateTime now, bool podGone, Cond? ownership)
    {
        now = WholeSeconds(now);
        var previous = singleton.Status ?? new V1SingletonStatus();
        // Always the full condition set: Ready carries the failure, the others keep their last
        // observed value (Unknown if never observed).
        var conditions = new List<V1Condition> { Condition(previous, Conditions.Ready, new(false, reason, message), singleton, now) };
        foreach (var type in new[] { Conditions.PodScheduled, Conditions.StorageBound, Conditions.ClaimOwnership })
        {
            if (type == Conditions.ClaimOwnership && ownership is { } known)
            {
                conditions.Add(Condition(previous, type, known, singleton, now));
                continue;
            }

            conditions.Add(previous.Conditions.FirstOrDefault(c => c.Type == type) ?? new V1Condition
            {
                Type = type,
                Status = "Unknown",
                Reason = "NotObserved",
                Message = "Not observed yet.",
                ObservedGeneration = singleton.Metadata.Generation,
                LastTransitionTime = now,
            });
        }
        return new V1SingletonStatus
        {
            Phase = Phases.Failed,
            PodName = previous.PodName,
            NodeName = podGone ? null : previous.NodeName,
            PodIP = podGone ? null : previous.PodIP,
            ObservedGeneration = singleton.Metadata.Generation,
            RestartCount = previous.RestartCount,
            LastRestartTime = previous.LastRestartTime,
            PodUid = previous.PodUid,
            ConsecutiveFailures = previous.ConsecutiveFailures,
            BackoffUntil = previous.BackoffUntil,
            BackoffTemplateHash = previous.BackoffTemplateHash,
            LastFailedPodUid = previous.LastFailedPodUid,
            Conditions = conditions,
        };
    }

    /// <summary>
    /// Stored times have whole-second precision (like metav1.Time), so a status read back from the
    /// API server compares equal to the one that was written and is not rewritten on every pass.
    /// </summary>
    private static DateTime WholeSeconds(DateTime t) =>
        new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

    /// <summary>Equal apart from condition transition times.</summary>
    public static bool Equivalent(V1SingletonStatus a, V1SingletonStatus b) =>
        a.Phase == b.Phase
        && a.PodName == b.PodName
        && a.NodeName == b.NodeName
        && a.PodIP == b.PodIP
        && a.ObservedGeneration == b.ObservedGeneration
        && a.RestartCount == b.RestartCount
        && a.LastRestartTime == b.LastRestartTime
        && a.PodUid == b.PodUid
        && a.LastFailedPodUid == b.LastFailedPodUid
        && a.ConsecutiveFailures == b.ConsecutiveFailures
        && a.BackoffUntil == b.BackoffUntil
        && a.BackoffTemplateHash == b.BackoffTemplateHash
        && a.Conditions.Count == b.Conditions.Count
        && a.Conditions.Zip(b.Conditions).All(p =>
            p.First.Type == p.Second.Type
            && p.First.Status == p.Second.Status
            && p.First.Reason == p.Second.Reason
            && p.First.Message == p.Second.Message
            && p.First.ObservedGeneration == p.Second.ObservedGeneration);

    private static string PhaseFromPod(PodState pod, V1SingletonStatus previous) => pod switch
    {
        NoPod => previous.PodName is null ? Phases.Pending : Phases.Restarting,
        PodTerminating => Phases.Terminating,
        PodFailed => Phases.Restarting,
        PodDrifted => Phases.Restarting,
        PodForeign => Phases.Failed,
        PodRunning r => r.Pod.Status?.Phase == "Running" ? Phases.Running : Phases.Pending,
    };

    /// <param name="Status">True, False, or null for Unknown.</param>
    private readonly record struct Cond(bool? Status, string Reason, string Message);

    private static Cond ReadyCondition(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, PodsObservation podsInNamespace, IReadOnlyList<OwnershipRefusal> refusedOwnership, ReconcileAction executed, int failures, bool suspended, NodeForbidden? nodeForbidden)
    {
        var singletonName = singleton.Metadata.Name;

        // A lost node first: it tells a human what to do now, whatever else is wrong with the spec.
        if (NodeLostCondition(singleton, pod, executed, suspended) is { } lostFirst)
        {
            return lostFirst;
        }

        if (SingletonReconciler.HasDuplicateClaimNames(singleton))
        {
            return new(false, "DuplicateClaimName", "Two storage entries resolve to the same claim name (claimName, or <singleton>-<name>). Give each its own claim.");
        }

        if (claims.Select(c => c.State.Value).OfType<PvcForeign>().FirstOrDefault() is { } f)
        {
            if (SingletonReconciler.ForeignOwner(f.Claim) is { } owner)
            {
                return new(false, "ClaimOwnedElsewhere",
                    $"Claim {f.Claim.Metadata.Name} is owned by {owner.Kind} {owner.Name}; deleting that owner would delete the claim. Remove the owner reference (for a StatefulSet: delete it with --cascade=orphan) before this Singleton can use it.");
            }

            // Only an unlabelled claim may be handed over; relabelling another Singleton's claim
            // would put two pods on one volume.
            var message = f.Claim.Metadata.Labels?.TryGetValue(SingletonLabel, out var other) == true
                ? $"PersistentVolumeClaim {f.Claim.Metadata.Name} belongs to Singleton {other}. Choose another claim name."
                : $"PersistentVolumeClaim {f.Claim.Metadata.Name} exists and is not managed by this Singleton. Once nothing else uses it, take it over by labelling it {SingletonLabel}={singletonName}.";
            return new(false, "ClaimNameConflict", message);
        }

        if (suspended && SuspendedCondition(singleton, pod, executed) is { } stopped)
        {
            return stopped;
        }

        if (executed is Wait { Reason: WaitReason.ClaimOwnershipRejected })
        {
            // The same reason as any other refused request; the message says what it blocks.
            var blocking = claims.Select(c => c.State.Value switch
                {
                    PvcBound b => b.Claim,
                    PvcPending p => p.Claim,
                    _ => null,
                })
                .Where(c => c is not null && SingletonReconciler.HasOtherSingletonOwner(singleton, c))
                .Select(c => (Claim: c!, Refusal: refusedOwnership.FirstOrDefault(r => r.ClaimName == c!.Metadata.Name)))
                .FirstOrDefault(x => x.Refusal is not null);
            return blocking.Refusal is { } refusal
                ? new(false, "Rejected", RefusalMessage(singleton, blocking.Claim, refusal))
                : new(false, "Rejected", "The API server refused to remove another Singleton's owner reference from a claim; no new pod is started on it until the reference is removed.");
        }

        if (executed is Wait { Reason: WaitReason.BackOff })
        {
            return new(false, "BackOff", $"The pod failed {failures} times in a row; the replacement waits until status.backoffUntil.");
        }

        if (executed is Wait { Reason: WaitReason.ClaimInUse })
        {
            return podsInNamespace.Value is PodsListed listed && SingletonReconciler.ClaimUsers(singleton, listed.Pods) is [var user, ..]
                ? new(false, "ClaimInUse", $"Claim {user.ClaimName} is used by pod {user.PodName}; the pod is created once nothing else uses it.")
                : new(false, "ClaimInUse", "A claim is used by another pod; the pod is created once nothing else uses it.");
        }

        if (executed is Wait { Reason: WaitReason.ClaimUsersUnknown })
        {
            // Says why, so a lasting cause (a role without pods/list) is visible rather than a
            // Singleton that silently never starts.
            var why = podsInNamespace.Value is PodsUnknown unknown ? $" ({unknown.Error})" : string.Empty;
            return new(false, "ClaimUsersUnknown",
                $"The pods in namespace {singleton.Metadata.NamespaceProperty} could not be listed{why}, so nothing confirms that no other pod uses a claim; the pod is created once they can be listed. If this persists, check that the operator may list pods.");
        }

        // The pod is stuck or not ready, and the one read that tells a lost node apart was refused:
        // node-loss recovery is on but cannot act, which would otherwise go unnoticed until a node
        // dies. Only for the pod states the node was read for; nothing about the decision changes.
        if (nodeForbidden is { } refused && NodeForbiddenCondition(pod, refused) is { } blind)
        {
            return blind;
        }

        return pod switch
        {
            NoPod => new(false, "PodMissing", "The pod does not exist yet."),
            PodTerminating => new(false, "PodTerminating", "The previous pod is still terminating; no replacement is created until it is gone."),
            PodFailed f2 => new(false, "PodTerminated", $"The pod reached phase {f2.Pod.Status?.Phase} and will be replaced."),
            PodDrifted => new(false, "SpecChanged", "The pod spec changed; the pod is being recreated."),
            PodForeign => new(false, "PodNameConflict", "A pod with this name exists and is not controlled by this Singleton."),
            PodRunning r => PodCondition(r.Pod, "Ready") is { Status: "True" }
                ? new(true, "PodReady", "The pod is ready.")
                : new(false, "PodNotReady", "The pod is not ready."),
        };
    }

    private static Cond? NodeForbiddenCondition(PodState pod, NodeForbidden refused)
    {
        var state = pod switch
        {
            PodTerminating => "The pod is still terminating",
            PodRunning r when PodCondition(r.Pod, "Ready") is not { Status: "True" } => "The pod is not ready",
            _ => null,
        };
        return state is null
            ? null
            : new(false, "NodeForbidden",
                $"{state}, and node-loss recovery cannot check its node {refused.NodeName}: the operator may not get nodes ({refused.Error}). If the node is lost, the pod is not recovered until the operator is granted get on nodes.");
    }

    /// <summary>
    /// Ready while suspended: stopping (the pod is being deleted because of the suspend) or
    /// suspended (no pod). Null when something else explains the pod better: a foreign pod, or a
    /// pod that is going for another reason (e.g. left to the pod garbage collector).
    /// </summary>
    private static Cond? SuspendedCondition(V1Singleton singleton, PodState pod, ReconcileAction executed)
    {
        var stopping = executed switch
        {
            DeletePod d => d.Pod.Name(),
            CreatePod c => c.Pod.Name(),
            _ => pod is PodTerminating t && SingletonReconciler.IsOwnPod(t.Pod.Metadata, singleton) && executed is Wait { Reason: WaitReason.PodTerminating } or SetPvcOwnership
                ? t.Pod.Name()
                : null,
        };
        if (stopping is not null)
        {
            return new(false, "Suspended", $"Stopping pod {stopping} because the Singleton is suspended (spec.suspend: true).");
        }

        return pod is NoPod
            ? new(false, "Suspended", "The Singleton is suspended (spec.suspend: true): no pod runs until it is set back to false. Claims and their data are kept.")
            : null;
    }

    /// <summary>" at" and the time, or nothing when the time is not known.</summary>
    private static string At(DateTime? until) =>
        until is { } u ? $" at {u.ToString("u", CultureInfo.InvariantCulture)}" : "";

    private static Cond? NodeLostCondition(V1Singleton singleton, PodState pod, ReconcileAction executed, bool suspended)
    {
        // Where the pod goes once it is force-deleted.
        var then = singleton.Metadata.DeletionTimestamp is not null
            ? " (it is not recreated: the Singleton is being deleted)"
            : suspended ? " (it is not recreated: the Singleton is suspended)" : " and recreated elsewhere";
        var observed = pod switch
        {
            NoPod => null,
            PodForeign => null,
            PodTerminating t => t.Pod,
            PodFailed f => f.Pod,
            PodRunning r => r.Pod,
            PodDrifted d => d.Pod,
        };
        var node = observed?.Spec?.NodeName;

        // A pod an earlier Singleton of this name left behind is named as such, so nobody mistakes
        // it for this Singleton's own pod.
        var previousOwner = observed is null ? null : SingletonReconciler.PreviousOwnerUid(observed.Metadata, singleton);
        var thePod = previousOwner is null ? "the pod" : $"pod {observed!.Metadata.Name} of an earlier, deleted Singleton with this name (owner UID {previousOwner})";
        return executed switch
        {
            Wait { Reason: WaitReason.NodeLost } => new Cond(false, "NodeLost",
                $"Node {node} is not responding, so nothing can confirm {thePod} stopped; no replacement is started. Delete the Node object, force-delete the pod, or enable spec.nodeLossRecovery."),
            Wait { Reason: WaitReason.NodeLostAwaitingEviction } => new Cond(false, "NodeLost",
                $"Node {node} is not responding; waiting for Kubernetes to evict {thePod}, then it will be force-deleted{then}."),
            Wait { Reason: WaitReason.NodeLostNeverEvicted } => new Cond(false, "NodeLost",
                $"Node {node} is not responding, but {thePod} tolerates node.kubernetes.io/unreachable with no time limit (or one of 100 years or more), so Kubernetes will not evict it and the operator will not recover it. Once you know the node is down, taint it out of service, delete the Node object, or force-delete the pod; give the toleration a time limit in the pod template so a later loss is recovered."),
            Wait { Reason: WaitReason.NodeLostNotEvicting } => new Cond(false, "NodeLost",
                $"Node {node} is not responding, but Kubernetes is not evicting pods from it (it has no node.kubernetes.io/unreachable NoExecute taint: not set yet, or evictions are paused during a large outage); {thePod} will not be force-deleted until Kubernetes taints the node."),
            Wait { Reason: WaitReason.NodeLostRecoveryPending } w when pod.Value is PodTerminating t && !SingletonReconciler.EvictedByTaintManager(t.Pod) => new Cond(false, "NodeLost",
                $"Node {node} is not responding and {thePod} is being deleted without a taint-manager eviction; it will be force-deleted{then}{At(w.Until)}, once the node-loss recovery timeout has passed after both its deletion deadline and its unreachable toleration, counted from the loss, Kubernetes tainting the node, or the pod's creation, whichever came last."),
            Wait { Reason: WaitReason.NodeLostRecoveryPending } w => new Cond(false, "NodeLost",
                $"Node {node} is not responding and {thePod} has been evicted; it will be force-deleted{then}{At(w.Until)}, once the node-loss recovery timeout has passed after its deletion deadline, its eviction, and the loss, Kubernetes tainting the node, or the pod's creation, whichever came last."),
            // Suspended: nothing would start anyway, so the condition says Suspended, and what will
            // still hold the name once the Singleton is resumed.
            Wait { Reason: WaitReason.NodeLostForeignPod } when suspended => new Cond(false, "Suspended",
                $"The Singleton is suspended (spec.suspend: true): no pod runs until it is set back to false. Pod {observed?.Metadata.Name} is still terminating on node {node}, which is not responding, and it is not this Singleton's pod, so the operator will not force-delete it; once resumed, nothing starts until it is gone. Once you know the node is down, taint it out of service, delete the Node object, or force-delete the pod."),
            Wait { Reason: WaitReason.NodeLostForeignPod } => new Cond(false, "NodeLost",
                $"Pod {observed?.Metadata.Name} is still terminating on node {node}, which is not responding, and it is not this Singleton's pod, so the operator will not force-delete it; nothing starts until it is gone. Once you know the node is down, taint it out of service, delete the Node object, or force-delete the pod."),
            ForceDeletePod f => new Cond(false, "NodeLost",
                singleton.Metadata.DeletionTimestamp is not null
                    ? $"Node {f.NodeName} is not responding; {thePod} was force-deleted so the Singleton's deletion can finish."
                    : suspended
                        ? $"Node {f.NodeName} is not responding; {thePod} was force-deleted and is not recreated while the Singleton is suspended."
                        : previousOwner is null
                            ? $"Node {f.NodeName} is not responding; the pod was force-deleted and is being recreated elsewhere."
                            : $"Node {f.NodeName} is not responding; {thePod} was force-deleted and this Singleton's pod is being created elsewhere."),
            Wait => null,
            CreatePvc => null,
            SetPvcOwnership => null,
            CreatePod => null,
            DeletePod => null,
            UpdateStatus => null,
        };
    }

    /// <summary>
    /// Whether each claim's owner references match its storage entry's retainOnDelete (claims no
    /// entry refers to any more: retained), with no other Singleton's reference left. A refused patch is reported here
    /// (reason Rejected) rather than on Ready: it only changes what the garbage collector deletes
    /// with the Singleton, so phase and Ready keep following the pod. A reconcile that did not get
    /// as far as the patch (e.g. a node-loss wait came first) keeps the last Rejected message
    /// instead of reporting Updating, so the condition does not flap and the warning event is not
    /// repeated. Likewise when the unreferenced claims could not be listed (null) and nothing was
    /// refused in this reconcile: the claims are not known to be in step, so the last value stays,
    /// or Unknown when there is none yet (a new Singleton), since an unreferenced claim may still
    /// carry this Singleton's owner reference and "InSync" would flip to Rejected, with its event,
    /// on the next good pass.
    /// </summary>
    /// <param name="applied">The claim whose owner-reference patch was just applied: it is in step, although the observation predates the patch.</param>
    private static Cond OwnershipCondition(V1Singleton singleton, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, IReadOnlyList<OwnershipRefusal> refusedOwnership, string? applied, V1SingletonStatus previous)
    {
        var last = previous.Conditions.FirstOrDefault(c => c.Type == Conditions.ClaimOwnership);
        if (unreferenced is null && refusedOwnership.Count == 0)
        {
            return last is null
                ? new(null, "ClaimsNotListed", "The claims labelled for this Singleton could not be listed, so whether their owner references match retainOnDelete is not known yet.")
                : new(last.Status switch { "True" => true, "False" => false, _ => null }, last.Reason, last.Message);
        }

        unreferenced ??= [];

        // Two entries on one claim may disagree on retainOnDelete, so one of them always sees the
        // claim out of step; the reconciler changes no entry's claim then (only unreferenced claims
        // are still released), so only those are judged. A last Rejected stays: nothing has fixed it.
        var duplicate = SingletonReconciler.HasDuplicateClaimNames(singleton);
        var due = SingletonReconciler.OwnershipOutOfStep(singleton, duplicate ? [] : claims, unreferenced).Where(c => c.Metadata.Name != applied).ToList();
        if (due.Count == 0 && duplicate)
        {
            return last is { Status: "False", Reason: "Rejected" }
                ? new(false, "Rejected", last.Message)
                : new(false, "DuplicateClaimName", "Owner references are not changed while two storage entries resolve to the same claim name.");
        }

        if (due.Count == 0)
        {
            return claims.Count == 0 && unreferenced.Count == 0
                ? new(true, "NoClaims", "There are no claims to manage.")
                : new(true, "InSync", "The claims' owner references match their storage entries' retainOnDelete.");
        }

        var refused = due
            .Select(c => (Claim: c, Refusal: refusedOwnership.FirstOrDefault(r => r.ClaimName == c.Metadata.Name)))
            .Where(x => x.Refusal is not null)
            .Select(x => RefusalMessage(singleton, x.Claim, x.Refusal!))
            .ToList();
        if (refused.Count > 0)
        {
            return new(false, "Rejected", string.Join(" ", refused)
                + " Retried on every reconcile; check that the operator may patch persistentvolumeclaims and update singletons/finalizers, and any admission policy on claim owner references.");
        }

        if (last is { Status: "False", Reason: "Rejected" })
        {
            return new(false, "Rejected", last.Message);
        }

        return new(false, "Updating", $"Updating the owner references of {string.Join(", ", due.Select(c => c.Metadata.Name))} to match retainOnDelete.");
    }

    /// <summary>What a refused owner-reference change on <paramref name="claim"/> leaves behind.</summary>
    private static string RefusalMessage(V1Singleton singleton, V1PersistentVolumeClaim claim, OwnershipRefusal refusal)
    {
        var refusedBy = $"the API server refused the change (HTTP {refusal.StatusCode}: {refusal.Message})";
        if (claim.Metadata.OwnerReferences?.FirstOrDefault(r => OwnerReferences.IsOtherSingleton(r, singleton)) is { } other)
        {
            // Usually an earlier Singleton of the same name that is already gone: then the garbage
            // collector may delete the claim at any moment, not only when someone deletes "that" Singleton.
            return $"Claim {claim.Metadata.Name} carries an owner reference to Singleton {other.Name} (UID {other.Uid}); the garbage collector deletes the claim once that Singleton is gone, unless another owner reference keeps it; {refusedBy}. No new pod is started on the claim until the reference is removed; a running pod is left alone.";
        }

        var entry = PodBuilder.Volumes(singleton).FirstOrDefault(v => PvcBuilder.ClaimName(singleton.Metadata.Name, v) == claim.Metadata.Name);
        if (entry is not null && !PvcBuilder.RetainOnDelete(entry))
        {
            return $"Claim {claim.Metadata.Name} has no owner reference to this Singleton, so it would be kept when the Singleton is deleted despite retainOnDelete: false on storage entry {entry.Name}; {refusedBy}.";
        }

        var why = entry is null ? "although no storage entry refers to it any more" : $"despite retainOnDelete on storage entry {entry.Name}";
        return $"Claim {claim.Metadata.Name} still has an owner reference to this Singleton, so deleting the Singleton would delete the claim and its data {why}; {refusedBy}. Remove the reference by hand before deleting the Singleton.";
    }

    private static string? AppliedOwnershipChange(ReconcileAction executed) =>
        executed.Value is SetPvcOwnership o ? o.Claim.Metadata.Name : null;

    private static Cond ScheduledCondition(V1Pod? pod, bool suspended) =>
        PodCondition(pod, "PodScheduled") switch
        {
            { Status: "True" } => new(true, "Scheduled", "The pod is bound to a node."),
            { } c => new(false, c.Reason ?? "Unschedulable", c.Message ?? "The pod is not scheduled."),
            null => suspended
                ? new(false, "PodMissing", "There is no pod: the Singleton is suspended.")
                : new(false, "PodMissing", "There is no pod to schedule yet."),
        };

    /// <summary>
    /// One condition for all claims: True only when every claim is bound. Otherwise the reason is
    /// that of the claim in the worst state, and the message lists every claim that is not bound.
    /// </summary>
    private static Cond StorageCondition(V1Singleton singleton, IReadOnlyList<ObservedClaim> claims, bool suspended)
    {
        if (SingletonReconciler.HasDuplicateClaimNames(singleton))
        {
            return new(false, "DuplicateClaimName", "No claim is created while two storage entries resolve to the same claim name.");
        }

        if (claims.Count == 0)
        {
            return new(true, "NoStorage", "No storage requested.");
        }

        var each = claims.Select(c => (Claim: c, State: ClaimCondition(c, suspended))).ToList();
        var notBound = each.Where(e => e.State.Cond.Status is not true).ToList();
        if (notBound.Count > 0)
        {
            var worst = notBound.MinBy(e => e.State.Rank);
            return new(false, worst.State.Cond.Reason, string.Join(" ", notBound.Select(e => $"{e.Claim.Volume.Name}: {e.State.Cond.Message}")));
        }

        var drifted = each.Where(e => e.State.Cond.Reason == "ClaimSpecDiffers").ToList();
        return drifted.Count > 0
            ? new(true, "ClaimSpecDiffers", string.Join(" ", drifted.Select(e => $"{e.Claim.Volume.Name}: {e.State.Cond.Message}")))
            : new(true, "ClaimBound", claims.Count == 1 ? each[0].State.Cond.Message : $"All {claims.Count} claims are bound.");
    }

    /// <summary>The condition of one claim, ranked (lowest is worst).</summary>
    private static (Cond Cond, int Rank) ClaimCondition(ObservedClaim observed, bool suspended) => observed.State switch
    {
        PvcForeign f => SingletonReconciler.ForeignOwner(f.Claim) is { } owner
            ? (new(false, "ClaimOwnedElsewhere", $"The claim is owned by {owner.Kind} {owner.Name}."), 0)
            : (new(false, "ClaimNameConflict", "The claim exists and is not managed by this Singleton."), 0),
        PvcTerminating => (new(false, "ClaimTerminating", "The claim is being deleted."), 1),
        PvcMissing => suspended
            ? (new(false, "ClaimMissing", "The claim is created when the Singleton is resumed."), 2)
            : (new(false, "ClaimMissing", "The claim does not exist yet."), 2),
        PvcPending p => (new(false, "ClaimPending", "The claim is not bound yet." + ClaimDrift(observed.Volume, p.Claim) + OncePodHint(p.Claim)), 3),
        PvcBound b => ClaimDrift(observed.Volume, b.Claim) is { Length: > 0 } drift
            ? (new(true, "ClaimSpecDiffers", $"Bound to {b.Claim.Spec?.VolumeName}.{drift}"), 4)
            : (new(true, "ClaimBound", $"Bound to {b.Claim.Spec?.VolumeName}."), 5),
    };

    /// <summary>
    /// ReadWriteOncePod (the default) needs a CSI driver that supports it; with one that does not,
    /// or a pre-provisioned volume that only offers ReadWriteOnce, the claim stays Pending. Say how
    /// to tell and how to opt out, since nothing else in the Singleton's status would.
    /// </summary>
    private static string OncePodHint(V1PersistentVolumeClaim claim) =>
        claim.Spec?.AccessModes?.Contains(PvcBuilder.DefaultAccessMode) == true
            ? $" It asks for {PvcBuilder.DefaultAccessMode}: if it stays Pending, check its events, as storage without {PvcBuilder.DefaultAccessMode} support cannot provision or bind it; set accessModes: [ReadWriteOnce] on the storage entry and recreate the claim (see docs/declaring-a-singleton.md#access-modes)."
            : string.Empty;

    /// <summary>
    /// Differences between a storage entry and its existing claim. The operator never edits a claim
    /// (size and class are create-time settings), so it reports them instead.
    /// </summary>
    private static string ClaimDrift(V1SingletonStorage volume, V1PersistentVolumeClaim claim)
    {
        var drift = string.Empty;
        var requested = claim.Spec?.Resources?.Requests?.TryGetValue("storage", out var q) == true ? q : null;
        // Only a spec asking for more than the claim matters; a claim expanded by hand beyond the
        // spec is fine.
        if (requested is not null && SpecExceeds(volume.Size, requested))
        {
            drift += $" size is {volume.Size} but the claim requests {requested}; the operator does not resize claims.";
        }

        if (volume.StorageClassName is { } cls && claim.Spec?.StorageClassName is { } actual && cls != actual)
        {
            drift += $" storageClassName is {cls} but the claim uses {actual}; a class cannot change after creation.";
        }

        var mode = volume.VolumeMode ?? V1SingletonStorage.Filesystem;
        var actualMode = claim.Spec?.VolumeMode ?? "Filesystem";
        if (mode != actualMode)
        {
            drift += $" volumeMode is {mode} but the claim uses {actualMode}.";
        }

        var actualModes = (claim.Spec?.AccessModes ?? []).Order(StringComparer.Ordinal).ToList();
        if (volume.AccessModes is { Count: > 0 } m)
        {
            var modes = m.Order(StringComparer.Ordinal).ToList();
            if (actualModes.Count > 0 && !modes.SequenceEqual(actualModes))
            {
                drift += $" accessModes are [{string.Join(", ", modes)}] but the claim has [{string.Join(", ", actualModes)}].";
            }
        }
        else if (actualModes.Count > 0 && !actualModes.SequenceEqual([PvcBuilder.DefaultAccessMode]))
        {
            // No accessModes set means the default. A claim the operator created has it; one it
            // did not (taken over with claimName, or made by hand and labelled for the Singleton;
            // usually [ReadWriteOnce]) is reported, and setting accessModes to match silences it.
            drift += $" accessModes default to [{PvcBuilder.DefaultAccessMode}] but the claim has [{string.Join(", ", actualModes)}].";
        }

        return drift;
    }

    private static bool SpecExceeds(string size, ResourceQuantity actual)
    {
        try
        {
            return new ResourceQuantity(size).ToDecimal() > actual.ToDecimal();
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static V1PodCondition? PodCondition(V1Pod? pod, string type) =>
        pod?.Status?.Conditions?.FirstOrDefault(c => c.Type == type);

    private static V1Condition Condition(V1SingletonStatus previous, string type, Cond c, V1Singleton singleton, DateTime now)
    {
        var status = c.Status switch { true => "True", false => "False", null => "Unknown" };
        var old = previous.Conditions.FirstOrDefault(x => x.Type == type);
        return new V1Condition
        {
            Type = type,
            Status = status,
            Reason = c.Reason,
            Message = c.Message,
            ObservedGeneration = singleton.Metadata.Generation,
            LastTransitionTime = old is not null && old.Status == status ? old.LastTransitionTime : now,
        };
    }
}
