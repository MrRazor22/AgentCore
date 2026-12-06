using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface ITokenizer
{
    int Estimate(IContent content);
    int EstimateText(string text);
}

public sealed class Tokenizer(
    Func<string, int>? textTokenizer = null,
    int charsPerToken = 4,
    double pixelsPerToken = 750.0,
    int defaultImageTokens = 1000,
    int minImageTokens = 85,
    int defaultAudioTokens = 1000,
    int defaultVideoTokens = 2000) : ITokenizer
{
    private readonly Func<string, int> _textEstimator = textTokenizer ?? (t => (int)Math.Ceiling(t.Length / (double)Math.Max(1, charsPerToken)));

    public int EstimateText(string text) => string.IsNullOrEmpty(text) ? 0 : _textEstimator(text);

    public int Estimate(IContent content) => content switch
    {
        Text t => EstimateText(t.Value),
        Reasoning r => EstimateText(r.Thought),
        ToolCall tc => EstimateText(tc.Name) + (tc.Arguments != null ? EstimateText(tc.Arguments) : 0),
        Image img when img.Width is > 0 && img.Height is > 0 => (int)Math.Min(int.MaxValue, Math.Max(minImageTokens, Math.Ceiling(((long)img.Width.Value * img.Height.Value) / pixelsPerToken))),
        Image => defaultImageTokens,
        Audio a => a.Duration is { TotalSeconds: > 0 and var sec } ? (int)Math.Ceiling(sec * 25) : defaultAudioTokens,
        Video v => v.Duration is { TotalSeconds: > 0 and var sec } ? (int)Math.Ceiling(sec * 300) : defaultVideoTokens,
        _ => 0
    };
}

public static class TokenizerExtensions
{
    public static int EstimateMessage(this ITokenizer tokenizer, Message message) =>
        (int)((1 + message.Contents.Sum(tokenizer.Estimate)) * 1.15);
}
