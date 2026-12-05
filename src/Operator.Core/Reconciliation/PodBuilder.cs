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
    /// that reaches the pod: spec.template, plus each storage entry's name and mountPath (sorted by
    /// name, so reordering the list changes nothing). Claim-only settings (size, storageClassName,
    /// retainOnDelete) are excluded because changing them cannot change the pod. The input is
    /// canonicalised (object keys sorted, nulls dropped) and the hash does not include what the
    /// operator injects, so upgrading the operator never restarts existing pods; injection changes
    /// in a new version reach a pod the next time it is recreated.
    /// </summary>
    public static string TemplateHash(V1Singleton singleton)
    {
        var volumes = Volumes(singleton);
        var storage = volumes.Count == 0
            ? null
            : new JsonArray([.. volumes
                .OrderBy(v => v.Name, StringComparer.Ordinal)
                .Select(v => (JsonNode)new JsonObject { ["mountPath"] = v.MountPath, ["name"] = v.Name })]);
        var input = new JsonObject
        {
            ["template"] = JsonNode.Parse(KubernetesJson.Serialize(singleton.Spec.Template)),
            ["storage"] = storage,
        };
        var canonical = Canonicalize(input)?.ToJsonString() ?? "null";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(digest.AsSpan(0, 10));
    }

    /// <summary>The Singleton's storage entries; empty when spec.storage is unset.</summary>
    public static IReadOnlyList<V1SingletonVolume> Volumes(V1Singleton singleton) =>
        singleton.Spec.Storage is { Count: > 0 } list ? [.. list] : [];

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

    private static void InjectStorage(V1PodSpec spec, string singletonName, V1SingletonVolume volume)
    {
        var volumes = spec.Volumes?.Where(v => v.Name != volume.Name).ToList() ?? [];
        volumes.Add(new V1Volume
        {
            Name = volume.Name,
            PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = PvcBuilder.ClaimName(singletonName, volume) },
        });
        spec.Volumes = volumes;

        // Every container, including init and sidecar containers, sees the same volume.
        foreach (var container in spec.Containers.Concat(spec.InitContainers ?? []))
        {
            var mounts = container.VolumeMounts?
                .Where(m => m.Name != volume.Name && m.MountPath != volume.MountPath)
                .ToList() ?? [];
            mounts.Add(new V1VolumeMount { Name = volume.Name, MountPath = volume.MountPath });
            container.VolumeMounts = mounts;
        }
    }

    private static V1PodTemplateSpec Clone(V1PodTemplateSpec template) =>
        KubernetesJson.Deserialize<V1PodTemplateSpec>(KubernetesJson.Serialize(template));
}

public static class PvcBuilder
{
    public static string ClaimName(string singletonName, V1SingletonVolume volume) => $"{singletonName}-{volume.Name}";

    public static V1PersistentVolumeClaim Build(V1Singleton singleton, V1SingletonVolume volume) => new()
    {
        ApiVersion = "v1",
        Kind = "PersistentVolumeClaim",
        Metadata = new V1ObjectMeta
        {
            Name = ClaimName(singleton.Metadata.Name, volume),
            NamespaceProperty = singleton.Metadata.NamespaceProperty,
            Labels = new Dictionary<string, string> { [SingletonConstants.SingletonLabel] = singleton.Metadata.Name },
            // Rule 1 / 10: only an owned claim is garbage-collected with the Singleton.
            OwnerReferences = volume.RetainOnDelete ? null : [OwnerReferences.Owner(singleton)],
        },
        Spec = new V1PersistentVolumeClaimSpec
        {
            AccessModes = ["ReadWriteOnce"],
            StorageClassName = volume.StorageClassName,
            Resources = new V1VolumeResourceRequirements
            {
                Requests = new Dictionary<string, ResourceQuantity> { ["storage"] = new ResourceQuantity(volume.Size) },
            },
        },
    };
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

    public static V1OwnerReference Owner(V1Singleton singleton) => new()
    {
        ApiVersion = SingletonConstants.ApiVersion,
        Kind = SingletonConstants.Kind,
        Name = singleton.Metadata.Name,
        Uid = singleton.Metadata.Uid,
        BlockOwnerDeletion = true,
    };
}
