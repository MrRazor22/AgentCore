using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AgentCore.LLM.Chat;

namespace AgentCore.MultiAgent;

public sealed record TeamMessage(string Sender, string Recipient, IEnumerable<IContent> Contents, TimeSpan? NotifyInterval = null);
public sealed record TeamEvent(string Sender, string Recipient, IContentEvent Event);

public interface IAgentTeam
{
    IReadOnlyDictionary<string, ITeamMember> Members { get; }
    void Add(ITeamMember member);
    bool Remove(string name);
    Task SendAsync(TeamMessage message, CancellationToken ct = default);
    IAsyncEnumerable<TeamEvent> ReceiveAsync(CancellationToken ct = default);
}

public sealed class AgentTeam(ITeamMessageBus? bus = null) : IAgentTeam
{
    private readonly ConcurrentDictionary<string, ITeamMember> _members = new(StringComparer.OrdinalIgnoreCase);
    private readonly ITeamMessageBus _bus = bus ?? new ChannelTeamMessageBus();

    public IReadOnlyDictionary<string, ITeamMember> Members => _members;

    public void Add(ITeamMember member) => _members[(member ?? throw new ArgumentNullException(nameof(member))).Name] = member;
    public bool Remove(string name) => _members.TryRemove(name, out _);

    public async Task SendAsync(TeamMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.Equals(message.Sender, message.Recipient, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("An agent cannot send a message to itself.");
        if (!_members.TryGetValue(message.Recipient, out _))
            throw new KeyNotFoundException($"Agent '{message.Recipient}' is not a member of the team.");
        if (_members.TryGetValue(message.Sender, out var sender) && sender.Collaborators != null && !sender.Collaborators.Contains(message.Recipient))
            throw new InvalidOperationException($"Agent '{message.Sender}' is not permitted to communicate with '{message.Recipient}'.");

        await _bus.PublishAsync(message, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<TeamEvent> ReceiveAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var msg in _bus.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (!_members.TryGetValue(msg.Recipient, out var member)) continue;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var timer = msg.NotifyInterval is { TotalMilliseconds: > 0 } interval && _members.ContainsKey(msg.Sender)
                ? new PeriodicTimer(interval) : null;

            var progressTask = timer != null ? RunProgressTimerAsync(member, msg.Sender, timer, cts.Token) : null;
            try
            {
                await foreach (var evt in member.ExecuteAsync(msg.Contents, cts.Token).ConfigureAwait(false))
                    yield return new TeamEvent(msg.Recipient, msg.Sender, evt);

                var messages = await member.Agent.Context.ReadAsync(cts.Token).ConfigureAwait(false);
                var last = messages.LastOrDefault(m => m.Role == Role.Assistant);
                var reply = last?.Contents.Where(c => c is not ToolCall).ToList() is { Count: > 0 } c
                    ? [new Text($"[{member.Name}]: "), .. c]
                    : new IContent[] { new Text($"[{member.Name}]: Task completed.") };

                if (_members.ContainsKey(msg.Sender))
                    await SendAsync(new TeamMessage(msg.Recipient, msg.Sender, reply), ct).ConfigureAwait(false);
            }
            finally
            {
                cts.Cancel();
                if (progressTask != null) try { await progressTask.ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task RunProgressTimerAsync(ITeamMember member, string recipient, PeriodicTimer timer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            try { await SendAsync(new TeamMessage(member.Name, recipient, [new Text($"[Progress: Agent '{member.Name}' is {member.Status}.]")]), ct).ConfigureAwait(false); } catch { }
    }
}
