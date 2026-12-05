using k8s.Models;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Core.Tests;

internal static class Fixtures
{
    public const string Name = "kuma";
    public const string Ns = "apps";
    public const string Uid = "11111111-2222-3333-4444-555555555555";

    /// <summary>The fixed "current time" every test decides at.</summary>
    public static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>No spec.storage entries.</summary>
    public static readonly IReadOnlyList<ObservedClaim> NoStorage = [];

    /// <summary>The first storage entry (or a stand-in for a Singleton without storage).</summary>
    public static V1SingletonVolumeClaim FirstVolume(V1Singleton s) =>
        s.Spec.VolumeClaims is { Count: > 0 } v ? v[0] : VolumeClaim("data", "1Gi");

    /// <summary>A volume claim entry, shaped like a StatefulSet's volumeClaimTemplates entry.</summary>
    public static V1SingletonVolumeClaim VolumeClaim(string name, string size, string? storageClassName = null, string? claimName = null) => new()
    {
        Metadata = new V1SingletonClaimMetadata { Name = name },
        Spec = new V1SingletonClaimSpec
        {
            StorageClassName = storageClassName,
            Resources = new V1SingletonClaimResources { Requests = new V1SingletonStorageRequest { Storage = size } },
        },
        ClaimName = claimName,
    };

    /// <summary>Adds a volume claim and mounts it into the first container.</summary>
    public static void AddVolume(V1Singleton s, V1SingletonVolumeClaim volume, string mountPath)
    {
        s.Spec.VolumeClaims ??= [];
        s.Spec.VolumeClaims.Add(volume);
        var container = s.Spec.Template.Spec.Containers[0];
        container.VolumeMounts ??= [];
        container.VolumeMounts.Add(new V1VolumeMount { Name = volume.Metadata.Name, MountPath = mountPath });
    }

    /// <summary>Sets persistentVolumeClaimRetentionPolicy.whenDeleted.</summary>
    public static void SetRetain(V1Singleton s, bool retain) =>
        s.Spec.PersistentVolumeClaimRetentionPolicy = new V1SingletonClaimRetentionPolicy
        {
            WhenDeleted = retain ? V1SingletonClaimRetentionPolicy.Retain : V1SingletonClaimRetentionPolicy.Delete,
        };

    /// <summary>A single-claim observation for the first storage entry.</summary>
    public static IReadOnlyList<ObservedClaim> One(V1Singleton s, PvcState state) => [new(FirstVolume(s), state)];

    public static ObservedClaim ObservePvc(V1Singleton s, V1PersistentVolumeClaim? claim) =>
        SingletonReconciler.ObservePvc(s, FirstVolume(s), claim);

    public static ReconcileAction Decide(V1Singleton s, PodState pod, IReadOnlyList<ObservedClaim> claims) =>
        SingletonReconciler.Decide(s, pod, claims, new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now);

    public static ReconcileAction Decide(V1Singleton s, PodState pod, ObservedClaim claim) => Decide(s, pod, [claim]);

    public static ReconcileAction Decide(V1Singleton s, PodState pod, PvcState state) => Decide(s, pod, One(s, state));

    public static ReconcileAction DecideAt(V1Singleton s, PodState pod, IReadOnlyList<ObservedClaim> claims, DateTime now) =>
        SingletonReconciler.Decide(s, pod, claims, new NodeNotChecked(), NodeLossRecoveryPolicy.Default, now);

    public static V1SingletonStatus Compute(V1Singleton s, PodState pod, IReadOnlyList<ObservedClaim> claims, ReconcileAction action, DateTime now) =>
        StatusCalculator.Compute(s, pod, claims, action, now);

    public static V1SingletonStatus Compute(V1Singleton s, PodState pod, ObservedClaim claim, ReconcileAction action, DateTime now) =>
        StatusCalculator.Compute(s, pod, [claim], action, now);

    public static V1Singleton Singleton(Action<V1Singleton>? configure = null)
    {
        var s = new V1Singleton
        {
            ApiVersion = SingletonConstants.ApiVersion,
            Kind = SingletonConstants.Kind,
            Metadata = new V1ObjectMeta { Name = Name, NamespaceProperty = Ns, Uid = Uid, Generation = 3 },
            Spec = new V1SingletonSpec
            {
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta { Labels = new Dictionary<string, string> { ["app"] = "kuma" } },
                    Spec = new V1PodSpec
                    {
                        Containers = [new V1Container { Name = "app", Image = "louislam/uptime-kuma:1" }],
                    },
                },
            },
        };
        configure?.Invoke(s);
        return s;
    }

    public static V1Singleton WithStorage(bool retain = true) => Singleton(s =>
    {
        AddVolume(s, VolumeClaim("data", "2Gi"), "/app/data");
        SetRetain(s, retain);
    });

    /// <summary>The pod the operator would have created for <paramref name="s"/>, in the given phase.</summary>
    public static V1Pod OwnedPod(V1Singleton s, string phase = "Running", bool ready = true, DateTime? startedAt = null)
    {
        var pod = PodBuilder.Build(s);
        pod.Metadata.Uid = "pod-uid-1";
        pod.Spec.NodeName = "node-a";
        pod.Status = new V1PodStatus
        {
            Phase = phase,
            StartTime = startedAt ?? Now.AddSeconds(-5),
            Conditions =
            [
                new V1PodCondition { Type = "PodScheduled", Status = "True" },
                new V1PodCondition { Type = "Ready", Status = ready ? "True" : "False" },
            ],
        };
        return pod;
    }

    public static V1Pod Terminating(V1Pod pod)
    {
        pod.Metadata.DeletionTimestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return pod;
    }

    public static V1PersistentVolumeClaim Claim(V1Singleton s, string phase = "Bound")
    {
        var c = PvcBuilder.Build(s, FirstVolume(s));
        c.Metadata.Uid = "pvc-uid-1";
        c.Metadata.ResourceVersion = "42";
        c.Spec.VolumeName = "pv-1";
        c.Status = new V1PersistentVolumeClaimStatus { Phase = phase };
        return c;
    }

    /// <summary>One representative value of every PvcState case.</summary>
    public static IEnumerable<PvcState> AllPvcStates()
    {
        var s = WithStorage();
        yield return new PvcMissing();
        yield return new PvcPending(Claim(s, "Pending"));
        yield return new PvcBound(Claim(s));
        yield return new PvcTerminating(Claim(s));
        yield return new PvcForeign(Claim(s));
    }

    /// <summary>One representative value of every PodState case.</summary>
    public static IEnumerable<PodState> AllPodStates()
    {
        var s = Singleton();
        yield return new NoPod();
        yield return new PodTerminating(Terminating(OwnedPod(s)));
        yield return new PodFailed(OwnedPod(s, "Failed"));
        yield return new PodRunning(OwnedPod(s));
        yield return new PodDrifted(OwnedPod(s), "old", "new");
        yield return new PodForeign(OwnedPod(s));
    }

    /// <summary>One representative value of every NodeState case (<see cref="OwnedPod"/> runs on node-a).</summary>
    public static IEnumerable<NodeState> AllNodeStates()
    {
        yield return new NodeNotChecked();
        yield return new NodeReachable();
        yield return new NodeLost("node-a", Now.AddHours(-1));
        yield return new NodeLost("node-a", null);
    }
}
