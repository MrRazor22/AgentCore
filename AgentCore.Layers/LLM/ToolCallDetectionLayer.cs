using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;

namespace AgentCore.Layers.LLM;

using Tool = AgentCore.Tool.Tool;

public sealed class ToolCallDetectionLayer(bool stopAfterFirstToolCall = false, ILLM? inner = null) : LLMLayer(inner)
{
    private static readonly Regex TagPattern = new(@"[\[\(<](?<tag>[^\]\)>]*?tool[^\]\)>]*?)[\]\)>]\s*(?<content>[\s\S]*?)\s*[\[\(<]/\k<tag>[\]\)>]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex MarkdownPattern = new(@"```json\s*(?<json>\{[\s\S]*?\})\s*```", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex XmlFuncPattern = new(@"(?i)<function\s*(?:=|\bname\s*=)\s*""?(?<name>[a-zA-Z0-9_\-]+)""?\s*>", RegexOptions.Compiled);
    private static readonly Regex XmlParamPattern = new(@"<parameter\s*=\s*""?(?<name>[a-zA-Z0-9_\-]+)""?\s*>(?<val>[\s\S]*?)</parameter>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public bool StopAfterFirstToolCall { get; set; } = stopAfterFirstToolCall;

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<Tool>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var toolNames = tools?.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        if (toolNames.Count == 0)
        {
            await foreach (var evt in Inner.GenerateAsync(messages, tools, responseSchema, ct).WithCancellation(ct).ConfigureAwait(false))
                yield return evt;
            yield break;
        }

        var buffers = new Dictionary<int, StringBuilder>();
        int eventIndex = 0;

        await foreach (var evt in Inner.GenerateAsync(messages, tools, responseSchema, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            switch (evt)
            {
                case MessageDelta { Content: TextStart s }:
                    buffers[s.Index] = new();
                    eventIndex = Math.Max(eventIndex, s.Index + 1);
                    break;
                case MessageDelta { Content: TextDelta d }:
                    if (!buffers.TryGetValue(d.Index, out var tb)) buffers[d.Index] = tb = new();
                    tb.Append(d.Text);
                    break;
                case MessageDelta { Content: TextEnd te } when buffers.Remove(te.Index, out var sb):
                    foreach (var parsed in ParseTextToEvents(sb.ToString(), toolNames, ref eventIndex))
                    {
                        yield return parsed;
                        if (parsed is MessageDelta { Content: ToolCallEnd } && StopAfterFirstToolCall) yield break;
                    }
                    break;
                case MessageEnd:
                    foreach (var (_, buf) in buffers)
                        foreach (var parsed in ParseTextToEvents(buf.ToString(), toolNames, ref eventIndex))
                        {
                            yield return parsed;
                            if (parsed is MessageDelta { Content: ToolCallEnd } && StopAfterFirstToolCall) yield break;
                        }
                    buffers.Clear();
                    yield return evt;
                    break;
                default:
                    yield return evt;
                    if (evt is MessageDelta { Content: ToolCallEnd } && StopAfterFirstToolCall) yield break;
                    break;
            }
        }
    }

    private static IReadOnlyList<IMessageEvent> ParseTextToEvents(string text, HashSet<string> toolNames, ref int eventIndex)
    {
        var output = new List<IMessageEvent>();
        int cursor = 0;
        while (cursor < text.Length)
        {
            ToolCall? call = null;
            int matchIdx = -1, matchLen = 0;

            var tag = TagPattern.Match(text, cursor);
            if (tag.Success)
            {
                var innerText = tag.Groups["content"].Value;
                call = TryParseJson(innerText, toolNames) ?? TryParseXml(innerText, toolNames);
                if (call != null) { matchIdx = tag.Index; matchLen = tag.Length; }
            }

            if (call == null && MarkdownPattern.Match(text, cursor) is { Success: true } md)
            {
                call = TryParseJson(md.Groups["json"].Value, toolNames);
                if (call != null) { matchIdx = md.Index; matchLen = md.Length; }
            }

            if (call == null && text.IndexOf('{', cursor) is >= 0 and int first)
            {
                int depth = 0;
                bool inStr = false, esc = false;
                for (int i = first; i < text.Length; i++)
                {
                    char c = text[i];
                    if (esc) { esc = false; continue; }
                    if (inStr && c == '\\') { esc = true; continue; }
                    if (c == '"') { inStr = !inStr; continue; }
                    if (!inStr && ((c == '{' && ++depth > 0) || (c == '}' && --depth == 0)))
                    {
                        call = TryParseJson(text[first..(i + 1)], toolNames);
                        if (call != null) { matchIdx = first; matchLen = i - first + 1; }
                        break;
                    }
                }
            }

            if (call == null) break;

            if (matchIdx > cursor)
            {
                int idx = eventIndex++;
                output.Add(new MessageDelta(Content: new TextStart(idx)));
                output.Add(new MessageDelta(Content: new TextDelta(idx, text[cursor..matchIdx])));
                output.Add(new MessageDelta(Content: new TextEnd(idx)));
            }
            int tcIdx = eventIndex++;
            output.Add(new MessageDelta(Content: new ToolCallStart(tcIdx, call.Id, call.Name)));
            output.Add(new MessageDelta(Content: new ToolCallDelta(tcIdx, string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments)));
            output.Add(new MessageDelta(Content: new ToolCallEnd(tcIdx)));
            cursor = matchIdx + matchLen;
        }

        if (cursor < text.Length)
        {
            int idx = eventIndex++;
            output.Add(new MessageDelta(Content: new TextStart(idx)));
            output.Add(new MessageDelta(Content: new TextDelta(idx, text[cursor..])));
            output.Add(new MessageDelta(Content: new TextEnd(idx)));
        }
        return output;
    }

    private static ToolCall? TryParseJson(string jsonStr, HashSet<string> names)
    {
        try
        {
            if (JsonNode.Parse(jsonStr) is JsonObject obj && (obj["name"] ?? obj["tool"])?.ToString() is { } name && names.Contains(name))
                return new ToolCall(Guid.NewGuid().ToString("N"), name, (obj["arguments"] ?? obj["parameters"])?.ToJsonString() ?? "{}");
        }
        catch { }
        return null;
    }

    private static ToolCall? TryParseXml(string content, HashSet<string> names)
    {
        if (XmlFuncPattern.Match(content) is not { Success: true } m || !names.Contains(m.Groups["name"].Value)) return null;
        var args = new JsonObject();
        foreach (Match p in XmlParamPattern.Matches(content))
        {
            var val = p.Groups["val"].Value.Trim();
            try { args[p.Groups["name"].Value] = JsonNode.Parse(val)?.DeepClone(); }
            catch { args[p.Groups["name"].Value] = val; }
        }
        return new ToolCall(Guid.NewGuid().ToString("N"), m.Groups["name"].Value, args.ToJsonString());
    }
}
