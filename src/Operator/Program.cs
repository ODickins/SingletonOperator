using k8s.Models;
using KubeOps.Abstractions.Builder;
using KubeOps.Operator;
using SingletonOperator.Controllers;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using SingletonOperator.Hosting;
using SingletonOperator.Watchers;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o => o.UseUtcTimestamp = true);

builder.Services.AddSingleton(TimeProvider.System);
// Operator-wide node-loss recovery defaults (Helm values nodeLossRecovery.*). Invalid values stop
// the operator at startup instead of silently falling back.
builder.Services.AddSingleton(NodeLossRecoveryPolicy.FromEnvironment(Environment.GetEnvironmentVariable));
builder.Services.AddSingleton<ReconcileHeartbeat>();
builder.Services.AddSingleton<OperatorMetrics>();
builder.Services.AddSingleton<ReconcileLivenessMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReconcileLivenessMonitor>());
builder.Services
    .AddKubernetesOperator(settings =>
    {
        // Name prefixes the leader-election Lease (<name>-leader). The Lease lives in the operator's
        // own namespace (POD_NAMESPACE / in-cluster config). settings.Namespace stays unset: in KubeOps
        // it limits the watch to one namespace, and Singletons live in any namespace.
        settings.Name = Environment.GetEnvironmentVariable("OPERATOR_NAME") ?? "singleton-operator";
        settings.LeaderElectionType = LeaderElectionType.Single;
        settings.EnableMetrics = true;
    })
    .AddController<SingletonController, V1Singleton>();

builder.Services.AddHostedService<OwnedResourceWatcher<V1Pod>>();
builder.Services.AddHostedService<OwnedResourceWatcher<V1PersistentVolumeClaim>>();
builder.Services.AddHostedService<ProbeServer>();

await builder.Build().RunAsync();
