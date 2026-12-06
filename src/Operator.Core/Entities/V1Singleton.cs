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

    /// <summary>The pod's claims: one PersistentVolumeClaim per entry, mounted by volumeMounts in spec.template.</summary>
    [Description("Claims for the pod. The operator creates one PersistentVolumeClaim per entry (named <singleton>-<metadata.name> unless claimName is set) and adds a pod volume called metadata.name that refers to it. Mount it with volumeMounts in spec.template, as with a StatefulSet's volumeClaimTemplates.")]
    [Items(-1, MaxVolumes)]
    [ValidationRule("self.all(a, self.exists_one(b, b.metadata.name == a.metadata.name))", message: "every volumeClaims entry needs its own metadata.name")]
    [ValidationRule("self.all(a, !has(a.claimName) || self.exists_one(b, has(b.claimName) && b.claimName == a.claimName))", message: "every volumeClaims entry needs its own claimName")]
    [JsonPropertyName("volumeClaims")]
    public IList<V1SingletonVolumeClaim>? VolumeClaims { get; set; }

    /// <summary>Upper bound on <see cref="VolumeClaims"/> entries (keeps the CEL rules cheap).</summary>
    public const int MaxVolumes = 16;

    /// <summary>What happens to the claims when the Singleton is deleted.</summary>
    [Description("What happens to the claims when the Singleton is deleted, as in a StatefulSet. Defaults to whenDeleted: Retain.")]
    [JsonPropertyName("persistentVolumeClaimRetentionPolicy")]
    public V1SingletonClaimRetentionPolicy? PersistentVolumeClaimRetentionPolicy { get; set; }

    /// <summary>
    /// Removed in favour of <see cref="VolumeClaims"/>. Kept in the schema only so a Singleton
    /// written by an earlier build keeps it (instead of the API server pruning it and the pod being
    /// recreated without its volume). The operator translates it (<see cref="Reconciliation.LegacyStorage"/>).
    /// </summary>
    [Description("Removed: use volumeClaims and persistentVolumeClaimRetentionPolicy. Still honoured for Singletons created before the change (with a Warning event); new Singletons cannot set it.")]
    [XListType(XListType.Map)]
    [XListMapKeys("name")]
    [JsonPropertyName("storage")]
    public IList<V1SingletonLegacyVolume>? LegacyStorage { get; set; }

    /// <summary>Opt-in automatic recovery when the pod's node is lost.</summary>
    [Description("Recover automatically when the pod's node stops responding (Ready=Unknown): once Kubernetes has evicted the pod and its deletion deadline plus timeoutSeconds has passed, the pod is force-deleted so a replacement can start on another node. A pod that was already being deleted when the node was lost also waits as long as an eviction would have: the loss plus its node.kubernetes.io/unreachable toleration plus timeoutSeconds. Unset fields use the operator's defaults (Helm values nodeLossRecovery.*).")]
    [JsonPropertyName("nodeLossRecovery")]
    public V1SingletonNodeLossRecovery? NodeLossRecovery { get; set; }

    /// <summary>Stop the workload without removing the Singleton (see <see cref="Reconciliation.SingletonReconciler.IsSuspended"/>).</summary>
    [Description("Stop the workload without removing the Singleton: true deletes the pod (gracefully) and creates none until it is set back to false or removed. Claims and their data are kept. Defaults to false.")]
    [JsonPropertyName("suspend")]
    public bool? Suspend { get; set; }
}

public sealed class V1SingletonNodeLossRecovery
{
    [Description("Force-delete the evicted pod of a lost node so it can be recreated elsewhere. WARNING: a node that is only partitioned may still be running the old container, so two copies can briefly run at once. A pod whose matching node.kubernetes.io/unreachable tolerations are all unlimited (including a key-less Exists toleration) is never evicted, so it is never recovered; recovery also waits while Kubernetes pauses evictions during large or total zone outages. Unset uses the operator default.")]
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [Description("Seconds to wait after the pod's deletionTimestamp (which already includes its termination grace period) before force-deleting it, and at least this long after the pod's creation (for a pod deleted before the node was lost, also after the loss plus its unreachable toleration). A delay, not proof the containers stopped. Unset uses the operator default (60).")]
    [RangeMinimum(0)]
    [RangeMaximum(86400)]
    [JsonPropertyName("timeoutSeconds")]
    public int? TimeoutSeconds { get; set; }
}

/// <summary>The removed spec.storage entry shape, declared only so stored values survive pruning.</summary>
public sealed class V1SingletonLegacyVolume
{
    [Required]
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [Required]
    [Pattern(SingletonConstants.QuantityPattern)]
    [JsonPropertyName("size")]
    public string? Size { get; set; }

    [JsonPropertyName("storageClassName")]
    public string? StorageClassName { get; set; }

    [Required]
    [Pattern("^(/[^/]+)+$")]
    [Length(1, 256)]
    [JsonPropertyName("mountPath")]
    public string? MountPath { get; set; }

    [JsonPropertyName("retainOnDelete")]
    public bool? RetainOnDelete { get; set; }
}

public sealed class V1SingletonClaimRetentionPolicy
{
    public const string Retain = "Retain";
    public const string Delete = "Delete";

