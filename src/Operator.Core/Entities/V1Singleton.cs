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

    /// <summary>The pod's persistent storage: one PersistentVolumeClaim per entry, mounted into every container.</summary>
    [Description("Persistent storage for the pod. For each entry the operator creates a PersistentVolumeClaim (named <singleton>-<name> unless claimName is set), adds a pod volume called name that refers to it, and mounts it at mountPath in every container and init container.")]
    [Items(-1, MaxVolumes)]
    [XListType(XListType.Map)]
    [XListMapKeys("name")]
    [ValidationRule("self.all(a, !has(a.claimName) || self.exists_one(b, has(b.claimName) && b.claimName == a.claimName))", message: "every storage entry needs its own claimName")]
    [ValidationRule("self.all(a, self.exists_one(b, b.mountPath == a.mountPath))", message: "every storage entry needs its own mountPath")]
    [JsonPropertyName("storage")]
    public IList<V1SingletonStorage>? Storage { get; set; }

    /// <summary>Upper bound on <see cref="Storage"/> entries (keeps the CEL rules cheap).</summary>
    public const int MaxVolumes = 16;

    /// <summary>Opt-in automatic recovery when the pod's node is lost.</summary>
    [Description("Recover automatically when the pod's node stops responding (Ready=Unknown) and Kubernetes is evicting from it. Once the pod is being deleted, it is force-deleted so a replacement can start on another node, when timeoutSeconds has passed after the latest of: its deletion deadline; the loss, the eviction taint or the pod's creation, whichever came last; and, if Kubernetes evicted it, the eviction. A pod that is being deleted without an eviction (before the loss, or by hand or the garbage collector) also waits timeoutSeconds after its node.kubernetes.io/unreachable toleration, counted from the loss, the eviction taint or the pod's creation, whichever came last. Unset fields use the operator's defaults (Helm values nodeLossRecovery.*).")]
    [JsonPropertyName("nodeLossRecovery")]
    public V1SingletonNodeLossRecovery? NodeLossRecovery { get; set; }

    /// <summary>Stop the workload without removing the Singleton (see <see cref="Reconciliation.SingletonReconciler.IsSuspended"/>).</summary>
    [Description("Stop the workload without removing the Singleton: true deletes the pod (gracefully) and creates none until it is set back to false or removed. Claims and their data are kept. Defaults to false.")]
    [JsonPropertyName("suspend")]
    public bool? Suspend { get; set; }
}

public sealed class V1SingletonNodeLossRecovery
{
    [Description("Force-delete the evicted pod of a lost node so it can be recreated elsewhere. WARNING: a node that is only partitioned may still be running the old container, so two copies can briefly run at once. A pod whose matching node.kubernetes.io/unreachable tolerations are all unlimited (including a key-less Exists toleration, and counting a limit of 100 years or more as unlimited) and that Kubernetes has not evicted is never recovered; recovery also waits while Kubernetes pauses evictions during large or total zone outages. Unset uses the operator default.")]
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [Description("Seconds to wait before the pod is force-deleted, counted from the latest of: its deletionTimestamp (which already includes its termination grace period); the loss, the eviction taint or the pod's creation, whichever came last; and, if Kubernetes evicted it, the eviction. For a pod deleted without an eviction, also from the end of its unreachable toleration, counted from the loss, the eviction taint or the pod's creation, whichever came last. A delay, not proof the containers stopped. Unset uses the operator default (60).")]
    [RangeMinimum(0)]
    [RangeMaximum(86400)]
    [JsonPropertyName("timeoutSeconds")]
    public int? TimeoutSeconds { get; set; }
}

/// <summary>One spec.storage entry: a claim, the pod volume that refers to it and where it is mounted.</summary>
public sealed class V1SingletonStorage
{
    public const string Filesystem = "Filesystem";
    public const string Block = "Block";

    [Required]
    [Description("Name of the pod volume. The claim is <singleton>-<name> unless claimName is set, so changing it means a new, empty claim unless claimName is set.")]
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

