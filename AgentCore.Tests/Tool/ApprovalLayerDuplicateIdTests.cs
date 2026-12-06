using System.Reflection;
using System.Text.Json.Nodes;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;
using Xunit;

namespace AgentCore.Tests.Tool;

using Tool = AgentCore.Tool.Tool;

public class ApprovalLayerDuplicateIdTests
{
    private class DummyTool(string name)
    {
        public Tool ToTool() => new(name, "Dummy Description", new JsonSchemaBuilder().Type<object>().Build());
        public static implicit operator Tool(DummyTool dt) => dt.ToTool();
    }

    private class MockTooling(Tool tool) : IToolbox
    {
        public ValueTask<IReadOnlyList<Tool>> GetToolsAsync(CancellationToken ct = default)
            => new([tool]);

        public async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
            IReadOnlyList<ToolCall> calls,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var call in calls)
            {
                yield return new MessageStart(Role.Tool, Id: call.Id);
                yield return new MessageDelta(call.Id, Content: new ToolResult(call.Id, [new Text($"Output for {call.Name}")]));
                yield return new MessageEnd(Id: call.Id);
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateOrEmptyCallIds_PreservesOrderWithoutException()
    {
        var tool = new DummyTool("test_tool").ToTool();
        var approvalLayer = new ToolApprovalLayer((call, ct) => Task.FromResult<IContent?>(null));
        var mockInner = new MockTooling(tool);

        var attachMethod = typeof(ToolboxLayer).GetMethod("Attach", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        attachMethod!.Invoke(approvalLayer, new object[] { mockInner });

        var calls = new[]
        {
            new ToolCall("", "test_tool"),
            new ToolCall("", "test_tool"),
            new ToolCall("1", "test_tool"),
            new ToolCall("1", "test_tool")
        };

        var results = new List<ToolResult>();
        await foreach (var evt in approvalLayer.ExecuteAsync(calls))
        {
            if (evt is ToolResult tr) results.Add(tr);
            else if (evt is MessageDelta { Content: ToolResult mtr }) results.Add(mtr);
        }

        Assert.Equal(4, results.Count);
        Assert.Equal("", results[0].ToolCallId);
        Assert.Equal("", results[1].ToolCallId);
        Assert.Equal("1", results[2].ToolCallId);
        Assert.Equal("1", results[3].ToolCallId);
    }
}
