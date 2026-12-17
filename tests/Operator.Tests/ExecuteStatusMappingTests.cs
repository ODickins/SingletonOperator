using System.Net;
using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// How an API error on each kind of action is turned into an outcome (ExecuteAsync): 409/404 mean
/// the world changed under us (observe again soon, nothing recorded); 400/403/422 mean the request
/// was refused (event, Failed status, slow retry); anything else is thrown and handled by the
/// catch-all (slow retry, nothing recorded). A refused claim-ownership patch is the exception: it is
/// reported on the ClaimOwnership condition and the reconcile goes on (OwnershipRejectedTests).
/// Deleting a failed pod is preceded by the status write that counts its failure (see
/// <see cref="FailureRecordedFirst"/>), so that one write is there whatever the delete returns.
/// </summary>
public sealed class ExecuteStatusMappingTests
{
    public enum ActionKind
    {
        CreatePvc,
        SetPvcOwnership,
        CreatePod,
        DeletePod,
        ForceDeletePod,
    }

    public static readonly TheoryData<ActionKind> AllKinds = [.. Enum.GetValues<ActionKind>()];

    public static TheoryData<ActionKind, int> Codes(params int[] codes) => Codes(Enum.GetValues<ActionKind>(), codes);

    public static TheoryData<ActionKind, int> Codes(IEnumerable<ActionKind> kinds, params int[] codes)
    {
        var data = new TheoryData<ActionKind, int>();
        foreach (var kind in kinds)
        {
            foreach (var code in codes)
            {
                data.Add(kind, code);
            }
        }

        return data;
    }

    public static readonly TheoryData<ActionKind, int> RacedCodes = Codes(409, 404);
    public static readonly TheoryData<ActionKind, int> RejectedCodes =
        Codes(Enum.GetValues<ActionKind>().Where(k => k != ActionKind.SetPvcOwnership), 400, 403, 422);
    public static readonly TheoryData<ActionKind, int> TransientCodes = Codes(500, 503, 429);

