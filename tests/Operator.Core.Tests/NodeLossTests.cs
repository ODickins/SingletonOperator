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
    private static readonly NodeLossRecoveryPolicy On = new(true, TimeSpan.FromMinutes(5));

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

    [Fact]
    public void With_recovery_the_pod_waits_out_the_timeout()
    {
        var s = Singleton();

        Decide(s, new PodRunning(PodOn(s)), LostFor(TimeSpan.FromMinutes(4.5)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(30)));
        Decide(s, new PodRunning(PodOn(s)), LostFor(TimeSpan.FromMinutes(4)).With(TimeSpan.FromSeconds(50)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData("running")]
    [InlineData("terminating")]
    [InlineData("drifted")]
    public void With_recovery_the_pod_is_force_deleted_after_the_timeout(string state)
    {
        var s = Singleton();
        var raw = PodOn(s);
        PodState pod = state switch
        {
            "running" => new PodRunning(raw),
            "terminating" => new PodTerminating(Terminating(raw)),
            _ => new PodDrifted(raw, "old", "new"),
        };

        var action = Decide(s, pod, LostFor(TimeSpan.FromMinutes(5)), On);

        action.Value.Should().BeOfType<ForceDeletePod>().Which.Should().Be(new ForceDeletePod(raw, NodeName, Now.AddMinutes(-5)));
        var status = Compute(s, pod, NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Restarting);
        status.Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "NodeLost");
    }

    [Fact]
    public void A_deleted_node_is_left_to_the_pod_garbage_collector()
    {
        var s = Singleton();

        Decide(s, new PodRunning(PodOn(s)), new NodeLost(NodeName, null), On).Value
            .Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));
    }

    [Fact]
    public void A_pod_bound_after_the_loss_gets_the_full_timeout_from_its_creation()
    {
        // e.g. spec.template.spec.nodeName pins the lost node: no create/force-delete loop.
        var s = Singleton();
        var pod = PodOn(s);
        pod.Metadata.CreationTimestamp = Now.AddSeconds(-10);

        Decide(s, new PodRunning(pod), LostFor(TimeSpan.FromHours(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLostRecoveryPending, TimeSpan.FromSeconds(30)));

        pod.Metadata.CreationTimestamp = Now.AddMinutes(-5);
        Decide(s, new PodRunning(pod), LostFor(TimeSpan.FromHours(1)), On).Value.Should().BeOfType<ForceDeletePod>();
    }

    [Fact]
    public void The_singleton_setting_overrides_the_operator_default()
    {
        var optedIn = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = true, TimeoutSeconds = 30 });
        var optedOut = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false });

        Decide(optedIn, new PodRunning(PodOn(optedIn)), LostFor(TimeSpan.FromSeconds(30)), Off).Value.Should().BeOfType<ForceDeletePod>();
        Decide(optedOut, new PodRunning(PodOn(optedOut)), LostFor(TimeSpan.FromDays(1)), On).Value
            .Should().Be(new Wait(WaitReason.NodeLost, SingletonReconciler.RequeueBlocked));
    }

    [Fact]
    public void Unset_fields_fall_back_to_the_operator_default_individually()
    {
        var timeoutOnly = Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { TimeoutSeconds = 60 });

        On.For(timeoutOnly).Should().Be(new NodeLossRecoveryPolicy(true, TimeSpan.FromSeconds(60)));
        Off.For(timeoutOnly).Should().Be(new NodeLossRecoveryPolicy(false, TimeSpan.FromSeconds(60)));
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
        var pod = new PodRunning(PodOn(s));
        var action = Decide(s, pod, LostFor(TimeSpan.FromMinutes(10)), On);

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

internal static class NodeLostExtensions
{
    /// <summary>Move the loss time earlier by <paramref name="by"/> (lost for longer).</summary>
    public static NodeLost With(this NodeLost lost, TimeSpan by) => lost with { Since = lost.Since!.Value - by };
}
