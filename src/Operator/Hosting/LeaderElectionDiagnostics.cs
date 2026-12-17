using System.Net;
using k8s;
using k8s.Autorest;
using k8s.LeaderElection;
using k8s.LeaderElection.ResourceLock;
using k8s.Models;
using KubeOps.Abstractions.Builder;
using KubeOps.KubernetesClient;
using KubeOps.Operator.LeaderElection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Prometheus;
using SingletonOperator.Controllers;

namespace SingletonOperator.Hosting;

/// <summary>
/// Reports leader-election requests that fail, which KubeOps and KubernetesClient mostly leave silent. A
/// replica that is not leading makes no other API call (the watchers and the queue wait for
/// leadership), so without this an operator whose requests get no answer (a NetworkPolicy that drops
/// them) or that is refused its Lease (a Role naming another Lease, a missing create grant) writes
/// nothing at all while no Singleton is reconciled. A connection error that fails fast (refused, DNS)
/// is the exception: it escapes the elector and KubeOps' LeaderElectionBackgroundService already logs it
/// at Error level ("Failed to hold leadership"), so it gets that line as well as this class's Warning.
/// </summary>
/// <remarks>
/// <para>
/// Failures come from <see cref="DiagnosedLeaseLock"/>, which wraps the Lease lock the elector uses,
/// rather than from <see cref="LeaderElector.OnError"/>: the elector only raises OnError for a failed
/// read. A refused create or replace is caught inside <see cref="MetaObjectLock{T}"/> and only raises the
/// lock's own OnHttpError, and an attempt the elector abandons as too slow (an API server that does
/// not answer) ends cancelled, which OnError never reports.
/// </para>
/// <para>
/// The elector retries every couple of seconds, so a lasting failure is logged as a Warning at most once
/// per <see cref="WarningInterval"/>, counting the failures in between, and every failure is counted in
/// <c>singleton_leader_election_errors_total</c>. Once a request succeeds after a warning, one
/// Information line says so.
/// </para>
/// </remarks>
public sealed partial class LeaderElectionDiagnostics(TimeProvider clock, ILogger<LeaderElectionDiagnostics> logger)
{
    /// <summary>The least time between two failure warnings.</summary>
    internal static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    internal static readonly Counter Errors = Metrics.CreateCounter(
        "singleton_leader_election_errors_total",
        "Leader-election requests for the operator's Lease that failed: refused by the API server (e.g. HTTP 403), not answered in time, or unable to reach it. Losing a race to another replica (HTTP 409) is not counted.");

    /// <summary>
    /// Exports the counter at 0 as soon as the first instance is built, which the elector factory does
    /// at startup on every replica. Without a static constructor the field would only be initialised by
    /// the first failure, and a series that appears at its final value never shows an increase, so
    /// rate() and increase() alerts would miss a short outage.
    /// </summary>
    static LeaderElectionDiagnostics() => Errors.Publish();

    private readonly Lock _gate = new();
    private DateTimeOffset? _lastWarning;
    private int _suppressed;
    private bool _warnedSinceRecovery;

    /// <param name="request">What was asked, e.g. "get Lease singleton-system/singleton-operator-leader".</param>
    /// <param name="error">Why it failed, e.g. "HTTP 403: leases ... is forbidden".</param>
    public void Failed(string request, string error)
    {
        Errors.Inc();
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_lastWarning is { } last && now - last < WarningInterval)
            {
                _suppressed++;
                return;
            }

