using System.Net;
using FluentAssertions;
using k8s.Models;
using KubeOps.Abstractions.Events;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// The node read refused with 403 (a custom role without the cluster-scoped nodes/get) for a
/// Singleton with node-loss recovery on: recovery cannot work, so Ready says so (reason
/// NodeForbidden) and a Forbidden warning is published once. Nothing is deleted and the decision
/// is that for a node that was not checked. With recovery off the node is only extra information,
/// so nothing is reported.
/// </summary>
public sealed class NodeReadForbiddenTests
{
    private const string NodeDenied = "nodes \"node-a\" is forbidden: User \"system:serviceaccount:singleton-system:singleton-operator\" cannot get resource \"nodes\" in API group \"\" at the cluster scope";

    private const string Message = "The pod is not ready, and node-loss recovery cannot check its node node-a: the operator may not get nodes (HTTP 403: " + NodeDenied + "). If the node is lost, the pod is not recovered until the operator is granted get on nodes.";

    private static V1Condition Ready(V1SingletonStatus status) => status.Conditions.Single(c => c.Type == SingletonConstants.Conditions.Ready);

    private static (Harness H, V1Singleton S) Arrange(bool recovery, int refusals = int.MaxValue)
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        var s = Scenarios.Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = recovery });
        h.Client.Put(Scenarios.OwnedPod(s, ready: false));
        h.Client.Fail("Get V1Node", () => Api.Error(HttpStatusCode.Forbidden, NodeDenied), refusals);
        return (h, s);
    }

    [Fact]
    public async Task A_refused_node_read_with_recovery_on_is_reported_once()
    {
        var (h, s) = Arrange(recovery: true);

        for (var i = 0; i < 3; i++)
        {
            (await h.ReconcileAsync(s, TestContext.Current.CancellationToken)).IsSuccess.Should().BeTrue();
            h.Clock.Advance(SingletonReconciler.RequeueBlocked);
        }

        var status = h.Client.StatusWrites.Should().ContainSingle("retries with the same refusal rewrite nothing").Which.Status!;
        Ready(status).Should().Match<V1Condition>(c => c.Status == "False" && c.Reason == "NodeForbidden" && c.Message == Message);
        status.Phase.Should().NotBe(SingletonConstants.Phases.Failed, "the pod may be fine; only recovery is disabled");
        h.Events.Published.Should().ContainSingle().Which.Should().Be(("Forbidden", Message, EventType.Warning));
        h.Client.Http.Calls.Should().BeEmpty("nothing is deleted on a node that could not be read");
    }

    [Fact]
    public async Task Once_the_node_can_be_read_the_report_goes_away()
    {
        var (h, s) = Arrange(recovery: true, refusals: 1);
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
        Ready(h.Client.StatusWrites[^1].Status!).Reason.Should().Be("NodeForbidden");

        h.Client.Put(new V1Node
        {
            ApiVersion = "v1",
            Kind = "Node",
            Metadata = new V1ObjectMeta { Name = "node-a" },
            Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Type = "Ready", Status = "True" }] },
        });
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Ready(h.Client.StatusWrites[^1].Status!).Reason.Should().Be("PodNotReady");
        h.Events.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task With_recovery_off_a_refused_node_read_is_not_reported()
    {
        var (h, s) = Arrange(recovery: false);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Ready(h.Client.StatusWrites.Should().ContainSingle().Which.Status!).Reason.Should().Be("PodNotReady");
        h.Events.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_terminating_pod_on_a_node_that_cannot_be_read_is_never_force_deleted()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        var s = Scenarios.Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = true, TimeoutSeconds = 0 });
        var now = h.Clock.GetUtcNow().UtcDateTime;
        var pod = Scenarios.OwnedPod(s, ready: false);
        pod.Metadata.CreationTimestamp = now.AddDays(-2);
        pod.Metadata.DeletionTimestamp = now.AddDays(-1);
        pod.Metadata.DeletionGracePeriodSeconds = 30;
        pod.Status.Conditions.Add(new V1PodCondition { Type = "DisruptionTarget", Status = "True", Reason = "DeletionByTaintManager" });
        h.Client.Put(pod);
        h.Client.Fail("Get V1Node", () => Api.Error(HttpStatusCode.Forbidden, NodeDenied));

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueTerminating);
        h.Client.Http.Calls.Should().BeEmpty();
        Ready(h.Client.StatusWrites.Should().ContainSingle().Which.Status!).Message.Should().StartWith("The pod is still terminating, and node-loss recovery cannot check its node node-a");
    }
}
