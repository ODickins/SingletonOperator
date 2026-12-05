using k8s;
using k8s.Models;
using SingletonOperator.Core.Entities;

namespace SingletonOperator.Core.Reconciliation;

/// <summary>
/// Keeps Singletons written with the removed spec.storage field working until they are migrated.
/// Each old entry is translated into what the current model would say: a claim template of the
/// same name (so the same claim, &lt;singleton&gt;-&lt;name&gt;), and the volumeMount the old build injected
/// into every container and init container.
/// </summary>
public static class LegacyStorage
{
    /// <summary>True when the Singleton still sets spec.storage.</summary>
    public static bool IsUsed(V1Singleton singleton) => singleton.Spec.LegacyStorage is { Count: > 0 };

    /// <summary>
    /// The Singleton as the reconciler should see it: unchanged without spec.storage, otherwise a
    /// copy with the entries translated. Entries already in volumeClaimTemplates (same name) win.
    /// </summary>
    public static V1Singleton Effective(V1Singleton singleton)
    {
        if (!IsUsed(singleton))
        {
            return singleton;
        }

        var copy = KubernetesJson.Deserialize<V1Singleton>(KubernetesJson.Serialize(singleton));
        var spec = copy.Spec;
        var entries = spec.LegacyStorage!.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        var templates = spec.VolumeClaimTemplates?.ToList() ?? [];
        foreach (var entry in entries.Where(e => templates.All(t => t.Metadata.Name != e.Name)))
        {
            templates.Add(new V1SingletonClaimTemplate
            {
                Metadata = new V1SingletonClaimMetadata { Name = entry.Name },
                Spec = new V1SingletonClaimSpec
                {
                    StorageClassName = entry.StorageClassName,
                    Resources = new V1SingletonClaimResources { Requests = new V1SingletonStorageRequest { Storage = entry.Size ?? string.Empty } },
                },
            });
        }

        spec.VolumeClaimTemplates = templates;

        // retainOnDelete was per entry; the policy is per Singleton. Delete only when every entry
        // asked for it, so no claim that was meant to be kept becomes deletable.
        spec.PersistentVolumeClaimRetentionPolicy ??= new V1SingletonClaimRetentionPolicy
        {
            WhenDeleted = entries.All(e => e.RetainOnDelete == false)
                ? V1SingletonClaimRetentionPolicy.Delete
                : V1SingletonClaimRetentionPolicy.Retain,
        };

        var podSpec = spec.Template.Spec ??= new V1PodSpec();
        podSpec.Containers ??= [];
        foreach (var entry in entries.Where(e => !string.IsNullOrEmpty(e.MountPath)))
        {
            foreach (var container in podSpec.Containers.Concat(podSpec.InitContainers ?? []))
            {
                var mounts = container.VolumeMounts?
                    .Where(m => m.Name != entry.Name && m.MountPath != entry.MountPath)
                    .ToList() ?? [];
                mounts.Add(new V1VolumeMount { Name = entry.Name, MountPath = entry.MountPath });
                container.VolumeMounts = mounts;
            }
        }

        return copy;
    }
}
