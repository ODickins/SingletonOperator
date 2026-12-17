using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class NodeLossTests
{
    private const string NodeName = "worker-1";
    private static readonly NodeLossRecoveryPolicy Off = NodeLossRecoveryPolicy.Default;
    private static readonly NodeLossRecoveryPolicy On = new(true, TimeSpan.FromSeconds(60));

    /// <summary>Our pod on the lost node, evicted: deletionTimestamp <paramref name="deletedAgo"/> before Now (negative: still in its grace period).</summary>
    private static V1Pod Evicted(V1Singleton s, TimeSpan deletedAgo, TimeSpan? createdAgo = null)
    {
        var pod = Deleted(s, deletedAgo, createdAgo);
        pod.Status.Conditions.Add(new V1PodCondition { Type = "DisruptionTarget", Status = "True", Reason = "DeletionByTaintManager" });
        return pod;
    }

    /// <summary>Our pod on the lost node, deleted by someone other than the taint manager.</summary>
    private static V1Pod Deleted(V1Singleton s, TimeSpan deletedAgo, TimeSpan? createdAgo = null)
    {
        var pod = PodOn(s);
        pod.Metadata.DeletionTimestamp = Now - deletedAgo;
        pod.Metadata.CreationTimestamp = createdAgo is { } c ? Now - c : null;
        return pod;
    }

    private static V1Toleration Unreachable(long? seconds, string? key = "node.kubernetes.io/unreachable", string op = "Exists") =>
        new() { Key = key, OperatorProperty = op, Effect = "NoExecute", TolerationSeconds = seconds };

    private static V1Pod PodOn(V1Singleton s, string node = NodeName, bool ready = false)
    {
        var pod = OwnedPod(s, ready: ready);
        pod.Spec.NodeName = node;
        return pod;
    }

    private static V1Node Node(string readyStatus, DateTime since, params V1Taint[] taints) => new()
    {
        Metadata = new V1ObjectMeta { Name = NodeName },
        Spec = new V1NodeSpec { Taints = taints },
        Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Type = "Ready", Status = readyStatus, LastTransitionTime = since }] },
    };

    private static V1Taint Taint(string key, string effect, DateTime? added) => new() { Key = key, Effect = effect, TimeAdded = added };

    /// <summary>Lost for <paramref name="duration"/>, and tainted for eviction from the moment of the loss.</summary>
    private static NodeLost LostFor(TimeSpan duration) => new(NodeName, Now - duration, Now - duration);

    /// <summary>Lost for <paramref name="duration"/>, but without the eviction taint: not tainted yet, or evictions are paused.</summary>
    private static NodeLost LostNotEvicting(TimeSpan duration) => new(NodeName, Now - duration, null);

    /// <summary>The recovery-pending wait: look again after <paramref name="requeue"/>, force delete at <paramref name="until"/>.</summary>
    private static Wait Pending(TimeSpan requeue, DateTime until) => new(WaitReason.NodeLostRecoveryPending, requeue, until);

    private static string At(TimeSpan fromNow) => (Now + fromNow).ToString("u", System.Globalization.CultureInfo.InvariantCulture);

    private static ReconcileAction Decide(V1Singleton s, PodState pod, NodeState node, NodeLossRecoveryPolicy defaults) =>
        SingletonReconciler.Decide(s, pod, NoStorage, node, defaults, Now);

    [Fact]
    public void Unknown_ready_condition_means_lost_since_the_transition()
    {
        SingletonReconciler.ObserveNode(NodeName, Node("Unknown", Now.AddMinutes(-2))).Value
            .Should().Be(new NodeLost(NodeName, Now.AddMinutes(-2), null));
    }

    [Fact]
    public void The_unreachable_no_execute_taint_marks_the_node_as_being_evicted_from()
    {
        var since = Now.AddMinutes(-2);

        SingletonReconciler.ObserveNode(NodeName, Node("Unknown", since, Taint("node.kubernetes.io/unreachable", "NoExecute", Now.AddMinutes(-1)))).Value
            .Should().Be(new NodeLost(NodeName, since, Now.AddMinutes(-1)));
        SingletonReconciler.ObserveNode(NodeName, Node("Unknown", since, Taint("node.kubernetes.io/unreachable", "NoExecute", null))).Value
            .Should().Be(new NodeLost(NodeName, since, since), "a taint without timeAdded counts from the loss");
    }

    [Theory]
    [InlineData("node.kubernetes.io/unreachable", "NoSchedule")]
    [InlineData("node.kubernetes.io/not-ready", "NoExecute")]
    [InlineData("node.kubernetes.io/out-of-service", "NoExecute")]
    public void Other_taints_do_not_mean_kubernetes_is_evicting_for_the_loss(string key, string effect)
    {
        var since = Now.AddMinutes(-2);

        SingletonReconciler.ObserveNode(NodeName, Node("Unknown", since, Taint(key, effect, since))).Value
            .Should().Be(new NodeLost(NodeName, since, null));
    }

    [Theory]
    [InlineData("True")]
    [InlineData("False")]
    public void A_node_whose_kubelet_reports_is_reachable(string status) =>
        SingletonReconciler.ObserveNode(NodeName, Node(status, Now)).Value.Should().BeOfType<NodeReachable>();

    [Fact]
    public void A_deleted_node_is_lost_without_a_time() =>
        SingletonReconciler.ObserveNode(NodeName, null).Value.Should().Be(new NodeLost(NodeName, null, null));

    [Fact]
    public void An_unscheduled_pod_has_no_node_to_check() =>
        SingletonReconciler.ObserveNode(null, null).Value.Should().BeOfType<NodeNotChecked>();

    [Fact]
    public void By_default_a_pod_on_a_lost_node_is_never_touched()
    {
        var s = Singleton();
        var pod = new PodTerminating(Terminating(PodOn(s)));

        Decide(s, pod, LostFor(TimeSpan.FromDays(1)), Off).Value
            .Should().Be(new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void A_running_pod_on_a_lost_node_without_recovery_reports_node_lost()
    {
        var s = Singleton();
        var pod = new PodRunning(PodOn(s));
        var action = Decide(s, pod, LostFor(TimeSpan.FromMinutes(1)), Off);

        action.Value.Should().Be(new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));
        Compute(s, pod, NoStorage, action, Now).Conditions
            .Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost" && c.Message!.Contains(NodeName));
    }

    [Theory]
    [InlineData("running")]
    [InlineData("drifted")]
    public void With_recovery_a_pod_that_was_not_evicted_waits_for_kubernetes(string state)
    {
        // However long the node has been lost: the eviction (its toleration) is Kubernetes' call,
        // and a drifted pod gets no graceful delete of ours that would skip that wait.
        var s = Singleton();
        var raw = PodOn(s);
        PodState pod = state == "running" ? new PodRunning(raw) : new PodDrifted(raw, "old", "new");

        var action = Decide(s, pod, LostFor(TimeSpan.FromDays(1)), On);

        action.Value.Should().Be(new Wait(WaitReason.NodeLostAwaitingEviction, SingletonReconciler.RequeueBlocked));
        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding; waiting for Kubernetes to evict the pod, then it will be force-deleted and recreated elsewhere.");
    }

    [Fact]
    public void An_evicted_pod_waits_for_its_deletion_deadline_plus_the_timeout()
    {
        var s = Singleton();

        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromSeconds(10))), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(Pending(SingletonReconciler.RequeueBlocked, Now + TimeSpan.FromSeconds(50)));

        var pod = new PodTerminating(Evicted(s, TimeSpan.FromSeconds(50)));
        var action = Decide(s, pod, LostFor(TimeSpan.FromDays(1)), On);

        action.Value.Should().Be(Pending(TimeSpan.FromSeconds(10), Now + TimeSpan.FromSeconds(10)));
        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding and the pod has been evicted; it will be force-deleted and recreated elsewhere at {At(TimeSpan.FromSeconds(10))}, once the node-loss recovery timeout has passed after its deletion deadline, its eviction, and the loss, Kubernetes tainting the node, or the pod's creation, whichever came last.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_recovery_pending_message_is_the_same_on_every_reconcile_before_the_deadline(bool evicted)
    {
        // The message is built from observed timestamps only, never from now: a now-derived value
        // in it would rewrite the status on every pass while the pod waits.
        var s = Singleton();
        var raw = evicted ? Evicted(s, TimeSpan.FromSeconds(10)) : Deleted(s, TimeSpan.FromMinutes(10));
        raw.Spec.Tolerations = [Unreachable(300)];
        var pod = new PodTerminating(raw);
        var lost = LostFor(TimeSpan.FromMinutes(5));

        string Message(DateTime now)
        {
            var action = SingletonReconciler.Decide(s, pod, NoStorage, lost, On, now);
            action.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NodeLostRecoveryPending);
            return Compute(s, pod, NoStorage, action, now).Conditions.Single(c => c.Type == Conditions.Ready).Message;
        }

        Message(Now + TimeSpan.FromSeconds(30)).Should().Be(Message(Now));
    }

    [Fact]
    public void A_pod_still_in_its_grace_period_is_not_force_deleted()
    {
        var s = Singleton();

        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromSeconds(-20))), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(Pending(SingletonReconciler.RequeueBlocked, Now + TimeSpan.FromSeconds(80)));
        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromSeconds(-20))), LostFor(TimeSpan.FromDays(1)), new NodeLossRecoveryPolicy(true, TimeSpan.Zero)).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(20), Now + TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void An_evicted_pod_is_force_deleted_once_the_deadline_has_passed()
    {
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromSeconds(60));
        var pod = new PodTerminating(raw);

        var action = Decide(s, pod, LostFor(TimeSpan.FromMinutes(7)), On);

        action.Value.Should().BeOfType<ForceDeletePod>().Which.Should().Be(new ForceDeletePod(raw, NodeName, Now.AddMinutes(-7)));
        var status = Compute(s, pod, NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Restarting);
        status.Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding; the pod was force-deleted and is being recreated elsewhere.");
    }

    [Fact]
    public void A_recently_created_pod_waits_for_the_timeout_from_its_creation()
    {
        // e.g. pinned to the lost node with tolerationSeconds: 0: no create/force-delete loop.
        var s = Singleton();

        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromMinutes(5), createdAgo: TimeSpan.FromSeconds(45))), LostFor(TimeSpan.FromHours(1)), On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(15), Now + TimeSpan.FromSeconds(15)));
        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromMinutes(5), createdAgo: TimeSpan.FromSeconds(60))), LostFor(TimeSpan.FromHours(1)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void A_pod_deleted_before_the_node_was_lost_waits_its_toleration_plus_the_timeout_from_the_loss()
    {
        // Deleted (e.g. a spec change) ten minutes ago, then the node was lost: its deletion deadline
        // says nothing about the partition, so it waits as long as an eviction would have.
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromMinutes(10));
        raw.Spec.Tolerations = [Unreachable(300)];

        var pod = new PodTerminating(raw);
        var action = Decide(s, pod, LostFor(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(50)), On);
        action.Value.Should().Be(Pending(TimeSpan.FromSeconds(10), Now + TimeSpan.FromSeconds(10)));
        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding and the pod is being deleted without a taint-manager eviction; it will be force-deleted and recreated elsewhere at {At(TimeSpan.FromSeconds(10))}, once the node-loss recovery timeout has passed after both its deletion deadline and its unreachable toleration, counted from the loss, Kubernetes tainting the node, or the pod's creation, whichever came last.");
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromMinutes(6)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void A_pod_deleted_before_the_loss_is_never_force_deleted_while_evictions_are_paused()
    {
        // A control-plane partition: every node Unknown, the node lifecycle controller in full
        // disruption, no eviction taint. A pod that was mid-Recreate when it began may still be
        // running on its node, however long the loss lasts.
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromMinutes(10));
        raw.Spec.Tolerations = [Unreachable(300)];
        var pod = new PodTerminating(raw);

        var action = Decide(s, pod, LostNotEvicting(TimeSpan.FromDays(1)), On);

        action.Value.Should().Be(new Wait(WaitReason.NodeLostNotEvicting, SingletonReconciler.RequeueBlocked));
        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding, but Kubernetes is not evicting pods from it (it has no node.kubernetes.io/unreachable NoExecute taint: not set yet, or evictions are paused during a large outage); the pod will not be force-deleted until Kubernetes taints the node.");
    }

    [Fact]
    public void An_evicted_pod_is_not_force_deleted_once_kubernetes_has_withdrawn_the_eviction_taint()
    {
        // Evicted, then the outage grew into a total one and the node lifecycle controller removed
        // its taints: Kubernetes has stopped acting on the loss, and so does the operator.
        var s = Singleton();
        var pod = new PodTerminating(Evicted(s, TimeSpan.FromHours(1)));

        Decide(s, pod, LostNotEvicting(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostNotEvicting, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void A_pod_deleted_before_the_loss_counts_its_toleration_from_the_eviction_taint_when_it_came_later()
    {
        // Lost an hour ago, but tainted only 350 seconds ago (evictions were paused until then):
        // the taint manager would evict 300 seconds after the taint, so the deadline is the taint
        // plus 300 plus the 60-second timeout, not the loss plus those.
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromHours(2));
        raw.Spec.Tolerations = [Unreachable(300)];
        var lost = new NodeLost(NodeName, Now - TimeSpan.FromHours(1), Now - TimeSpan.FromSeconds(350));

        Decide(s, new PodTerminating(raw), lost, On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(10), Now + TimeSpan.FromSeconds(10)));
        Decide(s, new PodTerminating(raw), lost with { EvictingSince = Now - TimeSpan.FromMinutes(6) }, On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void A_never_evicted_pod_on_an_untainted_node_reports_never_evicted()
    {
        // The permanent reason wins over the temporary one.
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromDays(1));
        raw.Spec.Tolerations = [Unreachable(null)];

        Decide(s, new PodTerminating(raw), LostNotEvicting(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostNeverEvicted, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void An_ordinary_eviction_is_force_deleted_after_its_deletion_deadline()
    {
        // Normal eviction: tainted at the loss, evicted 300 seconds later (deletionTimestamp adds
        // the 30-second grace period). The loss floor changes nothing here: the deletion deadline
        // is later.
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromSeconds(50));
        raw.Spec.Tolerations = [Unreachable(300)];

        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromSeconds(380)), On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(10), Now + TimeSpan.FromSeconds(10)));
        raw.Metadata.DeletionTimestamp = Now - TimeSpan.FromSeconds(60);
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromSeconds(390)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void A_pod_evicted_before_the_current_taint_waits_the_timeout_from_that_taint()
    {
        // Evicted an hour ago; then evictions paused (taint removed) and the node was tainted again
        // 30 seconds ago. Its old deletion deadline passed long ago, but it waits the timeout after
        // the current taint. Not its toleration as well: Kubernetes has already evicted it.
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromHours(1));
        raw.Spec.Tolerations = [Unreachable(300)];
        var lost = new NodeLost(NodeName, Now - TimeSpan.FromHours(2), Now - TimeSpan.FromSeconds(30));

        Decide(s, new PodTerminating(raw), lost, On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(30), Now + TimeSpan.FromSeconds(30)));
        Decide(s, new PodTerminating(raw), lost with { EvictingSince = Now - TimeSpan.FromSeconds(50) }, On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(10), Now + TimeSpan.FromSeconds(10)));
        Decide(s, new PodTerminating(raw), lost with { EvictingSince = Now - TimeSpan.FromSeconds(60) }, On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void A_pod_evicted_before_the_node_went_silent_waits_the_timeout_from_the_loss()
    {
        // Evicted ten minutes ago (e.g. under the not-ready taint, while its kubelet still
        // reported), and the node went silent only 30 seconds ago: the old deadline says nothing
        // about this loss, so the timeout runs from the loss. Its unreachable toleration is not
        // waited out on top: Kubernetes has already evicted the pod.
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromMinutes(10));
        raw.Spec.Tolerations = [Unreachable(300)];

        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromSeconds(30)), On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(30), Now + TimeSpan.FromSeconds(30)));
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromMinutes(1)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void A_pod_deleted_first_and_evicted_later_waits_the_timeout_after_its_eviction()
    {
        // Deleted by the garbage collector (foreground deletion, or a Singleton deleted and
        // recreated) ten minutes ago, then marked by the taint manager when its toleration ran out
        // 20 seconds ago. It counts as evicted, but the timeout runs from the eviction, not from
        // the earlier delete.
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromMinutes(10));
        raw.Spec.Tolerations = [Unreachable(300)];
        raw.Status.Conditions.Single(c => c.Type == "DisruptionTarget").LastTransitionTime = Now - TimeSpan.FromSeconds(20);

        // Lost long enough that the loss floor has passed: only the eviction holds it back.
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromHours(1)), On).Value
            .Should().Be(Pending(SingletonReconciler.RequeueBlocked, Now + TimeSpan.FromSeconds(40)));
        raw.Status.Conditions.Single(c => c.Type == "DisruptionTarget").LastTransitionTime = Now - TimeSpan.FromSeconds(50);
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromHours(1)), On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(10), Now + TimeSpan.FromSeconds(10)));
        raw.Status.Conditions.Single(c => c.Type == "DisruptionTarget").LastTransitionTime = Now - TimeSpan.FromSeconds(60);
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromHours(1)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(1_000_000_000_000)]
    [InlineData(300_000_000_000)]
    [InlineData(SingletonReconciler.UnlimitedTolerationSeconds)]
    public void A_huge_unreachable_toleration_on_a_pod_deleted_before_the_loss_counts_as_unlimited(long seconds)
    {
        // Kubernetes sets no upper bound on tolerationSeconds, and "effectively forever" is a real
        // way to write one. Written as a number of 100 years or more it means what an unlimited
        // toleration means: Kubernetes will not evict the pod, so it is not recovered, and the
        // status says so (with the manual ways out) instead of promising a force delete. It must
        // not throw either: long.MaxValue overflows TimeSpan, 3e11 seconds the DateTime sum, and a
        // throw in Decide is a ReconcileFailed loop.
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromDays(1), createdAgo: TimeSpan.FromDays(2));
        raw.Spec.Tolerations = [Unreachable(300, key: "node.kubernetes.io/not-ready"), Unreachable(seconds)];

        var decide = () => Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromDays(365)), On);

        decide.Should().NotThrow().Which.Value
            .Should().Be(new Wait(WaitReason.NodeLostNeverEvicted, SingletonReconciler.RequeueBlocked));
        SingletonReconciler.NeverEvictedWhenUnreachable(raw).Should().BeTrue();
        SingletonReconciler.UnreachableToleration(raw).Should().Be(seconds >= (long)TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    public void A_toleration_just_under_the_unlimited_horizon_gives_a_far_deadline()
    {
        // Still a time limit: the deadline is the loss plus the toleration plus the timeout, a
        // century out, and the status gives that time.
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromDays(1), createdAgo: TimeSpan.FromDays(2));
        raw.Spec.Tolerations = [Unreachable(SingletonReconciler.UnlimitedTolerationSeconds - 1)];
        var pod = new PodTerminating(raw);

        var action = Decide(s, pod, LostFor(TimeSpan.FromDays(1)), On);

        var until = Now - TimeSpan.FromDays(1) + TimeSpan.FromSeconds(SingletonReconciler.UnlimitedTolerationSeconds - 1) + TimeSpan.FromSeconds(60);
        action.Value.Should().Be(Pending(SingletonReconciler.RequeueBlocked, until));
        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message!.Contains($"at {until.ToString("u", System.Globalization.CultureInfo.InvariantCulture)},"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(86_400L)]
    [InlineData(1_000_000_000_000L)]
    [InlineData(long.MaxValue)]
    public void An_evicted_pod_does_not_wait_out_its_unreachable_toleration(long? seconds)
    {
        // Kubernetes has evicted the pod (here under the not-ready taint, before the node went
        // silent), so there is no toleration left to wait out: an unlimited toleration and a huge
        // or long finite one give the same decision, the deletion deadline and the loss, each plus
        // the timeout. Before, a huge number held the pod forever while null recovered it.
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromSeconds(10), createdAgo: TimeSpan.FromDays(2));
        raw.Spec.Tolerations = [Unreachable(300, key: "node.kubernetes.io/not-ready"), Unreachable(seconds)];
        var lost = LostFor(TimeSpan.FromSeconds(30));

        Decide(s, new PodTerminating(raw), lost, On).Value
            .Should().Be(Pending(SingletonReconciler.RequeueBlocked, Now + TimeSpan.FromSeconds(50)));
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromDays(365)), On).Value
            .Should().Be(Pending(SingletonReconciler.RequeueBlocked, Now + TimeSpan.FromSeconds(50)));
        raw.Metadata.DeletionTimestamp = Now - TimeSpan.FromDays(1);
        Decide(s, new PodTerminating(raw), lost, On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(30), Now + TimeSpan.FromSeconds(30)), "the loss plus the timeout, not plus the toleration");
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromDays(365)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void Evicted_pods_with_an_unlimited_and_a_huge_unreachable_toleration_get_the_same_decision()
    {
        var s = Singleton();
        foreach (var lost in new[] { LostFor(TimeSpan.FromSeconds(30)), LostFor(TimeSpan.FromDays(1)) })
        {
            foreach (var deletedAgo in new[] { TimeSpan.FromSeconds(10), TimeSpan.FromDays(1) })
            {
                var unlimited = Evicted(s, deletedAgo, createdAgo: TimeSpan.FromDays(2));
                unlimited.Spec.Tolerations = [Unreachable(null)];
                var huge = Evicted(s, deletedAgo, createdAgo: TimeSpan.FromDays(2));
                huge.Spec.Tolerations = [Unreachable(1_000_000_000_000)];

                var because = $"lost {lost.Since}, deleted {deletedAgo} ago";
                var forUnlimited = Decide(s, new PodTerminating(unlimited), lost, On).Value;
                var forHuge = Decide(s, new PodTerminating(huge), lost, On).Value;
                if (forUnlimited is ForceDeletePod)
                {
                    forHuge.Should().BeOfType<ForceDeletePod>(because);
                }
                else
                {
                    forUnlimited.Should().BeOfType<Wait>(because);
                    forHuge.Should().Be(forUnlimited, because);
                }
            }
        }
    }

    [Fact]
    public void A_pod_created_after_the_loss_counts_its_toleration_from_its_creation()
    {
        // Bound to the node after it was lost (e.g. a left-behind pod created just before its
        // Singleton was deleted): the taint manager evicts it 300 seconds after it appeared. (An
        // evicted pod has no toleration term, and its creation plus the timeout is a term of its own.)
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromSeconds(60), createdAgo: TimeSpan.FromSeconds(350));
        raw.Spec.Tolerations = [Unreachable(300)];

        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromMinutes(10)), On).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(10), Now + TimeSpan.FromSeconds(10)));
        raw.Metadata.CreationTimestamp = Now - TimeSpan.FromSeconds(360);
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromMinutes(10)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void A_deleted_pod_that_kubernetes_would_never_evict_is_never_force_deleted()
    {
        var s = Singleton();
        var raw = Deleted(s, TimeSpan.FromDays(1));
        raw.Spec.Tolerations = [Unreachable(null)];

        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostNeverEvicted, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void A_pod_already_force_deleted_is_not_force_deleted_again()
    {
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromMinutes(10));
        raw.Metadata.DeletionGracePeriodSeconds = 0;

        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromMinutes(20)), On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));
    }

    [Fact]
    public void Unreachable_toleration_is_the_smallest_matching_time_limit()
    {
        var s = Singleton();
        var pod = PodOn(s);

        SingletonReconciler.UnreachableToleration(pod).Should().Be(TimeSpan.Zero, "no toleration: evicted at once");

        pod.Spec.Tolerations = [Unreachable(300), Unreachable(120), Unreachable(null)];
        SingletonReconciler.UnreachableToleration(pod).Should().Be(TimeSpan.FromSeconds(120));

        pod.Spec.Tolerations = [Unreachable(300), Unreachable(60, key: null)];
        SingletonReconciler.UnreachableToleration(pod).Should().Be(TimeSpan.FromSeconds(60), "a key-less Exists toleration matches every taint");

        pod.Spec.Tolerations = [Unreachable(300), Unreachable(10, key: "node.kubernetes.io/not-ready")];
        SingletonReconciler.UnreachableToleration(pod).Should().Be(TimeSpan.FromSeconds(300), "a toleration for another taint does not count");
    }

    [Theory]
    [InlineData("node.kubernetes.io/unreachable", "Exists", null, "NoExecute", null, true)]
    [InlineData("node.kubernetes.io/unreachable", null, null, null, null, true)]
    [InlineData("node.kubernetes.io/unreachable", "Equal", "", "", null, true)]
    [InlineData(null, "Exists", null, null, null, true)]
    [InlineData("", "Exists", null, "NoExecute", null, true)]
    [InlineData("node.kubernetes.io/unreachable", "Exists", null, "NoExecute", 300L, false)]
    [InlineData("node.kubernetes.io/unreachable", "Exists", null, "NoExecute", SingletonReconciler.UnlimitedTolerationSeconds - 1, false)]
    [InlineData("node.kubernetes.io/unreachable", "Exists", null, "NoExecute", SingletonReconciler.UnlimitedTolerationSeconds, true)]
    [InlineData("node.kubernetes.io/unreachable", "Equal", "x", "NoExecute", null, false)]
    [InlineData("node.kubernetes.io/unreachable", "Exists", null, "NoSchedule", null, false)]
    [InlineData("node.kubernetes.io/not-ready", "Exists", null, "NoExecute", null, false)]
    public void Tolerations_that_keep_the_pod_on_an_unreachable_node(string? key, string? op, string? value, string? effect, long? seconds, bool never)
    {
        var s = Singleton();
        var pod = PodOn(s);
        pod.Spec.Tolerations = [new V1Toleration { Key = key, OperatorProperty = op, Value = value, Effect = effect, TolerationSeconds = seconds }];

        SingletonReconciler.NeverEvictedWhenUnreachable(pod).Should().Be(never);
        Decide(s, new PodRunning(pod), LostFor(TimeSpan.FromDays(1)), On).Value.Should().Be(
            new Wait(never ? WaitReason.NodeLostNeverEvicted : WaitReason.NodeLostAwaitingEviction, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void A_time_limit_on_any_matching_toleration_means_eviction()
    {
        // The taint manager uses the smallest limit; an unlimited toleration does not override it.
        var s = Singleton();
        var pod = PodOn(s);
        pod.Spec.Tolerations =
        [
            new V1Toleration { OperatorProperty = "Exists" },
            new V1Toleration { Key = "node.kubernetes.io/unreachable", OperatorProperty = "Exists", Effect = "NoExecute", TolerationSeconds = 300 },
        ];

        SingletonReconciler.NeverEvictedWhenUnreachable(pod).Should().BeFalse();
        SingletonReconciler.UnreachableToleration(pod).Should().Be(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public void A_pod_that_is_never_evicted_says_so()
    {
        var s = Singleton();
        var raw = PodOn(s);
        raw.Spec.Tolerations = [new V1Toleration { OperatorProperty = "Exists" }];
        var pod = new PodRunning(raw);

        var action = Decide(s, pod, LostFor(TimeSpan.FromMinutes(1)), On);

        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding, but the pod tolerates node.kubernetes.io/unreachable with no time limit (or one of 100 years or more), so Kubernetes will not evict it and the operator will not recover it. Once you know the node is down, taint it out of service, delete the Node object, or force-delete the pod; give the toleration a time limit in the pod template so a later loss is recovered.");
    }

    [Fact]
    public void A_refused_node_read_changes_no_decision()
    {
        // Nothing is ever force-deleted on a node that could not be read; every decision is the
        // one for a node that was not checked.
        var forbidden = new NodeForbidden(NodeName, "HTTP 403: nodes is forbidden");
        foreach (var s in new[] { Singleton(), Singleton(x => x.Spec.Suspend = true) })
        {
            foreach (var pod in new PodState[]
            {
                new PodRunning(PodOn(s)),
                new PodDrifted(PodOn(s), "old", "new"),
                new PodTerminating(Evicted(s, TimeSpan.FromDays(1), TimeSpan.FromDays(2))),
                new PodFailed(PodOn(s)),
            })
            {
                Decide(s, pod, forbidden, On).Should().Be(Decide(s, pod, new NodeNotChecked(), On), $"{pod.Value}");
            }
        }
    }

    [Theory]
    [InlineData("terminating", "The pod is still terminating")]
    [InlineData("not ready", "The pod is not ready")]
    public void A_refused_node_read_says_node_loss_recovery_cannot_work(string state, string start)
    {
        var s = Singleton();
        PodState pod = state == "terminating" ? new PodTerminating(Evicted(s, TimeSpan.FromMinutes(1))) : new PodRunning(PodOn(s));
        var forbidden = new NodeForbidden(NodeName, "HTTP 403: nodes \"worker-1\" is forbidden");
        var action = Decide(s, pod, forbidden, On);

        var ready = StatusCalculator.Compute(s, pod, NoStorage, new PodsListed([]), [], [], action, Now, forbidden).Conditions.Single(c => c.Type == Conditions.Ready);

        ready.Status.Should().Be("False");
        ready.Reason.Should().Be("NodeForbidden");
        ready.Message.Should().Be($"{start}, and node-loss recovery cannot check its node {NodeName}: the operator may not get nodes (HTTP 403: nodes \"worker-1\" is forbidden). If the node is lost, the pod is not recovered until the operator is granted get on nodes.");
    }

    [Fact]
    public void A_refused_node_read_says_nothing_about_a_ready_pod()
    {
        var s = Singleton();
        var pod = new PodRunning(PodOn(s, ready: true));
        var forbidden = new NodeForbidden(NodeName, "HTTP 403");

        StatusCalculator.Compute(s, pod, NoStorage, new PodsListed([]), [], [], new UpdateStatus(), Now, forbidden).Conditions
            .Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "PodReady");
    }

    [Fact]
    public void A_deleted_node_is_left_to_the_pod_garbage_collector()
    {
        var s = Singleton();

        Decide(s, new PodRunning(PodOn(s)), new NodeLost(NodeName, null, null), On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));
    }

    [Fact]
    public void The_singleton_setting_overrides_the_operator_default()
    {
        var optedIn = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = true, TimeoutSeconds = 30 });
        var optedOut = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false });

        Decide(optedIn, new PodTerminating(Evicted(optedIn, TimeSpan.FromSeconds(30))), LostFor(TimeSpan.FromMinutes(6)), Off).Value.Should().BeOfType<ForceDeletePod>();
        Decide(optedIn, new PodTerminating(Evicted(optedIn, TimeSpan.FromSeconds(29))), LostFor(TimeSpan.FromMinutes(6)), Off).Value
            .Should().Be(Pending(TimeSpan.FromSeconds(1), Now + TimeSpan.FromSeconds(1)));
        Decide(optedOut, new PodTerminating(Evicted(optedOut, TimeSpan.FromDays(1))), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Unset_fields_fall_back_to_the_operator_default_individually()
    {
        var timeoutOnly = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { TimeoutSeconds = 120 });

        On.For(timeoutOnly).Should().Be(new NodeLossRecoveryPolicy(true, TimeSpan.FromSeconds(120)));
        Off.For(timeoutOnly).Should().Be(new NodeLossRecoveryPolicy(false, TimeSpan.FromSeconds(120)));
        On.For(Singleton()).Should().Be(On);
    }

    [Fact]
    public void A_foreign_pod_on_a_lost_node_is_never_touched()
    {
        var s = Singleton();
        var pod = PodOn(s);
        pod.Metadata.OwnerReferences = null;

        Decide(s, new PodForeign(pod), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NameConflict, SingletonReconciler.RequeueBlocked));
        // Still never touched, but reported as what it is rather than as an ordinary terminating pod.
        Decide(s, new PodTerminating(Terminating(pod)), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostForeignPod, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void A_node_state_for_a_different_node_is_ignored()
    {
        // The pod was recreated on another node since the node was observed.
        var s = Singleton();

        Decide(s, new PodRunning(PodOn(s, "worker-2")), LostFor(TimeSpan.FromDays(1)), On).Value.Should().BeOfType<UpdateStatus>();
    }

    [Fact]
    public void A_failed_pod_on_a_lost_node_takes_the_normal_delete()
    {
        var s = Singleton();

        Decide(s, new PodFailed(PodOn(s)), LostFor(TimeSpan.FromDays(1)), On).Value.Should().BeOfType<DeletePod>();
    }

    [Fact]
    public void A_deleting_singleton_is_left_to_garbage_collection()
    {
        // Background propagation (no finalizer): only the garbage collector acts.
        var s = Singleton(x => x.Metadata.DeletionTimestamp = Now);

        Decide(s, new PodRunning(PodOn(s)), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.SingletonDeleting, SingletonReconciler.RequeueBlocked));
        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromHours(1), TimeSpan.FromHours(2))), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.SingletonDeleting, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Force_delete_does_not_count_as_a_pod_failure()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, ConsecutiveFailures = 2 });
        var pod = new PodTerminating(Evicted(s, TimeSpan.FromMinutes(5)));
        var action = Decide(s, pod, LostFor(TimeSpan.FromMinutes(10)), On);

        action.Value.Should().BeOfType<ForceDeletePod>();
        Compute(s, pod, NoStorage, action, Now).ConsecutiveFailures.Should().Be(2);
    }

    [Fact]
    public void Defaults_come_from_the_environment()
    {
        var env = new Dictionary<string, string?>
        {
            [NodeLossRecoveryPolicy.EnabledVariable] = "true",
            [NodeLossRecoveryPolicy.TimeoutVariable] = "90",
        };

        NodeLossRecoveryPolicy.FromEnvironment(k => env.GetValueOrDefault(k)).Should().Be(new NodeLossRecoveryPolicy(true, TimeSpan.FromSeconds(90)));
        NodeLossRecoveryPolicy.FromEnvironment(_ => null).Should().Be(NodeLossRecoveryPolicy.Default);
        NodeLossRecoveryPolicy.Default.Should().Be(new NodeLossRecoveryPolicy(false, TimeSpan.FromSeconds(60)));
    }

    [Theory]
    [InlineData(NodeLossRecoveryPolicy.EnabledVariable, "yes")]
    [InlineData(NodeLossRecoveryPolicy.TimeoutVariable, "-1")]
    [InlineData(NodeLossRecoveryPolicy.TimeoutVariable, "5m")]
    public void Invalid_environment_values_fail_fast(string variable, string value)
    {
        var act = () => NodeLossRecoveryPolicy.FromEnvironment(k => k == variable ? value : null);

        act.Should().Throw<FormatException>().WithMessage($"*{variable}*");
    }
}
