using System.Text.Json.Nodes;
using FluentAssertions;
using k8s;
using k8s.Models;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using SingletonOperator.CrdGen;
using YamlDotNet.Serialization;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

/// <summary>
/// The pod-template part of the generated CRD (charts/singleton-operator/templates/crd-singletons.yaml,
/// written by build/CrdGen): server-side apply markers as upstream Kubernetes has them, and no
/// preserved unknown fields.
/// </summary>
public sealed class PodSchemaTests
{
    private static readonly Lazy<JsonObject> Crd = new(LoadCrd);

    private static JsonObject LoadCrd()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "charts", "singleton-operator", "templates", "crd-singletons.yaml");
            if (File.Exists(path))
            {
                // Drop the Helm template lines ({{- if }}, the labels include); the rest is plain YAML.
                var yaml = string.Join('\n', File.ReadAllLines(path).Where(l => !l.Contains("{{", StringComparison.Ordinal)));
                return (JsonObject)ToJson(new DeserializerBuilder().Build().Deserialize(new StringReader(yaml)))!;
            }
        }

        throw new FileNotFoundException("charts/singleton-operator/templates/crd-singletons.yaml not found above the test directory");
    }

    private static JsonNode? ToJson(object? node) => node switch
    {
        IDictionary<object, object?> map => new JsonObject(map.Select(kv => KeyValuePair.Create((string)kv.Key, ToJson(kv.Value)))),
        IList<object?> list => new JsonArray([.. list.Select(ToJson)]),
        string text => JsonValue.Create(text),
        null => null,
        _ => throw new NotSupportedException(node.GetType().Name),
    };

    private static IEnumerable<JsonObject> Roots =>
        ((JsonArray)Crd.Value["spec"]!["versions"]!).Select(v => (JsonObject)v!["schema"]!["openAPIV3Schema"]!);

    private static JsonObject Template =>
        (JsonObject)Roots.First()["properties"]!["spec"]!["properties"]!["template"]!;

    private static JsonObject PodSpec => (JsonObject)Template["properties"]!["spec"]!;

    private static JsonObject Container => (JsonObject)PodSpec["properties"]!["containers"]!["items"]!;

    private static string?[] Keys(JsonNode list) => [.. ((JsonArray)list["x-kubernetes-list-map-keys"]!).Select(k => (string?)k)];

    /// <summary>Every schema node below <paramref name="node"/>, with its path.</summary>
    private static IEnumerable<(string Path, JsonObject Node)> Walk(JsonObject node, string path)
    {
        yield return (path, node);
        foreach (var (name, child) in node["properties"] as JsonObject ?? [])
        {
            foreach (var x in Walk((JsonObject)child!, $"{path}.{name}"))
            {
                yield return x;
            }
        }

        foreach (var (suffix, child) in new[] { ("[]", node["items"]), ("{}", node["additionalProperties"]) })
        {
            if (child is JsonObject o)
            {
                foreach (var x in Walk(o, path + suffix))
                {
                    yield return x;
                }
            }
        }
    }

    [Theory]
    [InlineData("containers", "name")]
    [InlineData("initContainers", "name")]
    [InlineData("ephemeralContainers", "name")]
    [InlineData("volumes", "name")]
    [InlineData("imagePullSecrets", "name")]
    [InlineData("hostAliases", "ip")]
    [InlineData("resourceClaims", "name")]
    [InlineData("schedulingGates", "name")]
    [InlineData("topologySpreadConstraints", "topologyKey,whenUnsatisfiable")]
    public void Pod_spec_lists_merge_by_the_upstream_keys(string list, string keys)
    {
        var schema = PodSpec["properties"]![list]!;

        ((string?)schema["x-kubernetes-list-type"]).Should().Be("map");
        Keys(schema).Should().Equal(keys.Split(','));
    }

    [Theory]
    [InlineData("env", "name")]
    [InlineData("ports", "containerPort,protocol")]
    [InlineData("volumeMounts", "mountPath")]
    [InlineData("volumeDevices", "devicePath")]
    public void Container_lists_merge_by_the_upstream_keys(string list, string keys)
    {
        var schema = Container["properties"]![list]!;

        ((string?)schema["x-kubernetes-list-type"]).Should().Be("map");
        Keys(schema).Should().Equal(keys.Split(','));
    }

    [Theory]
    [InlineData("command")]
    [InlineData("args")]
    [InlineData("envFrom")]
    public void Container_lists_upstream_keeps_atomic_stay_atomic(string list) =>
        ((string?)Container["properties"]![list]!["x-kubernetes-list-type"]).Should().Be("atomic");

    [Fact]
    public void Tolerations_are_atomic_as_upstream()
    {
        ((string?)PodSpec["properties"]!["tolerations"]!["x-kubernetes-list-type"]).Should().Be("atomic");
    }

    [Fact]
    public void Every_list_in_the_pod_template_has_a_list_type()
    {
        // A list without one is atomic for server-side apply; the generator refuses to leave one
        // unmarked, so this only fails if the chart was not regenerated.
        var unmarked = Walk(Template, "template")
            .Where(x => (string?)x.Node["type"] == "array" && x.Node["x-kubernetes-list-type"] is null)
            .Select(x => x.Path);

        unmarked.Should().BeEmpty();
    }

    [Fact]
    public void Every_list_map_key_is_required_or_defaulted()
    {
        // A structural-schema rule: the API server refuses a CRD whose list-map key is neither.
        var maps = Walk(Template, "template").Where(x => (string?)x.Node["x-kubernetes-list-type"] == "map").ToList();
        maps.Should().NotBeEmpty();
        foreach (var (path, node) in maps)
        {
            var items = node["items"]!;
            var required = (items["required"] as JsonArray ?? []).Select(r => (string?)r).ToList();
            foreach (var key in Keys(node))
            {
                var keySchema = items["properties"]![key!]!;
                ((string?)keySchema["type"]).Should().BeOneOf(["string", "integer"], $"{path} key {key} must be a scalar");
                (required.Contains(key) || keySchema["default"] is not null).Should().BeTrue($"{path} key {key} must be required or defaulted");
                keySchema["nullable"].Should().BeNull($"{path} key {key} must not be nullable");
            }
        }
    }

    [Fact]
    public void The_whole_CRD_is_a_valid_structural_schema()
    {
        // The generator refuses to write a CRD that breaks these rules; this catches a chart that
        // was edited or not regenerated.
        foreach (var root in Roots)
        {
            StructuralSchema.Violations(root).Should().BeEmpty();
        }
    }

    [Fact]
    public void No_list_with_a_list_type_has_nullable_items()
    {
        // The API server refuses nullable items in a set or map list ("cannot be nullable when
        // x-kubernetes-list-type is set"). Upstream items are never nullable in any list, so the
        // generator clears it for atomic lists too.
        foreach (var root in Roots)
        {
            var nullable = Walk(root, "")
                .Where(x => x.Node["x-kubernetes-list-type"] is not null && x.Node["items"]?["nullable"] is not null)
                .Select(x => x.Path);

            nullable.Should().BeEmpty();
        }
    }

    [Fact]
    public void The_structural_check_finds_what_the_API_server_refuses()
    {
        // ContainerRestartRuleOnExitCodes.values as KubeOps first transpiled it, plus a list-map key
        // that is neither required nor defaulted and a node without a type.
        var schema = (JsonObject)JsonNode.Parse("""
            {"type": "object", "properties": {
              "values": {"type": "array", "x-kubernetes-list-type": "set", "items": {"type": "integer", "nullable": true}},
              "env": {"type": "array", "x-kubernetes-list-type": "map", "x-kubernetes-list-map-keys": ["name"],
                      "items": {"type": "object", "properties": {"name": {"type": "string"}}}},
              "untyped": {"description": "no type"}}}
            """)!;

        StructuralSchema.Violations(schema).Should().BeEquivalentTo(
            ".values[].nullable: cannot be nullable when x-kubernetes-list-type is set",
            ".env: list-map key name must be required or have a default",
            ".untyped: type must be set (structural schema)");
    }

    [Fact]
    public void Every_default_in_the_template_is_dropped_by_the_hash()
    {
        // The API server fills in a CRD default on every Singleton it serves. A default the hash
        // does not drop would make a template hash differently depending on whether it came
        // through the API server, and a CRD that adds a default would recreate pods.
        var inCrd = Walk(Template, "template")
            .Where(x => x.Node["default"] is not null)
            .Select(x => $"{x.Path}={(string?)x.Node["default"]}");
        var dropped = PodBuilder.CrdDefaults.Select(d => $"template.{d.List}[].{d.Key}={d.Default}");

        inCrd.Should().BeEquivalentTo(dropped);
    }

    [Fact]
    public void Ports_protocol_defaults_to_TCP_as_upstream()
    {
        var protocol = Container["properties"]!["ports"]!["items"]!["properties"]!["protocol"]!;

        ((string?)protocol["default"]).Should().Be("TCP");
    }

    [Fact]
    public void Template_does_not_preserve_unknown_fields()
    {
        // The operator reads spec.template into the KubernetesClient model, which drops fields it
        // does not know, so a preserved unknown field would be accepted and then silently never
        // reach the pod. The API server rejects (or, without strict field validation, prunes with
        // a warning) instead.
        Walk(Template, "template").Where(x => x.Node["x-kubernetes-preserve-unknown-fields"] is not null).Should().BeEmpty();
    }

    [Fact]
    public void The_model_drops_unknown_template_fields()
    {
        // Why the CRD must not preserve unknown pod fields (see above).
        var s = KubernetesJson.Deserialize<V1Singleton>(
            """{"spec":{"template":{"spec":{"futureField":true,"containers":[{"name":"a","image":"b","futureContainerField":1}]}}}}""");

        KubernetesJson.Serialize(PodBuilder.Build(s)).Should().NotContain("future");
    }

    [Fact]
    public void Description_names_the_Kubernetes_version_of_the_pod_schema()
    {
        ((string?)Template["description"]).Should().MatchRegex(@"Kubernetes 1\.\d+ API");
    }
}

