// Server-side apply markers for the embedded pod template, copied from upstream Kubernetes.
//
// KubeOps transpiles V1PodTemplateSpec from the KubernetesClient models, which carry no
// x-kubernetes-list-type / x-kubernetes-list-map-keys / x-kubernetes-map-type. A CRD list without
// a list type is atomic for server-side apply, so two field managers (a GitOps controller and
// `kubectl apply --server-side`, say) would overwrite each other's containers, env and volumes
// instead of merging them. These tables restore the markers the Kubernetes OpenAPI document
// (api/openapi-spec in kubernetes/kubernetes, for the Kubernetes version the KubernetesClient
// package was generated from) puts on the same types, so a Singleton's template merges exactly
// as a Deployment's does.
//
// Every list in the template must have an entry: a list the tables do not mention fails the
// generator, so bumping KubernetesClient cannot silently add an atomic list. When it fails, look
// the field up in the upstream OpenAPI document and add the same marker here.
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using k8s;
using k8s.Models;

internal static partial class PodSchemaMarkers
{
    private sealed record ListMarker(string Type, string[]? Keys = null, Dictionary<string, string>? KeyDefaults = null)
    {
        public static readonly ListMarker Atomic = new("atomic");
        public static readonly ListMarker Set = new("set");

        // Upstream requires every map key except the ones it defaults (ports[].protocol defaults to
        // TCP, LocalObjectReference.name to ""). A structural schema needs the same: each key must be
        // required or defaulted.
        public static ListMarker Map(params string[] keys) => new("map", keys);
    }

    private static readonly ListMarker ContainerPorts =
        new("map", ["containerPort", "protocol"], new() { ["protocol"] = "TCP" });

    // Keyed by upstream type name (the KubernetesClient class name without its V1 prefix) and JSON
    // property name. Anything not "map" or "set" upstream is "atomic"; it is listed anyway so that
    // the completeness check above can tell a reviewed list from a new one.
    private static readonly Dictionary<(string Type, string Property), ListMarker> Lists = new()
    {
        [("PodSpec", "containers")] = ListMarker.Map("name"),
        [("PodSpec", "ephemeralContainers")] = ListMarker.Map("name"),
        [("PodSpec", "evictionResponders")] = ListMarker.Map("name"),
        [("PodSpec", "hostAliases")] = ListMarker.Map("ip"),
        [("PodSpec", "imagePullSecrets")] = new("map", ["name"], new() { ["name"] = "" }),
        [("PodSpec", "initContainers")] = ListMarker.Map("name"),
        [("PodSpec", "readinessGates")] = ListMarker.Atomic,
        [("PodSpec", "resourceClaims")] = ListMarker.Map("name"),
        [("PodSpec", "schedulingGates")] = ListMarker.Map("name"),
        [("PodSpec", "tolerations")] = ListMarker.Atomic,
        [("PodSpec", "topologySpreadConstraints")] = ListMarker.Map("topologyKey", "whenUnsatisfiable"),
        [("PodSpec", "volumes")] = ListMarker.Map("name"),

        [("Container", "args")] = ListMarker.Atomic,
        [("Container", "command")] = ListMarker.Atomic,
        [("Container", "env")] = ListMarker.Map("name"),
        [("Container", "envFrom")] = ListMarker.Atomic,
        [("Container", "ports")] = ContainerPorts,
        [("Container", "resizePolicy")] = ListMarker.Atomic,
        [("Container", "restartPolicyRules")] = ListMarker.Atomic,
        [("Container", "volumeDevices")] = ListMarker.Map("devicePath"),
        [("Container", "volumeMounts")] = ListMarker.Map("mountPath"),

        [("EphemeralContainer", "args")] = ListMarker.Atomic,
        [("EphemeralContainer", "command")] = ListMarker.Atomic,
        [("EphemeralContainer", "env")] = ListMarker.Map("name"),
        [("EphemeralContainer", "envFrom")] = ListMarker.Atomic,
        [("EphemeralContainer", "ports")] = ContainerPorts,
        [("EphemeralContainer", "resizePolicy")] = ListMarker.Atomic,
        [("EphemeralContainer", "restartPolicyRules")] = ListMarker.Atomic,
        [("EphemeralContainer", "volumeDevices")] = ListMarker.Map("devicePath"),
        [("EphemeralContainer", "volumeMounts")] = ListMarker.Map("mountPath"),

        [("Capabilities", "add")] = ListMarker.Atomic,
        [("Capabilities", "drop")] = ListMarker.Atomic,
        [("CephFSVolumeSource", "monitors")] = ListMarker.Atomic,
        [("ConfigMapProjection", "items")] = ListMarker.Atomic,
        [("ConfigMapVolumeSource", "items")] = ListMarker.Atomic,
        [("ContainerRestartRuleOnExitCodes", "values")] = ListMarker.Set,
        [("DownwardAPIProjection", "items")] = ListMarker.Atomic,
        [("DownwardAPIVolumeSource", "items")] = ListMarker.Atomic,
        [("ExecAction", "command")] = ListMarker.Atomic,
        [("FCVolumeSource", "targetWWNs")] = ListMarker.Atomic,
        [("FCVolumeSource", "wwids")] = ListMarker.Atomic,
        [("HTTPGetAction", "httpHeaders")] = ListMarker.Atomic,
        [("HostAlias", "hostnames")] = ListMarker.Atomic,
        [("ISCSIVolumeSource", "portals")] = ListMarker.Atomic,
        [("LabelSelector", "matchExpressions")] = ListMarker.Atomic,
        [("LabelSelectorRequirement", "values")] = ListMarker.Atomic,
        [("NodeAffinity", "preferredDuringSchedulingIgnoredDuringExecution")] = ListMarker.Atomic,
        [("NodeSelector", "nodeSelectorTerms")] = ListMarker.Atomic,
        [("NodeSelectorRequirement", "values")] = ListMarker.Atomic,
        [("NodeSelectorTerm", "matchExpressions")] = ListMarker.Atomic,
        [("NodeSelectorTerm", "matchFields")] = ListMarker.Atomic,
        [("PersistentVolumeClaimSpec", "accessModes")] = ListMarker.Atomic,
        [("PodAffinity", "preferredDuringSchedulingIgnoredDuringExecution")] = ListMarker.Atomic,
        [("PodAffinity", "requiredDuringSchedulingIgnoredDuringExecution")] = ListMarker.Atomic,
        [("PodAffinityTerm", "matchLabelKeys")] = ListMarker.Atomic,
        [("PodAffinityTerm", "mismatchLabelKeys")] = ListMarker.Atomic,
        [("PodAffinityTerm", "namespaces")] = ListMarker.Atomic,
        [("PodAntiAffinity", "preferredDuringSchedulingIgnoredDuringExecution")] = ListMarker.Atomic,
        [("PodAntiAffinity", "requiredDuringSchedulingIgnoredDuringExecution")] = ListMarker.Atomic,
        [("PodDNSConfig", "nameservers")] = ListMarker.Atomic,
        [("PodDNSConfig", "options")] = ListMarker.Atomic,
        [("PodDNSConfig", "searches")] = ListMarker.Atomic,
        [("PodSecurityContext", "supplementalGroups")] = ListMarker.Atomic,
        [("PodSecurityContext", "sysctls")] = ListMarker.Atomic,
        [("ProjectedVolumeSource", "sources")] = ListMarker.Atomic,
        [("RBDVolumeSource", "monitors")] = ListMarker.Atomic,
        [("ResourceRequirements", "claims")] = ListMarker.Map("name"),
        [("SecretProjection", "items")] = ListMarker.Atomic,
        [("SecretVolumeSource", "items")] = ListMarker.Atomic,
        [("TopologySpreadConstraint", "matchLabelKeys")] = ListMarker.Atomic,
        [("VolumeMount", "bindMountOptions")] = ListMarker.Set,
    };

