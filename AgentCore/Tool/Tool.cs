using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;

namespace AgentCore.Tool;

public sealed record Tool(
    string Name,
    string Description,
    JsonSchema Parameters,
    [property: JsonIgnore] Func<JsonObject, CancellationToken, IAsyncEnumerable<IContentEvent>>? Invoker = null,
    [property: JsonIgnore] IReadOnlyList<IMetadata>? Metadata = null);