    [Description("Storage class for the claim. Omit to use the cluster default. A class cannot change after the claim is created.")]
    [JsonPropertyName("storageClassName")]
    public string? StorageClassName { get; set; }

    [Required]
    [Description("Where the volume is mounted, in every container and init container. With volumeMode: Block this is the devicePath of a volumeDevices entry instead of a volumeMount. A volumeMount (Block: volumeDevice) in spec.template at the same path that names this entry's volume is kept as written (subPath, readOnly and the like apply); one at that path for any other volume, or in the list that does not suit volumeMode, is replaced. Changing it recreates the pod.")]
    [Pattern("^(/[^/]+)+$")]
    [Length(1, 256)]
    [JsonPropertyName("mountPath")]
    public string MountPath { get; set; } = string.Empty;

    [Description("Keep the claim (and its data) when the Singleton is deleted. Defaults to true; false gives the claim an owner reference to the Singleton, so it is deleted with it. Can be changed at any time.")]
    [JsonPropertyName("retainOnDelete")]
    public bool? RetainOnDelete { get; set; }

    [Description("Access modes of the claim, set when it is created. Defaults to [ReadWriteOncePod], which needs a CSI driver that supports it; set [ReadWriteOnce] for storage that does not.")]
    [Items(-1, 4)]
    [ValidationRule("self.all(m, m in ['ReadWriteOnce', 'ReadOnlyMany', 'ReadWriteMany', 'ReadWriteOncePod'])", message: "accessModes may only contain ReadWriteOnce, ReadOnlyMany, ReadWriteMany and ReadWriteOncePod")]
    [JsonPropertyName("accessModes")]
    public IList<string>? AccessModes { get; set; }

    [Description("Name of the claim. Defaults to <singleton>-<name>. Set it to take over an existing claim, for example data-web-0 left behind by StatefulSet web; label that claim odickins.github.io/singleton=<singleton> to hand it over. Changing it points the pod at a different claim and recreates the pod.")]
    [Pattern("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    [Length(1, 253)]
    [JsonPropertyName("claimName")]
    public string? ClaimName { get; set; }

    [Description("Labels for the claim, set when it is created.")]
    [JsonPropertyName("labels")]
    public IDictionary<string, string>? Labels { get; set; }

    [Description("Annotations for the claim, set when it is created.")]
    [JsonPropertyName("annotations")]
    public IDictionary<string, string>? Annotations { get; set; }

    [Description("Filesystem (the default) mounts the volume at mountPath; Block attaches it as a raw block device at mountPath (volumeDevices). Set when the claim is created; changing it recreates the pod.")]
    [EnumValues(Filesystem, Block)]
    [JsonPropertyName("volumeMode")]
    public string? VolumeMode { get; set; }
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

    [Description("UID of the latest pod restartCount accounts for. A pod of this Singleton with another UID was created without its restart being recorded (the status write failed), so the next reconcile counts it.")]
    [JsonPropertyName("podUID")]
    public string? PodUid { get; set; }

    [Description("Pod failures in a row, each within a short time of the pod starting. Drives the restart back-off; reset once a pod runs for a while.")]
    [JsonPropertyName("consecutiveFailures")]
    public int ConsecutiveFailures { get; set; }

    [Description("No replacement pod is created before this time (crash-loop back-off).")]
    [JsonPropertyName("backoffUntil")]
    public DateTime? BackoffUntil { get; set; }

    [Description("Template hash of the spec the failure streak belongs to; a spec change starts afresh.")]
    [JsonPropertyName("backoffTemplateHash")]
    public string? BackoffTemplateHash { get; set; }

    [Description("UID of the last failed pod counted in consecutiveFailures, so a failure is never counted twice.")]
    [JsonPropertyName("lastFailedPodUID")]
    public string? LastFailedPodUid { get; set; }

    [JsonPropertyName("conditions")]
    public IList<V1Condition> Conditions { get; set; } = [];
}
