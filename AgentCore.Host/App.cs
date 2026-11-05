using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentCore;
using AgentCore.Context;
using AgentCore.Context.Primitives;
using AgentCore.Host.Abstractions;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Tornado;
using AgentCore.Layers;
using AgentCore.Layers.Context;
using AgentCore.Layers.Context.Store;
using AgentCore.Layers.LLM;
using AgentCore.Layers.Tools;
using AgentCore.Tool;
using AgentCore.Tool.Tools;
using CodeSharp.Skills;
using CodeSharp.Tools;
using StreamJsonRpc;

namespace AgentCore.Host;

internal sealed class App : IAgentHostRpc
{
    private sealed record Config(string BaseUrl = "http://127.0.0.1:1234/v1", string Model = "model", string ApiKey = "lmstudio");

    private readonly string _root;
    private readonly Config _config;
    private readonly string _sessionsDir;
    private IAgentClientRpc? _client;
    private IAgent? _agent;
    private FileChatStore? _store;
    private CancellationTokenSource _activeCts = new();

    private App(string root, Config config)
    {
        _root = root;
        _config = config;
        _sessionsDir = Path.Combine(root, ".codesharp", "sessions");
    }

    public static async Task Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = Encoding.UTF8;
        string root = FindRoot();
        var app = new App(root, LoadConfig(root));

        string? pipeName = null;
        for (int i = 0; i < args.Length; i++)
            if ((args[i] == "--pipe" || args[i] == "--pipe-name") && i + 1 < args.Length)
                pipeName = args[i + 1];

        Stream? pipeClient = null;
        JsonRpc jsonRpc;

        if (!string.IsNullOrEmpty(pipeName))
        {
            var clientPipe = new NamedPipeClientStream(".", pipeName!, PipeDirection.InOut, PipeOptions.Asynchronous);
            await clientPipe.ConnectAsync();
            jsonRpc = new JsonRpc(pipeClient = clientPipe);
        }
        else
        {
            jsonRpc = new JsonRpc(new HeaderDelimitedMessageHandler(Console.OpenStandardOutput(), Console.OpenStandardInput()));
        }

        jsonRpc.AddLocalRpcTarget(app);
        var clientProxy = jsonRpc.Attach<IAgentClientRpc>();
        app.Initialize(clientProxy);

        jsonRpc.StartListening();
        await jsonRpc.Completion;
        if (pipeClient != null) await pipeClient.DisposeAsync();
    }

    private void Initialize(IAgentClientRpc client)
    {
        _client = client;
        var tokenizer = new Tokenizer(charsPerToken: 3);
        _agent = new Agent(
            llm: llm => llm.UseTornado(_config.ApiKey, _config.Model, _config.BaseUrl).UseRetry(maxRetries: 3, backoffMultiplier: 2.0).UseToolCallDetection(),
            toolbox: _ => new Toolbox(parallel: true, maxConcurrency: 8, timeout: TimeSpan.FromMinutes(2))
                .AddTool(new VsStudioTools(client))
                .AddTool(new SkillTool(new SkillManager(_root)))
                .AddTool(new WebTools(), new Discoverable("web"))
                .AddTool(new ScheduleTool(), new Discoverable("schedule"))
                .UseToolDiscovery(),
            context: _ => new ChatContext(
                    contextWindow: 128_000, reserveTokens: 10_000, maxSingleMessageTokens: 8_000,
                    counter: tokenizer, truncator: new Truncator(tokenizer, headRatio: 0.7, notice: "\n... [truncated]"),
                    compactor: new Summarizer(new TornadoLLM(_config.ApiKey, _config.Model, _config.BaseUrl)))
                .UseSession(_store = new FileChatStore(_sessionsDir, Guid.NewGuid().ToString())),
            instructions: [new Text("You are Devin Agent embedded in Visual Studio. Keep responses precise. Prefer ReadFile, EditFile, Search.")]);

        _ = _client.OnAgentEventAsync(JsonSerializer.Serialize(new { type = "ready", name = _config.Model }));
    }

    public async Task PostClientMessageAsync(string jsonMessage)
    {
        if (string.IsNullOrWhiteSpace(jsonMessage) || _client == null || _agent == null) return;
        using var doc = JsonDocument.Parse(jsonMessage);
        var root = doc.RootElement;
        string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
        string? text = root.TryGetProperty("text", out var tx) ? tx.GetString() : null;
        string? id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;

        switch (type)
        {
            case "switch_session" when !string.IsNullOrWhiteSpace(text):
                _agent.Context.UseSession(_store = new FileChatStore(_sessionsDir, text));
                break;
            case "fork_session" when !string.IsNullOrWhiteSpace(text) && _store != null:
                _agent.Context.UseSession(_store = await _store.ForkAsync(text, upToMessageId: id));
                break;
            case "switch_model" when !string.IsNullOrWhiteSpace(text):
                _agent.LLM.UseTornado(text);
                break;
            case "cancel":
                _activeCts.Cancel();
                _activeCts = new();
                await _client.OnAgentEventAsync(JsonSerializer.Serialize(new { type = "cancelled" }));
                break;
            case "prompt" when !string.IsNullOrWhiteSpace(text):
                _ = ExecutePromptAsync(_agent, text, _activeCts.Token);
                break;
        }
    }

    private async Task ExecutePromptAsync(IAgent agent, string prompt, CancellationToken ct)
    {
        if (_client == null) return;
        try
        {
            await foreach (var evt in agent.InvokeStreamingAsync([new Text(prompt)], ct))
            {
                string? payload = evt switch
                {
                    TextDelta td => JsonSerializer.Serialize(new { type = "content", text = td.Text }),
                    Text t => JsonSerializer.Serialize(new { type = "content", text = t.Value }),
                    ReasoningDelta rd => JsonSerializer.Serialize(new { type = "thought", text = rd.Thought }),
                    Reasoning r => JsonSerializer.Serialize(new { type = "thought", text = r.Thought }),
                    ToolCallStart tcs => JsonSerializer.Serialize(new { type = "tool_start", id = tcs.Id, name = tcs.Name }),
                    ToolCall tc => JsonSerializer.Serialize(new { type = "tool_call_ui", id = tc.Id, name = tc.Name, text = tc.Arguments }),
                    _ => null
                };
                if (payload != null) await _client.OnAgentEventAsync(payload);
            }
            await _client.OnAgentEventAsync(JsonSerializer.Serialize(new { type = "done" }));
        }
        catch (OperationCanceledException) { await _client.OnAgentEventAsync(JsonSerializer.Serialize(new { type = "cancelled" })); }
        catch (Exception ex) { await _client.OnAgentEventAsync(JsonSerializer.Serialize(new { type = "error", text = ex.Message })); }
    }

    private static Config LoadConfig(string root)
    {
        string[] paths = [Path.Combine(root, "config.json"), Path.Combine(root, "AgentCore.Host", "config.json"), Path.Combine(AppContext.BaseDirectory, "config.json")];
        foreach (var p in paths)
            if (File.Exists(p))
                try { return JsonSerializer.Deserialize<Config>(File.ReadAllText(p), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); } catch { }
        return new Config();
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "AgentCore.sln")) || Directory.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
        return Directory.GetCurrentDirectory();
    }
}
