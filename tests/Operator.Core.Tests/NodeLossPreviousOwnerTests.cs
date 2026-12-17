using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

/// <summary>
/// Node-loss handling for a pod the Singleton does not own: one left behind by an earlier Singleton
/// of the same name (deleted while its node was lost, then recreated), any other pod holding the
/// name, and the Singleton's own pod while the Singleton is being deleted with foreground propagation.
/// </summary>
public sealed class NodeLossPreviousOwnerTests
{
    private const string NodeName = "worker-1";
    private const string OldUid = "00000000-old0-0000-0000-000000000000";
    private static readonly NodeLossRecoveryPolicy Off = NodeLossRecoveryPolicy.Default;
    private static readonly NodeLossRecoveryPolicy On = new(true, TimeSpan.FromSeconds(60));

    /// <summary>Lost for a day, and tainted for eviction from the moment of the loss.</summary>
    private static readonly NodeLost LostLongAgo = new(NodeName, Now.AddDays(-1), Now.AddDays(-1));

    /// <summary>
    /// The pod an earlier Singleton of the same name created, deleted by the garbage collector an
    /// hour ago when that Singleton was deleted, stuck on the lost node.
    /// </summary>
    private static V1Pod LeftBehind(Action<V1Pod>? configure = null)
    {
        var old = Singleton(x => x.Metadata.Uid = OldUid);
        var pod = OwnedPod(old, ready: false);
        pod.Metadata.Uid = "old-pod-uid";
        pod.Spec.NodeName = NodeName;
        pod.Metadata.CreationTimestamp = Now.AddDays(-3);
        pod.Metadata.DeletionTimestamp = Now.AddHours(-1);
        pod.Metadata.DeletionGracePeriodSeconds = 30;
        configure?.Invoke(pod);
        return pod;
    }

    private static ReconcileAction Decide(V1Singleton s, PodState pod, NodeState node, NodeLossRecoveryPolicy policy) =>
        SingletonReconciler.Decide(s, pod, NoStorage, node, policy, Now);

    private static V1Condition Ready(V1SingletonStatus status) => status.Conditions.Single(c => c.Type == Conditions.Ready);

    private static V1Singleton ForegroundDeleting(params string[] finalizers) => Singleton(x =>
    {
        x.Metadata.DeletionTimestamp = Now.AddMinutes(-10);
        x.Metadata.Finalizers = finalizers.Length == 0 ? ["foregroundDeletion"] : finalizers;
    });

    // ---- A pod an earlier Singleton of the same name left behind ---------------------------------

    [Fact]
    public void The_left_behind_pod_is_recognised_and_classified_as_terminating()
    {
        var s = Singleton();
        var pod = LeftBehind();

        SingletonReconciler.IsPreviousIncarnation(pod.Metadata, s).Should().BeTrue();
        SingletonReconciler.PreviousOwnerUid(pod.Metadata, s).Should().Be(OldUid);
        SingletonReconciler.ObservePod(s, pod).Value.Should().BeOfType<PodTerminating>();
        SingletonReconciler.IsPreviousIncarnation(OwnedPod(s).Metadata, s).Should().BeFalse("our own pod is not an earlier Singleton's");
    }

    [Fact]
    public void With_recovery_on_the_left_behind_pod_is_force_deleted_once_the_gates_pass()
    {
        var s = Singleton();
        var pod = LeftBehind();

        Decide(s, new PodTerminating(pod), LostLongAgo, On).Value
            .Should().BeOfType<ForceDeletePod>().Which.Pod.Should().BeSameAs(pod);
    }