            var suppressed = _suppressed;
            _suppressed = 0;
            _lastWarning = now;
            _warnedSinceRecovery = true;
            LogFailed(request, error, suppressed, (int)WarningInterval.TotalSeconds);
        }
    }

    /// <summary>A request reached the API server and got an answer leader election expects.</summary>
    public void Succeeded(string request)
    {
        lock (_gate)
        {
            if (!_warnedSinceRecovery)
            {
                return;
            }

            // Not reset: requests can alternate (a read that works, a replace that is refused), and
            // the next warning still waits out the interval, so that costs at most two lines a minute.
            _warnedSinceRecovery = false;
            var suppressed = _suppressed;
            _suppressed = 0;
            LogRecovered(request, suppressed);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Leader election: {Request} failed: {Error}. While this lasts this replica cannot lead or take over from a lost leader, and if no replica can reach its Lease no Singleton is reconciled. {Suppressed} more failures since the previous warning; logged at most once every {IntervalSeconds}s, all counted in singleton_leader_election_errors_total")]
    private partial void LogFailed(string request, string error, int suppressed, int intervalSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Leader election: {Request} succeeded again ({Suppressed} more failures since the previous warning)")]
    private partial void LogRecovered(string request, int suppressed);
}

/// <summary>
/// The Lease lock KubeOps' own elector factory builds, wrapped so that every request's outcome reaches
/// <see cref="LeaderElectionDiagnostics"/>. It changes nothing the elector sees: results, exceptions and
/// timing pass through unchanged, and every report goes through <see cref="Report"/>, so a fault in the
/// diagnostics can never replace the elector's result or exception.
/// </summary>
internal sealed class DiagnosedLeaseLock : ILock
{
    private readonly LeaseLock _inner;
    private readonly LeaderElectionDiagnostics _diagnostics;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _answerWithin;

    /// <summary>
    /// The request in progress on this async flow. OnHttpError is raised inside the inner lock's call,
    /// so it sees the state of the request that failed even when abandoned attempts overlap.
    /// </summary>
    private readonly AsyncLocal<Request?> _current = new();

    /// <param name="answerWithin">
    /// How long a request may go unanswered before it is reported, without waiting for the HTTP
    /// client's own timeout (100 s by default). The elector abandons such an attempt and starts another,
    /// and the abandoned one ends cancelled, which nothing else would report.
    /// </param>
    public DiagnosedLeaseLock(LeaseLock inner, LeaderElectionDiagnostics diagnostics, TimeProvider clock, TimeSpan answerWithin)
    {
        _inner = inner;
        _diagnostics = diagnostics;
        _clock = clock;
        _answerWithin = answerWithin;
        _inner.OnHttpError += e => _current.Value?.HttpError = e;
    }

    public string Identity => _inner.Identity;

    public string Describe() => _inner.Describe();

    public Task<LeaderElectionRecord> GetAsync(CancellationToken cancellationToken = default) =>
        ObserveAsync("get", () => _inner.GetAsync(cancellationToken), _ => true, cancellationToken);

    public Task<bool> CreateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default) =>
        ObserveAsync("create", () => _inner.CreateAsync(record, cancellationToken), created => created, cancellationToken);

    public Task<bool> UpdateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default) =>
        ObserveAsync("update", () => _inner.UpdateAsync(record, cancellationToken), updated => updated, cancellationToken);

    /// <param name="answered">
    /// Whether the result is a success. Create and update return false when the inner lock caught an
    /// HTTP error, which <see cref="Request.HttpError"/> then holds.
    /// </param>
    private async Task<T> ObserveAsync<T>(string verb, Func<Task<T>> call, Func<T, bool> answered, CancellationToken ct)
    {
        var description = $"{verb} Lease {_inner.Describe()}";
        var request = new Request();
        _current.Value = request;
        using var deadline = new CancellationTokenSource(_answerWithin, _clock);
        await using var unanswered = deadline.Token.Register(() =>
        {
            if (!ct.IsCancellationRequested && request.TryReport())
            {
                Report(() => _diagnostics.Failed(description, $"no answer within {_answerWithin.TotalSeconds:0.#}s"));
            }
        });

        T result;
        try
        {
            result = await call();
        }
        catch (HttpOperationException e) when (e.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            // The Lease does not exist yet: the elector creates it next.
            Report(() => _diagnostics.Succeeded(description));
            throw;
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            if (request.TryReport())
            {
                Report(() => _diagnostics.Failed(description, Describe(e)));
            }

            throw;
        }

        if (answered(result))
        {
            Report(() => _diagnostics.Succeeded(description));
        }
        else if (request.HttpError is { } error)
        {
            if (error.Response?.StatusCode is HttpStatusCode.Conflict)
            {
                // Another replica created or renewed the Lease first: an ordinary race, not a fault.
                Report(() => _diagnostics.Succeeded(description));
            }
            else if (request.TryReport())
            {
                Report(() => _diagnostics.Failed(description, Describe(error)));
            }
        }

        return result;
    }

    /// <summary>
    /// Runs a report and drops anything it throws. Reports run inside the catch blocks before
    /// <c>throw;</c>, after a result the elector is waiting for, and on the deadline timer's thread, where
    /// an exception would replace the elector's own exception or result, or crash the process. None is
    /// expected (the API message parser catches bad JSON, and a response body is never null), and there is
    /// nowhere safer to log one than the logger that would have failed, so losing the report is the price.
    /// </summary>
    private static void Report(Action report)
    {
        try
        {
            report();
        }
        catch (Exception)
        {
        }
    }

    private static string Describe(Exception e) => e switch
    {
        HttpOperationException { Response: { } response } http => $"HTTP {(int)response.StatusCode}: {SingletonController.ApiMessage(http)}",
        OperationCanceledException => $"no answer (the request timed out: {e.Message})",
        _ => $"{e.GetType().Name}: {e.Message}",
    };

    private sealed class Request
    {
        private int _reported;

        public HttpOperationException? HttpError { get; set; }

        /// <summary>True the first time only, so a request reported as unanswered is not reported again when it fails.</summary>
        public bool TryReport() => Interlocked.Exchange(ref _reported, 1) == 0;
    }
}

