using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface ITruncator
{
    IContent Truncate(IContent content, int maxTokens);
}

public sealed class Truncator(
    ITokenizer tokenizer,
    double headRatio = 0.5,
    string notice = "\n... [truncated]") : ITruncator
{
    private readonly ITokenizer _tokenizer = tokenizer ?? throw new ArgumentNullException(nameof(tokenizer));
    private readonly double _headRatio = headRatio is >= 0.0 and <= 1.0
        ? headRatio
        : throw new ArgumentOutOfRangeException(nameof(headRatio), "headRatio must be between 0.0 and 1.0.");
    private readonly string _notice = notice ?? string.Empty;

    public IContent Truncate(IContent content, int maxTokens)
    {
        if (_tokenizer.Estimate(content) <= maxTokens)
            return content;

        return content switch
        {
            Text t => new Text(Slice(t.Value, maxTokens, _tokenizer, _headRatio, _notice)),
            Reasoning r => new Reasoning(Slice(r.Thought, maxTokens, _tokenizer, _headRatio, _notice)),
            _ => new Text($"[{content.GetType().Name} omitted: exceeds context budget]")
        };
    }

    private static string Slice(string text, int maxTokens, ITokenizer tokenizer, double headRatio, string notice)
    {
        if (maxTokens <= 0) return string.Empty;
        int currentTokens = tokenizer.EstimateText(text);
        if (currentTokens <= maxTokens) return text;

        int targetChars = Math.Max(1, (int)((double)maxTokens / currentTokens * text.Length));
        int available = Math.Max(0, targetChars - notice.Length);
        if (available == 0) return notice;

        int head = (int)(available * headRatio);
        int tail = available - head;
        if (head == 0) return notice + text[^tail..];
        if (tail == 0) return text[..head] + notice;
        return text[..head] + notice + text[^tail..];
    }
}
