using AgentCore.LLM;
using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface ICompactor
{
    Task<IReadOnlyList<Message>> CompactAsync(
        IReadOnlyList<Message> messages,
        int tokenLimit,
        CancellationToken ct = default);
}

public sealed class Summarizer(
    ILLM llm,
    string prompt = "Please summarize our conversation so far, focusing on key details, facts, preferences, and decisions. Keep it concise.",
    INormalizer? normalizer = null) : ICompactor
{
    private readonly ILLM _llm = llm ?? throw new ArgumentNullException(nameof(llm));
    private readonly string _prompt = prompt;
    private readonly INormalizer _normalizer = normalizer ?? new ChatNormalizer();

    public async Task<IReadOnlyList<Message>> CompactAsync(
        IReadOnlyList<Message> messages,
        int tokenLimit,
        CancellationToken ct = default)
    {
        if (messages.Count == 0) return messages;

        var request = _normalizer.Normalize([.. messages, new Message(Role.User, [new Text(_prompt)])]);
        var summaryMsgs = await _llm.GenerateAsync(request, ct: ct).ToMessagesAsync(ct: ct).ConfigureAwait(false);
        var summaryText = summaryMsgs.FirstOrDefault()?.Contents.OfType<Text>().FirstOrDefault()?.Value?.Trim() ?? string.Empty;

        return messages.WithSummary(summaryText);
    }
}

public static class CompactionHistoryExtensions
{
    public static IReadOnlyList<Message> WithSummary(this IReadOnlyList<Message> original, string summary)
    {
        var result = new List<Message>();
        var systemMessage = original.FirstOrDefault(m => m.Role == Role.System);
        if (systemMessage != null) result.Add(systemMessage);

        result.Add(new Message(
            Role.User,
            [new Text($"Context compacted due to overflow. Summary of previous interactions:\n{summary}")],
            metadata: [new Summary(original.Count, original.LastOrDefault()?.Id)]));

        foreach (var msg in original.Skip(original.Count > 0 && original[^1].Role == Role.Tool ? Enumerable.Range(0, original.Count).Reverse().TakeWhile(i => original[i].Role == Role.Tool).LastOrDefault() : Math.Max(0, original.Count - 1)))
            if (msg.Role != Role.System)
                result.Add(msg);

        return result;
    }

    public static IReadOnlyList<Message> SinceLastSummary(this IReadOnlyList<Message> history)
    {
        for (int i = history.Count - 1; i >= 0; i--)
            if (history[i].Get<Summary>() != null)
            {
                var sys = history.FirstOrDefault(m => m.Role == Role.System);
                return sys != null ? [sys, .. history.Skip(i)] : [.. history.Skip(i)];
            }
        return history;
    }
}
