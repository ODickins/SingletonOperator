using System.Net;
using FluentAssertions;
using k8s.Models;
using KubeOps.Abstractions.Events;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// A claim-ownership patch refused with 400, 403 or 422 (a policy engine that forbids editing claim
/// owner references, or a role without persistentvolumeclaims/patch or singletons/finalizers): the
/// reconcile goes on without it, the refusal is reported on the ClaimOwnership condition with one
/// ClaimOwnershipRejected warning per change, and phase and Ready keep following the pod. Only a
/// claim that still carries another Singleton's owner reference blocks a new pod.
/// </summary>
public sealed class OwnershipRejectedTests
{
    private static V1Condition Condition(V1SingletonStatus status, string type) => status.Conditions.Single(c => c.Type == type);

    /// <summary>A running ready pod, and an unreferenced claim that still has our owner reference.</summary>
    private static (Harness Harness, V1Singleton Singleton) HealthyWithStaleClaim()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        var s = Scenarios.WithClaim(retain: true);
        h.Client.Put(Scenarios.BoundClaim(s));
        h.Client.Put(Scenarios.OwnedPod(s));
        var owner = Scenarios.WithClaim(retain: false);
        owner.Spec.Storage![0].Name = "old";
        var stale = PvcBuilder.Build(owner, owner.Spec.Storage[0]);
        stale.Metadata.ResourceVersion = "43";
        h.Client.Put(stale);
        return (h, s);
    }

    [Fact]
    public async Task An_unreferenced_claim_is_released_even_when_every_entry_deletes_its_claim()
    {
        // The entry that asked for deletion is gone; retainOnDelete defaults to true, so the claim
        // is kept. The claims are listed whatever the remaining entries say.
        var (h, _) = HealthyWithStaleClaim();
        var s = Scenarios.WithClaim(retain: false);
        h.Client.Put(Scenarios.BoundClaim(s));

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.Http.Calls.Where(c => c.Method == HttpMethod.Patch).Select(c => c.PathAndQuery)
            .Should().ContainSingle().Which.Should().Contain("/persistentvolumeclaims/kuma-old");
        h.Events.Reasons.Should().Contain("ClaimReleased");
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(422)]
    public async Task A_refused_release_leaves_a_healthy_singleton_running_with_a_warning(int code)
    {
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", (HttpStatusCode)code);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Running);
        Condition(status, SingletonConstants.Conditions.Ready).Should().Match<V1Condition>(c => c.Status == "True" && c.Reason == "PodReady");
        var ownership = Condition(status, SingletonConstants.Conditions.ClaimOwnership);
        ownership.Should().Match<V1Condition>(c => c.Status == "False" && c.Reason == "Rejected");
        ownership.Message.Should().Contain("Claim kuma-old").And.Contain($"HTTP {code}: injected HTTP {code}");
        h.Events.Published.Should().ContainSingle().Which.Should().Be(("ClaimOwnershipRejected", ownership.Message, EventType.Warning));
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueSteady);
    }

    [Fact]
    public async Task Retries_with_the_same_refusal_neither_rewrite_the_status_nor_publish_again()
    {
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", HttpStatusCode.Forbidden);

        for (var i = 0; i < 5; i++)
        {
            var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
            h.Clock.Advance(result.RequeueAfter ?? SingletonReconciler.RequeueSteady);
        }

        h.Client.StatusWrites.Should().ContainSingle();
        h.Events.Published.Should().ContainSingle();
        s.Status!.Phase.Should().Be(SingletonConstants.Phases.Running);
        // Each reconcile tried again, so a fixed policy heals it without anyone acting.
        h.Client.Http.Calls.Count(c => c.Method == HttpMethod.Patch).Should().Be(5);
    }

    [Fact]
    public async Task Once_the_patch_is_accepted_the_condition_clears()
    {
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", HttpStatusCode.Forbidden);
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.Http.Respond = _ => null;
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Condition(s.Status!, SingletonConstants.Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "True" && c.Reason == "InSync");
        h.Events.Reasons.Should().Equal("ClaimOwnershipRejected", "ClaimReleased");
    }

    [Fact]
    public async Task A_refusal_is_counted_in_the_alertable_metric_until_it_clears()
    {
        // Phase stays Running, so singleton_phase{phase="Failed"} cannot catch it; for a retained claim
        // deleting the Singleton would delete the claim, so it needs a metric of its own.
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", HttpStatusCode.Forbidden);
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
        h.Metrics.OwnershipRejectedCount().Should().Be(1);
        h.Metrics.PhaseCounts().Should().NotContainKey(SingletonConstants.Phases.Failed);

        h.Client.Http.Respond = _ => null;
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
        h.Metrics.OwnershipRejectedCount().Should().Be(0);
    }

    [Fact]
    public async Task A_deleted_singleton_is_no_longer_counted()
    {
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", HttpStatusCode.Forbidden);
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        await h.Controller.DeletedAsync(s, TestContext.Current.CancellationToken);

        h.Metrics.OwnershipRejectedCount().Should().Be(0);
    }

    [Fact]
    public async Task A_failed_claim_list_keeps_the_rejection_and_does_not_repeat_the_event()
    {
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", HttpStatusCode.Forbidden);
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        // One blip: the unreferenced claims are unknown, not absent, so nothing is reported in step.
        h.Client.Fail("List V1PersistentVolumeClaim", HttpStatusCode.InternalServerError, times: 1);
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
        Condition(s.Status!, SingletonConstants.Conditions.ClaimOwnership).Reason.Should().Be("Rejected");
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.StatusWrites.Should().ContainSingle();
        h.Events.Published.Should().ContainSingle();
        h.Metrics.OwnershipRejectedCount().Should().Be(1);
    }

    [Fact]
    public async Task A_claim_list_that_fails_on_the_first_pass_reports_unknown_not_in_sync()
    {
        // No condition to keep yet: "in sync" would flip to Rejected on the next good pass and
        // publish the warning as if something had changed.
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", HttpStatusCode.Forbidden);
        h.Client.Fail("List V1PersistentVolumeClaim", HttpStatusCode.InternalServerError, times: 1);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Condition(s.Status!, SingletonConstants.Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "Unknown" && c.Reason == "ClaimsNotListed");
        h.Events.Published.Should().BeEmpty();
        h.Metrics.OwnershipRejectedCount().Should().Be(0);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Condition(s.Status!, SingletonConstants.Conditions.ClaimOwnership).Reason.Should().Be("Rejected");
        h.Events.Reasons.Should().Equal("ClaimOwnershipRejected");
    }

    [Fact]
    public async Task A_singleton_being_deleted_keeps_its_rejection_and_stays_counted()
    {
        // While it is being deleted (foreground deletion) the claims are not listed: that is "not
        // looked", not "none", so the warning does not turn InSync just as the garbage collector
        // deletes the retained claim it is about.
        var (h, s) = HealthyWithStaleClaim();
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/kuma-old", HttpStatusCode.Forbidden);
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
        h.Metrics.OwnershipRejectedCount().Should().Be(1);

        s.Metadata.DeletionTimestamp = h.Clock.GetUtcNow().UtcDateTime;
        s.Metadata.Finalizers = ["foregroundDeletion"];
        h.Client.Put(s);
        await h.Controller.ReconcileDeletingAsync(s, TestContext.Current.CancellationToken);

        h.Client.Calls.Count(c => c == "List V1PersistentVolumeClaim").Should().Be(1, "only the first pass lists the claims");
        Condition(s.Status!, SingletonConstants.Conditions.ClaimOwnership).Reason.Should().Be("Rejected");
        h.Metrics.OwnershipRejectedCount().Should().Be(1);
        h.Events.Reasons.Should().ContainSingle(r => r == "ClaimOwnershipRejected");
    }

    [Fact]
    public async Task A_later_refusal_of_the_pod_still_reports_the_ownership_refusal()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        // Created with retainOnDelete: true (no owner reference); the entry now says false. Both the adoption
        // and the pod create (e.g. an invalid template) are refused.
        var s = Scenarios.WithClaim(retain: false);
        h.Client.Put(Scenarios.BoundClaim(Scenarios.WithClaim(retain: true)));
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/", HttpStatusCode.Forbidden);
        h.Client.Fail("Create V1Pod", HttpStatusCode.UnprocessableEntity);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Failed);
        Condition(status, SingletonConstants.Conditions.Ready).Reason.Should().Be("Rejected");
        Condition(status, SingletonConstants.Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "False" && c.Reason == "Rejected" && c.Message!.Contains("Claim kuma-data"));
        h.Events.Reasons.Should().BeEquivalentTo("Rejected", "ClaimOwnershipRejected");
    }

    [Fact]
    public async Task A_refused_adoption_does_not_stop_the_pod_from_being_created()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        // Created with retainOnDelete: true (no owner reference); the entry now says false.
        var s = Scenarios.WithClaim(retain: false);
        h.Client.Put(Scenarios.BoundClaim(Scenarios.WithClaim(retain: true)));
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/", HttpStatusCode.Forbidden);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.Stored<V1Pod>(Scenarios.Name, Scenarios.Ns).Should().NotBeNull();
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Pending);
        Condition(status, SingletonConstants.Conditions.ClaimOwnership).Reason.Should().Be("Rejected");
        h.Events.Reasons.Should().BeEquivalentTo("PodCreated", "ClaimOwnershipRejected");
    }

    [Fact]
    public async Task A_refused_hand_over_creates_no_pod_and_reports_failed()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        var s = Scenarios.WithClaim(retain: true);
        var claim = Scenarios.BoundClaim(s);
        claim.Metadata.OwnerReferences =
        [
            new V1OwnerReference { ApiVersion = SingletonConstants.ApiVersion, Kind = SingletonConstants.Kind, Name = "previous", Uid = "other-singleton-uid" },
        ];
        h.Client.Put(claim);
        h.Client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/", HttpStatusCode.Forbidden);

        for (var i = 0; i < 3; i++)
        {
            var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
            result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        }

        h.Client.Stored<V1Pod>(Scenarios.Name, Scenarios.Ns).Should().BeNull();
        h.Client.Calls.Should().NotContain("Create V1Pod");
        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Failed);
        var ready = Condition(status, SingletonConstants.Conditions.Ready);
        ready.Reason.Should().Be("Rejected");
        ready.Message.Should().Contain("Singleton previous (UID other-singleton-uid)").And.Contain("HTTP 403: injected HTTP 403")
            .And.Contain("the garbage collector deletes the claim once that Singleton is gone");
        h.Events.Published.Should().ContainSingle().Which.Reason.Should().Be("ClaimOwnershipRejected");
    }
}
