using AgentCore.Context;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.Tool;

namespace AgentCore;

public static class AgentExtensions
{
    public static Agent With(
        this IAgent agent,
        Func<ILLM, ILLM>? llm = null, Func<IToolbox, IToolbox>? toolbox = null, Func<IContext, IContext>? context = null,
        IReadOnlyList<IContent>? instructions = null, int? maxIterations = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return new(
            llm != null ? _ => llm(agent.LLM) : _ => agent.LLM,
            toolbox != null ? _ => toolbox(agent.Toolbox) : _ => agent.Toolbox,
            context != null ? _ => context(agent.Context) : _ => agent.Context,
            instructions ?? agent.Instructions,
            maxIterations ?? (agent as Agent)?.MaxIterations ?? 20);
    }

    public static async Task<string?> GetFinalResponseAsync(this IAsyncEnumerable<IContentEvent> stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string? text = null;
        await foreach (var evt in stream.WithCancellation(ct).ConfigureAwait(false))
            if (evt is Text t) text = t.Value;
        return text;
    }
}

public interface ILayer<T> where T : class
{
    T Inner { get; }
    void Attach(T inner);
}
