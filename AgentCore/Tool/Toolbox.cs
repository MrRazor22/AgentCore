using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AgentCore.LLM.Chat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentCore.Tool;

public interface IToolbox
{
    ValueTask<IReadOnlyList<Tool>> GetToolsAsync(CancellationToken ct = default);
    IAsyncEnumerable<IMessageEvent> ExecuteAsync(IReadOnlyList<ToolCall> calls, CancellationToken ct = default);
}

public sealed class Toolbox : IToolbox
{
    private readonly ConcurrentDictionary<string, Tool> _tools;

    public IReadOnlyList<Tool> Tools => _tools.Values.ToArray();
    public ValueTask<IReadOnlyList<Tool>> GetToolsAsync(CancellationToken ct = default) => new(_tools.Values.ToArray());
    public ILogger Logger { get; }
    public bool ParallelExecution { get; }
    public int? MaxConcurrency { get; }
    public TimeSpan? Timeout { get; }

    public Toolbox(
        IEnumerable<Tool>? tools = null,
        ILogger<Toolbox>? logger = null,
        bool parallel = true,
        int? maxConcurrency = null,
        TimeSpan? timeout = null)
    {
        Logger = logger ?? NullLogger<Toolbox>.Instance;
        ParallelExecution = parallel;
        MaxConcurrency = maxConcurrency;
        Timeout = timeout;
        _tools = new ConcurrentDictionary<string, Tool>(StringComparer.OrdinalIgnoreCase);
        if (tools != null)
            foreach (var t in tools)
                _tools[t.Name] = t;
    }

    public void Add(IEnumerable<Tool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var t in tools) _tools[t.Name] = t;
    }

    public async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (calls is not { Count: > 0 }) yield break;

        var messageId = Guid.NewGuid().ToString("N");
        yield return new MessageStart(Role.Tool, Id: messageId);

        var channel = Channel.CreateUnbounded<IMessageEvent>();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = ParallelExecution ? (MaxConcurrency is > 0 and int max ? max : -1) : 1,
            CancellationToken = ct
        };

        _ = Parallel.ForEachAsync(calls.Select((call, index) => (call, index)), options, async (item, token) =>
        {
            var (call, index) = item;
            var (args, parseError) = call.ParseArguments();
            Tool? tool = null;
            var error = parseError
                ?? (string.IsNullOrWhiteSpace(call.Name) ? "Tool name cannot be empty." : null)
                ?? (!_tools.TryGetValue(call.Name, out tool) ? $"Tool '{call.Name}' not registered." : null)
                ?? (tool!.Parameters.Validate(args!) is { Count: > 0 } errs ? string.Join("; ", errs) : null)
                ?? (tool.Invoker == null ? $"Tool '{call.Name}' has no invoker." : null);

            if (error != null)
            {
                Logger.LogWarning("Tool '{Tool}' error: {Error}", call.Name, error);
                await channel.Writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResult(call.Id, [new Text($"Error calling tool '{call.Name}': {error}")], isError: true)), token).ConfigureAwait(false);
                return;
            }

            using var cts = Timeout > TimeSpan.Zero ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            cts?.CancelAfter(Timeout!.Value);

            bool isError = false;
            await channel.Writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultStart(index, call.Id)), token).ConfigureAwait(false);
            try
            {
                await foreach (var evt in tool!.Invoker!(args!, cts?.Token ?? token).ConfigureAwait(false))
                    if (evt is IToolResultContentEvent e)
                        await channel.Writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultDelta(index, e)), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts?.IsCancellationRequested == true && !token.IsCancellationRequested)
            {
                isError = true;
                var msg = $"Tool execution timed out after {Timeout!.Value.TotalSeconds}s.";
                Logger.LogWarning("Tool '{Tool}' error: {Error}", call.Name, msg);
                await channel.Writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultDelta(index, new Text($"Error calling tool '{call.Name}': {msg}"))), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                isError = true;
                var msg = ex.GetBaseException().Message;
                Logger.LogError(ex, "Tool '{Tool}' failed: {Error}", call.Name, msg);
                await channel.Writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultDelta(index, new Text($"Error calling tool '{call.Name}': {msg}"))), token).ConfigureAwait(false);
            }
            await channel.Writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultEnd(index, IsError: isError)), token).ConfigureAwait(false);
        }).ContinueWith(t => channel.Writer.TryComplete(t.Exception?.InnerException));

        await foreach (var evt in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return evt;

        yield return new MessageEnd(Id: messageId);
    }
}
