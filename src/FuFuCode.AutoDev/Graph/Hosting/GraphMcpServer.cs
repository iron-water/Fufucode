using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.AutoDev.Graph;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Integration;

/// <summary>
/// Local MCP JSON-RPC 2.0 stdio server backed by the same <see cref="GraphToolHandler"/> used by FUMO host capabilities.
/// Exposes the handler's role-pruned tool surface so external backends (Claude/Codex/Pi/DSH) share one Graph authority.
/// </summary>
public static class GraphMcpServer
{
    private const string DefaultProtocolVersion = "2024-11-05";
    private const string ServerName = "fufucode-graph";
    private const string ServerVersion = "1.0.0";

    private static readonly JsonSerializerOptions WireJson = new() { WriteIndented = false };

    public static async Task RunStdioAsync(GraphToolHandler handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), utf8, bufferSize: 8192, leaveOpen: true) { AutoFlush = true };
        await RunAsync(handler, input, output, cancellationToken).ConfigureAwait(false);
    }

    public static async Task RunAsync(GraphToolHandler handler, TextReader input, TextWriter output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var response = await HandleMessageAsync(handler, line, cancellationToken).ConfigureAwait(false);
            if (response is null) continue;
            await output.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<string?> HandleMessageAsync(GraphToolHandler handler, string rawJson,
        CancellationToken cancellationToken = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException e)
        {
            return Error(null, -32700, "Parse error: " + e.Message);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Error(null, -32600, "Invalid Request: expected JSON object.");

            var hasId = root.TryGetProperty("id", out var idElement);
            JsonNode? id = hasId ? JsonNode.Parse(idElement.GetRawText()) : null;

            if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
                return hasId ? Error(id, -32600, "Invalid Request: missing string method.") : null;

            var method = methodElement.GetString()!;
            var hasParams = root.TryGetProperty("params", out var paramsElement);

            // JSON-RPC notifications (no id) require no response.
            if (!hasId) return null;

            try
            {
                return method switch
                {
                    "initialize" => Result(id, BuildInitializeResult(hasParams ? paramsElement : null)),
                    "ping" => Result(id, new JsonObject()),
                    "tools/list" => Result(id, BuildToolsListResult(handler)),
                    "tools/call" => await HandleToolCallAsync(handler, id, hasParams ? paramsElement : null, cancellationToken).ConfigureAwait(false),
                    _ => Error(id, -32601, "Method not found: " + method)
                };
            }
            catch (ArgumentException e)
            {
                return Error(id, -32602, e.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                return Error(id, -32603, e.Message);
            }
        }
    }

    private static JsonObject BuildInitializeResult(JsonElement? parameters)
    {
        var protocol = DefaultProtocolVersion;
        if (parameters is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty("protocolVersion", out var requested) &&
            requested.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(requested.GetString()))
        {
            protocol = requested.GetString()!;
        }

        return new JsonObject
        {
            ["protocolVersion"] = protocol,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject()
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = ServerName,
                ["version"] = ServerVersion
            }
        };
    }

    private static JsonObject BuildToolsListResult(GraphToolHandler handler)
    {
        var tools = new JsonArray();
        foreach (var capability in handler.Capabilities)
        {
            var descriptor = capability.Descriptor;
            var definition = descriptor.Definition;
            var schemaNode = JsonNode.Parse(definition.ParametersJsonSchema) ?? new JsonObject { ["type"] = "object" };
            tools.Add(new JsonObject
            {
                ["name"] = definition.Name,
                ["description"] = definition.Description,
                ["inputSchema"] = schemaNode,
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = descriptor.Effects == ToolEffect.Read
                }
            });
        }
        return new JsonObject { ["tools"] = tools };
    }

    private static async Task<string> HandleToolCallAsync(GraphToolHandler handler, JsonNode? id, JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(nameElement.GetString()))
        {
            return Error(id, -32602, "tools/call requires a non-empty string 'name'.");
        }

        var name = nameElement.GetString()!;
        var argumentsJson = "{}";
        if (obj.TryGetProperty("arguments", out var argsElement) && argsElement.ValueKind != JsonValueKind.Null)
        {
            if (argsElement.ValueKind != JsonValueKind.Object)
                return Error(id, -32602, "tools/call 'arguments' must be a JSON object.");
            argumentsJson = argsElement.GetRawText();
        }

        var call = new PureToolCall("mcp-" + Guid.NewGuid().ToString("N"), name, argumentsJson);
        var result = await handler.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
        return Result(id, new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = result.Content
                }
            },
            ["isError"] = !result.Success
        });
    }

    private static string Result(JsonNode? id, JsonNode payload)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = payload
        };
        return envelope.ToJsonString(WireJson);
    }

    private static string Error(JsonNode? id, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return envelope.ToJsonString(WireJson);
    }
}
