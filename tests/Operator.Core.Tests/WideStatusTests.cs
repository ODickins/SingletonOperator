using FluentAssertions;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

/// <summary>status.nodeName and status.podIP, the kubectl get -o wide columns.</summary>
public sealed class WideStatusTests
{
    [Fact]
    public void A_running_pod_reports_its_node_and_ip()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name });
        var raw = OwnedPod(s);
        raw.Status.PodIP = "10.0.0.7";
        var pod = new PodRunning(raw);

        var status = Compute(s, pod, NoStorage, Decide(s, pod, NoStorage), Now);

        status.NodeName.Should().Be("node-a");
        status.PodIP.Should().Be("10.0.0.7");
    }

    [Fact]
    public void A_new_ip_is_written_to_status()
    {
        var s = Singleton();
        var raw = OwnedPod(s);
        var pod = new PodRunning(raw);
        s.Status = Compute(s, pod, NoStorage, new UpdateStatus(), Now);
        s.Status.PodIP.Should().BeNull();

        raw.Status.PodIP = "10.0.0.7";

        Decide(s, pod, NoStorage).Value.Should().BeOfType<UpdateStatus>();
    }

    [Fact]
    public void No_pod_a_new_pod_or_a_foreign_pod_reports_no_location()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, NodeName = "node-a", PodIP = "10.0.0.7" });

        var noPod = Compute(s, new NoPod(), NoStorage, Decide(s, new NoPod(), NoStorage), Now);
        noPod.NodeName.Should().BeNull();
        noPod.PodIP.Should().BeNull();

        var created = Compute(s, new NoPod(), NoStorage, new CreatePod(PodBuilder.Build(s), IsRestart: true), Now);
        created.NodeName.Should().BeNull();

        var foreign = new PodForeign(OwnedPod(s));
        Compute(s, foreign, NoStorage, Decide(s, foreign, NoStorage), Now).NodeName.Should().BeNull();
    }

    [Fact]
    public void A_suspended_singleton_reports_no_location()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name });
        s.Spec.Suspend = true;
        var pod = new PodRunning(OwnedPod(s));

        var status = Compute(s, pod, NoStorage, Decide(s, pod, NoStorage), Now);

        status.NodeName.Should().BeNull();
        status.PodIP.Should().BeNull();
    }

    [Fact]
    public void A_refused_pod_create_clears_the_location()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, NodeName = "node-a", PodIP = "10.0.0.7" });

        var refused = StatusCalculator.Rejected(s, "invalid quantity", Now, podGone: true);
        refused.NodeName.Should().BeNull();
        refused.PodIP.Should().BeNull();

        StatusCalculator.Rejected(s, "claim refused", Now).NodeName.Should().Be("node-a", "a pod may still be running");
    }

    [Fact]
    public void A_terminating_pod_keeps_its_location_unless_it_is_not_ours()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name });
        var own = new PodTerminating(Terminating(OwnedPod(s)));
        Compute(s, own, NoStorage, Decide(s, own, NoStorage), Now).NodeName.Should().Be("node-a");

        var raw = Terminating(OwnedPod(s));
        raw.Metadata.OwnerReferences = null;
        var foreign = new PodTerminating(raw);
        Compute(s, foreign, NoStorage, Decide(s, foreign, NoStorage), Now).NodeName.Should().BeNull();
    }

    [Fact]
    public void A_waiting_singleton_without_a_pod_reports_no_location()
    {
        var s = Singleton(x => x.Status = new() { PodName = Name, NodeName = "node-a", PodIP = "10.0.0.7", BackoffUntil = Now.AddMinutes(1), BackoffTemplateHash = PodBuilder.TemplateHash(x), ConsecutiveFailures = 3 });

        var action = Decide(s, new NoPod(), NoStorage);

        action.Value.Should().BeOfType<Wait>();
        Compute(s, new NoPod(), NoStorage, action, Now).NodeName.Should().BeNull();
    }

    [Fact]
    public void A_status_written_before_the_wide_columns_is_updated_once()
    {
        var s = Singleton();
        var raw = OwnedPod(s);
        raw.Status.PodIP = "10.0.0.7";
        var pod = new PodRunning(raw);
        var stored = Compute(s, pod, NoStorage, new UpdateStatus(), Now);
        stored.NodeName = null;
        stored.PodIP = null;
        s.Status = stored;

        Decide(s, pod, NoStorage).Value.Should().BeOfType<UpdateStatus>();
        s.Status = Compute(s, pod, NoStorage, new UpdateStatus(), Now);
        Decide(s, pod, NoStorage).Value.Should().BeOfType<Wait>();
    }

    [Fact]
    public void A_pod_first_seen_terminating_does_not_set_the_pod_name()
    {
        // Accepted gap (plan-suspend): if the status write after CreatePod was lost and the pod is
        // first seen terminating, its replacement is a create, not a restart.
        var s = Singleton();
        var pod = new PodTerminating(Terminating(OwnedPod(s)));

        Compute(s, pod, NoStorage, Decide(s, pod, NoStorage), Now).PodName.Should().BeNull();
    }
}
