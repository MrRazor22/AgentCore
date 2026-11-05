using System.Text.Json.Nodes;
using AgentCore.LLM.Chat;

namespace AgentCore.Tool.Tools;

public sealed class DelegateTool(
    ToolDefinition definition,
    Func<JsonObject, CancellationToken, IAsyncEnumerable<IContentEvent>> invoker) : ITool
{
    private readonly Func<JsonObject, CancellationToken, IAsyncEnumerable<IContentEvent>> _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));

    public ToolDefinition Definition { get; } = definition ?? throw new ArgumentNullException(nameof(definition));

    public IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(JsonObject arguments, CancellationToken ct = default)
        => _invoker(arguments, ct);
}
