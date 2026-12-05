// Generates the Singleton CRD and the operator's ClusterRole rules from the C# types,
// using the same KubeOps transpiler the operator is built against.
// Usage: CrdGen <chart-dir>
// Writes <chart-dir>/templates/crd-singletons.yaml and <chart-dir>/files/clusterrole-rules.yaml.
using System.Reflection;
using k8s;
using k8s.Models;
using KubeOps.Abstractions.Rbac;
using KubeOps.Transpiler;

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: CrdGen <chart-dir>");
    return 2;
}

var chartDir = Path.GetFullPath(args[0]);
Directory.CreateDirectory(Path.Combine(chartDir, "templates"));
Directory.CreateDirectory(Path.Combine(chartDir, "files"));

var appDir = AppContext.BaseDirectory;
var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
var aspnetDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(runtimeDir)!)!, "Microsoft.AspNetCore.App", Path.GetFileName(runtimeDir));
var paths = Directory.GetFiles(appDir, "*.dll")
    .Concat(Directory.GetFiles(runtimeDir, "*.dll"))
    .Concat(Directory.Exists(aspnetDir) ? Directory.GetFiles(aspnetDir, "*.dll") : [])
    .GroupBy(Path.GetFileName)
    .Select(g => g.First());

using var mlc = new MetadataLoadContext(new PathAssemblyResolver(paths), typeof(object).Assembly.GetName().Name);

var core = mlc.LoadFromAssemblyPath(Path.Combine(appDir, "SingletonOperator.Core.dll"));
var op = mlc.LoadFromAssemblyPath(Path.Combine(appDir, "SingletonOperator.dll"));

var entity = core.GetType("SingletonOperator.Core.Entities.V1Singleton", throwOnError: true)!;
var crd = mlc.Transpile(entity);
crd.ApiVersion = "apiextensions.k8s.io/v1";
crd.Kind = "CustomResourceDefinition";
crd.Metadata.Labels = null;
// Never let `helm uninstall` delete the CRD: that would cascade to every Singleton.
crd.Metadata.Annotations = new Dictionary<string, string> { ["helm.sh/resource-policy"] = "keep" };

// KubeOps emits ObjectMeta as a bare `type: object`. In a structural schema that prunes
// everything under spec.template.metadata, which would silently drop template labels and
// annotations. Describe the two fields the operator honours.
var stringMap = new V1JSONSchemaProps { Type = "object", AdditionalProperties = new V1JSONSchemaProps { Type = "string" } };
foreach (var version in crd.Spec.Versions)
{
    var root = version.Schema.OpenAPIV3Schema;
    FixSchema(root, path: "");

    // The pod is named after the Singleton and the name is a label value: at most 63 characters.
    // Enforced by the API server itself, independent of the optional admission policy.
    root.XKubernetesValidations =
    [
        new V1ValidationRule
        {
            Rule = "self.metadata.name.size() <= 63",
            Message = "metadata.name must be at most 63 characters: it becomes the pod name and the odickins.github.io/singleton label value.",
        },
    ];

    var template = root.Properties["spec"].Properties["template"];
    template.Properties["metadata"] = new V1JSONSchemaProps
    {
        Type = "object",
        Description = "Labels and annotations copied onto the pod. Other metadata fields are not used.",
        Properties = new Dictionary<string, V1JSONSchemaProps> { ["labels"] = stringMap, ["annotations"] = stringMap },
    };
}

var rbacAttributes = op.GetTypes()
    .SelectMany(t => t.GetCustomAttributesData())
    .Where(a => a.AttributeType.Name is nameof(EntityRbacAttribute) or nameof(GenericRbacAttribute))
    .ToList();
var role = mlc.Transpile(rbacAttributes);
var rules = role
    .Select(r => new V1PolicyRule { ApiGroups = r.ApiGroups, Resources = r.Resources, Verbs = r.Verbs })
    .DistinctBy(r => KubernetesYaml.Serialize(r))
    .OrderBy(r => string.Join(',', r.ApiGroups ?? []), StringComparer.Ordinal)
    .ThenBy(r => string.Join(',', r.Resources ?? []), StringComparer.Ordinal)
    .ToList();

