using System.Collections.Concurrent;

namespace SingletonOperator.Controllers;

/// <summary>
/// The failed pod each Singleton is holding because its failure could not be recorded in status
/// (see SingletonController.RecordFailureFirstAsync), and when this operator first held it.
/// </summary>
/// <remarks>
/// <para>
/// The time is the operator's own, so the hold is bounded by the operator's clock as well as by the
/// pod's kubelet timestamps: a node whose clock runs ahead would otherwise make every pass see a pod
/// that "just ended" and hold it again for the full back-off. It also keeps the Warning event to once
/// per pod rather than once per retry.
/// </para>
/// <para>
/// In memory and per process: a restarted operator or a new leader starts empty, which costs one more
/// event and at most one more back-off of hold, never an unbounded one. A DI singleton rather than a
/// static, so each test gets its own and entries can be dropped when a Singleton is deleted.
/// </para>
/// </remarks>
public sealed class FailureHolds
{
    // Keyed by Singleton UID.
    private readonly ConcurrentDictionary<string, Entry> _held = new(StringComparer.Ordinal);

    /// <summary>When the hold of <paramref name="podUid"/> started, or null when this pod is not held.</summary>
    public DateTime? HeldSince(string singletonUid, string podUid) =>
        _held.TryGetValue(singletonUid, out var entry) && entry.PodUid == podUid ? entry.Since : null;

    /// <summary>Starts holding <paramref name="podUid"/> at <paramref name="now"/>, unless it is already held.</summary>
    /// <returns>True when the hold starts now (publish its event); false when it was already held.</returns>
    public bool Start(string singletonUid, string podUid, DateTime now)
    {
        var added = new Entry(podUid, now, Expired: false);
        var stored = _held.AddOrUpdate(singletonUid, added, (_, existing) => existing.PodUid == podUid ? existing : added);
        return ReferenceEquals(stored, added);
    }

    /// <summary>
    /// Marks the hold of <paramref name="podUid"/> as run out: the pod is deleted although its
    /// failure is not recorded. The entry stays (with its start time) until the pod is gone, so a
    /// delete that fails and is retried neither holds again nor publishes again.
    /// </summary>
    /// <returns>True when the pod is replaced unrecorded for the first time (publish its event): it was not held, or its hold had not yet run out.</returns>
    public bool Expire(string singletonUid, string podUid)
    {
        if (!_held.TryGetValue(singletonUid, out var entry) || entry.PodUid != podUid)
        {
            return true;
        }

        return !entry.Expired && _held.TryUpdate(singletonUid, entry with { Expired = true }, entry);
    }

    /// <summary>Ends the hold of <paramref name="podUid"/>; a hold of another pod is left alone.</summary>
    public void End(string singletonUid, string podUid)
    {
        if (_held.TryGetValue(singletonUid, out var entry) && entry.PodUid == podUid)
        {
            _held.TryRemove(new KeyValuePair<string, Entry>(singletonUid, entry));
        }
    }

    /// <summary>Forgets whatever the Singleton was holding: it was deleted, or it no longer deletes a failed pod.</summary>
    public void Forget(string singletonUid) => _held.TryRemove(singletonUid, out _);

    internal int Count => _held.Count;

    private sealed record Entry(string PodUid, DateTime Since, bool Expired);
}
