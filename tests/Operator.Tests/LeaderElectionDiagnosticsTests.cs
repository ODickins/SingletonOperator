using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using k8s.LeaderElection;
using k8s.LeaderElection.ResourceLock;
using KubeOps.Abstractions.Builder;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SingletonOperator.Hosting;

namespace SingletonOperator.Tests;

/// <summary>
/// A replica that cannot reach the API server, or is refused its Lease, must say so: KubeOps' elector
/// reports almost nothing (a refused create or replace and an unanswered request are silent), and a
/// replica that is not leading makes no other API call. These run the real LeaderElector, from the
/// factory the operator registers, over the fake HTTP API.
/// </summary>
/// <remarks>
/// singleton_leader_election_errors_total is a process-wide counter. This class runs in a collection
/// that is not run in parallel with any other test, so the exact counts asserted here only see this
/// class's own elector failures (tests within one class never run in parallel either).
/// </remarks>
[Collection(nameof(LeaderElectionErrorsCounter))]
public sealed class LeaderElectionDiagnosticsTests : IDisposable
{
    private const string LeasePath = "/apis/coordination.k8s.io/v1/namespaces/operator/leases";
    private const string LeaseName = "release-singleton-operator-leader";
    private const string Denied = "leases.coordination.k8s.io \"release-singleton-operator-leader\" is forbidden: User \"system:serviceaccount:singleton-system:singleton-operator\" cannot get resource \"leases\"";

    private readonly FakeKubernetesClient _client = new();
    private readonly RecordingLogger<LeaderElectionDiagnostics> _log = new();

    public void Dispose() => _client.Dispose();

