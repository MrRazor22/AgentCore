using System.Text;
using System.Text.Json;
using AgentCore;
using AgentCore.Context;
using AgentCore.Context.Primitives;
using AgentCore.Layers.Context;
using AgentCore.Layers.Context.Store;
using AgentCore.Layers.LLM;
using AgentCore.Layers.Tools;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Tornado;
using AgentCore.Plugins;
using AgentCore.Tool;
using AgentCore.CLI.Tools;

namespace AgentCore.CLI;

internal static class Program
{
    private sealed record CliOptions(
        string Workspace,
        string BaseUrl,
        string Model,
        string ApiKey,
        string SessionId,
        string? Prompt,
        bool JsonMode);

    private sealed record ConfigFile(string? BaseUrl, string? Model, string? ApiKey);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = Encoding.UTF8;
        var opts = ParseArgs(args);
        var sessionsDir = Path.Combine(opts.Workspace, ".agentcore", "sessions");

        await using var plugins = new PluginManager(opts.Workspace);
        var tokenizer = new Tokenizer(charsPerToken: 3);
        var store = new FileChatStore(sessionsDir, opts.SessionId);

        var instructions = new List<IContent>
        {
            new Text($"You are AgentCore CLI operating in workspace '{opts.Workspace}'. Be concise and accurate.")
        };
        if (plugins.AvailableSkills.Count > 0)
            instructions.Add(new Text($"Available skills (use ViewSkill to load):\n{plugins.FormatSkillIndex()}"));

        var agent = new Agent(
            llm: llm => llm
                .UseTornado(opts.ApiKey, opts.Model, opts.BaseUrl)
                .UseRetry(maxRetries: 3, backoffMultiplier: 2.0)
                .UseToolCallDetection(),
            toolbox: _ => new Toolbox(parallel: true, maxConcurrency: 8, timeout: TimeSpan.FromMinutes(2))
                .AddBuiltInTools(opts.Workspace)
                .UseToolDiscovery(),
            context: _ => new ChatContext(
                    contextWindow: 128_000,
                    reserveTokens: 10_000,
                    maxSingleMessageTokens: 8_000,
                    counter: tokenizer,
                    truncator: new Truncator(tokenizer, headRatio: 0.7, notice: "\n... [truncated]"),
                    compactor: new Summarizer(new TornadoLLM(opts.ApiKey, opts.Model, opts.BaseUrl)))
                .UseSession(store, new FileWalStore(sessionsDir, opts.SessionId)),
            instructions: instructions);

        await plugins.MountAsync(agent.Toolbox);

        if (opts.JsonMode)
            return await RunJsonLoopAsync(agent, sessionsDir, store, opts.Model);

        if (!string.IsNullOrWhiteSpace(opts.Prompt))
            return await RunSinglePromptAsync(agent, opts.Prompt);