// KubeOps maps resource.Quantity to `type: string`, so `cpu: 1` or `nvidia.com/gpu: 1` (YAML
// integers) would be rejected although Pods accept them. Rewrite quantity fields the way the
// Kubernetes OpenAPI does (int-or-string with the quantity pattern). Also keep the labels and
// annotations of embedded ObjectMeta (e.g. ephemeral volumeClaimTemplate.metadata) from being pruned.
static void FixSchema(V1JSONSchemaProps node, string path)
{
    if (node.Properties is { } props)
    {
        foreach (var (name, child) in props.ToList())
        {
            if (name is "limits" or "requests" or "overhead" && child.AdditionalProperties is V1JSONSchemaProps { Type: "string" })
            {
                child.AdditionalProperties = Quantity();
            }
            else if (name is "sizeLimit" && child.Type == "string")
            {
                props[name] = Quantity(child.Description);
            }
            else if (name == "metadata" && path.Length > 0 && child.Type == "object" && child.Properties is null)
            {
                child.Properties = new Dictionary<string, V1JSONSchemaProps>
                {
                    ["labels"] = new() { Type = "object", AdditionalProperties = new V1JSONSchemaProps { Type = "string" } },
                    ["annotations"] = new() { Type = "object", AdditionalProperties = new V1JSONSchemaProps { Type = "string" } },
                };
            }

            FixSchema(props[name], $"{path}.{name}");
        }
    }

    if (node.Items is V1JSONSchemaProps items)
    {
        FixSchema(items, path + "[]");
    }

    if (node.AdditionalProperties is V1JSONSchemaProps additional)
    {
        FixSchema(additional, path + "{}");
    }
}

static V1JSONSchemaProps Quantity(string? description = null) => new()
{
    Description = description,
    AnyOf = [new V1JSONSchemaProps { Type = "integer" }, new V1JSONSchemaProps { Type = "string" }],
    Pattern = @"^(\+|-)?(([0-9]+(\.[0-9]*)?)|(\.[0-9]+))(([KMGTPE]i)|[numkMGTPE]|([eE](\+|-)?(([0-9]+(\.[0-9]*)?)|(\.[0-9]+))))?$",
    XKubernetesIntOrString = true,
};

const string header = "# GENERATED by build/generate-crds.ps1 from the C# types. Do not edit.\n";

// The CRD lives in templates/ (not crds/) so `helm upgrade` updates it; gate it on crds.install
// and add the chart's labels. The generated YAML contains no template delimiters.
var crdYaml = KubernetesYaml.Serialize(crd).Replace("\r\n", "\n", StringComparison.Ordinal);
const string metadataLine = "metadata:\n";
var labels = "  labels:\n    {{- include \"singleton-operator.labels\" . | nindent 4 }}\n";
var at = crdYaml.IndexOf(metadataLine, StringComparison.Ordinal);
if (at < 0 || crdYaml.Contains("{{", StringComparison.Ordinal))
{
    Console.Error.WriteLine("unexpected CRD YAML shape");
    return 1;
}

crdYaml = crdYaml.Insert(at + metadataLine.Length, labels);
var crdTemplate = "{{- if .Values.crds.install }}\n" + header + crdYaml.TrimEnd('\n') + "\n{{- end }}\n";

var crdPath = Path.Combine(chartDir, "templates", "crd-singletons.yaml");
var rulesPath = Path.Combine(chartDir, "files", "clusterrole-rules.yaml");
File.WriteAllText(crdPath, crdTemplate);
File.WriteAllText(rulesPath, header + KubernetesYaml.Serialize(rules).Replace("\r\n", "\n", StringComparison.Ordinal));
Console.WriteLine($"wrote {crdPath}");
Console.WriteLine($"wrote {rulesPath} ({rules.Count} rules)");
return 0;
