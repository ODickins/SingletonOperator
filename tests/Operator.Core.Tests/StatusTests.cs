using FluentAssertions;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class StatusTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1 = T0.AddMinutes(5);

    [Fact]
    public void First_create_is_pending_without_restart()
    {
        var s = Singleton();
        var action = Decide(s, new NoPod(), NoStorage);

        var status = Compute(s, new NoPod(), NoStorage, action, T0);

        status.Phase.Should().Be(Phases.Pending);
        status.PodName.Should().Be(Name);
        status.RestartCount.Should().Be(0);
        status.LastRestartTime.Should().BeNull();
        status.ObservedGeneration.Should().Be(3);
    }

    [Fact]
    public void Recreate_counts_a_restart()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, RestartCount = 1 });
        var action = Decide(s, new NoPod(), NoStorage);

        var status = Compute(s, new NoPod(), NoStorage, action, T1);

        status.Phase.Should().Be(Phases.Restarting);
        status.RestartCount.Should().Be(2);
        status.LastRestartTime.Should().Be(T1);
    }

    [Fact]
    public void Running_ready_pod_reports_running_and_ready()
    {
        var s = WithStorage();
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s));
        var pvc = ObservePvc(s, Claim(s));

        var status = Compute(s, pod, pvc, new UpdateStatus(), T0);

        status.Phase.Should().Be(Phases.Running);
        status.Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Status == "True");
        status.Conditions.Should().Contain(c => c.Type == Conditions.PodScheduled && c.Status == "True");
        status.Conditions.Should().Contain(c => c.Type == Conditions.StorageBound && c.Status == "True");
    }

    [Fact]
    public void Unready_pod_is_pending_phase_until_running()
    {
        var s = Singleton();
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s, "Pending", ready: false));

        var status = Compute(s, pod, NoStorage, new UpdateStatus(), T0);

        status.Phase.Should().Be(Phases.Pending);
        status.Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Status == "False");
    }

    [Fact]
    public void Terminating_pod_reports_terminating()
    {
        var s = Singleton();
        var pod = new PodTerminating(Terminating(OwnedPod(s)));

        Compute(s, pod, NoStorage, new Wait(WaitReason.PodTerminating, TimeSpan.Zero), T0)
            .Phase.Should().Be(Phases.Terminating);
    }

    [Fact]
    public void Name_conflict_reports_failed()
    {
        var s = Singleton();
        var pod = OwnedPod(s);
        pod.Metadata.OwnerReferences = null;

        var status = Compute(s, new PodForeign(pod), NoStorage, new Wait(WaitReason.NameConflict, TimeSpan.Zero), T0);

        status.Phase.Should().Be(Phases.Failed);
        status.Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "PodNameConflict");
    }

    [Fact]
    public void Transition_time_is_kept_while_condition_status_is_unchanged()
    {
        var s = Singleton();
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s));
        s.Status = Compute(s, pod, NoStorage, new UpdateStatus(), T0);

        var later = Compute(s, pod, NoStorage, new UpdateStatus(), T1);

        later.Conditions.Should().OnlyContain(c => c.LastTransitionTime == T0);
    }

    [Fact]
    public void Transition_time_moves_when_condition_flips()
    {
        var s = Singleton();
        s.Status = Compute(s, SingletonReconciler.ObservePod(s, OwnedPod(s)), NoStorage, new UpdateStatus(), T0);

        var later = Compute(s, SingletonReconciler.ObservePod(s, OwnedPod(s, ready: false)), NoStorage, new UpdateStatus(), T1);

        later.Conditions.Single(c => c.Type == Conditions.Ready).LastTransitionTime.Should().Be(T1);
        later.Conditions.Single(c => c.Type == Conditions.PodScheduled).LastTransitionTime.Should().Be(T0);
    }

    [Fact]
    public void Rejection_reports_failed_with_message_and_keeps_counters()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, RestartCount = 4, LastRestartTime = T0 });

        var status = StatusCalculator.Rejected(s, "spec.containers[0].image: Required value", T1);

        status.Phase.Should().Be(Phases.Failed);
        status.RestartCount.Should().Be(4);
        status.LastRestartTime.Should().Be(T0);
        status.Conditions.Should().Contain(c => c.Type == Conditions.Ready && c.Reason == "Rejected" && c.Message!.Contains("image"));
    }

    [Fact]
    public void Rejection_on_first_reconcile_still_reports_every_condition()
    {
        var status = StatusCalculator.Rejected(Singleton(), "boom", T0);

        status.Conditions.Select(c => c.Type).Should().BeEquivalentTo([Conditions.Ready, Conditions.PodScheduled, Conditions.StorageBound, Conditions.ClaimOwnership]);
        status.Conditions.Where(c => c.Type != Conditions.Ready).Should().OnlyContain(c => c.Status == "Unknown");
    }

    [Fact]
    public void A_refused_read_reports_forbidden_and_keeps_everything_it_could_not_observe()
    {
        var s = Singleton();
        var running = Compute(s, SingletonReconciler.ObservePod(s, OwnedPod(s)), NoStorage, new UpdateStatus(), T0);
        running.RestartCount = 4;
        running.LastRestartTime = T0;
        running.ConsecutiveFailures = 2;
        running.BackoffUntil = T0.AddSeconds(20);
        running.BackoffTemplateHash = "abc";
        s.Status = running;

        var status = StatusCalculator.Forbidden(s, "may not get pods kuma", T1);

        status.Phase.Should().Be(Phases.Failed);
        status.Conditions.Should().ContainSingle(c => c.Type == Conditions.Ready)
            .Which.Should().Match<k8s.Models.V1Condition>(c => c.Status == "False" && c.Reason == "Forbidden" && c.Message == "may not get pods kuma" && c.LastTransitionTime == T1);
        // Nothing was observed: the pod is not known to be gone, so where it last ran stays.
        status.Should().BeEquivalentTo(running, o => o.Excluding(x => x.Phase).Excluding(x => x.Conditions));
        status.Conditions.Where(c => c.Type != Conditions.Ready).Should().BeEquivalentTo(running.Conditions.Where(c => c.Type != Conditions.Ready));
    }

    [Fact]
    public void A_repeated_refusal_with_the_same_message_is_equivalent_so_status_is_not_rewritten()
    {
        var s = Singleton();
        s.Status = StatusCalculator.Forbidden(s, "may not get pods kuma", T0);

        var again = StatusCalculator.Forbidden(s, "may not get pods kuma", T1);
        var changed = StatusCalculator.Forbidden(s, "may not get persistentvolumeclaims kuma-data", T1);

        StatusCalculator.Equivalent(s.Status, again).Should().BeTrue();
        again.Conditions.Single(c => c.Type == Conditions.Ready).LastTransitionTime.Should().Be(T0);
        StatusCalculator.Equivalent(s.Status, changed).Should().BeFalse();
    }

    [Fact]
    public void Equivalent_ignores_transition_times()
    {
        var s = Singleton();
        var pod = SingletonReconciler.ObservePod(s, OwnedPod(s));

        var a = Compute(s, pod, NoStorage, new UpdateStatus(), T0);
        var b = Compute(s, pod, NoStorage, new UpdateStatus(), T1);

        StatusCalculator.Equivalent(a, b).Should().BeTrue();
    }
}
