using System.Net;
using FluentAssertions;
using SingletonOperator.Controllers;
using SingletonOperator.Core;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// The catch-all in ReconcileAsync: a Singleton is never dropped. Every failure is retried after
/// RequeueBlocked; API hiccups (HTTP errors, network errors, timeouts, cancellations the reconcile
/// did not ask for) leave the status alone, anything else is reported as Rejected with an event.
/// Cancellation of the reconcile itself is passed on. A 403 on an observe read is not a hiccup: it
/// is reported as Forbidden before it reaches the catch-all (see ReadForbiddenTests).
/// </summary>
public sealed class ReconcileCatchAllTests
{
    public static readonly TheoryData<string> ApiHiccups = ["http500", "http503", "http429", "http401", "http409", "network", "timeout", "canceled"];

    private static Exception Hiccup(string kind) => kind switch
    {
        "http500" => Api.Error(HttpStatusCode.InternalServerError),
        "http503" => Api.Error(HttpStatusCode.ServiceUnavailable),
        "http429" => Api.Error(HttpStatusCode.TooManyRequests),
        // Any other HTTP error from an observe read is a hiccup too; only 403 is reported. 401 is
        // the operator's own token being refused: a status write would fail the same way.
        "http401" => Api.Error(HttpStatusCode.Unauthorized),
        "http409" => Api.Error(HttpStatusCode.Conflict),
        "network" => new HttpRequestException("connection refused"),
        "timeout" => new TimeoutException("injected"),
        // HttpClient reports its own timeout as a TaskCanceledException with an uncancelled token.
        "canceled" => new TaskCanceledException("HttpClient.Timeout elapsed"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(ApiHiccups))]
    public async Task Api_hiccups_are_retried_without_touching_status(string kind)
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", () => Hiccup(kind));

        var result = await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue("KubeOps would drop the entity after repeated failures");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Should().BeEmpty();
        h.Events.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Other_failures_are_reported_as_rejected_and_retried()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", () => new InvalidOperationException("bad spec"));

        var result = await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        const string message = "Reconcile failed: InvalidOperationException: bad spec";
        h.Events.Published.Should().ContainSingle().Which.Should().Be(("ReconcileFailed", message, KubeOps.Abstractions.Events.EventType.Warning));
        var status = h.Client.StatusWrites.Should().ContainSingle().Which.Status!;
        status.Phase.Should().Be(SingletonConstants.Phases.Failed);
        status.Conditions.Should().Contain(c => c.Type == "Ready" && c.Status == "False" && c.Reason == "Rejected" && c.Message == message);
    }

    [Fact]
    public async Task A_failure_while_reporting_the_failure_is_swallowed()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", () => new InvalidOperationException("bad spec"));
        h.Client.Fail("UpdateStatus V1Singleton", HttpStatusCode.InternalServerError);
        h.Events.Error = () => new HttpRequestException("events down");

        var result = await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        // The status write is retried (a 500 may pass), then given up.
        h.Client.StatusWrites.Should().HaveCount(1 + SingletonController.StatusWriteRetryDelays.Length);
    }

    [Fact]
    public async Task Cancellation_of_the_reconcile_is_passed_on()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        using var cts = new CancellationTokenSource();
        h.Client.Fail("Get V1Pod", () =>
        {
            // Leadership lost mid-reconcile: KubeOps cancels the token; the call fails with it.
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        });

        var act = () => h.ReconcileAsync(Scenarios.Singleton(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        h.Client.StatusWrites.Should().BeEmpty();
    }

    [Fact]
    public async Task Any_failure_after_cancellation_is_passed_on_instead_of_being_reported()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        using var cts = new CancellationTokenSource();
        h.Client.Fail("Get V1Pod", () =>
        {
            cts.Cancel();
            return new InvalidOperationException("raced with shutdown");
        });

        var act = () => h.ReconcileAsync(Scenarios.Singleton(), cts.Token);

        await act.Should().ThrowAsync<InvalidOperationException>();
        h.Client.StatusWrites.Should().BeEmpty();
        h.Events.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_event_never_fails_the_reconcile_or_skips_the_status_write()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Events.Error = () => Api.Error(HttpStatusCode.Forbidden);

        var result = await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueFast);
        h.Client.Calls.Should().Contain("Create V1Pod");
        h.Client.StatusWrites.Should().ContainSingle();
    }

    [Fact]
    public async Task Every_reconcile_beats_the_heartbeat_even_when_it_fails()
    {
        var h = Scenarios.Controller(new FakeKubernetesClient());
        h.Client.Fail("Get V1Pod", HttpStatusCode.InternalServerError);
        h.Clock.Advance(TimeSpan.FromMinutes(20));

        await h.ReconcileAsync(Scenarios.Singleton(), TestContext.Current.CancellationToken);

        h.Heartbeat.LastBeat.Should().Be(h.Clock.GetUtcNow());
    }
}
