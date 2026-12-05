using System.Text.Json.Serialization;
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SingletonOperator.Core.Entities;

/// <summary>
/// A workload that runs exactly one named pod, at most one at a time.
/// The pod is named after the Singleton itself; the fixed name is what makes
/// "at most one" hold, because the API server refuses a second object with the same name.
/// </summary>
[KubernetesEntity(Group = SingletonConstants.Group, ApiVersion = SingletonConstants.Version, Kind = SingletonConstants.Kind, PluralName = SingletonConstants.Plural)]
[KubernetesEntityShortNames("sgl")]
[GenericAdditionalPrinterColumn(".metadata.creationTimestamp", "Age", "date")]
public sealed class V1Singleton : CustomKubernetesEntity<V1SingletonSpec, V1SingletonStatus>
{
}

public sealed class V1SingletonSpec
{
    /// <summary>The pod template. restartPolicy is always forced to Always.</summary>
    [Required]
    [Description("Template for the single pod. restartPolicy is forced to Always.")]
    [JsonPropertyName("template")]
    public V1PodTemplateSpec Template { get; set; } = new();

    /// <summary>Persistent volumes, each a claim mounted into every container.</summary>
    [Description("Persistent volumes. The operator creates one claim per entry, named <singleton>-<name>, and mounts it into every container and init container.")]
    [Items(-1, MaxVolumes)]
    [XListType(XListType.Map)]
    [XListMapKeys("name")]
    [ValidationRule("self.all(a, self.filter(b, b.mountPath == a.mountPath).size() == 1)", message: "every storage entry needs its own mountPath")]
    [JsonPropertyName("storage")]
    public IList<V1SingletonVolume>? Storage { get; set; }

    /// <summary>Upper bound on <see cref="Storage"/> entries (keeps the CEL rule cheap).</summary>
    public const int MaxVolumes = 16;

    /// <summary>Opt-in automatic recovery when the pod's node is lost.</summary>
    [Description("Recover automatically when the pod's node stops responding: after the timeout the pod is force-deleted so a replacement can start on another node. Unset fields use the operator's defaults (Helm values nodeLossRecovery.*).")]
    [JsonPropertyName("nodeLossRecovery")]
    public V1SingletonNodeLossRecovery? NodeLossRecovery { get; set; }
}

public sealed class V1SingletonNodeLossRecovery
{
    [Description("Force-delete the pod of a lost node so it can be recreated elsewhere. WARNING: a node that is only partitioned may still be running the old container, so two copies can briefly run at once. Unset uses the operator default.")]
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [Description("Seconds the node must have been unreachable (Ready=Unknown), counted from the later of the loss and the pod's creation, before the pod is force-deleted. Unset uses the operator default.")]
    [RangeMinimum(0)]
    [RangeMaximum(86400)]
    [JsonPropertyName("timeoutSeconds")]
    public int? TimeoutSeconds { get; set; }
}

public sealed class V1SingletonVolume
{
    [Required]
    [Description("Name of the pod volume; the claim is named <singleton>-<name>. Changing it means a new, empty claim.")]
    [Pattern("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$")]
    [Length(1, 63)]
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [Required]
    [Description("Requested size of the claim, e.g. 2Gi. Changing it later neither resizes the claim nor restarts the pod; the StorageBound condition reports the difference.")]
    // The Kubernetes resource.Quantity grammar (positive values only).
    [Pattern(SingletonConstants.QuantityPattern)]
    [JsonPropertyName("size")]
    public string Size { get; set; } = string.Empty;

    [Description("Storage class for the claim. Omit to use the cluster default. Only used when the claim is created.")]
    [JsonPropertyName("storageClassName")]
    public string? StorageClassName { get; set; }

    [Required]
    [Description("Absolute path where the volume is mounted in every container and init container. No trailing slash, no empty segments.")]
    [Pattern("^(/[^/]+)+$")]
    [Length(1, 256)]
    [JsonPropertyName("mountPath")]
    public string MountPath { get; set; } = string.Empty;

    [Description("Keep the claim when the Singleton is deleted. Defaults to true.")]
    [DefaultValue(true)]
    [JsonPropertyName("retainOnDelete")]
    public bool RetainOnDelete { get; set; } = true;
}

public sealed class V1SingletonStatus
{
    [AdditionalPrinterColumn(PrinterColumnPriority.StandardView, "Phase")]
    [EnumValues("Pending", "Running", "Restarting", "Terminating", "Failed")]
    [JsonPropertyName("phase")]
    public string? Phase { get; set; }

    [AdditionalPrinterColumn(PrinterColumnPriority.StandardView, "Pod")]
    [JsonPropertyName("podName")]
    public string? PodName { get; set; }

    [JsonPropertyName("observedGeneration")]
    public long? ObservedGeneration { get; set; }

    [AdditionalPrinterColumn(PrinterColumnPriority.StandardView, "Restarts")]
    [JsonPropertyName("restartCount")]
    public int RestartCount { get; set; }

    [JsonPropertyName("lastRestartTime")]
    public DateTime? LastRestartTime { get; set; }

    [Description("Pod failures in a row, each within a short time of the pod starting. Drives the restart back-off; reset once a pod runs for a while.")]
    [JsonPropertyName("consecutiveFailures")]
    public int ConsecutiveFailures { get; set; }

    [Description("No replacement pod is created before this time (crash-loop back-off).")]
    [JsonPropertyName("backoffUntil")]
    public DateTime? BackoffUntil { get; set; }

    [Description("Template hash of the spec the failure streak belongs to; a spec change starts afresh.")]
    [JsonPropertyName("backoffTemplateHash")]
    public string? BackoffTemplateHash { get; set; }

    [JsonPropertyName("conditions")]
    public IList<V1Condition> Conditions { get; set; } = [];
}
