// Offline checks of the structural-schema rules the API server applies to a CRD's
// openAPIV3Schema (k8s.io/apiextensions-apiserver, validation.go and the structural schema
// package). The generator runs them on the CRD it is about to write and fails on any violation,
// and tests/Operator.Core.Tests links this file to run them on the committed chart, so a CRD the
// API server would refuse never reaches `helm install`.
//
// These are the rules that a schema assembled from transpiled models and hand-written markers can
// break; they are not the API server's whole validation. Rendering the CRD into a real cluster
// (the e2e suite) remains the final check.
//
// Works on System.Text.Json nodes so both a serialized V1JSONSchemaProps (JSON booleans) and the
// chart YAML read as strings ("true") can be checked.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SingletonOperator.CrdGen;

internal static class StructuralSchema
{
    private static readonly string[] Junctors = ["allOf", "anyOf", "oneOf", "not"];
    private static readonly string[] ScalarTypes = ["string", "integer", "number", "boolean"];

    /// <summary>Every violation in <paramref name="root"/> (an openAPIV3Schema), as "path: problem".</summary>
    public static List<string> Violations(JsonObject root)
    {
        var errors = new List<string>();
        Check(root, "", isRoot: true, errors);
        return errors;
    }

    private static void Check(JsonObject node, string path, bool isRoot, List<string> errors)
    {
        var at = path.Length == 0 ? "<root>" : path;
        var type = Text(node["type"]);
        var intOrString = IsTrue(node["x-kubernetes-int-or-string"]);
        var preserveUnknown = node["x-kubernetes-preserve-unknown-fields"];

        if (string.IsNullOrEmpty(type) && !intOrString && !IsTrue(preserveUnknown))
        {
            errors.Add($"{at}: type must be set (structural schema)");
        }

        if (preserveUnknown is not null && !IsTrue(preserveUnknown))
        {
            errors.Add($"{at}: x-kubernetes-preserve-unknown-fields must be true or absent");
        }

        if (node["properties"] is not null && node["additionalProperties"] is not null)
        {
            errors.Add($"{at}: properties and additionalProperties are mutually exclusive");
        }

        if (type == "array" && node["items"] is not JsonObject)
        {
            errors.Add($"{at}: an array must have a single items schema");
        }

        CheckListType(node, at, type, errors);
        CheckMapType(node, at, type, errors);

        if (isRoot && node["properties"]?["metadata"]?["properties"] is JsonObject metadata)
        {
            foreach (var (name, _) in metadata.Where(kv => kv.Key is not ("name" or "generateName")))
            {
                errors.Add($"{at}.metadata.{name}: only metadata.name and metadata.generateName may be specified");
            }
        }

        foreach (var junctor in Junctors)
        {
            foreach (var branch in Branches(node[junctor]))
            {
                CheckJunctorBranch(branch, $"{at}.{junctor}", intOrString, errors);
            }
        }

        foreach (var (name, child) in node["properties"] as JsonObject ?? [])
        {
            if (child is JsonObject o)
            {
                Check(o, $"{path}.{name}", isRoot: false, errors);
            }
        }

        if (node["items"] is JsonObject items)
        {
            Check(items, path + "[]", isRoot: false, errors);
        }

        if (node["additionalProperties"] is JsonObject values)
        {
            Check(values, path + "{}", isRoot: false, errors);
        }
    }

