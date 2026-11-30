// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kuestenlogik.Bowire.Scaffold;

/// <summary>One generated file.</summary>
/// <param name="Path">Relative to the scaffold's folder, forward slashes.</param>
/// <param name="Kind"><c>spec</c>, <c>schema</c>, <c>stub</c>, <c>collection</c>, <c>test</c> or <c>readme</c>.</param>
/// <param name="Language">For the editor: <c>yaml</c>, <c>protobuf</c>, <c>csharp</c>, <c>go</c>, <c>javascript</c>, <c>python</c>, <c>rust</c>, <c>toml</c>, <c>xml</c>, <c>json</c>, <c>markdown</c>.</param>
/// <param name="Content">The file.</param>
public sealed record ScaffoldFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("content")] string Content);

/// <summary>
/// Turns a <see cref="ScaffoldSpec"/> into files (#177). A pure function of
/// the spec and the templates embedded in this assembly: the same spec gives
/// the same bytes on every machine, whichever model wrote it.
/// </summary>
public static class ScaffoldGenerator
{
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Generate every file for a spec; throws on a spec that does not normalize.</summary>
    public static IReadOnlyList<ScaffoldFile> Generate(ScaffoldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var (normalized, errors) = spec.Normalize();
        if (normalized is null) throw new ArgumentException(string.Join("; ", errors), nameof(spec));
        spec = normalized;

        var model = BuildModel(spec);
        var files = new List<ScaffoldFile>
        {
            new("bowire-scaffold.json", "spec", "json", JsonSerializer.Serialize(spec, s_json) + "\n"),
        };
        var service = spec.Service!;
        if (spec.Protocol == "graphql")
        {
            // #754 — SDL first: schema.graphql is the contract, the stub resolves it.
            files.Add(new("schema.graphql", "schema", "graphql", Render("graphql/schema.graphql.tmpl", model)));
            switch (spec.Language)
            {
                case "go":
                    files.Add(new("main.go", "stub", "go", Render("graphql/go/main.go.tmpl", model)));
                    files.Add(new("go.mod", "stub", "go", Render("graphql/go/go.mod.tmpl", model)));
                    break;
                case "node":
                    files.Add(new("server.mjs", "stub", "javascript", Render("graphql/node/server.mjs.tmpl", model)));
                    files.Add(new("package.json", "stub", "json", Render("graphql/node/package.json.tmpl", model)));
                    break;
                case "python":
                    files.Add(new("server.py", "stub", "python", Render("graphql/python/server.py.tmpl", model)));
                    files.Add(new("requirements.txt", "stub", "text", Render("graphql/python/requirements.txt.tmpl", model)));
                    break;
                case "rust":
                    files.Add(new("src/main.rs", "stub", "rust", Render("graphql/rust/main.rs.tmpl", model)));
                    files.Add(new("Cargo.toml", "stub", "toml", Render("graphql/rust/Cargo.toml.tmpl", model)));
                    break;
                default:
                    files.Add(new("Program.cs", "stub", "csharp", Render("graphql/csharp/program-cs.tmpl", model)));
                    files.Add(new(service + ".csproj", "stub", "xml", Render("graphql/csharp/project.csproj.tmpl", model)));
                    break;
            }
        }
        else if (spec.Protocol == "rest")
        {
            files.Add(new("openapi.yaml", "schema", "yaml", Render("rest/openapi.yaml.tmpl", model)));
            switch (spec.Language)
            {
                case "go":
                    files.Add(new("main.go", "stub", "go", Render("rest/go/main.go.tmpl", model)));
                    files.Add(new("go.mod", "stub", "go", Render("rest/go/go.mod.tmpl", model)));
                    break;
                case "node":
                    files.Add(new("server.mjs", "stub", "javascript", Render("rest/node/server.mjs.tmpl", model)));
                    files.Add(new("package.json", "stub", "json", Render("rest/node/package.json.tmpl", model)));
                    break;
                case "python":
                    files.Add(new("server.py", "stub", "python", Render("rest/python/server.py.tmpl", model)));
                    break;
                case "rust":
                    files.Add(new("src/main.rs", "stub", "rust", Render("rest/rust/main.rs.tmpl", model)));
                    files.Add(new("Cargo.toml", "stub", "toml", Render("rest/rust/Cargo.toml.tmpl", model)));
                    break;
                default:
                    files.Add(new("Program.cs", "stub", "csharp", Render("rest/program-cs.tmpl", model)));
                    files.Add(new(service + ".csproj", "stub", "xml", Render("rest/project.csproj.tmpl", model)));
                    break;
            }
        }
        else
        {
            var proto = (string)model["protoFile"]!;
            files.Add(new(proto, "schema", "protobuf", Render("grpc/service.proto.tmpl", model)));
            switch (spec.Language)
            {
                case "go":
                    files.Add(new("main.go", "stub", "go", Render("grpc/go/main.go.tmpl", model)));
                    files.Add(new("go.mod", "stub", "go", Render("grpc/go/go.mod.tmpl", model)));
                    files.Add(new("buf.yaml", "stub", "yaml", Render("grpc/go/buf.yaml.tmpl", model)));
                    files.Add(new("buf.gen.yaml", "stub", "yaml", Render("grpc/go/buf.gen.yaml.tmpl", model)));
                    break;
                case "node":
                    files.Add(new("server.mjs", "stub", "javascript", Render("grpc/node/server.mjs.tmpl", model)));
                    files.Add(new("package.json", "stub", "json", Render("grpc/node/package.json.tmpl", model)));
                    break;
                case "python":
                    files.Add(new("server.py", "stub", "python", Render("grpc/python/server.py.tmpl", model)));
                    files.Add(new("requirements.txt", "stub", "text", Render("grpc/python/requirements.txt.tmpl", model)));
                    break;
                case "rust":
                    files.Add(new("src/main.rs", "stub", "rust", Render("grpc/rust/main.rs.tmpl", model)));
                    files.Add(new("build.rs", "stub", "rust", Render("grpc/rust/build.rs.tmpl", model)));
                    files.Add(new("Cargo.toml", "stub", "toml", Render("grpc/rust/Cargo.toml.tmpl", model)));
                    break;
                default:
                    files.Add(new(service + "Service.cs", "stub", "csharp", Render("grpc/service-cs.tmpl", model)));
                    files.Add(new("Program.cs", "stub", "csharp", Render("grpc/program-cs.tmpl", model)));
                    files.Add(new(service + ".csproj", "stub", "xml", Render("grpc/project.csproj.tmpl", model)));
                    break;
            }
        }
        files.Add(new("bowire/" + (string)model["collectionFile"]!, "collection", "json", Collection(spec, model)));
        files.Add(new("bowire/" + (string)model["testFile"]!, "test", "json", SmokeTest(spec, model)));
        files.Add(new("README.md", "readme", "markdown", Render("README.md.tmpl", model)));
        return files;
    }

