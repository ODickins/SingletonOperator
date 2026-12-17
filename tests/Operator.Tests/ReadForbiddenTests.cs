using System.Net;
using FluentAssertions;
using k8s.Models;
using KubeOps.Abstractions.Events;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// A read the reconcile cannot do without (the pod, a claim) refused with 403, e.g. by a trimmed
/// role: nothing is decided or done, the Singleton reports Ready=False with reason Forbidden and a
/// Forbidden warning event, and the reconcile retries after RequeueBlocked until the permission is
/// granted. Retries with the same refusal neither rewrite the status nor publish again. (A refused
/// pod list keeps failing closed with ClaimUsersUnknown: see ObservePodsTests.)
/// </summary>
public sealed class ReadForbiddenTests
{
    private const string PodDenied = "pods \"kuma\" is forbidden: User \"system:serviceaccount:singleton-system:singleton-operator\" cannot get resource \"pods\" in API group \"\" in the namespace \"apps\"";
    private const string ClaimDenied = "persistentvolumeclaims \"kuma-data\" is forbidden: User \"system:serviceaccount:singleton-system:singleton-operator\" cannot get resource \"persistentvolumeclaims\" in API group \"\" in the namespace \"apps\"";

    private static V1Condition Ready(V1SingletonStatus status) => status.Conditions.Single(c => c.Type == SingletonConstants.Conditions.Ready);

    [Fact]
    public async Task A_refused_pod_read_is_reported_as_forbidden_and_retried()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", () => Api.Error(HttpStatusCode.Forbidden, PodDenied));

        var result = await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        const string message = "The operator may not get pods kuma in namespace apps (HTTP 403): " + PodDenied + ". Grant it the permission; retrying every 30s. Until then the pod, if any, is left as it is and may still be running; its state is not tracked, and the pod, node and IP shown are the last ones observed.";
        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Failed);
        Ready(status).Should().Match<V1Condition>(c => c.Status == "False" && c.Reason == "Forbidden" && c.Message == message);
        h.Events.Published.Should().ContainSingle().Which.Should().Be(("Forbidden", message, EventType.Warning));
        h.Client.Calls.Should().NotContain(c => c.StartsWith("Create ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_claim_read_names_the_claim_and_creates_nothing()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1PersistentVolumeClaim", () => Api.Error(HttpStatusCode.Forbidden, ClaimDenied));

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        var ready = Ready(h.Client.StatusWrites.Should().ContainSingle().Which.Status!);
        ready.Reason.Should().Be("Forbidden");
        ready.Message.Should().StartWith("The operator may not get persistentvolumeclaims kuma-data in namespace apps (HTTP 403): " + ClaimDenied);
        h.Client.Calls.Should().NotContain(c => c.StartsWith("Create ", StringComparison.Ordinal) || c.StartsWith("List ", StringComparison.Ordinal));
        h.Client.Http.Calls.Should().BeEmpty("no claim may be patched and no pod deleted");
    }

    [Fact]
    public async Task Retries_with_the_same_refusal_neither_rewrite_the_status_nor_publish_again()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", () => Api.Error(HttpStatusCode.Forbidden, PodDenied));
        var singleton = Scenarios.Singleton();

        for (var i = 0; i < 5; i++)
        {
            var result = await h.ReconcileAsync(singleton, TestContext.Current.CancellationToken);
            result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
            h.Clock.Advance(SingletonReconciler.RequeueBlocked);
        }

        h.Client.StatusWrites.Should().ContainSingle();
        h.Events.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task A_different_refusal_is_recorded_again()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        var singleton = Scenarios.WithClaim();
        h.Client.Fail("Get V1Pod", () => Api.Error(HttpStatusCode.Forbidden, PodDenied), times: 1);
        h.Client.Fail("Get V1PersistentVolumeClaim", () => Api.Error(HttpStatusCode.Forbidden, ClaimDenied));

        await h.ReconcileAsync(singleton, TestContext.Current.CancellationToken);
        await h.ReconcileAsync(singleton, TestContext.Current.CancellationToken);

        h.Client.StatusWrites.Should().HaveCount(2);
        Ready(h.Client.StatusWrites[1].Status!).Message.Should().Contain("get persistentvolumeclaims kuma-data");
        h.Events.Published.Should().HaveCount(2).And.OnlyContain(e => e.Reason == "Forbidden" && e.Type == EventType.Warning);
    }

    [Fact]
    public async Task Existing_status_fields_are_kept()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", HttpStatusCode.Forbidden);
        var restarted = h.Clock.GetUtcNow().UtcDateTime.AddHours(-1);
        restarted = restarted.AddTicks(-(restarted.Ticks % TimeSpan.TicksPerSecond));
        var singleton = Scenarios.Singleton(s => s.Status = new V1SingletonStatus
        {
            Phase = SingletonConstants.Phases.Running,
            PodName = Scenarios.Name,
            NodeName = "node-a",
            PodIP = "10.0.0.7",
            RestartCount = 4,
            LastRestartTime = restarted,
            ConsecutiveFailures = 1,
            ObservedGeneration = 3,
        });

        await h.ReconcileAsync(singleton, TestContext.Current.CancellationToken);

        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Should().Match<V1SingletonStatus>(s =>
            s.PodName == Scenarios.Name && s.NodeName == "node-a" && s.PodIP == "10.0.0.7"
            && s.RestartCount == 4 && s.LastRestartTime == restarted && s.ConsecutiveFailures == 1);
    }

    [Fact]
    public async Task It_recovers_by_itself_once_the_permission_is_granted()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", HttpStatusCode.Forbidden, times: 1);
        var singleton = Scenarios.Singleton();

        await h.ReconcileAsync(singleton, TestContext.Current.CancellationToken);
        var result = await h.ReconcileAsync(singleton, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.Calls.Should().Contain("Create V1Pod");
        var status = h.Client.StatusWrites[^1].Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Pending);
        Ready(status).Reason.Should().NotBe("Forbidden");
    }

    [Fact]
    public async Task A_refused_status_write_is_swallowed_and_still_retried()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", HttpStatusCode.Forbidden);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Forbidden);

        var result = await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Should().ContainSingle();
        h.Events.Reasons.Should().Equal("Forbidden");
    }
}
