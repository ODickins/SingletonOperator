using System.Globalization;
using FluentAssertions;
using k8s;
using k8s.Models;

namespace SingletonOperator.Tests;

/// <summary>
/// The fake client and the test clock behave like what they stand in for where the operator's tests
/// rely on it; a fake that drifts would let a real defect pass every test.
/// </summary>
public sealed class TestDoublesTests : IDisposable
{
    private readonly FakeKubernetesClient _client = new();

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task The_fake_replaces_only_events()
    {
        var pod = new V1Pod { ApiVersion = "v1", Kind = "Pod", Metadata = new V1ObjectMeta { Name = "p", NamespaceProperty = "apps" } };

        await _client.Invoking(c => c.UpdateAsync(pod, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<NotSupportedException>("the operator never replaces a pod, and its ClusterRole does not allow it");
        _client.Calls.Should().Contain("Update V1Pod", "the attempt is still recorded");
        _client.Stored<V1Pod>("p", "apps").Should().BeNull();

        var @event = new Corev1Event { ApiVersion = "v1", Kind = "Event", Metadata = new V1ObjectMeta { Name = "e", NamespaceProperty = "apps" }, Count = 2 };
        await _client.UpdateAsync(@event, TestContext.Current.CancellationToken);
        _client.Stored<Corev1Event>("e", "apps")!.Count.Should().Be(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_pod_list_limit_of_zero_or_less_means_no_limit(int limit)
    {
        for (var i = 0; i < 3; i++)
        {
            _client.Put(new V1Pod { ApiVersion = "v1", Kind = "Pod", Metadata = new V1ObjectMeta { Name = $"p{i}", NamespaceProperty = "apps" } });
        }

        var list = await _client.ApiClient.CoreV1.ListNamespacedPodAsync("apps", limit: limit, cancellationToken: TestContext.Current.CancellationToken);

        list.Items.Select(p => p.Name()).Should().Equal("p0", "p1", "p2");
        list.Metadata.ContinueProperty.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task The_pod_list_can_serve_an_empty_page_that_still_has_a_continue_token()
    {
        _client.PodListLimitBeforeFieldSelector = true;
        _client.Put(new V1Pod { ApiVersion = "v1", Kind = "Pod", Metadata = new V1ObjectMeta { Name = "a", NamespaceProperty = "apps" }, Status = new V1PodStatus { Phase = "Succeeded" } });
        _client.Put(new V1Pod { ApiVersion = "v1", Kind = "Pod", Metadata = new V1ObjectMeta { Name = "b", NamespaceProperty = "apps" }, Status = new V1PodStatus { Phase = "Running" } });
        const string selector = "status.phase!=Succeeded";

        var first = await _client.ApiClient.CoreV1.ListNamespacedPodAsync("apps", fieldSelector: selector, limit: 1, cancellationToken: TestContext.Current.CancellationToken);
        var second = await _client.ApiClient.CoreV1.ListNamespacedPodAsync("apps", fieldSelector: selector, limit: 1, continueParameter: first.Metadata.ContinueProperty, cancellationToken: TestContext.Current.CancellationToken);

        first.Items.Should().BeEmpty();
        first.Metadata.ContinueProperty.Should().Be("1");
        second.Items.Select(p => p.Name()).Should().Equal("b");
        second.Metadata.ContinueProperty.Should().BeNullOrEmpty();
    }

    [Fact]
    public void A_deadline_runs_on_the_monotonic_clock_not_the_wall_clock()
    {
        var clock = new TestClock();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10), clock);

        clock.StepWallClock(TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        deadline.IsCancellationRequested.Should().BeFalse("a wall-clock step forward does not bring a pending deadline closer");

        clock.StepWallClock(TimeSpan.FromHours(-2));
        clock.Advance(TimeSpan.FromSeconds(9));
        deadline.IsCancellationRequested.Should().BeTrue(string.Create(CultureInfo.InvariantCulture, $"10s passed on the monotonic clock, whatever the wall clock says ({clock.GetUtcNow():O})"));
    }
}
