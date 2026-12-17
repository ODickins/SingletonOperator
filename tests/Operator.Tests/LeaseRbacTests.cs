using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using k8s;
using k8s.LeaderElection;
using KubeOps.Abstractions.Builder;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using KubeOps.Operator.LeaderElection;
using Microsoft.Extensions.DependencyInjection;
using SingletonOperator.Hosting;

namespace SingletonOperator.Tests;

/// <summary>
/// The chart's leader-election Role grants create on leases plus get/update on one Lease name,
/// "&lt;OPERATOR_NAME&gt;-leader" (build/lint-chart.ps1 checks the chart side). This checks the operator
/// side: the real elector, built by the factory the operator registers (DiagnosedLeaderElectorFactory,
/// which mirrors KubeOps' own) from settings.Name, only reads, creates and replaces exactly that Lease in
/// its own namespace, and never lists, watches or patches.
/// </summary>
public sealed class LeaseRbacTests : IDisposable
{
    private const string LeasePath = "/apis/coordination.k8s.io/v1/namespaces/operator/leases";

    private readonly FakeKubernetesClient _client = new();

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Leader_election_only_gets_creates_and_replaces_the_operators_own_Lease()
    {
        // The factory the operator registers in place of KubeOps' own (Program.cs).
        await RunElectorAsync(_client, diagnosed: true, renewals: 2);

        var leaseCalls = _client.Http.Calls.Where(c => c.PathAndQuery.Contains("/leases", StringComparison.Ordinal)).ToList();
        leaseCalls.Select(c => c.Method.Method).Distinct().Should().BeEquivalentTo(["GET", "POST", "PUT"]);
        leaseCalls.Where(c => c.Method == HttpMethod.Post).Should().OnlyContain(c => c.PathAndQuery == LeasePath);
        leaseCalls.Where(c => c.Method != HttpMethod.Post).Should().OnlyContain(c => c.PathAndQuery == $"{LeasePath}/release-singleton-operator-leader");
    }

    /// <summary>
    /// DiagnosedLeaderElectorFactory copies KubeOps' KubernetesLeaderElectorFactory. KubeOps' factory is
    /// internal, so it is resolved through ILeaderElectorFactory from a provider without
    /// AddLeaderElectionDiagnostics, and both electors run against the same fake Lease API. If a KubeOps
    /// upgrade changes its identity scheme, the Lease or how the settings reach it, this fails. The renew
    /// deadline and retry period are not in the Lease, so they cannot be compared here.
    /// </summary>
    [Fact]
    public async Task The_operators_elector_creates_the_same_Lease_as_KubeOps_own()
    {
        using var kubeOpsClient = new FakeKubernetesClient();

        var kubeOps = await RunElectorAsync(kubeOpsClient, diagnosed: false, renewals: 0);
        var ours = await RunElectorAsync(_client, diagnosed: true, renewals: 0);

        kubeOps.Factory.Name.Should().Be("KubernetesLeaderElectorFactory", "this must run KubeOps' own factory");
        ours.Factory.Should().Be<DiagnosedLeaderElectorFactory>();
        ours.CreatePath.Should().Be(kubeOps.CreatePath);
        Pinned(ours.Created).Should().Be(Pinned(kubeOps.Created));
        // A non-default duration, to show the setting reaches the Lease and is not a shared default.
        Pinned(ours.Created).Should().Be((Environment.MachineName, 37L, "operator", "release-singleton-operator-leader"));
    }

    private static (string? Holder, long? DurationSeconds, string? Namespace, string? Name) Pinned(JsonNode lease) => (
        lease["spec"]?["holderIdentity"]?.GetValue<string>(),
        lease["spec"]?["leaseDurationSeconds"]?.GetValue<long>(),
        lease["metadata"]?["namespace"]?.GetValue<string>(),
        lease["metadata"]?["name"]?.GetValue<string>());

    /// <summary>
    /// Runs the elector built by the registered factory (ours, or KubeOps' own when
    /// <paramref name="diagnosed"/> is false) against a minimal Lease API for one Lease, which does not
    /// exist until the elector creates it, until it has created it and renewed it
    /// <paramref name="renewals"/> times.
    /// </summary>
    private static async Task<(Type Factory, string CreatePath, JsonNode Created)> RunElectorAsync(FakeKubernetesClient client, bool diagnosed, int renewals)
    {
        var version = 0;
        string? stored = null;
        client.Http.Respond = call =>
        {
            if (!call.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal))
            {
                return null;
            }

            if (call.Method == HttpMethod.Get)
            {
                return stored is null
                    ? (HttpStatusCode.NotFound, Api.StatusBody(HttpStatusCode.NotFound, "leases not found"))
                    : (HttpStatusCode.OK, stored);
            }

            if (call.Method == HttpMethod.Post || call.Method == HttpMethod.Put)
            {
                var lease = JsonNode.Parse(call.Body!)!;
                lease["metadata"]!["resourceVersion"] = (++version).ToString(System.Globalization.CultureInfo.InvariantCulture);
                stored = lease.ToJsonString();
                return (call.Method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK, stored);
            }

            return (HttpStatusCode.MethodNotAllowed, Api.StatusBody(HttpStatusCode.MethodNotAllowed, "not served"));
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKubernetesOperator(settings =>
        {
            settings.Name = "release-singleton-operator";
            settings.LeaderElectionType = LeaderElectionType.Single;
            settings.EnableMetrics = false;
            settings.LeaderElectionLeaseDuration = TimeSpan.FromSeconds(37);
            settings.LeaderElectionRetryPeriod = TimeSpan.FromMilliseconds(20);
        });
        if (diagnosed)
        {
            services.AddLeaderElectionDiagnostics();
        }

        services.AddSingleton<IKubernetesClient>(client);
        services.AddSingleton(client.ApiClient);
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<ILeaderElectorFactory>();
        // The elector the operator runs.
        using var elector = provider.GetRequiredService<LeaderElector>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = elector.RunUntilLeadershipLostAsync(cts.Token);
        bool Calls(HttpMethod method, int count) =>
            client.Http.Calls.Count(c => c.Method == method && c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal)) >= count;
        while (!Calls(HttpMethod.Post, 1) || !Calls(HttpMethod.Put, renewals) || !elector.IsLeader())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, cts.Token);
        }

        await cts.CancelAsync();
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
        }

        var create = client.Http.Calls.First(c => c.Method == HttpMethod.Post && c.PathAndQuery.StartsWith(LeasePath, StringComparison.Ordinal));
        return (factory.GetType(), create.PathAndQuery, JsonNode.Parse(create.Body!)!);
    }
}
