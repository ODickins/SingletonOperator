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
        Compute(singleton, pod, claims, [], executed, now);

    /// <inheritdoc cref="Compute(V1Singleton, PodState, IReadOnlyList{ObservedClaim}, ReconcileAction, DateTime)"/>
    /// <param name="podsInNamespace">The pods Decide was given, to name the pod that holds a claim.</param>
    public static V1SingletonStatus Compute(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1Pod> podsInNamespace, ReconcileAction executed, DateTime now)
    {
        now = WholeSeconds(now);
        var previous = singleton.Status ?? new V1SingletonStatus();
        var name = singleton.Metadata.Name;

        var restarted = executed is CreatePod { IsRestart: true };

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
        if (claims.Any(c => c.State.Value is PvcForeign) || executed is Wait { Reason: WaitReason.DuplicateClaimName })
        {
            phase = Phases.Failed;
        }

        var ownsPod = executed is CreatePod || pod switch
        {
            NoPod => false,
            PodForeign => false,
            PodTerminating t => SingletonReconciler.IsOwnPod(t.Pod.Metadata, singleton),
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

        var (failures, backoffUntil, backoffHash) = Streak(singleton, previous, pod, executed, now);

        var conditions = new List<V1Condition>
        {
            Condition(previous, Conditions.Ready, ReadyCondition(singleton, pod, claims, podsInNamespace, executed, failures), singleton, now),
            Condition(previous, Conditions.PodScheduled, ScheduledCondition(executed is CreatePod ? null : podObject), singleton, now),
            Condition(previous, Conditions.StorageBound, StorageCondition(claims, executed), singleton, now),
        };

        return new V1SingletonStatus
        {
            Phase = phase,
            PodName = ownsPod ? name : previous.PodName,
            ObservedGeneration = singleton.Metadata.Generation,
            RestartCount = previous.RestartCount + (restarted ? 1 : 0),
            LastRestartTime = restarted ? now : previous.LastRestartTime,
            ConsecutiveFailures = failures,
            BackoffUntil = backoffUntil,
            BackoffTemplateHash = backoffHash,
            Conditions = conditions,
        };
    }

    /// <summary>
    /// The failure streak behind the restart back-off. Deleting a terminated pod extends it, unless
    /// that pod ran for at least <see cref="SingletonReconciler.HealthyUptime"/> or the streak belongs
    /// to an older spec, either of which starts a new one. A running pod that reaches that uptime
    /// clears it. Uptime is measured with the kubelet's own timestamps where it can be.
    /// </summary>
    private static (int Failures, DateTime? BackoffUntil, string? Hash) Streak(
        V1Singleton singleton, V1SingletonStatus previous, PodState pod, ReconcileAction executed, DateTime now)
    {
        if (executed is DeletePod { Reason: DeleteReason.Terminated } d)
        {
            var hash = PodBuilder.TemplateHash(singleton);
            var sameSpec = previous.BackoffTemplateHash is null || previous.BackoffTemplateHash == hash;
            var continues = sameSpec && Uptime(d.Pod, now) < SingletonReconciler.HealthyUptime;
            var failures = continues ? previous.ConsecutiveFailures + 1 : 1;
            var delay = SingletonReconciler.Backoff(failures);
            return (failures, delay > TimeSpan.Zero ? now + delay : null, hash);
        }

        if (pod is PodRunning r && Uptime(r.Pod, now) >= SingletonReconciler.HealthyUptime)
        {
            return (0, null, null);
        }

        return (previous.ConsecutiveFailures, previous.BackoffUntil, previous.BackoffTemplateHash);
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

        // The pod ended at its last container exit; failing that (e.g. the deadline hit during init),
        // at the last condition change, which for a Failed pod is when it stopped being ready.
        var status = pod.Status;
        var ended = (status.ContainerStatuses ?? []).Concat(status.InitContainerStatuses ?? [])
            .Select(c => c.State?.Terminated?.FinishedAt)
            .Max();
        if (ended is null && status.Phase is "Failed" or "Succeeded")
        {
            ended = (status.Conditions ?? []).Select(c => c.LastTransitionTime).Max();
        }

        return (ended ?? now) - started;
    }

    /// <summary>Status after the API server refused a create or patch (e.g. an invalid pod template).</summary>
    public static V1SingletonStatus Rejected(V1Singleton singleton, string message, DateTime now)
    {
        now = WholeSeconds(now);
        var previous = singleton.Status ?? new V1SingletonStatus();
        // Always the full condition set: Ready carries the failure, the others keep their last
        // observed value (Unknown if never observed).
        var conditions = new List<V1Condition> { Condition(previous, Conditions.Ready, new(false, "Rejected", message), singleton, now) };
        foreach (var type in new[] { Conditions.PodScheduled, Conditions.StorageBound })
        {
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
            ObservedGeneration = singleton.Metadata.Generation,
            RestartCount = previous.RestartCount,
            LastRestartTime = previous.LastRestartTime,
            ConsecutiveFailures = previous.ConsecutiveFailures,
            BackoffUntil = previous.BackoffUntil,
            BackoffTemplateHash = previous.BackoffTemplateHash,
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
        && a.ObservedGeneration == b.ObservedGeneration
        && a.RestartCount == b.RestartCount
        && a.LastRestartTime == b.LastRestartTime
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

    private readonly record struct Cond(bool Status, string Reason, string Message);

    private static Cond ReadyCondition(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1Pod> podsInNamespace, ReconcileAction executed, int failures)
    {
        var singletonName = singleton.Metadata.Name;
        if (executed is Wait { Reason: WaitReason.DuplicateClaimName })
        {
            return new(false, "DuplicateClaimName", "Two volumeClaims entries resolve to the same claim name (claimName, or <singleton>-<metadata.name>). Give each its own claim.");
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

        if (NodeLostCondition(pod, executed) is { } nodeLost)
        {
            return nodeLost;
        }

        if (executed is Wait { Reason: WaitReason.BackOff })
        {
            return new(false, "BackOff", $"The pod failed {failures} times in a row; the replacement waits until status.backoffUntil.");
        }

        if (executed is Wait { Reason: WaitReason.ClaimInUse })
        {
            return SingletonReconciler.ClaimUsers(singleton, podsInNamespace) is [var user, ..]
                ? new(false, "ClaimInUse", $"Claim {user.ClaimName} is used by pod {user.PodName}; the pod is created once nothing else uses it.")
                : new(false, "ClaimInUse", "A claim is used by another pod; the pod is created once nothing else uses it.");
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

    private static Cond? NodeLostCondition(PodState pod, ReconcileAction executed)
    {
        var node = pod switch
        {
            NoPod => null,
            PodForeign => null,
            PodTerminating t => t.Pod.Spec?.NodeName,
            PodFailed f => f.Pod.Spec?.NodeName,
            PodRunning r => r.Pod.Spec?.NodeName,
            PodDrifted d => d.Pod.Spec?.NodeName,
        };
        return executed switch
        {
            Wait { Reason: WaitReason.NodeLost } => new Cond(false, "NodeLost",
                $"Node {node} is not responding, so nothing can confirm the pod stopped; no replacement is started. Delete the Node object, force-delete the pod, or enable spec.nodeLossRecovery."),
            Wait { Reason: WaitReason.NodeLostAwaitingEviction } => new Cond(false, "NodeLost",
                $"Node {node} is not responding; waiting for Kubernetes to evict the pod, then it will be force-deleted and recreated elsewhere."),
            Wait { Reason: WaitReason.NodeLostNeverEvicted } => new Cond(false, "NodeLost",
                $"Node {node} is not responding, but the pod tolerates node.kubernetes.io/unreachable indefinitely, so Kubernetes will never evict it and it will not be recovered."),
            Wait { Reason: WaitReason.NodeLostRecoveryPending } when pod.Value is PodTerminating t && !SingletonReconciler.EvictedByTaintManager(t.Pod) => new Cond(false, "NodeLost",
                $"Node {node} is not responding and the pod was being deleted when it was lost; it will be force-deleted and recreated elsewhere once its unreachable toleration plus the node-loss recovery timeout has passed since the loss."),
            Wait { Reason: WaitReason.NodeLostRecoveryPending } => new Cond(false, "NodeLost",
                $"Node {node} is not responding and the pod has been evicted; it will be force-deleted and recreated elsewhere once its deletion deadline plus the node-loss recovery timeout has passed."),
            ForceDeletePod f => new Cond(false, "NodeLost",
                $"Node {f.NodeName} is not responding; the pod was force-deleted and is being recreated elsewhere."),
            Wait => null,
            CreatePvc => null,
            SetPvcOwnership => null,
            CreatePod => null,
            DeletePod => null,
            UpdateStatus => null,
        };
    }

    private static Cond ScheduledCondition(V1Pod? pod) =>
        PodCondition(pod, "PodScheduled") switch
        {
            { Status: "True" } => new(true, "Scheduled", "The pod is bound to a node."),
            { } c => new(false, c.Reason ?? "Unschedulable", c.Message ?? "The pod is not scheduled."),
            null => new(false, "PodMissing", "There is no pod to schedule yet."),
        };

    /// <summary>
    /// One condition for all claims: True only when every claim is bound. Otherwise the reason is
    /// that of the claim in the worst state, and the message lists every claim that is not bound.
    /// </summary>
    private static Cond StorageCondition(IReadOnlyList<ObservedClaim> claims, ReconcileAction executed)
    {
        if (executed is Wait { Reason: WaitReason.DuplicateClaimName })
        {
            return new(false, "DuplicateClaimName", "No claim is created while two volumeClaims entries resolve to the same claim name.");
        }

        if (claims.Count == 0)
        {
            return new(true, "NoStorage", "No storage requested.");
        }

        var each = claims.Select(c => (Claim: c, State: ClaimCondition(c))).ToList();
        var notBound = each.Where(e => !e.State.Cond.Status).ToList();
        if (notBound.Count > 0)
        {
            var worst = notBound.MinBy(e => e.State.Rank);
            return new(false, worst.State.Cond.Reason, string.Join(" ", notBound.Select(e => $"{e.Claim.Volume.Metadata.Name}: {e.State.Cond.Message}")));
        }

        var drifted = each.Where(e => e.State.Cond.Reason == "ClaimSpecDiffers").ToList();
        return drifted.Count > 0
            ? new(true, "ClaimSpecDiffers", string.Join(" ", drifted.Select(e => $"{e.Claim.Volume.Metadata.Name}: {e.State.Cond.Message}")))
            : new(true, "ClaimBound", claims.Count == 1 ? each[0].State.Cond.Message : $"All {claims.Count} claims are bound.");
    }

    /// <summary>The condition of one claim, ranked (lowest is worst).</summary>
    private static (Cond Cond, int Rank) ClaimCondition(ObservedClaim observed) => observed.State switch
    {
        PvcForeign f => SingletonReconciler.ForeignOwner(f.Claim) is { } owner
            ? (new(false, "ClaimOwnedElsewhere", $"The claim is owned by {owner.Kind} {owner.Name}."), 0)
            : (new(false, "ClaimNameConflict", "The claim exists and is not managed by this Singleton."), 0),
        PvcTerminating => (new(false, "ClaimTerminating", "The claim is being deleted."), 1),
        PvcMissing => (new(false, "ClaimMissing", "The claim does not exist yet."), 2),
        PvcPending p => (new(false, "ClaimPending", "The claim is not bound yet." + ClaimDrift(observed.Volume, p.Claim)), 3),
        PvcBound b => ClaimDrift(observed.Volume, b.Claim) is { Length: > 0 } drift
            ? (new(true, "ClaimSpecDiffers", $"Bound to {b.Claim.Spec?.VolumeName}.{drift}"), 4)
            : (new(true, "ClaimBound", $"Bound to {b.Claim.Spec?.VolumeName}."), 5),
    };

    /// <summary>
    /// Differences between a volume claim entry and its existing claim. The operator never edits a claim
    /// (size and class are create-time settings), so it reports them instead.
    /// </summary>
    private static string ClaimDrift(V1SingletonVolumeClaim volume, V1PersistentVolumeClaim claim)
    {
        var drift = string.Empty;
        var requested = claim.Spec?.Resources?.Requests?.TryGetValue("storage", out var q) == true ? q : null;
        // Only a spec asking for more than the claim matters; a claim expanded by hand beyond the
        // spec is fine.
        if (requested is not null && SpecExceeds(volume.Spec.Resources.Requests.Storage, requested))
        {
            drift += $" size is {volume.Spec.Resources.Requests.Storage} but the claim requests {requested}; the operator does not resize claims.";
        }

        if (volume.Spec.StorageClassName is { } cls && claim.Spec?.StorageClassName is { } actual && cls != actual)
        {
            drift += $" storageClassName is {cls} but the claim uses {actual}; a class cannot change after creation.";
        }

        var mode = volume.Spec.VolumeMode ?? "Filesystem";
        var actualMode = claim.Spec?.VolumeMode ?? "Filesystem";
        if (mode != actualMode)
        {
            drift += $" volumeMode is {mode} but the claim uses {actualMode}.";
        }

        var modes = volume.Spec.AccessModes is { Count: > 0 } m ? m.Order(StringComparer.Ordinal).ToList() : ["ReadWriteOnce"];
        var actualModes = (claim.Spec?.AccessModes ?? []).Order(StringComparer.Ordinal).ToList();
        if (actualModes.Count > 0 && !modes.SequenceEqual(actualModes))
        {
            drift += $" accessModes are [{string.Join(", ", modes)}] but the claim has [{string.Join(", ", actualModes)}].";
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
        var status = c.Status ? "True" : "False";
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
