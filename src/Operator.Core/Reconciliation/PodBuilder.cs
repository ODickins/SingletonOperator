using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using SingletonOperator.Core.Entities;

namespace SingletonOperator.Core.Reconciliation;

/// <summary>Builds the desired pod and claim. Pure: same Singleton in, same objects out.</summary>
public static class PodBuilder
{
    /// <summary>The effective pod: template plus injected storage, labels, owner and restartPolicy.</summary>
    public static V1Pod Build(V1Singleton singleton)
    {
        var pod = BuildUnhashed(singleton);
        pod.Metadata.Annotations[SingletonConstants.TemplateHashAnnotation] = TemplateHash(singleton);
        pod.Metadata.OwnerReferences = [OwnerReferences.Controller(singleton)];
        return pod;
    }

    /// <summary>
    /// Hash stored in <see cref="SingletonConstants.TemplateHashAnnotation"/>. It covers only user input
    /// that reaches the pod: spec.template, plus each storage entry's name, claim name, mountPath and
    /// volumeMode (sorted by name, so reordering the list changes nothing): everything the injected
    /// volume and volumeMount (or volumeDevice) are made from, so changing any of them recreates the
    /// pod. Claim-only settings (size, class, access modes, labels, annotations, retainOnDelete) are
    /// excluded because changing them cannot change the pod. The input is canonicalised (object keys
    /// sorted, nulls dropped, values the CRD defaults removed when they equal the default) and the
    /// hash does not include how the operator injects, so upgrading the operator never restarts
    /// existing pods; injection changes in a new version reach a pod the next time it is recreated.
    /// </summary>
    public static string TemplateHash(V1Singleton singleton)
    {
        var template = JsonNode.Parse(KubernetesJson.Serialize(singleton.Spec.Template));
        DropCrdDefaults(template);
        return Hash(singleton, template);
    }

    /// <summary>
    /// The values the CRD schema defaults inside spec.template (build/CrdGen/PodSchemaMarkers.cs: the
    /// server-side apply list-map keys upstream defaults), as the path of the list relative to the
    /// template, the key, and its default. The API server fills them in on every Singleton it serves,
    /// so the operator reads <c>protocol: TCP</c> on a port the user wrote without one. The hash drops
    /// them where they equal the default, so a defaulted value and an omitted one hash the same: the
    /// hash then depends only on what the pod is, not on whether the template came through the API
    /// server, and a later CRD that defaults another key only needs an entry here to leave every
    /// pod's hash unchanged. A test checks that this covers every default in the generated CRD's
    /// template.
    /// </summary>
    public static readonly IReadOnlyList<(string List, string Key, string Default)> CrdDefaults =
    [
        ("spec.containers[].ports", "protocol", "TCP"),
        ("spec.initContainers[].ports", "protocol", "TCP"),
        ("spec.ephemeralContainers[].ports", "protocol", "TCP"),
        ("spec.imagePullSecrets", "name", ""),
    ];

    /// <summary>
    /// Whether <paramref name="hash"/> (a pod's template-hash annotation, or the hash a back-off was
    /// recorded for) belongs to the Singleton's current spec, i.e. equals <see cref="TemplateHash"/>.
    /// </summary>
    public static bool IsCurrentHash(V1Singleton singleton, string? hash) =>
        hash is not null && hash == TemplateHash(singleton);

    private static string Hash(V1Singleton singleton, JsonNode? template)
    {
        var volumes = Volumes(singleton);
        var storage = volumes.Count == 0
            ? null
            : new JsonArray([.. volumes
                .OrderBy(v => v.Name, StringComparer.Ordinal)
                .Select(v => (JsonNode)new JsonObject
                {
                    ["claimName"] = PvcBuilder.ClaimName(singleton.Metadata.Name, v),
                    ["mountPath"] = v.MountPath,
                    ["name"] = v.Name,
                    // Unset and Filesystem inject the same volumeMount, so they hash alike.
                    ["volumeMode"] = IsBlock(v) ? V1SingletonStorage.Block : V1SingletonStorage.Filesystem,
                })]);
        var input = new JsonObject
        {
            ["template"] = template,
            // Frozen hash input key: renaming it would restart every pod with storage.
            ["storage"] = storage,
        };
        var canonical = Canonicalize(input)?.ToJsonString() ?? "null";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(digest.AsSpan(0, 10));
    }

    // Removes every CRD-defaulted key whose value equals its default.
    private static void DropCrdDefaults(JsonNode? template)
    {
        foreach (var (list, key, value) in CrdDefaults)
        {
            foreach (var item in Select(template, list.Split('.')).SelectMany(l => (l as JsonArray ?? []).OfType<JsonObject>()).ToList())
            {
                if (item[key] is JsonValue v && v.TryGetValue<string>(out var s) && s == value)
                {
                    item.Remove(key);
                }
            }
        }
    }

