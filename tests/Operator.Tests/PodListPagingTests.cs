using System.Globalization;
using System.Net;
using FluentAssertions;
using k8s.Models;
using SingletonOperator.Controllers;
using SingletonOperator.Core;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Tests;

/// <summary>
/// The claim-in-use pod list is paged, keeps only the pods that mount a claim and is skipped
/// while a back-off holds (review finding 3), without weakening the check: every page is read
/// before "no other users" is concluded, and a list that fails part-way, or whose continue token
/// expires twice, fails closed with ClaimUsersUnknown.
/// </summary>
public sealed class PodListPagingTests
{
    private const int PageSize = SingletonController.PodListPageSize;

    private static readonly string ClaimName = Scenarios.BoundClaim(Scenarios.WithClaim()).Metadata.Name;

    private static Harness WithBoundClaim()
    {
        var client = new FakeKubernetesClient();
        client.Put(Scenarios.BoundClaim(Scenarios.WithClaim()));
        return Scenarios.Controller(client);
    }

    /// <summary>Unrelated pods "filler-0000" ... in the namespace (they sort before "web-0" and after "a-...").</summary>
    private static void PutFiller(FakeKubernetesClient client, int count)
    {
        for (var i = 0; i < count; i++)
        {
            client.Put(new V1Pod
            {
                ApiVersion = "v1",
                Kind = "Pod",
                Metadata = new V1ObjectMeta { Name = $"filler-{i.ToString("D4", CultureInfo.InvariantCulture)}", NamespaceProperty = Scenarios.Ns },
                Spec = new V1PodSpec { Containers = [new V1Container { Name = "c", Image = "busybox" }] },
                Status = new V1PodStatus { Phase = "Running" },
            });
        }
    }

    private static V1Pod UserNamed(string name, string phase = "Running")
    {
        var pod = Scenarios.OtherPodMounting(ClaimName);
        pod.Metadata.Name = name;
        pod.Status.Phase = phase;
        return pod;
    }

    private static string? ReadyReason(Harness h) =>
        h.Client.StatusWrites.Should().ContainSingle().Which.Status!.Conditions.Single(c => c.Type == "Ready").Reason;

    [Fact]
    public async Task A_claim_user_on_the_last_page_blocks_creation()
    {
        var h = WithBoundClaim();
        PutFiller(h.Client, (2 * PageSize) + 10);
        h.Client.Put(UserNamed("web-0")); // sorts after every filler pod: on the third page

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().NotContain("Create V1Pod");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.PodListPages.Should().Equal(
            (null, PageSize),
            (PageSize.ToString(CultureInfo.InvariantCulture), PageSize),
            ((2 * PageSize).ToString(CultureInfo.InvariantCulture), PageSize));
        h.Client.StatusWrites.Single().Status!.Conditions
            .Should().Contain(c => c.Type == "Ready" && c.Reason == "ClaimInUse" && c.Message.Contains("web-0"));
    }

    /// <summary>
    /// The API server can answer a page short, or empty, and still set continue, when the phase
    /// selector filters out most of the chunk it read. The list must go on to the next page: a stop
    /// on an empty or short page would miss the user after it and create a pod on a claim in use.
    /// </summary>
    [Theory]
    [InlineData(0)] // the first page is empty
    [InlineData(1)] // the first page holds one pod
    public async Task A_claim_user_after_an_empty_or_short_page_still_blocks(int servedOnFirstPage)
    {
        var h = WithBoundClaim();
        h.Client.PodListLimitBeforeFieldSelector = true;
        for (var i = 0; i < PageSize - servedOnFirstPage; i++)
        {
            // "done-..." sorts before "filler-..." and "web-0": the first chunk, filtered out by the API server.
            h.Client.Put(UserNamed($"done-{i.ToString("D4", CultureInfo.InvariantCulture)}", phase: "Succeeded"));
        }

        PutFiller(h.Client, servedOnFirstPage);
        h.Client.Put(UserNamed("web-0")); // on the second page

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.PodListPages.Should().Equal((null, PageSize), (PageSize.ToString(CultureInfo.InvariantCulture), PageSize));
        h.Client.Calls.Should().NotContain("Create V1Pod");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Single().Status!.Conditions
            .Should().Contain(c => c.Type == "Ready" && c.Reason == "ClaimInUse" && c.Message.Contains("web-0"));
    }

    [Fact]
    public async Task Every_page_is_read_before_the_pod_is_created()
    {
        var h = WithBoundClaim();
        PutFiller(h.Client, (2 * PageSize) + 10);

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.PodListPages.Should().HaveCount(3);
        h.Client.Calls.Should().Contain("Create V1Pod");
    }

    [Fact]
    public async Task The_list_stops_at_the_first_page_with_a_claim_user()
    {
        var h = WithBoundClaim();
        h.Client.Put(UserNamed("a-user")); // sorts first
        PutFiller(h.Client, 3 * PageSize);

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.PodListPages.Should().ContainSingle();
        ReadyReason(h).Should().Be("ClaimInUse");
    }

    [Fact]
    public async Task Terminal_pods_are_filtered_out_by_the_API_server()
    {
        var h = WithBoundClaim();
        h.Client.Put(UserNamed("done-0", phase: "Succeeded"));
        h.Client.Put(UserNamed("failed-0", phase: "Failed"));

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.Http.Calls.Should().Contain(c => c.PathAndQuery.Contains("/namespaces/apps/pods?", StringComparison.Ordinal)
            && Uri.UnescapeDataString(c.PathAndQuery).Contains("fieldSelector=status.phase!=Succeeded,status.phase!=Failed", StringComparison.Ordinal));
        h.Client.Calls.Should().Contain("Create V1Pod");
    }

