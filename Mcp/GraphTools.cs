using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SemanticSourceCode.Data;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Mcp;

internal static class GraphTools
{
    internal static void Register(McpToolRegistry registry)
    {
        Add("find_symbol", "Find indexed members by exact case-sensitive name and optional className. Use the returned ID for graph queries.");
        Add("find_dependencies", "Direct source types used by type id (T:Demo.Order). Optional scope is the absolute index root.");
        Add("find_dependents", "Source types directly using type id (T:Demo.Order). Optional scope is the absolute index root.");
        Add("find_references", "Find bound C# references by chunk ID or Roslyn documentation ID (T:Demo.Order, P:Demo.Order.Price, F:Demo.Order.count). Returns file, 1-based line and column, kind. Declarations excluded.");
        Add("find_implementations", "Find indexed method declarations implementing this interface method ID. Static candidates only, not runtime DI bindings.");
        Add("find_contracts", "Find interface method declarations implemented by this method ID.");
        Add("get_symbol_context", "Get the declaration, signature, direct callers, callees, contracts and implementations from one indexed chunk ID. Limit applies per list. maxBytes bounds the JSON text.");
        Add("find_callers", "Find distinct direct callers of a chunk ID. callLine is the first call in each caller.");
        Add("find_callees", "Find distinct direct targets called by a chunk ID. callLine refers to the source.");
        Add("analyze_impact", "Trace potential static callers up to depth hops. One shortest ID path per caller, ending at the requested ID. Dynamic calls are not covered.");
        Add("get_dependency_graph", "Page directed type dependencies with reflection and REST evidence. Use nextOffset as offset and merge nodes by ID. Optional absolute scope.", requiresId: false);
        Add("get_dependency_path", "Shortest directed type path from source to target (T:Demo.Order IDs). Optional absolute scope. Reflection and REST candidates require includeCandidates=true.", requiresId: false);
        Add("get_architecture",
            "Count source types and methods, rank coupled types and namespace dependencies, inspect reflection candidates and unresolved lookups. Optional namespace includes descendants. Use absolute scope for multiple roots.",
            requiresId: false, defaultLimit: 20);

        void Add(string tool, string description, bool requiresId = true, int defaultLimit = CallGraphQuery.DefaultLimit)
        {
            string key = tool == "find_symbol" ? "name" : "id";
            var properties = new Dictionary<string, object>
            {
                ["limit"] = new { type = "integer", minimum = 1, maximum = CallGraphQuery.MaxLimit,
                    @default = defaultLimit }
            };
            if (requiresId) properties[key] = new { type = "string", minLength = 1 };
            bool dependencies = tool is "find_dependencies" or "find_dependents";
            if (tool == "get_architecture") properties["namespace"] = new { type = "string" };
            bool isPath = tool == "get_dependency_path";
            if (isPath)
            {
                properties["source"] = properties["target"] = new { type = "string", minLength = 1 };
                properties["includeCandidates"] = new { type = "boolean", @default = false };
            }
            if (tool == "get_dependency_graph") properties["offset"] = new { type = "integer", minimum = 0, @default = 0 };
            if (dependencies || isPath || tool is "get_architecture" or "get_dependency_graph")
                properties["scope"] = new { type = "string", minLength = 1 };
            if (tool == "get_symbol_context") properties["maxBytes"] = new { type = "integer",
                minimum = SymbolContext.MinBytes, maximum = SymbolContext.MaxBytes, @default = SymbolContext.DefaultBytes };
            if (tool == "find_symbol") properties["className"] = new { type = "string", minLength = 1 };
            if (tool == "analyze_impact") properties["depth"] = new { type = "integer", minimum = 1,
                maximum = CallGraphQuery.MaxDepth, @default = CallGraphQuery.DefaultDepth };
            var schema = JsonSerializer.SerializeToElement(new
            {
                type = "object", properties,
                required = isPath ? new[] { "source", "target" } : requiresId ? new[] { key } : Array.Empty<string>(),
                additionalProperties = false
            });
            registry.Register(tool, description, schema, (args, services, _) =>
            {
                try
                {
                    if (args is not { ValueKind: JsonValueKind.Object } input)
                        throw new ArgumentException("Expected an object.");
                    string id = string.Empty;
                    if (requiresId)
                    {
                        if (!input.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
                            throw new ArgumentException($"Missing or invalid {key}.");
                        id = value.GetString()!;
                    }
                    foreach (var field in input.EnumerateObject())
                        if (!properties.ContainsKey(field.Name)) throw new ArgumentException("Unexpected argument.");
                    int Number(string name, int fallback)
                    {
                        if (!input.TryGetProperty(name, out var n)) return fallback;
                        if (n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int number)) return number;
                        throw new ArgumentException($"{name} must be an integer.");
                    }
                    string? className = null;
                    if (input.TryGetProperty("className", out var filter))
                    {
                        if (filter.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(filter.GetString()))
                            throw new ArgumentException("Invalid className.");
                        className = filter.GetString();
                    }
                    string? scope = null;
                    if (input.TryGetProperty("scope", out var scopeValue))
                    {
                        if (scopeValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(scopeValue.GetString()))
                            throw new ArgumentException("Invalid scope.");
                        scope = IndexScope.Normalize(scopeValue.GetString());
                    }
                    string? namespaceFilter = null;
                    if (input.TryGetProperty("namespace", out var names))
                    {
                        if (names.ValueKind != JsonValueKind.String)
                            throw new ArgumentException("Invalid namespace.");
                        namespaceFilter = names.GetString();
                    }
                    var path = services.GetRequiredService<ISqliteConnectionFactory>().DatabasePath;
                    if (isPath)
                    {
                        string TypeId(string name) =>
                            input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! :
                            throw new ArgumentException($"Missing or invalid {name}.");
                        bool candidates = false;
                        if (input.TryGetProperty("includeCandidates", out var flag))
                        {
                            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                throw new ArgumentException("includeCandidates must be boolean.");
                            candidates = flag.GetBoolean();
                        }
                        return Reply(JsonSerializer.Serialize(
                            DependencyGraph.ReadPath(path, scope, TypeId("source"), TypeId("target"),
                                Number("limit", defaultLimit), candidates), JsonSerializerOptions.Web), false);
                    }
                    if (tool == "get_dependency_graph")
                        return Reply(JsonSerializer.Serialize(
                            DependencyGraph.ReadPage(path, scope, Number("limit", defaultLimit), Number("offset", 0)),
                            JsonSerializerOptions.Web), false);
                    if (tool == "get_architecture")
                        return Reply(JsonSerializer.Serialize(
                            Architecture.Read(path, scope, namespaceFilter, Number("limit", defaultLimit)),
                            JsonSerializerOptions.Web), false);
                    if (dependencies)
                        return Reply(JsonSerializer.Serialize(TypeEdge.Find(path, id, scope,
                            Number("limit", defaultLimit), tool == "find_dependents"), JsonSerializerOptions.Web), false);
                    if (tool == "find_references")
                        return Reply(JsonSerializer.Serialize(SymbolReferences.Find(path, id,
                            Number("limit", defaultLimit)), JsonSerializerOptions.Web), false);
                    if (tool == "get_symbol_context")
                        return Reply(SymbolContext.Build(path, id,
                            Number("limit", defaultLimit), Number("maxBytes", SymbolContext.DefaultBytes)), false);
                    var report = CallGraphQuery.Run(path, tool, id,
                        Number("limit", defaultLimit), Number("depth", CallGraphQuery.DefaultDepth), className);
                    return Reply(JsonSerializer.Serialize(report, JsonSerializerOptions.Web), false);
                }
                catch (ArgumentException ex) { return Reply(ex.Message, true); }
                catch (SqliteException) { return Reply("Cannot read the graph. Index the source directory first.", true); }
            });
        }
    }

    private static Task<JsonRpcToolResult> Reply(string text, bool error) =>
        Task.FromResult(new JsonRpcToolResult { IsError = error, Content = [new() { Type = "text", Text = text }] });
}
