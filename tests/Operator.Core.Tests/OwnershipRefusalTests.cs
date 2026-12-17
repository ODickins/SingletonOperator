using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

/// <summary>
/// A claim-ownership patch the API server refuses (400, 403, 422; e.g. an admission policy that
/// forbids editing claim owner references). The owner references only decide what the garbage
/// collector deletes with the Singleton, so the refusal is reported on the ClaimOwnership condition
/// and the pod is managed as usual; only another Singleton's reference left on a claim blocks a new
/// pod on it.
/// </summary>
public sealed class OwnershipRefusalTests
{
    private static OwnershipRefusal Refused(string claim) => new(claim, 403, "denied by policy");

    private static ReconcileAction DecideRefused(V1Singleton s, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim> unreferenced, params OwnershipRefusal[] refused) =>
        SingletonReconciler.Decide(s, pod, claims, unreferenced, new PodsListed([]), new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now, refused);

    private static V1SingletonStatus ComputeRefused(V1Singleton s, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim> unreferenced, ReconcileAction executed, params OwnershipRefusal[] refused) =>
        StatusCalculator.Compute(s, pod, claims, new PodsListed([]), unreferenced, refused, executed, Now);

    private static V1Condition Condition(V1SingletonStatus status, string type) => status.Conditions.Single(c => c.Type == type);

