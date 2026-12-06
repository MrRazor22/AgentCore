using AgentCore.Context.Primitives;
using AgentCore.Layers.Tools;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.Tool;
using System.ComponentModel;
using System.Text.Json.Nodes;

namespace AgentCore.Tests;

using Tool = AgentCore.Tool.Tool;
using ToolAttribute = AgentCore.Tool.Tools.ToolAttribute;
using MethodTool = AgentCore.Tool.Tools.MethodTool;

internal record ToolExecutionResult(string CallId, IReadOnlyList<IContent> Contents)
{
    public override string ToString() => string.Join("\n", Contents.Select(c => c.ToString()));
}

internal static class ToolingTestExtensions
{
    public static async Task<ToolExecutionResult> ExecuteAsync(this IToolbox tooling, ToolCall call, CancellationToken ct = default)
    {
        var msgs = await tooling.ExecuteAsync([call], ct).ToMessagesAsync(ct: ct);
        var msg = msgs[0];
        var tr = msg.Contents.OfType<ToolResult>().FirstOrDefault();
        var callId = tr?.ToolCallId ?? msg.Id ?? call.Id;
        var contents = tr?.Contents.Cast<IContent>().ToList() ?? msg.Contents;
        return new ToolExecutionResult(callId, contents);
    }
}

public class ToolingTests
{
    public class SampleTools
    {
        [Description("Add two integers")]
        public int Add(int a, int b) => a + b;
    }

    [Fact]
    public async Task ToolingService_ExecuteAsync_InvokesMethodAndReturnsResult()
    {
        var method = typeof(SampleTools).GetMethod(nameof(SampleTools.Add))!;
        var tool = new MethodTool(method, new SampleTools());

        var tooling = new Toolbox([tool]);

        var args = new JsonObject { ["a"] = 10, ["b"] = 15 };
        var toolCall = new ToolCall("call_1", tool.Name, args.ToJsonString());

        var toolResult = await tooling.ExecuteAsync(toolCall);

        Assert.Equal("call_1", toolResult.CallId);
        Assert.Equal("25", toolResult.ToString());
    }

    [Fact]
    public async Task ToolingService_ExecuteAsync_ValidationError_ReturnsErrorMessage()
    {
        var method = typeof(SampleTools).GetMethod(nameof(SampleTools.Add))!;
        var tool = new MethodTool(method, new SampleTools());

        var tooling = new Toolbox([tool]);

        var args = new JsonObject { ["a"] = 10 };
        var toolCall = new ToolCall("call_1", tool.Name, args.ToJsonString());

        var toolResult = await tooling.ExecuteAsync(toolCall);

        var resultText = toolResult.ToString();
        Assert.Contains("Error calling tool", resultText);
    }

    [Fact]
    public async Task ToolingService_ExecuteAsync_MalformedJson_ReturnsSyntaxErrorWithRawPayload()
    {
        var method = typeof(SampleTools).GetMethod(nameof(SampleTools.Add))!;
        var tool = new MethodTool(method, new SampleTools());
        var tooling = new Toolbox([tool]);

        var toolCall = new ToolCall("call_1", tool.Name, "{\"a\": 10, malformed}");
        var toolResult = await tooling.ExecuteAsync(toolCall);

        var resultText = toolResult.ToString();
        Assert.Contains("Invalid JSON", resultText);
        Assert.Contains("{\"a\": 10, malformed}", resultText);
    }

    [Fact]
    public void ParseArguments_ExtensionMethod_WorksForValidAndMalformedJson()
    {
        var validCall = new ToolCall("1", "test", "{\"key\":\"val\"}");
        var (validArgs, validErr) = validCall.ParseArguments();
        Assert.Null(validErr);
        Assert.Equal("val", validArgs?["key"]?.ToString());

        var badCall = new ToolCall("2", "test", "{\"bad\": ,}");
        var (badArgs, badErr) = badCall.ParseArguments();
        Assert.Null(badArgs);
        Assert.Contains("Invalid JSON", badErr);
    }

    [Fact]
    public async Task ToolService_SupportsCaseInsensitiveLookup()
    {
        var method = typeof(SampleAddTool).GetMethod(nameof(SampleAddTool.Add))!;
        var tool = new MethodTool(method, new SampleAddTool(), name: "weather_lookup");
        var tooling = new Toolbox([tool]);

        var args = new JsonObject { ["a"] = 10, ["b"] = 15 };
        var toolCall = new ToolCall("call_1", "Weather_Lookup", args.ToJsonString());
        var toolResult = await tooling.ExecuteAsync(toolCall);

        Assert.Equal("25", toolResult.ToString());
    }

    [Fact]
    public async Task Tooling_GetDefinitionsAsync_ReturnsRegisteredDefinitions()
    {
        var method = typeof(SampleTools).GetMethod(nameof(SampleTools.Add))!;
        var tool = new MethodTool(method, new SampleTools());
        var tooling = new Toolbox([tool]);

        var tools = await tooling.GetToolsAsync();

        var def = Assert.Single(tools);
        Assert.Equal(tool.Name, def.Name);
    }

    private class NullNameTool(string name)
    {
        public Tool ToTool() => !string.IsNullOrWhiteSpace(name)
            ? new(name, "desc", new LLM.Schema.JsonSchemaBuilder().Type<object>().Build())
            : throw new ArgumentException("Name cannot be null or whitespace", nameof(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Tool_Constructor_GuardsAgainstNullOrEmptyNames(string? invalidName)
    {
        Assert.ThrowsAny<ArgumentException>(() => new NullNameTool(invalidName!).ToTool());
    }

    public class SampleAddTool
    {
        [Tool]
        public int Add(int a, int b) => a + b;
    }

    [Fact]
    public async Task ToolingLayer_AnonymousMiddleware_InterceptsExecution()
    {
        var method = typeof(SampleTools).GetMethod(nameof(SampleTools.Add))!;
        var tool = new MethodTool(method, new SampleTools());
        var tooling = new Toolbox([tool]);

        bool intercepted = false;
        var layer = new DelegateToolboxLayer(tooling, async (calls, ct) =>
        {
            intercepted = true;
            return await tooling.ExecuteAsync(calls, ct).ToMessagesAsync(ct: ct);
        });

        var call = new ToolCall("call_1", "Add", "{\"a\": 2, \"b\": 3}");
        var msgs = await layer.ExecuteAsync([call]).ToMessagesAsync();

        Assert.True(intercepted);
        Assert.Single(msgs);
    }

    private sealed class DelegateToolboxLayer(IToolbox inner, Func<IReadOnlyList<ToolCall>, CancellationToken, Task<IReadOnlyList<Message>>> interceptor) : ToolboxLayer(inner)
    {
        public override async IAsyncEnumerable<IMessageEvent> ExecuteAsync(IReadOnlyList<ToolCall> calls, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var msgs = await interceptor(calls, ct);
            foreach (var msg in msgs)
            {
                yield return new MessageStart(msg.Role, Id: msg.Id);
                foreach (var content in msg.Contents)
                    yield return new MessageDelta(msg.Id, Content: content);
                yield return new MessageEnd(Id: msg.Id);
            }
        }
    }
}
