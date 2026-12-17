using k8s.LeaderElection;
using Microsoft.Extensions.DependencyInjection;

namespace SingletonOperator.Tests;

/// <summary>
/// Real <see cref="LeaderElector"/>s over an in-memory lock, so leader gating is tested against the
/// same IsLeader() the operator calls, without a Lease object or real waiting.
/// </summary>
internal static class Leadership
{
    /// <summary>A service provider without a LeaderElector: the code treats that as leading.</summary>
    public static IServiceProvider NoElection() => new ServiceCollection().BuildServiceProvider();

    /// <summary>A service provider whose LeaderElector has never acquired the lock (a standby).</summary>
    public static IServiceProvider Standby() => With(new LeaderElector(Config(new InMemoryLock("me"))));

    /// <summary>A service provider whose LeaderElector holds the lock.</summary>
    public static async Task<IServiceProvider> LeaderAsync(CancellationToken ct)
    {
        var elector = new LeaderElector(Config(new InMemoryLock("me")));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        elector.OnStartedLeading += () => started.TrySetResult();

        // Acquiring an unheld in-memory lock succeeds on the first try; the renew loop then waits
        // an hour (RetryPeriod), longer than any test, and stops with the test's token.
        _ = elector.RunUntilLeadershipLostAsync(ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        return With(elector);
    }

    /// <summary>
    /// A LeaderElector that holds the lock and that a test can make lose it (another replica takes the
    /// Lease) and win it back. It renews every few milliseconds and stops leading about a second after the
    /// takeover (RenewDeadline); each step waits for the elector's own OnStoppedLeading /
    /// OnStartedLeading, never for a fixed time.
    /// </summary>
    public static async Task<SwitchableElection> SwitchableLeaderAsync(CancellationToken ct)
    {
        var @lock = new InMemoryLock("me");
        var elector = new LeaderElector(new LeaderElectionConfig(@lock)
        {
            LeaseDuration = TimeSpan.FromHours(1),

            // Once another replica holds the Lease every renew fails, and the elector stops leading when
            // RenewDeadline passes without a successful renew. A second is short enough for a test, yet long
            // enough that a renew delayed by a loaded machine does not end leadership on its own (which,
            // before LoseAsync subscribes, would make it wait for an OnStoppedLeading that already fired).
            RenewDeadline = TimeSpan.FromSeconds(1),
            RetryPeriod = TimeSpan.FromMilliseconds(10),
        });
        var election = new SwitchableElection(elector, @lock, With(elector), CancellationTokenSource.CreateLinkedTokenSource(ct));
        await election.RegainAsync();
        return election;
    }

    internal sealed class SwitchableElection(LeaderElector elector, InMemoryLock @lock, IServiceProvider services, CancellationTokenSource stop) : IAsyncDisposable
    {
        /// <summary>
        /// A safety net, not a wait: each step normally finishes in milliseconds (a loss in about
        /// RenewDeadline), so a genuine hang is reported quickly instead of after the test's own timeout.
        /// </summary>
        private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

        private CancellationToken Ct => stop.Token;

        public IServiceProvider Services => services;

        /// <summary>Stops the renew loop, which otherwise runs every few milliseconds until the test run ends.</summary>
        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            stop.Dispose();
        }

        /// <summary>Another replica takes the Lease; returns once this elector has stopped leading.</summary>
        public async Task LoseAsync()
        {
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnStopped() => stopped.TrySetResult();
            elector.OnStoppedLeading += OnStopped;
            try
            {
                @lock.TakeOver("someone-else");
                await stopped.Task.WaitAsync(StepTimeout, Ct);
            }
            finally
            {
                elector.OnStoppedLeading -= OnStopped;
            }
        }

        /// <summary>The Lease is free again and this elector acquires it; returns once it leads.</summary>
        public async Task RegainAsync()
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnStarted() => started.TrySetResult();
            elector.OnStartedLeading += OnStarted;
            try
            {
                @lock.Release();
                _ = elector.RunUntilLeadershipLostAsync(Ct);
                await started.Task.WaitAsync(StepTimeout, Ct);
            }
            finally
            {
                elector.OnStartedLeading -= OnStarted;
            }
        }
    }

    private static ServiceProvider With(LeaderElector elector) =>
        new ServiceCollection().AddSingleton(elector).BuildServiceProvider();

    private static LeaderElectionConfig Config(ILock @lock) => new(@lock)
    {
        LeaseDuration = TimeSpan.FromHours(3),
        RenewDeadline = TimeSpan.FromHours(2),
        RetryPeriod = TimeSpan.FromHours(1),
    };

    /// <summary>
    /// Behaves like the library's LeaseLock: every write bumps a version (the Lease's resourceVersion),
    /// GetAsync remembers the version it read, and UpdateAsync is a replace guarded by that version, so
    /// it fails when anything wrote the record since it was read. Without that guard a renew that read
    /// the record just before <see cref="TakeOver"/> would write this identity back over the takeover,
    /// and the elector would keep leading.
    /// </summary>
    internal sealed class InMemoryLock(string identity) : ILock
    {
        private readonly Lock _gate = new();
        private LeaderElectionRecord? _record;
        private long _version;
        private long _readVersion = -1;

        public string Identity => identity;

        public Task<LeaderElectionRecord> GetAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_record is null)
                {
                    return Task.FromException<LeaderElectionRecord>(Api.Error(System.Net.HttpStatusCode.NotFound));
                }

                _readVersion = _version;
                return Task.FromResult(_record);
            }
        }

        public Task<bool> CreateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_record is not null)
                {
                    return Task.FromResult(false);
                }

                Write(record);
                _readVersion = _version;
                return Task.FromResult(true);
            }
        }

        public Task<bool> UpdateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                // A replace of a deleted Lease, or one carrying a stale resourceVersion, is a conflict.
                if (_record is null || _readVersion != _version)
                {
                    return Task.FromResult(false);
                }

                Write(record);
                _readVersion = _version;
                return Task.FromResult(true);
            }
        }

        /// <summary>Another holder renews the Lease now, for an hour.</summary>
        public void TakeOver(string holder)
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                Write(new LeaderElectionRecord { HolderIdentity = holder, LeaseDurationSeconds = 3600, AcquireTime = now, RenewTime = now });
            }
        }

        /// <summary>The Lease no longer exists, so the next acquire attempt creates it.</summary>
        public void Release()
        {
            lock (_gate)
            {
                _record = null;
                _version++;
            }
        }

        private void Write(LeaderElectionRecord record)
        {
            _record = record;
            _version++;
        }

        public string Describe() => $"in-memory/{identity}";
    }
}
