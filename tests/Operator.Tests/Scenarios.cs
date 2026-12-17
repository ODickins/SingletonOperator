using k8s.Models;
using KubeOps.Abstractions.Reconciliation;
using Microsoft.Extensions.Logging.Abstractions;
using SingletonOperator.Controllers;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using SingletonOperator.Hosting;

namespace SingletonOperator.Tests;

/// <summary>Objects as the API server would return them, and a controller wired to fakes.</summary>
internal static class Scenarios
{
    public const string Name = "kuma";
    public const string Ns = "apps";
    public const string Uid = "11111111-2222-3333-4444-555555555555";

    public static V1Singleton Singleton(Action<V1Singleton>? configure = null)
    {
        var s = new V1Singleton
        {
            ApiVersion = SingletonConstants.ApiVersion,
            Kind = SingletonConstants.Kind,
            Metadata = new V1ObjectMeta { Name = Name, NamespaceProperty = Ns, Uid = Uid, Generation = 3, ResourceVersion = "100" },
            Spec = new V1SingletonSpec
            {
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta { Labels = new Dictionary<string, string> { ["app"] = "kuma" } },
                    Spec = new V1PodSpec { Containers = [new V1Container { Name = "app", Image = "louislam/uptime-kuma:1" }] },
                },
            },
        };
        configure?.Invoke(s);
        return s;
    }

    /// <summary>A Singleton with one claim ("data") mounted into its container.</summary>
    public static V1Singleton WithClaim(bool retain = false) => Singleton(s =>
    {
        s.Spec.Storage = [new V1SingletonStorage { Name = "data", Size = "1Gi", MountPath = "/data", RetainOnDelete = retain }];
    });

    /// <summary>The bound claim the operator would have created for <paramref name="s"/>'s first volume.</summary>
    public static V1PersistentVolumeClaim BoundClaim(V1Singleton s)
    {
        var c = PvcBuilder.Build(s, s.Spec.Storage![0]);
        c.Metadata.Uid = "pvc-uid-1";
        c.Metadata.ResourceVersion = "42";
        c.Spec.VolumeName = "pv-1";
        c.Status = new V1PersistentVolumeClaimStatus { Phase = "Bound" };
        return c;
    }

    /// <summary>The pod the operator would have created for <paramref name="s"/>, in the given phase.</summary>
    public static V1Pod OwnedPod(V1Singleton s, string phase = "Running", bool ready = true)
    {
        var pod = PodBuilder.Build(s);
        pod.Metadata.Uid = "pod-uid-1";
        pod.Metadata.ResourceVersion = "7";
        pod.Spec.NodeName = "node-a";
        pod.Status = new V1PodStatus
        {
            Phase = phase,
            StartTime = Clock().GetUtcNow().UtcDateTime.AddSeconds(-5),
            Conditions =
            [
                new V1PodCondition { Type = "PodScheduled", Status = "True" },
                new V1PodCondition { Type = "Ready", Status = ready ? "True" : "False" },
            ],
        };
        return pod;
    }

    /// <summary>Another workload's pod in the namespace that mounts <paramref name="claimName"/>.</summary>
    public static V1Pod OtherPodMounting(string claimName) => new()
    {
        ApiVersion = "v1",
        Kind = "Pod",
        Metadata = new V1ObjectMeta { Name = "web-0", NamespaceProperty = Ns, Uid = "other-pod" },
        Spec = new V1PodSpec
        {
            Containers = [new V1Container { Name = "web", Image = "nginx" }],
            Volumes = [new V1Volume { Name = "data", PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = claimName } }],
        },
        Status = new V1PodStatus { Phase = "Running" },
    };

    public static TestClock Clock() => new();

    public static Harness Controller(FakeKubernetesClient client, TestClock? clock = null, IServiceProvider? services = null)
    {
        clock ??= Clock();
        var events = new FakeEvents();
        var heartbeat = new ReconcileHeartbeat(clock);
        var metrics = new OperatorMetrics(services ?? Leadership.NoElection());
        var holds = new FailureHolds();
        var controller = new SingletonController(
            client,
            events,
            clock,
            heartbeat,
            metrics,
            holds,
            NodeLossRecoveryPolicy.Default,
            NullLogger<SingletonController>.Instance);
        return new Harness(controller, client, events, clock, heartbeat, metrics, holds);
    }
}

internal sealed record Harness(SingletonController Controller, FakeKubernetesClient Client, FakeEvents Events, TestClock Clock, ReconcileHeartbeat Heartbeat, OperatorMetrics Metrics, FailureHolds Holds)
{
    public Task<ReconciliationResult<V1Singleton>> ReconcileAsync(V1Singleton singleton, CancellationToken ct = default) =>
        Controller.ReconcileAsync(singleton, ct);
}