    private static void CheckListType(JsonObject node, string at, string? type, List<string> errors)
    {
        var listType = Text(node["x-kubernetes-list-type"]);
        var keys = (node["x-kubernetes-list-map-keys"] as JsonArray)?.Select(Text).ToList();
        if (keys is not null && listType != "map")
        {
            errors.Add($"{at}: x-kubernetes-list-map-keys requires x-kubernetes-list-type: map");
        }

        if (listType is null)
        {
            return;
        }

        if (listType is not ("atomic" or "set" or "map"))
        {
            errors.Add($"{at}: x-kubernetes-list-type must be atomic, set or map, not {listType}");
            return;
        }

        if (type != "array")
        {
            errors.Add($"{at}: x-kubernetes-list-type requires type: array");
            return;
        }

        if (node["items"] is not JsonObject items || listType == "atomic")
        {
            return;
        }

        if (IsTrue(items["nullable"]))
        {
            errors.Add($"{at}[].nullable: cannot be nullable when x-kubernetes-list-type is {listType}");
        }

        var itemType = Text(items["type"]);
        if (listType == "set")
        {
            var atomicItems = (itemType == "object" && Text(items["x-kubernetes-map-type"]) == "atomic")
                || (itemType == "array" && Text(items["x-kubernetes-list-type"]) == "atomic");
            if (!ScalarTypes.Contains(itemType) && !atomicItems)
            {
                errors.Add($"{at}: x-kubernetes-list-type: set needs scalar items, or atomic objects or arrays");
            }

            return;
        }

        if (itemType != "object")
        {
            errors.Add($"{at}: x-kubernetes-list-type: map needs object items");
        }

        if (keys is null || keys.Count == 0)
        {
            errors.Add($"{at}: x-kubernetes-list-type: map needs x-kubernetes-list-map-keys");
            return;
        }

        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
        {
            errors.Add($"{at}: x-kubernetes-list-map-keys must be unique");
        }

        var required = (items["required"] as JsonArray ?? []).Select(Text).ToHashSet(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (items["properties"]?[key!] is not JsonObject keySchema)
            {
                errors.Add($"{at}: list-map key {key} is not a property of the items");
                continue;
            }

            if (!ScalarTypes.Contains(Text(keySchema["type"])))
            {
                errors.Add($"{at}: list-map key {key} must be a scalar");
            }

            if (IsTrue(keySchema["nullable"]))
            {
                errors.Add($"{at}: list-map key {key} must not be nullable");
            }

            if (!required.Contains(key) && keySchema["default"] is null)
            {
                errors.Add($"{at}: list-map key {key} must be required or have a default");
            }
        }
    }

    private static void CheckMapType(JsonObject node, string at, string? type, List<string> errors)
    {
        var mapType = Text(node["x-kubernetes-map-type"]);
        if (mapType is null)
        {
            return;
        }

        if (mapType is not ("granular" or "atomic"))
        {
            errors.Add($"{at}: x-kubernetes-map-type must be granular or atomic, not {mapType}");
        }

        if (type != "object")
        {
            errors.Add($"{at}: x-kubernetes-map-type requires type: object");
        }
    }

    // Inside allOf/anyOf/oneOf/not only value validations are allowed. The one exception is the
    // int-or-string idiom, anyOf: [{type: integer}, {type: string}].
    private static void CheckJunctorBranch(JsonObject branch, string at, bool intOrString, List<string> errors)
    {
        foreach (var (name, _) in branch)
        {
            var allowed = name switch
            {
                "description" or "default" or "nullable" or "additionalProperties" or "title" => false,
                "type" => intOrString && Text(branch["type"]) is "integer" or "string",
                _ => !name.StartsWith("x-kubernetes-", StringComparison.Ordinal),
            };
            if (!allowed)
            {
                errors.Add($"{at}: {name} is not allowed inside a logical junctor");
            }
        }

        foreach (var junctor in Junctors)
        {
            foreach (var nested in Branches(branch[junctor]))
            {
                CheckJunctorBranch(nested, $"{at}.{junctor}", intOrString: false, errors);
            }
        }
    }

    private static IEnumerable<JsonObject> Branches(JsonNode? node) => node switch
    {
        JsonArray a => a.OfType<JsonObject>(),
        JsonObject o => [o],
        _ => [],
    };

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool IsTrue(JsonNode? node) => node is JsonValue v && (v.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => v.GetValue<string>() == "true",
        _ => false,
    });
}
