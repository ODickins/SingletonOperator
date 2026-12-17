using System.Net;
using FluentAssertions;
using k8s;
using k8s.Models;
using KubeOps.Abstractions.Events;
using SingletonOperator.Controllers;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// WriteStatusAsync: a 409 re-reads the Singleton and recomputes the status from the fresh copy, so
/// counters such as restartCount are neither lost nor applied twice. The scenario is a restart:
/// the previous pod is gone, so the reconcile creates a replacement and records restartCount + 1.
/// A transient failure is resent after a short wait, and the counts are keyed by pod UID
/// (status.podUID, status.lastFailedPodUID), so a write that landed although it failed is not
/// counted twice and a restart whose write was lost is counted on the next reconcile. A pod's failure
/// is recorded before the pod is deleted, so the back-off survives a lost answer to the delete.
/// </summary>
public sealed class WriteStatusTests
{
    private static V1Singleton Restarting(string resourceVersion = "100", int restartCount = 1, string? podUid = null) => Scenarios.Singleton(s =>
    {
        s.Metadata.ResourceVersion = resourceVersion;
        s.Status = new V1SingletonStatus
        {
            Phase = SingletonConstants.Phases.Restarting,
            PodName = Scenarios.Name,
            PodUid = podUid,
            RestartCount = restartCount,
            ObservedGeneration = 3,
        };
    });

    private static Harness Arrange(out V1Singleton stale)
    {
        var client = new FakeKubernetesClient();
        stale = Restarting();
        client.Put(Restarting());
        return Scenarios.Controller(client);
    }

    [Fact]
    public async Task A_written_status_counts_the_restart_once()
    {
        var h = Arrange(out var s);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.Calls.Should().Contain("Create V1Pod");
        h.Client.StatusWrites.Should().ContainSingle().Which.Status!.RestartCount.Should().Be(2);
    }

