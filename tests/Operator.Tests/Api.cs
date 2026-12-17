using System.Net;
using System.Text;
using k8s;
using k8s.Autorest;
using k8s.Models;
using System.Text.Json;

namespace SingletonOperator.Tests;

/// <summary>API server errors, shaped the way KubernetesClient reports them.</summary>
internal static class Api
{
    /// <summary>The Status body the API server sends with an error.</summary>
    /// <remarks>Written by hand: KubernetesClient's V1Status converter only reads.</remarks>
    public static string StatusBody(HttpStatusCode code, string message) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["kind"] = "Status",
            ["apiVersion"] = "v1",
            ["status"] = "Failure",
            ["code"] = (int)code,
            ["message"] = message,
        });

    /// <summary>The exception KubernetesClient throws for a non-success response.</summary>
    public static HttpOperationException Error(HttpStatusCode code, string? message = null)
    {
        message ??= $"injected HTTP {(int)code}";
        var body = StatusBody(code, message);
        var response = new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        return new HttpOperationException($"Operation returned an invalid status code '{code}'")
        {
            Response = new HttpResponseMessageWrapper(response, body),
        };
    }

    /// <summary>
    /// What KubernetesClient throws when a watch stream carries an ERROR event: the server sends one with a
    /// 410 Status when the requested resourceVersion is too old. The client never yields the event itself.
    /// </summary>
    public static KubernetesException WatchExpired() =>
        new(new V1Status { Code = 410, Reason = "Expired", Message = "too old resource version", Status = "Failure" });

    public static HttpOperationException Error(int code, string? message = null) => Error((HttpStatusCode)code, message);
}
