using k8s.Models;
using FluentAssertions;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class MultiVolumeTests
{
    private static V1Singleton TwoVolumes(bool retain = true) => Singleton(s =>
    {
        AddVolume(s, VolumeClaim("data", "2Gi"), "/data");
        AddVolume(s, VolumeClaim("cache", "1Gi", storageClassName: "fast"), "/cache");
        SetRetain(s, retain);
    });

    private static ObservedClaim Observe(V1Singleton s, int index, string? phase)
    {
        var volume = s.Spec.VolumeClaims![index];
        var claim = phase is null ? null : PvcBuilder.Build(s, volume);
        if (claim is not null)
        {
            claim.Metadata.Uid = $"pvc-{index}";
            claim.Status = new() { Phase = phase };
            claim.Spec.VolumeName = $"pv-{index}";
        }

        return SingletonReconciler.ObservePvc(s, volume, claim);
    }

    [Fact]
    public void Every_missing_claim_is_created_one_step_at_a_time_before_the_pod()
    {
        var s = TwoVolumes(retain: false);

        Decide(s, new NoPod(), [Observe(s, 0, null), Observe(s, 1, null)]).Value
            .Should().BeOfType<CreatePvc>().Which.Claim.Metadata.Name.Should().Be("kuma-data");

        var second = Decide(s, new NoPod(), [Observe(s, 0, "Bound"), Observe(s, 1, null)]).Value
            .Should().BeOfType<CreatePvc>().Subject.Claim;
        second.Metadata.Name.Should().Be("kuma-cache");
        second.Spec.StorageClassName.Should().Be("fast");
        second.Metadata.OwnerReferences.Should().ContainSingle(o => o.Uid == Uid);

        Decide(s, new NoPod(), [Observe(s, 0, "Bound"), Observe(s, 1, "Pending")]).Value.Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void The_pod_gets_a_volume_per_volume_claim_and_keeps_the_templates_mounts()
    {
        var s = TwoVolumes();
        s.Spec.Template.Spec.InitContainers = [new() { Name = "init", Image = "busybox" }];

        var pod = PodBuilder.Build(s);

        pod.Spec.Volumes.Should().HaveCount(2)
            .And.Contain(v => v.Name == "data" && v.PersistentVolumeClaim.ClaimName == "kuma-data")
            .And.Contain(v => v.Name == "cache" && v.PersistentVolumeClaim.ClaimName == "kuma-cache");
        pod.Spec.Containers[0].VolumeMounts.Select(m => (m.Name, m.MountPath)).Should().Equal(("data", "/data"), ("cache", "/cache"));
        // As in a StatefulSet, only the template's own volumeMounts mount a claim.
        pod.Spec.InitContainers[0].VolumeMounts.Should().BeNullOrEmpty();
    }

    [Fact]
    public void Reordering_the_list_does_not_restart_the_pod()
    {
        var s = TwoVolumes();
        var reordered = TwoVolumes();
        reordered.Spec.VolumeClaims = [.. reordered.Spec.VolumeClaims!.Reverse()];

        PodBuilder.TemplateHash(reordered).Should().Be(PodBuilder.TemplateHash(s));
    }

    [Fact]
    public void Adding_or_removing_a_volume_recreates_the_pod()
    {
        var one = WithStorage();
        var two = WithStorage();
        two.Spec.VolumeClaims!.Add(VolumeClaim("cache", "1Gi"));

        PodBuilder.TemplateHash(two).Should().NotBe(PodBuilder.TemplateHash(one));
    }

    [Fact]
    public void A_foreign_second_claim_blocks_creation()
    {
        var s = TwoVolumes();
        var foreign = Observe(s, 1, "Bound");
        foreign.State.Value.Should().BeOfType<PvcBound>();
        var claim = ((PvcBound)foreign.State.Value!).Claim;
        claim.Metadata.Labels.Clear();
        var observed = SingletonReconciler.ObservePvc(s, s.Spec.VolumeClaims![1], claim);

        Decide(s, new NoPod(), [Observe(s, 0, "Bound"), observed]).Value
            .Should().Be(new Wait(WaitReason.NameConflict, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Ownership_follows_the_policy_for_every_claim()
    {
        var s = TwoVolumes(retain: true);
        IReadOnlyList<ObservedClaim> unowned = [Observe(s, 0, "Bound"), Observe(s, 1, "Bound")];
        SetRetain(s, retain: false);
        IReadOnlyList<ObservedClaim> firstOwned = [Observe(s, 0, "Bound"), unowned[1]];

        Decide(s, new PodRunning(OwnedPod(s)), unowned).Value.Should().BeOfType<SetPvcOwnership>()
            .Which.Should().Match<SetPvcOwnership>(o => o.Claim.Metadata.Name == "kuma-data" && o.Owned);
        Decide(s, new PodRunning(OwnedPod(s)), firstOwned).Value.Should().BeOfType<SetPvcOwnership>()
            .Which.Should().Match<SetPvcOwnership>(o => o.Claim.Metadata.Name == "kuma-cache" && o.Owned);
    }

    [Fact]
    public void Storage_is_bound_only_when_every_claim_is()
    {
        var s = TwoVolumes();
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s));

        var partial = Compute(s, pod, [Observe(s, 0, "Bound"), Observe(s, 1, "Pending")], new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == Conditions.StorageBound);
        partial.Status.Should().Be("False");
        partial.Reason.Should().Be("ClaimPending");
        partial.Message.Should().StartWith("cache:");

        var worst = Compute(s, new NoPod(), [Observe(s, 0, null), Observe(s, 1, "Pending")], new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == Conditions.StorageBound);
        worst.Reason.Should().Be("ClaimMissing");
        worst.Message.Should().Contain("data:").And.Contain("cache:");

        var all = Compute(s, pod, [Observe(s, 0, "Bound"), Observe(s, 1, "Bound")], new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == Conditions.StorageBound);
        all.Status.Should().Be("True");
        all.Message.Should().Be("All 2 claims are bound.");
    }

    [Fact]
    public void Hash_with_two_volumes_is_pinned()
    {
        // Pins the array form and the sort by name of the storage part of the hash.
        PodBuilder.TemplateHash(TwoVolumes()).Should().Be("ccdf2e456b40f6053370");
    }

    [Fact]
    public void A_foreign_first_claim_does_not_stop_the_second_from_being_created_while_the_pod_runs()
    {
        var s = TwoVolumes();
        var first = Observe(s, 0, "Bound");
        var claim = ((PvcBound)first.State.Value!).Claim;
        claim.Metadata.Labels.Clear();
        var foreign = SingletonReconciler.ObservePvc(s, s.Spec.VolumeClaims![0], claim);

        Decide(s, new PodRunning(OwnedPod(s)), [foreign, Observe(s, 1, null)]).Value
            .Should().BeOfType<CreatePvc>().Which.Claim.Metadata.Name.Should().Be("kuma-cache");
    }

    [Fact]
    public void A_terminating_second_claim_blocks_creation()
    {
        var s = TwoVolumes();
        var second = Observe(s, 1, "Bound");
        var claim = ((PvcBound)second.State.Value!).Claim;
        claim.Metadata.DeletionTimestamp = Now;
        var terminating = SingletonReconciler.ObservePvc(s, s.Spec.VolumeClaims![1], claim);

        Decide(s, new NoPod(), [Observe(s, 0, "Bound"), terminating]).Value
            .Should().Be(new Wait(WaitReason.PvcTerminating, SingletonReconciler.RequeueTerminating));
    }

    [Fact]
    public void Drift_on_several_claims_is_reported_together()
    {
        var s = TwoVolumes();
        IReadOnlyList<ObservedClaim> claims = [Observe(s, 0, "Bound"), Observe(s, 1, "Bound")];
        s.Spec.VolumeClaims![0].Spec.Resources.Requests.Storage = "20Gi";
        s.Spec.VolumeClaims[1].Spec.Resources.Requests.Storage = "10Gi";

        var bound = Compute(s, SingletonReconciler.ObservePod(s, OwnedPod(s)), claims, new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == Conditions.StorageBound);

        bound.Reason.Should().Be("ClaimSpecDiffers");
        bound.Message.Should().Contain("data:").And.Contain("20Gi").And.Contain("cache:").And.Contain("10Gi");
    }

    [Fact]
    public void Two_volume_claims_on_one_claim_name_are_refused_and_reported()
    {
        var s = TwoVolumes();
        s.Spec.VolumeClaims![1].ClaimName = "kuma-data";

        SingletonReconciler.HasDuplicateClaimNames(s).Should().BeTrue();
        var action = Decide(s, new NoPod(), [Observe(s, 0, null), Observe(s, 1, null)]);
        action.Value.Should().Be(new Wait(WaitReason.DuplicateClaimName, SingletonReconciler.RequeueBlocked));

        var status = Compute(s, new NoPod(), [Observe(s, 0, null), Observe(s, 1, null)], action, Now);
        status.Phase.Should().Be(Phases.Failed);
        status.Conditions.Single(c => c.Type == Conditions.Ready).Reason.Should().Be("DuplicateClaimName");
    }

    [Fact]
    public void Distinct_claim_names_are_not_duplicates()
    {
        var s = TwoVolumes();
        s.Spec.VolumeClaims![1].ClaimName = "data-kuma-0";

        SingletonReconciler.HasDuplicateClaimNames(s).Should().BeFalse();
    }

    [Fact]
    public void Retain_releases_owned_claims_no_volume_claim_refers_to()
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, VolumeClaim("old", "1Gi"));
        SetRetain(s, retain: true);
        IReadOnlyList<ObservedClaim> claims = [ObservePvc(s, Claim(s))];
        claims[0].State.Value.Should().BeOfType<PvcBound>();

        SingletonReconciler.Decide(s, new PodRunning(OwnedPod(s)), claims, [stale], new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Should().Match<SetPvcOwnership>(o => o.Claim.Metadata.Name == "kuma-old" && !o.Owned);
    }

    [Fact]
    public void Delete_leaves_unreferenced_claims_alone()
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, VolumeClaim("old", "1Gi"));
        var released = PvcBuilder.Build(s, VolumeClaim("older", "1Gi"));
        released.Metadata.OwnerReferences = null;

        SingletonReconciler.Decide(s, new NoPod(), [ObservePvc(s, Claim(s))], [stale, released], new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now).Value
            .Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void Releasing_unreferenced_claims_never_holds_up_the_pod()
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, VolumeClaim("old", "1Gi"));
        SetRetain(s, retain: true);

        SingletonReconciler.Decide(s, new NoPod(), [ObservePvc(s, Claim(s))], [stale], new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now).Value
            .Should().BeOfType<CreatePod>();
    }

    [Theory]
    [InlineData("terminating pod")]
    [InlineData("foreign claim")]
    [InlineData("back-off")]
    [InlineData("claim in use")]
    public void Retain_releases_unreferenced_claims_whatever_the_pod_is_waiting_for(string waitingFor)
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, VolumeClaim("old", "1Gi"));
        SetRetain(s, retain: true);
        var claim = Claim(s);
        PodState pod = new NoPod();
        IReadOnlyList<V1Pod> pods = [];
        switch (waitingFor)
        {
            case "terminating pod":
                pod = new PodTerminating(Terminating(OwnedPod(s)));
                break;
            case "foreign claim":
                claim.Metadata.Labels.Clear();
                break;
            case "back-off":
                s.Status = new V1SingletonStatus { PodName = Name, BackoffUntil = Now.AddMinutes(1), ConsecutiveFailures = 3 };
                break;
            case "claim in use":
                var user = OwnedPod(s);
                user.Metadata.Name = "other";
                pods = [user];
                break;
        }

        SingletonReconciler.Decide(s, pod, [ObservePvc(s, claim)], [stale], pods, new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Should().Match<SetPvcOwnership>(o => o.Claim.Metadata.Name == "kuma-old" && !o.Owned);
    }

    [Fact]
    public void Retain_releases_unreferenced_claims_while_a_lost_node_is_waited_on()
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, VolumeClaim("old", "1Gi"));
        SetRetain(s, retain: true);

        SingletonReconciler.Decide(s, new PodRunning(OwnedPod(s, ready: false)), [ObservePvc(s, Claim(s))], [stale], new NodeLost("node-a", Now.AddHours(-1)), NodeLossRecoveryPolicy.Default, Now).Value
            .Should().BeOfType<SetPvcOwnership>();
    }

    [Fact]
    public void Terminating_unreferenced_claims_are_skipped()
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, VolumeClaim("old", "1Gi"));
        stale.Metadata.DeletionTimestamp = Now;
        SetRetain(s, retain: true);

        SingletonReconciler.Decide(s, new PodRunning(OwnedPod(s)), [ObservePvc(s, Claim(s))], [stale], new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now).Value
            .Should().NotBeOfType<SetPvcOwnership>();
    }

    [Fact]
    public void A_claim_handed_over_from_another_singleton_loses_that_owner_reference()
    {
        var s = WithStorage(retain: true);
        var claim = Claim(s);
        claim.Metadata.OwnerReferences = [new V1OwnerReference { ApiVersion = ApiVersion, Kind = Kind, Name = "previous", Uid = "other-uid" }];

        Decide(s, new PodRunning(OwnedPod(s)), ObservePvc(s, claim)).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Owned.Should().BeFalse();
    }

    private static V1Singleton Legacy(bool? retainData = null, bool? retainCache = null) => Singleton(s =>
    {
        s.Spec.Template.Spec.InitContainers = [new() { Name = "init", Image = "busybox" }];
        s.Spec.LegacyStorage =
        [
            new V1SingletonLegacyVolume { Name = "data", Size = "2Gi", MountPath = "/app/data", StorageClassName = "fast", RetainOnDelete = retainData },
            new V1SingletonLegacyVolume { Name = "cache", Size = "1Gi", MountPath = "/cache", RetainOnDelete = retainCache },
        ];
    });

    [Fact]
    public void Removed_storage_field_is_translated_into_the_same_claims_and_mounts()
    {
        var legacy = Legacy();
        var effective = LegacyStorage.Effective(legacy);

        PodBuilder.Volumes(effective).Select(v => PvcBuilder.ClaimName(Name, v)).Should().Equal("kuma-data", "kuma-cache");
        PvcBuilder.Build(effective, PodBuilder.Volumes(effective)[0]).Spec.StorageClassName.Should().Be("fast");
        var pod = PodBuilder.Build(effective);
        foreach (var c in pod.Spec.Containers.Concat(pod.Spec.InitContainers))
        {
            c.VolumeMounts.Select(m => (m.Name, m.MountPath)).Should().Equal(("data", "/app/data"), ("cache", "/cache"));
        }

        legacy.Spec.VolumeClaims.Should().BeNull("the stored object is not changed");
        LegacyStorage.Effective(effective).Should().BeEquivalentTo(effective, "translating twice changes nothing");
    }

    [Fact]
    public void A_legacy_singleton_without_a_pod_gets_one_with_its_volumes()
    {
        var effective = LegacyStorage.Effective(Legacy());
        IReadOnlyList<ObservedClaim> claims = [.. PodBuilder.Volumes(effective).Select(v =>
        {
            var c = PvcBuilder.Build(effective, v);
            c.Status = new() { Phase = "Bound" };
            return SingletonReconciler.ObservePvc(effective, v, c);
        })];

        Decide(effective, new NoPod(), claims).Value.Should().BeOfType<CreatePod>()
            .Which.Pod.Spec.Volumes.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void Legacy_retention_is_delete_only_when_every_entry_asked_for_it(bool? data, bool? cache, bool retained)
    {
        PvcBuilder.RetainOnDelete(LegacyStorage.Effective(Legacy(data, cache))).Should().Be(retained);
    }

    [Fact]
    public void Without_the_removed_field_the_singleton_is_used_as_is()
    {
        var s = WithStorage();
        LegacyStorage.Effective(s).Should().BeSameAs(s);
    }

    [Fact]
    public void Duplicate_claim_names_are_reported_on_storage_bound_too()
    {
        var s = TwoVolumes();
        s.Spec.VolumeClaims![1].ClaimName = "kuma-data";
        var action = Decide(s, new NoPod(), [Observe(s, 0, null), Observe(s, 1, null)]);

        Compute(s, new NoPod(), [Observe(s, 0, null), Observe(s, 1, null)], action, Now)
            .Conditions.Single(c => c.Type == Conditions.StorageBound).Reason.Should().Be("DuplicateClaimName");
    }
}
