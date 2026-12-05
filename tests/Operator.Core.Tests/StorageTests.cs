using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class StorageTests
{
    [Fact]
    public void Missing_claim_is_created_before_the_pod()
    {
        var s = WithStorage();

        var action = Decide(s, new NoPod(), ObservePvc(s, null));

        var claim = action.Value.Should().BeOfType<CreatePvc>().Subject.Claim;
        claim.Metadata.Name.Should().Be("kuma-data");
        claim.Metadata.NamespaceProperty.Should().Be(Ns);
        claim.Metadata.Labels.Should().Contain(SingletonConstants.SingletonLabel, Name);
        claim.Spec.Resources.Requests["storage"].ToString().Should().Be("2Gi");
        claim.Spec.AccessModes.Should().Equal("ReadWriteOnce");
    }

    [Fact]
    public void Custom_volume_name_and_class_are_used()
    {
        var s = WithStorage();
        s.Spec.VolumeClaimTemplates![0].Metadata.Name = "state";
        s.Spec.VolumeClaimTemplates[0].Spec.StorageClassName = "fast";

        var claim = PvcBuilder.Build(s, s.Spec.VolumeClaimTemplates[0]);

        claim.Metadata.Name.Should().Be("kuma-state");
        claim.Spec.StorageClassName.Should().Be("fast");
    }

    [Fact]
    public void Claim_takes_labels_annotations_access_modes_and_volume_mode_from_the_template()
    {
        var volume = Vct("data", "2Gi");
        volume.Metadata.Labels = new Dictionary<string, string> { ["tier"] = "gold", [SingletonConstants.SingletonLabel] = "spoofed" };
        volume.Metadata.Annotations = new Dictionary<string, string> { ["backup"] = "daily" };
        volume.Spec.AccessModes = ["ReadWriteOncePod"];
        volume.Spec.VolumeMode = "Block";
        var s = Singleton(x => AddVolume(x, volume, "/app/data"));

        var claim = PvcBuilder.Build(s, volume);

        claim.Metadata.Labels.Should().Contain("tier", "gold").And.Contain(SingletonConstants.SingletonLabel, Name);
        claim.Metadata.Annotations.Should().Equal(new Dictionary<string, string> { ["backup"] = "daily" });
        claim.Spec.AccessModes.Should().Equal("ReadWriteOncePod");
        claim.Spec.VolumeMode.Should().Be("Block");
        claim.Spec.Resources.Requests["storage"].ToString().Should().Be("2Gi");
    }

    [Fact]
    public void Claim_defaults_to_read_write_once()
    {
        var s = WithStorage();

        PvcBuilder.Build(s, FirstVolume(s)).Spec.AccessModes.Should().Equal("ReadWriteOnce");
    }

    [Fact]
    public void Claim_name_override_names_the_claim()
    {
        var s = Singleton(x => AddVolume(x, Vct("data", "2Gi", claimName: "data-web-0"), "/app/data"));

        PvcBuilder.Build(s, FirstVolume(s)).Metadata.Name.Should().Be("data-web-0");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Retain", true)]
    [InlineData("Delete", false)]
    public void Retention_defaults_to_retain(string? whenDeleted, bool retained)
    {
        var s = WithStorage();
        s.Spec.PersistentVolumeClaimRetentionPolicy = whenDeleted is null ? null : new() { WhenDeleted = whenDeleted, WhenScaled = "Delete" };

        PvcBuilder.RetainOnDelete(s).Should().Be(retained);
    }

    [Fact]
    public void Foreign_claim_condition_says_how_to_take_it_over()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.Labels.Clear();

        var ready = Compute(s, new NoPod(), ObservePvc(s, claim), new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == SingletonConstants.Conditions.Ready);

        ready.Reason.Should().Be("ClaimNameConflict");
        ready.Message.Should().Contain($"labelling it {SingletonConstants.SingletonLabel}={Name}");
    }

    [Fact]
    public void Claim_of_another_singleton_is_never_offered_for_takeover()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.Labels[SingletonConstants.SingletonLabel] = "other";

        var ready = Compute(s, new NoPod(), ObservePvc(s, claim), new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == SingletonConstants.Conditions.Ready);

        ready.Reason.Should().Be("ClaimNameConflict");
        ready.Message.Should().Contain("belongs to Singleton other").And.NotContain("labelling");
    }

    [Theory]
    [InlineData("Block", null, "volumeMode")]
    [InlineData(null, "ReadWriteMany", "accessModes")]
    public void Volume_and_access_mode_differences_are_reported(string? templateMode, string? templateAccess, string expected)
    {
        var volume = Vct("data", "2Gi");
        volume.Spec.VolumeMode = templateMode;
        volume.Spec.AccessModes = templateAccess is null ? null : [templateAccess];
        var s = Singleton(x => AddVolume(x, volume, "/app/data"));
        var claim = Claim(WithStorage());

        var bound = Compute(s, new NoPod(), ObservePvc(s, claim), new UpdateStatus(), Now)
            .Conditions.Single(c => c.Type == SingletonConstants.Conditions.StorageBound);

        bound.Reason.Should().Be("ClaimSpecDiffers");
        bound.Message.Should().Contain(expected);
    }

    [Fact]
    public void Retained_claim_has_no_owner_reference()
    {
        var s = WithStorage(retain: true);
        PvcBuilder.Build(s, s.Spec.VolumeClaimTemplates![0]).Metadata.OwnerReferences.Should().BeNull();
    }

    [Fact]
    public void Non_retained_claim_is_owned_by_the_singleton()
    {
        var s = WithStorage(retain: false);
        var owner = PvcBuilder.Build(s, s.Spec.VolumeClaimTemplates![0]).Metadata.OwnerReferences.Should().ContainSingle().Subject;

        owner.Uid.Should().Be(Uid);
        owner.Kind.Should().Be("Singleton");
        owner.ApiVersion.Should().Be("odickins.github.io/v1");
    }

    [Fact]
    public void Pending_claim_does_not_block_pod_creation()
    {
        // WaitForFirstConsumer classes bind only once a pod uses the claim.
        var s = WithStorage();

        var action = Decide(s, new NoPod(), ObservePvc(s, Claim(s, "Pending")));

        action.Value.Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void Terminating_claim_blocks_new_pod()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.DeletionTimestamp = DateTime.UtcNow;

        Decide(s, new NoPod(), ObservePvc(s, claim)).Value
            .Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.PvcTerminating);
    }

    [Fact]
    public void Terminating_claim_does_not_disturb_a_running_pod()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.DeletionTimestamp = DateTime.UtcNow;

        Decide(s, new PodRunning(OwnedPod(s)), ObservePvc(s, claim)).Value
            .Should().BeOfType<UpdateStatus>();
    }

    [Fact]
    public void Unlabelled_claim_with_the_same_name_is_foreign_and_blocks()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.Labels = null;

        var observed = ObservePvc(s, claim);

        observed.State.Value.Should().BeOfType<PvcForeign>();
        Decide(s, new NoPod(), observed).Value
            .Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NameConflict);
    }

    [Fact]
    public void Flipping_retainOnDelete_to_false_adopts_the_claim()
    {
        var s = WithStorage(retain: true);
        var claim = Claim(s);
        SetRetain(s, retain: false);

        Decide(s, new NoPod(), ObservePvc(s, claim)).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Owned.Should().BeTrue();
    }

    [Fact]
    public void Flipping_retainOnDelete_to_true_releases_the_claim()
    {
        var s = WithStorage(retain: false);
        var claim = Claim(s);
        SetRetain(s, retain: true);

        Decide(s, new PodRunning(OwnedPod(s)), ObservePvc(s, claim)).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Owned.Should().BeFalse();
    }

    [Fact]
    public void Bound_claim_with_correct_ownership_proceeds_to_pod()
    {
        var s = WithStorage();

        Decide(s, new NoPod(), ObservePvc(s, Claim(s))).Value
            .Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void No_storage_means_no_claims_and_no_storage_step()
    {
        PodBuilder.Volumes(Singleton()).Should().BeEmpty();
        PodBuilder.Volumes(Singleton(x => x.Spec.VolumeClaimTemplates = [])).Should().BeEmpty();
        Decide(Singleton(), new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>();
    }

    [Theory]
    [InlineData("Bound", typeof(PvcBound))]
    [InlineData("Pending", typeof(PvcPending))]
    [InlineData("Lost", typeof(PvcPending))]
    public void Claim_phase_maps_to_state(string phase, Type expected)
    {
        var s = WithStorage();

        ObservePvc(s, Claim(s, phase)).State.Value.Should().BeOfType(expected);
    }

    [Fact]
    public void Claim_status_without_phase_is_pending()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Status = new V1PersistentVolumeClaimStatus();

        ObservePvc(s, claim).State.Value.Should().BeOfType<PvcPending>();
    }

    [Fact]
    public void Foreign_claim_does_not_stop_a_failed_pod_from_being_cleaned_up()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.Labels.Clear();

        Decide(s, new PodFailed(OwnedPod(s, "Failed")), ObservePvc(s, claim)).Value
            .Should().BeOfType<DeletePod>();
    }

    [Fact]
    public void Size_or_class_differing_from_the_claim_is_reported_not_acted_on()
    {
        var s = Singleton(x => AddVolume(x, Vct("data", "5Gi", storageClassName: "fast"), "/app/data"));
        var claim = Claim(WithStorage());
        claim.Spec.StorageClassName = "standard";
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s));
        var pvc = ObservePvc(s, claim);

        pod.Value.Should().BeOfType<PodRunning>();
        var status = Compute(s, pod, pvc, new UpdateStatus(), Now);

        var bound = status.Conditions.Single(c => c.Type == SingletonConstants.Conditions.StorageBound);
        bound.Status.Should().Be("True");
        bound.Reason.Should().Be("ClaimSpecDiffers");
        bound.Message.Should().Contain("5Gi").And.Contain("2Gi").And.Contain("standard");
    }

    [Fact]
    public void Equal_quantities_in_different_units_are_not_drift()
    {
        var s = Singleton(x => AddVolume(x, Vct("data", "2048Mi"), "/app/data"));
        var status = Compute(s, new NoPod(), ObservePvc(s, Claim(WithStorage())), new UpdateStatus(), Now);

        status.Conditions.Single(c => c.Type == SingletonConstants.Conditions.StorageBound).Reason.Should().Be("ClaimBound");
    }

    [Fact]
    public void Foreign_claim_keeps_a_drifted_pod_running()
    {
        // Recreate would delete the working pod although no replacement could mount the claim.
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.Labels.Clear();

        Decide(s, new PodDrifted(OwnedPod(s), "old", "new"), ObservePvc(s, claim)).Value
            .Should().Be(new Wait(WaitReason.NameConflict, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Terminating_claim_does_not_hold_up_recreate()
    {
        // The claim-protection finalizer keeps the claim until the pod using it is gone; holding the
        // pod would deadlock. The replacement still waits for the claim (Terminating_claim_blocks_new_pod).
        var s = WithStorage();
        var claim = Claim(s);
        claim.Metadata.DeletionTimestamp = Now;

        Decide(s, new PodDrifted(OwnedPod(s), "old", "new"), ObservePvc(s, claim)).Value
            .Should().BeOfType<DeletePod>().Which.Reason.Should().Be(DeleteReason.SpecChanged);
    }

    [Fact]
    public void A_claim_grown_by_hand_beyond_the_spec_is_not_drift()
    {
        var s = WithStorage();
        var claim = Claim(s);
        claim.Spec.Resources.Requests["storage"] = new ResourceQuantity("10Gi");

        var status = Compute(s, new NoPod(), ObservePvc(s, claim), new UpdateStatus(), Now);

        status.Conditions.Single(c => c.Type == SingletonConstants.Conditions.StorageBound).Reason.Should().Be("ClaimBound");
    }
}