/// <summary>
/// The same elector as KubeOps' own factory (KubernetesLeaderElectorFactory in KubeOps 15: Lease
/// "&lt;settings.Name&gt;-leader" in the POD_NAMESPACE namespace, the pod's host name as identity, the
/// settings' timings), but over <see cref="DiagnosedLeaseLock"/>. LeaseRbacTests pins the requests it makes
/// and checks that it creates the same Lease as KubeOps' own factory, so a KubeOps upgrade that changes
/// the identity, the Lease or its duration fails the tests.
/// </summary>
internal sealed class DiagnosedLeaderElectorFactory(
    IKubernetes kubernetes,
    IKubernetesClient client,
    OperatorSettings settings,
    LeaderElectionDiagnostics diagnostics,
    TimeProvider clock) : ILeaderElectorFactory
{
    public LeaderElector CreateElector()
    {
        var lease = new LeaseLock(kubernetes, client.GetCurrentNamespace("POD_NAMESPACE"), settings.Name + "-leader", Environment.MachineName);
        return new LeaderElector(new LeaderElectionConfig(new DiagnosedLeaseLock(lease, diagnostics, clock, settings.LeaderElectionRenewDeadline))
        {
            LeaseDuration = settings.LeaderElectionLeaseDuration,
            RenewDeadline = settings.LeaderElectionRenewDeadline,
            RetryPeriod = settings.LeaderElectionRetryPeriod,
        });
    }
}

public static class LeaderElectionDiagnosticsExtensions
{
    /// <summary>
    /// Makes KubeOps' leader elector report failed Lease requests (<see cref="LeaderElectionDiagnostics"/>).
    /// Call after AddKubernetesOperator, whose elector factory this replaces.
    /// </summary>
    public static IServiceCollection AddLeaderElectionDiagnostics(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<LeaderElectionDiagnostics>();
        services.Replace(ServiceDescriptor.Singleton<ILeaderElectorFactory, DiagnosedLeaderElectorFactory>());
        return services;
    }
}
