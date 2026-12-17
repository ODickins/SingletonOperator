using System.Reflection;
using FluentAssertions;
using k8s.Models;
using KubeOps.Abstractions.Builder;
using KubeOps.Abstractions.Events;
using KubeOps.Abstractions.Rbac;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using SingletonOperator.Controllers;

namespace SingletonOperator.Tests;

/// <summary>
/// The operator's ClusterRole grants on events exactly what KubeOps' real event publisher does with
/// them, no more (least privilege) and no less (events would silently stop). The rules are generated
/// from the controller's [GenericRbac] attributes, so the test compares those attributes with the
/// calls the publisher makes against a fake client.
/// </summary>
public sealed class EventRbacTests : IDisposable
{
    private readonly FakeKubernetesClient _client = new();

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Event_rbac_grants_exactly_the_verbs_the_KubeOps_event_publisher_uses()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services
            .AddKubernetesOperator(settings =>
            {
                settings.Name = "singleton-operator";
                settings.LeaderElectionType = LeaderElectionType.None;
                settings.EnableMetrics = false;
            });
        // The real publisher (KubeOps' internal factory), talking to the fake client.
        services.AddSingleton<IKubernetesClient>(_client);
        await using var provider = services.BuildServiceProvider();
        var publish = provider.GetRequiredService<IEventPublisherFactory>().Create();

        var singleton = Scenarios.Singleton();
        // The first publish creates the event, the second bumps the count of the same one.
        await publish(singleton, "PodCreated", "Created pod kuma-abc", EventType.Normal, CancellationToken.None);
        await publish(singleton, "PodCreated", "Created pod kuma-abc", EventType.Normal, CancellationToken.None);

        var used = _client.Calls
            .Where(c => c.EndsWith($" {nameof(Corev1Event)}", StringComparison.Ordinal))
            .Select(c => c[..c.IndexOf(' ', StringComparison.Ordinal)])
            .ToHashSet();
        used.Should().BeEquivalentTo(["Get", "Create", "Update"], "the publisher reads, creates and replaces core/v1 Events");

        var granted = typeof(SingletonController).GetCustomAttributes<GenericRbacAttribute>()
            .Where(a => a.Resources.Contains("events"))
            .ToList();
        granted.Should().ContainSingle().Which.Groups.Should().Equal([""], "only core/v1 Events are written, never events.k8s.io");
        granted[0].Verbs.Should().Be(RbacVerb.Get | RbacVerb.Create | RbacVerb.Update);
    }
}
