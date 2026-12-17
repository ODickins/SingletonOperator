using FluentAssertions;
using k8s;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class BackoffTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(6, 160)]
    [InlineData(7, 300)]
    [InlineData(1000, 300)]
    public void Delay_doubles_from_the_second_failure_and_is_capped(int failures, int seconds) =>
        SingletonReconciler.Backoff(failures).Should().Be(TimeSpan.FromSeconds(seconds));

    /// <summary>A Singleton whose status carries a failure streak for its current spec.</summary>
    private static V1Singleton Streaking(int failures, DateTime? until = null) => Singleton(x => x.Status = new()
    {
        PodName = Name,
        ConsecutiveFailures = failures,
        BackoffUntil = until,
        BackoffTemplateHash = PodBuilder.TemplateHash(x),
    });

    /// <summary>Delete the failed pod, as the controller would, and return the recorded status.</summary>
    private static V1SingletonStatus FailOnce(V1Singleton s, DateTime at, TimeSpan uptime)
    {
        var failed = new PodFailed(OwnedPod(s, "Failed", ready: false, startedAt: at - uptime));
        var action = DecideAt(s, failed, NoStorage, at);
        action.Value.Should().BeOfType<DeletePod>();
        return Compute(s, failed, NoStorage, action, at);
    }

    [Fact]
    public void First_failure_is_replaced_at_once()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name });
        s.Status = FailOnce(s, Now, TimeSpan.FromSeconds(3));

        s.Status.ConsecutiveFailures.Should().Be(1);
        s.Status.BackoffUntil.Should().BeNull();
        Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void Quick_repeated_failures_wait_before_the_replacement()
    {
        var s = Streaking(2);
        s.Status = FailOnce(s, Now, TimeSpan.FromSeconds(3));

        s.Status.ConsecutiveFailures.Should().Be(3);
        s.Status.BackoffUntil.Should().Be(Now.AddSeconds(20));

        var waiting = DecideAt(s, new NoPod(), NoStorage, Now.AddSeconds(5));
        waiting.Value.Should().BeOfType<Wait>().Which.Should().Be(new Wait(WaitReason.BackOff, TimeSpan.FromSeconds(15)));

        DecideAt(s, new NoPod(), NoStorage, Now.AddSeconds(21)).Value.Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void Back_off_reports_restarting_and_not_ready()
    {
        var s = Streaking(3, Now.AddSeconds(20));
        var action = Decide(s, new NoPod(), NoStorage);

        var status = Compute(s, new NoPod(), NoStorage, action, Now);

        status.Phase.Should().Be(Phases.Restarting);
        status.Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "BackOff");
        status.BackoffUntil.Should().Be(Now.AddSeconds(20));
    }

    [Fact]
    public void A_failure_after_a_long_run_starts_a_new_streak()
    {
        var s = Streaking(6);
        s.Status = FailOnce(s, Now, TimeSpan.FromHours(3));

        s.Status.ConsecutiveFailures.Should().Be(1);
        s.Status.BackoffUntil.Should().BeNull();
    }

    [Fact]
    public void A_pod_ready_for_a_while_clears_the_streak()
    {
        var s = Streaking(4, Now.AddMinutes(-20));
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s, startedAt: Now - SingletonReconciler.HealthyUptime));

        Decide(s, pod, NoStorage).Value.Should().BeOfType<UpdateStatus>();
        var status = Compute(s, pod, NoStorage, new UpdateStatus(), Now);

        status.ConsecutiveFailures.Should().Be(0);
        status.BackoffUntil.Should().BeNull();
    }

    [Fact]
    public void A_young_ready_pod_keeps_the_streak()
    {
        var s = Streaking(4);
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s, startedAt: Now.AddMinutes(-1)));

        Compute(s, pod, NoStorage, new UpdateStatus(), Now).ConsecutiveFailures.Should().Be(4);
    }

    [Fact]
    public void Spec_change_recreate_does_not_count_as_a_failure()
    {
        var s = Streaking(2);
        var drifted = new PodDrifted(OwnedPod(s), "old", "new");
        var action = Decide(s, drifted, NoStorage);

        Compute(s, drifted, NoStorage, action, Now).ConsecutiveFailures.Should().Be(2);
    }

    [Fact]
    public void Status_survives_a_json_round_trip_unchanged()
    {
        // The controller compares the stored status with a freshly computed one; if serialisation
        // changed anything Equivalent looks at, every reconcile would rewrite status.
        // Times with sub-microsecond ticks, as a real clock produces.
        var at = Now.AddTicks(1234567);
        var s = WithStorage();
        s.Status = new() { PodName = Name, ConsecutiveFailures = 2, BackoffTemplateHash = PodBuilder.TemplateHash(s) };
        var failed = FailOnce(s, at, TimeSpan.FromSeconds(1));
        failed.BackoffUntil.Should().NotBeNull();
        s.Status = KubernetesJson.Deserialize<V1SingletonStatus>(KubernetesJson.Serialize(failed));
        StatusCalculator.Equivalent(s.Status, failed).Should().BeTrue();

        var restart = DecideAt(s, new NoPod(), NoStorage, at.AddMinutes(1));
        var restarted = Compute(s, new NoPod(), NoStorage, restart, at.AddMinutes(1).AddTicks(98765));
        s.Status = KubernetesJson.Deserialize<V1SingletonStatus>(KubernetesJson.Serialize(restarted));
        StatusCalculator.Equivalent(s.Status, restarted).Should().BeTrue();

        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s));
        var running = Compute(s, pod, ObservePvc(s, Claim(s)), new UpdateStatus(), at.AddMinutes(2));
        s.Status = KubernetesJson.Deserialize<V1SingletonStatus>(KubernetesJson.Serialize(running));
        DecideAt(s, pod, [ObservePvc(s, Claim(s))], at.AddMinutes(2).AddTicks(5))
            .Value.Should().BeOfType<Wait>();
    }

    [Fact]
    public void Back_off_ends_exactly_at_backoffUntil()
    {
        var s = Streaking(3, Now);

        Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void A_spec_change_during_back_off_is_tried_at_once()
    {
        var s = Streaking(5, Now.AddMinutes(4));
        s.Spec.Template.Spec.Containers[0].Image = "fixed:2";

        Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void A_failure_after_a_spec_change_starts_a_new_streak()
    {
        var s = Streaking(5);
        s.Spec.Template.Spec.Containers[0].Image = "fixed:2";

        var status = FailOnce(s, Now, TimeSpan.FromSeconds(3));

        status.ConsecutiveFailures.Should().Be(1);
        status.BackoffUntil.Should().BeNull();
        status.BackoffTemplateHash.Should().Be(PodBuilder.TemplateHash(s));
    }

    [Fact]
    public void A_pod_the_kubelet_never_started_has_no_uptime()
    {
        // e.g. rejected at kubelet admission (OutOfcpu): no StartTime, however old the pod is.
        var s = Streaking(2);
        var pod = OwnedPod(s, "Failed", ready: false);
        pod.Status.StartTime = null;
        pod.Metadata.CreationTimestamp = Now.AddHours(-1);
        var failed = new PodFailed(pod);

        Compute(s, failed, NoStorage, Decide(s, failed, NoStorage), Now)
            .ConsecutiveFailures.Should().Be(3);
    }

    [Fact]
    public void Uptime_ends_when_the_containers_ended_not_when_the_failure_is_noticed()
    {
        // The operator was down for an hour; the pod itself only lived ten seconds.
        var s = Streaking(2);
        var pod = OwnedPod(s, "Failed", ready: false, startedAt: Now.AddHours(-1));
        pod.Status.ContainerStatuses =
        [
            new() { Name = "app", State = new() { Terminated = new() { ExitCode = 137, FinishedAt = Now.AddHours(-1).AddSeconds(10) } } },
        ];
        var failed = new PodFailed(pod);

        Compute(s, failed, NoStorage, Decide(s, failed, NoStorage), Now)
            .ConsecutiveFailures.Should().Be(3);
    }

    [Fact]
    public void A_failure_during_init_is_timed_by_the_pod_conditions()
    {
        // No container ever terminated (deadline hit in init); the operator noticed an hour late.
        var s = Streaking(2);
        var pod = OwnedPod(s, "Failed", ready: false, startedAt: Now.AddHours(-1));
        foreach (var c in pod.Status.Conditions)
        {
            c.LastTransitionTime = Now.AddHours(-1).AddSeconds(5);
        }

        var failed = new PodFailed(pod);

        Compute(s, failed, NoStorage, Decide(s, failed, NoStorage), Now)
            .ConsecutiveFailures.Should().Be(3);
    }

    [Fact]
    public void A_back_off_recorded_without_a_hash_belongs_to_no_spec()
    {
        // The operator always records the hash with the back-off; one without it holds nothing back.
        var s = Singleton(x => x.Status = new() { PodName = Name, ConsecutiveFailures = 3, BackoffUntil = Now.AddSeconds(20) });

        SingletonReconciler.BackOffRemaining(s, Now).Should().BeNull();
        Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>();
    }
}
