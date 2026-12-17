using System.Threading.Channels;
using k8s;
using k8s.LeaderElection;
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using SingletonOperator.Controllers;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Hosting;

/// <summary>
/// Keeps node-loss recovery going for Singletons that are being deleted with foreground propagation
/// (<c>kubectl delete --cascade=foreground</c>, or an API delete with propagationPolicy Foreground).
/// The garbage collector keeps such a Singleton until its pod is gone, and a pod on a lost node never
/// goes by itself. KubeOps never reconciles a Singleton once it has a deletionTimestamp (its
/// finalizer path takes over, and does nothing for the foregroundDeletion finalizer), so without this
/// the Singleton would stay Terminating until a human removed the pod.
/// <para>
/// A Singleton under foreground deletion is found two ways. <see cref="Notify"/> is called by the
/// pod and claim watch (<see cref="Watchers.OwnedResourceWatcher{TResource}"/>) when an event leads
/// to such a Singleton: the garbage collector deletes the pod right after it marks the Singleton, so
/// this usually finds it within seconds. As a backstop (a missed or failed watch event, a standby
/// that just became leader), all Singletons are listed every <see cref="ListEvery"/>, in pages.
/// Each one found is reconciled through <see cref="SingletonController.ReconcileDeletingAsync"/>
/// every <see cref="Interval"/>, or sooner when its recovery deadline is nearer. That reconcile only
/// ever force-deletes the Singleton's own pod, under its nodeLossRecovery opt-in and the same gates
/// as a live Singleton, and otherwise only writes status. Only the leader acts, and all reconciles
/// run one after another on this service's own loop: a signal only wakes that loop.
/// </para>
/// </summary>
public sealed partial class ForegroundDeletionRecovery(
    IKubernetesClient client,
    IServiceProvider services,
    TimeProvider clock,
    ILogger<ForegroundDeletionRecovery> logger) : BackgroundService
{
    /// <summary>How often a Singleton under foreground deletion is looked at, at most, unless its deadline is nearer.</summary>
    internal static readonly TimeSpan Interval = SingletonReconciler.RequeueBlocked;

    /// <summary>
    /// How often all Singletons are listed to find the ones under foreground deletion that no watch
    /// event reported. Between lists only the ones already found are read again, so a cluster with
    /// nothing being deleted costs one list per interval. A pod under foreground deletion is never
    /// force-deleted earlier than the recovery timeout after its deletion, so finding it this late
    /// costs little.
    /// </summary>
    internal static readonly TimeSpan ListEvery = TimeSpan.FromMinutes(2);

    /// <summary>Singletons per page of that list, so a large cluster is never read in one response.</summary>
    internal const int ListPageSize = 200;

    private readonly Dictionary<(string Namespace, string Name), string> _deleting = [];
    private readonly Channel<Found> _signals = Channel.CreateUnbounded<Found>();
    // Times on the monotonic clock (time since this service was created), not the wall clock: a
    // wall-clock step back (NTP correction, VM resume) must not postpone the next pass or list by
    // the size of the step. The injected TimeProvider still drives it, so tests can move it.
    private readonly long _origin = clock.GetTimestamp();
    private TimeSpan? _listedAt;
    private TimeSpan? _dueAt;

    /// <summary>
    /// Reports a Singleton seen through a watch event. If it is under foreground deletion and not
    /// already known, the loop wakes and reconciles it at once. Thread-safe and never blocks; the
    /// Singleton is read again before anything is done with it.
    /// </summary>
    public void Notify(V1Singleton singleton)
    {
        if (SingletonReconciler.IsForegroundDeleting(singleton))
        {
            _signals.Writer.TryWrite(new Found(singleton.Namespace(), singleton.Name(), singleton.Uid()));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = Interval;
            try
            {
                delay = await SweepAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                LogSweepFailed(e);
            }

            await WaitAsync(delay, stoppingToken);
        }
    }

    /// <summary>Signals not yet taken by a pass, for the unit tests.</summary>
    internal int PendingSignals => _signals.Reader.Count;

    /// <summary>Waits for <paramref name="delay"/> or the next <see cref="Notify"/>, whichever comes first.</summary>
    internal async Task WaitAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var timer = Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, clock, wake.Token);
        var signal = _signals.Reader.WaitToReadAsync(wake.Token).AsTask();
        await Task.WhenAny(timer, signal);
        await wake.CancelAsync();
        await Task.WhenAll(timer, signal).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>
    /// One pass. Separate from the loop so the unit tests can drive it with a fake clock. A pass
    /// woken by a signal before the next pass is due only looks at the newly reported Singletons.
    /// </summary>
    /// <returns>When to run the next pass.</returns>
    internal async Task<TimeSpan> SweepAsync(CancellationToken ct)
    {
        var signalled = new List<Found>();
        while (_signals.Reader.TryRead(out var found))
        {
            signalled.Add(found);
        }

        if (!IsLeader())
        {
            // A replica that becomes leader later starts from a fresh list.
            _deleting.Clear();
            _listedAt = null;
            _dueAt = null;
            return Interval;
        }

        var now = clock.GetElapsedTime(_origin);
        var due = _dueAt is null || now >= _dueAt;
        // A Singleton already known is looked at when its pass is due; pod events for it change nothing.
        // One entry per name (the latest report): it is read by name, so more would reconcile it twice.
        var reported = signalled
            .Where(f => !(_deleting.TryGetValue((f.Namespace, f.Name), out var uid) && uid == f.Uid))
            .Reverse()
            .DistinctBy(f => (f.Namespace, f.Name))
            .ToList();
        if (!due && reported.Count == 0)
        {
            return _dueAt!.Value - now;
        }

        List<V1Singleton> candidates;
        if (!due)
        {
            candidates = await ReadAgainAsync(reported, ct);
        }
        else
        {
            foreach (var f in reported)
            {
                _deleting[(f.Namespace, f.Name)] = f.Uid;
            }

            var listed = _listedAt is null || now - _listedAt >= ListEvery ? await TryListDeletingAsync(ct) : null;
            if (listed is not null)
            {
                _listedAt = now;
                _deleting.Clear();
                candidates = listed;
            }
            else
            {
                // Not due for a list, or the list failed: the known ones are read again (none is
                // dropped because a list failed), and the list is tried again on the next pass.
                candidates = await ReadAgainAsync([.. _deleting.Select(e => new Found(e.Key.Namespace, e.Key.Name, e.Value))], ct);
            }
        }

        var nextAt = now + await ReconcileAllAsync(candidates, ct);
        var dueAt = due || _dueAt is not { } scheduled || nextAt < scheduled ? nextAt : scheduled;
        _dueAt = dueAt;
        return dueAt - now;
    }

    /// <summary>
    /// The Singletons under foreground deletion, from a paged cluster-wide list, or null if any page
    /// failed: a partial list cannot tell that the others are not being deleted.
    /// </summary>
    private async Task<List<V1Singleton>?> TryListDeletingAsync(CancellationToken ct)
    {
        var found = new List<V1Singleton>();
        string? next = null;
        try
        {
            do
            {
                var page = await client.ApiClient.CustomObjects.ListClusterCustomObjectAsync<EntityList<V1Singleton>>(
                    SingletonConstants.Group, SingletonConstants.Version, SingletonConstants.Plural,
                    continueParameter: next, limit: ListPageSize, cancellationToken: ct)
                    ?? throw new InvalidOperationException("The Singleton list response was empty.");
                found.AddRange((page.Items ?? []).Where(SingletonReconciler.IsForegroundDeleting));
                next = page.Metadata?.ContinueProperty;
            }
            while (!string.IsNullOrEmpty(next));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            LogListFailed(e);
            return null;
        }

        return found;
    }

    /// <summary>Fresh copies of these Singletons, keeping the ones still under foreground deletion.</summary>
    private async Task<List<V1Singleton>> ReadAgainAsync(IReadOnlyList<Found> singletons, CancellationToken ct)
    {
        var candidates = new List<V1Singleton>();
        foreach (var (ns, name, uid) in singletons)
        {
            try
            {
                // A fresh copy: the one found by the list or the watch may be minutes old.
                var fresh = await client.GetAsync<V1Singleton>(name, ns, ct);
                if (fresh is not null && SingletonReconciler.IsForegroundDeleting(fresh))
                {
                    candidates.Add(fresh);
                }
                else
                {
                    _deleting.Remove((ns, name));
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Kept (or, if only just reported, now known): it is tried again on the next pass.
                _deleting.TryAdd((ns, name), uid);
                LogReadFailed(e, ns, name);
            }
        }

        return candidates;
    }

    /// <returns>When the soonest of them wants to be looked at again, at most <see cref="Interval"/>.</returns>
    private async Task<TimeSpan> ReconcileAllAsync(List<V1Singleton> candidates, CancellationToken ct)
    {
        var next = Interval;
        foreach (var singleton in candidates)
        {
            _deleting[(singleton.Namespace(), singleton.Name())] = singleton.Uid();
            if (!IsLeader())
            {
                break;
            }

            using var scope = services.CreateScope();
            var controller = scope.ServiceProvider.GetRequiredService<IEntityController<V1Singleton>>() as SingletonController
                ?? throw new InvalidOperationException($"The {nameof(V1Singleton)} controller is not a {nameof(SingletonController)}.");

            // Never throws: failures are logged, reported and retried like any reconcile.
            var result = await controller.ReconcileDeletingAsync(singleton, ct);
            if (result.RequeueAfter is { } after && after < next)
            {
                next = after < SingletonReconciler.RequeueFast ? SingletonReconciler.RequeueFast : after;
            }
        }

        return next;
    }

    private bool IsLeader() => services.GetService<LeaderElector>()?.IsLeader() ?? true;

    private readonly record struct Found(string Namespace, string Name, string Uid);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Foreground-deletion sweep failed; retrying")]
    private partial void LogSweepFailed(Exception e);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not list Singletons to find those under foreground deletion; reading the known ones again and retrying the list")]
    private partial void LogListFailed(Exception e);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read Singleton {Namespace}/{Name} under foreground deletion; retrying")]
    private partial void LogReadFailed(Exception e, string @namespace, string name);
}
