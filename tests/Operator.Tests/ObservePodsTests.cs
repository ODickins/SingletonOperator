using System.Net;
using FluentAssertions;
using KubeOps.Abstractions.Events;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// The pod list that guards "two pods never write to one claim" fails closed (review finding 1):
/// when it cannot be read, a Singleton with claims waits with ClaimUsersUnknown instead of
/// creating its pod. The node and unreferenced-claims reads stay best effort.
/// </summary>
public sealed class ObservePodsTests
{
    private static Harness WithBoundClaim(bool retain = false)
    {
        var client = new FakeKubernetesClient();
        client.Put(Scenarios.BoundClaim(Scenarios.WithClaim(retain)));
        return Scenarios.Controller(client);
    }

    public static readonly TheoryData<string> ListFailures = ["403", "429", "500", "timeout", "network"];

    private static Func<Exception> Failure(string kind) => kind switch
    {
        "timeout" => () => new TimeoutException("injected"),
        "network" => () => new HttpRequestException("injected"),
        _ => () => Api.Error(int.Parse(kind, System.Globalization.CultureInfo.InvariantCulture)),
    };

    [Theory]
    [MemberData(nameof(ListFailures))]
    public async Task A_failed_pod_list_blocks_creation_with_ClaimUsersUnknown(string failure)
    {
        var h = WithBoundClaim();
        h.Client.Fail("List V1Pod", Failure(failure));

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().Contain("List V1Pod").And.NotContain("Create V1Pod");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        var ready = h.Client.StatusWrites.Should().ContainSingle().Which.Status!.Conditions.Should().ContainSingle(c => c.Type == "Ready").Which;
        ready.Status.Should().Be("False");
        ready.Reason.Should().Be("ClaimUsersUnknown");
        if (failure is "403" or "429" or "500")
        {
            ready.Message.Should().Contain($"HTTP {failure}: injected HTTP {failure}");
        }
    }

    [Fact]
    public async Task A_refused_pod_list_publishes_one_Forbidden_warning()
    {
        var h = WithBoundClaim();
        h.Client.Fail("List V1Pod", () => Api.Error(HttpStatusCode.Forbidden, "pods is forbidden"));
        var s = Scenarios.WithClaim();

        for (var i = 0; i < 3; i++)
        {
            await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
            h.Clock.Advance(SingletonReconciler.RequeueBlocked);
        }

        var ready = h.Client.StatusWrites[^1].Status!.Conditions.Single(c => c.Type == "Ready");
        ready.Reason.Should().Be("ClaimUsersUnknown");
        h.Events.Published.Should().ContainSingle("retries with the same refusal stay quiet")
            .Which.Should().Be(("Forbidden", ready.Message, EventType.Warning));
        ready.Message.Should().Contain("HTTP 403: pods is forbidden");
        h.Client.StatusWrites[^1].Status!.Phase.Should().NotBe("Failed", "the Singleton waits, as for any other list failure");
    }

    [Theory]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("timeout")]
    public async Task A_transient_pod_list_failure_publishes_no_event(string failure)
    {
        var h = WithBoundClaim();
        h.Client.Fail("List V1Pod", Failure(failure));

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Events.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_pod_on_the_claim_blocks_creation_with_ClaimInUse()
    {
        var h = WithBoundClaim();
        var claimName = Scenarios.BoundClaim(Scenarios.WithClaim()).Metadata.Name;
        h.Client.Put(Scenarios.OtherPodMounting(claimName));

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().NotContain("Create V1Pod");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Should().ContainSingle().Which.Status!.Conditions
            .Should().Contain(c => c.Type == "Ready" && c.Reason == "ClaimInUse" && c.Message.Contains("web-0"));
    }

    [Fact]
    public async Task A_listed_namespace_without_other_users_lets_the_pod_be_created()
    {
        var h = WithBoundClaim();

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().Contain("Create V1Pod");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
    }

    [Fact]
    public async Task Pods_are_not_listed_for_a_Singleton_without_claims()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("List V1Pod", HttpStatusCode.Forbidden);

        await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().NotContain("List V1Pod").And.Contain("Create V1Pod");
    }

    [Fact]
    public async Task A_failed_unreferenced_claims_list_does_not_stop_the_reconcile()
    {
        var h = WithBoundClaim(retain: true);
        h.Client.Fail("List V1PersistentVolumeClaim", HttpStatusCode.Forbidden);

        await h.ReconcileAsync(Scenarios.WithClaim(retain: true), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().Contain("List V1PersistentVolumeClaim").And.Contain("Create V1Pod");
    }

    [Fact]
    public async Task A_failed_node_read_does_not_stop_the_reconcile()
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        var s = Scenarios.Singleton();
        client.Put(Scenarios.OwnedPod(s, ready: false));
        client.Fail("Get V1Node", HttpStatusCode.Forbidden);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        client.Calls.Should().Contain("Get V1Node");
        result.RequeueAfter.Should().NotBe(SingletonReconciler.RequeueBlocked);
        client.StatusWrites.Should().ContainSingle();
    }
}
