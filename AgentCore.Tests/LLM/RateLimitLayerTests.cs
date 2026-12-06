using System.Diagnostics;
using AgentCore.Layers.LLM;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Events;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.Tests.LLM;

using Tool = AgentCore.Tool.Tool;

public class RateLimitLayerTests
{
    private sealed class MockLLM : ILLM
    {
        public int CallCount { get; private set; }

        public async IAsyncEnumerable<IMessageEvent> GenerateAsync(
            IReadOnlyList<Message> messages,
            IReadOnlyList<Tool>? tools = null,
            JsonSchema? responseSchema = null,
            CancellationToken ct = default)
        {
            CallCount++;
            yield return new ContentDeltaEvent("mock response");
            await Task.Yield();
        }
    }

    [Fact]
    public async Task GeneratesNormallyWithinCapacity()
    {
        var mock = new MockLLM();
        var llm = mock.UseRateLimit(capacity: 5, refillPerSecond: 5);

        var messages = new[] { Message.User("Hello") };
        await foreach (var evt in llm.GenerateAsync(messages)) { }

        Assert.Equal(1, mock.CallCount);
    }

    [Fact]
    public async Task NonBlocking_ThrowsWhenCapacityExceeded()
    {
        var mock = new MockLLM();
        // maxWait = TimeSpan.Zero means non-blocking
        var llm = mock.UseRateLimit(capacity: 1, refillPerSecond: 0.1, maxWait: TimeSpan.Zero);

        var messages = new[] { Message.User("Hello") };

        // First call consumes the 1 token
        await foreach (var _ in llm.GenerateAsync(messages)) { }

        // Second call immediately throws RateLimitExceededException
        await Assert.ThrowsAsync<RateLimitExceededException>(async () =>
        {
            await foreach (var _ in llm.GenerateAsync(messages)) { }
        });
    }

    [Fact]
    public async Task Blocking_WaitsForTokens()
    {
        var mock = new MockLLM();
        // 1 token capacity, 10 tokens per second -> ~100ms refill
        var llm = mock.UseRateLimit(capacity: 1, refillPerSecond: 10, maxWait: TimeSpan.FromSeconds(2));

        var messages = new[] { Message.User("Hello") };

        await foreach (var _ in llm.GenerateAsync(messages)) { }

        var sw = Stopwatch.StartNew();
        await foreach (var _ in llm.GenerateAsync(messages)) { }
        sw.Stop();

        Assert.Equal(2, mock.CallCount);
        Assert.True(sw.ElapsedMilliseconds >= 50, $"Expected delay for token refill, got {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task Blocking_ExceedsMaxWait_Throws()
    {
        var mock = new MockLLM();
        // 1 token capacity, 0.1 tokens/sec (10s needed), maxWait 50ms
        var llm = mock.UseRateLimit(capacity: 1, refillPerSecond: 0.1, maxWait: TimeSpan.FromMilliseconds(50));

        var messages = new[] { Message.User("Hello") };

        // First call consumes token
        await foreach (var _ in llm.GenerateAsync(messages)) { }

        // Second call aborts because wait exceeds maxWait
        await Assert.ThrowsAsync<RateLimitExceededException>(async () =>
        {
            await foreach (var _ in llm.GenerateAsync(messages)) { }
        });
    }

    [Fact]
    public void Pipeline_ReconfiguresExistingLayer()
    {
        var mock = new MockLLM();
        var llm = mock.UseRateLimit(capacity: 5, refillPerSecond: 5);

        // Mutate existing layer
        var newPolicy = new TokenBucket(10, 20);
        llm.UseRateLimit(newPolicy);

        var layer = llm.Find<RateLimitLayer>();
        Assert.NotNull(layer);
        Assert.Same(newPolicy, layer.Policy);
    }
}