    [Fact]
    public async Task Pending_and_terminating_users_still_block()
    {
        var h = WithBoundClaim();
        var terminating = UserNamed("web-1");
        terminating.Metadata.DeletionTimestamp = DateTime.UtcNow;
        h.Client.Put(terminating);
        h.Client.Put(UserNamed("web-2", phase: "Pending"));

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().NotContain("Create V1Pod");
        ReadyReason(h).Should().Be("ClaimInUse");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(429)]
    [InlineData(403)]
    public async Task A_failure_on_a_later_page_fails_closed(int code)
    {
        var h = WithBoundClaim();
        PutFiller(h.Client, 2 * PageSize);
        h.Client.Http.Respond = c => c.PathAndQuery.Contains("continue=", StringComparison.Ordinal)
            ? ((HttpStatusCode)code, Api.StatusBody((HttpStatusCode)code, "injected later page"))
            : null;

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.Calls.Should().NotContain("Create V1Pod");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        var ready = h.Client.StatusWrites.Should().ContainSingle().Which.Status!.Conditions.Single(c => c.Type == "Ready");
        ready.Reason.Should().Be("ClaimUsersUnknown");
        ready.Message.Should().Contain($"HTTP {code}: injected later page");
    }

    [Fact]
    public async Task An_expired_continue_token_restarts_the_list_from_the_first_page()
    {
        var h = WithBoundClaim();
        PutFiller(h.Client, PageSize + 10);
        h.Client.Put(UserNamed("web-0")); // on the second page
        var expired = 0;
        h.Client.Http.Respond = c => c.PathAndQuery.Contains("continue=", StringComparison.Ordinal) && expired++ == 0
            ? (HttpStatusCode.Gone, Api.StatusBody(HttpStatusCode.Gone, "The provided continue parameter is too old"))
            : null;

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.PodListPages.Select(p => p.Continue).Should().Equal(null, "250", null, "250");
        h.Client.Calls.Should().NotContain("Create V1Pod");
        ReadyReason(h).Should().Be("ClaimInUse");
    }

    [Fact]
    public async Task An_expired_continue_token_restart_still_reads_every_page_before_creating()
    {
        var h = WithBoundClaim();
        PutFiller(h.Client, PageSize + 10);
        var expired = 0;
        h.Client.Http.Respond = c => c.PathAndQuery.Contains("continue=", StringComparison.Ordinal) && expired++ == 0
            ? (HttpStatusCode.Gone, Api.StatusBody(HttpStatusCode.Gone, "too old"))
            : null;

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.PodListPages.Should().HaveCount(4);
        h.Client.Calls.Should().Contain("Create V1Pod");
    }

    [Fact]
    public async Task A_continue_token_that_expires_again_fails_closed()
    {
        var h = WithBoundClaim();
        PutFiller(h.Client, PageSize + 10);
        h.Client.Http.Respond = c => c.PathAndQuery.Contains("continue=", StringComparison.Ordinal)
            ? (HttpStatusCode.Gone, Api.StatusBody(HttpStatusCode.Gone, "too old"))
            : null;

        var result = await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.PodListPages.Select(p => p.Continue).Should().Equal(null, "250", null, "250");
        h.Client.Calls.Should().NotContain("Create V1Pod");
        result.RequeueAfter.Should().Be(SingletonReconciler.RequeueBlocked);
        h.Client.StatusWrites.Single().Status!.Conditions.Single(c => c.Type == "Ready")
            .Should().Match<V1Condition>(c => c.Reason == "ClaimUsersUnknown" && c.Message.Contains("HTTP 410"));
    }

    [Fact]
    public async Task A_410_on_the_first_page_is_not_retried_and_fails_closed()
    {
        var h = WithBoundClaim();
        h.Client.Fail("List V1Pod", HttpStatusCode.Gone);

        await h.ReconcileAsync(Scenarios.WithClaim(), TestContext.Current.CancellationToken);

        h.Client.PodListPages.Should().ContainSingle();
        h.Client.Calls.Should().NotContain("Create V1Pod");
        ReadyReason(h).Should().Be("ClaimUsersUnknown");
    }

    [Fact]
    public async Task Pods_are_not_listed_while_a_back_off_holds()
    {
        var h = WithBoundClaim();
        h.Client.Fail("List V1Pod", HttpStatusCode.InternalServerError);
        var s = Scenarios.WithClaim();
        var until = h.Clock.GetUtcNow().UtcDateTime.AddSeconds(40);
        s.Status = new() { PodName = s.Name(), BackoffUntil = until, BackoffTemplateHash = PodBuilder.TemplateHash(s) };

        var result = await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.Calls.Should().NotContain("List V1Pod").And.NotContain("Create V1Pod");
        result.RequeueAfter.Should().Be(TimeSpan.FromSeconds(40));
        ReadyReason(h).Should().Be("BackOff");
    }

    [Fact]
    public async Task A_back_off_for_an_older_spec_does_not_skip_the_list()
    {
        var h = WithBoundClaim();
        h.Client.Put(UserNamed("web-0"));
        var s = Scenarios.WithClaim();
        s.Status = new() { PodName = s.Name(), BackoffUntil = h.Clock.GetUtcNow().UtcDateTime.AddSeconds(40), BackoffTemplateHash = "older-spec" };

        await h.ReconcileAsync(s, TestContext.Current.CancellationToken);

        h.Client.Calls.Should().Contain("List V1Pod").And.NotContain("Create V1Pod");
        ReadyReason(h).Should().Be("ClaimInUse");
    }
}
