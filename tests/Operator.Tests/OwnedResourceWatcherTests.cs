using System.Net;
using FluentAssertions;
using k8s;
using k8s.Models;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Queue;
using Microsoft.Extensions.Logging;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using SingletonOperator.Hosting;
using SingletonOperator.Watchers;

namespace SingletonOperator.Tests;

/// <summary>
/// The pod/claim watch: resumes from the last seen resourceVersion, starts over with a full replay
/// after an expired resume point (410 response or ERROR event) or any other failure, requeues the labelled Singleton, and only
/// queues on the leader. Each watch connection is scripted; the reconnect delay runs on a test
/// clock, so nothing waits in real time.
/// </summary>
public sealed class OwnedResourceWatcherTests : IAsyncDisposable
{
    private readonly FakeKubernetesClient _client = new();
    private readonly TestClock _clock = new();
    private readonly List<(V1Singleton Entity, ReconciliationType Type, ReconciliationTriggerSource Source, TimeSpan QueueIn)> _queued = [];
    private readonly Lock _gate = new();
    private readonly RecordingLogger<OwnedResourceWatcher<V1Pod>> _log = new();
    private readonly ForegroundDeletionRecovery _foregroundDeletions;
    private OwnedResourceWatcher<V1Pod>? _watcher;

    public OwnedResourceWatcherTests()
    {
        _client.Put(Scenarios.Singleton());
        _foregroundDeletions = new ForegroundDeletionRecovery(_client, Leadership.NoElection(), _clock, NullLogger<ForegroundDeletionRecovery>.Instance);
    }

    private IReadOnlyList<(V1Singleton Entity, ReconciliationType Type, ReconciliationTriggerSource Source, TimeSpan QueueIn)> Queued
    {
        get
        {
            lock (_gate)
            {
                return [.. _queued];
            }
        }
    }

    private async Task StartAsync(IServiceProvider? services = null)
    {
        EntityQueue<V1Singleton> queue = (entity, type, source, queueIn, _, _) =>
        {
            lock (_gate)
            {
                _queued.Add((entity, type, source, queueIn));
            }

            return Task.FromResult(true);
        };
        _watcher = new OwnedResourceWatcher<V1Pod>(_client, queue, _foregroundDeletions, services ?? Leadership.NoElection(), _clock, _log);
        await _watcher.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_watcher is not null)
        {
            await _watcher.StopAsync(CancellationToken.None);
            _watcher.Dispose();
        }

