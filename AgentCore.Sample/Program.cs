using System.Text;
using System.Text.Json.Nodes;
using AgentCore;
using AgentCore.Context;
using AgentCore.Context.Primitives;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Tornado;
using AgentCore.Layers;
using AgentCore.Layers.Context;
using AgentCore.Layers.Context.Store;
using AgentCore.Layers.LLM;
using AgentCore.Layers.Tools;
using AgentCore.Tool;

Console.OutputEncoding = Encoding.UTF8;
Console.WriteLine("=== AgentCore Public API Stress Test ===");

// -------------------------------------------------------------
// Scenario 1: The Minimalist ("Zero Boilerplate")
// -------------------------------------------------------------
Console.WriteLine("\n[Scenario 1: Minimalist]");
var agent1 = new Agent(
    llm: llm => llm.UseTornado("dummy-key", "gpt-4o"),
    instructions: [new Text("You are a minimalist agent.")]
);
Console.WriteLine($"Agent1 Created: LLM={agent1.LLM.GetType().Name}, Context={agent1.Context.GetType().Name}, Toolbox={agent1.Toolbox.GetType().Name}");

// -------------------------------------------------------------
// Scenario 2: The Tool Specialist ("Only Wants to Add Tools")
// -------------------------------------------------------------
Console.WriteLine("\n[Scenario 2: Tool Specialist]");
var testTool = new MockTool("calculate", "Runs arithmetic");
var agent2 = new Agent(
    llm: llm => llm.UseTornado("dummy-key", "gpt-4o"),
    toolbox: tools => tools
        .AddTool(testTool)
        .UseToolDiscovery()
);
var tools = await agent2.Toolbox.GetToolsAsync();
Console.WriteLine($"Agent2 Created: Registered tools count = {tools.Count}, First = {tools[0].Name}");

// -------------------------------------------------------------
// Scenario 3: The Context Specialist ("128k Window & Session")
// -------------------------------------------------------------
Console.WriteLine("\n[Scenario 3: Context Specialist]");
string tempDir = Path.Combine(Path.GetTempPath(), "agentcore_sample_" + Guid.NewGuid().ToString("N"));
var store = new FileChatStore(tempDir, "session-alpha");

var agent3 = new Agent(
    llm: llm => llm.UseTornado("dummy-key", "gpt-4o"),
    context: _ => new ChatContext(contextWindow: 128_000)
        .UseSession(store)
);
Console.WriteLine($"Agent3 Created: Context has persistence={agent3.Context.Find<ChatPersistenceLayer>() != null}");

// -------------------------------------------------------------
// Scenario 4: The Power User ("Full Pipeline Customization")
// -------------------------------------------------------------
Console.WriteLine("\n[Scenario 4: Power User]");
var agent4 = new Agent(
    llm: llm => llm
        .UseTornado("dummy-key", "gpt-4o")
        .UseRetry(maxRetries: 3, backoffMultiplier: 2.0)
        .UseToolCallDetection(),
    toolbox: _ => new Toolbox(parallel: true, maxConcurrency: 4, timeout: TimeSpan.FromSeconds(30))
        .AddTool(testTool)
        .UseApproval(async (call, ct) => true),
    context: _ => new ChatContext(
            contextWindow: 128_000,
            compactor: new Summarizer(new TornadoLLM("dummy-key", "gpt-4o")))
        .UseSession(store),
    instructions: [new Text("You are an enterprise power agent.")],
    maxIterations: 10
);
Console.WriteLine($"Agent4 Created: Iterations={agent4.MaxIterations}, HasApproval={agent4.Toolbox.Find<ToolApprovalLayer>() != null}");

// -------------------------------------------------------------
// Scenario 5: The Living Facade ("Hot-Reload at Runtime")
// -------------------------------------------------------------
Console.WriteLine("\n[Scenario 5: Living Facade Hot-Reload]");
agent4.LLM.UseTornado("claude-3-5-sonnet");
Console.WriteLine("Switched model to claude-3-5-sonnet");

agent4 = agent4.With(toolbox: t => t.Remove<ToolApprovalLayer>());
Console.WriteLine($"Approval detached: HasApproval={agent4.Toolbox.Find<ToolApprovalLayer>() != null}");

var forkedStore = await store.ForkAsync("session-beta");
agent4.Context.UseSession(forkedStore);
Console.WriteLine("Forked session from session-alpha to session-beta and re-pointed context in-place");

// -------------------------------------------------------------
// Scenario 6: Subagent Spawning (agent.With)
// -------------------------------------------------------------
Console.WriteLine("\n[Scenario 6: Subagent Spawning]");
var subAgent = agent4.With(
    instructions: [new Text("You are a specialized fast researcher.")],
    maxIterations: 3
);
Console.WriteLine($"Subagent spawned: MaxIterations={subAgent.MaxIterations}, Instructions='{((Text)subAgent.Instructions[0]).Value}'");

Console.WriteLine("\n=== All Scenarios Verified Successfully ===");

if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);

public sealed class MockTool(string name, string desc)
{
    public Tool ToTool() => new(name, desc, new AgentCore.LLM.Schema.JsonSchema(new JsonObject()), InvokeStreamingAsync);
    public static implicit operator Tool(MockTool m) => m.ToTool();
    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(JsonObject arguments, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new Text("tool output");
    }
}