    private static Dictionary<string, object?> BuildModel(ScaffoldSpec spec)
    {
        var entity = spec.Entity;
        var plural = ScaffoldNames.Plural(entity);
        var service = spec.Service!;
        var baseUri = new Uri(spec.BaseUrl!);
        var port = baseUri.Port;
        var grpc = spec.Protocol == "grpc";
        var graphql = spec.Protocol == "graphql";
        var fields = spec.Fields.Select((f, i) => (IReadOnlyDictionary<string, object?>)FieldModel(f, i, spec.Fields.Count)).ToList();
        var route = ScaffoldNames.Lower(plural);
        var protoFile = ScaffoldNames.Snake(service) + ".proto";
        var package = ScaffoldNames.Snake(service) + ".v1";
        var pluralSnake = ScaffoldNames.Snake(ScaffoldSpec.Camel(plural));
        var entitySnake = ScaffoldNames.Snake(ScaffoldSpec.Camel(entity));
        var keeping = "keeping " + ScaffoldSpec.Camel(plural) + " in memory";
        var stubFiles = graphql
            ? spec.Language switch
            {
                "go" => [Row("main.go", "graph-gophers/graphql-go server resolving the embedded schema, " + keeping), Row("go.mod", "The module")],
                "node" => [Row("server.mjs", "graphql-http server resolving the schema, " + keeping), Row("package.json", "The package: graphql, graphql-http")],
                "python" => [Row("server.py", "graphql-core on http.server, resolving the schema, " + keeping), Row("requirements.txt", "graphql-core")],
                "rust" => [Row("src/main.rs", "async-graphql on axum, its types matching the schema, " + keeping), Row("Cargo.toml", "The crate")],
                _ => new List<IReadOnlyDictionary<string, object?>>
                {
                    Row("Program.cs", "Hot Chocolate server resolving the schema, " + keeping),
                    Row(service + ".csproj", "The project"),
                },
            }
            : grpc
            ? spec.Language switch
            {
                "go" => [Row("main.go", "grpc-go server with reflection, " + keeping), Row("go.mod", "The module"),
                    Row("buf.yaml", "buf's module file"), Row("buf.gen.yaml", "What `go generate` generates into gen/")],
                "node" => [Row("server.mjs", "@grpc/grpc-js server with reflection, loading the .proto at start-up, " + keeping),
                    Row("package.json", "The package and its three dependencies")],
                "python" => [Row("server.py", "grpcio server with reflection, generating its code at start-up, " + keeping),
                    Row("requirements.txt", "grpcio, grpcio-tools, grpcio-reflection")],
                "rust" => [Row("src/main.rs", "tonic server with reflection, " + keeping), Row("build.rs", "Compiles the .proto with a vendored protoc"),
                    Row("Cargo.toml", "The crate")],
                _ => new List<IReadOnlyDictionary<string, object?>>
                {
                    Row(service + "Service.cs", "The service, " + keeping),
                    Row("Program.cs", "Host with gRPC and server reflection"),
                    Row(service + ".csproj", "The project"),
                },
            }
            : spec.Language switch
            {
                "go" => [Row("main.go", "net/http server with every route, " + keeping), Row("go.mod", "The module")],
                "node" => [Row("server.mjs", "node:http server with every route, " + keeping), Row("package.json", "The package")],
                "python" => [Row("server.py", "http.server with every route, " + keeping)],
                "rust" => [Row("src/main.rs", "axum server with every route, " + keeping), Row("Cargo.toml", "The crate")],
                _ => [Row("Program.cs", "Minimal API with every route, " + keeping), Row(service + ".csproj", "The project")],
            };
        var (runCommand, runNote) = (grpc || graphql, spec.Language) switch
        {
            (true, "go") when graphql => ("go mod tidy\ngo run .", "Go 1.22 or later; go mod tidy fetches graphql-go on its first run."),
            (true, "node") when graphql => ("npm install\nnode server.mjs", "Node.js 20 or later."),
            (true, "python") when graphql => ("pip install -r requirements.txt\npython server.py", "Python 3.10 or later; a virtual environment is a good idea."),
            (true, "rust") when graphql => ("cargo run", "Rust 1.80 or later; cargo fetches async-graphql, axum, tokio and uuid on the first build."),
            (true, _) when graphql => ("dotnet run", ".NET 10 SDK; Hot Chocolate comes from NuGet."),
            (true, "go") => ("go generate ./...\ngo mod tidy\ngo run .", "Go 1.22 or later; go generate fetches buf and the protoc-gen-go plugins on its first run."),
            (true, "node") => ("npm install\nnode server.mjs", "Node.js 20 or later."),
            (true, "python") => ("pip install -r requirements.txt\npython server.py", "Python 3.10 or later; a virtual environment is a good idea."),
            (true, "rust") => ("cargo run", "Rust 1.80 or later; the build brings its own protoc."),
            (true, _) => ("dotnet run", ".NET 10 SDK."),
            (_, "go") => ("go run .", "Go 1.22 or later; the standard library only."),
            (_, "node") => ("node server.mjs", "Node.js 20 or later; no dependencies to install."),
            (_, "python") => ("python server.py", "Python 3.10 or later; the standard library only."),
            (_, "rust") => ("cargo run", "Rust 1.80 or later; cargo fetches axum, tokio, serde and uuid on the first build."),
            _ => ("dotnet run", ".NET 10 SDK."),
        };

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Entity"] = entity,
            ["entity"] = ScaffoldSpec.Camel(entity),
            ["entityWords"] = Words(entity),
            ["aEntity"] = WithArticle(Words(entity)),
            ["Plural"] = plural,
            ["plural"] = Words(plural),
            ["route"] = route,
            ["routeVar"] = ScaffoldSpec.Camel(plural),
            ["Service"] = service,
            ["Namespace"] = service + "Api",
            ["package"] = package,
            ["protoFile"] = protoFile,
            ["pluralSnake"] = pluralSnake,
            ["entitySnake"] = entitySnake,
            ["PluralPascalField"] = ScaffoldSpec.Pascal(pluralSnake),
            ["EntityPascalField"] = ScaffoldSpec.Pascal(entitySnake),
            ["BaseUrl"] = spec.BaseUrl,
            ["Port"] = port,
            ["HasRequired"] = spec.Fields.Any(f => f.Required),
            ["fields"] = fields,
            ["protocolName"] = graphql ? "GraphQL" : grpc ? "gRPC" : "REST",
            ["schemaFile"] = graphql ? "schema.graphql" : grpc ? protoFile : "openapi.yaml",
            ["stubFiles"] = stubFiles,
            ["collectionFile"] = route + ".collection.json",
            ["testFile"] = route + ".smoke-test.json",
            ["discoveryUrl"] = DiscoveryUrl(spec),
            ["idVariable"] = IdVariable(spec),
            // #754 — what the stubs in the other languages need.
            ["Host"] = baseUri.Host,
            ["ListenAddress"] = baseUri.Host + ":" + port.ToString(CultureInfo.InvariantCulture),
            ["goModule"] = ScaffoldNames.Lower(service),
            ["npmName"] = ScaffoldNames.Snake(ScaffoldSpec.Camel(service)).Replace('_', '-'),
            ["crateName"] = ScaffoldNames.Snake(ScaffoldSpec.Camel(service)),
            ["runCommand"] = runCommand,
            ["runNote"] = runNote,
            ["ListenIp"] = baseUri.Host == "localhost" ? "127.0.0.1" : baseUri.Host,
            ["IsGo"] = spec.Language == "go",
            ["protoModule"] = Path.GetFileNameWithoutExtension(protoFile),
            ["serviceSnake"] = ScaffoldNames.Snake(ScaffoldSpec.Camel(service)),
            ["listSnake"] = ScaffoldNames.Snake("list" + plural),
            ["getSnake"] = ScaffoldNames.Snake("get" + entity),
            ["createSnake"] = ScaffoldNames.Snake("create" + entity),
            ["updateSnake"] = ScaffoldNames.Snake("update" + entity),
            ["deleteSnake"] = ScaffoldNames.Snake("delete" + entity),
            ["pluralRust"] = RustName(pluralSnake),
            // GraphQL: the list field is the plural, unless the plural is the
            // singular (series), where it would clash with the get field.
            ["gqlList"] = GraphQLListField(entity, plural),
            // graphql-go's root resolver method for the list field.
            ["GqlList"] = ScaffoldSpec.Pascal(GraphQLListField(entity, plural)),
            ["gqlArgs"] = string.Join(", ", spec.Fields.Select(f => f.Name + ": " + GraphQLType(f.Type) + (f.Required ? "!" : ""))),
            ["entityRust"] = RustName(entitySnake),
        };
    }

    private static Dictionary<string, object?> FieldModel(ScaffoldField f, int index, int count)
    {
        var (oasType, oasFormat) = f.Type switch
        {
            "int" => ("integer", "int32"),
            "long" => ("integer", "int64"),
            "double" => ("number", "double"),
            "bool" => ("boolean", ""),
            "datetime" => ("string", "date-time"),
            "uuid" => ("string", "uuid"),
            _ => ("string", ""),
        };
        var csType = f.Type switch
        {
            "int" => "int",
            "long" => "long",
            "double" => "double",
            "bool" => "bool",
            "datetime" => "DateTimeOffset",
            "uuid" => "Guid",
            _ => "string",
        };
        var protoType = f.Type switch
        {
            "int" => "int32",
            "long" => "int64",
            "double" => "double",
            "bool" => "bool",
            _ => "string",
        };
        var goType = f.Type switch
        {
            "int" => "*int32",
            "long" => "*int64",
            "double" => "*float64",
            "bool" => "*bool",
            _ => "*string",
        };
        var rustType = f.Type switch
        {
            "int" => "Option<i32>",
            "long" => "Option<i64>",
            "double" => "Option<f64>",
            "bool" => "Option<bool>",
            _ => "Option<String>",
        };
        var snake = ScaffoldNames.Snake(f.Name);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["goType"] = goType,
            ["rustType"] = rustType,
            // A field named like a Rust keyword is written as a raw identifier,
            // which serde reads and writes under its own name; self, super and
            // crate cannot be raw, so they get a trailing underscore and a rename.
            ["rustName"] = RustName(snake),
            // protoc-gen-go's name for the field: CamelCase of its proto name.
            ["goProtoName"] = ScaffoldSpec.Pascal(snake),
            ["gqlType"] = GraphQLType(f.Type),
            // #1070 — the GraphQL type as the Go and Rust stubs hold it: Int is
            // 32-bit, and a long is a Float, as in the schema.
            ["gqlGoType"] = f.Type switch { "int" => "int32", "long" or "double" => "float64", "bool" => "bool", _ => "string" },
            ["gqlRustType"] = f.Type switch { "int" => "i32", "long" or "double" => "f64", "bool" => "bool", _ => "String" },
            // A long is a GraphQL Float: Int is 32-bit.
            ["gqlCsType"] = f.Type switch { "int" => "int?", "long" or "double" => "double?", "bool" => "bool?", _ => "string?" },
            ["rustRename"] = snake is "self" or "super" or "crate" ? f.Name : "",
            ["name"] = f.Name,
            ["Pascal"] = ScaffoldSpec.Pascal(f.Name),
            ["snake"] = ScaffoldNames.Snake(f.Name),
            ["Required"] = f.Required,
            ["oasType"] = oasType,
            ["oasFormat"] = oasFormat,
            ["csNullable"] = csType + "?",
            ["protoType"] = protoType,
            // proto3 scalars other than string carry no presence unless
            // optional; without it a required int could not be told from 0.
            ["ProtoOptional"] = protoType != "string",
            ["protoNote"] = f.Type switch { "datetime" => "ISO 8601", "uuid" => "UUID", _ => "" },
            ["Number"] = index + 2,
            ["InputNumber"] = index + 1,
            ["First"] = index == 0,
            ["Last"] = index == count - 1,
        };
    }

    // A snake_case name as Rust writes it (and prost generates it): a keyword
    // as a raw identifier, self/super/crate (which cannot be raw) with an
    // underscore.
    private static string RustName(string snake) =>
        snake is "self" or "super" or "crate" ? snake + "_"
            : ScaffoldNames.RustKeywords.Contains(snake) ? "r#" + snake : snake;

    private static string GraphQLType(string type) => type switch
    {
        "int" => "Int",
        "long" or "double" => "Float",
        "bool" => "Boolean",
        _ => "String",
    };

    private static string GraphQLListField(string entity, string plural) =>
        string.Equals(plural, entity, StringComparison.Ordinal) ? ScaffoldSpec.Camel(plural) + "List" : ScaffoldSpec.Camel(plural);

    private static Dictionary<string, object?> Row(string path, string what) =>
        new(StringComparer.Ordinal) { ["path"] = path, ["what"] = what };

    // "an order", "an update", but "a user", "a unit": a vowel takes "an",
    // except a "u" that sounds like "you" — u, consonant, vowel. Right for
    // the names people give entities far more often than not.
    internal static string WithArticle(string words)
    {
        const string vowels = "aeiou";
        var w = words;
        var an = vowels.Contains(w[0], StringComparison.Ordinal)
            && !(w[0] == 'u' && w.Length > 2 && !vowels.Contains(w[1], StringComparison.Ordinal) && vowels.Contains(w[2], StringComparison.Ordinal));
        return (an ? "an " : "a ") + words;
    }

    private static string Words(string pascal) => ScaffoldNames.Snake(ScaffoldSpec.Camel(pascal)).Replace('_', ' ');

    private static string DiscoveryUrl(ScaffoldSpec spec) => spec.Protocol switch
    {
        "rest" => spec.BaseUrl + "/openapi.yaml",
        "graphql" => spec.BaseUrl + "/graphql",
        _ => spec.BaseUrl!,
    };

    private static string IdVariable(ScaffoldSpec spec) => ScaffoldSpec.Camel(spec.Entity) + "Id";

    /// <summary>A value that satisfies the field's type, chosen from its name where one reads naturally.</summary>
    internal static JsonNode Sample(ScaffoldField f) => f.Type switch
    {
        "int" or "long" => JsonValue.Create(42),
        "double" => JsonValue.Create(1.5),
        "bool" => JsonValue.Create(true),
        "datetime" => JsonValue.Create("2026-01-01T00:00:00Z"),
        "uuid" => JsonValue.Create("00000000-0000-0000-0000-000000000001"),
        _ => JsonValue.Create(ScaffoldNames.Lower(f.Name) switch
        {
            var n when n.Contains("email", StringComparison.Ordinal) => "ada@example.com",
            var n when n.Contains("url", StringComparison.Ordinal) => "https://example.com",
            var n when n.Contains("phone", StringComparison.Ordinal) => "+49 40 123456",
            "name" or "fullname" or "displayname" => "Ada Lovelace",
            "firstname" => "Ada",
            "lastname" => "Lovelace",
            "title" => "First " + f.Name,
            "role" => "admin",
            "status" or "state" => "active",
            _ => "sample " + ScaffoldNames.Snake(f.Name).Replace('_', ' '),
        }),
    };

    private static JsonObject SampleInput(ScaffoldSpec spec, bool requiredOnly = false)
    {
        var o = new JsonObject();
        foreach (var f in spec.Fields.Where(f => !requiredOnly || f.Required)) o[f.Name] = Sample(f);
        return o;
    }

    // Messages as the workbench sends them: REST flattens path parameters
    // and body fields into one object; gRPC nests the input of an update.
    private static string Message(JsonObject o) => o.ToJsonString(s_json);

    /// <summary>
    /// The workbench collection: every operation with a sample, plus the
    /// error cases — an unknown id, and a create missing its required fields.
    /// Requests that need an id read it from <c>{{&lt;entity&gt;Id}}</c>.
    /// </summary>
    private static string Collection(ScaffoldSpec spec, Dictionary<string, object?> model)
    {
        if (spec.Protocol == "graphql") return GraphQLCollection(spec, model);
        var grpc = spec.Protocol == "grpc";
        var entity = spec.Entity;
        var plural = (string)model["Plural"]!;
        var serviceName = grpc ? model["package"] + "." + spec.Service : (string)model["route"]!;
        var serverUrl = DiscoveryUrl(spec);
        var idRef = "{{" + IdVariable(spec) + "}}";
        var route = (string)model["route"]!;

        JsonObject WithId(string id, JsonObject? input)
        {
            var o = new JsonObject { ["id"] = id };
            if (input is null) return o;
            if (grpc) o[(string)model["entitySnake"]!] = input;
            else foreach (var (k, v) in input) o[k] = v?.DeepClone();
            return o;
        }

        var items = new List<(string Suffix, string Method, JsonObject Body)>
        {
            ("list", (grpc ? "List" : "list") + plural, new JsonObject()),
            ("create", (grpc ? "Create" : "create") + entity, SampleInput(spec)),
            ("get", (grpc ? "Get" : "get") + entity, WithId(idRef, null)),
            ("update", (grpc ? "Update" : "update") + entity, WithId(idRef, SampleInput(spec))),
            ("delete", (grpc ? "Delete" : "delete") + entity, WithId(idRef, null)),
            ("get-missing", (grpc ? "Get" : "get") + entity, WithId("does-not-exist", null)),
        };
        if (spec.Fields.Any(f => f.Required))
        {
            var partial = SampleInput(spec);
            foreach (var f in spec.Fields.Where(f => f.Required)) partial.Remove(f.Name);
            items.Add(("create-missing-required", (grpc ? "Create" : "create") + entity, partial));
        }

        var collection = new JsonObject
        {
            ["id"] = "col_scaffold_" + route,
            ["name"] = spec.Service + " (scaffolded)",
            ["createdAt"] = 0,
            ["items"] = new JsonArray([.. items.Select(item =>
            {
                var body = Message(item.Body);
                return (JsonNode)new JsonObject
                {
                    ["id"] = "ci_scaffold_" + route + "_" + item.Suffix,
                    ["protocol"] = spec.Protocol,
                    ["service"] = serviceName,
                    ["method"] = item.Method,
                    ["methodType"] = "Unary",
                    ["body"] = body,
                    ["messages"] = new JsonArray(body),
                    ["metadata"] = null,
                    ["serverUrl"] = serverUrl,
                };
            })]),
        };
        return collection.ToJsonString(s_json) + "\n";
    }

    /// <summary>
    /// The smoke test for <c>bowire test</c>: the list answers, a create
    /// comes back with an id and the values sent, an unknown id is not
    /// found, and a create without its required fields is refused. Status
    /// names are Bowire's, not HTTP codes — 2xx is <c>OK</c>.
    /// </summary>
    // #754 — GraphQL's calls: Query and Mutation fields, flat arguments.
    private static List<(string Suffix, string Service, string Method, JsonObject Body)> GraphQLCalls(
        ScaffoldSpec spec, Dictionary<string, object?> model, string id)
    {
        var entity = spec.Entity;
        var get = ScaffoldSpec.Camel(entity);
        JsonObject WithId(JsonObject? input)
        {
            var o = new JsonObject { ["id"] = id };
            if (input is not null) foreach (var (k, v) in input) o[k] = v?.DeepClone();
            return o;
        }
        return
        [
            ("list", "Query", (string)model["gqlList"]!, new JsonObject()),
            ("create", "Mutation", "create" + entity, SampleInput(spec)),
            ("get", "Query", get, WithId(null)),
            ("update", "Mutation", "update" + entity, WithId(SampleInput(spec))),
            ("delete", "Mutation", "delete" + entity, WithId(null)),
        ];
    }

    private static string GraphQLCollection(ScaffoldSpec spec, Dictionary<string, object?> model)
    {
        var route = (string)model["route"]!;
        var items = GraphQLCalls(spec, model, "{{" + IdVariable(spec) + "}}");
        items.Add(("get-missing", "Query", ScaffoldSpec.Camel(spec.Entity), new JsonObject { ["id"] = "does-not-exist" }));
        if (spec.Fields.Any(f => f.Required))
        {
            var partial = SampleInput(spec);
            foreach (var f in spec.Fields.Where(f => f.Required)) partial.Remove(f.Name);
            items.Add(("create-missing-required", "Mutation", "create" + spec.Entity, partial));
        }
        var collection = new JsonObject
        {
            ["id"] = "col_scaffold_" + route,
            ["name"] = spec.Service + " (scaffolded)",
            ["createdAt"] = 0,
            ["items"] = new JsonArray([.. items.Select(item =>
            {
                var body = Message(item.Body);
                return (JsonNode)new JsonObject
                {
                    ["id"] = "ci_scaffold_" + route + "_" + item.Suffix,
                    ["protocol"] = "graphql",
                    ["service"] = item.Service,
                    ["method"] = item.Method,
                    ["methodType"] = "Unary",
                    ["body"] = body,
                    ["messages"] = new JsonArray(body),
                    ["metadata"] = null,
                    ["serverUrl"] = DiscoveryUrl(spec),
                };
            })]),
        };
        return collection.ToJsonString(s_json) + "\n";
    }

    /// <summary>
    /// GraphQL answers 200 for every operation, so its smoke test reads the
    /// body: the list is there, a create comes back with an id and the
    /// values sent, an unknown id is null, and a create without its required
    /// arguments comes back with errors.
    /// </summary>
    private static string GraphQLSmokeTest(ScaffoldSpec spec, Dictionary<string, object?> model)
    {
        var entity = spec.Entity;
        var create = "create" + entity;
        var get = ScaffoldSpec.Camel(entity);
        var list = (string)model["gqlList"]!;
        var createAsserts = new JsonArray
        {
            Assert("status", "eq", "OK"),
            Assert("response.data." + create + ".id", "exists", null),
        };
        foreach (var f in spec.Fields.Where(f => f.Type is "string" or "int" or "bool").Take(3))
        {
            createAsserts.Add(Assert("response.data." + create + "." + f.Name, "eq", Sample(f).ToJsonString().Trim('"')));
        }
        var tests = new JsonArray
        {
            Test($"list {Words((string)model["Plural"]!)}", "Query", list, new JsonObject(), [Assert("response.data." + list, "exists", null)]),
            Test($"create {WithArticle(Words(entity))}", "Mutation", create, SampleInput(spec), createAsserts),
            // A JSON null is there (exists) and equals nothing (eq, no value).
            Test("an unknown id is null", "Query", get, new JsonObject { ["id"] = "does-not-exist" },
                [Assert("response.data." + get, "exists", null), Assert("response.data." + get, "eq", null)]),
        };
        if (spec.Fields.Any(f => f.Required))
        {
            var partial = SampleInput(spec);
            foreach (var f in spec.Fields.Where(f => f.Required)) partial.Remove(f.Name);
            tests.Add(Test($"{WithArticle(Words(entity))} without its required fields is refused", "Mutation", create, partial,
                [Assert("response.errors", "exists", null)]));
        }
        var doc = new JsonObject
        {
            ["name"] = spec.Service + " smoke test",
            ["serverUrl"] = DiscoveryUrl(spec),
            ["protocol"] = "graphql",
            ["tests"] = tests,
        };
        return doc.ToJsonString(s_json) + "\n";

        static JsonNode Test(string name, string service, string method, JsonObject message, JsonArray asserts) => new JsonObject
        {
            ["name"] = name,
            ["service"] = service,
            ["method"] = method,
            ["messages"] = new JsonArray(Message(message)),
            ["assert"] = asserts,
        };
    }

    private static string SmokeTest(ScaffoldSpec spec, Dictionary<string, object?> model)
    {
        if (spec.Protocol == "graphql") return GraphQLSmokeTest(spec, model);
        var grpc = spec.Protocol == "grpc";
        var entity = spec.Entity;
        var plural = (string)model["Plural"]!;
        var serviceName = grpc ? model["package"] + "." + spec.Service : (string)model["route"]!;
        string M(string verb, string noun) => (grpc ? verb : char.ToLowerInvariant(verb[0]) + verb[1..]) + noun;

        var createAsserts = new JsonArray
        {
            Assert("status", "eq", "OK"),
            Assert("response.id", "exists", null),
        };
        foreach (var f in spec.Fields.Where(f => f.Type is "string" or "int" or "long" or "bool").Take(3))
        {
            createAsserts.Add(Assert("response." + f.Name, "eq", Sample(f).ToJsonString().Trim('"')));
        }

        var tests = new JsonArray
        {
            Test($"list {Words(plural)}", M("List", plural), new JsonObject(), [Assert("status", "eq", "OK")]),
            Test($"create {WithArticle(Words(entity))}", M("Create", entity), SampleInput(spec), createAsserts),
            Test($"an unknown id is not found", M("Get", entity), new JsonObject { ["id"] = "does-not-exist" },
                [Assert("status", "eq", "NotFound")]),
        };
        if (spec.Fields.Any(f => f.Required))
        {
            var partial = SampleInput(spec);
            foreach (var f in spec.Fields.Where(f => f.Required)) partial.Remove(f.Name);
            tests.Add(Test($"{WithArticle(Words(entity))} without its required fields is refused", M("Create", entity), partial,
                [Assert("status", "eq", "InvalidArgument")]));
        }

        var doc = new JsonObject
        {
            ["name"] = spec.Service + " smoke test",
            ["serverUrl"] = DiscoveryUrl(spec),
            ["protocol"] = spec.Protocol,
            ["tests"] = tests,
        };
        return doc.ToJsonString(s_json) + "\n";

        JsonNode Test(string name, string method, JsonObject message, JsonArray asserts) => new JsonObject
        {
            ["name"] = name,
            ["service"] = serviceName,
            ["method"] = method,
            ["messages"] = new JsonArray(Message(message)),
            ["assert"] = asserts,
        };
    }

    private static JsonObject Assert(string path, string op, string? expected)
    {
        var o = new JsonObject { ["path"] = path, ["op"] = op };
        if (expected is not null) o["expected"] = expected;
        return o;
    }

    private static string Render(string template, Dictionary<string, object?> model) =>
        ScaffoldTemplate.Render(LoadTemplate(template), model);

    internal static string LoadTemplate(string name)
    {
        var resource = "Kuestenlogik.Bowire.Scaffold.Templates." + name.Replace('/', '.');
        using var stream = typeof(ScaffoldGenerator).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"scaffold template '{name}' is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
