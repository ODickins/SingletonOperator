using FluentAssertions;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

/// <summary>
/// restartCount and consecutiveFailures are keyed by pod UID (status.podUID and
/// status.lastFailedPodUID), so a status recomputed from a copy that already carries an increment
/// does not apply it again, and a restart whose status write was lost is counted later.
/// </summary>
public sealed class CountKeyTests
{
    private static readonly DateTime Created = Now.AddMinutes(-3);

    /// <summary>The replacement pod as the API server returned it.</summary>
    private static CreatePod Replacement(V1Singleton s, string uid)
    {
        var pod = PodBuilder.Build(s);
        pod.Metadata.Uid = uid;
        return new CreatePod(pod, IsRestart: true);
    }

    [Fact]
    public void A_created_replacement_is_counted_and_its_UID_recorded()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, PodUid = "old", RestartCount = 1 });

        var status = Compute(s, new NoPod(), NoStorage, Replacement(s, "new"), Now);

        status.RestartCount.Should().Be(2);
        status.PodUid.Should().Be("new");
        status.LastRestartTime.Should().Be(Now);
    }

    [Fact]
    public void A_replacement_the_status_already_names_is_not_counted_again()
    {
        // Recomputed from the stored copy after the write that recorded it reached the API server.
        var s = Singleton(x => x.Status = new() { PodName = Name, PodUid = "new", RestartCount = 2, LastRestartTime = Now.AddSeconds(-1) });

        var status = Compute(s, new NoPod(), NoStorage, Replacement(s, "new"), Now);

        status.RestartCount.Should().Be(2);
        status.LastRestartTime.Should().Be(Now.AddSeconds(-1));
    }

    [Fact]
    public void A_replacement_without_a_UID_is_counted_as_before()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, PodUid = "old", RestartCount = 1 });

        var status = Compute(s, new NoPod(), NoStorage, new CreatePod(PodBuilder.Build(s), IsRestart: true), Now);

        status.RestartCount.Should().Be(2);
        status.PodUid.Should().BeNull();
    }

    [Fact]
    public void Our_pod_with_an_unrecorded_UID_is_counted_at_its_creation_time()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, PodUid = "old", RestartCount = 1 });
        var pod = OwnedPod(s);
        pod.Metadata.CreationTimestamp = Created;
        var observed = SingletonReconciler.ObservePod(s, pod);

        var action = Decide(s, observed, NoStorage);
        action.Value.Should().BeOfType<UpdateStatus>("status no longer matches the pod");
        var status = Compute(s, observed, NoStorage, action, Now);

        status.RestartCount.Should().Be(2);
        status.PodUid.Should().Be("pod-uid-1");
        status.LastRestartTime.Should().Be(Created);

        s.Status = status;
        Compute(s, observed, NoStorage, new UpdateStatus(), Now.AddMinutes(1)).RestartCount.Should().Be(2);
    }

    [Fact]
    public void Our_pod_with_no_recorded_UID_is_adopted_without_counting()
    {
        // The first pod, or a create whose response named no UID: counting it could count twice.
        var s = Singleton(x => x.Status = new() { PodName = Name, RestartCount = 4 });
        var observed = SingletonReconciler.ObservePod(s, OwnedPod(s));

        var status = Compute(s, observed, NoStorage, new UpdateStatus(), Now);

        status.RestartCount.Should().Be(4);
        status.PodUid.Should().Be("pod-uid-1");
    }

    [Fact]
    public void A_failed_pod_whose_creation_was_not_recorded_counts_both_the_restart_and_the_failure()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, PodUid = "old", RestartCount = 1 });
        var failed = new PodFailed(OwnedPod(s, "Failed", ready: false));

        var status = Compute(s, failed, NoStorage, new DeletePod(failed.Pod, DeleteReason.Terminated), Now);

        status.RestartCount.Should().Be(2);
        status.ConsecutiveFailures.Should().Be(1);
        status.LastFailedPodUid.Should().Be("pod-uid-1");
    }

    [Fact]
    public void A_failure_already_counted_for_the_pod_is_not_counted_again()
    {
        var s = Singleton(x => x.Status = new()
        {
            PodName = Name,
            PodUid = "pod-uid-1",
            ConsecutiveFailures = 3,
            BackoffUntil = Now.AddSeconds(15),
            BackoffTemplateHash = PodBuilder.TemplateHash(x),
            LastFailedPodUid = "pod-uid-1",
        });
        var failed = new PodFailed(OwnedPod(s, "Failed", ready: false));

        var status = Compute(s, failed, NoStorage, new DeletePod(failed.Pod, DeleteReason.Terminated), Now.AddSeconds(5));

        status.ConsecutiveFailures.Should().Be(3);
        status.BackoffUntil.Should().Be(Now.AddSeconds(15), "the back-off runs from when the failure was first recorded");
    }

    [Fact]
    public void A_healthy_pod_clears_the_failure_key_with_the_streak()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, PodUid = "pod-uid-1", ConsecutiveFailures = 2, LastFailedPodUid = "earlier" });
        var running = SingletonReconciler.ObservePod(s, OwnedPod(s, startedAt: Now - SingletonReconciler.HealthyUptime));

        var status = Compute(s, running, NoStorage, new UpdateStatus(), Now);

        status.ConsecutiveFailures.Should().Be(0);
        status.LastFailedPodUid.Should().BeNull();
    }

    [Fact]
    public void Suspending_clears_the_pod_UID_so_resuming_is_not_a_restart()
    {
        var s = Singleton(x =>
        {
            x.Spec.Suspend = true;
            x.Status = new() { PodName = Name, PodUid = "pod-uid-1", RestartCount = 2 };
        });
        var running = SingletonReconciler.ObservePod(s, OwnedPod(s));

        var status = Compute(s, running, NoStorage, new DeletePod(OwnedPod(s), DeleteReason.Suspended), Now);

        status.PodName.Should().BeNull();
        status.PodUid.Should().BeNull();
        status.RestartCount.Should().Be(2);
    }

    [Fact]
    public void A_refused_request_keeps_both_keys()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, PodUid = "a", LastFailedPodUid = "b" });

        var status = StatusCalculator.Rejected(s, "no", Now);

        status.PodUid.Should().Be("a");
        status.LastFailedPodUid.Should().Be("b");
    }

    [Fact]
    public void The_keys_are_part_of_the_comparison()
    {
        var a = new V1SingletonStatus { PodUid = "a" };
        StatusCalculator.Equivalent(a, new V1SingletonStatus { PodUid = "b" }).Should().BeFalse();
        StatusCalculator.Equivalent(new V1SingletonStatus { LastFailedPodUid = "a" }, new V1SingletonStatus()).Should().BeFalse();
    }
}
