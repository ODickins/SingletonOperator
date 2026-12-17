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
// Failed pods held while their failure cannot be recorded in status (SingletonController).
builder.Services.AddSingleton<FailureHolds>();
builder.Services.AddSingleton<ReconcileLivenessMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReconcileLivenessMonitor>());
builder.Services
    .AddKubernetesOperator(settings =>
    {
        // Name prefixes the leader-election Lease (<name>-leader). The Lease lives in the operator's
        // own namespace (POD_NAMESPACE / in-cluster config). The chart's leader-election Role grants
        // get/update on that one Lease name only (singleton-operator.leaseName in _helpers.tpl), so
        // OPERATOR_NAME must stay the chart's operatorName. settings.Namespace stays unset: in KubeOps
        // it limits the watch to one namespace, and Singletons live in any namespace.
        settings.Name = Environment.GetEnvironmentVariable("OPERATOR_NAME") ?? "singleton-operator";
        settings.LeaderElectionType = LeaderElectionType.Single;
        settings.EnableMetrics = true;
    })
    .AddController<SingletonController, V1Singleton>();
// KubeOps' elector reports almost no failure: without this, a replica refused its Lease or unable
// to reach the API server logs nothing. Replaces KubeOps' elector factory, so it comes after it.
builder.Services.AddLeaderElectionDiagnostics();

// KubeOps does not reconcile a Singleton being deleted; this keeps node-loss recovery going for one
// held up by foreground deletion. A singleton, so the watchers below can wake it.
builder.Services.AddSingleton<ForegroundDeletionRecovery>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ForegroundDeletionRecovery>());
builder.Services.AddHostedService<OwnedResourceWatcher<V1Pod>>();
builder.Services.AddHostedService<OwnedResourceWatcher<V1PersistentVolumeClaim>>();
builder.Services.AddHostedService<ProbeServer>();

await builder.Build().RunAsync();
