using FluentAssertions;
using k8s.Models;
using KubeOps.Abstractions.Builder;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SingletonOperator.Controllers;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using SingletonOperator.Hosting;

namespace SingletonOperator.Tests;

/// <summary>
/// The controller side of node-loss recovery for a pod left behind by an earlier Singleton of the same
/// name, and for a Singleton held up by foreground deletion (which KubeOps never reconciles, so
/// <see cref="ForegroundDeletionRecovery"/> does).
/// </summary>
public sealed class NodeLossPreviousOwnerTests
{
    private const string OldUid = "00000000-old0-0000-0000-000000000000";

    private static V1SingletonNodeLossRecovery RecoveryOn => new() { Enabled = true, TimeoutSeconds = 60 };

    private static V1Node LostNode(DateTime since) => new()
    {
        ApiVersion = "v1",
        Kind = "Node",
        Metadata = new V1ObjectMeta { Name = "node-a" },
        Spec = new V1NodeSpec { Taints = [new V1Taint { Key = "node.kubernetes.io/unreachable", Effect = "NoExecute", TimeAdded = since }] },
        Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Type = "Ready", Status = "Unknown", LastTransitionTime = since }] },
    };

    /// <summary>
    /// A recreated Singleton (stored, as the API server has it) and the pod its deleted predecessor
    /// left terminating on the lost node an hour ago.
    /// </summary>
    private static (Harness Harness, V1Singleton Singleton) Recreated()
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        var now = h.Clock.GetUtcNow().UtcDateTime;
        var s = Scenarios.Singleton(x => x.Spec.NodeLossRecovery = RecoveryOn);
        client.Put(s);

        var pod = Scenarios.OwnedPod(Scenarios.Singleton(x => x.Metadata.Uid = OldUid), ready: false);
        pod.Metadata.Uid = "old-pod-uid";
        pod.Metadata.CreationTimestamp = now.AddDays(-3);
        pod.Metadata.DeletionTimestamp = now.AddHours(-1);
        pod.Metadata.DeletionGracePeriodSeconds = 30;
        client.Put(pod);
        client.Put(LostNode(now.AddDays(-1)));
        return (h, s);
    }

    /// <summary>A Singleton under foreground deletion whose own pod the garbage collector deleted on the lost node.</summary>
    private static (Harness Harness, V1Singleton Singleton) ForegroundDeleting()
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        var now = h.Clock.GetUtcNow().UtcDateTime;
        var s = Scenarios.Singleton(x =>
        {
            x.Spec.NodeLossRecovery = RecoveryOn;
            x.Metadata.DeletionTimestamp = now.AddMinutes(-10);
            x.Metadata.Finalizers = ["foregroundDeletion"];
        });
        client.Put(s);

        var pod = Scenarios.OwnedPod(s, ready: false);
        pod.Metadata.CreationTimestamp = now.AddDays(-3);
        pod.Metadata.DeletionTimestamp = now.AddMinutes(-9);
        pod.Metadata.DeletionGracePeriodSeconds = 30;
        client.Put(pod);
        client.Put(LostNode(now.AddDays(-1)));
        return (h, s);
    }

    private static IEnumerable<HttpCall> Deletes(Harness h) => h.Client.Http.Calls.Where(c => c.Method == HttpMethod.Delete);

    [Fact]
    public async Task A_huge_unreachable_toleration_without_an_eviction_waits_instead_of_failing_the_reconcile()
    {
        // tolerationSeconds has no upper bound in Kubernetes. A pod deleted (by the garbage
        // collector, nine minutes ago) without an eviction and tolerating the taint for "ever"
        // written as a number is treated like an unlimited toleration: the reconcile neither throws
        // (a ReconcileFailed loop) nor force-deletes; it waits.
        var (h, s) = Recreated();
        var pod = h.Client.Stored<V1Pod>(Scenarios.Name, Scenarios.Ns)!;
        pod.Spec.Tolerations = [new V1Toleration { Key = "node.kubernetes.io/unreachable", OperatorProperty = "Exists", Effect = "NoExecute", TolerationSeconds = long.MaxValue }];
        h.Client.Put(pod);

        for (var i = 0; i < 2; i++)
        {
            var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
            result.IsSuccess.Should().BeTrue();
            result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
            h.Clock.Advance(SingletonReconciler.RequeueBlocked);
        }

        Deletes(h).Should().BeEmpty();
        h.Events.Reasons.Should().NotContain("ReconcileFailed");
    }

    [Fact]
    public async Task A_huge_unreachable_toleration_does_not_hold_back_an_evicted_pod()
    {
        // Marked by the taint manager eight minutes ago: Kubernetes has evicted it, so its
        // toleration, however long, is not waited out. The deletion deadline, the loss and the
        // eviction, each plus the timeout, have all passed.
        var (h, s) = Recreated();
        var pod = h.Client.Stored<V1Pod>(Scenarios.Name, Scenarios.Ns)!;
        pod.Spec.Tolerations = [new V1Toleration { Key = "node.kubernetes.io/unreachable", OperatorProperty = "Exists", Effect = "NoExecute", TolerationSeconds = long.MaxValue }];
        pod.Status.Conditions.Add(new V1PodCondition { Type = "DisruptionTarget", Status = "True", Reason = "DeletionByTaintManager", LastTransitionTime = h.Clock.GetUtcNow().UtcDateTime.AddMinutes(-8) });
        h.Client.Put(pod);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        Deletes(h).Should().ContainSingle().Which.Body.Should().Contain("\"gracePeriodSeconds\":0");
        h.Events.Reasons.Should().NotContain("ReconcileFailed");
    }

    [Fact]
    public async Task The_left_behind_pod_is_force_deleted_with_a_precondition_on_its_own_UID()
    {
        var (h, s) = Recreated();

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        var delete = Deletes(h).Should().ContainSingle().Which;
        delete.PathAndQuery.Should().Contain($"/namespaces/{Scenarios.Ns}/pods/{Scenarios.Name}");
        delete.Body.Should().Contain("\"uid\":\"old-pod-uid\"").And.Contain("\"gracePeriodSeconds\":0");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Events.Published.Should().ContainSingle(e => e.Reason == "NodeLost").Which.Message
            .Should().Contain(OldUid).And.Contain("this Singleton's pod is created on another node");
        h.Client.Calls.Should().Contain("List V1Singleton", "the owner is checked against the API server before the force delete");
    }

    [Fact]
    public async Task With_recovery_off_the_status_reports_NodeLost_instead_of_PodTerminating()
    {
        var (h, s) = Recreated();
        s.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false };

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Deletes(h).Should().BeEmpty();
        var ready = h.Client.StatusWrites.Should().ContainSingle().Which.Status!.Conditions.Single(c => c.Type == SingletonConstants.Conditions.Ready);
        ready.Reason.Should().Be("NodeLost");
        ready.Message.Should().Contain("node-a").And.Contain(OldUid);
    }

    [Fact]
    public async Task No_force_delete_when_a_live_Singleton_has_the_pods_owner_UID()
    {
        // The copy the decision came from is out of date: the Singleton the pod belongs to is the
        // one the API server has (a stale reconcile of a Singleton that was replaced since).
        var (h, s) = Recreated();
        h.Client.Put(Scenarios.Singleton(x => x.Metadata.Uid = OldUid));

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Deletes(h).Should().BeEmpty();
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Events.Reasons.Should().NotContain("NodeLost");
    }

    [Fact]
    public async Task No_force_delete_when_this_Singleton_is_no_longer_the_live_one()
    {
        var (h, s) = Recreated();
        h.Client.Remove<V1Singleton>(Scenarios.Name, Scenarios.Ns);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Deletes(h).Should().BeEmpty();
    }

    [Fact]
    public async Task A_foreign_terminating_pod_on_the_lost_node_is_reported_and_never_deleted()
    {
        var (h, s) = Recreated();
        var pod = h.Client.Stored<V1Pod>(Scenarios.Name, Scenarios.Ns)!;
        pod.Metadata.OwnerReferences = null;
        h.Client.Put(pod);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        Deletes(h).Should().BeEmpty();
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Should().ContainSingle().Which.Status!.Conditions
            .Should().Contain(c => c.Type == SingletonConstants.Conditions.Ready && c.Reason == "NodeLost" && c.Message!.Contains("not this Singleton's pod"));
    }

    [Fact]
    public async Task A_Singleton_under_foreground_deletion_force_deletes_its_own_pod_without_beating_the_heartbeat()
    {
        var (h, s) = ForegroundDeleting();
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var beat = h.Heartbeat.LastBeat;

        await h.Controller.ReconcileDeletingAsync(s, TestContext.Current.CancellationToken);

        Deletes(h).Should().ContainSingle().Which.Body.Should().Contain("\"uid\":\"pod-uid-1\"").And.Contain("\"gracePeriodSeconds\":0");
        h.Events.Published.Should().ContainSingle(e => e.Reason == "NodeLost").Which.Message.Should().Contain("the Singleton's deletion can finish");
        h.Client.Calls.Should().NotContain("List V1Pod", "a deleting Singleton creates nothing, so who uses its claims does not matter");
        h.Heartbeat.LastBeat.Should().Be(beat);
    }

    [Fact]
    public async Task A_Singleton_under_foreground_deletion_without_recovery_reports_NodeLost()
    {
        var (h, s) = ForegroundDeleting();
        s.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false };

        var result = await h.Controller.ReconcileDeletingAsync(s, TestContext.Current.CancellationToken);

        Deletes(h).Should().BeEmpty();
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Terminating);
        status.Conditions.Should().Contain(c => c.Type == SingletonConstants.Conditions.Ready && c.Reason == "NodeLost");
    }

    // ---- The sweep -----------------------------------------------------------------------------------

    private static ForegroundDeletionRecovery Sweeper(Harness h, IServiceProvider? leadership = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<IEntityController<V1Singleton>>(_ => h.Controller);
        if (leadership?.GetService<k8s.LeaderElection.LeaderElector>() is { } elector)
        {
            services.AddSingleton(elector);
        }

        return new ForegroundDeletionRecovery(h.Client, services.BuildServiceProvider(), h.Clock, NullLogger<ForegroundDeletionRecovery>.Instance);
    }

    [Fact]
    public async Task The_sweep_recovers_a_Singleton_under_foreground_deletion_and_skips_the_others()
    {
        var (h, _) = ForegroundDeleting();
        var now = h.Clock.GetUtcNow().UtcDateTime;
        // Background and orphan deletion, and a live Singleton: none is reconciled by the sweep.
        foreach (var (name, finalizers, deleting) in new[] { ("bg", (string[]?)null, true), ("orphaned", ["orphan"], true), ("live", null, false) })
        {
            h.Client.Put(Scenarios.Singleton(x =>
            {
                x.Metadata.Name = name;
                x.Metadata.Uid = $"uid-{name}";
                x.Metadata.Finalizers = finalizers;
                x.Metadata.DeletionTimestamp = deleting ? now : null;
            }));
        }

        var next = await Sweeper(h).SweepAsync(TestContext.Current.CancellationToken);

        Deletes(h).Should().ContainSingle().Which.Body.Should().Contain("\"uid\":\"pod-uid-1\"");
        next.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.Calls.Where(c => c == "Get V1Pod").Should().ContainSingle("only the foreground-deleting Singleton is reconciled");
    }

    [Fact]
    public async Task Between_lists_the_sweep_only_rereads_the_Singletons_it_found()
    {
        var (h, s) = ForegroundDeleting();
        s.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false };
        h.Client.Put(s);
        var sweeper = Sweeper(h);

        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);
        h.Clock.Advance(ForegroundDeletionRecovery.Interval);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);

        h.Client.Calls.Count(c => c == "List V1Singleton").Should().Be(1);
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1);

        // Gone (or recreated): dropped, and not looked at again until the next list.
        h.Client.Remove<V1Singleton>(Scenarios.Name, Scenarios.Ns);
        h.Clock.Advance(ForegroundDeletionRecovery.Interval);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Clock.Advance(ForegroundDeletionRecovery.Interval);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(2);

        h.Clock.Advance(ForegroundDeletionRecovery.ListEvery);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.Calls.Count(c => c == "List V1Singleton").Should().Be(2);
    }

    [Fact]
    public async Task A_standby_does_not_sweep()
    {
        var (h, _) = ForegroundDeleting();

        var next = await Sweeper(h, Leadership.Standby()).SweepAsync(TestContext.Current.CancellationToken);

        next.Should().Be(ForegroundDeletionRecovery.Interval);
        h.Client.Calls.Should().BeEmpty();
    }

    /// <summary>Live Singletons in namespaces sorted before the test's own, enough to fill pages.</summary>
    private static void PutLiveSingletons(Harness h, int count)
    {
        for (var i = 0; i < count; i++)
        {
            h.Client.Put(Scenarios.Singleton(x =>
            {
                x.Metadata.NamespaceProperty = $"aa-{i:D4}";
                x.Metadata.Uid = $"uid-live-{i}";
            }));
        }
    }

    [Fact]
    public async Task The_sweep_lists_the_Singletons_in_pages()
    {
        var (h, _) = ForegroundDeleting();
        // The foreground-deleting one ("apps") sorts after these, so it is only on the second page.
        PutLiveSingletons(h, ForegroundDeletionRecovery.ListPageSize + 10);

        await Sweeper(h).SweepAsync(TestContext.Current.CancellationToken);

        h.Client.SingletonListPages.Should().Equal(
            (null, ForegroundDeletionRecovery.ListPageSize),
            (ForegroundDeletionRecovery.ListPageSize.ToString(System.Globalization.CultureInfo.InvariantCulture), ForegroundDeletionRecovery.ListPageSize));
        Deletes(h).Should().ContainSingle().Which.Body.Should().Contain("\"uid\":\"pod-uid-1\"");
    }

    [Fact]
    public async Task A_failed_page_keeps_the_known_Singletons_and_the_list_is_retried()
    {
        var (h, s) = ForegroundDeleting();
        s.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false };
        h.Client.Put(s);
        PutLiveSingletons(h, ForegroundDeletionRecovery.ListPageSize + 10);
        var sweeper = Sweeper(h);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.Calls.Count(c => c == "Get V1Pod").Should().Be(1);

        // The second page fails: the first page alone (no Singleton being deleted) must not be taken
        // as "none is being deleted".
        h.Client.Http.Respond = c => c.PathAndQuery.Contains("/singletons", StringComparison.Ordinal) && c.PathAndQuery.Contains("continue=", StringComparison.Ordinal)
            ? (System.Net.HttpStatusCode.InternalServerError, Api.StatusBody(System.Net.HttpStatusCode.InternalServerError, "etcd unavailable"))
            : null;
        h.Clock.Advance(ForegroundDeletionRecovery.ListEvery);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);

        h.Client.SingletonListPages.Should().HaveCount(4);
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1, "the known one is read again instead");
        h.Client.Calls.Count(c => c == "Get V1Pod").Should().Be(2, "and still reconciled");

        // The list is tried again on the next pass, not ListEvery later, and the Singleton is still known.
        h.Client.Http.Respond = _ => null;
        h.Clock.Advance(ForegroundDeletionRecovery.Interval);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.SingletonListPages.Should().HaveCount(6);
        h.Client.Calls.Count(c => c == "Get V1Pod").Should().Be(3);
    }

    [Fact]
    public async Task A_failed_first_list_is_retried_on_the_next_pass()
    {
        var (h, _) = ForegroundDeleting();
        h.Client.Fail("List V1Singleton", System.Net.HttpStatusCode.ServiceUnavailable, times: 1);
        var sweeper = Sweeper(h);

        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);
        Deletes(h).Should().BeEmpty();

        h.Clock.Advance(ForegroundDeletionRecovery.Interval);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        Deletes(h).Should().ContainSingle();
    }

    [Fact]
    public async Task A_reported_Singleton_is_reconciled_at_once_without_waiting_for_the_list()
    {
        var (h, _) = ForegroundDeleting();
        var deleting = h.Client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!;
        // At the first list it is still live.
        h.Client.Put(Scenarios.Singleton(x => x.Spec.NodeLossRecovery = RecoveryOn));
        var sweeper = Sweeper(h);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);
        Deletes(h).Should().BeEmpty();

        // Deleted with foreground propagation a few seconds later; the pod watch reports it.
        h.Client.Put(deleting);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        sweeper.Notify(deleting);
        sweeper.PendingSignals.Should().Be(1);
        var next = await sweeper.SweepAsync(TestContext.Current.CancellationToken);

        Deletes(h).Should().ContainSingle().Which.Body.Should().Contain("\"uid\":\"pod-uid-1\"");
        h.Client.Calls.Count(c => c == "List V1Singleton").Should().Be(1, "a report is acted on without a list");
        next.Should().Be(SingletonReconciler.RequeueFast, "it asked to be looked at again soon after the delete");

        // More events for a Singleton already known (every pod change) do not reconcile it again early.
        sweeper.Notify(deleting);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(SingletonReconciler.RequeueFast - TimeSpan.FromSeconds(1));
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1);
        Deletes(h).Should().ContainSingle();
    }

    [Fact]
    public async Task A_report_is_read_again_before_anything_is_done()
    {
        var (h, s) = ForegroundDeleting();
        var sweeper = Sweeper(h);
        h.Client.Remove<V1Singleton>(Scenarios.Name, Scenarios.Ns);
        h.Client.Put(Scenarios.Singleton(x => x.Spec.NodeLossRecovery = RecoveryOn));
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);

        // A stale event: the Singleton is no longer being deleted.
        sweeper.Notify(s);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);

        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1);
        Deletes(h).Should().BeEmpty();
        h.Client.StatusWrites.Should().BeEmpty();
    }

    [Fact]
    public void Only_a_Singleton_under_foreground_deletion_is_reported()
    {
        var (h, _) = ForegroundDeleting();
        var sweeper = Sweeper(h);
        var now = h.Clock.GetUtcNow().UtcDateTime;

        sweeper.Notify(Scenarios.Singleton());
        sweeper.Notify(Scenarios.Singleton(x => x.Metadata.DeletionTimestamp = now));
        sweeper.Notify(Scenarios.Singleton(x => { x.Metadata.DeletionTimestamp = now; x.Metadata.Finalizers = ["orphan"]; }));

        sweeper.PendingSignals.Should().Be(0);
    }

    [Fact]
    public async Task A_standby_drops_reports()
    {
        var (h, s) = ForegroundDeleting();
        var sweeper = Sweeper(h, Leadership.Standby());
        sweeper.Notify(s);

        await sweeper.SweepAsync(TestContext.Current.CancellationToken);

        sweeper.PendingSignals.Should().Be(0);
        h.Client.Calls.Should().BeEmpty();
        h.Client.Http.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_report_wakes_the_loop()
    {
        var (h, s) = ForegroundDeleting();
        var services = new ServiceCollection().BuildServiceProvider();
        // The real clock, so only the report can end an hour's wait within the test.
        var sweeper = new ForegroundDeletionRecovery(h.Client, services, TimeProvider.System, NullLogger<ForegroundDeletionRecovery>.Instance);
        var wait = sweeper.WaitAsync(TimeSpan.FromHours(1), TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        wait.IsCompleted.Should().BeFalse();

        sweeper.Notify(s);

        await wait.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        sweeper.PendingSignals.Should().Be(1, "the pass takes the report, not the wait");
    }

    [Fact]
    public async Task A_wall_clock_step_back_does_not_postpone_the_known_Singletons()
    {
        var (h, s) = ForegroundDeleting();
        s.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false };
        h.Client.Put(s);
        var sweeper = Sweeper(h);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);

        // The node's clock is corrected an hour back (NTP step, VM resume); the monotonic clock is not.
        h.Clock.StepWallClock(TimeSpan.FromHours(-1));
        h.Clock.Advance(ForegroundDeletionRecovery.Interval);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);
        h.Client.Calls.Count(c => c == "Get V1Pod").Should().Be(2, "the known one is still reconciled within Interval");

        // And the list still comes ListEvery after the last one.
        h.Clock.Advance(ForegroundDeletionRecovery.ListEvery - ForegroundDeletionRecovery.Interval);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.Calls.Count(c => c == "List V1Singleton").Should().Be(2);
    }

    [Fact]
    public async Task A_report_whose_read_fails_is_kept_and_reconciled_at_the_due_pass()
    {
        var (h, _) = ForegroundDeleting();
        var deleting = h.Client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!;
        h.Client.Put(Scenarios.Singleton(x => x.Spec.NodeLossRecovery = RecoveryOn));
        var sweeper = Sweeper(h);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);

        h.Client.Put(deleting);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        sweeper.Notify(deleting);
        h.Client.Fail("Get V1Singleton", System.Net.HttpStatusCode.ServiceUnavailable, times: 1);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        Deletes(h).Should().BeEmpty();

        // The due pass is not due for a list, so only a Singleton it kept can be reconciled.
        h.Clock.Advance(ForegroundDeletionRecovery.Interval - TimeSpan.FromSeconds(5));
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.Calls.Count(c => c == "List V1Singleton").Should().Be(1);
        Deletes(h).Should().ContainSingle().Which.Body.Should().Contain("\"uid\":\"pod-uid-1\"");
    }

    [Fact]
    public async Task A_report_with_a_new_UID_for_a_known_name_is_read_at_once()
    {
        var (h, s) = ForegroundDeleting();
        s.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false };
        h.Client.Put(s);
        var sweeper = Sweeper(h);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);

        // Deleted, recreated under the same name and foreground-deleted again before the next pass.
        var recreated = h.Client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!;
        recreated.Metadata.Uid = "uid-recreated";
        h.Client.Put(recreated);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        sweeper.Notify(recreated);
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);

        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1, "a new UID is a new Singleton, read before the due pass");
        h.Client.Calls.Count(c => c == "Get V1Pod").Should().Be(2);

        // Its UID is now the known one, so its next events do not read it again.
        sweeper.Notify(recreated);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1);
    }

    [Fact]
    public async Task A_woken_pass_does_not_postpone_the_due_pass()
    {
        var (h, s) = ForegroundDeleting();
        s.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = false };
        h.Client.Put(s);
        var sweeper = Sweeper(h);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(ForegroundDeletionRecovery.Interval);

        // A second Singleton is reported 20s later and asks for a full Interval; the first one's pass stays 10s away.
        var other = Scenarios.Singleton(x =>
        {
            x.Metadata.Name = "other";
            x.Metadata.Uid = "uid-other";
            x.Metadata.DeletionTimestamp = h.Clock.GetUtcNow().UtcDateTime;
            x.Metadata.Finalizers = ["foregroundDeletion"];
        });
        h.Client.Put(other);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        sweeper.Notify(other);
        (await sweeper.SweepAsync(TestContext.Current.CancellationToken)).Should().Be(TimeSpan.FromSeconds(10));

        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await sweeper.SweepAsync(TestContext.Current.CancellationToken);
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(3, "the due pass reads both known ones");
    }

    [Fact]
    public async Task The_sweep_finds_the_controller_KubeOps_registers()
    {
        // The sweep resolves the controller the way KubeOps registers it; this pins that shape.
        var client = new FakeKubernetesClient();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Scenarios.Clock());
        services.AddSingleton(NodeLossRecoveryPolicy.Default);
        services.AddSingleton<ReconcileHeartbeat>();
        services.AddSingleton<OperatorMetrics>();
        services.AddSingleton<FailureHolds>();
        services
            .AddKubernetesOperator(settings =>
            {
                settings.Name = "singleton-operator";
                settings.LeaderElectionType = LeaderElectionType.None;
                settings.EnableMetrics = false;
            })
            .AddController<SingletonController, V1Singleton>();
        services.AddSingleton<IKubernetesClient>(client);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IEntityController<V1Singleton>>().Should().BeOfType<SingletonController>();
    }
}
