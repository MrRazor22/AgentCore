using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;

namespace AgentCore.LLM;

using Tool = AgentCore.Tool.Tool;

public interface ILLM
{
    IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<Tool>? tools = null,
        JsonSchema? responseSchema = null,
        CancellationToken ct = default);
}