    /// <summary>A Singleton and stored objects for which Decide picks <paramref name="kind"/>.</summary>
    private static (Harness Harness, V1Singleton Singleton) Arrange(ActionKind kind)
    {
        var client = new FakeKubernetesClient();
        var h = Scenarios.Controller(client);
        var now = h.Clock.GetUtcNow().UtcDateTime;
        V1Singleton s;
        switch (kind)
        {
            case ActionKind.CreatePvc:
                s = Scenarios.WithClaim();
                break;

            case ActionKind.SetPvcOwnership:
                // The claim was created with retainOnDelete: true (no owner reference); the entry now says false.
                s = Scenarios.WithClaim(retain: false);
                client.Put(Scenarios.BoundClaim(Scenarios.WithClaim(retain: true)));
                break;

            case ActionKind.CreatePod:
                s = Scenarios.Singleton();
                break;

            case ActionKind.DeletePod:
                s = Scenarios.Singleton();
                client.Put(Scenarios.OwnedPod(s, "Failed", ready: false));
                break;

            case ActionKind.ForceDeletePod:
                s = Scenarios.Singleton(x => x.Spec.NodeLossRecovery = new V1SingletonNodeLossRecovery { Enabled = true, TimeoutSeconds = 60 });
                var pod = Scenarios.OwnedPod(s, ready: false);
                pod.Metadata.CreationTimestamp = now.AddHours(-2);
                pod.Metadata.DeletionTimestamp = now.AddHours(-1);
                pod.Metadata.DeletionGracePeriodSeconds = 30;
                pod.Status.Conditions.Add(new V1PodCondition { Type = "DisruptionTarget", Status = "True", Reason = "DeletionByTaintManager" });
                client.Put(pod);
                client.Put(new V1Node
                {
                    ApiVersion = "v1",
                    Kind = "Node",
                    Metadata = new V1ObjectMeta { Name = "node-a" },
                    // Kubernetes is evicting from the node: without this taint (an eviction pause) nothing is force-deleted.
                    Spec = new V1NodeSpec { Taints = [new V1Taint { Key = "node.kubernetes.io/unreachable", Effect = "NoExecute", TimeAdded = now.AddHours(-1) }] },
                    Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Type = "Ready", Status = "Unknown", LastTransitionTime = now.AddHours(-1) }] },
                });
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        return (h, s);
    }

    private static void FailAction(FakeKubernetesClient client, ActionKind kind, HttpStatusCode code)
    {
        switch (kind)
        {
            case ActionKind.CreatePvc:
                client.Fail("Create V1PersistentVolumeClaim", code);
                break;
            case ActionKind.SetPvcOwnership:
                client.Http.Fail(HttpMethod.Patch, "/persistentvolumeclaims/", code);
                break;
            case ActionKind.CreatePod:
                client.Fail("Create V1Pod", code);
                break;
            case ActionKind.DeletePod:
            case ActionKind.ForceDeletePod:
                client.Http.Fail(HttpMethod.Delete, "/pods/", code);
                break;
        }
    }

    /// <summary>
    /// For DeletePod (a failed pod), the status write the controller makes before the delete: it
    /// counts the failure, keyed by the pod's UID. No other action writes status before it runs.
    /// </summary>
    private static void FailureRecordedFirst(ActionKind kind, IReadOnlyList<StatusWrite> writes)
    {
        if (kind != ActionKind.DeletePod)
        {
            writes.Should().BeEmpty();
            return;
        }

        var status = writes.Should().ContainSingle().Which.Status!;
        status.ConsecutiveFailures.Should().Be(1);
        status.LastFailedPodUid.Should().Be("pod-uid-1");
    }

    private static string AppliedEvent(ActionKind kind) => kind switch
    {
        ActionKind.CreatePvc => "ClaimCreated",
        ActionKind.SetPvcOwnership => "ClaimOwned",
        ActionKind.CreatePod => "PodCreated",
        ActionKind.DeletePod => "PodDeleted",
        ActionKind.ForceDeletePod => "NodeLost",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task Success_is_applied_recorded_and_requeued_fast(ActionKind kind)
    {
        var (h, s) = Arrange(kind);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Events.Reasons.Should().Contain(AppliedEvent(kind));
        h.Client.StatusWrites.Should().ContainSingle();
    }

    [Fact]
    public async Task Pod_deletes_carry_the_UID_precondition_and_only_the_node_loss_delete_forces()
    {
        var (graceful, gs) = Arrange(ActionKind.DeletePod);
        await graceful.ReconcileAsync(gs, TestContext.Current.CancellationToken);
        var (forced, fs) = Arrange(ActionKind.ForceDeletePod);
        await forced.ReconcileAsync(fs, TestContext.Current.CancellationToken);

        var gracefulBody = graceful.Client.Http.Calls.Should().ContainSingle(c => c.Method == HttpMethod.Delete).Which.Body;
        gracefulBody.Should().Contain("\"uid\":\"pod-uid-1\"").And.NotContain("gracePeriodSeconds");
        var forcedBody = forced.Client.Http.Calls.Should().ContainSingle(c => c.Method == HttpMethod.Delete).Which.Body;
        forcedBody.Should().Contain("\"uid\":\"pod-uid-1\"").And.Contain("\"gracePeriodSeconds\":0");
    }

    [Fact]
    public async Task The_force_delete_event_names_the_eviction_time_and_every_deadline()
    {
        var (h, s) = Arrange(ActionKind.ForceDeletePod);
        var pod = h.Client.Stored<V1Pod>(s.Name(), s.Namespace())!;
        var evictedAt = h.Clock.GetUtcNow().UtcDateTime.AddMinutes(-30);
        pod.Status.Conditions.Single(c => c.Type == "DisruptionTarget").LastTransitionTime = evictedAt;
        h.Client.Put(pod);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.Http.Calls.Should().ContainSingle(c => c.Method == HttpMethod.Delete);
        h.Events.Published.Should().ContainSingle(e => e.Reason == "NodeLost").Which.Message.Should()
            .Contain($"was evicted at {evictedAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture)}, and its eviction, its deletion deadline")
            .And.Contain("and the loss, each plus the timeout, have passed");
    }

    [Fact]
    public async Task A_lost_node_without_the_eviction_taint_gets_no_force_delete()
    {
        // The node lifecycle controller removed the taint (evictions paused in a total outage): the
        // controller must read that from the Node object and leave the pod alone.
        var (h, s) = Arrange(ActionKind.ForceDeletePod);
        var node = h.Client.Stored<V1Node>("node-a", null)!;
        node.Spec.Taints = [];
        h.Client.Put(node);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.Http.Calls.Should().NotContain(c => c.Method == HttpMethod.Delete);
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Should().ContainSingle().Which.Status!.Conditions
            .Should().Contain(c => c.Type == SingletonConstants.Conditions.Ready && c.Reason == "NodeLost" && c.Message!.Contains("not evicting"));
    }

    [Fact]
    public async Task The_claim_ownership_patch_carries_the_observed_resourceVersion_and_drops_the_previous_Singleton()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        var s = Scenarios.WithClaim(retain: false);
        var claim = Scenarios.BoundClaim(Scenarios.WithClaim(retain: true));
        claim.Metadata.OwnerReferences =
        [
            new V1OwnerReference { ApiVersion = SingletonConstants.ApiVersion, Kind = SingletonConstants.Kind, Name = "previous", Uid = "other-singleton-uid" },
        ];
        h.Client.Put(claim);

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        // A claim handed over from another Singleton. resourceVersion makes the patch fail with 409 if the claim
        // changed since it was observed; a merge patch replaces the whole list, which drops the previous owner.
        var body = h.Client.Http.Calls.Should().ContainSingle(c => c.Method == HttpMethod.Patch).Which.Body;
        body.Should().Contain("\"resourceVersion\":\"42\"")
            .And.Contain($"\"uid\":\"{Scenarios.Uid}\"")
            .And.NotContain("other-singleton-uid");
    }

    [Theory]
    [MemberData(nameof(RacedCodes))]
    public async Task Conflict_and_not_found_mean_already_changed(ActionKind kind, int code)
    {
        var (h, s) = Arrange(kind);
        FailAction(h.Client, kind, (HttpStatusCode)code);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        // Observe again soon; the next pass sees the new world, so nothing is recorded now.
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        FailureRecordedFirst(kind, h.Client.StatusWrites);
        h.Events.Published.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(RejectedCodes))]
    public async Task Bad_request_forbidden_and_unprocessable_mean_rejected(ActionKind kind, int code)
    {
        var (h, s) = Arrange(kind);
        FailAction(h.Client, kind, (HttpStatusCode)code);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Events.Published.Should().ContainSingle()
            .Which.Should().Be(("Rejected", $"injected HTTP {code}", KubeOps.Abstractions.Events.EventType.Warning));
        FailureRecordedFirst(kind, h.Client.StatusWrites.SkipLast(1).ToList());
        var status = h.Client.StatusWrites[^1].Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Failed);
        status.Conditions.Should().Contain(c => c.Type == "Ready" && c.Status == "False" && c.Reason == "Rejected" && c.Message == $"injected HTTP {code}");
    }

    [Theory]
    [MemberData(nameof(TransientCodes))]
    public async Task Server_errors_and_throttling_are_thrown_to_the_catch_all(ActionKind kind, int code)
    {
        var (h, s) = Arrange(kind);
        FailAction(h.Client, kind, (HttpStatusCode)code);

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        // An API hiccup: retried later, and the Singleton's status is left as it was.
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        FailureRecordedFirst(kind, h.Client.StatusWrites);
        h.Events.Published.Should().BeEmpty();
    }
}