        _client.Dispose();
    }

    private static V1Pod Pod(string resourceVersion, string? owner = Scenarios.Name, string name = Scenarios.Name) => new()
    {
        ApiVersion = "v1",
        Kind = "Pod",
        Metadata = new V1ObjectMeta
        {
            Name = name,
            NamespaceProperty = Scenarios.Ns,
            ResourceVersion = resourceVersion,
            Labels = owner is null ? null : new Dictionary<string, string> { [SingletonConstants.SingletonLabel] = owner },
        },
    };

    private static WatchScript Events(params (WatchEventType, IKubernetesObject<V1ObjectMeta>?)[] events) => new(events);

    [Fact]
    public async Task Reconnects_resume_from_the_last_seen_resourceVersion()
    {
        _client.Script(Events((WatchEventType.Added, Pod("10")), (WatchEventType.Modified, Pod("11"))));
        _client.Script(Events());

        await StartAsync();

        (await _client.NextWatchAsync()).Should().BeNull("the first connection replays everything");
        (await _client.NextWatchAsync()).Should().Be("11");
        (await _client.NextWatchAsync()).Should().Be("11", "a connection that saw nothing keeps the resume point");
        _clock.Delays.Should().HaveCount(2).And.OnlyContain(d => d == OwnedResourceWatcher<V1Pod>.RetryDelay);
    }

    [Fact]
    public async Task Each_event_requeues_the_labelled_Singleton_at_once()
    {
        _client.Script(Events((WatchEventType.Added, Pod("10")), (WatchEventType.Deleted, Pod("11"))));

        await StartAsync();
        await _client.NextWatchAsync();
        await _client.NextWatchAsync();

        Queued.Should().HaveCount(2).And.OnlyContain(q =>
            q.Entity.Uid() == Scenarios.Uid
            && q.Type == ReconciliationType.Modified
            && q.Source == ReconciliationTriggerSource.Operator
            && q.QueueIn == TimeSpan.Zero);
    }

    [Fact]
    public async Task Bookmarks_move_the_resume_point_without_requeueing()
    {
        _client.Script(Events((WatchEventType.Added, Pod("10")), (WatchEventType.Bookmark, Pod("20", owner: null))));

        await StartAsync();
        await _client.NextWatchAsync();

        (await _client.NextWatchAsync()).Should().Be("20");
        Queued.Should().ContainSingle();
    }

    [Fact]
    public async Task An_ERROR_event_on_the_stream_drops_the_resume_point_quietly()
    {
        // The usual expiry: the reconnect is accepted (200), then the stream carries an ERROR event with a
        // 410 Status. KubernetesClient throws that as a KubernetesException; the events after it are never read.
        _client.Script(Events((WatchEventType.Added, Pod("10")), (WatchEventType.Error, null), (WatchEventType.Added, Pod("12"))));

        await StartAsync();
        await _client.NextWatchAsync();

        (await _client.NextWatchAsync()).Should().BeNull("an expired resume point must not be retried");
        Queued.Should().ContainSingle("events after the ERROR are not read");
        _clock.Delays.Should().ContainSingle().Which.Should().Be(OwnedResourceWatcher<V1Pod>.RetryDelay);
        _log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "an expiry is routine");
    }

    [Fact]
    public async Task A_410_response_drops_the_resume_point_quietly()
    {
        _client.Script(new WatchScript([(WatchEventType.Added, Pod("10"))], Api.Error(HttpStatusCode.Gone)));

        await StartAsync();
        await _client.NextWatchAsync();

        (await _client.NextWatchAsync()).Should().BeNull();
        Queued.Should().ContainSingle();
        _log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "an expiry is routine");
    }

    [Fact]
    public async Task Any_other_failure_drops_the_resume_point_warns_and_keeps_watching()
    {
        // Each connection saw an event first, so a catch that kept the resume point would reconnect from "10" or "30".
        var errorEvent = new KubernetesException(new V1Status { Code = 500, Message = "etcd unavailable" });
        _client.Script(new WatchScript([(WatchEventType.Added, Pod("10"))], Api.Error(HttpStatusCode.InternalServerError)));
        _client.Script(new WatchScript([(WatchEventType.Added, Pod("30"))], new HttpRequestException("connection reset")));
        _client.Script(new WatchScript([(WatchEventType.Added, Pod("40"))], errorEvent));

        await StartAsync();
        await _client.NextWatchAsync();

        (await _client.NextWatchAsync()).Should().BeNull();
        (await _client.NextWatchAsync()).Should().BeNull();
        (await _client.NextWatchAsync()).Should().BeNull("an ERROR event other than 410 is still a failure");
        Queued.Should().HaveCount(3);
        _log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Exception).Should()
            .HaveCount(3).And.Contain(errorEvent);
    }

    [Fact]
    public async Task A_failed_requeue_does_not_stop_the_watch()
    {
        _client.Fail("Get V1Singleton", HttpStatusCode.InternalServerError, times: 1);
        _client.Script(Events((WatchEventType.Added, Pod("10")), (WatchEventType.Modified, Pod("11"))));

        await StartAsync();
        await _client.NextWatchAsync();

        (await _client.NextWatchAsync()).Should().Be("11", "the connection kept going after the failed requeue");
        Queued.Should().ContainSingle();
    }

    [Fact]
    public async Task Objects_without_an_owner_label_or_with_a_missing_Singleton_are_skipped()
    {
        _client.Script(Events(
            (WatchEventType.Added, Pod("10", owner: null, name: "unlabelled")),
            (WatchEventType.Added, Pod("11", owner: "", name: "empty-label")),
            (WatchEventType.Added, Pod("12", owner: "gone", name: "gone"))));

        await StartAsync();
        await _client.NextWatchAsync();

        (await _client.NextWatchAsync()).Should().Be("12");
        Queued.Should().BeEmpty();
        _client.Calls.Count(c => c == "Get V1Singleton").Should().Be(1);
    }

    [Fact]
    public async Task A_standby_keeps_the_watch_warm_but_queues_nothing()
    {
        _client.Script(Events((WatchEventType.Added, Pod("10")), (WatchEventType.Modified, Pod("11"))));

        await StartAsync(Leadership.Standby());
        await _client.NextWatchAsync();

        (await _client.NextWatchAsync()).Should().Be("11");
        Queued.Should().BeEmpty();
        _client.Calls.Should().NotContain("Get V1Singleton");
    }

    [Fact]
    public async Task The_leader_queues()
    {
        _client.Script(Events((WatchEventType.Added, Pod("10"))));
        using var election = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await StartAsync(await Leadership.LeaderAsync(election.Token));
        await _client.NextWatchAsync();
        await _client.NextWatchAsync();

        Queued.Should().ContainSingle();
        await election.CancelAsync();
    }

    [Fact]
    public async Task A_pod_event_reports_a_Singleton_under_foreground_deletion()
    {
        _client.Put(Scenarios.Singleton(x =>
        {
            x.Metadata.DeletionTimestamp = _clock.GetUtcNow().UtcDateTime;
            x.Metadata.Finalizers = ["foregroundDeletion"];
        }));
        _client.Script(Events((WatchEventType.Modified, Pod("10"))));

        await StartAsync();
        await _client.NextWatchAsync();
        await _client.NextWatchAsync();

        _foregroundDeletions.PendingSignals.Should().Be(1);
        Queued.Should().ContainSingle("KubeOps is still told, as before");
    }

    [Fact]
    public async Task A_pod_event_for_a_live_Singleton_reports_nothing()
    {
        _client.Script(Events((WatchEventType.Modified, Pod("10"))));

        await StartAsync();
        await _client.NextWatchAsync();
        await _client.NextWatchAsync();

        Queued.Should().ContainSingle();
        _foregroundDeletions.PendingSignals.Should().Be(0);
    }

    [Fact]
    public async Task A_standby_reports_nothing()
    {
        _client.Put(Scenarios.Singleton(x =>
        {
            x.Metadata.DeletionTimestamp = _clock.GetUtcNow().UtcDateTime;
            x.Metadata.Finalizers = ["foregroundDeletion"];
        }));
        _client.Script(Events((WatchEventType.Modified, Pod("10")), (WatchEventType.Modified, Pod("11"))));

        await StartAsync(Leadership.Standby());
        await _client.NextWatchAsync();
        await _client.NextWatchAsync();

        _foregroundDeletions.PendingSignals.Should().Be(0);
    }
}