    private IEnumerable<string> Warnings => _log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message);

    private int LeaseCalls(HttpMethod method) =>
        _client.Http.Calls.Count(c => c.Method == method && c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal));

    /// <summary>Runs the operator's elector until <paramref name="until"/> holds (10 s at most), then stops it.</summary>
    private async Task RunElectorAsync(Func<bool> until, TimeProvider? clock = null, Action<LeaderElector>? watch = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKubernetesOperator(settings =>
        {
            settings.Name = "release-singleton-operator";
            settings.LeaderElectionType = LeaderElectionType.Single;
            settings.EnableMetrics = false;
            settings.LeaderElectionRetryPeriod = TimeSpan.FromMilliseconds(20);
        });
        services.AddLeaderElectionDiagnostics();
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddSingleton<ILogger<LeaderElectionDiagnostics>>(_log);
        services.AddSingleton<IKubernetesClient>(_client);
        services.AddSingleton(_client.ApiClient);
        await using var provider = services.BuildServiceProvider();
        using var elector = provider.GetRequiredService<LeaderElector>();
        watch?.Invoke(elector);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = elector.RunUntilLeadershipLostAsync(cts.Token);
        try
        {
            while (!until())
            {
                // A network error that fails fast escapes the elector (KubeOps' service then retries);
                // nothing here needs it to keep running once the condition holds.
                if (run.IsFaulted)
                {
                    break;
                }

                await Task.Delay(10, cts.Token);
            }
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await run;
            }
            catch (Exception)
            {
            }
        }
    }

    [Fact]
    public async Task A_refused_Lease_read_is_logged_once_however_often_it_is_retried()
    {
        var before = LeaderElectionDiagnostics.Errors.Value;
        _client.Http.Respond = c => c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal)
            ? (HttpStatusCode.Forbidden, Api.StatusBody(HttpStatusCode.Forbidden, Denied))
            : null;

        await RunElectorAsync(() => LeaseCalls(HttpMethod.Get) >= 5);

        Warnings.Should().ContainSingle("retries within a minute are counted, not logged")
            .Which.Should().StartWith($"Leader election: get Lease operator/{LeaseName} failed: HTTP 403: {Denied}.");
        LeaderElectionDiagnostics.Errors.Value.Should().BeGreaterThanOrEqualTo(before + 5);
    }

    [Fact]
    public async Task A_refused_Lease_create_is_logged_although_the_elector_reports_no_error()
    {
        var electorErrors = 0;
        _client.Http.Respond = c => !c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal)
            ? null
            : c.Method == HttpMethod.Get
                ? (HttpStatusCode.NotFound, Api.StatusBody(HttpStatusCode.NotFound, "leases not found"))
                : (HttpStatusCode.Forbidden, Api.StatusBody(HttpStatusCode.Forbidden, "leases is forbidden: cannot create"));

        await RunElectorAsync(() => LeaseCalls(HttpMethod.Post) >= 3, watch: e => e.OnError += _ => Interlocked.Increment(ref electorErrors));

        electorErrors.Should().Be(0, "the elector's OnError does not report a refused create, so it cannot be relied on");
        Warnings.Should().ContainSingle()
            .Which.Should().StartWith($"Leader election: create Lease operator/{LeaseName} failed: HTTP 403: leases is forbidden: cannot create.");
    }

    [Fact]
    public async Task An_unreachable_API_server_is_logged()
    {
        _client.Http.Intercept = (c, _) => c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal)
            ? Task.FromException(new HttpRequestException("Connection refused (api.test:443)"))
            : Task.CompletedTask;

        await RunElectorAsync(() => Warnings.Any());

        Warnings.Should().ContainSingle()
            .Which.Should().StartWith($"Leader election: get Lease operator/{LeaseName} failed: HttpRequestException: Connection refused (api.test:443).");
    }

    [Fact]
    public async Task An_API_server_that_does_not_answer_is_logged_before_the_HTTP_timeout()
    {
        // The elector abandons a slow attempt after a few retry periods and starts another; the
        // abandoned request ends cancelled, which KubeOps and the elector never report.
        var clock = new TestClock();
        using var release = new CancellationTokenSource();
        _client.Http.Intercept = (c, ct) => c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal)
            ? HangAsync(ct, release.Token)
            : Task.CompletedTask;

        await RunElectorAsync(
            () =>
            {
                if (LeaseCalls(HttpMethod.Get) == 0)
                {
                    return false;
                }

                // Past the renew deadline (KubeOps' default 10 s) of every request started so far.
                clock.Advance(TimeSpan.FromSeconds(11));
                return Warnings.Any();
            },
            clock);
        await release.CancelAsync();

        Warnings.Should().ContainSingle()
            .Which.Should().StartWith($"Leader election: get Lease operator/{LeaseName} failed: no answer within 10s.");
    }

    /// <summary>A request that never gets an answer, until the elector gives it up or the test ends.</summary>
    private static async Task HangAsync(CancellationToken request, CancellationToken release)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(request, release);
        await Task.Delay(Timeout.Infinite, either.Token);
    }

    [Fact]
    public async Task A_working_Lease_and_a_lost_creation_race_log_nothing()
    {
        // Another replica creates the Lease first (409 for this one) and holds it.
        var held = new JsonObject
        {
            ["apiVersion"] = "coordination.k8s.io/v1",
            ["kind"] = "Lease",
            ["metadata"] = new JsonObject { ["name"] = LeaseName, ["namespace"] = "operator", ["resourceVersion"] = "1" },
            ["spec"] = new JsonObject
            {
                ["holderIdentity"] = "other-replica",
                ["leaseDurationSeconds"] = 3600,
                ["acquireTime"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["renewTime"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            },
        }.ToJsonString();
        var created = false;
        _client.Http.Respond = c =>
        {
            if (!c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal))
            {
                return null;
            }

            if (c.Method == HttpMethod.Post)
            {
                created = true;
                return (HttpStatusCode.Conflict, Api.StatusBody(HttpStatusCode.Conflict, "leases already exists"));
            }

            return created ? (HttpStatusCode.OK, held) : (HttpStatusCode.NotFound, Api.StatusBody(HttpStatusCode.NotFound, "leases not found"));
        };

        await RunElectorAsync(() => created && LeaseCalls(HttpMethod.Get) >= 5);

        _log.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Failures_are_logged_at_most_once_a_minute_with_the_count_in_between()
    {
        var clock = new TestClock();
        var diagnostics = new LeaderElectionDiagnostics(clock, _log);

        diagnostics.Failed("get Lease ns/l", "HTTP 403: refused");
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            diagnostics.Failed("get Lease ns/l", "HTTP 403: refused");
        }

        Warnings.Should().ContainSingle().Which.Should().Contain("0 more failures since the previous warning");

        clock.Advance(LeaderElectionDiagnostics.WarningInterval);
        diagnostics.Failed("get Lease ns/l", "HTTP 403: refused");

        Warnings.Should().HaveCount(2).And.Subject.Last().Should().Contain("4 more failures since the previous warning");
    }

    [Fact]
    public void Recovery_is_logged_once_after_a_warning()
    {
        var clock = new TestClock();
        var diagnostics = new LeaderElectionDiagnostics(clock, _log);

        diagnostics.Succeeded("get Lease ns/l");
        _log.Entries.Should().BeEmpty("nothing failed");

        diagnostics.Failed("get Lease ns/l", "HTTP 403: refused");
        diagnostics.Failed("get Lease ns/l", "HTTP 403: refused");
        diagnostics.Succeeded("get Lease ns/l");
        diagnostics.Succeeded("get Lease ns/l");

        // A read that works and a replace that is refused, alternating, stay within the interval.
        diagnostics.Failed("update Lease ns/l", "HTTP 403: refused");
        diagnostics.Succeeded("get Lease ns/l");

        _log.Entries.Select(e => e.Level).Should().Equal(LogLevel.Warning, LogLevel.Information);
        _log.Entries[1].Message.Should().Be("Leader election: get Lease ns/l succeeded again (1 more failures since the previous warning)");
    }

    [Fact]
    public async Task A_request_reported_as_unanswered_is_not_reported_again_when_it_fails()
    {
        var clock = new TestClock();
        var diagnostics = new LeaderElectionDiagnostics(clock, _log);
        var answer = new TaskCompletionSource();
        _client.Http.Intercept = (_, _) => answer.Task;
        var @lock = new DiagnosedLeaseLock(new LeaseLock(_client.ApiClient, "operator", LeaseName, "me"), diagnostics, clock, TimeSpan.FromSeconds(10));
        var before = LeaderElectionDiagnostics.Errors.Value;

        var get = @lock.GetAsync(TestContext.Current.CancellationToken);
        while (_client.Http.Calls.Count == 0)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        clock.Advance(TimeSpan.FromSeconds(9));
        Warnings.Should().BeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        Warnings.Should().ContainSingle().Which.Should().Contain("no answer within 10s");

        answer.SetException(new HttpRequestException("Connection reset by peer"));
        await get.Invoking(g => g).Should().ThrowAsync<HttpRequestException>("the elector sees the failure unchanged");
        LeaderElectionDiagnostics.Errors.Value.Should().Be(before + 1, "one request is one failure, however it ends");
    }

    /// <summary>
    /// The counter is on /metrics at 0 from startup, not only after the first failure: a series that
    /// appears at its final value shows no increase, so rate() and increase() alerts would miss a short
    /// outage. Other tests in this process have long since created the counter, so this loads the operator
    /// and prometheus-net afresh, with their own statics, into a separate load context, and checks the
    /// default registry there before and after building the diagnostics as the elector factory does.
    /// The context must unload afterwards, so the fresh copies do not live on (and listen) for the rest
    /// of the test run.
    /// </summary>
    [Fact]
    public async Task The_error_counter_is_exported_at_zero_before_any_failure()
    {
        var context = await ExportFromFreshContextAsync();

        for (var i = 0; context.IsAlive && i < 50; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        context.IsAlive.Should().BeFalse("nothing may keep the fresh operator and prometheus-net copies loaded");
    }

    /// <summary>
    /// Runs the export checks in a fresh context, unloads it and returns a weak reference to it. Not
    /// inlined, so no local of the caller keeps the context or anything loaded in it reachable.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExportFromFreshContextAsync()
    {
        var context = new FreshOperatorContext();
        try
        {
            var operatorAssembly = context.LoadFromAssemblyName(typeof(LeaderElectionDiagnostics).Assembly.GetName());
            var prometheus = context.LoadFromAssemblyName(typeof(Prometheus.Metrics).Assembly.GetName());
            operatorAssembly.Should().NotBeSameAs(typeof(LeaderElectionDiagnostics).Assembly, "the statics must be fresh");

            var metrics = prometheus.GetType("Prometheus.Metrics", throwOnError: true)!;
            // The first collect would otherwise start prometheus-net's default adapters (an EventListener
            // and a MeterListener). They register in process-wide listener lists, which root the fresh
            // copies so the context never unloads, and they keep processing every runtime event after.
            metrics.GetMethod("SuppressDefaultMetrics", Type.EmptyTypes)!.Invoke(null, null);
            var registry = metrics.GetProperty("DefaultRegistry")!.GetValue(null)!;
            async Task<string> ExportAsync()
            {
                using var text = new MemoryStream();
                var export = registry.GetType().GetMethod("CollectAndExportAsTextAsync", [typeof(Stream), typeof(CancellationToken)])!;
                await (Task)export.Invoke(registry, [text, TestContext.Current.CancellationToken])!;
                return System.Text.Encoding.UTF8.GetString(text.ToArray());
            }

            (await ExportAsync()).Should().NotContain("singleton_leader_election_errors_total", "nothing has created it yet in this context");

            var diagnosticsType = operatorAssembly.GetType(typeof(LeaderElectionDiagnostics).FullName!, throwOnError: true)!;
            var logger = Activator.CreateInstance(typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>).MakeGenericType(diagnosticsType));
            Activator.CreateInstance(diagnosticsType, TimeProvider.System, logger);

            (await ExportAsync()).Split('\n').Should().Contain("singleton_leader_election_errors_total 0");
        }
        finally
        {
            context.Unload();
        }

        return new WeakReference(context);
    }

    /// <summary>Loads the operator and prometheus-net again, sharing everything else with the tests.</summary>
    private sealed class FreshOperatorContext() : System.Runtime.Loader.AssemblyLoadContext(isCollectible: true)
    {
        private static readonly string[] Fresh = [typeof(LeaderElectionDiagnostics).Assembly.GetName().Name!, typeof(Prometheus.Metrics).Assembly.GetName().Name!];

        protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName name) =>
            Fresh.Contains(name.Name) ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name.Name + ".dll")) : null;
    }
}

/// <summary>Tests that assert exact values of the process-wide leader-election error counter.</summary>
[CollectionDefinition(nameof(LeaderElectionErrorsCounter), DisableParallelization = true)]
public sealed class LeaderElectionErrorsCounter;