    [Fact]
    public async Task Conflict_rereads_and_recomputes_from_the_fresh_copy()
    {
        var h = Arrange(out var s);
        // Someone else wrote meanwhile: the stored copy is newer and already counts more restarts.
        h.Client.Put(Restarting(resourceVersion: "101", restartCount: 4));
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Conflict, times: 1);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.StatusWrites.Select(w => (w.ResourceVersion, w.Status!.RestartCount)).Should().Equal(
            ("100", 2),
            // From the fresh copy (4 + 1), not from the stale one (1 + 1) and not from the first attempt (2 + 1).
            ("101", 5));
        h.Client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!.Status.RestartCount.Should().Be(5);
    }

    [Fact]
    public async Task Gives_up_after_three_conflicts_without_failing_the_reconcile()
    {
        var h = Arrange(out var s);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Conflict);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        // The pod was created; the next reconcile recomputes status from the world.
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.StatusWrites.Should().HaveCount(3);
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(2);
        h.Events.Reasons.Should().NotContain("ReconcileFailed");
    }

    [Fact]
    public async Task Conflict_with_the_Singleton_gone_stops()
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Conflict);

        var result = await h.ReconcileAsync(Restarting(), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        client.StatusWrites.Should().ContainSingle();
        client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1);
    }

    [Fact]
    public async Task Conflict_with_a_recreated_Singleton_stops_and_never_writes_to_the_new_one()
    {
        var h = Arrange(out var s);
        var recreated = Restarting(resourceVersion: "500");
        recreated.Metadata.Uid = "another-uid";
        h.Client.Put(recreated);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Conflict);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.StatusWrites.Should().ContainSingle().Which.ResourceVersion.Should().Be("100");
    }

    /// <summary>
    /// The gauges are set from the computed status before it is written. A Singleton found gone (or
    /// replaced) on the re-read after a 409 must not stay counted: DeletedAsync may already have run.
    /// </summary>
    [Fact]
    public async Task A_Singleton_found_gone_after_a_conflict_is_not_left_in_the_metrics()
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Conflict);

        await h.ReconcileAsync(Restarting(), TestContext.Current.CancellationToken);

        h.Metrics.PhaseCounts().Should().BeEmpty();
    }

    [Fact]
    public async Task A_Singleton_found_recreated_after_a_conflict_is_not_left_in_the_metrics()
    {
        var h = Arrange(out var s);
        var recreated = Restarting(resourceVersion: "500");
        recreated.Metadata.Uid = "another-uid";
        h.Client.Put(recreated);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Conflict);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Metrics.PhaseCounts().Should().BeEmpty();
    }

    [Fact]
    public async Task Not_found_on_the_status_write_is_ignored()
    {
        var h = Arrange(out var s);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.NotFound);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.StatusWrites.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unchanged_status_is_not_written()
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        var s = Scenarios.Singleton();
        client.Put(Scenarios.OwnedPod(s));
        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);
        var stored = client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!;
        client.StatusWrites.Should().ContainSingle();

        var result = await h.ReconcileAsync(KubernetesJson.Deserialize<V1Singleton>(KubernetesJson.Serialize(stored)), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueSteady);
        client.StatusWrites.Should().ContainSingle();
    }

    public static readonly TheoryData<string> TransientFailures = ["500", "503", "429", "timeout", "network"];

    private static Func<Exception> Transient(string kind) => kind switch
    {
        "timeout" => () => new TimeoutException("injected"),
        "network" => () => new HttpRequestException("injected"),
        _ => () => Api.Error(int.Parse(kind, System.Globalization.CultureInfo.InvariantCulture)),
    };

    /// <summary>
    /// A status write that fails transiently (5xx, 429, timeout, network) is resent after a short
    /// wait, so the restart the pod create stood for is still counted in the same reconcile.
    /// </summary>
    [Theory]
    [MemberData(nameof(TransientFailures))]
    public async Task A_transient_status_write_failure_is_retried_and_the_restart_is_counted(string failure)
    {
        var h = Arrange(out var s);
        h.Client.Fail("UpdateStatus V1Singleton", Transient(failure), times: 1);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.Calls.Count(c => c == "Create V1Pod").Should().Be(1);
        h.Client.StatusWrites.Select(w => w.Status!.RestartCount).Should().Equal(2, 2);
        var stored = h.Client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!.Status;
        stored.RestartCount.Should().Be(2);
        stored.PodUid.Should().Be(h.Client.Stored<V1Pod>(Scenarios.Name, Scenarios.Ns)!.Metadata.Uid).And.NotBeNull();
        h.Clock.Delays.Should().Equal(SingletonController.StatusWriteRetryDelays[0]);
        h.Events.Reasons.Should().NotContain("ReconcileFailed");
    }

    [Fact]
    public async Task A_status_write_that_keeps_failing_is_given_up_after_the_retries()
    {
        var h = Arrange(out var s);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        // Bounded: about two seconds of waiting, then the catch-all retries the reconcile later.
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Should().HaveCount(1 + SingletonController.StatusWriteRetryDelays.Length);
        h.Clock.Delays.Should().Equal(SingletonController.StatusWriteRetryDelays);
        h.Events.Reasons.Should().NotContain("ReconcileFailed");
    }

    [Fact]
    public async Task Refused_status_writes_are_not_retried()
    {
        var h = Arrange(out var s);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Forbidden);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Should().ContainSingle();
        h.Clock.Delays.Should().BeEmpty();
    }

    /// <summary>
    /// The write reached the API server but its response did not. The resend carries the old
    /// resourceVersion, so it gets a 409; the status is recomputed from the stored copy, which
    /// already names the new pod, so the restart is not counted again.
    /// </summary>
    [Fact]
    public async Task A_write_that_landed_but_timed_out_is_not_counted_twice()
    {
        var h = Arrange(out var s);
        h.Client.CheckResourceVersions = true;
        h.Client.FailAfterCommit("UpdateStatus V1Singleton", () => new TimeoutException("injected"), times: 1);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.StatusWrites.Select(w => (w.ResourceVersion, w.Status!.RestartCount)).Should().Equal(("100", 2), ("100", 2));
        h.Client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1);
        var stored = h.Client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!;
        stored.ResourceVersion().Should().Be("101");
        stored.Status.RestartCount.Should().Be(2);
    }

    [Fact]
    public async Task A_restart_whose_status_write_was_lost_is_counted_on_the_next_reconcile()
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        client.Put(Restarting(podUid: "pod-uid-0"));
        client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable, times: 1 + SingletonController.StatusWriteRetryDelays.Length);

        var first = await h.ReconcileAsync(Restarting(podUid: "pod-uid-0"), TestContext.Current.CancellationToken);
        first.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        Reread(client).Status.RestartCount.Should().Be(1);
        var pod = client.Stored<V1Pod>(Scenarios.Name, Scenarios.Ns)!;

        // Later: the replacement is ours, but status names the pod before it.
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await h.ReconcileAsync(Reread(client), TestContext.Current.CancellationToken);

        var repaired = Reread(client).Status;
        repaired.RestartCount.Should().Be(2);
        repaired.PodUid.Should().Be(pod.Metadata.Uid);
        repaired.LastRestartTime.Should().Be(pod.Metadata.CreationTimestamp, "the restart happened when the pod was created, not when it was noticed");
        client.Calls.Count(c => c == "Create V1Pod").Should().Be(1);
        second.RequeueAfter.Should().Be(SingletonReconciler.RequeueSteady);

        var writes = client.StatusWrites.Count;
        await h.ReconcileAsync(Reread(client), TestContext.Current.CancellationToken);
        client.StatusWrites.Should().HaveCount(writes, "the repaired restart is counted once");
        Reread(client).Status.RestartCount.Should().Be(2);
    }

    [Fact]
    public async Task A_pod_status_has_no_UID_for_is_adopted_without_counting_a_restart()
    {
        // Status names the pod but no UID (a create whose response named none): adopted, not counted.
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        var s = Restarting(restartCount: 3);
        client.Put(s);
        client.Put(Scenarios.OwnedPod(s));

        await h.ReconcileAsync(Restarting(restartCount: 3), TestContext.Current.CancellationToken);

        var status = Reread(client).Status;
        status.RestartCount.Should().Be(3);
        status.PodUid.Should().Be("pod-uid-1");
    }

    [Fact]
    public async Task Cancellation_while_waiting_to_retry_is_passed_on()
    {
        var h = Arrange(out var s);
        using var cts = new CancellationTokenSource();
        h.Client.Fail("UpdateStatus V1Singleton", () =>
        {
            // Leadership lost while the API server is struggling.
            cts.Cancel();
            return Api.Error(HttpStatusCode.ServiceUnavailable);
        });

        var act = () => h.ReconcileAsync(s, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        h.Client.StatusWrites.Should().ContainSingle();
    }

    // ---- The failure streak: recorded before the failed pod is deleted --------------------------

    /// <summary>A Singleton whose pod has failed twice in a row, quickly, under its current spec.</summary>
    private static V1Singleton Streaking(string podUid = "pod-uid-1") => Scenarios.Singleton(s => s.Status = new V1SingletonStatus
    {
        Phase = SingletonConstants.Phases.Running,
        PodName = Scenarios.Name,
        PodUid = podUid,
        RestartCount = 2,
        ConsecutiveFailures = 2,
        BackoffTemplateHash = PodBuilder.TemplateHash(s),
        ObservedGeneration = 3,
    });

    /// <param name="endedAgo">How long before the test clock's start the pod's container exited (negative: a node clock ahead of the operator's).</param>
    /// <param name="podUid">The failed pod's UID.</param>
    private static Harness ArrangeFailedPod(TimeSpan endedAgo = default, string podUid = "pod-uid-1")
    {
        var client = new FakeKubernetesClient();
        var s = Streaking(podUid);
        client.Put(s);
        var pod = Scenarios.OwnedPod(s, "Failed", ready: false);
        pod.Metadata.Uid = podUid;
        // Ran for 5 s by the node's clock, so the failure continues the streak.
        var finishedAt = Scenarios.Clock().GetUtcNow().UtcDateTime - endedAgo;
        pod.Status.StartTime = finishedAt.AddSeconds(-5);
        pod.Status.ContainerStatuses =
        [
            new V1ContainerStatus
            {
                Name = pod.Spec.Containers[0].Name,
                Image = pod.Spec.Containers[0].Image,
                ImageID = string.Empty,
                Ready = false,
                RestartCount = 0,
                State = new V1ContainerState { Terminated = new V1ContainerStateTerminated { ExitCode = 1, FinishedAt = finishedAt } },
            },
        ];
        client.Put(pod);
        return Scenarios.Controller(client);
    }

    private static bool IsPodDelete(HttpCall c) => c.Method == HttpMethod.Delete && c.PathAndQuery.Contains("/pods/", StringComparison.Ordinal);

    [Fact]
    public async Task The_failure_is_recorded_before_the_failed_pod_is_deleted()
    {
        var h = ArrangeFailedPod();
        V1SingletonStatus? atDelete = null;
        h.Client.Http.Respond = c =>
        {
            if (IsPodDelete(c))
            {
                atDelete = KubernetesJson.Deserialize<V1SingletonStatus>(KubernetesJson.Serialize(Reread(h.Client).Status));
            }

            return null;
        };

        var result = await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        atDelete.Should().NotBeNull();
        atDelete!.ConsecutiveFailures.Should().Be(3);
        atDelete.LastFailedPodUid.Should().Be("pod-uid-1");
        atDelete.BackoffUntil.Should().Be(h.Clock.GetUtcNow().UtcDateTime.AddSeconds(20));
        h.Client.StatusWrites.Should().ContainSingle();
        h.Events.Reasons.Should().ContainSingle(r => r == "BackOff");
    }

    /// <summary>
    /// The scenario of the review: the failed pod was deleted, but the API server's answer was lost.
    /// The failure is already in status, so the next reconcile waits out the back-off rather than
    /// replacing the pod at once.
    /// </summary>
    [Fact]
    public async Task A_delete_that_landed_but_failed_keeps_the_back_off()
    {
        var h = ArrangeFailedPod();
        h.Client.Http.Respond = c =>
        {
            if (!IsPodDelete(c))
            {
                return null;
            }

            h.Client.Remove<V1Pod>(Scenarios.Name, Scenarios.Ns);
            return (HttpStatusCode.GatewayTimeout, Api.StatusBody(HttpStatusCode.GatewayTimeout, "injected"));
        };

        var first = await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);
        first.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.Http.Respond = _ => null;

        var second = await h.ReconcileAsync(Reread(h.Client), TestContext.Current.CancellationToken);

        second.RequeueAfter.Should().Be(TimeSpan.FromSeconds(20));
        h.Client.Calls.Should().NotContain("Create V1Pod");
        Reread(h.Client).Status.ConsecutiveFailures.Should().Be(3);
    }

    [Fact]
    public async Task A_delete_retried_on_a_later_reconcile_does_not_count_the_failure_twice()
    {
        var h = ArrangeFailedPod();
        h.Client.Http.Fail(HttpMethod.Delete, "/pods/", HttpStatusCode.InternalServerError);

        var first = await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);
        first.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        Reread(h.Client).Status.ConsecutiveFailures.Should().Be(3);
        h.Events.Reasons.Should().NotContain("BackOff");

        h.Client.Http.Respond = _ => null;
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        var second = await h.ReconcileAsync(Reread(h.Client), TestContext.Current.CancellationToken);

        second.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(2);
        var status = Reread(h.Client).Status;
        status.ConsecutiveFailures.Should().Be(3);
        // The back-off still runs from when the failure was recorded.
        status.BackoffUntil.Should().Be(h.Clock.GetUtcNow().UtcDateTime.AddSeconds(-30 + 20));
        h.Client.StatusWrites.Should().ContainSingle();
        h.Events.Reasons.Should().ContainSingle(r => r == "BackOff");
    }

    [Fact]
    public async Task A_recorded_failure_that_timed_out_is_not_counted_twice()
    {
        var h = ArrangeFailedPod();
        h.Client.CheckResourceVersions = true;
        h.Client.FailAfterCommit("UpdateStatus V1Singleton", () => new TimeoutException("injected"), times: 1);

        var result = await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.StatusWrites.Select(w => w.Status!.ConsecutiveFailures).Should().Equal(3, 3);
        Reread(h.Client).Status.ConsecutiveFailures.Should().Be(3);
        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(1);
    }

    /// <summary>
    /// The third failure in a row earns a 20 s back-off. While the failure cannot be recorded, the
    /// failed pod is kept for those 20 s, counted from when it ended (deleting it would lose the
    /// failure), and the hold is published once. Then it is deleted anyway: keeping a dead pod any
    /// longer than the back-off it stands in for would only keep the Singleton down.
    /// </summary>
    [Fact]
    public async Task While_the_failure_cannot_be_recorded_the_failed_pod_is_kept_only_for_the_back_off_it_earns()
    {
        const string podUid = "pod-uid-held";
        var h = ArrangeFailedPod(podUid: podUid);
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);
        var ct = TestContext.Current.CancellationToken;

        var first = await h.ReconcileAsync(Streaking(podUid), ct);

        first.RequeueAfter.Should().Be(TimeSpan.FromSeconds(20));
        h.Client.Http.Calls.Should().NotContain(c => IsPodDelete(c));
        h.Client.StatusWrites.Should().HaveCount(1 + SingletonController.StatusWriteRetryDelays.Length);
        h.Events.Published.Should().ContainSingle(e => e.Reason == "FailureNotRecorded")
            .Which.Should().Match<(string Reason, string Message, EventType Type)>(e => e.Type == EventType.Warning && e.Message.Contains("kept for up to 20s", StringComparison.Ordinal));

        h.Clock.Advance(TimeSpan.FromSeconds(12));
        var second = await h.ReconcileAsync(Streaking(podUid), ct);

        second.RequeueAfter.Should().Be(TimeSpan.FromSeconds(8));
        h.Client.Http.Calls.Should().NotContain(c => IsPodDelete(c));
        h.Events.Reasons.Count(r => r == "FailureNotRecorded").Should().Be(1, "the hold is published when it starts, not on every retry");

        h.Clock.Advance(TimeSpan.FromSeconds(8));
        var third = await h.ReconcileAsync(Streaking(podUid), ct);

        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(1);
        h.Events.Published.Where(e => e.Reason == "FailureNotRecorded").Should().HaveCount(2)
            .And.Contain(e => e.Type == EventType.Warning && e.Message.Contains("replaced anyway", StringComparison.Ordinal));
        // The status write after the delete fails too, so the catch-all retries the reconcile.
        third.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
    }

    /// <summary>
    /// A node clock an hour ahead of the operator's: by the kubelet's timestamps the pod "just
    /// ended" on every pass. The operator's own record of when it started holding the pod still ends
    /// the hold after the back-off.
    /// </summary>
    [Fact]
    public async Task A_node_clock_ahead_of_the_operator_does_not_stretch_the_hold()
    {
        var h = ArrangeFailedPod(endedAgo: -TimeSpan.FromHours(1));
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);
        var ct = TestContext.Current.CancellationToken;

        var first = await h.ReconcileAsync(Streaking(), ct);
        first.RequeueAfter.Should().Be(TimeSpan.FromSeconds(20));

        h.Clock.Advance(TimeSpan.FromSeconds(12));
        var second = await h.ReconcileAsync(Streaking(), ct);
        second.RequeueAfter.Should().Be(TimeSpan.FromSeconds(8));
        h.Client.Http.Calls.Should().NotContain(c => IsPodDelete(c));

        h.Clock.Advance(TimeSpan.FromSeconds(8));
        await h.ReconcileAsync(Streaking(), ct);

        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(1);
        // Kept until the pod is seen gone, in case the delete has to be retried.
        h.Holds.Count.Should().Be(1);

        h.Client.Remove<V1Pod>(Scenarios.Name, Scenarios.Ns);
        await h.ReconcileAsync(Streaking(), ct);

        h.Holds.Count.Should().Be(0);
    }

    /// <summary>
    /// The hold runs out under a node clock an hour ahead, and the delete that follows fails once.
    /// The next pass still measures the hold from when the operator started it: it deletes at once,
    /// without a fresh hold and without publishing the failure again.
    /// </summary>
    [Fact]
    public async Task A_delete_that_fails_after_the_hold_ran_out_does_not_start_a_new_hold()
    {
        var h = ArrangeFailedPod(endedAgo: -TimeSpan.FromHours(1));
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);
        var deleteFailures = 1;
        h.Client.Http.Respond = c => IsPodDelete(c) && deleteFailures-- > 0
            ? (HttpStatusCode.ServiceUnavailable, Api.StatusBody(HttpStatusCode.ServiceUnavailable, "injected"))
            : null;
        var ct = TestContext.Current.CancellationToken;

        var first = await h.ReconcileAsync(Streaking(), ct);
        first.RequeueAfter.Should().Be(TimeSpan.FromSeconds(20));

        h.Clock.Advance(TimeSpan.FromSeconds(20));
        var second = await h.ReconcileAsync(Streaking(), ct);
        second.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(1);

        h.Clock.Advance(SingletonReconciler.RequeueBlocked);
        await h.ReconcileAsync(Streaking(), ct);

        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(2);
        var events = h.Events.Published.Where(e => e.Reason == "FailureNotRecorded").ToList();
        events.Should().HaveCount(2);
        events.Count(e => e.Message.Contains("kept for up to", StringComparison.Ordinal)).Should().Be(1);
        events.Count(e => e.Message.Contains("is replaced anyway", StringComparison.Ordinal)).Should().Be(1);

        h.Client.Remove<V1Pod>(Scenarios.Name, Scenarios.Ns);
        await h.ReconcileAsync(Streaking(), ct);
        h.Holds.Count.Should().Be(0);
    }

    /// <summary>
    /// The status write keeps conflicting while a pod is held: the hold keeps its start time, so the
    /// next transient failure does not start a fresh hold (or publish it again).
    /// </summary>
    [Fact]
    public async Task A_conflicting_status_write_does_not_restart_the_hold()
    {
        var h = ArrangeFailedPod(endedAgo: -TimeSpan.FromHours(1));
        var writeError = HttpStatusCode.ServiceUnavailable;
        h.Client.Fail("UpdateStatus V1Singleton", () => Api.Error(writeError));
        var ct = TestContext.Current.CancellationToken;

        var first = await h.ReconcileAsync(Streaking(), ct);
        first.RequeueAfter.Should().Be(TimeSpan.FromSeconds(20));

        h.Clock.Advance(TimeSpan.FromSeconds(12));
        writeError = HttpStatusCode.Conflict;
        var conflicted = await h.ReconcileAsync(Streaking(), ct);
        conflicted.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Holds.Count.Should().Be(1);

        writeError = HttpStatusCode.ServiceUnavailable;
        var third = await h.ReconcileAsync(Streaking(), ct);

        third.RequeueAfter.Should().Be(TimeSpan.FromSeconds(8));
        h.Events.Reasons.Count(r => r == "FailureNotRecorded").Should().Be(1);
        h.Client.Http.Calls.Should().NotContain(c => IsPodDelete(c));
    }

    [Fact]
    public async Task A_hold_is_forgotten_when_the_Singleton_is_deleted()
    {
        var h = ArrangeFailedPod();
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);
        await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);
        h.Holds.Count.Should().Be(1);

        await h.Controller.DeletedAsync(Streaking(), TestContext.Current.CancellationToken);

        h.Holds.Count.Should().Be(0);
    }

    /// <summary>
    /// The held pod is removed by hand, so the decision is no longer to delete a failed pod: the hold
    /// is over. If the same Singleton later holds a pod again, that hold starts afresh, with its event.
    /// </summary>
    [Fact]
    public async Task A_hold_is_forgotten_once_the_failed_pod_is_no_longer_being_deleted()
    {
        var h = ArrangeFailedPod();
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);
        await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);
        h.Holds.Count.Should().Be(1);

        h.Client.Remove<V1Pod>(Scenarios.Name, Scenarios.Ns);
        await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);

        h.Holds.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_hold_is_forgotten_when_the_Singleton_is_suspended()
    {
        var h = ArrangeFailedPod();
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);
        await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);
        h.Holds.Count.Should().Be(1);

        var suspended = Streaking();
        suspended.Spec.Suspend = true;
        await h.ReconcileAsync(suspended, TestContext.Current.CancellationToken);

        h.Holds.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_pod_that_ended_longer_ago_than_its_back_off_is_not_kept()
    {
        var h = ArrangeFailedPod(endedAgo: TimeSpan.FromMinutes(1));
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.ServiceUnavailable);

        await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);

        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(1);
        h.Events.Published.Should().ContainSingle(e => e.Reason == "FailureNotRecorded")
            .Which.Message.Should().Contain("replaced anyway");
    }

    /// <summary>The hold, a pure function of the stored status, the pod and the status the write would store.</summary>
    [Theory]
    [InlineData(2, 0, 10)] // the second failure in a row earns 10 s
    [InlineData(3, 0, 20)]
    [InlineData(3, 15, 5)]
    [InlineData(3, 60, 0)]
    [InlineData(1, 0, 0)] // the first failure earns no back-off, so nothing to hold for
    [InlineData(20, 0, 300)] // capped at the back-off maximum
    public void The_hold_never_outlasts_the_back_off(int failures, int endedSecondsAgo, int expectedSeconds)
    {
        var now = Scenarios.Clock().GetUtcNow().UtcDateTime;
        var pod = new V1Pod
        {
            Metadata = new V1ObjectMeta { Uid = "pod-uid-9" },
            Status = new V1PodStatus { Phase = "Failed", ContainerStatuses = [new V1ContainerStatus { Name = "c", Image = "i", ImageID = string.Empty, State = new V1ContainerState { Terminated = new V1ContainerStateTerminated { FinishedAt = now.AddSeconds(-endedSecondsAgo) } } }] },
        };
        var delay = SingletonReconciler.Backoff(failures);
        var intended = new V1SingletonStatus { ConsecutiveFailures = failures, BackoffUntil = delay > TimeSpan.Zero ? now + delay : null };
        SingletonController.FailureHold(new V1SingletonStatus(), pod, intended, now, now).Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void A_failure_already_counted_or_a_pod_with_no_timestamps_is_not_held()
    {
        var now = Scenarios.Clock().GetUtcNow().UtcDateTime;
        var intended = new V1SingletonStatus { BackoffUntil = now.AddSeconds(20) };
        var ended = new V1Pod
        {
            Metadata = new V1ObjectMeta { Uid = "pod-uid-9" },
            Status = new V1PodStatus { Phase = "Failed", ContainerStatuses = [new V1ContainerStatus { Name = "c", Image = "i", ImageID = string.Empty, State = new V1ContainerState { Terminated = new V1ContainerStateTerminated { FinishedAt = now } } }] },
        };

        SingletonController.FailureHold(new V1SingletonStatus { LastFailedPodUid = "pod-uid-9" }, ended, intended, now, now).Should().Be(TimeSpan.Zero);
        SingletonController.FailureHold(null, new V1Pod { Metadata = new V1ObjectMeta { Uid = "pod-uid-9" }, Status = new V1PodStatus { Phase = "Failed" } }, intended, now, now).Should().Be(TimeSpan.Zero);
        // Without an exit time, the creation time bounds it: the pod ended after it was created.
        SingletonController.FailureHold(null, new V1Pod { Metadata = new V1ObjectMeta { Uid = "pod-uid-9", CreationTimestamp = now.AddSeconds(-5) }, Status = new V1PodStatus { Phase = "Failed" } }, intended, now, now).Should().Be(TimeSpan.FromSeconds(15));
    }

    /// <summary>The operator's own hold start bounds the hold whatever the pod's timestamps say.</summary>
    [Theory]
    [InlineData(3600, 0, 20)] // node an hour ahead, first pass: the full back-off
    [InlineData(3600, 12, 8)]
    [InlineData(3600, 20, 0)] // node still "ahead", but the operator has held it for the back-off
    [InlineData(-15, 0, 5)] // clocks agree: the pod's end time still counts
    public void The_hold_is_bounded_by_when_the_operator_started_it(int endedSecondsAhead, int heldSecondsAgo, int expectedSeconds)
    {
        var now = Scenarios.Clock().GetUtcNow().UtcDateTime;
        var pod = new V1Pod
        {
            Metadata = new V1ObjectMeta { Uid = "pod-uid-9" },
            Status = new V1PodStatus { Phase = "Failed", ContainerStatuses = [new V1ContainerStatus { Name = "c", Image = "i", ImageID = string.Empty, State = new V1ContainerState { Terminated = new V1ContainerStateTerminated { FinishedAt = now.AddSeconds(endedSecondsAhead) } } }] },
        };
        var intended = new V1SingletonStatus { ConsecutiveFailures = 3, BackoffUntil = now.AddSeconds(20) };

        SingletonController.FailureHold(new V1SingletonStatus(), pod, intended, now, now.AddSeconds(-heldSecondsAgo)).Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    /// <summary>
    /// An API server that accepts requests but answers slowly: each attempt takes 4 s. The write
    /// gives up once its budget is spent, rather than running all its retries.
    /// </summary>
    [Fact]
    public async Task A_status_write_ends_within_its_budget()
    {
        var h = Arrange(out var s);
        h.Client.Fail("UpdateStatus V1Singleton", () =>
        {
            h.Clock.Advance(TimeSpan.FromSeconds(4));
            return new TimeoutException("injected");
        });

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        // Attempts end at 4 s, 8 s and 12 s; no retry starts once the 10 s budget is spent.
        SingletonController.StatusWriteBudget.Should().Be(TimeSpan.FromSeconds(10));
        h.Client.StatusWrites.Should().HaveCount(3);
        h.Clock.Delays.Should().Equal(SingletonController.StatusWriteRetryDelays[0], SingletonController.StatusWriteRetryDelays[1]);
    }

    /// <summary>The budget cancels an attempt that is still waiting for the API server.</summary>
    [Fact]
    public async Task An_attempt_in_flight_when_the_budget_runs_out_is_cancelled()
    {
        var h = Arrange(out var s);
        h.Client.DuringStatusWrite = () => h.Clock.Advance(SingletonController.StatusWriteBudget);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        // Given up, not retried: an API hiccup for the catch-all, not a cancellation of the reconcile.
        h.Client.StatusWrites.Should().ContainSingle();
        h.Clock.Delays.Should().BeEmpty();
        h.Events.Reasons.Should().NotContain("ReconcileFailed");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
    }

    [Fact]
    public async Task A_refused_failure_record_does_not_keep_the_failed_pod()
    {
        // A role without singletons/status update: no retry fixes that, so the pod is not held hostage.
        var h = ArrangeFailedPod();
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.Forbidden);

        var result = await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.Http.Calls.Count(IsPodDelete).Should().Be(1);
    }

    [Fact]
    public async Task A_Singleton_gone_before_the_failure_is_recorded_leaves_the_pod_alone()
    {
        var h = ArrangeFailedPod();
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.NotFound);

        var result = await h.ReconcileAsync(Streaking(), TestContext.Current.CancellationToken);

        // Observe again; the garbage collector removes the pod of a deleted Singleton.
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.Http.Calls.Should().NotContain(c => IsPodDelete(c));
    }

    private static V1Singleton Reread(FakeKubernetesClient client) =>
        KubernetesJson.Deserialize<V1Singleton>(KubernetesJson.Serialize(client.Stored<V1Singleton>(Scenarios.Name, Scenarios.Ns)!));
}
