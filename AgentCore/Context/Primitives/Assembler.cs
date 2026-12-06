using System.Text;
using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface IAssembler
{
    IAssembler Create(MessageStart? start = null);
    IContent? Push(MessageDelta delta);
    Message ToMessage(MessageEnd? end = null);
}

public sealed class Assembler : IAssembler
{
    private readonly SortedDictionary<int, (IContentStart Start, StringBuilder Text, List<IToolResultContent> Items)> _blocks = [];
    private readonly List<IContent> _contents = [];
    private readonly List<IMetadata> _metadata = [];
    private Role _role = Role.Assistant;
    private string? _id;

    public IAssembler Create(MessageStart? start = null) => new Assembler
    {
        _role = start?.Role ?? Role.Assistant,
        _id = start?.Id
    };

    public IContent? Push(MessageDelta delta)
    {
        if (delta.Metadata != null) _metadata.Add(delta.Metadata);
        if (delta.Content is null) return null;

        switch (delta.Content)
        {
            case IContent content:
                _contents.Add(content);
                return content;

            case IContentStart start:
                _blocks[start.Index] = (start, new StringBuilder(), []);
                return null;

            case IContentEnd end when _blocks.Remove(end.Index, out var finished):
                var completed = finished.Start.BuildContent(finished.Text, finished.Items, end is ToolResultEnd { IsError: true });
                _contents.Add(completed);
                return completed;

            case ToolResultDelta { Content: IToolResultContent trc } evt when _blocks.TryGetValue(evt.Index, out var tr):
                if (tr.Text.Length > 0) { tr.Items.Add(new Text(tr.Text.ToString())); tr.Text.Clear(); }
                tr.Items.Add(trc);
                return null;

            case ToolResultDelta { Content: TextDelta td } evt when _blocks.TryGetValue(evt.Index, out var trt):
                trt.Text.Append(td.Text);
                return null;

            case TextDelta td when _blocks.TryGetValue(td.Index, out var tb):
                tb.Text.Append(td.Text);
                return null;

            case ReasoningDelta rd when _blocks.TryGetValue(rd.Index, out var rb):
                rb.Text.Append(rd.Thought);
                return null;

            case ToolCallDelta tcd when _blocks.TryGetValue(tcd.Index, out var tcb):
                tcb.Text.Append(tcd.Arguments);
                return null;

            default:
                return null;
        }
    }

    public Message ToMessage(MessageEnd? end = null)
    {
        if (end != null)
        {
            if (end.Id != null) _id ??= end.Id;
            foreach (var key in _blocks.Keys.ToList())
                if (_blocks.Remove(key, out var block))
                    _contents.Add(block.Start.BuildContent(block.Text, block.Items, isError: true));
            return new Message(_role, _contents, _id, _metadata);
        }

        var snapshot = new List<IContent>(_contents);
        foreach (var block in _blocks.Values)
            if (block.Text.Length > 0 || block.Items.Count > 0)
                snapshot.Add(block.Start.BuildContent(block.Text, block.Items, isError: true));
        return new Message(_role, snapshot, _id, _metadata);
    }
}

public static class AssemblerExtensions
{
    public static IContent BuildContent(
        this IContentStart start,
        StringBuilder buffer,
        List<IToolResultContent> toolItems,
        bool isError)
    {
        if (start is ToolResultStart trs)
        {
            var items = new List<IToolResultContent>(toolItems);
            if (buffer.Length > 0) items.Add(new Text(buffer.ToString()));
            return new ToolResult(trs.ToolCallId, items, isError);
        }

        var text = buffer.ToString();
        return start switch
        {
            TextStart => new Text(text),
            ReasoningStart => new Reasoning(text),
            ToolCallStart tc => new ToolCall(tc.Id, tc.Name, text),
            _ => new Text(text)
        };
    }

    public static async Task<IReadOnlyList<Message>> ToMessagesAsync(
        this IAsyncEnumerable<IMessageEvent> stream,
        IAssembler? assembler = null,
        CancellationToken ct = default)
    {
        var factory = assembler ?? new Assembler();
        var open = new Dictionary<string, IAssembler>(StringComparer.Ordinal);
        var messages = new List<Message>();

        await foreach (var e in stream.WithCancellation(ct).ConfigureAwait(false))
        {
            if (e is Message m) { messages.Add(m); continue; }
            var key = e.Id ?? string.Empty;
            if (e is MessageStart ms) open[key] = factory.Create(ms);
            else if (e is MessageDelta md && open.TryGetValue(key, out var asm)) asm.Push(md);
            else if (e is MessageEnd me && open.Remove(key, out var endAsm)) messages.Add(endAsm.ToMessage(me));
        }

        foreach (var remaining in open.Values)
            if (remaining.ToMessage() is { Contents.Count: > 0 } partial) messages.Add(partial);

        return messages;
    }
}
