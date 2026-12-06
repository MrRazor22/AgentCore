using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;
using Xunit;

namespace AgentCore.Tests.Tool;

using Tool = AgentCore.Tool.Tool;

internal static class ApprovalTestExtensions
{
    public static async Task<ToolResult> ExecuteAsync(this ToolboxLayer layer, ToolCall call)
    {
        await foreach (var evt in layer.ExecuteAsync([call]))
        {
            if (evt is ToolResult tr) return tr;
            if (evt is MessageDelta { Content: ToolResult mtr }) return mtr;
        }
        throw new InvalidOperationException("No tool result produced");
    }
}

public class ApprovalLayerTests
{
    private class TestTool(string name)
    {
        public Tool ToTool() => new(name, "Test tool", new JsonSchemaBuilder().Type<object>().Build());
        public static implicit operator Tool(TestTool t) => t.ToTool();
        public async IAsyncEnumerable<IAgentEvent> InvokeStreamingAsync(
            string callId,
            JsonObject arguments,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ToolResult(callId, [new Text("ok")]);
        }
    }

    private class MockTooling : IToolbox
    {
        public bool ExecuteCalled { get; private set; }

        public ValueTask<IReadOnlyList<Tool>> GetToolsAsync(CancellationToken ct = default)
            => new(Array.Empty<Tool>());