    // Follows a path such as spec.containers[].ports: "[]" fans out over the elements of a list.
    private static IEnumerable<JsonNode> Select(JsonNode? node, ReadOnlyMemory<string> path)
    {
        if (node is null)
        {
            yield break;
        }

        if (path.IsEmpty)
        {
            yield return node;
            yield break;
        }

        var segment = path.Span[0];
        var each = segment.EndsWith("[]", StringComparison.Ordinal);
        var child = (node as JsonObject)?[each ? segment[..^2] : segment];
        var children = each ? (child as JsonArray ?? []).AsEnumerable() : [child];
        foreach (var next in children)
        {
            foreach (var found in Select(next, path[1..]))
            {
                yield return found;
            }
        }
    }

    /// <summary>The Singleton's storage entries; empty when spec.storage is unset.</summary>
    public static IReadOnlyList<V1SingletonStorage> Volumes(V1Singleton singleton) =>
        singleton.Spec.Storage is { Count: > 0 } list ? [.. list] : [];

    /// <summary>True when the entry asks for a raw block device rather than a filesystem.</summary>
    public static bool IsBlock(V1SingletonStorage volume) => volume.VolumeMode == V1SingletonStorage.Block;

    /// <summary>Sorted object keys, no null members, so equal specs hash equal regardless of field order.</summary>
    private static JsonNode? Canonicalize(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o
            .Where(kv => kv.Value is not null)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => KeyValuePair.Create(kv.Key, Canonicalize(kv.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Canonicalize)]),
        null => null,
        _ => node.DeepClone(),
    };

    private static V1Pod BuildUnhashed(V1Singleton singleton)
    {
        var name = singleton.Metadata.Name;
        var template = Clone(singleton.Spec.Template);
        var spec = template.Spec ?? new V1PodSpec();
        spec.Containers ??= [];

        // Rule 6: the operator owns restarts of the pod object; the kubelet owns container restarts.
        spec.RestartPolicy = "Always";

        foreach (var volume in Volumes(singleton))
        {
            InjectStorage(spec, name, volume);
        }

        var labels = new SortedDictionary<string, string>(template.Metadata?.Labels ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [SingletonConstants.SingletonLabel] = name,
        };
        var annotations = new SortedDictionary<string, string>(template.Metadata?.Annotations ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        annotations.Remove(SingletonConstants.TemplateHashAnnotation);

        return new V1Pod
        {
            ApiVersion = "v1",
            Kind = "Pod",
            Metadata = new V1ObjectMeta
            {
                // Rule 2: the fixed name is the at-most-one guarantee. Never generateName.
                Name = name,
                NamespaceProperty = singleton.Metadata.NamespaceProperty,
                Labels = new Dictionary<string, string>(labels, StringComparer.Ordinal),
                Annotations = new Dictionary<string, string>(annotations, StringComparer.Ordinal),
            },
            Spec = spec,
        };
    }

    /// <summary>
    /// Adds the pod volume for one storage entry and mounts it at mountPath in every container and
    /// init container (ephemeral containers are not part of the template). With volumeMode: Block
    /// the volume is attached as a volumeDevice whose devicePath is mountPath instead.
    /// A template volume with the entry's name is replaced (admission rejects that spec, so this only
    /// matters when the policy is not installed). In each container, a template volumeMount (Block:
    /// volumeDevice) at the entry's path that names the entry's own volume is kept as written (the
    /// first one, if paths differing only by a trailing slash give several), with
    /// its subPath, subPathExpr, readOnly, mountPropagation and recursiveReadOnly: it is the more
    /// detailed instruction for the same mount, and replacing it would, for example, make a
    /// read-only sidecar mount writable or move data kept under a subPath. Any other volumeMount or volumeDevice at that path (another volume, or the
    /// entry's volume in the wrong list for its volumeMode) is replaced, because two mounts at one
    /// path would be refused by the API server. A container with no kept mount gets a plain one.
    /// Template mounts of the entry's volume at other paths are kept. A kept mount is part of
    /// spec.template, so it is in the template hash: changing its subPath recreates the pod.
    /// </summary>
    private static void InjectStorage(V1PodSpec spec, string singletonName, V1SingletonStorage volume)
    {
        var volumes = spec.Volumes?.Where(v => v.Name != volume.Name).ToList() ?? [];
        volumes.Add(new V1Volume
        {
            Name = volume.Name,
            PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = PvcBuilder.ClaimName(singletonName, volume) },
        });
        spec.Volumes = volumes;

        var path = volume.MountPath;
        foreach (var container in spec.Containers.Concat(spec.InitContainers ?? []))
        {
            var block = IsBlock(volume);
            var mounts = KeepFirstOwnAtPath(container.VolumeMounts, m => m.MountPath, m => m.Name, path, volume.Name, keepOwn: !block);
            var devices = KeepFirstOwnAtPath(container.VolumeDevices, d => d.DevicePath, d => d.Name, path, volume.Name, keepOwn: block);
            if (block && !devices.Any(d => d.Name == volume.Name && SamePath(d.DevicePath, path)))
            {
                devices.Add(new V1VolumeDevice { Name = volume.Name, DevicePath = path });
            }
            else if (!block && !mounts.Any(m => m.Name == volume.Name && SamePath(m.MountPath, path)))
            {
                mounts.Add(new V1VolumeMount { Name = volume.Name, MountPath = path });
            }

            container.VolumeMounts = mounts.Count > 0 ? mounts : null;
            container.VolumeDevices = devices.Count > 0 ? devices : null;
        }
    }

    // Drops every entry at the path except, when keepOwn, the first that names the entry's own
    // volume. The pod API (and the CRD list-map) compare paths exactly, so "/data" and "/data/" can
    // both be in the template; keeping both would put two bind mounts on one directory, and which
    // one the app sees would be up to the kubelet's mount order.
    private static List<T> KeepFirstOwnAtPath<T>(IList<T>? items, Func<T, string?> pathOf, Func<T, string?> nameOf, string path, string volumeName, bool keepOwn)
    {
        var kept = new List<T>();
        var ownKept = false;
        foreach (var item in items ?? [])
        {
            if (!SamePath(pathOf(item), path))
            {
                kept.Add(item);
            }
            else if (keepOwn && !ownKept && nameOf(item) == volumeName)
            {
                kept.Add(item);
                ownKept = true;
            }
        }

        return kept;
    }

    // "/data" and "/data/" are the same directory in the container.
    private static bool SamePath(string? a, string b) =>
        a is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    private static V1PodTemplateSpec Clone(V1PodTemplateSpec template) =>
        KubernetesJson.Deserialize<V1PodTemplateSpec>(KubernetesJson.Serialize(template));
}