        return await RunReplAsync(agent, sessionsDir, store, opts);
    }

    private static async Task<int> RunSinglePromptAsync(IAgent agent, string prompt)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        await foreach (var evt in agent.InvokeStreamingAsync([new Text(prompt)], cts.Token))
        {
            switch (evt)
            {
                case Text t: Console.Write(t.Value); break;
                case ToolCall tc: Console.Error.WriteLine($"\n[tool] {tc.Name}({tc.Arguments})"); break;
                case ToolResult tr when tr.IsError:
                    Console.Error.WriteLine($"\n[tool_error] {string.Join(" ", tr.Contents.OfType<Text>().Select(t => t.Value))}");
                    break;
            }
        }
        Console.WriteLine();
        return 0;
    }

    private static async Task<int> RunReplAsync(IAgent agent, string sessionsDir, FileChatStore store, CliOptions opts)
    {
        Console.WriteLine($"AgentCore CLI | model={opts.Model} | session={opts.SessionId} | workspace={opts.Workspace}");
        Console.WriteLine("Commands: /exit, /session <id>, /fork <id>");

        while (true)
        {
            Console.Write("\n> ");
            var line = Console.ReadLine();
            if (line == null) break;
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed is "/exit" or "/quit") break;

            if (trimmed.StartsWith("/session ", StringComparison.OrdinalIgnoreCase))
            {
                var id = trimmed[9..].Trim();
                if (!string.IsNullOrEmpty(id))
                {
                    store = new FileChatStore(sessionsDir, id);
                    agent.Context.UseSession(store, new FileWalStore(sessionsDir, id));
                    Console.WriteLine($"Switched to session '{id}'.");
                }
                continue;
            }

            if (trimmed.StartsWith("/fork ", StringComparison.OrdinalIgnoreCase))
            {
                var id = trimmed[6..].Trim();
                if (!string.IsNullOrEmpty(id))
                {
                    store = await store.ForkAsync(id);
                    agent.Context.UseSession(store, new FileWalStore(sessionsDir, id));
                    Console.WriteLine($"Forked to session '{id}'.");
                }
                continue;
            }

            try { await RunSinglePromptAsync(agent, trimmed); }
            catch (OperationCanceledException) { Console.WriteLine("\n[cancelled]"); }
            catch (Exception ex) { Console.Error.WriteLine($"\n[error] {ex.Message}"); }
        }
        return 0;
    }

    private static async Task<int> RunJsonLoopAsync(IAgent agent, string sessionsDir, FileChatStore store, string model)
    {
        var writeLock = new SemaphoreSlim(1, 1);
        void Emit(object payload)
        {
            var json = JsonSerializer.Serialize(payload);
            writeLock.Wait();
            try { Console.Out.WriteLine(json); Console.Out.Flush(); }
            finally { writeLock.Release(); }
        }

        Emit(new { type = "ready", model });
        CancellationTokenSource? activeCts = null;

        while (await Console.In.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                string? text = root.TryGetProperty("text", out var tx) ? tx.GetString() : null;
                string? id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;

                switch (type)
                {
                    case "ping":
                        Emit(new { type = "pong" });
                        break;
                    case "cancel":
                        activeCts?.Cancel();
                        break;
                    case "switch_session" when !string.IsNullOrWhiteSpace(text):
                        store = new FileChatStore(sessionsDir, text);
                        agent.Context.UseSession(store, new FileWalStore(sessionsDir, text));
                        Emit(new { type = "session_switched", sessionId = text });
                        break;
                    case "fork_session" when !string.IsNullOrWhiteSpace(text):
                        store = await store.ForkAsync(text, upToMessageId: id);
                        agent.Context.UseSession(store, new FileWalStore(sessionsDir, text));
                        Emit(new { type = "session_forked", sessionId = text });
                        break;
                    case "prompt" when !string.IsNullOrWhiteSpace(text):
                        activeCts?.Cancel();
                        activeCts?.Dispose();
                        activeCts = new CancellationTokenSource();
                        var ct = activeCts.Token;
                        try
                        {
                            await foreach (var evt in agent.InvokeStreamingAsync([new Text(text)], ct))
                            {
                                switch (evt)
                                {
                                    case Text txt: Emit(new { type = "text", text = txt.Value }); break;
                                    case Reasoning r: Emit(new { type = "reasoning", thought = r.Thought }); break;
                                    case ToolCall tc: Emit(new { type = "tool_call", id = tc.Id, name = tc.Name, arguments = tc.Arguments }); break;
                                    case ToolResult tr:
                                        Emit(new
                                        {
                                            type = "tool_result",
                                            id = tr.ToolCallId,
                                            isError = tr.IsError,
                                            output = string.Join("\n", tr.Contents.OfType<Text>().Select(x => x.Value))
                                        });
                                        break;
                                }
                            }
                            Emit(new { type = "done" });
                        }
                        catch (OperationCanceledException) { Emit(new { type = "cancelled" }); }
                        break;
                }
            }
            catch (Exception ex) { Emit(new { type = "error", message = ex.Message }); }
        }
        return 0;
    }

    private static CliOptions ParseArgs(string[] args)
    {
        string workspace = Directory.GetCurrentDirectory();
        string? baseUrl = Environment.GetEnvironmentVariable("AGENTCORE_BASE_URL");
        string? model = Environment.GetEnvironmentVariable("AGENTCORE_MODEL");
        string? apiKey = Environment.GetEnvironmentVariable("AGENTCORE_API_KEY")
                      ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        string sessionId = Guid.NewGuid().ToString("N")[..12];
        string? prompt = null;
        bool jsonMode = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--workspace" or "-w" when i + 1 < args.Length: workspace = Path.GetFullPath(args[++i]); break;
                case "--base-url" when i + 1 < args.Length: baseUrl = args[++i]; break;
                case "--model" or "-m" when i + 1 < args.Length: model = args[++i]; break;
                case "--api-key" when i + 1 < args.Length: apiKey = args[++i]; break;
                case "--session" or "-s" when i + 1 < args.Length: sessionId = args[++i]; break;
                case "--prompt" or "-p" when i + 1 < args.Length: prompt = args[++i]; break;
                case "--json": jsonMode = true; break;
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var path in new[]
        {
            Path.Combine(workspace, "agentcore.json"),
            Path.Combine(workspace, ".agentcore", "config.json"),
            string.IsNullOrWhiteSpace(userProfile) ? "" : Path.Combine(userProfile, ".agentcore", "config.json")
        })
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            try
            {
                var cfg = JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(path), JsonOptions);
                baseUrl ??= cfg?.BaseUrl;
                model ??= cfg?.Model;
                apiKey ??= cfg?.ApiKey;
                break;
            }
            catch { }
        }

        return new CliOptions(
            Workspace: workspace,
            BaseUrl: baseUrl ?? "http://127.0.0.1:1234/v1",
            Model: model ?? "model",
            ApiKey: apiKey ?? "lmstudio",
            SessionId: sessionId,
            Prompt: prompt,
            JsonMode: jsonMode);
    }
}