        public async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
            IReadOnlyList<ToolCall> calls,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            ExecuteCalled = true;
            foreach (var call in calls)
            {
                yield return new MessageStart(Role.Tool, Id: call.Id);
                yield return new MessageDelta(call.Id, Content: new ToolResult(call.Id, [new Text("Execution Ok")]));
                yield return new MessageEnd(Id: call.Id);
            }
        }
    }

    private static void AttachInner(ToolApprovalLayer layer, IToolbox inner)
    {
        var method = typeof(ToolboxLayer).GetMethod("Attach", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        method!.Invoke(layer, new object[] { inner });
    }

    [Fact]
    public async Task ExecuteAsync_ApprovedEvaluator_ExecutesInner()
    {
        var mockInner = new MockTooling();
        var layer = new ToolApprovalLayer((call, ct) => Task.FromResult<IContent?>(null));
        AttachInner(layer, mockInner);

        var call = new ToolCall("1", "test_tool");
        var result = await layer.ExecuteAsync(call);

        Assert.True(mockInner.ExecuteCalled);
        Assert.Equal("Execution Ok", result.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_DeniedEvaluator_EmitsDeniedResultAndSkipsInner()
    {
        var mockInner = new MockTooling();
        var layer = new ToolApprovalLayer((call, ct) => Task.FromResult<IContent?>(new Text("[DENIED] User rejected execution.")));
        AttachInner(layer, mockInner);

        var call = new ToolCall("1", "test_tool");
        var result = await layer.ExecuteAsync(call);

        Assert.False(mockInner.ExecuteCalled);
        var text = result.ToString();
        Assert.Contains("[DENIED]", text);
        Assert.Contains("User rejected execution.", text);
    }

    [Fact]
    public async Task ExecuteAsync_MultiContentDenial_EmitsAllContents()
    {
        var mockInner = new MockTooling();
        var denialItems = new IContent[]
        {
            new Text("[DENIED] Layout invalid."),
            new Reasoning("Checked against design specs.")
        };
        var layer = new ToolApprovalLayer((call, ct) => Task.FromResult<IReadOnlyList<IContent>?>(denialItems));
        AttachInner(layer, mockInner);

        var call = new ToolCall("1", "test_tool");
        var result = await layer.ExecuteAsync(call);

        Assert.False(mockInner.ExecuteCalled);
        Assert.Equal(2, result.Contents.Count);
        Assert.Equal("1", result.CallId);
        Assert.IsType<Text>(result.Contents[0]);
        Assert.IsType<Reasoning>(result.Contents[1]);
    }

    [Fact]
    public async Task ExecuteAsync_PromptDelegateOverload_Works()
    {
        var mockInner = new MockTooling();
        var layer = new ToolApprovalLayer((call, ct) => Task.FromResult(true));
        AttachInner(layer, mockInner);

        var call = new ToolCall("1", "test_tool");
        var result = await layer.ExecuteAsync(call);

        Assert.True(mockInner.ExecuteCalled);
        Assert.Equal("Execution Ok", result.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_PromptDelegateOverload_UserDenies_EmitsToolNameRejection()
    {
        var mockInner = new MockTooling();
        var layer = new ToolApprovalLayer((call, ct) => Task.FromResult(false));
        AttachInner(layer, mockInner);

        var call = new ToolCall("1", "test_tool");
        var result = await layer.ExecuteAsync(call);

        Assert.False(mockInner.ExecuteCalled);
        Assert.Equal("Execution of tool 'test_tool' was rejected by the user.", result.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_CustomGuardrailEvaluator_BlocksMatchingCalls()
    {
        var mockInner = new MockTooling();
        var layer = new ToolApprovalLayer((call, ct) =>
        {
            if (call.Name == "RunCommand" && call.Arguments.Contains("format c:"))
            {
                return Task.FromResult<IContent?>(new Text("[DENIED] Blocked by guardrail."));
            }
            return Task.FromResult<IContent?>(null);
        });
        AttachInner(layer, mockInner);

        var call = new ToolCall("1", "RunCommand", "{\"CommandLine\":\"format c: /q\"}");
        var result = await layer.ExecuteAsync(call);

        Assert.False(mockInner.ExecuteCalled);
        Assert.Contains("[DENIED] Blocked by guardrail.", result.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_CancellationPropagation_ThrowsOperationCanceledException()
    {
        var mockInner = new MockTooling();
        var layer = new ToolApprovalLayer(async (call, ct) =>
        {
            await Task.Delay(100, ct);
            return (IContent?)null;
        });
        AttachInner(layer, mockInner);

        var call = new ToolCall("1", "test_tool");
        
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Pre-cancel

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await layer.ExecuteAsync(call, cts.Token);
        });
        
        Assert.False(mockInner.ExecuteCalled);
    }

    private class TimedMockTooling : IToolbox
    {
        public ValueTask<IReadOnlyList<Tool>> GetToolsAsync(CancellationToken ct = default) => new(Array.Empty<Tool>());

        public async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
            IReadOnlyList<ToolCall> calls,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var tasks = calls.Select(call => ExecuteAsync(call, ct)).ToList();
            while (tasks.Count > 0)
            {
                var completed = await Task.WhenAny(tasks);
                tasks.Remove(completed);
                yield return await completed;
            }
        }

        public async Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct = default)
        {
            var delay = call.Name == "tool_b" ? 40 : 10;
            await Task.Delay(delay, ct);
            return new ToolResult(call.Id, [new Text($"Result for {call.Name}")]);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ConcurrentCalls_FastDenialAndFastToolStreamBeforeSlowApproval()
    {
        var mockInner = new TimedMockTooling();

        var layer = new ToolApprovalLayer(async (call, ct) =>
        {
            if (call.Name == "tool_a")
            {
                // Slow approval (e.g. 250ms user prompt)
                await Task.Delay(250, ct);
                return null;
            }
            if (call.Name == "tool_b")
            {
                // Instant approval -> inner runs in 40ms
                return null;
            }
            if (call.Name == "tool_c")
            {
                // Fast denial (10ms)
                await Task.Delay(10, ct);
                return [new Text("Denied tool_c")];
            }
            return null;
        });
        AttachInner(layer, mockInner);

        var callA = new ToolCall("call_A", "tool_a");
        var callB = new ToolCall("call_B", "tool_b");
        var callC = new ToolCall("call_C", "tool_c");

        var tasks = new List<Task<ToolResult>>
        {
            layer.ExecuteAsync(callA),
            layer.ExecuteAsync(callB),
            layer.ExecuteAsync(callC)
        };

        var received = new List<ToolResult>();
        while (tasks.Count > 0)
        {
            var completed = await Task.WhenAny(tasks);
            tasks.Remove(completed);
            received.Add(await completed);
        }

        Assert.Equal(3, received.Count);

        // Tool C (fast denial ~10ms) and Tool B (fast inner tool ~40ms) must complete before Tool A (~250ms)
        var callIds = received.Select(r => r.CallId).ToList();
        Assert.Equal("call_A", callIds[2]); // Tool A is last
        Assert.Contains("call_B", callIds.Take(2));
        Assert.Contains("call_C", callIds.Take(2));
    }
}
