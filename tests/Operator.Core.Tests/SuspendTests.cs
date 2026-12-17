using System.Reflection;
using FluentAssertions;
using k8s.Models;
using KubeOps.Abstractions.Entities.Attributes;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.SingletonConstants;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

/// <summary>spec.suspend: the pod is stopped (gracefully) and none is created; claims are kept.</summary>
public sealed class SuspendTests
{
    private static readonly NodeLossRecoveryPolicy On = new(true, TimeSpan.FromSeconds(60));

    private static V1Singleton Suspended(V1Singleton s, bool suspend = true)
    {
        s.Spec.Suspend = suspend;
        return s;
    }

    private static V1Condition Ready(V1SingletonStatus status) => status.Conditions.Single(c => c.Type == Conditions.Ready);

    private static V1Pod Evicted(V1Singleton s, TimeSpan deletedAgo)
    {
        var pod = Terminating(OwnedPod(s, ready: false));
        pod.Metadata.DeletionTimestamp = Now - deletedAgo;
        pod.Status.Conditions.Add(new V1PodCondition { Type = "DisruptionTarget", Status = "True", Reason = "DeletionByTaintManager" });
        return pod;
    }

    // ---- Stopping -------------------------------------------------------------------------------

    public static TheoryData<string> OwnPods() => ["running", "drifted", "failed"];