    [Description("Retain keeps the claims when the Singleton is deleted; Delete removes them with it. Defaults to Retain.")]
    [EnumValues(Retain, Delete)]
    [JsonPropertyName("whenDeleted")]
    public string? WhenDeleted { get; set; }

    [Description("Accepted so a StatefulSet's policy can be pasted in unchanged. It has no effect: a Singleton never scales.")]
    [EnumValues(Retain, Delete)]
    [JsonPropertyName("whenScaled")]
    public string? WhenScaled { get; set; }
}

public sealed class V1SingletonVolumeClaim
{
    [Description("Accepted so an entry copied from a StatefulSet's volumeClaimTemplates keeps its apiVersion and kind; ignored.")]
    [JsonPropertyName("apiVersion")]
    public string? ApiVersion { get; set; }

    [Description("Accepted so an entry copied from a StatefulSet's volumeClaimTemplates keeps its apiVersion and kind; ignored.")]
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [Required]
    [Description("Name of the pod volume (and, by default, part of the claim name), plus labels and annotations for the claim.")]
    [JsonPropertyName("metadata")]
    public V1SingletonClaimMetadata Metadata { get; set; } = new();

    [Required]
    [Description("Spec of the claim. Only used when the claim is created: the operator never edits an existing claim.")]
    [JsonPropertyName("spec")]
    public V1SingletonClaimSpec Spec { get; set; } = new();

    [Description("Name of the claim. Defaults to <singleton>-<metadata.name>. Set it to take over an existing claim, for example data-web-0 left behind by StatefulSet web; label that claim odickins.github.io/singleton=<singleton> to hand it over. Changing it points the pod at a different claim and recreates the pod.")]
    [Pattern("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    [Length(1, 253)]
    [JsonPropertyName("claimName")]
    public string? ClaimName { get; set; }
}

public sealed class V1SingletonClaimMetadata
{
    [Description("Accepted so an exported StatefulSet entry (creationTimestamp: null) can be pasted in; ignored.")]
    [JsonPropertyName("creationTimestamp")]
    public string? CreationTimestamp { get; set; }

    [Required]
    [Description("Name of the pod volume; refer to it from volumeMounts. The claim is <singleton>-<name> unless claimName is set. Changing it means a new, empty claim unless claimName is set.")]
    [Pattern("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$")]
    [Length(1, 63)]
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [Description("Labels for the claim, set when it is created.")]
    [JsonPropertyName("labels")]
    public IDictionary<string, string>? Labels { get; set; }

    [Description("Annotations for the claim, set when it is created.")]
    [JsonPropertyName("annotations")]
    public IDictionary<string, string>? Annotations { get; set; }
}

public sealed class V1SingletonClaimSpec
{
    [Description("Access modes of the claim. Defaults to [ReadWriteOnce].")]
    [Items(-1, 4)]
    [ValidationRule("self.all(m, m in ['ReadWriteOnce', 'ReadOnlyMany', 'ReadWriteMany', 'ReadWriteOncePod'])", message: "accessModes may only contain ReadWriteOnce, ReadOnlyMany, ReadWriteMany and ReadWriteOncePod")]
    [JsonPropertyName("accessModes")]
    public IList<string>? AccessModes { get; set; }

    [Description("Storage class for the claim. Omit to use the cluster default. A class cannot change after the claim is created.")]
    [JsonPropertyName("storageClassName")]
    public string? StorageClassName { get; set; }

    [Description("Filesystem (the default) or Block.")]
    [EnumValues("Filesystem", "Block")]
    [JsonPropertyName("volumeMode")]
    public string? VolumeMode { get; set; }

    [Required]
    [Description("Requested resources. Only requests.storage is used.")]
    [JsonPropertyName("resources")]
    public V1SingletonClaimResources Resources { get; set; } = new();
}

public sealed class V1SingletonClaimResources
{
    [Required]
    [JsonPropertyName("requests")]
    public V1SingletonStorageRequest Requests { get; set; } = new();
}

public sealed class V1SingletonStorageRequest
{
    [Required]
    [Description("Requested size of the claim, e.g. 2Gi. Changing it later neither resizes the claim nor restarts the pod; the StorageBound condition reports the difference.")]
    // The Kubernetes resource.Quantity grammar (positive values only).
    [Pattern(SingletonConstants.QuantityPattern)]
    [JsonPropertyName("storage")]
    public string Storage { get; set; } = string.Empty;
}

public sealed class V1SingletonStatus
{
    [AdditionalPrinterColumn(PrinterColumnPriority.StandardView, "Phase")]
    [EnumValues("Pending", "Running", "Restarting", "Terminating", "Failed", "Suspended")]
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

    [AdditionalPrinterColumn(PrinterColumnPriority.WideView, "Node")]
    [Description("The node the pod is bound to (shown by kubectl get -o wide).")]
    [JsonPropertyName("nodeName")]
    public string? NodeName { get; set; }

    [AdditionalPrinterColumn(PrinterColumnPriority.WideView, "IP")]
    [Description("The pod's IP address (shown by kubectl get -o wide).")]
    [JsonPropertyName("podIP")]
    public string? PodIP { get; set; }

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
