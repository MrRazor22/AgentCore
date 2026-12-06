using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentCore.Tool;
using ProtocolTool = ModelContextProtocol.Protocol.Tool;

namespace AgentCore.MCP;

using Tool = AgentCore.Tool.Tool;

public sealed class McpTool(McpClient client, ProtocolTool tool)
{
    private readonly McpClient _client = client ?? throw new ArgumentNullException(nameof(client));

    private static JsonSchema ParseSchema(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
            ? new JsonSchema((JsonNode.Parse(element.GetRawText()) as JsonObject) ?? new JsonObject())
            : new JsonSchema(new JsonObject());

    public Tool ToTool() => new(tool.Name, tool.Description ?? tool.Name, ParseSchema(tool.InputSchema), InvokeStreamingAsync);
    public static implicit operator Tool(McpTool mcp) => mcp.ToTool();

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        JsonObject arguments,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var dict = arguments?.Count > 0
            ? JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments.ToJsonString())
            : null;

        var result = await _client.CallToolAsync(tool.Name, dict, cancellationToken: ct).ConfigureAwait(false);

        if (result.IsError == true)
        {
            var msg = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
            throw new InvalidOperationException($"MCP tool '{tool.Name}' failed: {msg}");
        }

        foreach (var b in result.Content)
        {
            IContent content = b switch
            {
                TextContentBlock tb => new Text(tb.Text),
                ImageContentBlock ib => new Image(Data: ib.Data, MediaType: ib.MimeType),
                _ => new Text(b.ToString() ?? string.Empty)
            };
            yield return content;
        }
    }
}