    // Structs upstream marks x-kubernetes-map-type: atomic (replaced as a whole by server-side
    // apply, so a reference such as secretKeyRef never ends up half from one manager and half from
    // another), and the one map property it marks the same way.
    private static readonly HashSet<string> AtomicTypes =
    [
        "ConfigMapKeySelector", "EvictionResponder", "FileKeySelector", "LabelSelector", "LocalObjectReference",
        "NodeSelector", "NodeSelectorTerm", "ObjectFieldSelector", "ResourceFieldSelector", "SecretKeySelector",
        "TypedLocalObjectReference",
    ];

    private static readonly HashSet<(string Type, string Property)> AtomicMaps = [("PodSpec", "nodeSelector")];

    // Reviewed and left granular, as upstream has them. The generator cannot know every struct
    // upstream makes atomic, but such structs are almost always references or selectors: a struct
    // named *Reference, *Selector or *Responder must be in AtomicTypes or GranularTypes, and every
    // map property in AtomicMaps or GranularMaps. A KubernetesClient bump that brings a new one
    // fails the generator until it is looked up upstream.
    private static readonly HashSet<string> GranularTypes = ["TypedObjectReference"];

    private static readonly HashSet<(string Type, string Property)> GranularMaps =
    [
        ("CSIVolumeSource", "volumeAttributes"), ("FlexVolumeSource", "options"), ("LabelSelector", "matchLabels"),
        ("ObjectMeta", "annotations"), ("ObjectMeta", "labels"), ("PodCertificateProjection", "userAnnotations"),
        ("PodSpec", "overhead"), ("ResourceRequirements", "limits"), ("ResourceRequirements", "requests"),
        ("VolumeResourceRequirements", "limits"), ("VolumeResourceRequirements", "requests"),
    ];