    /// <summary>An unreferenced claim that still has this Singleton's owner reference.</summary>
    private static (V1Singleton Singleton, V1PersistentVolumeClaim Stale) RetainWithStaleClaim()
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, StorageEntry("old", "1Gi", retainOnDelete: false));
        SetRetain(s, retain: true);
        return (s, stale);
    }

    /// <summary>A claim labelled for this Singleton that still carries another Singleton's owner reference.</summary>
    private static V1PersistentVolumeClaim HandedOver(V1Singleton s)
    {
        var claim = Claim(s);
        claim.Metadata.OwnerReferences =
        [
            new V1OwnerReference { ApiVersion = ApiVersion, Kind = Kind, Name = "previous", Uid = "other-singleton-uid" },
        ];
        return claim;
    }

    [Fact]
    public void A_refused_release_keeps_a_healthy_singleton_running_and_ready()
    {
        var (s, stale) = RetainWithStaleClaim();
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];

        var action = DecideRefused(s, pod, claims, [stale], Refused("kuma-old"));
        action.Value.Should().BeOfType<UpdateStatus>();
        var status = ComputeRefused(s, pod, claims, [stale], action, Refused("kuma-old"));

        status.Phase.Should().Be(Phases.Running);
        Condition(status, Conditions.Ready).Should().Match<V1Condition>(c => c.Status == "True" && c.Reason == "PodReady");
        var ownership = Condition(status, Conditions.ClaimOwnership);
        ownership.Status.Should().Be("False");
        ownership.Reason.Should().Be("Rejected");
        ownership.Message.Should().Contain("Claim kuma-old").And.Contain("HTTP 403: denied by policy").And.Contain("although no storage entry refers to it any more");
    }

    [Fact]
    public void Once_recorded_the_refusal_is_steady_and_the_status_is_not_rewritten()
    {
        var (s, stale) = RetainWithStaleClaim();
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];
        s.Status = ComputeRefused(s, pod, claims, [stale], new UpdateStatus(), Refused("kuma-old"));

        var again = DecideRefused(s, pod, claims, [stale], Refused("kuma-old"));

        again.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.Steady);
        StatusCalculator.Equivalent(s.Status, ComputeRefused(s, pod, claims, [stale], again, Refused("kuma-old"))).Should().BeTrue();
    }

    [Fact]
    public void Without_a_refusal_the_same_release_is_still_attempted()
    {
        var (s, stale) = RetainWithStaleClaim();
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];
        s.Status = ComputeRefused(s, pod, claims, [stale], new UpdateStatus(), Refused("kuma-old"));

        // Every reconcile tries again, so a fixed policy or role heals it without anyone acting.
        DecideRefused(s, pod, claims, [stale]).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Claim.Metadata.Name.Should().Be("kuma-old");
    }

    [Fact]
    public void A_refused_release_does_not_stop_the_next_unreferenced_claim_from_being_released()
    {
        var (s, stale) = RetainWithStaleClaim();
        var older = PvcBuilder.Build(WithStorage(retain: false), StorageEntry("older", "1Gi", retainOnDelete: false));

        DecideRefused(s, new PodRunning(OwnedPod(s)), [ObservePvc(s, Claim(s))], [stale, older], Refused("kuma-old")).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Claim.Metadata.Name.Should().Be("kuma-older");
    }

    [Fact]
    public void A_refused_adoption_with_retain_on_delete_false_does_not_hold_up_pod_creation()
    {
        // Created with retainOnDelete: true (no owner reference); the entry now says false. Without the reference
        // the claim would outlive the Singleton: data kept, the safe direction.
        var s = WithStorage(retain: true);
        var claim = Claim(s);
        SetRetain(s, retain: false);
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, claim)];

        var action = DecideRefused(s, new NoPod(), claims, [], Refused("kuma-data"));

        action.Value.Should().BeOfType<CreatePod>();
        var status = ComputeRefused(s, new NoPod(), claims, [], action, Refused("kuma-data"));
        status.Phase.Should().Be(Phases.Pending);
        Condition(status, Conditions.ClaimOwnership).Message.Should().Contain("would be kept when the Singleton is deleted despite retainOnDelete: false on storage entry data");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("failed")]
    [InlineData("drifted")]
    public void A_refused_release_of_a_mounted_retained_claim_does_not_hold_up_the_pod(string podKind)
    {
        var s = WithStorage(retain: false);
        var claim = Claim(s);
        SetRetain(s, retain: true);
        PodState pod = podKind switch
        {
            "none" => new NoPod(),
            "failed" => new PodFailed(OwnedPod(s, "Failed")),
            _ => new PodDrifted(OwnedPod(s), "old", "new"),
        };

        var action = DecideRefused(s, pod, [ObservePvc(s, claim)], [], Refused("kuma-data"));

        if (podKind == "none")
        {
            action.Value.Should().BeOfType<CreatePod>();
        }
        else
        {
            action.Value.Should().BeOfType<DeletePod>();
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("drifted")]
    public void A_refused_hand_over_blocks_a_new_pod_on_the_claim(string podKind)
    {
        var s = WithStorage(retain: true);
        PodState pod = podKind == "none" ? new NoPod() : new PodDrifted(OwnedPod(s), "old", "new");
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, HandedOver(s))];
        var stale = PvcBuilder.Build(WithStorage(retain: false), StorageEntry("old", "1Gi", retainOnDelete: false));

        // The pending release of an unreferenced claim does not replace the wait (no phase flap).
        var action = DecideRefused(s, pod, claims, [stale], Refused("kuma-data"));

        action.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.ClaimOwnershipRejected);
        var status = ComputeRefused(s, pod, claims, [stale], action, Refused("kuma-data"));
        status.Phase.Should().Be(Phases.Failed);
        var ready = Condition(status, Conditions.Ready);
        ready.Reason.Should().Be("Rejected");
        ready.Message.Should().Contain("Singleton previous").And.Contain("HTTP 403: denied by policy").And.Contain("No new pod is started");
        Condition(status, Conditions.ClaimOwnership).Reason.Should().Be("Rejected");
    }

    [Fact]
    public void A_refused_hand_over_leaves_a_running_pod_alone()
    {
        var s = WithStorage(retain: true);
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, HandedOver(s))];

        var action = DecideRefused(s, pod, claims, [], Refused("kuma-data"));

        action.Value.Should().BeOfType<UpdateStatus>();
        var status = ComputeRefused(s, pod, claims, [], action, Refused("kuma-data"));
        status.Phase.Should().Be(Phases.Running);
        Condition(status, Conditions.Ready).Status.Should().Be("True");
        Condition(status, Conditions.ClaimOwnership).Reason.Should().Be("Rejected");
    }

    [Fact]
    public void A_refused_hand_over_still_cleans_up_a_failed_pod_and_stops_a_suspended_one()
    {
        var s = WithStorage(retain: true);
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, HandedOver(s))];

        DecideRefused(s, new PodFailed(OwnedPod(s, "Failed")), claims, [], Refused("kuma-data")).Value
            .Should().BeOfType<DeletePod>().Which.Reason.Should().Be(DeleteReason.Terminated);

        s.Spec.Suspend = true;
        DecideRefused(s, new NoPod(), claims, [], Refused("kuma-data")).Value
            .Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.Suspended);
    }

    [Fact]
    public void A_reconcile_that_does_not_reach_the_patch_keeps_the_rejection_instead_of_flapping()
    {
        var (s, stale) = RetainWithStaleClaim();
        var pod = new PodRunning(OwnedPod(s, ready: false));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];
        s.Status = ComputeRefused(s, pod, claims, [stale], new UpdateStatus(), Refused("kuma-old"));

        // E.g. a lost node was waited on and the patch was not attempted this time.
        var status = ComputeRefused(s, pod, claims, [stale], new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));

        Condition(status, Conditions.ClaimOwnership).Should().BeEquivalentTo(Condition(s.Status, Conditions.ClaimOwnership));
    }

    [Fact]
    public void Unreferenced_claims_that_could_not_be_listed_keep_the_last_condition()
    {
        var (s, stale) = RetainWithStaleClaim();
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];
        s.Status = ComputeRefused(s, pod, claims, [stale], new UpdateStatus(), Refused("kuma-old"));

        // Unknown is not "none": reporting InSync would flip back on the next good pass and repeat the event.
        var action = SingletonReconciler.Decide(s, pod, claims, unreferenced: null, new PodsListed([]), new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now);
        var status = StatusCalculator.Compute(s, pod, claims, new PodsListed([]), unreferenced: null, [], action, Now);

        action.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.Steady);
        StatusCalculator.Equivalent(s.Status, status).Should().BeTrue();
    }

    [Fact]
    public void Unreferenced_claims_that_could_not_be_listed_before_any_condition_are_Unknown()
    {
        // A new Singleton: there is no last condition to keep. An unreferenced claim may still carry
        // this Singleton's owner reference, so InSync would flip to Rejected (with its event) on the
        // next good pass.
        var s = WithStorage(retain: true);
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];

        var first = StatusCalculator.Compute(s, pod, claims, new PodsListed([]), unreferenced: null, [], new UpdateStatus(), Now);

        Condition(first, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "Unknown" && c.Reason == "ClaimsNotListed");

        // Still unknown on the next pass: kept as Unknown, not turned into False.
        s.Status = first;
        var second = StatusCalculator.Compute(s, pod, claims, new PodsListed([]), unreferenced: null, [], new UpdateStatus(), Now.AddMinutes(1));
        StatusCalculator.Equivalent(first, second).Should().BeTrue();
        Condition(second, Conditions.ClaimOwnership).LastTransitionTime.Should().Be(Condition(first, Conditions.ClaimOwnership).LastTransitionTime);

        // Once listed, the condition is computed as usual.
        var listed = StatusCalculator.Compute(s, pod, claims, new PodsListed([]), unreferenced: [], [], new UpdateStatus(), Now.AddMinutes(2));
        Condition(listed, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "True" && c.Reason == "InSync");
    }

    [Fact]
    public void A_refusal_in_the_same_reconcile_is_reported_even_when_the_unreferenced_claims_are_unknown()
    {
        var s = WithStorage(retain: false);
        var claim = Claim(s);
        SetRetain(s, retain: true);
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, claim)];
        var pod = new PodRunning(OwnedPod(s));
        s.Status = ComputeRefused(s, pod, claims, [], new UpdateStatus());

        var status = StatusCalculator.Compute(s, pod, claims, new PodsListed([]), unreferenced: null, [Refused("kuma-data")], new UpdateStatus(), Now);

        Condition(status, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Reason == "Rejected" && c.Message!.Contains("Claim kuma-data"));
    }

    [Fact]
    public void A_refused_request_after_an_ownership_refusal_reports_both()
    {
        // retainOnDelete: false on a claim created with true; its adoption was refused, then the pod create too.
        var s = WithStorage(retain: true);
        var claim = Claim(s);
        SetRetain(s, retain: false);
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, claim)];

        var status = StatusCalculator.Rejected(s, "invalid template", Now, podGone: true, claims, [], [Refused("kuma-data")]);

        status.Phase.Should().Be(Phases.Failed);
        Condition(status, Conditions.Ready).Should().Match<V1Condition>(c => c.Reason == "Rejected" && c.Message == "invalid template");
        Condition(status, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Reason == "Rejected" && c.Message!.Contains("Claim kuma-data"));

        // Without a refusal in this reconcile the last value stays, as for any other blocked status.
        s.Status = status;
        var again = StatusCalculator.Rejected(s, "invalid template", Now, podGone: true, claims, [], []);
        Condition(again, Conditions.ClaimOwnership).Should().BeEquivalentTo(Condition(status, Conditions.ClaimOwnership));
    }

    [Fact]
    public void The_hand_over_message_says_the_claim_goes_once_the_other_singleton_is_gone()
    {
        var s = WithStorage(retain: true);
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, HandedOver(s))];

        var status = ComputeRefused(s, pod, claims, [], new UpdateStatus(), Refused("kuma-data"));

        Condition(status, Conditions.ClaimOwnership).Message.Should()
            .Contain("Claim kuma-data carries an owner reference to Singleton previous (UID other-singleton-uid); the garbage collector deletes the claim once that Singleton is gone");
    }

    [Fact]
    public void The_condition_clears_once_the_claims_are_in_step()
    {
        var (s, stale) = RetainWithStaleClaim();
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];
        s.Status = ComputeRefused(s, pod, claims, [stale], new UpdateStatus(), Refused("kuma-old"));

        var applied = ComputeRefused(s, pod, claims, [stale], new SetPvcOwnership(stale, Owned: false));
        stale.Metadata.OwnerReferences = null;
        var released = ComputeRefused(s, pod, claims, [stale], new UpdateStatus());

        Condition(applied, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "True" && c.Reason == "InSync");
        Condition(released, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "True" && c.Reason == "InSync");
    }

    [Fact]
    public void Out_of_step_claims_that_were_not_refused_are_reported_as_updating()
    {
        var s = WithStorage(retain: false);
        var claim = Claim(s);
        SetRetain(s, retain: true);
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, claim)];

        var status = ComputeRefused(s, new PodRunning(OwnedPod(s, ready: false)), claims, [], new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));

        Condition(status, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "False" && c.Reason == "Updating" && c.Message!.Contains("kuma-data"));
    }

    [Fact]
    public void A_refused_release_of_a_referenced_claim_names_its_entry()
    {
        var s = WithStorage(retain: false);
        var claim = Claim(s);
        SetRetain(s, retain: true);
        var pod = new PodRunning(OwnedPod(s));
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, claim)];

        var status = ComputeRefused(s, pod, claims, [], new UpdateStatus(), Refused("kuma-data"));

        Condition(status, Conditions.ClaimOwnership).Message.Should()
            .Contain("Claim kuma-data still has an owner reference to this Singleton, so deleting the Singleton would delete the claim and its data despite retainOnDelete on storage entry data")
            .And.Contain("Remove the reference by hand before deleting the Singleton.");
    }

    [Fact]
    public void A_refusal_on_one_claim_leaves_the_others_to_their_own_entries()
    {
        // data: retainOnDelete false, created unowned (adoption refused). cache: retainOnDelete
        // true, created owned (release still due). Each claim's refusal is its own.
        var s = Singleton(x =>
        {
            AddVolume(x, StorageEntry("data", "2Gi", retainOnDelete: true), "/data");
            AddVolume(x, StorageEntry("cache", "1Gi", retainOnDelete: false), "/cache");
        });
        var data = Claim(s);
        var cache = PvcBuilder.Build(s, s.Spec.Storage![1]);
        cache.Status = new V1PersistentVolumeClaimStatus { Phase = "Bound" };
        s.Spec.Storage[0].RetainOnDelete = false;
        s.Spec.Storage[1].RetainOnDelete = true;
        IReadOnlyList<ObservedClaim> claims = [SingletonReconciler.ObservePvc(s, s.Spec.Storage[0], data), SingletonReconciler.ObservePvc(s, s.Spec.Storage[1], cache)];
        var pod = new PodRunning(OwnedPod(s));

        DecideRefused(s, pod, claims, []).Value.Should().BeOfType<SetPvcOwnership>()
            .Which.Should().Match<SetPvcOwnership>(o => o.Claim.Metadata.Name == "kuma-data" && o.Owned);
        var next = DecideRefused(s, pod, claims, [], Refused("kuma-data"));
        next.Value.Should().BeOfType<SetPvcOwnership>()
            .Which.Should().Match<SetPvcOwnership>(o => o.Claim.Metadata.Name == "kuma-cache" && !o.Owned);

        var status = ComputeRefused(s, pod, claims, [], next, Refused("kuma-data"));
        var ownership = Condition(status, Conditions.ClaimOwnership);
        ownership.Reason.Should().Be("Rejected");
        ownership.Message.Should().Contain("Claim kuma-data has no owner reference to this Singleton, so it would be kept when the Singleton is deleted despite retainOnDelete: false on storage entry data")
            .And.NotContain("kuma-cache", "the release of kuma-cache was just applied");
        status.Phase.Should().Be(Phases.Running);
    }

    [Fact]
    public void Without_claims_the_condition_is_true()
    {
        var s = Singleton();

        var status = Compute(s, new NoPod(), NoStorage, Decide(s, new NoPod(), NoStorage), Now);

        Condition(status, Conditions.ClaimOwnership).Should().Match<V1Condition>(c => c.Status == "True" && c.Reason == "NoClaims");
    }
}
