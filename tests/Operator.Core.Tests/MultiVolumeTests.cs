using FluentAssertions;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class MultiVolumeTests
{
    private static V1Singleton TwoVolumes() => Singleton(s => s.Spec.Storage =
    [
        new V1SingletonVolume { Name = "data", Size = "2Gi", MountPath = "/data" },
        new V1SingletonVolume { Name = "cache", Size = "1Gi", StorageClassName = "fast", MountPath = "/cache", RetainOnDelete = false },
    ]);

    private static ObservedClaim Observe(V1Singleton s, int index, string? phase)
    {
        var volume = s.Spec.Storage![index];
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
        var s = TwoVolumes();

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
    public void The_pod_mounts_every_volume_in_every_container()
    {
        var s = TwoVolumes();
        s.Spec.Template.Spec.InitContainers = [new() { Name = "init", Image = "busybox" }];

        var pod = PodBuilder.Build(s);

        pod.Spec.Volumes.Should().Contain(v => v.Name == "data" && v.PersistentVolumeClaim.ClaimName == "kuma-data")
            .And.Contain(v => v.Name == "cache" && v.PersistentVolumeClaim.ClaimName == "kuma-cache");
        foreach (var c in pod.Spec.Containers.Concat(pod.Spec.InitContainers))
        {
            c.VolumeMounts.Select(m => (m.Name, m.MountPath)).Should().Contain([("data", "/data"), ("cache", "/cache")]);
        }
    }

    [Fact]
    public void Reordering_the_list_does_not_restart_the_pod()
    {
        var s = TwoVolumes();
        var reordered = TwoVolumes();
        reordered.Spec.Storage = [.. reordered.Spec.Storage!.Reverse()];

        PodBuilder.TemplateHash(reordered).Should().Be(PodBuilder.TemplateHash(s));
    }

    [Fact]
    public void Adding_or_removing_a_volume_recreates_the_pod()
    {
        var one = WithStorage();
        var two = WithStorage();
        two.Spec.Storage!.Add(new V1SingletonVolume { Name = "cache", Size = "1Gi", MountPath = "/cache" });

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
        var observed = SingletonReconciler.ObservePvc(s, s.Spec.Storage![1], claim);

        Decide(s, new NoPod(), [Observe(s, 0, "Bound"), observed]).Value
            .Should().Be(new Wait(WaitReason.NameConflict, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Ownership_follows_each_entry_separately()
    {
        var s = TwoVolumes();
        IReadOnlyList<ObservedClaim> claims = [Observe(s, 0, "Bound"), Observe(s, 1, "Bound")];
        s.Spec.Storage![1].RetainOnDelete = true;

        var action = Decide(s, new PodRunning(OwnedPod(s)), claims);

        action.Value.Should().BeOfType<SetPvcOwnership>().Which.Should().Match<SetPvcOwnership>(o => o.Claim.Metadata.Name == "kuma-cache" && !o.Owned);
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
        PodBuilder.TemplateHash(TwoVolumes()).Should().Be("a3184ef31431699f999d");
    }

    [Fact]
    public void A_foreign_first_claim_does_not_stop_the_second_from_being_created_while_the_pod_runs()
    {
        var s = TwoVolumes();
        var first = Observe(s, 0, "Bound");
        var claim = ((PvcBound)first.State.Value!).Claim;
        claim.Metadata.Labels.Clear();
        var foreign = SingletonReconciler.ObservePvc(s, s.Spec.Storage![0], claim);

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
        var terminating = SingletonReconciler.ObservePvc(s, s.Spec.Storage![1], claim);

        Decide(s, new NoPod(), [Observe(s, 0, "Bound"), terminating]).Value
            .Should().Be(new Wait(WaitReason.PvcTerminating, SingletonReconciler.RequeueTerminating));
    }

    [Fact]
    public void Drift_on_several_claims_is_reported_together()
    {
        var s = TwoVolumes();
        IReadOnlyList<ObservedClaim> claims = [Observe(s, 0, "Bound"), Observe(s, 1, "Bound")];
        s.Spec.Storage![0].Size = "20Gi";
        s.Spec.Storage[1].Size = "10Gi";

        var bound = Compute(s, SingletonReconciler.ObservePod(s, OwnedPod(s)), claims, new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == Conditions.StorageBound);

        bound.Reason.Should().Be("ClaimSpecDiffers");
        bound.Message.Should().Contain("data:").And.Contain("20Gi").And.Contain("cache:").And.Contain("10Gi");
    }
}
