using System;
using System.IO;
using System.Linq;
using AngleSharp.Dom;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using static Soenneker.Finra.Runners.OpenApiClient.Utils.OpenApi;

namespace Soenneker.Finra.Runners.OpenApiClient.Utils;

internal sealed class DatasetCatalog
{
    private readonly JsonObject _paths = new();
    private readonly JsonObject _schemas = new();
    private static string Text(IElement node) => Regex.Replace(node.TextContent, @"\s+", " ").Trim();

    internal void Add(IElement section, JsonObject? source)
    {
        var table = section.QuerySelector("table") ?? throw new InvalidDataException("Missing dataset table " + section.Id);
        var rows = table.QuerySelectorAll("tr").Select(r => r.Children.Where(c => c.LocalName is "td" or "th").Select(Text).ToArray())
            .Where(row => row.Length >= 2).ToArray();
        if (rows.Length < 2 || !rows[0][0].Equals("group", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unrecognized dataset table " + section.Id);

        string text = Text(section);
        var methods = Regex.Matches(text, @"(?i)\b(GET|POST)\s+(?:(v\d+)\s+)?/data/group/\{group\}/name/\{dataset\}(/id/\{id\})?");
        if (methods.Count == 0)
            throw new InvalidDataException("Missing methods for " + section.Id);

        foreach (var row in rows.Skip(1))
        {
            string group = row[0], name = row[1];
            if (!Regex.IsMatch(group, @"^\w+$") || !Regex.IsMatch(name, @"^\w+$"))
                throw new InvalidDataException("Invalid dataset identifier " + section.Id);

            string model = char.ToUpperInvariant(group[0]) + group[1..] + char.ToUpperInvariant(name[0]) + name[1..] + "Record";
            var sample = ResponseSample(section);
            JsonObject shape = Record(source, sample);
            if (sample is JsonArray && shape["type"]?.ToString() == "object")
                shape = ArrayOf(shape);
            bool array = shape["type"]?.ToString() == "array";
            _schemas[model] = array ? shape["items"]!.DeepClone() : shape;
            foreach (Match method in methods)
            {
                bool byId = method.Groups[3].Success;
                string verb = method.Groups[1].Value.ToLowerInvariant();
                string prefix = method.Groups[2].Success ? "/" + method.Groups[2].Value : "";
                string path = $"{prefix}/data/group/{group}/name/{name}" + (byId ? "/id/{id}" : "");
                var parameters = new JsonArray(Parameter("Data-API-Version", "header", Type("string")));
                if (byId)
                    parameters.Add((JsonNode)Parameter("id", "path", Type("string")));
                if (verb == "get")
                {
                    foreach (string key in new[] { "fields", "limit", "offset", "sortFields", "async", "quotevalues" })
                        parameters.Add((JsonNode)Parameter(key, "query", Type(key is "limit" or "offset" ? "integer" : key is "async" or "quotevalues" ? "boolean" : "string")));
                    foreach (Match url in Regex.Matches(text, @"(?i)/name/" + Regex.Escape(name) + @"(?:Mock)?\?([^\s<]+)"))
                        foreach (Match query in Regex.Matches(url.Groups[1].Value, @"(?:^|&)([\w.-]+)="))
                            if (!parameters.Any(p => string.Equals(p!["name"]!.ToString(), query.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))
                                parameters.Add((JsonNode)Parameter(query.Groups[1].Value, "query", Type("string")));
                }
                var operations = (_paths[path] ??= new JsonObject()).AsObject();
                bool asyncOnly = text.Contains("only asynchronous", StringComparison.OrdinalIgnoreCase);
                var response = asyncOnly ? Ref("AsyncReceipt") : array && !byId ? ArrayOf(Ref(model)) : Ref(model);
                operations[verb] = Operation(verb + model + (byId ? "ById" : ""), response, parameters, verb == "post" ? Ref("QueryRequest") : null);
            }
        }
    }

    private static JsonNode? ResponseSample(IElement section)
    {
        foreach (var code in section.QuerySelectorAll("code"))
        {
            var container = code.ParentElement?.Closest("[class*='codesnippet-custom']");
            if (container == null || !Text(container).Split("Copy", 2)[0].Contains("Response", StringComparison.OrdinalIgnoreCase))
                continue;
            string raw = code.TextContent.Trim();
            if (raw.StartsWith('[') || raw.StartsWith('{'))
            {
                try { return JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true }); }
                catch (JsonException) { continue; }
            }
        }
        return null;
    }

    private static JsonObject Record(JsonObject? source, JsonNode? sample)
    {
        if (source?["fields"] is JsonArray { Count: > 0 } fields)
        {
            var props = new JsonObject();
            foreach (var field in fields)
            {
                string name = field!["name"]!.ToString();
                var schema = field["type"]?.ToString().ToLowerInvariant() switch
                {
                    "string" or "date" or "datetime" => Type("string"),
                    "number" => Type("number"),
                    "boolean" => Type("boolean"),
                    "arraystring" or "array<string>" => ArrayOf(Type("string")),
                    _ => new JsonObject()
                };
                if (field["description"] != null)
                    schema["description"] = field["description"]!.ToString();
                props[name] = schema;
            }
            return ArrayOf(Model(props));
        }
        if (source != null)
        {
            JsonObject parsed = ConvertSchema(source, source, 0);
            JsonObject? row = sample is JsonArray rows ? rows.FirstOrDefault() as JsonObject : sample as JsonObject;
            var fieldsInSchema = (parsed["items"] ?? parsed)["properties"] as JsonObject;
            if (row == null || fieldsInSchema != null && row.Any(entry => fieldsInSchema.ContainsKey(entry.Key)))
                return parsed;
        }
        return sample == null ? Type("object") : Infer(sample, 0);
    }

    private static JsonObject Infer(JsonNode? value, int depth)
    {
        if (depth > 6 || value == null)
            return new JsonObject();
        if (value is JsonArray items)
            return ArrayOf(Infer(items.FirstOrDefault(), depth + 1));
        if (value is JsonObject obj)
        {
            var properties = new JsonObject();
            foreach (var (key, child) in obj)
                properties[key] = Infer(child, depth + 1);
            return Model(properties);
        }
        return Type(value.GetValueKind() switch
        {
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => "string"
        });
    }

    private static JsonObject ConvertSchema(JsonObject node, JsonObject root, int depth)
    {
        if (depth > 8)
            return new JsonObject();
        if (node["$ref"]?.ToString() is string reference && reference.StartsWith("#/", StringComparison.Ordinal))
        {
            JsonNode? target = root;
            foreach (var segment in reference[2..].Split('/'))
                target = target?[segment];
            if (target is JsonObject obj)
                return ConvertSchema(obj, root, depth + 1);
        }
        if (node["properties"] is JsonObject fields)
        {
            var properties = new JsonObject();
            foreach (var (key, value) in fields)
                if (value is JsonObject field)
                    properties[key] = ConvertSchema(field, root, depth + 1);
            return Model(properties);
        }
        if (node["items"] is JsonObject item)
            return ArrayOf(ConvertSchema(item, root, depth + 1));
        string? type = node["type"] is JsonArray types ? types.FirstOrDefault(t => t?.ToString() != "null")?.ToString() : node["type"]?.ToString();
        return type is "string" or "boolean" or "integer" or "number" or "object" ? Type(type) : new JsonObject();
    }

    internal void AddEvent(IElement section)
    {
        Match endpoint = Regex.Match(Text(section), @"https://api\.finra\.org(/notifications/group/[\w-]+/event-type/([\w-]+))", RegexOptions.IgnoreCase);
        if (!endpoint.Success)
            throw new InvalidDataException("Missing event request for " + section.Id);
        string model = endpoint.Groups[2].Value + "Notification";
        JsonNode? item = ResponseSample(section) is JsonArray rows ? rows.FirstOrDefault() : null;
        _schemas[model] = item is JsonObject ? Infer(item, 0) : Model(new()
        {
            ["notificationId"] = Type("string"), ["eventType"] = Type("string"), ["eventDateTime"] = Type("string"), ["details"] = Type("object")
        });
        _paths[endpoint.Groups[1].Value] = new JsonObject
        {
            ["get"] = Operation("List" + model, ArrayOf(Ref(model)), new JsonArray(
                Parameter("startDateTime", "query", Type("string")), Parameter("endDateTime", "query", Type("string"))))
        };
    }

    internal void AddFiling(IElement section, JsonObject? source)
    {
        string text = Text(section);
        Match example = Regex.Match(text, @"https://api\.finra\.org(/v\d+/submissions/filings/[\w-]+/([\w-]+))", RegexOptions.IgnoreCase);
        if (!example.Success || source == null)
            throw new InvalidDataException("Incomplete submission reference " + section.Id);
        string request = example.Groups[2].Value.Replace("-", "") + "SubmissionRequest";
        JsonObject body = ConvertSchema(source, source, 0);
        if (body["properties"]?["filing"]?["properties"] is JsonObject filing)
        {
            if (filing.ContainsKey("metadata"))
                filing["metadata"] = Model(new()
                {
                    ["filingStatus"] = Type("string"), ["filingType"] = Type("string"),
                    ["individualCrdNumber"] = Type("integer"), ["dateOfBirth"] = Type("string")
                });
            if (filing.ContainsKey("operations"))
                filing["operations"] = ArrayOf(Model(new() { ["op"] = Type("string"), ["path"] = Type("string"), ["value"] = new JsonObject() }));
        }
        _schemas[request] = body;
        _schemas["SubmissionResult"] ??= Model(new()
        {
            ["id"] = Type("string"), ["group"] = Type("string"), ["name"] = Type("string"), ["filing"] = Type("object"),
            ["resultStatus"] = Type("string"), ["errors"] = ArrayOf(Type("object"))
        });
        var methods = Regex.Matches(text, @"(?i)\b(GET|POST|PUT|PATCH|DELETE)\s+/?v\d+/submissions/filings/\{group\}/\{name\}");
        if (methods.Count == 0)
            throw new InvalidDataException("Missing submission methods for " + section.Id);
        foreach (string verb in methods.Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct())
        {
            bool byId = verb != "post";
            string path = example.Groups[1].Value + (byId ? "/{id}" : "");
            var parameters = new JsonArray();
            if (byId)
                parameters.Add((JsonNode)Parameter("id", "path", Type("string")));
            var op = Operation(verb + request, Ref("SubmissionResult"), parameters, verb is "get" or "delete" ? null : Ref(request));
            if (verb != "get")
                op["responses"]!["202"] = new JsonObject { ["description"] = "Accepted" };
            (_paths[path] ??= new JsonObject())[verb] = op;
        }
    }

    internal JsonObject Build()
    {
        if (_paths.Count == 0)
            throw new InvalidDataException("No FINRA datasets discovered.");
        _schemas["CompareFilter"] = Model(new() { ["fieldName"] = Type("string"), ["fieldValue"] = new JsonObject(), ["compareType"] = Type("string") });
        _schemas["DateRangeFilter"] = Model(new() { ["fieldName"] = Type("string"), ["startDate"] = Type("string"), ["endDate"] = Type("string") });
        _schemas["DomainFilter"] = Model(new() { ["fieldName"] = Type("string"), ["values"] = ArrayOf(Type("string")) });
        _schemas["QueryRequest"] = Model(new()
        {
            ["fields"] = ArrayOf(Type("string")), ["sortFields"] = ArrayOf(Type("string")), ["limit"] = Type("integer"), ["offset"] = Type("integer"),
            ["async"] = Type("boolean"), ["quoteValues"] = Type("boolean"), ["delimiter"] = Type("string"),
            ["compareFilters"] = ArrayOf(Ref("CompareFilter")), ["dateRangeFilters"] = ArrayOf(Ref("DateRangeFilter")), ["domainFilters"] = ArrayOf(Ref("DomainFilter"))
        });
        _schemas["AsyncReceipt"] = Model(new() { ["requestId"] = Type("string"), ["checkStatusLink"] = Type("string"), ["resultLink"] = Type("string") });
        _schemas["Dataset"] = Model(new() { ["group"] = Type("string"), ["name"] = Type("string"), ["description"] = Type("string"), ["status"] = Type("string"), ["dataVersion"] = Type("integer") });
        _schemas["Metadata"] = Model(new() { ["datasetGroup"] = Type("string"), ["datasetName"] = Type("string"), ["fields"] = ArrayOf(Model(new() { ["name"] = Type("string"), ["type"] = Type("string"), ["description"] = Type("string") })) });
        _paths["/datasets"] = new JsonObject { ["get"] = Operation("ListDatasets", Model(new() { ["datasets"] = ArrayOf(Ref("Dataset")) }),
            new JsonArray(Parameter("group","query",Type("string")),Parameter("name","query",Type("string")))) };
        foreach (string kind in new[] { "metadata", "partitions", "data" })
        {
            var parameters = new JsonArray(Parameter("group", "path", Type("string")), Parameter("dataset", "path", Type("string")));
            var operations = new JsonObject { ["get"] = Operation("Read" + kind, kind == "metadata" ? Ref("Metadata") : kind == "data" ? ArrayOf(Type("object")) : Type("object"), parameters) };
            if (kind == "data")
                operations["post"] = Operation("QueryDataset", ArrayOf(Type("object")), parameters.DeepClone().AsArray(), Ref("QueryRequest"));
            _paths["/" + kind + "/group/{group}/name/{dataset}"] = operations;
        }
        var spec = Document(_paths, _schemas);
        spec["components"]!["securitySchemes"] = new JsonObject { ["bearerAuth"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer" } };
        spec["security"] = new JsonArray(new JsonObject { ["bearerAuth"] = new JsonArray() });
        return spec;
    }
}




