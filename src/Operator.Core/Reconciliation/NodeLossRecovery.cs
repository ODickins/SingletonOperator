using k8s.Models;
using SingletonOperator.Core.Entities;

namespace SingletonOperator.Core.Reconciliation;

/// <summary>Effective node-loss recovery settings for one Singleton.</summary>
/// <param name="Enabled">Force-delete the evicted pod of a lost node.</param>
/// <param name="Timeout">How long after the pod's deletionTimestamp (and at least after its creation) to wait before force-deleting it.</param>
public sealed record NodeLossRecoveryPolicy(bool Enabled, TimeSpan Timeout)
{
    /// <summary>The chart's defaults: off, and a 60-second margin after the pod's deletion deadline.</summary>
    public static readonly NodeLossRecoveryPolicy Default = new(false, TimeSpan.FromSeconds(60));

    public const string EnabledVariable = "NODE_LOSS_RECOVERY_ENABLED";
    public const string TimeoutVariable = "NODE_LOSS_RECOVERY_TIMEOUT_SECONDS";

    /// <summary>The Singleton's settings, falling back to the operator-wide defaults.</summary>
    public NodeLossRecoveryPolicy For(V1Singleton singleton) =>
        singleton.Spec.NodeLossRecovery is { } r
            ? new(r.Enabled ?? Enabled, r.TimeoutSeconds is { } t ? TimeSpan.FromSeconds(t) : Timeout)
            : this;

    /// <summary>Operator-wide defaults from the environment (set by the Helm chart).</summary>
    /// <exception cref="FormatException">A variable is set but not valid.</exception>
    public static NodeLossRecoveryPolicy FromEnvironment(Func<string, string?> get)
    {
        var enabled = get(EnabledVariable) is { Length: > 0 } e
            ? bool.TryParse(e, out var b) ? b : throw new FormatException($"{EnabledVariable} must be true or false, not '{e}'.")
            : Default.Enabled;
        var timeout = get(TimeoutVariable) is { Length: > 0 } t
            ? int.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : throw new FormatException($"{TimeoutVariable} must be a non-negative number of seconds, not '{t}'.")
            : Default.Timeout;
        return new(enabled, timeout);
    }
}