public static class PvcBuilder
{
    /// <summary>
    /// Access mode of a claim the operator creates when the entry sets none. ReadWriteOncePod (GA
    /// since Kubernetes 1.29) makes the scheduler refuse any second pod using the claim, on any
    /// node, so the volume itself enforces one writer; ReadWriteOnce only keeps other nodes out.
    /// </summary>
    public const string DefaultAccessMode = "ReadWriteOncePod";

    /// <summary>The claim's name: claimName when set, otherwise &lt;singleton&gt;-&lt;metadata.name&gt;.</summary>
    public static string ClaimName(string singletonName, V1SingletonStorage volume) =>
        volume.ClaimName is { Length: > 0 } name ? name : $"{singletonName}-{volume.Name}";

    /// <summary>True unless the entry sets retainOnDelete: false.</summary>
    public static bool RetainOnDelete(V1SingletonStorage volume) => volume.RetainOnDelete != false;

    public static V1PersistentVolumeClaim Build(V1Singleton singleton, V1SingletonStorage volume)
    {
        var labels = new Dictionary<string, string>(volume.Labels ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [SingletonConstants.SingletonLabel] = singleton.Metadata.Name,
        };
        var annotations = volume.Annotations is { Count: > 0 } a ? new Dictionary<string, string>(a, StringComparer.Ordinal) : null;
        return new()
        {
            ApiVersion = "v1",
            Kind = "PersistentVolumeClaim",
            Metadata = new V1ObjectMeta
            {
                Name = ClaimName(singleton.Metadata.Name, volume),
                NamespaceProperty = singleton.Metadata.NamespaceProperty,
                Labels = labels,
                Annotations = annotations,
                // Rule 1 / 10: only an owned claim is garbage-collected with the Singleton.
                OwnerReferences = RetainOnDelete(volume) ? null : [OwnerReferences.Owner(singleton)],
            },
            Spec = new V1PersistentVolumeClaimSpec
            {
                AccessModes = volume.AccessModes is { Count: > 0 } modes ? [.. modes] : [DefaultAccessMode],
                StorageClassName = volume.StorageClassName,
                VolumeMode = volume.VolumeMode,
                Resources = new V1VolumeResourceRequirements
                {
                    Requests = new Dictionary<string, ResourceQuantity> { ["storage"] = new ResourceQuantity(volume.Size) },
                },
            },
        };
    }
}

public static class OwnerReferences
{
    public static V1OwnerReference Controller(V1Singleton singleton) => new()
    {
        ApiVersion = SingletonConstants.ApiVersion,
        Kind = SingletonConstants.Kind,
        Name = singleton.Metadata.Name,
        Uid = singleton.Metadata.Uid,
        Controller = true,
        BlockOwnerDeletion = true,
    };

    /// <summary>An owner reference to a different Singleton (same kind, other UID).</summary>
    public static bool IsOtherSingleton(V1OwnerReference reference, V1Singleton singleton) =>
        reference.Kind == SingletonConstants.Kind
        && reference.ApiVersion?.StartsWith(SingletonConstants.Group + "/", StringComparison.Ordinal) == true
        && reference.Uid != singleton.Metadata.Uid;

    public static V1OwnerReference Owner(V1Singleton singleton) => new()
    {
        ApiVersion = SingletonConstants.ApiVersion,
        Kind = SingletonConstants.Kind,
        Name = singleton.Metadata.Name,
        Uid = singleton.Metadata.Uid,
        BlockOwnerDeletion = true,
    };
}