    /// <summary>Adds the upstream markers to <paramref name="schema"/>, the schema of <paramref name="type"/>.</summary>
    public static void Apply(V1JSONSchemaProps schema, Type type, string path)
    {
        var name = UpstreamName(type);
        if (AtomicTypes.Contains(name))
        {
            schema.XKubernetesMapType = "atomic";
        }
        else if (ReviewedSuffix().IsMatch(name) && !GranularTypes.Contains(name))
        {
            throw new InvalidOperationException(
                $"{path}: {name} is not reviewed. Upstream marks most references and selectors x-kubernetes-map-type: atomic; add it to AtomicTypes or GranularTypes in build/CrdGen/PodSchemaMarkers.cs as the upstream Kubernetes OpenAPI has it.");
        }

        if (schema.Properties is null)
        {
            return;
        }

        var clrProperties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<JsonPropertyNameAttribute>() is not null)
            .ToDictionary(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name);

        foreach (var (property, child) in schema.Properties)
        {
            var childPath = $"{path}.{property}";
            if (!clrProperties.TryGetValue(property, out var clr))
            {
                throw new InvalidOperationException($"{childPath}: no property '{property}' on {type.Name}");
            }

            var propertyType = Nullable.GetUnderlyingType(clr.PropertyType) ?? clr.PropertyType;
            if (Element(propertyType, typeof(IList<>)) is { } itemType)
            {
                if (child.Type != "array" || child.Items is not V1JSONSchemaProps items)
                {
                    throw new InvalidOperationException($"{childPath}: {type.Name}.{clr.Name} is a list but its schema is not an array");
                }

                if (!Lists.TryGetValue((name, property), out var marker))
                {
                    throw new InvalidOperationException(
                        $"{childPath}: no list type for {name}.{property}. Copy x-kubernetes-list-type (and list-map-keys) from the upstream Kubernetes OpenAPI into build/CrdGen/PodSchemaMarkers.cs.");
                }

                Mark(child, items, marker, childPath);
                Apply(items, itemType, childPath + "[]");
            }
            else if (Element(propertyType, typeof(IDictionary<,>)) is { } valueType)
            {
                if (AtomicMaps.Contains((name, property)))
                {
                    child.XKubernetesMapType = "atomic";
                }
                else if (!GranularMaps.Contains((name, property)))
                {
                    throw new InvalidOperationException(
                        $"{childPath}: map {name}.{property} is not reviewed. Add it to AtomicMaps or GranularMaps in build/CrdGen/PodSchemaMarkers.cs as the upstream Kubernetes OpenAPI has it.");
                }

                if (child.AdditionalProperties is V1JSONSchemaProps values)
                {
                    Apply(values, valueType, childPath + "{}");
                }
            }
            else if (propertyType.Namespace == typeof(V1Pod).Namespace && propertyType.IsClass
                && propertyType != typeof(IntOrString) && propertyType != typeof(ResourceQuantity))
            {
                Apply(child, propertyType, childPath);
            }
        }
    }

    private static void Mark(V1JSONSchemaProps list, V1JSONSchemaProps items, ListMarker marker, string path)
    {
        list.XKubernetesListType = marker.Type;

        // KubeOps marks items nullable when the model's element type is nullable
        // (ContainerRestartRuleOnExitCodes.values is IList<int?>). The API server refuses that in a
        // set or map list ("cannot be nullable when x-kubernetes-list-type is set"), and upstream
        // items are never nullable in any list (a null would make the pod invalid anyway), so clear
        // it for every list.
        items.Nullable = null;

        if (marker.Keys is null)
        {
            return;
        }

        list.XKubernetesListMapKeys = marker.Keys;
        var required = new SortedSet<string>(items.Required ?? [], StringComparer.Ordinal);
        foreach (var key in marker.Keys)
        {
            if (items.Properties?.TryGetValue(key, out var keySchema) != true || keySchema!.Type is "object" or "array")
            {
                throw new InvalidOperationException($"{path}: list-map key '{key}' is not a scalar property of the items");
            }

            if (marker.KeyDefaults?.TryGetValue(key, out var value) == true)
            {
                // A copy: the transpiler may share schema objects between places that must not get the default.
                var defaulted = KubernetesJson.Deserialize<V1JSONSchemaProps>(KubernetesJson.Serialize(keySchema));
                defaulted.DefaultProperty = value;
                items.Properties[key] = defaulted;
            }
            else
            {
                required.Add(key);
            }
        }

        items.Required = required.Count == 0 ? null : [.. required];
    }

    private static Type? Element(Type type, Type generic)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == generic)
        {
            return type.GetGenericArguments()[^1];
        }

        return type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == generic)?.GetGenericArguments()[^1];
    }

    private static string UpstreamName(Type type) => VersionPrefix().Replace(type.Name, string.Empty);

    [GeneratedRegex("(Reference|Selector|Responder)$")]
    private static partial Regex ReviewedSuffix();

    [GeneratedRegex(@"^V\d+((alpha|beta)\d+)?")]
    private static partial Regex VersionPrefix();
}