    [Fact]
    public void Recovery_follows_this_Singletons_opt_in()
    {
        var pod = LeftBehind();

        Decide(Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = true }), new PodTerminating(pod), LostLongAgo, Off).Value
            .Should().BeOfType<ForceDeletePod>();
        Decide(Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false }), new PodTerminating(pod), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void With_recovery_off_the_status_says_NodeLost_and_names_the_earlier_Singleton_not_PodTerminating()
    {
        var s = Singleton();
        var pod = new PodTerminating(LeftBehind());

        var action = Decide(s, pod, LostLongAgo, Off);

        action.Value.Should().Be(new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));
        var ready = Ready(Compute(s, pod, NoStorage, action, Now));
        ready.Reason.Should().Be("NodeLost");
        ready.Message.Should().Contain($"Node {NodeName} is not responding").And.Contain("earlier, deleted Singleton").And.Contain(OldUid);
    }

    [Fact]
    public void The_left_behind_pod_gets_exactly_the_gates_of_an_own_pod()
    {
        var s = Singleton();

        // Evictions paused: the node has no unreachable NoExecute taint.
        Decide(s, new PodTerminating(LeftBehind()), new NodeLost(NodeName, Now.AddDays(-1), null), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostNotEvicting, SingletonReconciler.RequeueBlocked));

        // Deleted (by the garbage collector) just now, while the node was already lost: it waits as
        // long after its deletion as an evicted pod would.
        Decide(s, new PodTerminating(LeftBehind(p => p.Metadata.DeletionTimestamp = Now.AddSeconds(-10))), LostLongAgo, On).Value
            .Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NodeLostRecoveryPending);

        // Deleted before the node was lost: also waits for its toleration after the loss.
        var justLost = new NodeLost(NodeName, Now.AddSeconds(-30), Now.AddSeconds(-30));
        Decide(s, new PodTerminating(LeftBehind()), justLost, On).Value
            .Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NodeLostRecoveryPending);

        // Tolerates the unreachable taint forever: Kubernetes would never evict it.
        Decide(s, new PodTerminating(LeftBehind(p => p.Spec.Tolerations = [new V1Toleration { Key = "node.kubernetes.io/unreachable", OperatorProperty = "Exists", Effect = "NoExecute" }])), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.NodeLostNeverEvicted, SingletonReconciler.RequeueBlocked));

        // Already force-deleted: waits for its finalizers.
        Decide(s, new PodTerminating(LeftBehind(p => p.Metadata.DeletionGracePeriodSeconds = 0)), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));

        // Node object deleted: the pod garbage collector removes the pod.
        Decide(s, new PodTerminating(LeftBehind()), new NodeLost(NodeName, null, null), On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));

        // On another node than the lost one: nothing to do about it here.
        Decide(s, new PodTerminating(LeftBehind(p => p.Spec.NodeName = "worker-2")), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));
    }

    [Fact]
    public void A_left_behind_pod_that_is_not_terminating_yet_is_still_a_name_conflict()
    {
        var s = Singleton();
        var pod = LeftBehind(p => p.Metadata.DeletionTimestamp = null);

        SingletonReconciler.ObservePod(s, pod).Value.Should().BeOfType<PodForeign>();
        Decide(s, new PodForeign(pod), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.NameConflict, SingletonReconciler.RequeueBlocked));
    }

    public static readonly TheoryData<string> Impostors =
    [
        "no label",
        "label for another Singleton",
        "owner named differently",
        "owner not the controller",
        "two Singleton owners",
        "owner of another kind",
        "owner in another API group",
        "owner without UID",
        "no owner (orphaned)",
        "another namespace",
        "another name",
    ];

    private static V1Pod Impostor(string variant) => LeftBehind(p =>
    {
        var owner = p.Metadata.OwnerReferences[0];
        switch (variant)
        {
            case "no label":
                p.Metadata.Labels.Remove(SingletonLabel);
                break;
            case "label for another Singleton":
                p.Metadata.Labels[SingletonLabel] = "other";
                break;
            case "owner named differently":
                owner.Name = "other";
                break;
            case "owner not the controller":
                owner.Controller = false;
                break;
            case "two Singleton owners":
                p.Metadata.OwnerReferences.Add(new V1OwnerReference { ApiVersion = ApiVersion, Kind = Kind, Name = Name, Uid = "third-uid" });
                break;
            case "owner of another kind":
                owner.Kind = "ReplicaSet";
                owner.ApiVersion = "apps/v1";
                break;
            case "owner in another API group":
                owner.ApiVersion = "example.com/v1";
                break;
            case "owner without UID":
                owner.Uid = string.Empty;
                break;
            case "no owner (orphaned)":
                p.Metadata.OwnerReferences = null;
                break;
            case "another namespace":
                p.Metadata.NamespaceProperty = "elsewhere";
                break;
            case "another name":
                p.Metadata.Name = "kuma-2";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant));
        }
    });

    [Theory]
    [MemberData(nameof(Impostors))]
    public void Any_other_terminating_pod_on_the_lost_node_is_never_force_deleted_but_reported(string variant)
    {
        var s = Singleton();
        var pod = Impostor(variant);

        SingletonReconciler.IsPreviousIncarnation(pod.Metadata, s).Should().BeFalse();
        var action = Decide(s, new PodTerminating(pod), LostLongAgo, On);

        action.Value.Should().Be(new Wait(WaitReason.NodeLostForeignPod, SingletonReconciler.RequeueBlocked));
        var ready = Ready(Compute(s, new PodTerminating(pod), NoStorage, action, Now));
        ready.Reason.Should().Be("NodeLost");
        ready.Message.Should().Contain($"node {NodeName}").And.Contain("not this Singleton's pod").And.Contain("will not force-delete");
    }

    [Fact]
    public void A_suspended_Singleton_reports_Suspended_and_the_foreign_pod_rather_than_nothing_starts()
    {
        // Nothing would start while suspended anyway: the condition says Suspended, and that the
        // pod will still hold the name once the Singleton is resumed. Still never touched.
        var s = Singleton(x => x.Spec.Suspend = true);
        var pod = new PodTerminating(Impostor("no owner (orphaned)"));
        var action = Decide(s, pod, LostLongAgo, On);

        action.Value.Should().Be(new Wait(WaitReason.NodeLostForeignPod, SingletonReconciler.RequeueBlocked));
        var ready = Ready(Compute(s, pod, NoStorage, action, Now));
        ready.Reason.Should().Be("Suspended");
        ready.Message.Should().StartWith("The Singleton is suspended (spec.suspend: true)")
            .And.Contain($"still terminating on node {NodeName}").And.Contain("will not force-delete it")
            .And.Contain("once resumed, nothing starts until it is gone")
            .And.NotContain("; nothing starts until it is gone");
    }

    [Fact]
    public void The_force_delete_status_names_the_earlier_Singleton()
    {
        var s = Singleton();
        var pod = new PodTerminating(LeftBehind());
        var action = Decide(s, pod, LostLongAgo, On);

        var status = Compute(s, pod, NoStorage, action, Now);

        Ready(status).Message.Should().Contain(OldUid).And.Contain("this Singleton's pod is being created elsewhere");
        status.PodName.Should().BeNull("the earlier Singleton's pod was never this one's");
    }

    // ---- Foreground deletion ------------------------------------------------------------------------

    [Fact]
    public void Foreground_deletion_keeps_recovering_the_own_pod()
    {
        var s = ForegroundDeleting();
        var pod = OwnedPod(s, ready: false);
        pod.Spec.NodeName = NodeName;
        pod.Metadata.CreationTimestamp = Now.AddDays(-3);
        pod.Metadata.DeletionTimestamp = Now.AddMinutes(-9);

        SingletonReconciler.IsForegroundDeleting(s).Should().BeTrue();
        Decide(s, new PodTerminating(pod), LostLongAgo, On).Value
            .Should().BeOfType<ForceDeletePod>().Which.Pod.Should().BeSameAs(pod);
    }

    [Fact]
    public void Foreground_deletion_applies_the_same_opt_in_and_gates()
    {
        var s = ForegroundDeleting();
        var pod = OwnedPod(s, ready: false);
        pod.Spec.NodeName = NodeName;
        pod.Metadata.CreationTimestamp = Now.AddDays(-3);

        // The garbage collector has not deleted the pod yet: wait for it (never delete it ourselves).
        Decide(s, new PodRunning(pod), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.NodeLostAwaitingEviction, SingletonReconciler.RequeueBlocked));

        pod.Metadata.DeletionTimestamp = Now.AddMinutes(-9);
        var terminating = new PodTerminating(pod);

        var off = Decide(s, terminating, LostLongAgo, Off);
        off.Value.Should().Be(new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));
        var status = Compute(s, terminating, NoStorage, off, Now);
        status.Phase.Should().Be(Phases.Terminating);
        Ready(status).Reason.Should().Be("NodeLost");

        Decide(s, terminating, new NodeLost(NodeName, Now.AddDays(-1), null), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostNotEvicting, SingletonReconciler.RequeueBlocked));

        pod.Metadata.DeletionTimestamp = Now.AddSeconds(-5);
        var pending = Decide(s, terminating, LostLongAgo, On);
        pending.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NodeLostRecoveryPending);
        Ready(Compute(s, terminating, NoStorage, pending, Now)).Message.Should().Contain("not recreated: the Singleton is being deleted");

        Decide(s, terminating, new NodeReachable(), On).Value
            .Should().Be(new Wait(WaitReason.SingletonDeleting, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Foreground_deletion_never_touches_a_pod_it_does_not_own()
    {
        var s = ForegroundDeleting();

        Decide(s, new PodTerminating(LeftBehind()), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.SingletonDeleting, SingletonReconciler.RequeueBlocked));
        Decide(s, new PodTerminating(Impostor("no owner (orphaned)")), LostLongAgo, On).Value
            .Should().Be(new Wait(WaitReason.SingletonDeleting, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Orphan_and_background_deletion_never_recover()
    {
        foreach (var s in new[] { ForegroundDeleting("orphan"), ForegroundDeleting("foregroundDeletion", "orphan"), ForegroundDeleting("example.com/other"), Singleton(x => x.Metadata.DeletionTimestamp = Now) })
        {
            var pod = OwnedPod(s, ready: false);
            pod.Spec.NodeName = NodeName;
            pod.Metadata.CreationTimestamp = Now.AddDays(-3);
            pod.Metadata.DeletionTimestamp = Now.AddHours(-1);

            SingletonReconciler.IsForegroundDeleting(s).Should().BeFalse();
            Decide(s, new PodTerminating(pod), LostLongAgo, On).Value
                .Should().Be(new Wait(WaitReason.SingletonDeleting, SingletonReconciler.RequeueBlocked));
        }
    }

    [Fact]
    public void Foreground_deletion_never_creates_or_changes_anything_else()
    {
        var s = ForegroundDeleting();
        s.Spec.Suspend = true;

        foreach (var pod in AllPodStates())
        {
            foreach (var node in AllNodeStates())
            {
                var action = SingletonReconciler.Decide(s, pod, NoStorage, node, On, Now).Value;
                action.Should().Match<object>(a => a is Wait || a is ForceDeletePod, $"{pod.Value} on {node.Value}");
            }
        }
    }
}