/// <summary>
/// The CRD defaults ports[].protocol (TCP) and imagePullSecrets[].name (""), the server-side apply
/// keys that upstream defaults. The API server fills them in on every Singleton it serves, so a
/// defaulted value and an omitted one must hash the same.
/// </summary>
public sealed class CrdDefaultHashTests
{
    // The fixture of PodBuilderTests.Hash_is_pinned, whose port has no protocol.
    private static V1Singleton Pinned(string? protocol = null)
    {
        var s = WithStorage();
        var c = s.Spec.Template.Spec.Containers[0];
        c.Resources = new V1ResourceRequirements
        {
            Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("100m"), ["memory"] = new("128Mi") },
            Limits = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("1"), ["memory"] = new("1Gi") },
        };
        c.Ports = [new V1ContainerPort { Name = "http", ContainerPort = 3001, Protocol = protocol }];
        c.ReadinessProbe = new V1Probe { HttpGet = new V1HTTPGetAction { Path = "/", Port = "http" } };
        c.LivenessProbe = new V1Probe { TcpSocket = new V1TCPSocketAction { Port = 3001 } };
        return s;
    }

    private const string PinnedHash = "28c09e9f90480b0ccf69";

    // The hash of Pinned("TCP") with protocol: TCP kept in the input, which the operator never writes.
    private const string PinnedHashWithDefaultKept = "59ca9a3e0ba3334d7bed";

    private static V1Pod PodWithHash(V1Singleton s, string hash)
    {
        var pod = OwnedPod(s);
        pod.Metadata.Annotations[SingletonConstants.TemplateHashAnnotation] = hash;
        return pod;
    }

    private static V1ContainerPort Port(int port, string? protocol = null) => new() { ContainerPort = port, Protocol = protocol };

    private static V1Singleton WithPorts(params V1ContainerPort[] ports) =>
        Singleton(s => s.Spec.Template.Spec.Containers[0].Ports = ports);

    /// <summary>What the API server serves for <paramref name="written"/>: the CRD defaults filled in.</summary>
    private static V1Singleton Served(V1Singleton written)
    {
        var served = KubernetesJson.Deserialize<V1Singleton>(KubernetesJson.Serialize(written));
        var spec = served.Spec.Template.Spec;
        var ports = new[] { spec.Containers, spec.InitContainers ?? [] }.SelectMany(c => c).SelectMany(c => c.Ports ?? [])
            .Concat((spec.EphemeralContainers ?? []).SelectMany(c => c.Ports ?? []));
        foreach (var port in ports)
        {
            port.Protocol ??= "TCP";
        }

        foreach (var secret in spec.ImagePullSecrets ?? [])
        {
            secret.Name ??= "";
        }

        return served;
    }

    [Fact]
    public void Defaulted_protocol_hashes_as_if_it_were_absent()
    {
        PodBuilder.TemplateHash(Pinned("TCP")).Should().Be(PinnedHash).And.Be(PodBuilder.TemplateHash(Pinned()));
    }

    [Fact]
    public void Another_protocol_changes_the_hash()
    {
        PodBuilder.TemplateHash(Pinned("UDP")).Should().NotBe(PinnedHash);
    }

    [Fact]
    public void Pod_built_from_the_written_template_is_current_for_the_served_one()
    {
        // Written as `ports: [{containerPort: 3001}]`; the API server serves protocol: TCP.
        var s = Pinned("TCP");

        SingletonReconciler.ObservePod(s, PodWithHash(s, PodBuilder.TemplateHash(Pinned()))).Value.Should().BeOfType<PodRunning>();
    }

    [Fact]
    public void Only_the_normalised_hash_is_current()
    {
        var s = Pinned("TCP");

        PodBuilder.IsCurrentHash(s, PinnedHash).Should().BeTrue();
        PodBuilder.IsCurrentHash(s, PinnedHashWithDefaultKept).Should().BeFalse();
        PodBuilder.IsCurrentHash(s, null).Should().BeFalse();
        SingletonReconciler.ObservePod(s, PodWithHash(s, PinnedHashWithDefaultKept)).Value.Should().BeOfType<PodDrifted>();
    }

    [Fact]
    public void A_stale_pod_is_still_drifted()
    {
        var s = Pinned("TCP");

        var drifted = SingletonReconciler.ObservePod(s, PodWithHash(s, "0123456789abcdef0123")).Value.Should().BeOfType<PodDrifted>().Subject;
        drifted.DesiredHash.Should().Be(PinnedHash);
    }

    [Fact]
    public void Empty_image_pull_secret_name_hashes_as_if_it_were_absent()
    {
        var a = Singleton(s => s.Spec.Template.Spec.ImagePullSecrets = [new V1LocalObjectReference()]);
        var b = Singleton(s => s.Spec.Template.Spec.ImagePullSecrets = [new V1LocalObjectReference { Name = "" }]);
        var c = Singleton(s => s.Spec.Template.Spec.ImagePullSecrets = [new V1LocalObjectReference { Name = "regcred" }]);

        PodBuilder.TemplateHash(b).Should().Be(PodBuilder.TemplateHash(a));
        PodBuilder.TemplateHash(c).Should().NotBe(PodBuilder.TemplateHash(a));
    }

    [Fact]
    public void Written_and_served_templates_hash_the_same()
    {
        // Mixed explicit and omitted protocols, across containers, init containers and ephemeral
        // containers, with an unnamed pull secret: the served form (every default filled in)
        // hashes as written.
        var written = WithPorts(Port(80), Port(443, "TCP"), Port(53, "UDP"));
        written.Spec.Template.Spec.Containers.Add(new V1Container { Name = "sidecar", Image = "busybox", Ports = [Port(9090)] });
        written.Spec.Template.Spec.InitContainers = [new V1Container { Name = "init", Image = "busybox", Ports = [Port(7070, "TCP")] }];
        written.Spec.Template.Spec.EphemeralContainers = [new V1EphemeralContainer { Name = "debug", Image = "busybox", Ports = [Port(6060)] }];
        written.Spec.Template.Spec.ImagePullSecrets = [new V1LocalObjectReference()];

        PodBuilder.TemplateHash(Served(written)).Should().Be(PodBuilder.TemplateHash(written));
        PodBuilder.IsCurrentHash(Served(written), PodBuilder.TemplateHash(written)).Should().BeTrue();
    }

    [Fact]
    public void A_really_changed_template_is_never_current()
    {
        var before = WithPorts(Port(80), Port(443, "TCP"));
        var hash = PodBuilder.TemplateHash(before);

        // Another port, another protocol, a named pull secret, or any other field: drifted.
        PodBuilder.IsCurrentHash(Served(WithPorts(Port(81), Port(443, "TCP"))), hash).Should().BeFalse();
        PodBuilder.IsCurrentHash(Served(WithPorts(Port(80, "UDP"), Port(443, "TCP"))), hash).Should().BeFalse();
        PodBuilder.IsCurrentHash(Served(WithPorts(Port(80))), hash).Should().BeFalse();

        var withSecret = Served(before);
        withSecret.Spec.Template.Spec.ImagePullSecrets = [new V1LocalObjectReference { Name = "regcred" }];
        PodBuilder.IsCurrentHash(withSecret, hash).Should().BeFalse();

        var otherImage = Served(before);
        otherImage.Spec.Template.Spec.Containers[0].Image = "other:2";
        PodBuilder.IsCurrentHash(otherImage, hash).Should().BeFalse();

        // A UDP port is never defaulted: dropping its protocol is a change.
        PodBuilder.IsCurrentHash(WithPorts(Port(53, "UDP")), PodBuilder.TemplateHash(WithPorts(Port(53)))).Should().BeFalse();
    }

    [Fact]
    public void Hash_does_not_change_the_singleton()
    {
        var s = Pinned("TCP");

        _ = PodBuilder.TemplateHash(s);

        s.Spec.Template.Spec.Containers[0].Ports[0].Protocol.Should().Be("TCP");
    }
}