    private static PodState OwnPod(V1Singleton s, string kind) => kind switch
    {
        "running" => new PodRunning(OwnedPod(s)),
        "drifted" => new PodDrifted(OwnedPod(s), "old", "new"),
        "failed" => new PodFailed(OwnedPod(s, "Failed")),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(OwnPods))]
    public void An_own_pod_is_deleted_gracefully_and_reported_as_stopping(string kind)
    {
        var s = Suspended(Singleton(x => x.Status = new() { PodName = Name, RestartCount = 4 }));
        var pod = OwnPod(s, kind);

        var action = Decide(s, pod, NoStorage);

        action.Value.Should().BeOfType<DeletePod>().Which.Reason.Should().Be(DeleteReason.Suspended);
        var status = Compute(s, pod, NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Terminating);
        status.PodName.Should().BeNull();
        status.RestartCount.Should().Be(4);
        Ready(status).Reason.Should().Be("Suspended");
        Ready(status).Message.Should().StartWith("Stopping pod kuma");
    }

    [Fact]
    public void A_terminating_pod_is_waited_on_never_forced()
    {
        var s = Suspended(Singleton());
        var pod = new PodTerminating(Terminating(OwnedPod(s)));

        var action = Decide(s, pod, NoStorage);

        action.Value.Should().Be(new Wait(WaitReason.PodTerminating, SingletonReconciler.RequeueTerminating));
        var status = Compute(s, pod, NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Terminating);
        Ready(status).Message.Should().StartWith("Stopping pod kuma");
    }

    [Fact]
    public void No_pod_waits_and_reports_suspended()
    {
        var s = Suspended(Singleton(x => x.Status = new() { PodName = Name }));

        var action = Decide(s, new NoPod(), NoStorage);

        action.Value.Should().Be(new Wait(WaitReason.Suspended, SingletonReconciler.RequeueSteady));
        var status = Compute(s, new NoPod(), NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Suspended);
        status.PodName.Should().BeNull();
        Ready(status).Should().Match<V1Condition>(c => c.Status == "False" && c.Reason == "Suspended" && c.Message!.Contains("spec.suspend"));
        status.Conditions.Single(c => c.Type == Conditions.PodScheduled).Message.Should().Contain("suspended");
    }

    [Fact]
    public void A_steady_suspended_status_is_not_rewritten()
    {
        var s = Suspended(WithStorage());
        var claims = One(s, new PvcBound(Claim(s)));
        var first = Compute(s, new NoPod(), claims, Decide(s, new NoPod(), claims), Now);
        s.Status = first;

        var second = Compute(s, new NoPod(), claims, Decide(s, new NoPod(), claims), Now.AddMinutes(5));

        StatusCalculator.Equivalent(first, second).Should().BeTrue();
    }

    [Fact]
    public void A_foreign_pod_is_left_alone_and_keeps_its_conflict()
    {
        var s = Suspended(Singleton());
        var pod = new PodForeign(OwnedPod(s));

        var action = Decide(s, pod, NoStorage);

        action.Value.Should().Be(new Wait(WaitReason.NameConflict, SingletonReconciler.RequeueBlocked));
        var status = Compute(s, pod, NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Failed);
        Ready(status).Reason.Should().Be("PodNameConflict");
    }

    // ---- Claims ---------------------------------------------------------------------------------

    [Fact]
    public void A_missing_claim_is_not_created_while_suspended()
    {
        var s = Suspended(WithStorage());
        var claims = One(s, new PvcMissing());

        var action = Decide(s, new NoPod(), claims);

        action.Value.Should().Be(new Wait(WaitReason.Suspended, SingletonReconciler.RequeueSteady));
        var storage = Compute(s, new NoPod(), claims, action, Now).Conditions.Single(c => c.Type == Conditions.StorageBound);
        storage.Reason.Should().Be("ClaimMissing");
        storage.Message.Should().Contain("created when the Singleton is resumed");
    }

    public static TheoryData<int> BlockingClaims() => [1, 3, 4];

    [Theory]
    [MemberData(nameof(BlockingClaims))]
    public void No_claim_state_keeps_the_pod_running(int pvcIndex)
    {
        // Pending, terminating or foreign claims: the pod is stopped all the same.
        var s = Suspended(WithStorage());
        var claims = One(s, AllPvcStates().ElementAt(pvcIndex));

        foreach (var kind in new[] { "running", "drifted", "failed" })
        {
            Decide(s, OwnPod(s, kind), claims).Value
                .Should().BeOfType<DeletePod>().Which.Reason.Should().Be(DeleteReason.Suspended);
        }
    }

    [Fact]
    public void Duplicate_claim_names_do_not_keep_the_pod_running_and_still_report_failed()
    {
        var s = Suspended(Singleton(x =>
        {
            AddVolume(x, StorageEntry("a", "1Gi", claimName: "same"), "/a");
            AddVolume(x, StorageEntry("b", "1Gi", claimName: "same"), "/b");
        }));
        var pod = new PodRunning(OwnedPod(s));

        var action = Decide(s, pod, NoStorage);

        action.Value.Should().BeOfType<DeletePod>().Which.Reason.Should().Be(DeleteReason.Suspended);
        var status = Compute(s, pod, NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Failed);
        Ready(status).Reason.Should().Be("DuplicateClaimName");
    }

    [Fact]
    public void Duplicate_claim_names_do_not_hide_a_lost_node_or_a_deletion()
    {
        var s = Singleton(x =>
        {
            AddVolume(x, StorageEntry("a", "1Gi", claimName: "same"), "/a");
            AddVolume(x, StorageEntry("b", "1Gi", claimName: "same"), "/b");
        });
        var pod = new PodRunning(OwnedPod(s, ready: false));

        var lost = SingletonReconciler.Decide(s, pod, NoStorage, new NodeLost("node-a", Now.AddHours(-1), Now.AddHours(-1)), NodeLossRecoveryPolicy.Default, Now);
        lost.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NodeLost);
        Ready(Compute(s, pod, NoStorage, lost, Now)).Reason.Should().Be("NodeLost");

        s.Metadata.DeletionTimestamp = Now;
        Compute(s, pod, NoStorage, Decide(s, pod, NoStorage), Now).Phase.Should().Be(Phases.Terminating);
    }

    [Fact]
    public void Duplicate_claim_names_stay_failed_when_a_release_replaces_the_wait()
    {
        var s = Singleton(x =>
        {
            AddVolume(x, StorageEntry("a", "1Gi", claimName: "same"), "/a");
            AddVolume(x, StorageEntry("b", "1Gi", claimName: "same"), "/b");
            SetRetain(x, retain: false);
        });
        var stale = PvcBuilder.Build(s, StorageEntry("old", "1Gi", retainOnDelete: false));
        SetRetain(s, retain: true);
        Suspended(s);

        var action = SingletonReconciler.Decide(s, new NoPod(), NoStorage, [stale], new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now);

        action.Value.Should().BeOfType<SetPvcOwnership>();
        Compute(s, new NoPod(), NoStorage, action, Now).Phase.Should().Be(Phases.Failed);
    }

    [Fact]
    public void Claim_ownership_is_still_kept_in_step()
    {
        var s = Suspended(WithStorage(retain: false));
        var claim = Claim(s);
        claim.Metadata.OwnerReferences = null;
        var claims = new[] { ObservePvc(s, claim) };

        var action = Decide(s, new NoPod(), claims);

        action.Value.Should().BeOfType<SetPvcOwnership>().Which.Owned.Should().BeTrue();
        Compute(s, new NoPod(), claims, action, Now).Phase.Should().Be(Phases.Suspended);
    }

    [Fact]
    public void Unreferenced_claims_are_still_released_while_suspended()
    {
        var s = WithStorage(retain: false);
        var stale = PvcBuilder.Build(s, StorageEntry("old", "1Gi", retainOnDelete: false));
        SetRetain(s, retain: true);
        Suspended(s);

        SingletonReconciler.Decide(s, new NoPod(), [ObservePvc(s, Claim(s))], [stale], new NodeNotChecked(), NodeLossRecoveryPolicy.Default, Now).Value
            .Should().BeOfType<SetPvcOwnership>().Which.Owned.Should().BeFalse();
    }

    [Fact]
    public void Several_claims_none_created_and_existing_ones_kept()
    {
        var s = Suspended(WithStorage());
        AddVolume(s, StorageEntry("logs", "1Gi"), "/logs");
        IReadOnlyList<ObservedClaim> claims =
        [
            ObservePvc(s, Claim(s)),
            new(s.Spec.Storage![1], new PvcMissing()),
        ];

        Decide(s, new NoPod(), claims).Value.Should().Be(new Wait(WaitReason.Suspended, SingletonReconciler.RequeueSteady));
        Decide(s, new PodRunning(OwnedPod(s)), claims).Value.Should().BeOfType<DeletePod>();
    }

    // ---- Node loss ------------------------------------------------------------------------------

    [Fact]
    public void An_evicted_pod_on_a_lost_node_is_still_force_deleted_and_not_recreated()
    {
        var s = Suspended(Singleton(x => x.Status = new() { PodName = Name }));
        var pod = new PodTerminating(Evicted(s, TimeSpan.FromMinutes(5)));
        var lost = new NodeLost("node-a", Now.AddHours(-1), Now.AddHours(-1));

        var action = SingletonReconciler.Decide(s, pod, NoStorage, lost, On, Now);

        action.Value.Should().BeOfType<ForceDeletePod>();
        var status = Compute(s, pod, NoStorage, action, Now);
        status.Phase.Should().Be(Phases.Terminating);
        status.PodName.Should().BeNull();
        Ready(status).Message.Should().Contain("not recreated while the Singleton is suspended");

        s.Status = status;
        SingletonReconciler.Decide(s, new NoPod(), NoStorage, new NodeNotChecked(), On, Now).Value
            .Should().Be(new Wait(WaitReason.Suspended, SingletonReconciler.RequeueSteady));
    }

    [Fact]
    public void A_running_pod_on_a_lost_node_is_left_to_node_loss_handling()
    {
        var s = Suspended(Singleton());
        var pod = new PodRunning(OwnedPod(s, ready: false));
        var lost = new NodeLost("node-a", Now.AddHours(-1), Now.AddHours(-1));

        var awaiting = SingletonReconciler.Decide(s, pod, NoStorage, lost, On, Now);
        awaiting.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NodeLostAwaitingEviction);
        Ready(Compute(s, pod, NoStorage, awaiting, Now)).Message.Should().Contain("not recreated: the Singleton is suspended");

        var off = SingletonReconciler.Decide(s, pod, NoStorage, lost, NodeLossRecoveryPolicy.Default, Now);
        off.Value.Should().BeOfType<Wait>().Which.Reason.Should().Be(WaitReason.NodeLost);
        var status = Compute(s, pod, NoStorage, off, Now);
        Ready(status).Reason.Should().Be("NodeLost");
        status.Phase.Should().NotBe(Phases.Terminating, "nothing is deleting the pod");
    }

    [Fact]
    public void A_pod_whose_node_object_was_deleted_is_not_reported_as_stopping()
    {
        var s = Suspended(Singleton());
        var pod = new PodRunning(OwnedPod(s, ready: false));

        var action = SingletonReconciler.Decide(s, pod, NoStorage, new NodeLost("node-a", null, null), On, Now);

        action.Value.Should().NotBeOfType<DeletePod>();
        action.Value.Should().NotBeOfType<ForceDeletePod>();
        Ready(Compute(s, pod, NoStorage, action, Now)).Message.Should().NotStartWith("Stopping");
    }

    // ---- Resuming -------------------------------------------------------------------------------

    [Fact]
    public void Resuming_creates_the_pod_without_counting_a_restart()
    {
        var s = Suspended(Singleton(x => x.Status = new() { PodName = Name, RestartCount = 4 }));
        s.Status = Compute(s, new NoPod(), NoStorage, Decide(s, new NoPod(), NoStorage), Now);
        Suspended(s, suspend: false);

        var action = Decide(s, new NoPod(), NoStorage);

        action.Value.Should().BeOfType<CreatePod>().Which.IsRestart.Should().BeFalse();
        var status = Compute(s, new NoPod(), NoStorage, action, Now);
        status.RestartCount.Should().Be(4);
        status.Phase.Should().Be(Phases.Pending);
        status.PodName.Should().Be(Name);
    }

    [Fact]
    public void Resuming_while_the_pod_is_still_terminating_is_not_a_restart()
    {
        var s = Suspended(Singleton(x => x.Status = new() { PodName = Name }));
        var running = new PodRunning(OwnedPod(s));
        s.Status = Compute(s, running, NoStorage, Decide(s, running, NoStorage), Now);
        Suspended(s, suspend: false);

        var terminating = new PodTerminating(Terminating(OwnedPod(s)));
        s.Status = Compute(s, terminating, NoStorage, Decide(s, terminating, NoStorage), Now);
        s.Status.PodName.Should().BeNull();

        Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>().Which.IsRestart.Should().BeFalse();
    }

    [Fact]
    public void A_resume_during_the_status_write_is_not_a_restart()
    {
        // Decided from the suspended copy; the status is recomputed from a fresh, resumed copy.
        var s = Singleton(x => x.Status = new() { PodName = Name });
        var running = new PodRunning(OwnedPod(s));

        var status = Compute(s, running, NoStorage, new DeletePod(OwnedPod(s), DeleteReason.Suspended), Now);

        status.PodName.Should().BeNull();
        status.Phase.Should().Be(Phases.Terminating);
        s.Status = status;
        Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>().Which.IsRestart.Should().BeFalse();
    }

    [Fact]
    public void A_terminating_pod_is_still_reported_as_stopping_while_a_claim_is_updated()
    {
        var s = Suspended(WithStorage(retain: false));
        var claim = Claim(s);
        claim.Metadata.OwnerReferences = null;
        var claims = new[] { ObservePvc(s, claim) };
        var pod = new PodTerminating(Terminating(OwnedPod(s)));

        var action = Decide(s, pod, claims);

        action.Value.Should().BeOfType<SetPvcOwnership>();
        Ready(Compute(s, pod, claims, action, Now)).Message.Should().StartWith("Stopping pod kuma");
    }

    [Fact]
    public void A_create_decided_from_a_copy_read_before_the_suspend_is_reported_as_stopping()
    {
        var s = Suspended(Singleton(x => x.Status = new() { PodName = Name }));

        var status = Compute(s, new NoPod(), NoStorage, new CreatePod(PodBuilder.Build(s), IsRestart: true), Now);

        status.Phase.Should().Be(Phases.Terminating);
        status.PodName.Should().BeNull();
        Ready(status).Message.Should().StartWith("Stopping pod kuma");
    }

    [Fact]
    public void Resuming_after_a_failed_phase_is_not_a_restart()
    {
        var s = Suspended(WithStorage());
        var foreign = Claim(s);
        foreign.Metadata.Labels.Clear();
        var claims = new[] { ObservePvc(s, foreign) };
        s.Status = Compute(s, new NoPod(), claims, Decide(s, new NoPod(), claims), Now);
        s.Status.Phase.Should().Be(Phases.Failed);
        Suspended(s, suspend: false);

        Decide(s, new NoPod(), One(s, new PvcBound(Claim(s)))).Value
            .Should().BeOfType<CreatePod>().Which.IsRestart.Should().BeFalse();
    }

    [Fact]
    public void Suspending_clears_the_back_off_so_resuming_starts_at_once()
    {
        var s = Suspended(Singleton(x => x.Status = new()
        {
            PodName = Name,
            ConsecutiveFailures = 5,
            BackoffUntil = Now.AddMinutes(5),
            BackoffTemplateHash = PodBuilder.TemplateHash(x),
        }));
        var status = Compute(s, new NoPod(), NoStorage, Decide(s, new NoPod(), NoStorage), Now);
        status.ConsecutiveFailures.Should().Be(0);
        status.BackoffUntil.Should().BeNull();
        status.BackoffTemplateHash.Should().BeNull();
        s.Status = status;
        Suspended(s, suspend: false);

        Decide(s, new NoPod(), NoStorage).Value.Should().BeOfType<CreatePod>();
    }

    [Fact]
    public void Suspend_is_not_part_of_the_template_hash()
    {
        var s = WithStorage();
        var before = PodBuilder.TemplateHash(s);

        PodBuilder.TemplateHash(Suspended(s)).Should().Be(before);
    }

    // ---- Invariants -----------------------------------------------------------------------------

    [Fact]
    public void Exhaustive_never_creates_or_stops_otherwise_while_suspended()
    {
        foreach (var make in new Func<V1Singleton>[] { () => Singleton(), () => WithStorage(), () => WithStorage(retain: false) })
        {
            foreach (var pod in AllPodStates())
            {
                foreach (var pvc in AllPvcStates())
                {
                    foreach (var node in AllNodeStates())
                    {
                        foreach (var recovery in new[] { NodeLossRecoveryPolicy.Default, new NodeLossRecoveryPolicy(true, TimeSpan.Zero) })
                        {
                            foreach (var backoff in new[] { false, true })
                            {
                                var s = Suspended(make());
                                if (backoff)
                                {
                                    s.Status = new V1SingletonStatus { PodName = Name, ConsecutiveFailures = 3, BackoffUntil = Now.AddMinutes(5), BackoffTemplateHash = PodBuilder.TemplateHash(s) };
                                }

                                var stale = PvcBuilder.Build(s, StorageEntry("old", "1Gi", retainOnDelete: false));
                                var because = $"pod {pod.Value!.GetType().Name}, pvc {pvc.Value!.GetType().Name}, node {node}, recovery {recovery.Enabled}, backoff {backoff}";
                                var action = SingletonReconciler.Decide(s, pod, One(s, pvc), [stale], node, recovery, Now).Value;

                                action.Should().NotBeOfType<CreatePod>(because);
                                action.Should().NotBeOfType<CreatePvc>(because);
                                if (action is ForceDeletePod)
                                {
                                    node.Value.Should().BeOfType<NodeLost>(because).Which.Since.Should().NotBeNull(because);
                                    recovery.Enabled.Should().BeTrue(because);
                                }

                                if (action is DeletePod d)
                                {
                                    d.Reason.Should().Be(DeleteReason.Suspended, because);
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void Every_phase_is_allowed_by_the_crd()
    {
        var allowed = typeof(V1SingletonStatus).GetProperty(nameof(V1SingletonStatus.Phase))!
            .GetCustomAttribute<EnumValuesAttribute>()!;
        var phases = typeof(Phases).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!);

        phases.Should().BeSubsetOf(allowed.Values.Cast<string>());
    }
}
