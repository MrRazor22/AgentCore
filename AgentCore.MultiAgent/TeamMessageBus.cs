using System.Threading.Channels;

namespace AgentCore.MultiAgent;

public interface ITeamMessageBus
{
    ValueTask PublishAsync(TeamMessage message, CancellationToken ct = default);
    IAsyncEnumerable<TeamMessage> ReadAllAsync(CancellationToken ct = default);
}

public sealed class ChannelTeamMessageBus : ITeamMessageBus
{
    private readonly Channel<TeamMessage> _channel = Channel.CreateUnbounded<TeamMessage>(new UnboundedChannelOptions { SingleReader = true });

    public ValueTask PublishAsync(TeamMessage message, CancellationToken ct = default)
    {
        _channel.Writer.TryWrite(message);
        return ValueTask.CompletedTask;
    }

    public IAsyncEnumerable<TeamMessage> ReadAllAsync(CancellationToken ct = default)
        => _channel.Reader.ReadAllAsync(ct);
}
