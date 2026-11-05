using System.Diagnostics;
using System.Runtime.CompilerServices;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.Layers.LLM;

public class RateLimitExceededException(string message) : Exception(message);

/// <summary>
/// ATA Policy (π): Pure rate limiting strategy contract.
/// </summary>
public interface IRateLimitPolicy
{
    ValueTask<bool> AcquireAsync(double cost = 1.0, TimeSpan maxWait = default, CancellationToken ct = default);
}

/// <summary>
/// Thread-safe token bucket policy implementation of π.
/// </summary>
public sealed class TokenBucket(double capacity, double refillPerSecond) : IRateLimitPolicy
{
    private readonly double _capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly double _refillPerSecond = refillPerSecond > 0 ? refillPerSecond : throw new ArgumentOutOfRangeException(nameof(refillPerSecond));
    private double _tokens = capacity;
    private long _lastRefillTicks = Stopwatch.GetTimestamp();
    private readonly object _lock = new();

    public async ValueTask<bool> AcquireAsync(double cost = 1.0, TimeSpan maxWait = default, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delayNeeded;
            lock (_lock)
            {
                var now = Stopwatch.GetTimestamp();
                _tokens = Math.Min(_capacity, _tokens + ((now - _lastRefillTicks) / (double)Stopwatch.Frequency * _refillPerSecond));
                _lastRefillTicks = now;

                if (_tokens >= cost)
                {
                    _tokens -= cost;
                    return true;
                }

                if (maxWait == TimeSpan.Zero) return false;

                delayNeeded = TimeSpan.FromSeconds((cost - _tokens) / _refillPerSecond);
                if (maxWait > TimeSpan.Zero && delayNeeded > maxWait) return false;
            }

            await Task.Delay(delayNeeded, ct).ConfigureAwait(false);
        }
        return false;
    }
}

/// <summary>
/// ATA Layer (λ: P -> P): Endomorphic decorator transparently enforcing rate policy on ILLM.
/// </summary>
public sealed class RateLimitLayer(IRateLimitPolicy policy, TimeSpan maxWait = default, ILLM? inner = null) : LLMLayer(inner)
{
    public IRateLimitPolicy Policy { get; set; } = policy ?? throw new ArgumentNullException(nameof(policy));
    public TimeSpan MaxWait { get; set; } = maxWait;

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!await Policy.AcquireAsync(1.0, MaxWait, ct).ConfigureAwait(false))
            throw new RateLimitExceededException($"Rate limit exceeded (timeout: {MaxWait.TotalMilliseconds}ms).");

        await foreach (var evt in Inner.GenerateAsync(messages, tools, responseSchema, ct).ConfigureAwait(false))
            yield return evt;
    }
}
