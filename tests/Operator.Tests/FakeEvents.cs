using k8s;
using k8s.Models;
using KubeOps.Abstractions.Events;

namespace SingletonOperator.Tests;

/// <summary>Records the events the controller publishes; can be told to fail.</summary>
internal sealed class FakeEvents : IEventPublisherFactory
{
    private readonly Lock _gate = new();
    private readonly List<(string Reason, string Message, EventType Type)> _published = [];

    /// <summary>When set, every publish throws this instead of recording.</summary>
    public Func<Exception>? Error { get; set; }

    public IReadOnlyList<(string Reason, string Message, EventType Type)> Published
    {
        get
        {
            lock (_gate)
            {
                return [.. _published];
            }
        }
    }

    public IReadOnlyList<string> Reasons => [.. Published.Select(e => e.Reason)];

    public EventPublisher Create() => (IKubernetesObject<V1ObjectMeta> entity, string reason, string message, EventType type, CancellationToken ct) =>
    {
        if (Error is { } error)
        {
            throw error();
        }

        lock (_gate)
        {
            _published.Add((reason, message, type));
        }

        return Task.CompletedTask;
    };
}
