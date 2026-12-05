using System.Net;
using Prometheus;

namespace SingletonOperator.Hosting;

/// <summary>
/// Minimal HTTP endpoint for kubelet probes and Prometheus: /healthz, /readyz, /metrics.
/// HttpListener keeps the operator free of ASP.NET, which keeps the Native AOT binary small.
/// </summary>
public sealed partial class ProbeServer(
    IHostApplicationLifetime lifetime,
    ReconcileLivenessMonitor liveness,
    ILogger<ProbeServer> logger) : BackgroundService
{
    private readonly int _port = int.TryParse(Environment.GetEnvironmentVariable("PROBE_PORT"), out var p) ? p : 8080;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://+:{_port}/");
        listener.Start();
        LogListening(_port);

        await using var stopRegistration = stoppingToken.Register(listener.Stop);
        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException && stoppingToken.IsCancellationRequested)
            {
                return;
            }

            _ = HandleAsync(context, stoppingToken);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
    {
        var response = context.Response;
        try
        {
            switch (context.Request.Url?.AbsolutePath)
            {
                case "/healthz":
                    var healthy = liveness.IsHealthy;
                    await WriteTextAsync(response, healthy ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, healthy ? "ok" : "reconcile loop stalled", ct);
                    break;
                case "/readyz":
                    // Ready once the host has started all services, including on standby replicas,
                    // so the PodDisruptionBudget counts them.
                    var started = lifetime.ApplicationStarted.IsCancellationRequested;
                    await WriteTextAsync(response, started ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, started ? "ok" : "starting", ct);
                    break;
                case "/metrics":
                    response.StatusCode = (int)HttpStatusCode.OK;
                    response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
                    await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(response.OutputStream, ct);
                    break;
                default:
                    await WriteTextAsync(response, HttpStatusCode.NotFound, "not found", ct);
                    break;
            }
        }
        catch (Exception e) when (e is HttpListenerException or IOException or OperationCanceledException)
        {
            LogRequestFailed(e);
        }
        finally
        {
            response.Close();
        }
    }

    private static async Task WriteTextAsync(HttpListenerResponse response, HttpStatusCode status, string body, CancellationToken ct)
    {
        response.StatusCode = (int)status;
        response.ContentType = "text/plain; charset=utf-8";
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, ct);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Probe and metrics endpoint listening on :{Port}")]
    private partial void LogListening(int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Probe request failed")]
    private partial void LogRequestFailed(Exception e);
}
