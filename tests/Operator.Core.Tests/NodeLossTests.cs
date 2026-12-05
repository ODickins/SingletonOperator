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

    private static V1Node Node(string readyStatus, DateTime since) => new()
    {
        Metadata = new V1ObjectMeta { Name = NodeName },
        Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Type = "Ready", Status = readyStatus, LastTransitionTime = since }] },
    };

    private static NodeLost LostFor(TimeSpan duration) => new(NodeName, Now - duration);

    private static ReconcileAction Decide(V1Singleton s, PodState pod, NodeState node, NodeLossRecoveryPolicy defaults) =>
        SingletonReconciler.Decide(s, pod, NoStorage, node, defaults, Now);

    [Fact]
    public void Unknown_ready_condition_means_lost_since_the_transition()
    {
        SingletonReconciler.ObserveNode(NodeName, Node("Unknown", Now.AddMinutes(-2))).Value
            .Should().Be(new NodeLost(NodeName, Now.AddMinutes(-2)));
    }

    [Theory]
    [InlineData("True")]
    [InlineData("False")]
    public void A_node_whose_kubelet_reports_is_reachable(string status) =>
        SingletonReconciler.ObserveNode(NodeName, Node(status, Now)).Value.Should().BeOfType<NodeReachable>();

    [Fact]
    public void A_deleted_node_is_lost_without_a_time() =>
        SingletonReconciler.ObserveNode(NodeName, null).Value.Should().Be(new NodeLost(NodeName, null));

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
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, SingletonReconciler.RequeueBlocked));

        var pod = new PodTerminating(Evicted(s, TimeSpan.FromSeconds(50)));
        var action = Decide(s, pod, LostFor(TimeSpan.FromDays(1)), On);

        action.Value.Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(10)));
        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding and the pod has been evicted; it will be force-deleted and recreated elsewhere once its deletion deadline plus the node-loss recovery timeout has passed.");
    }

    [Fact]
    public void A_pod_still_in_its_grace_period_is_not_force_deleted()
    {
        var s = Singleton();

        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromSeconds(-20))), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, SingletonReconciler.RequeueBlocked));
        Decide(s, new PodTerminating(Evicted(s, TimeSpan.FromSeconds(-20))), LostFor(TimeSpan.FromDays(1)), new NodeLossRecoveryPolicy(true, TimeSpan.Zero)).Value
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(20)));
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
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(15)));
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
        action.Value.Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(10)));
        Compute(s, pod, NoStorage, action, Now).Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost"
            && c.Message == $"Node {NodeName} is not responding and the pod was being deleted when it was lost; it will be force-deleted and recreated elsewhere once its unreachable toleration plus the node-loss recovery timeout has passed since the loss.");
        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromMinutes(6)), On).Value
            .Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void The_same_pod_evicted_by_kubernetes_is_force_deleted_after_its_deletion_deadline()
    {
        var s = Singleton();
        var raw = Evicted(s, TimeSpan.FromMinutes(10));
        raw.Spec.Tolerations = [Unreachable(300)];

        Decide(s, new PodTerminating(raw), LostFor(TimeSpan.FromMinutes(1)), On).Value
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
            && c.Message == $"Node {NodeName} is not responding, but the pod tolerates node.kubernetes.io/unreachable indefinitely, so Kubernetes will never evict it and it will not be recovered.");
    }

    [Fact]
    public void A_deleted_node_is_left_to_the_pod_garbage_collector()
    {
        var s = Singleton();

        Decide(s, new PodRunning(PodOn(s)), new NodeLost(NodeName, null), On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));
    }

    [Fact]
    public void The_singleton_setting_overrides_the_operator_default()
    {
        var optedIn = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = true, TimeoutSeconds = 30 });
        var optedOut = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false });

        Decide(optedIn, new PodTerminating(Evicted(optedIn, TimeSpan.FromSeconds(30))), LostFor(TimeSpan.FromMinutes(6)), Off).Value.Should().BeOfType<ForceDeletePod>();
        Decide(optedIn, new PodTerminating(Evicted(optedIn, TimeSpan.FromSeconds(29))), LostFor(TimeSpan.FromMinutes(6)), Off).Value
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(1)));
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
        Decide(s, new PodTerminating(Terminating(pod)), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));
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
        var s = Singleton(x => x.Metadata.DeletionTimestamp = Now);

        Decide(s, new PodRunning(PodOn(s)), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.SingletonDeleting, SingletonReconciler.RequeueTerminating));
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
