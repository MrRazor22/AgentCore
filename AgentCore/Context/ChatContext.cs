using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using AgentCore.Context.Primitives;
using AgentCore.LLM.Chat;
using Microsoft.Extensions.Logging;

namespace AgentCore.Context;

public interface IContext
{
    Task<IReadOnlyList<Message>> ReadAsync(CancellationToken ct = default);
    IAsyncEnumerable<IMessageEvent> WriteAsync(IAsyncEnumerable<IMessageEvent> events, CancellationToken ct = default);
}

public sealed class ChatContext(
    int contextWindow = 50000, int? reserveTokens = null, int? maxSingleMessageTokens = null,
    ICompactor? compactor = null, ITokenizer? counter = null, ITruncator? truncator = null,
    IAssembler? assembler = null, INormalizer? normalizer = null, ILogger<ChatContext>? logger = null,
    IEnumerable<Message>? messages = null) : IContext
{
    private ImmutableList<Message> _chat = messages != null ? [.. messages] : ImmutableList<Message>.Empty;
    private readonly IAssembler _assembler = assembler ?? new Assembler();
    private readonly object _sync = new();
    private readonly SemaphoreSlim _compactionGate = new(1, 1);
    private int _tokens = messages != null ? messages.Sum(m => (int)((1 + m.Contents.Sum((counter ?? new Tokenizer()).Estimate)) * 1.15)) : 0;

    public int ContextWindow { get; set; } = contextWindow;
    public int? ReserveTokens { get; set; } = reserveTokens;
    public int MaxSingleMessageTokens { get; set; } = maxSingleMessageTokens ?? Math.Max(125, Math.Min(10_000, contextWindow / 5));
    public ITruncator Truncator { get; set; } = truncator ?? new Truncator(counter ?? new Tokenizer());
    public ICompactor? Compactor { get; set; } = compactor;
    public ITokenizer Counter { get; set; } = counter ?? new Tokenizer();
    private int Limit => Math.Max(1, ContextWindow - (ReserveTokens ?? Math.Min(4_000, ContextWindow / 10)));

    public async IAsyncEnumerable<IMessageEvent> WriteAsync(
        IAsyncEnumerable<IMessageEvent> events,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        var open = new Dictionary<string, IAssembler>(StringComparer.Ordinal);
        string? activeId = null;
        try
        {
            await foreach (var evt in events.WithCancellation(ct).ConfigureAwait(false))
            {
                IMessageEvent? completed = null;
                if (evt is Message m)
                {
                    Commit(m, m.Metadata.Get<TokenUsage>()?.TotalTokens);
                }
                else if (evt is MessageStart ms)
                {
                    var id = ms.Id ?? Guid.NewGuid().ToString("N");
                    if (ms.Role != Role.Tool) activeId = id;
                    open[id] = _assembler.Create(ms);
                }
                else
                {
                    var id = evt.Id ?? activeId ?? (activeId = Guid.NewGuid().ToString("N"));
                    if (!open.TryGetValue(id, out var asm)) asm = open[id] = _assembler.Create();

                    if (evt is MessageEnd me)
                    {
                        open.Remove(id);
                        if (id == activeId) activeId = null;
                        var msg = asm.ToMessage(me);
                        Commit(msg, msg.Metadata.Get<TokenUsage>()?.TotalTokens);
                        completed = msg;
                    }
                    else if (evt is MessageDelta md && asm.Push(md) is { } c)
                    {
                        completed = new MessageDelta(id, Content: c);
                    }
                }

                yield return evt;
                if (completed is not null) yield return completed;
            }
        }
        finally
        {
            foreach (var (id, asm) in open)
                if (asm.ToMessage(new MessageEnd(id)) is { Contents.Count: > 0 } msg)
                    Commit(msg);
        }
    }

    public async Task<IReadOnlyList<Message>> ReadAsync(CancellationToken ct = default)
    {
        var snapshot = _chat;
        var limit = Limit;
        if (_tokens > limit && Compactor != null)
        {
            await _compactionGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                snapshot = _chat;
                if (_tokens > limit)
                {
                    logger?.LogInformation("Context overflow ({Tokens}/{Limit}). Compacting via {Compactor}...", _tokens, limit, Compactor.GetType().Name);
                    var compacted = await Compactor.CompactAsync((normalizer ?? new ChatNormalizer()).Normalize(snapshot), limit, ct).ConfigureAwait(false);
                    lock (_sync)
                    {
                        var tail = _chat.Count > snapshot.Count ? _chat.GetRange(snapshot.Count, _chat.Count - snapshot.Count) : ImmutableList<Message>.Empty;
                        _chat = [.. compacted, .. tail];
                        _tokens = _chat.Sum(Estimate);
                        snapshot = _chat;
                    }
                }
            }
            finally { _compactionGate.Release(); }
        }
        return (normalizer ?? new ChatNormalizer()).Normalize(snapshot);
    }

    private Message Commit(Message m, int? tokens = null)
    {
        var truncated = m.Role == Role.System ? m : new Message(m.Role, m.Contents.Select(c => Truncator.Truncate(c, MaxSingleMessageTokens)).ToList(), m.Id, m.Metadata);
        lock (_sync)
        {
            _chat = _chat.Add(truncated);
            _tokens += tokens ?? Estimate(truncated);
        }
        return truncated;
    }

    private int Estimate(Message m) => (int)((1 + m.Contents.Sum(Counter.Estimate)) * 1.15);
}
