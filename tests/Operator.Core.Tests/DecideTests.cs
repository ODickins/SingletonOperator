using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class DecideTests
{
    // ---- Rule 3: a terminating pod is never replaced ------------------------------------------

    [Fact]
    public void Terminating_pod_waits_and_never_creates()
    {
        var s = Singleton();
        var pod = Terminating(OwnedPod(s));

        var action = Decide(s, SingletonReconciler.ObservePod(s, pod), NoStorage);

        action.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.PodTerminating);
    }

    [Fact]
    public void Terminating_pod_on_a_lost_node_still_waits()
    {
        // Node NotReady: the kubelet never confirms deletion, the pod stays Terminating with
        // phase Running forever. The operator must not create a second pod or force-delete.
        var s = Singleton();
        var pod = Terminating(OwnedPod(s));
        pod.Status.Reason = "NodeLost";
        pod.Status.Conditions = [new V1PodCondition { Type = "Ready", Status = "Unknown", Reason = "NodeStatusUnknown" }];

        var action = Decide(s, SingletonReconciler.ObservePod(s, pod), NoStorage);

        action.Value.Should().BeOfType<Wait>();
    }

    [Fact]
    public void Terminating_wins_over_failed_phase_and_drift()
    {
        var s = Singleton();
        var pod = Terminating(OwnedPod(s, "Failed"));
        pod.Metadata.Annotations[SingletonConstants.TemplateHashAnnotation] = "stale";

        SingletonReconciler.ObservePod(s, pod).Value.Should().BeOfType<PodTerminating>();
    }

    public static TheoryData<int> PvcStateIndexes() => [.. Enumerable.Range(0, AllPvcStates().Count())];

    [Theory]
    [MemberData(nameof(PvcStateIndexes))]
    public void Terminating_pod_never_creates_for_any_storage_state(int pvcIndex)
    {
        var s = WithStorage();
        var pvc = AllPvcStates().ElementAt(pvcIndex);

        var action = Decide(s, new PodTerminating(Terminating(OwnedPod(s))), pvc);

        action.Value.Should().NotBeOfType<CreatePod>();
        action.Value.Should().NotBeOfType<DeletePod>("deletion is already in progress; never force");
    }

    [Fact]
    public void Exhaustive_no_create_while_any_pod_object_exists()
    {
        // The at-most-one invariant, checked over every pod x storage combination.
        foreach (var singleton in new[] { Singleton(), WithStorage(), WithStorage(retain: false) })
        {
            foreach (var pod in AllPodStates().Where(p => p.Value is not NoPod))
            {
                foreach (var pvc in AllPvcStates())
                {
                    foreach (var node in AllNodeStates())
                    {
                        foreach (var recovery in new[] { NodeLossRecoveryPolicy.Default, new NodeLossRecoveryPolicy(true, TimeSpan.Zero) })
                        {
                            SingletonReconciler.Decide(singleton, pod, One(singleton, pvc), node, recovery, Now).Value
                                .Should().NotBeOfType<CreatePod>(
                                    $"pod {pod.Value!.GetType().Name}, pvc {pvc.Value!.GetType().Name}, node {node.Value!.GetType().Name}, recovery {recovery.Enabled}");
                        }
                    }
                }
            }
        }
    }

    // ---- Rule 4: terminal pods are deleted, recreated later --------------------------------------

    [Theory]
    [InlineData("Failed")]
    [InlineData("Succeeded")]
    public void Terminal_pod_is_deleted_not_replaced_in_the_same_step(string phase)
    {
        var s = Singleton();
        var pod = OwnedPod(s, phase);

        var action = Decide(s, SingletonReconciler.ObservePod(s, pod), NoStorage);

        var delete = action.Value.Should().BeOfType<DeletePod>().Subject;
        delete.Reason.Should().Be(DeleteReason.Terminated);
        delete.Pod.Should().BeSameAs(pod);
    }

    [Fact]
    public void After_terminal_pod_is_gone_it_is_recreated_as_a_restart()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, RestartCount = 2 });

        var action = Decide(s, new NoPod(), NoStorage);

        action.Value.Should().BeOfType<CreatePod>().Which.IsRestart.Should().BeTrue();
    }

    // ---- Rule 5: Recreate on spec change ---------------------------------------------------------

    [Fact]
    public void Template_change_deletes_old_pod_first()
    {
        var s = Singleton();
        var pod = OwnedPod(s);
        s.Spec.Template.Spec.Containers[0].Image = "louislam/uptime-kuma:2";

        var observed = SingletonReconciler.ObservePod(s, pod);
        var action = Decide(s, observed, NoStorage);

        observed.Value.Should().BeOfType<PodDrifted>();
        action.Value.Should().BeOfType<DeletePod>().Which.Reason.Should().Be(DeleteReason.SpecChanged);
    }

    [Fact]
    public void Template_change_while_old_pod_terminates_waits()
    {
        var s = Singleton();
        var pod = Terminating(OwnedPod(s));
        s.Spec.Template.Spec.Containers[0].Image = "louislam/uptime-kuma:2";

        Decide(s, SingletonReconciler.ObservePod(s, pod), NoStorage)
            .Value.Should().BeOfType<Wait>();
    }

    [Fact]
    public void Pod_without_hash_annotation_is_drifted()
    {
        var s = Singleton();
        var pod = OwnedPod(s);
        pod.Metadata.Annotations.Remove(SingletonConstants.TemplateHashAnnotation);

        SingletonReconciler.ObservePod(s, pod).Value.Should().BeOfType<PodDrifted>().Which.ActualHash.Should().BeNull();
    }

    [Fact]
    public void Storage_change_is_drift()
    {
        var s = WithStorage();
        var pod = OwnedPod(s);
        s.Spec.Template.Spec.Containers[0].VolumeMounts[0].MountPath = "/elsewhere";

        SingletonReconciler.ObservePod(s, pod).Value.Should().BeOfType<PodDrifted>();
    }

    // ---- Rule 6: creation -------------------------------------------------------------------------

    [Fact]
    public void No_pod_creates_first_pod_not_marked_restart()
    {
        var s = Singleton();

        var create = Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>().Subject;

        create.IsRestart.Should().BeFalse();
        create.Pod.Metadata.Name.Should().Be(Name);
        create.Pod.Metadata.GenerateName.Should().BeNull();
    }

    [Fact]
    public void Steady_running_pod_with_current_status_waits()
    {
        var s = Singleton();
        var pod = OwnedPod(s);
        var observed = SingletonReconciler.ObservePod(s, pod);
        s.Status = Compute(s, observed, NoStorage, new UpdateStatus(), DateTime.UtcNow);

        Decide(s, observed, NoStorage).Value
            .Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.Steady);
    }

    [Fact]
    public void Running_pod_with_stale_status_updates_status()
    {
        var s = Singleton();
        var observed = SingletonReconciler.ObservePod(s, OwnedPod(s));

        Decide(s, observed, NoStorage).Value.Should().BeOfType<UpdateStatus>();
    }

    [Fact]
    public void Generation_change_without_spec_effect_updates_status()
    {
        var s = Singleton();
        var observed = SingletonReconciler.ObservePod(s, OwnedPod(s));
        s.Status = Compute(s, observed, NoStorage, new UpdateStatus(), DateTime.UtcNow);
        s.Metadata.Generation++;

        Decide(s, observed, NoStorage).Value.Should().BeOfType<UpdateStatus>();
    }

    // ---- Name clashes -----------------------------------------------------------------------------

    [Fact]
    public void Pod_not_controlled_by_this_singleton_is_left_alone()
    {
        var s = Singleton();
        var pod = OwnedPod(s, "Failed");
        pod.Metadata.OwnerReferences = null;

        var observed = SingletonReconciler.ObservePod(s, pod);

        observed.Value.Should().BeOfType<PodForeign>();
        Decide(s, observed, NoStorage).Value
            .Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NameConflict);
    }

    [Fact]
    public void Pod_owned_by_a_previous_singleton_with_the_same_name_is_foreign()
    {
        var s = Singleton();
        var pod = OwnedPod(s);
        pod.Metadata.OwnerReferences[0].Uid = "old-singleton-uid";

        SingletonReconciler.ObservePod(s, pod).Value.Should().BeOfType<PodForeign>();
    }

    [Fact]
    public void Pod_with_forged_owner_reference_but_no_label_is_foreign()
    {
        var s = Singleton();
        var pod = OwnedPod(s);
        pod.Metadata.Labels.Remove(SingletonConstants.SingletonLabel);

        SingletonReconciler.ObservePod(s, pod).Value.Should().BeOfType<PodForeign>();
    }

    // ---- Singleton deletion -----------------------------------------------------------------------

    [Fact]
    public void Deleting_singleton_never_creates_anything()
    {
        var s = WithStorage(retain: false);
        s.Metadata.DeletionTimestamp = DateTime.UtcNow;

        foreach (var pod in AllPodStates())
        {
            foreach (var pvc in AllPvcStates())
            {
                Decide(s, pod, pvc).Value.Should().BeOfType<Wait>()
                    .Which.Reason.Should().Be(WaitReason.SingletonDeleting);
            }
        }
    }
}
