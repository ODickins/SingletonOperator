using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using k8s;
using SingletonOperator.Core.Entities;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace SingletonOperator.Core.Tests;

/// <summary>
/// The JSON field names, read the way the API server sends them (unit tests elsewhere build the
/// objects in C#, so a wrong JsonPropertyName would only show up in the CRD check or e2e).
/// </summary>
public sealed class SpecJsonTests
{
    private static V1Singleton FromYaml(string yaml)
    {
        // The example is a multi-document file; the Singleton is the first document.
        var parser = new Parser(new StringReader(yaml));
        parser.Consume<StreamStart>();
        var graph = new DeserializerBuilder().Build().Deserialize(parser);
        return KubernetesJson.Deserialize<V1Singleton>(ToJson(graph)?.ToJsonString() ?? "null");
    }

    /// <summary>Untyped YAML gives every scalar as a string; type numbers and booleans as YAML would.</summary>
    private static JsonNode? ToJson(object? node) => node switch
    {
        IDictionary<object, object?> map => new JsonObject(map.Select(kv => KeyValuePair.Create((string)kv.Key, ToJson(kv.Value)))),
        IList<object?> list => new JsonArray([.. list.Select(ToJson)]),
        string text when long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) => JsonValue.Create(number),
        "true" => JsonValue.Create(true),
        "false" => JsonValue.Create(false),
        string text => JsonValue.Create(text),
        null => null,
        _ => throw new NotSupportedException(node.GetType().Name),
    };

    private static string Example()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "examples", "uptime-kuma.yaml");
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        throw new FileNotFoundException("examples/uptime-kuma.yaml not found above the test directory");
    }

    [Fact]
    public void The_example_reads_its_claims_from_volumeClaims()
    {
        var s = FromYaml(Example());

        s.Spec.VolumeClaims.Should().ContainSingle().Which.Metadata.Name.Should().Be("data");
    }

    [Fact]
    public void The_old_volumeClaimTemplates_field_is_not_read()
    {
        var s = FromYaml(Example().Replace("  volumeClaims:", "  volumeClaimTemplates:", StringComparison.Ordinal));

        s.Spec.VolumeClaims.Should().BeNull();
    }

    [Fact]
    public void Suspend_is_read_from_spec_suspend_and_defaults_to_running()
    {
        FromYaml(Example()).Spec.Suspend.Should().BeNull("omitted means running");

        var suspended = FromYaml(Example().Replace("  volumeClaims:", "  suspend: true\n  volumeClaims:", StringComparison.Ordinal));

        suspended.Spec.Suspend.Should().BeTrue();
    }
}
