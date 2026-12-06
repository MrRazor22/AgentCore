// ============================================================================
// FILE: AgentCore.Host/Abstractions/IVsIdeRpc.cs (18 code lines, 22 total)
// ============================================================================

using System.Threading.Tasks;

namespace AgentCore.Host.Abstractions;

public interface IVsIdeRpc
{
    Task<string> ReadFileAsync(string filePath, int startLine = 1, int endLine = 0);
    Task<string> EditFileAsync(string filePath, string targetContent = "", string replacementContent = "", bool safeToAutoRun = false);
    Task<string> SearchAsync(string? path = null, string? query = null, string? include = null, bool isRegex = false, bool caseSensitive = false);
    Task<string> RunCommandAsync(string? commandLine = null, string? commandId = null, string? cwd = null, bool background = false, bool notifyOnCompletion = true, int outputCharacterCount = 20_000, bool safeToAutoRun = false);
    Task<string> TodoListAsync(string[]? todos = null);
}

public interface IAgentClientRpc : IVsIdeRpc
{
    Task OnAgentEventAsync(string jsonMessage);
}

public interface IAgentHostRpc
{
    Task PostClientMessageAsync(string jsonMessage);
}


// ============================================================================
// FILE: AgentCore.Host/App.cs (157 code lines, 174 total)
// ============================================================================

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


// ============================================================================
// FILE: AgentCore.Host/GlobalUsings.cs (2 code lines, 2 total)
// ============================================================================

global using AgentCore.Tool;
global using AgentCore.Tool.Tools;


// ============================================================================
// FILE: AgentCore.Host/Skills/Skill.cs (5 code lines, 6 total)
// ============================================================================

namespace CodeSharp.Skills;

/// <summary>
/// Represents a discovered skill with its metadata and file path.
/// </summary>
public sealed record Skill(string Name, string Description, string FilePath);


// ============================================================================
// FILE: AgentCore.Host/Skills/SkillManager.cs (173 code lines, 199 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CodeSharp.Skills;

/// <summary>
/// Discovers, parses metadata, and loads content for skills.
/// </summary>
public sealed class SkillManager
{
    private readonly Dictionary<string, Skill> _skills = new(StringComparer.OrdinalIgnoreCase);

    public SkillManager(string? workspaceRoot = null, IEnumerable<string>? additionalSearchPaths = null)
    {
        DiscoverSkills(workspaceRoot, additionalSearchPaths);
    }

    public IReadOnlyCollection<Skill> AvailableSkills => _skills.Values;

    public Skill? GetSkill(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return _skills.TryGetValue(name.Trim(), out var skill) ? skill : null;
    }

    public string LoadSkillContent(string name)
    {
        var skill = GetSkill(name);
        if (skill == null)
        {
            var available = _skills.Count > 0 ? string.Join(", ", _skills.Keys) : "(none)";
            return $"Error: Skill '{name}' not found. Available skills: {available}";
        }

        try
        {
            return File.ReadAllText(skill.FilePath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"Error reading skill '{name}': {ex.Message}";
        }
    }

    public string FormatIndex()
    {
        if (_skills.Count == 0) return "(No skills available)";

        var sb = new StringBuilder();
        foreach (var skill in _skills.Values)
        {
            sb.AppendLine($"- {skill.Name}: {skill.Description}");
        }
        return sb.ToString().TrimEnd();
    }

    private void DiscoverSkills(string? workspaceRoot, IEnumerable<string>? additionalSearchPaths)
    {
        var searchDirs = new List<string>();

        // 1. Built-in skills directory (bundled next to app executable)
        var builtinDir = Path.Combine(AppContext.BaseDirectory, "skills");
        if (Directory.Exists(builtinDir)) searchDirs.Add(builtinDir);

        // 2. Global user directory (~/.codesharp/skills)
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var globalDir = Path.Combine(userProfile, ".codesharp", "skills");
            if (Directory.Exists(globalDir)) searchDirs.Add(globalDir);
        }

        // 3. Additional fallback search paths
        if (additionalSearchPaths != null)
        {
            foreach (var path in additionalSearchPaths)
            {
                if (Directory.Exists(path)) searchDirs.Add(path);
            }
        }

        // 4. Workspace skills directory (highest priority: .codesharp/skills or .skills)
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var wsCodesharpSkills = Path.Combine(workspaceRoot, ".codesharp", "skills");
            if (Directory.Exists(wsCodesharpSkills)) searchDirs.Add(wsCodesharpSkills);

            var wsSkills = Path.Combine(workspaceRoot, ".skills");
            if (Directory.Exists(wsSkills)) searchDirs.Add(wsSkills);
        }

        foreach (var dir in searchDirs)
        {
            ScanDirectory(dir);
        }
    }

    private void ScanDirectory(string dir)
    {
        try
        {
            // Direct skill files (e.g. dir/*.md)
            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
            {
                var skill = ParseSkillFile(file);
                if (skill != null) _skills[skill.Name] = skill;
            }

            // Skill folders with SKILL.md (e.g. dir/codeagent/SKILL.md)
            foreach (var subDir in Directory.EnumerateDirectories(dir))
            {
                var skillMd = Path.Combine(subDir, "SKILL.md");
                if (File.Exists(skillMd))
                {
                    var skill = ParseSkillFile(skillMd, Path.GetFileName(subDir));
                    if (skill != null) _skills[skill.Name] = skill;
                }
            }
        }
        catch
        {
            // Ignore directory scanning errors to ensure resilient startup
        }
    }

    private static Skill? ParseSkillFile(string filePath, string? fallbackName = null)
    {
        try
        {
            var name = fallbackName ?? Path.GetFileNameWithoutExtension(filePath);
            var description = string.Empty;

            var lines = File.ReadAllLines(filePath);
            var inFrontmatter = false;

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (i == 0 && line == "---")
                {
                    inFrontmatter = true;
                    continue;
                }

                if (inFrontmatter)
                {
                    if (line == "---")
                    {
                        inFrontmatter = false;
                        continue;
                    }

                    if (line.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line["name:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(val)) name = val;
                    }
                    else if (line.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line["description:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(val)) description = val;
                    }
                }
                else
                {
                    if (string.IsNullOrEmpty(description))
                    {
                        // Use first meaningful heading or sentence if no description in frontmatter
                        if (line.StartsWith('#'))
                        {
                            var heading = line.TrimStart('#').Trim();
                            if (!string.IsNullOrEmpty(heading)) description = heading;
                        }
                        else if (!string.IsNullOrEmpty(line))
                        {
                            description = line;
                        }
                    }

                    if (!string.IsNullOrEmpty(description)) break;
                }
            }

            if (string.IsNullOrEmpty(description))
            {
                description = $"Skill for {name}";
            }

            return new Skill(name, description, Path.GetFullPath(filePath));
        }
        catch
        {
            return null;
        }
    }
}


// ============================================================================
// FILE: AgentCore.Host/Skills/SkillTool.cs (20 code lines, 24 total)
// ============================================================================

using System.ComponentModel;
using AgentCore.Tool;

namespace CodeSharp.Skills;

/// <summary>
/// Agent-facing adapter tool to view discovered skill instructions.
/// </summary>
public sealed class SkillTool
{
    private readonly SkillManager _skillManager;

    public SkillTool(SkillManager skillManager)
    {
        _skillManager = skillManager ?? throw new System.ArgumentNullException(nameof(skillManager));
    }

    [Tool("ViewSkill", "Loads and views the complete, detailed instructions for an available skill by name.")]
    public string ViewSkill(
        [Description("The exact name of the skill to view (e.g. 'codeagent').")] string skillName)
    {
        return _skillManager.LoadSkillContent(skillName);
    }
}


// ============================================================================
// FILE: AgentCore.Host/Tools/OutputHelpers.cs (39 code lines, 46 total)
// ============================================================================

namespace CodeSharp.Tools;

/// <summary>
/// Output formatting and truncation utilities for tool results.
/// </summary>
public static class OutputHelpers
{
    /// <summary>
    /// Truncates long text by keeping the beginning (head) and end (tail),
    /// which is ideal for build/test output where both configuration and errors matter.
    /// </summary>
    public static string HeadTail(string text, int maxChars = 20_000)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text;

        int half = (maxChars - 100) / 2;
        var head = text[..half];
        var tail = text[^half..];
        int truncatedCount = text.Length - (half * 2);

        return $"{head}\n\n[... {truncatedCount:N0} characters truncated ...]\n\n{tail}";
    }

    /// <summary>
    /// Formats source code lines with line numbers.
    /// </summary>
    public static string FormatWithLineNumbers(IReadOnlyList<string> lines, int startLine = 1)
    {
        if (lines.Count == 0)
            return string.Empty;

        int maxLineNumWidth = (startLine + lines.Count - 1).ToString().Length;
        var sb = new System.Text.StringBuilder();

        for (int i = 0; i < lines.Count; i++)
        {
            int lineNum = startLine + i;
            sb.Append(lineNum.ToString().PadLeft(maxLineNumWidth))
              .Append(": ")
              .AppendLine(lines[i]);
        }

        return sb.ToString().TrimEnd();
    }
}


// ============================================================================
// FILE: AgentCore.Host/Tools/ScheduleTool.cs (58 code lines, 71 total)
// ============================================================================

using System.ComponentModel;
using System.Text.Json.Nodes;
using AgentCore.Tool;

namespace CodeSharp.Tools;

/// <summary>
/// Tool for scheduling future agent wakeups and recurring cron prompts.
/// </summary>
public sealed class ScheduleTool
{
    private int _nextId = 1;
    private readonly Dictionary<int, string> _schedules = new();
    private readonly object _lock = new();

    [Tool("Schedule", "Create or cancel future agent invocation timers and schedules.")]
    public string Schedule(
        [Description("Action to perform: 'create' | 'list' | 'cancel'")] string action,
        [Description("One-shot delay in seconds (for 'create').")] int? afterSeconds = null,
        [Description("Cron expression for recurring trigger (for 'create').")] string? cron = null,
        [Description("Instruction prompt to supply on trigger (for 'create').")] string? prompt = null,
        [Description("Schedule ID to cancel (for 'cancel').")] int? scheduleId = null,
        [Description("Max runs before stopping recurring schedule.")] int? maxRuns = null)
    {
        lock (_lock)
        {
            switch (action.ToLowerInvariant())
            {
                case "create":
                    if (afterSeconds == null && string.IsNullOrWhiteSpace(cron))
                        return "Error: Either 'afterSeconds' or 'cron' must be provided when creating a schedule.";

                    if (string.IsNullOrWhiteSpace(prompt))
                        return "Error: 'prompt' instruction is required when creating a schedule.";

                    int id = _nextId++;
                    var desc = afterSeconds != null
                        ? $"One-shot in {afterSeconds}s"
                        : $"Cron '{cron}' (max runs: {maxRuns?.ToString() ?? "unlimited"})";

                    _schedules[id] = $"{desc} => Prompt: \"{prompt}\"";

                    return $"Schedule #{id} created successfully. ({desc})";

                case "cancel":
                    if (scheduleId == null)
                        return "Error: 'scheduleId' is required for cancel action.";

                    if (_schedules.Remove(scheduleId.Value))
                        return $"Schedule #{scheduleId} cancelled successfully.";

                    return $"Error: Schedule #{scheduleId} not found.";

                case "list":
                    if (_schedules.Count == 0)
                        return "No active schedules.";

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("Active Schedules:");
                    foreach (var kvp in _schedules)
                    {
                        sb.AppendLine($"  #{kvp.Key}: {kvp.Value}");
                    }
                    return sb.ToString().TrimEnd();

                default:
                    return $"Error: Unknown schedule action '{action}'. Supported: create, cancel, list.";
            }
        }
    }
}


// ============================================================================
// FILE: AgentCore.Host/Tools/WebTools.cs (140 code lines, 173 total)
// ============================================================================

using System.ComponentModel;
using System.Net;
using System.Text.RegularExpressions;
using AgentCore.Tool;

namespace CodeSharp.Tools;

/// <summary>
/// Tool for web search and URL retrieval (browser-bar model).
/// </summary>
public sealed class WebTools
{
    private readonly HttpClient _httpClient;

    public WebTools(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient();
    }

    [Tool("SearchWeb", "Search the web or directly retrieve a URL.")]
    public async Task<string> SearchWeb(
        [Description("Search query keywords OR a full URL starting with http:// or https://.")] string query,
        [Description("Restrict or prioritize search results to a specific domain (ignored if query is a URL).")] string? domain = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "Error: query cannot be empty.";

        query = query.Trim();

        // Browser-bar router check: direct URL vs search engine query
        if (Uri.TryCreate(query, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return await FetchUrlAsync(uri, ct).ConfigureAwait(false);
        }

        // Web search query execution
        return await ExecuteWebSearchAsync(query, domain, ct).ConfigureAwait(false);
    }

    private async Task<string> FetchUrlAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) CodeSharp/1.0");

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var plainText = Regex.Replace(content, "<.*?>", " ");
            plainText = WebUtility.HtmlDecode(Regex.Replace(plainText, @"\s+", " ")).Trim();

            return OutputHelpers.HeadTail(plainText, maxChars: 15_000);
        }
        catch (Exception ex)
        {
            return $"Error fetching URL '{uri}': {ex.Message}";
        }
    }

    private async Task<string> ExecuteWebSearchAsync(string query, string? domain, CancellationToken ct)
    {
        try
        {
            var searchTerms = string.IsNullOrWhiteSpace(domain) ? query : $"site:{domain} {query}";
            var searchUrl = $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(searchTerms)}";

            using var request = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) CodeSharp/1.0");

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // Robust result parsing extracting Title, URL, and Snippet
            var results = ParseDuckDuckGoResults(html);

            if (results.Count == 0)
                return $"No web search results found for '{query}'.";

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Web search results for '{query}':\n");

            for (int i = 0; i < results.Count; i++)
            {
                var item = results[i];
                sb.AppendLine($"{i + 1}. {item.Title}");
                sb.AppendLine($"   URL: {item.Url}");
                sb.AppendLine($"   Snippet: {item.Snippet}\n");
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"Error performing web search: {ex.Message}";
        }
    }

    private static List<SearchResultItem> ParseDuckDuckGoResults(string html)
    {
        var list = new List<SearchResultItem>();

        // Match result blocks containing title link and snippet
        var resultBlockMatches = Regex.Matches(html, @"<div class=""result[^""]* body"">(.*?)</div>\s*</div>", RegexOptions.Singleline);

        foreach (Match blockMatch in resultBlockMatches)
        {
            if (list.Count >= 5) break;

            var blockContent = blockMatch.Groups[1].Value;

            // Extract Title & URL
            var linkMatch = Regex.Match(blockContent, @"<a class=""result__a""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.Singleline);
            var snippetMatch = Regex.Match(blockContent, @"<a class=""result__snippet""[^>]*>(.*?)</a>", RegexOptions.Singleline);

            if (linkMatch.Success)
            {
                var rawUrl = linkMatch.Groups[1].Value;
                var rawTitle = linkMatch.Groups[2].Value;
                var rawSnippet = snippetMatch.Success ? snippetMatch.Groups[1].Value : string.Empty;

                var cleanTitle = WebUtility.HtmlDecode(Regex.Replace(rawTitle, "<.*?>", "")).Trim();
                var cleanSnippet = WebUtility.HtmlDecode(Regex.Replace(rawSnippet, "<.*?>", "")).Trim();
                var cleanUrl = ExtractRealUrl(rawUrl);

                if (!string.IsNullOrWhiteSpace(cleanTitle) && !string.IsNullOrWhiteSpace(cleanUrl))
                {
                    list.Add(new SearchResultItem(cleanTitle, cleanUrl, cleanSnippet));
                }
            }
        }

        // Fallback simple parsing if block match structure shifts
        if (list.Count == 0)
        {
            var fallbackLinkMatches = Regex.Matches(html, @"<a class=""result__a""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.Singleline);
            foreach (Match m in fallbackLinkMatches)
            {
                if (list.Count >= 5) break;
                var rawUrl = m.Groups[1].Value;
                var rawTitle = m.Groups[2].Value;
                var cleanTitle = WebUtility.HtmlDecode(Regex.Replace(rawTitle, "<.*?>", "")).Trim();
                var cleanUrl = ExtractRealUrl(rawUrl);
                if (!string.IsNullOrWhiteSpace(cleanTitle) && !string.IsNullOrWhiteSpace(cleanUrl))
                {
                    list.Add(new SearchResultItem(cleanTitle, cleanUrl, "Snippet unavailable."));
                }
            }
        }

        return list;
    }

    private static string ExtractRealUrl(string url)
    {
        url = WebUtility.HtmlDecode(url);
        // DuckDuckGo redirects links via /l/?uddg=...
        var match = Regex.Match(url, @"uddg=([^&]+)");
        if (match.Success)
        {
            return Uri.UnescapeDataString(match.Groups[1].Value);
        }
        return url;
    }

    private sealed record SearchResultItem(string Title, string Url, string Snippet);
}


// ============================================================================
// FILE: AgentCore.Host/VsStudioTools.cs (43 code lines, 49 total)
// ============================================================================

using System.ComponentModel;
using System.Threading.Tasks;
using AgentCore.Host.Abstractions;
using AgentCore.Tool.Tools;

namespace AgentCore.Host;

public sealed class VsStudioTools(IVsIdeRpc vs)
{
    [Tool("ReadFile", "Read lines from a text file within a specified line range.")]
    public Task<string> ReadFile(
        [Description("Path to file relative to workspace root.")] string filePath,
        [Description("Starting line (1-based, default 1).")] int startLine = 1,
        [Description("Ending line (inclusive, default 800 max).")] int endLine = 0) =>
        vs.ReadFileAsync(filePath, startLine, endLine);

    [Tool("EditFile", "Edit an existing file by replacing exact target text, or create a new file.")]
    public Task<string> EditFile(
        [Description("Path to file relative to workspace root.")] string filePath,
        [Description("Target text to replace. Leave empty for new file.")] string targetContent = "",
        [Description("Replacement content.")] string replacementContent = "",
        [Description("Advisory risk assessment flag.")] bool safeToAutoRun = false) =>
        vs.EditFileAsync(filePath, targetContent, replacementContent, safeToAutoRun);

    [Tool("Search", "Find files or search exact text / regex patterns within the workspace.")]
    public Task<string> Search(
        [Description("Directory or file to search relative to workspace root.")] string? path = null,
        [Description("Text or pattern to search. If omitted, lists directory tree.")] string? query = null,
        [Description("Glob pattern to filter files.")] string? include = null,
        [Description("Treat query as regular expression if true.")] bool isRegex = false,
        [Description("Case sensitive matching if true.")] bool caseSensitive = false) =>
        vs.SearchAsync(path, query, include, isRegex, caseSensitive);

    [Tool("RunCommand", "Execute PowerShell commands within the Visual Studio environment.")]
    public Task<string> RunCommand(
        [Description("PowerShell command line.")] string? commandLine = null,
        [Description("CommandId of a background process.")] string? commandId = null,
        [Description("Working directory.")] string? cwd = null,
        [Description("Run independently in background.")] bool background = false,
        [Description("Send notification on completion.")] bool notifyOnCompletion = true,
        [Description("Max output character count.")] int outputCharacterCount = 20_000,
        [Description("Advisory risk assessment flag.")] bool safeToAutoRun = false) =>
        vs.RunCommandAsync(commandLine, commandId, cwd, background, notifyOnCompletion, outputCharacterCount, safeToAutoRun);

    [Tool("TodoList", "Set or update the agent session todo list checklist.")]
    public Task<string> TodoList(
        [Description("List of task items.")] string[]? todos = null) =>
        vs.TodoListAsync(todos);
}


// ============================================================================
// FILE: AgentCore.Layers/Chat/ChatPersistenceLayer.cs (113 code lines, 123 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AgentCore.Context;
using AgentCore.Context.Primitives;
using AgentCore.Layers.Context.Store;
using AgentCore.LLM.Chat;

namespace AgentCore.Layers.Context;

public sealed class ChatPersistenceLayer(
    IChatStore store,
    IWalStore? walStore = null,
    IContext? inner = null) : ContextLayer(inner)
{
    private IChatStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private IWalStore? _walStore = walStore;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _restored;

    public void Configure(IChatStore store, IWalStore? walStore = null)
    {
        _gate.Wait();
        try
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _walStore = walStore;
            _restored = false;
            Attach(Inner is ChatContext curr
                ? new ChatContext(curr.ContextWindow, curr.ReserveTokens, curr.MaxSingleMessageTokens, curr.Compactor, curr.Counter, curr.Truncator)
                : new ChatContext());
        }
        finally
        {
            _gate.Release();
        }
    }

    public override async Task<IReadOnlyList<Message>> ReadAsync(CancellationToken ct = default)
    {
        await RestoreAsync(ct).ConfigureAwait(false);
        return await base.ReadAsync(ct).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<IMessageEvent> WriteAsync(
        IAsyncEnumerable<IMessageEvent> events,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await RestoreAsync(ct).ConfigureAwait(false);
        int initial = (await Inner.ReadAsync(ct: CancellationToken.None).ConfigureAwait(false)).Count;
        try
        {
            var source = _walStore == null ? events : LogAsync();
            async IAsyncEnumerable<IMessageEvent> LogAsync()
            {
                await foreach (var evt in events.WithCancellation(ct).ConfigureAwait(false))
                {
                    await _walStore.AppendAsync(evt, ct).ConfigureAwait(false);
                    yield return evt;
                }
            }

            await foreach (var evt in base.WriteAsync(source, ct).WithCancellation(ct).ConfigureAwait(false))
                yield return evt;
        }
        finally
        {
            try
            {
                var history = await Inner.ReadAsync(ct: CancellationToken.None).ConfigureAwait(false);
                var newMessages = history.Skip(initial).Where(m => m.Contents.Count > 0).ToList();
                if (newMessages.Count > 0)
                    await _store.AppendAsync(newMessages, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                if (_walStore != null) await _walStore.ClearAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task RestoreAsync(CancellationToken ct)
    {
        if (_restored) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_restored) return;

            if (_walStore != null)
            {
                var recovered = await _walStore.RecoverAsync(ct).ToMessagesAsync(ct: ct).ConfigureAwait(false);
                if (recovered.Count > 0) await _store.AppendAsync(recovered, ct).ConfigureAwait(false);
                await _walStore.ClearAsync(ct).ConfigureAwait(false);
            }

            if (await _store.LoadAsync(ct).ConfigureAwait(false) is { Count: > 0 } history)
            {
                foreach (var m in ExtractWorkingContext(history))
                    await Inner.WriteAsync(m, ct).ConfigureAwait(false);
            }
            _restored = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlyList<Message> ExtractWorkingContext(IReadOnlyList<Message> history)
    {
        for (int i = history.Count - 1; i >= 0; i--)
            if (history[i].Get<Summary>() != null)
            {
                var sys = history.FirstOrDefault(m => m.Role == Role.System);
                return sys != null ? [sys, .. history.Skip(i)] : [.. history.Skip(i)];
            }
        return history;
    }
}


// ============================================================================
// FILE: AgentCore.Layers/Chat/ContextLayerExtensions.cs (30 code lines, 33 total)
// ============================================================================

using AgentCore;
using AgentCore.Context;
using AgentCore.Layers;
using AgentCore.Layers.Context.Store;

namespace AgentCore.Layers.Context;

public static class ContextLayerExtensions
{
    public static IContext UseSession(
        this IContext context,
        string storageDirectory,
        string sessionId,
        bool enableWal = true)
        => context.UseSession(
            new FileChatStore(storageDirectory ?? throw new ArgumentNullException(nameof(storageDirectory)), sessionId ?? throw new ArgumentNullException(nameof(sessionId))),
            enableWal ? new FileWalStore(storageDirectory, sessionId) : null);

    public static IContext UseSession(
        this IContext context,
        IChatStore store,
        IWalStore? walStore = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(store);
        if (context.Find<ChatPersistenceLayer>() is { } existing)
        {
            existing.Configure(store, walStore);
            return context;
        }
        return context.Add(new ChatPersistenceLayer(store, walStore));
    }
}


// ============================================================================
// FILE: AgentCore.Layers/Chat/Store/ChatStore.cs (54 code lines, 60 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentCore.Context;
using AgentCore.LLM.Chat;

namespace AgentCore.Layers.Context.Store;
public interface IChatStore
{
    Task<IReadOnlyList<Message>?> LoadAsync(CancellationToken ct = default);
    Task AppendAsync(IReadOnlyList<Message> messages, CancellationToken ct = default);
}
public sealed class FileChatStore(string storageDirectory, string sessionId, JsonSerializerOptions? options = null) : IChatStore
{
    private readonly JsonSerializerOptions _options = options ?? StoreJson.Options;
    private readonly string _path = Path.Combine(
        !string.IsNullOrWhiteSpace(storageDirectory) ? storageDirectory : throw new ArgumentException("Storage directory cannot be null or whitespace.", nameof(storageDirectory)),
        $"{string.Join("_", (string.IsNullOrWhiteSpace(sessionId) ? throw new ArgumentException("Session ID cannot be null or whitespace.", nameof(sessionId)) : sessionId).Split(Path.GetInvalidFileNameChars()))}.jsonl");

    public async Task<IReadOnlyList<Message>?> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path)) return null;

        var lines = await File.ReadAllLinesAsync(_path, ct).ConfigureAwait(false);
        var messages = new List<Message>(lines.Length);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (JsonSerializer.Deserialize<Message>(line, _options) is { } m)
                messages.Add(m);
        }
        return messages;
    }

    public Task AppendAsync(IReadOnlyList<Message> messages, CancellationToken ct = default)
    {
        if (messages.Count == 0) return Task.CompletedTask;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var lines = messages.Select(m => JsonSerializer.Serialize(m, _options));
        return File.AppendAllLinesAsync(_path, lines, ct);
    }

    public async Task<FileChatStore> ForkAsync(
        string targetSessionId,
        string? upToMessageId = null,
        CancellationToken ct = default)
    {
        var history = await LoadAsync(ct).ConfigureAwait(false);
        var snapshot = history?.Snapshot(upToMessageId);
        var targetStore = new FileChatStore(storageDirectory, targetSessionId, _options);
        if (snapshot is { Count: > 0 })
            await targetStore.AppendAsync(snapshot, ct).ConfigureAwait(false);
        return targetStore;
    }
}



// ============================================================================
// FILE: AgentCore.Layers/Chat/Store/StoreJson.cs (33 code lines, 40 total)
// ============================================================================

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AgentCore;
using AgentCore.LLM.Chat;

namespace AgentCore.Layers.Context.Store;

public static class StoreJson
{
    private static readonly Assembly[] Assemblies = [typeof(Agent).Assembly, typeof(StoreJson).Assembly];

    public static readonly JsonSerializerOptions Options = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { ConfigurePolymorphism }
        }
    };

    private static void ConfigurePolymorphism(JsonTypeInfo ti)
    {
        if (!ti.Type.IsInterface || (!typeof(IMessageEvent).IsAssignableFrom(ti.Type) &&
                                     !typeof(IContentEvent).IsAssignableFrom(ti.Type) &&
                                     !typeof(IContent).IsAssignableFrom(ti.Type) &&
                                     !typeof(IMetadata).IsAssignableFrom(ti.Type)))
            return;

        var poly = new JsonPolymorphismOptions { TypeDiscriminatorPropertyName = "$type" };
        var derived = Assemblies.SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && !t.IsInterface && ti.Type.IsAssignableFrom(t));

        foreach (var t in derived)
            poly.DerivedTypes.Add(new JsonDerivedType(t, t.Name));

        ti.PolymorphismOptions = poly;
    }
}


// ============================================================================
// FILE: AgentCore.Layers/Chat/Store/WalStore.cs (48 code lines, 52 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgentCore.Layers.Context.Store;
public interface IWalStore
{
    Task AppendAsync(IMessageEvent evt, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
    IAsyncEnumerable<IMessageEvent> RecoverAsync(CancellationToken ct = default);
}
public sealed class FileWalStore(string storageDirectory, string sessionId, JsonSerializerOptions? options = null) : IWalStore
{
    private readonly JsonSerializerOptions _options = options ?? StoreJson.Options;
    private readonly string _path = Path.Combine(
        !string.IsNullOrWhiteSpace(storageDirectory) ? storageDirectory : throw new ArgumentException("Storage directory cannot be null or whitespace.", nameof(storageDirectory)),
        $"{string.Join("_", (string.IsNullOrWhiteSpace(sessionId) ? throw new ArgumentException("Session ID cannot be null or whitespace.", nameof(sessionId)) : sessionId).Split(Path.GetInvalidFileNameChars()))}.wal");
    private StreamWriter? _writer;

    public async Task AppendAsync(IMessageEvent evt, CancellationToken ct = default)
    {
        if (_writer == null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            _writer = new StreamWriter(_path, append: true) { AutoFlush = true };
        }
        await _writer.WriteLineAsync(JsonSerializer.Serialize(evt, _options).AsMemory(), ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default)
    {
        _writer?.Dispose();
        _writer = null;
        try { File.Delete(_path); } catch { }
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<IMessageEvent> RecoverAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!File.Exists(_path)) yield break;
        using var reader = new StreamReader(_path);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line) && JsonSerializer.Deserialize<IMessageEvent>(line, _options) is { } evt)
                yield return evt;
        }
    }
}


// ============================================================================
// FILE: AgentCore.Layers/LayerMutationExtensions.cs (72 code lines, 81 total)
// ============================================================================

using AgentCore.Context;
using AgentCore.LLM;
using AgentCore.Tool;

namespace AgentCore.Layers;

public static class LayerMutationExtensions
{
    public static ILLM AddBefore<TTarget>(this ILLM pipeline, ILLM layer) where TTarget : class => AddBeforeCore<ILLM, TTarget>(pipeline, layer);
    public static IToolbox AddBefore<TTarget>(this IToolbox pipeline, IToolbox layer) where TTarget : class => AddBeforeCore<IToolbox, TTarget>(pipeline, layer);
    public static IContext AddBefore<TTarget>(this IContext pipeline, IContext layer) where TTarget : class => AddBeforeCore<IContext, TTarget>(pipeline, layer);

    public static ILLM AddAfter<TTarget>(this ILLM pipeline, ILLM layer) where TTarget : class => AddAfterCore<ILLM, TTarget>(pipeline, layer);
    public static IToolbox AddAfter<TTarget>(this IToolbox pipeline, IToolbox layer) where TTarget : class => AddAfterCore<IToolbox, TTarget>(pipeline, layer);
    public static IContext AddAfter<TTarget>(this IContext pipeline, IContext layer) where TTarget : class => AddAfterCore<IContext, TTarget>(pipeline, layer);

    public static ILLM Replace<TTarget>(this ILLM pipeline, ILLM replacement) where TTarget : class => ReplaceCore<ILLM, TTarget>(pipeline, replacement);
    public static IToolbox Replace<TTarget>(this IToolbox pipeline, IToolbox replacement) where TTarget : class => ReplaceCore<IToolbox, TTarget>(pipeline, replacement);
    public static IContext Replace<TTarget>(this IContext pipeline, IContext replacement) where TTarget : class => ReplaceCore<IContext, TTarget>(pipeline, replacement);

    public static ILLM Remove<TTarget>(this ILLM pipeline) where TTarget : class => RemoveCore<ILLM, TTarget>(pipeline);
    public static IToolbox Remove<TTarget>(this IToolbox pipeline) where TTarget : class => RemoveCore<IToolbox, TTarget>(pipeline);
    public static IContext Remove<TTarget>(this IContext pipeline) where TTarget : class => RemoveCore<IContext, TTarget>(pipeline);

    private static T AddBeforeCore<T, TTarget>(T pipeline, T layer) where T : class where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(layer);
        if (pipeline is TTarget) { if (layer is ILayer<T> l) l.Attach(pipeline); return layer; }
        if (pipeline is ILayer<T> head) head.Attach(AddBeforeCore<T, TTarget>(head.Inner, layer));
        return pipeline;
    }

    private static T AddAfterCore<T, TTarget>(T pipeline, T layer) where T : class where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(layer);
        for (var curr = pipeline; curr != null; curr = curr is ILayer<T> l ? l.Inner : null)
        {
            if (curr is TTarget && curr is ILayer<T> match && layer is ILayer<T> next)
            {
                next.Attach(match.Inner);
                match.Attach(layer);
                break;
            }
        }
        return pipeline;
    }

    private static T ReplaceCore<T, TTarget>(T pipeline, T replacement) where T : class where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(replacement);
        if (pipeline is TTarget && pipeline is ILayer<T> self && replacement is ILayer<T> head)
        {
            head.Attach(self.Inner);
            return replacement;
        }
        for (var curr = pipeline; curr != null; curr = curr is ILayer<T> l ? l.Inner : null)
        {
            if (curr is ILayer<T> parent && parent.Inner is TTarget && parent.Inner is ILayer<T> target && replacement is ILayer<T> next)
            {
                next.Attach(target.Inner);
                parent.Attach(replacement);
                break;
            }
        }
        return pipeline;
    }

    private static T RemoveCore<T, TTarget>(T pipeline) where T : class where TTarget : class
    {
        if (pipeline is TTarget && pipeline is ILayer<T> self) return RemoveCore<T, TTarget>(self.Inner);
        if (pipeline is ILayer<T> head)
        {
            var newInner = RemoveCore<T, TTarget>(head.Inner);
            if (!ReferenceEquals(newInner, head.Inner)) head.Attach(newInner);
        }
        return pipeline;
    }
}


// ============================================================================
// FILE: AgentCore.Layers/LLM/InputGuardrailLayer.cs (32 code lines, 37 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;
using System.Runtime.CompilerServices;

namespace AgentCore.Layers.LLM;

public delegate ValueTask<IReadOnlyList<IContent>?> InputGuardrail(
    IReadOnlyList<Message> messages,
    CancellationToken ct);

public sealed class InputGuardrailLayer(InputGuardrail guardrail, ILLM? inner = null) : LLMLayer(inner)
{
    public InputGuardrail Guardrail { get; set; } = guardrail ?? throw new ArgumentNullException(nameof(guardrail));

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var violation = await Guardrail(messages, ct).ConfigureAwait(false);
        if (violation is { Count: > 0 })
        {
            var id = Guid.NewGuid().ToString("N");
            yield return new MessageStart(Role.Assistant, Id: id);
            foreach (var content in violation)
                yield return new MessageDelta(id, Content: content);
            yield return new MessageEnd(Id: id);
            yield break;
        }

        await foreach (var evt in base.GenerateAsync(messages, tools, responseSchema, ct).WithCancellation(ct).ConfigureAwait(false))
            yield return evt;
    }
}


// ============================================================================
// FILE: AgentCore.Layers/LLM/LLMLayerExtensions.cs (76 code lines, 84 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;

namespace AgentCore.Layers.LLM;

public static class LLMLayerExtensions
{
    public static ILLM UseRetry(
        this ILLM llm,
        int maxRetries = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        bool useJitter = true,
        Func<Exception, int, bool>? shouldRetry = null,
        Action<Exception, int, TimeSpan>? onRetry = null)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (llm.Find<RetryLayer>() is { } existing)
        {
            existing.Configure(maxRetries, initialDelay, maxDelay, backoffMultiplier, useJitter, shouldRetry, onRetry);
            return llm;
        }
        return llm.Add(new RetryLayer(
            llm,
            maxRetries,
            initialDelay,
            maxDelay,
            backoffMultiplier,
            useJitter,
            shouldRetry,
            onRetry));
    }

    public static ILLM UseToolCallDetection(this ILLM llm, bool stopAfterFirstToolCall = false)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (llm.Find<ToolCallDetectionLayer>() is { } existing)
        {
            existing.StopAfterFirstToolCall = stopAfterFirstToolCall;
            return llm;
        }
        return llm.Add(new ToolCallDetectionLayer(stopAfterFirstToolCall, llm));
    }

    public static ILLM UseInputGuardrail(this ILLM llm, InputGuardrail guardrail)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(guardrail);
        if (llm.Find<InputGuardrailLayer>() is { } existing)
        {
            existing.Guardrail = guardrail;
            return llm;
        }
        return llm.Add(new InputGuardrailLayer(guardrail, llm));
    }

    public static ILLM UseRateLimit(
        this ILLM llm,
        IRateLimitPolicy policy,
        TimeSpan maxWait = default)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(policy);
        if (llm.Find<RateLimitLayer>() is { } existing)
        {
            existing.Policy = policy;
            existing.MaxWait = maxWait;
            return llm;
        }
        return llm.Add(new RateLimitLayer(policy, maxWait, llm));
    }

    public static ILLM UseRateLimit(
        this ILLM llm,
        double capacity,
        double refillPerSecond,
        TimeSpan maxWait = default)
    {
        return llm.UseRateLimit(new TokenBucket(capacity, refillPerSecond), maxWait);
    }
}




// ============================================================================
// FILE: AgentCore.Layers/LLM/RateLimitLayer.cs (68 code lines, 80 total)
// ============================================================================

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


// ============================================================================
// FILE: AgentCore.Layers/LLM/RetryLayer.cs (127 code lines, 147 total)
// ============================================================================

using System.Runtime.CompilerServices;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.Layers.LLM;

public sealed class RetryLayer : LLMLayer
{
    private int _maxRetries;
    private TimeSpan _initialDelay;
    private TimeSpan _maxDelay;
    private double _backoffMultiplier;
    private bool _useJitter;
    private Func<Exception, int, bool>? _shouldRetry;
    private Action<Exception, int, TimeSpan>? _onRetry;

    public RetryLayer(
        ILLM inner,
        int maxRetries = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        bool useJitter = true,
        Func<Exception, int, bool>? shouldRetry = null,
        Action<Exception, int, TimeSpan>? onRetry = null) : base(inner)
    {
        Configure(maxRetries, initialDelay, maxDelay, backoffMultiplier, useJitter, shouldRetry, onRetry);
    }

    public void Configure(
        int maxRetries = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        bool useJitter = true,
        Func<Exception, int, bool>? shouldRetry = null,
        Action<Exception, int, TimeSpan>? onRetry = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        ArgumentOutOfRangeException.ThrowIfLessThan(backoffMultiplier, 1.0);
        if (double.IsNaN(backoffMultiplier) || double.IsInfinity(backoffMultiplier))
            throw new ArgumentOutOfRangeException(nameof(backoffMultiplier));

        _maxRetries = maxRetries;
        _initialDelay = initialDelay ?? TimeSpan.FromSeconds(1);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(30);
        if (_initialDelay < TimeSpan.Zero || _maxDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException();

        _backoffMultiplier = backoffMultiplier;
        _useJitter = useJitter;
        _shouldRetry = shouldRetry;
        _onRetry = onRetry;
    }


    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var attempt = 1;
        while (true)
        {
            var yielded = false;
            IAsyncEnumerator<IMessageEvent>? enumerator = null;

            try
            {
                enumerator = Inner.GenerateAsync(messages, tools, responseSchema, ct)
                                  .GetAsyncEnumerator(ct);

                while (true)
                {
                    bool hasNext;
                    IMessageEvent? item = null;

                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        if (hasNext)
                        {
                            item = enumerator.Current;
                        }
                    }
                    catch (Exception ex) when (
                        !yielded &&
                        attempt <= _maxRetries &&
                        (_shouldRetry?.Invoke(ex, attempt) ?? IsTransient(ex)))
                    {
                        var delay = GetDelay(attempt);
                        _onRetry?.Invoke(ex, attempt, delay);
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                        attempt++;
                        break;
                    }

                    if (!hasNext)
                    {
                        yield break;
                    }

                    yielded = true;
                    yield return item!;
                }
            }
            finally
            {
                if (enumerator != null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    public static bool IsTransient(Exception exception)
    {
        if (exception is TimeoutException or IOException)
            return true;

        if (exception is HttpRequestException http)
        {
            var status = (int?)http.StatusCode;
            return status is null or 408 or 429 or >= 500;
        }

        return false;
    }

    private TimeSpan GetDelay(int attempt)
    {
        var exponential = _initialDelay.TotalMilliseconds *
                          Math.Pow(_backoffMultiplier, attempt - 1);

        var delay = Math.Min(exponential, _maxDelay.TotalMilliseconds);

        if (_useJitter)
        {
            delay *= 0.5 + Random.Shared.NextDouble() * 0.5;
        }

        return TimeSpan.FromMilliseconds(delay);
    }
}


// ============================================================================
// FILE: AgentCore.Layers/LLM/ToolCallDetectionLayer.cs (175 code lines, 201 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;
using AgentCore.Tool.Tools;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentCore.Layers.LLM;
 
public sealed class ToolCallDetectionLayer(bool stopAfterFirstToolCall = false, ILLM? inner = null) : LLMLayer(inner)
{
    public bool StopAfterFirstToolCall { get; set; } = stopAfterFirstToolCall; 
    private static readonly Regex TagPattern = new(
        @"[\[\(<](?<tag>[^\]\)>]*?tool[^\]\)>]*?)[\]\)>]\s*(?<content>[\s\S]*?)\s*[\[\(<]/\k<tag>[\]\)>]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex MarkdownPattern = new(
        @"```json\s*(?<json>\{[\s\S]*?\})\s*```",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex XmlFuncPattern = new(
        @"(?i)<function\s*(?:=|\bname\s*=)\s*""?(?<name>[a-zA-Z0-9_\-]+)""?\s*>", RegexOptions.Compiled);

    private static readonly Regex XmlParamPattern = new(
        @"<parameter\s*=\s*""?(?<name>[a-zA-Z0-9_\-]+)""?\s*>(?<val>[\s\S]*?)</parameter>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public override IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        CancellationToken ct = default)
    {
        var toolNames = tools?.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        return toolNames.Count == 0
            ? Inner.GenerateAsync(messages, tools, responseSchema, ct)
            : ProcessStreamAsync(Inner.GenerateAsync(messages, tools, responseSchema, ct), toolNames, ct);
    }

    private async IAsyncEnumerable<IMessageEvent> ProcessStreamAsync(
        IAsyncEnumerable<IMessageEvent> innerStream,
        HashSet<string> toolNames,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var buffers = new Dictionary<int, StringBuilder>();
        int eventIndex = 0;

        await foreach (var evt in innerStream.WithCancellation(ct).ConfigureAwait(false))
        {
            switch (evt)
            {
                case MessageDelta { Content: TextStart s }:
                    buffers[s.Index] = new();
                    eventIndex = Math.Max(eventIndex, s.Index + 1);
                    break;

                case MessageDelta { Content: TextDelta d }:
                    if (!buffers.TryGetValue(d.Index, out var tb)) buffers[d.Index] = tb = new();
                    tb.Append(d.Text);
                    break;

                case MessageDelta { Content: TextEnd te } when buffers.Remove(te.Index, out var sb):
                    foreach (var parsedEvt in EmitParsedText(sb.ToString()))
                    {
                        yield return parsedEvt;
                        if (parsedEvt is MessageDelta { Content: ToolCallEnd } && StopAfterFirstToolCall) yield break;
                    }
                    break;

                case MessageEnd:
                    foreach (var (_, sb) in buffers)
                    {
                        foreach (var parsedEvt in EmitParsedText(sb.ToString()))
                        {
                            yield return parsedEvt;
                            if (parsedEvt is MessageDelta { Content: ToolCallEnd } && StopAfterFirstToolCall) yield break;
                        }
                    }
                    buffers.Clear();
                    yield return evt;
                    break;

                default:
                    yield return evt;
                    if (evt is MessageDelta { Content: ToolCallEnd } && StopAfterFirstToolCall) yield break;
                    break;
            }
        }

        IEnumerable<IMessageEvent> EmitParsedText(string text)
        {
            int lastIndex = 0;
            while (lastIndex < text.Length)
            {
                var match = FindToolCall(text, lastIndex, toolNames);
                if (match == null)
                {
                    var remaining = text[lastIndex..];
                    if (!string.IsNullOrEmpty(remaining))
                    {
                        int idx = eventIndex++;
                        yield return new MessageDelta(Content: new TextStart(idx));
                        yield return new MessageDelta(Content: new TextDelta(idx, remaining));
                        yield return new MessageDelta(Content: new TextEnd(idx));
                    }
                    break;
                }

                if (match.Index > lastIndex)
                {
                    var leading = text[lastIndex..match.Index];
                    if (!string.IsNullOrEmpty(leading))
                    {
                        int idx = eventIndex++;
                        yield return new MessageDelta(Content: new TextStart(idx));
                        yield return new MessageDelta(Content: new TextDelta(idx, leading));
                        yield return new MessageDelta(Content: new TextEnd(idx));
                    }
                }

                int tcIdx = eventIndex++;
                yield return new MessageDelta(Content: new ToolCallStart(tcIdx, match.Call.Id, match.Call.Name));
                yield return new MessageDelta(Content: new ToolCallDelta(tcIdx, string.IsNullOrWhiteSpace(match.Call.Arguments) ? "{}" : match.Call.Arguments));
                yield return new MessageDelta(Content: new ToolCallEnd(tcIdx));

                lastIndex = match.Index + match.Length;
            }
        }
    }

    private record ToolMatch(ToolCall Call, int Index, int Length);

    private static ToolMatch? FindToolCall(string text, int startIndex, HashSet<string> toolNames)
    {
        // 1. Tag wrapper (<tool_call>...</tool_call>)
        var tag = TagPattern.Match(text, startIndex);
        if (tag.Success && ExtractTag(tag.Groups["content"].Value, toolNames) is { } tc1)
            return new(tc1, tag.Index, tag.Length);

        // 2. Markdown codeblock (```json { ... } ```)
        var md = MarkdownPattern.Match(text, startIndex);
        if (md.Success && ExtractJson(md.Groups["json"].Value, toolNames) is { } tc2)
            return new(tc2, md.Index, md.Length);

        // 3. Raw JSON ({ "name": "...", "arguments": { ... } })
        return ExtractRawJson(text, startIndex, toolNames);
    }

    private static ToolMatch? ExtractRawJson(string text, int startIndex, HashSet<string> toolNames)
    {
        int first = text.IndexOf('{', startIndex);
        if (first < 0) return null;

        int depth = 0;
        bool inStr = false, esc = false;
        for (int i = first; i < text.Length; i++)
        {
            char c = text[i];
            if (esc) { esc = false; continue; }
            if (inStr && c == '\\') { esc = true; continue; }
            if (c == '"') { inStr = !inStr; continue; }
            if (!inStr)
            {
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0)
                    return ExtractJson(text[first..(i + 1)], toolNames) is { } tc ? new(tc, first, i - first + 1) : null;
            }
        }
        return null;
    }

    private static ToolCall? ExtractTag(string content, HashSet<string> names) =>
        ExtractJson(content, names) ?? ExtractXml(content, names);

    private static ToolCall? ExtractJson(string jsonStr, HashSet<string> names)
    {
        try
        {
            if (JsonNode.Parse(jsonStr) is JsonObject obj && (obj["name"] ?? obj["tool"])?.ToString() is { } name && names.Contains(name))
                return new ToolCall(Guid.NewGuid().ToString("N"), name, (obj["arguments"] ?? obj["parameters"])?.ToJsonString() ?? "{}");
        }
        catch { }
        return null;
    }

    private static ToolCall? ExtractXml(string content, HashSet<string> names)
    {
        if (XmlFuncPattern.Match(content) is not { Success: true } m || !names.Contains(m.Groups["name"].Value)) return null;

        var args = new JsonObject();
        foreach (Match p in XmlParamPattern.Matches(content))
        {
            var val = p.Groups["val"].Value.Trim();
            try { args[p.Groups["name"].Value] = JsonNode.Parse(val)?.DeepClone(); }
            catch { args[p.Groups["name"].Value] = val; }
        }
        return new ToolCall(Guid.NewGuid().ToString("N"), m.Groups["name"].Value, args.ToJsonString());
    }
}


// ============================================================================
// FILE: AgentCore.Layers/Tool/ToolApprovalLayer.cs (44 code lines, 53 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;
using System.Runtime.CompilerServices;

namespace AgentCore.Tool;

public delegate Task<IReadOnlyList<IContent>?> ToolApprover(ToolCall call, CancellationToken ct);

public sealed class ToolApprovalLayer(ToolApprover approver, IToolbox? inner = null) : ToolboxLayer(inner)
{
    public ToolApprover Approver { get; set; } = approver ?? throw new ArgumentNullException(nameof(approver));

    public ToolApprovalLayer(Func<ToolCall, CancellationToken, Task<IContent?>> evaluator, IToolbox? inner = null)
        : this(async (call, ct) => (await evaluator(call, ct).ConfigureAwait(false)) is { } c ? [c] : null, inner) { }

    public ToolApprovalLayer(Func<ToolCall, CancellationToken, Task<bool>> prompt, IToolbox? inner = null)
        : this(async (call, ct) => await prompt(call, ct).ConfigureAwait(false) ? null : [new Text($"Execution of tool '{call.Name}' was rejected by the user.")], inner) { }

    public void Configure(ToolApprover approver) => Approver = approver ?? throw new ArgumentNullException(nameof(approver));
    public void Configure(Func<ToolCall, CancellationToken, Task<IContent?>> evaluator) => Approver = async (call, ct) => (await evaluator(call, ct).ConfigureAwait(false)) is { } c ? [c] : null;
    public void Configure(Func<ToolCall, CancellationToken, Task<bool>> prompt) => Approver = async (call, ct) => await prompt(call, ct).ConfigureAwait(false) ? null : [new Text($"Execution of tool '{call.Name}' was rejected by the user.")];

    public override async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var allowedCalls = new List<ToolCall>();

        foreach (var call in calls)
        {
            var denial = await Approver(call, ct).ConfigureAwait(false);
            if (denial is { Count: > 0 })
            {
                yield return new MessageStart(Role.Tool, Id: call.Id);
                var contents = denial.Select(item => item is IToolResultContent trc ? trc : new Text(item.ToString() ?? string.Empty)).ToList();
                yield return new MessageDelta(call.Id, Content: new ToolResult(call.Id, contents, isError: true));
                yield return new MessageEnd(Id: call.Id);
            }
            else
            {
                allowedCalls.Add(call);
            }
        }

        if (allowedCalls.Count > 0)
        {
            await foreach (var evt in base.ExecuteAsync(allowedCalls, ct).ConfigureAwait(false))
            {
                yield return evt;
            }
        }
    }
}


// ============================================================================
// FILE: AgentCore.Layers/Tool/ToolDiscoveryLayer.cs (98 code lines, 113 total)
// ============================================================================

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.Layers.Tools;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class Discoverable(string? domain = null) : Attribute, IMetadata
{
    public string? Domain { get; } = domain;
}

public sealed class ToolDiscoveryTool : ITool
{
    private readonly ConcurrentDictionary<string, byte> _active = new(StringComparer.OrdinalIgnoreCase);

    public Func<IReadOnlyList<ToolDefinition>>? CatalogProvider { get; set; }

    public ToolDefinition Definition { get; } = new(
        "search_tools",
        "Searches available tools in catalog by keyword or domain to activate them into context.",
        new JsonSchemaBuilder()
            .Type<object>()
            .AddProperty("query", new JsonSchemaBuilder().Type<string>().Description("Search keyword or domain").Build(), required: true)
            .Build());

    public bool IsActive(ToolDefinition tool) =>
        tool.Metadata.Get<Discoverable>() == null || _active.ContainsKey(tool.Name);

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        JsonObject arguments,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        var query = arguments["query"]?.ToString();
        if (string.IsNullOrWhiteSpace(query))
        {
            yield return new Text("Please provide a search query.");
            yield break;
        }

        var catalog = CatalogProvider?.Invoke() ?? [];
        var matches = catalog
            .Where(t => !IsActive(t) && (
                t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (t.Metadata.Get<Discoverable>()?.Domain is { Length: > 0 } d &&
                 d.Contains(query, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        if (matches.Count == 0)
        {
            yield return new Text($"No tools found matching '{query}'.");
            yield break;
        }

        foreach (var m in matches) _active.TryAdd(m.Name, 0);

        yield return new Text($"Activated {matches.Count} tool(s):\n" +
            string.Join("\n", matches.Select(m => $"- {m.Name}: {m.Description}")));
    }
}

public sealed class ToolDiscoveryLayer(ToolDiscoveryTool tool, IToolbox? inner = null) : ToolboxLayer(inner)
{
    public ToolDiscoveryTool Tool { get; private set; } = tool ?? throw new ArgumentNullException(nameof(tool));
    public void Configure(ToolDiscoveryTool tool) => Tool = tool ?? throw new ArgumentNullException(nameof(tool));

    public override async ValueTask<IReadOnlyList<ITool>> GetToolsAsync(CancellationToken ct = default)
    {
        var innerTools = Inner != null ? await Inner.GetToolsAsync(ct).ConfigureAwait(false) : [];
        Tool.CatalogProvider = () => innerTools.Select(t => t.Definition).ToArray();
        return [.. innerTools.Where(t => Tool.IsActive(t.Definition)), Tool];
    }

    public override async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var innerCalls = new List<ToolCall>();
        foreach (var call in calls)
        {
            if (string.Equals(call.Name, Tool.Definition.Name, StringComparison.OrdinalIgnoreCase))
            {
                var (args, _) = call.ParseArguments();
                yield return new MessageStart(Role.Tool, Id: call.Id);
                var contents = new List<IToolResultContent>();
                await foreach (var evt in Tool.InvokeStreamingAsync(args ?? [], ct).ConfigureAwait(false))
                {
                    if (evt is IToolResultContent trc) contents.Add(trc);
                    else if (evt is Text t) contents.Add(t);
                }
                yield return new MessageDelta(call.Id, Content: new ToolResult(call.Id, contents));
                yield return new MessageEnd(Id: call.Id);
            }
            else
            {
                innerCalls.Add(call);
            }
        }

        if (innerCalls.Count > 0)
        {
            await foreach (var evt in base.ExecuteAsync(innerCalls, ct).ConfigureAwait(false))
            {
                yield return evt;
            }
        }
    }
}


// ============================================================================
// FILE: AgentCore.Layers/Tool/ToolingLayerExtensions.cs (39 code lines, 43 total)
// ============================================================================

using AgentCore.Layers;
using AgentCore.LLM.Chat;
using AgentCore.Tool;

namespace AgentCore.Layers.Tools;

public static class ToolingLayerExtensions
{
    public static IToolbox UseApproval(this IToolbox tooling, ToolApprover approver)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentNullException.ThrowIfNull(approver);
        if (tooling.Find<ToolApprovalLayer>() is { } existing)
        {
            existing.Configure(approver);
            return tooling;
        }
        return tooling.Add(new ToolApprovalLayer(approver));
    }

    public static IToolbox UseApproval(this IToolbox tooling, Func<ToolCall, CancellationToken, Task<bool>> prompt)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentNullException.ThrowIfNull(prompt);
        if (tooling.Find<ToolApprovalLayer>() is { } existing)
        {
            existing.Configure(prompt);
            return tooling;
        }
        return tooling.Add(new ToolApprovalLayer(prompt));
    }

    public static IToolbox UseToolDiscovery(this IToolbox tooling, ToolDiscoveryTool? tool = null)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        if (tooling.Find<ToolDiscoveryLayer>() is { } existing)
        {
            if (tool != null) existing.Configure(tool);
            return tooling;
        }
        return tooling.Add(new ToolDiscoveryLayer(tool ?? new ToolDiscoveryTool()));
    }
}


// ============================================================================
// FILE: AgentCore.LLM.Tornado/TornadoAdapterExtensions.cs (124 code lines, 141 total)
// ============================================================================

using AgentCore;
using LlmTornado.Chat.Models;
using AgentCore.LLM.Chat;
using AgentCore.Tool;
using LlmTornado.Chat;
using LlmTornado.ChatFunctions;
using LlmTornado.Code;
using LlmTornado.Common;
using LlmTornado.Images;
using ToolCall = AgentCore.LLM.Chat.ToolCall;

namespace AgentCore.LLM.Tornado;

public static class TornadoAdapterExtensions
{
    public static ChatMessageRoles ToTornadoRole(this Role role) => role switch
    {
        Role.System => ChatMessageRoles.System,
        Role.User => ChatMessageRoles.User,
        Role.Assistant => ChatMessageRoles.Assistant,
        Role.Tool => ChatMessageRoles.Tool,
        _ => throw new ArgumentOutOfRangeException(nameof(role), $"Unsupported role: {role}")
    };

    public static ChatMessage ToTornadoMessage(this Message message)
    {
        var role = message.Role.ToTornadoRole();
        var tornadoMsg = new ChatMessage(role);

        if (message.Role == Role.Tool)
            tornadoMsg.ToolCallId = message.Contents.OfType<ToolResult>().FirstOrDefault()?.ToolCallId ?? message.Id;

        var textParts = new List<string>();
        List<ChatMessagePart>? parts = null;
        List<LlmTornado.ChatFunctions.ToolCall>? toolCalls = null;

        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case Text text: textParts.Add(text.Value); break;
                case ToolResult tr: textParts.AddRange(tr.Contents.OfType<Text>().Select(t => t.Value)); break;

                case Reasoning reasoning:
                    tornadoMsg.Reasoning = reasoning.Thought;
                    break;

                case Image img:
                    parts ??= [];
                    if (img.Uri != null)
                        parts.Add(new ChatMessagePart(img.Uri));
                    else if (img.Data != null)
                        parts.Add(new ChatMessagePart(Convert.ToBase64String(img.Data.Value.ToArray()), ImageDetail.Auto, img.MediaType));
                    break;

                case Audio audio:
                    parts ??= [];
                    var audioFormat = audio.MediaType.Contains("mp3", StringComparison.OrdinalIgnoreCase) ? ChatAudioFormats.Mp3 : ChatAudioFormats.Wav;
                    if (audio.Data != null)
                        parts.Add(new ChatMessagePart(audio.Data.Value.ToArray(), audioFormat));
                    else if (audio.Uri != null)
                        parts.Add(new ChatMessagePart(new ChatMessagePartFileLinkData(audio.Uri.AbsoluteUri, audio.MediaType)));
                    break;

                case Video video:
                    parts ??= [];
                    if (video.Uri != null)
                        parts.Add(new ChatMessagePart(new ChatMessagePartFileLinkData(video.Uri.AbsoluteUri, video.MediaType)));
                    break;

                case ToolCall tc:
                    toolCalls ??= [];
                    var argsStr = string.IsNullOrWhiteSpace(tc.Arguments) ? "{}" : tc.Arguments;
                    toolCalls.Add(new LlmTornado.ChatFunctions.ToolCall
                    {
                        Id = tc.Id,
                        FunctionCall = new FunctionCall
                        {
                            Name = tc.Name,
                            Arguments = argsStr
                        }
                    });
                    break;
            }
        }

        if (parts is { Count: > 0 })
        {
            if (textParts.Count > 0)
                parts.Insert(0, new ChatMessagePart(string.Join("\n", textParts)));
            tornadoMsg.Parts = parts;
        }
        else if (textParts.Count > 0)
        {
            tornadoMsg.Content = string.Join("\n", textParts);
        }

        if (toolCalls is { Count: > 0 })
        {
            tornadoMsg.ToolCalls = toolCalls;
        }

        return tornadoMsg;
    }

    public static LlmTornado.Common.Tool ToTornadoTool(this ToolDefinition tool)
    {
        var jsonElem = tool.ParametersSchema.ToJsonElement();
        var fn = new ToolFunction(tool.Name, tool.Description, jsonElem);
        return new LlmTornado.Common.Tool(fn);
    }

    public static ILLM UseTornado(
        this ILLM llm, string apiKey,
        string model, string? baseUrl = null,
        LLmProviders provider = LLmProviders.Custom)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (llm.Find<TornadoLLM>() is { } existing)
        {
            existing.Model = new ChatModel(model, provider);
            return llm;
        }
        return llm.Add(new TornadoLLM(apiKey, model, baseUrl, provider));
    }

    public static ILLM UseTornado(
        this ILLM llm,
        string model,
        LLmProviders? provider = null)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (llm.Find<TornadoLLM>() is { } existing)
        {
            existing.Model = new ChatModel(model, provider ?? existing.Model.Provider);
            return llm;
        }
        throw new InvalidOperationException("TornadoLLM is not registered on this ILLM pipeline.");
    }
}
public sealed record TornadoUsage(ChatUsage Raw) : IMetadata;


// ============================================================================
// FILE: AgentCore.LLM.Tornado/TornadoLLM.cs (170 code lines, 194 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;
using LlmTornado;
using LlmTornado.Chat;
using LlmTornado.Chat.Models;
using LlmTornado.ChatFunctions;
using LlmTornado.Code;
using LlmTornado.Responses.Events;

namespace AgentCore.LLM.Tornado;

/// <summary>
/// Adapts LLMTornado to the AgentCore ILLM event-streaming interface via direct SSE streaming.
/// Preserves real-time token-by-token streaming for reasoning, text, and tool-call deltas.
/// </summary>
public sealed class TornadoLLM(TornadoApi api, ChatModel model) : ILLM
{
    public ChatModel Model { get; set; } = model ?? throw new ArgumentNullException(nameof(model));

    public TornadoLLM(string apiKey, string model, string? baseUrl = null, LLmProviders provider = LLmProviders.Custom)
        : this(CreateApi(apiKey, baseUrl, provider), new ChatModel(model, provider))
    {
    }

    private static TornadoApi CreateApi(string apiKey, string? baseUrl, LLmProviders provider)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return new TornadoApi(provider, apiKey);
        var cleanUrl = baseUrl.TrimEnd('/');
        if (cleanUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) cleanUrl = cleanUrl[..^3];
        return new TornadoApi(new Uri(cleanUrl + "/"), apiKey, provider);
    }
    public async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var conv = api.Chat.CreateConversation();
        conv.Model = Model;
        
        // Populate messages cleanly
        conv.AddMessage(messages.Select(m => m.ToTornadoMessage()));

        conv.RequestParameters.Tools = tools?.Select(t => t.ToTornadoTool()).ToList();
        conv.RequestParameters.ResponseFormat = responseSchema != null ? ChatRequestResponseFormats.StructuredJson("response", responseSchema.ToJsonElement()) : null;
        conv.RequestParameters.StreamOptions = ChatStreamOptions.KnownOptionsIncludeUsage;
        conv.RequestParameters.MaxTokens = 4096;

        var channel = Channel.CreateUnbounded<IMessageEvent>();

        _ = Task.Run(async () =>
        {
            try
            {
                int nextId = 0;
                int? textBlockId = null;
                int? reasoningBlockId = null;
                bool started = false;

                // Tool mapping for deltas
                var toolBlocks = new Dictionary<int, int>(); // LlmTornado Index -> AgentCore blockId

                async ValueTask EnsureStarted()
                {
                    if (!started)
                    {
                        started = true;
                        await channel.Writer.WriteAsync(new MessageStart(Role.Assistant), ct);
                    }
                }

                ValueTask WriteContent(IContentEvent content) =>
                    channel.Writer.WriteAsync(new MessageDelta(Content: content), ct);

                async ValueTask CloseActiveBlocks(bool closeReasoning = true, bool closeText = true)
                {
                    if (closeText && textBlockId != null)
                    {
                        await WriteContent(new TextEnd(textBlockId.Value));
                        textBlockId = null;
                    }
                    if (closeReasoning && reasoningBlockId != null)
                    {
                        await WriteContent(new ReasoningEnd(reasoningBlockId.Value));
                        reasoningBlockId = null;
                    }
                }

                var handler = new ChatStreamEventHandler
                {
                    MessageTypeResolvedHandler = async (role) => await EnsureStarted(),
                    ReasoningTokenHandler = async (data) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks(closeReasoning: false);
                        
                        if (reasoningBlockId == null)
                        {
                            reasoningBlockId = nextId++;
                            await WriteContent(new ReasoningStart(reasoningBlockId.Value));
                        }
                        if (!string.IsNullOrEmpty(data.Content))
                        {
                            await WriteContent(new ReasoningDelta(reasoningBlockId.Value, data.Content));
                        }
                    },
                    MessageTokenExHandler = async (tokenData) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks(closeText: false);
                        
                        if (textBlockId == null)
                        {
                            textBlockId = nextId++;
                            await WriteContent(new TextStart(textBlockId.Value));
                        }
                        if (!string.IsNullOrEmpty(tokenData.Content))
                        {
                            await WriteContent(new TextDelta(textBlockId.Value, tokenData.Content));
                        }
                    },
                    FunctionCallDeltaHandler = async (delta) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks();

                        int toolIndex = delta.Index ?? 0;
                        if (!toolBlocks.TryGetValue(toolIndex, out int blockId))
                        {
                            blockId = nextId++;
                            toolBlocks[toolIndex] = blockId;
                            
                            var callId = delta.CallId ?? $"call_{blockId}";
                            await WriteContent(new ToolCallStart(blockId, callId, delta.Name ?? ""));
                        }

                        if (!string.IsNullOrEmpty(delta.ArgumentsDelta))
                        {
                            await WriteContent(new ToolCallDelta(blockId, delta.ArgumentsDelta));
                        }

                        if (delta.IsComplete)
                        {
                            await WriteContent(new ToolCallEnd(blockId));
                            toolBlocks.Remove(toolIndex);
                        }
                    },
                    OnFinished = async (data) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks();

                        foreach (var kvp in toolBlocks.OrderBy(x => x.Value))
                        {
                            await WriteContent(new ToolCallEnd(kvp.Value));
                        }
                        toolBlocks.Clear();

                        if (data.Usage != null)
                        { 
                            await channel.Writer.WriteAsync(new MessageDelta(Metadata: new TokenUsage(data.Usage.PromptTokens, data.Usage.CompletionTokens, data.Usage.TotalTokens)), ct);
                            await channel.Writer.WriteAsync(new MessageDelta(Metadata: new TornadoUsage(data.Usage)), ct);
                        }

                        await channel.Writer.WriteAsync(new MessageEnd(), ct);
                    }
                };

                await conv.StreamResponseRich(handler, ct);
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, ct);

        await foreach (var evt in channel.Reader.ReadAllAsync(ct))
        {
            yield return evt;
        }
    }
}


// ============================================================================
// FILE: AgentCore.MCP/McpTool.cs (44 code lines, 50 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentCore.Tool;
using ProtocolTool = ModelContextProtocol.Protocol.Tool;

namespace AgentCore.MCP;

public sealed class McpTool(McpClient client, ProtocolTool tool) : ITool
{
    private readonly McpClient _client = client ?? throw new ArgumentNullException(nameof(client));  
    private static JsonSchema ParseSchema(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
            ? new JsonSchema((JsonNode.Parse(element.GetRawText()) as JsonObject) ?? new JsonObject())
            : new JsonSchema(new JsonObject());
    public ToolDefinition Definition { get; } = new(tool.Name, tool.Description ?? tool.Name, ParseSchema(tool.InputSchema));

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        JsonObject arguments,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var dict = arguments?.Count > 0
            ? JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments.ToJsonString())
            : null;

        var result = await _client.CallToolAsync(Definition.Name, dict, cancellationToken: ct).ConfigureAwait(false);

        if (result.IsError == true)
        {
            var msg = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
            throw new InvalidOperationException($"MCP tool '{Definition.Name}' failed: {msg}");
        }

        foreach (var b in result.Content)
        {
            IContent content = b switch
            {
                TextContentBlock tb => new Text(tb.Text),
                ImageContentBlock ib => new Image(Data: ib.Data, MediaType: ib.MimeType),
                _ => new Text(b.ToString() ?? string.Empty)
            };
            yield return content;
        }
    }
}


// ============================================================================
// FILE: AgentCore.MCP/McpToolBuilderExtensions.cs (15 code lines, 18 total)
// ============================================================================

using AgentCore;
using AgentCore.Tool;
using ModelContextProtocol.Client;

namespace AgentCore.MCP;

public static class McpToolExtensions
{ 
    public static async Task<IToolbox> AddMcpToolsAsync(this IToolbox toolbox, McpClient client, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(client);

        var tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
        var mcpTools = tools.Select(t => (ITool)new McpTool(client, t.ProtocolTool));
        return toolbox.AddTool(mcpTools);
    }
} 

// ============================================================================
// FILE: AgentCore.MultiAgent/AgentBuilderExtensions.cs (46 code lines, 55 total)
// ============================================================================

using System.Text.Json;
using AgentCore.MultiAgent.Tools;
using AgentCore.Tool;
using AgentCore.Tool.Tools;

namespace AgentCore.MultiAgent;

public static class AgentTeamExtensions
{
    public static Agent AddToTeam(
        this Agent agent,
        IAgentTeam team,
        string name,
        IEnumerable<string>? collaborators = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(team);
        ArgumentNullException.ThrowIfNull(name);

        agent.Toolbox.AddTool(new SendAgentTool(team, name));
        var collabs = collaborators != null ? new HashSet<string>(collaborators, StringComparer.OrdinalIgnoreCase) : null;
        team.Add(new TeamMember(name, agent, collabs, description));
        return agent;
    }

    public static IAgentTeam AddFromJson(
        this IAgentTeam team,
        string json,
        Func<string, Agent> agentFactory)
    {
        ArgumentNullException.ThrowIfNull(team);
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(agentFactory);

        using var doc = JsonDocument.Parse(json);
        var array = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement
            : doc.RootElement.GetProperty("members");

        foreach (var el in array.EnumerateArray())
        {
            var name = el.GetProperty("name").GetString()!;
            var desc = el.TryGetProperty("description", out var d) ? d.GetString() : null;
            var collabs = el.TryGetProperty("collaborators", out var c)
                ? c.EnumerateArray().Select(x => x.GetString()!)
                : null;

            agentFactory(name).AddToTeam(team, name, collabs, desc);
        }

        return team;
    }
}



// ============================================================================
// FILE: AgentCore.MultiAgent/AgentTeam.cs (108 code lines, 130 total)
// ============================================================================

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AgentCore.LLM.Chat;

namespace AgentCore.MultiAgent;

public sealed record TeamMessage(
    string Sender,
    string Recipient,
    IEnumerable<IContent> Contents,
    TimeSpan? NotifyInterval = null);

public sealed record TeamEvent(string Sender, string Recipient, IContentEvent Event);

public interface IAgentTeam
{
    IReadOnlyDictionary<string, ITeamMember> Members { get; }
    void Add(ITeamMember member);
    bool Remove(string name);
    Task SendAsync(TeamMessage message, CancellationToken ct = default);
    IAsyncEnumerable<TeamEvent> ReceiveAsync(CancellationToken ct = default);
}

public sealed class AgentTeam : IAgentTeam
{
    private readonly ConcurrentDictionary<string, ITeamMember> _members = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<TeamMessage> _channel = Channel.CreateUnbounded<TeamMessage>(new UnboundedChannelOptions { SingleReader = true });

    public IReadOnlyDictionary<string, ITeamMember> Members => _members;

    public void Add(ITeamMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        _members[member.Name] = member;
    }

    public bool Remove(string name) => _members.TryRemove(name, out _);

    public Task SendAsync(TeamMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(message.Recipient);
        ArgumentNullException.ThrowIfNull(message.Contents);

        if (string.Equals(message.Sender, message.Recipient, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("An agent cannot send a message to itself.");

        if (!_members.TryGetValue(message.Recipient, out _))
            throw new KeyNotFoundException($"Agent '{message.Recipient}' is not a member of the team.");

        if (_members.TryGetValue(message.Sender, out var senderMember) && senderMember.Collaborators != null)
        {
            if (!senderMember.Collaborators.Contains(message.Recipient))
                throw new InvalidOperationException($"Agent '{message.Sender}' is not permitted to communicate with '{message.Recipient}'.");
        }

        _channel.Writer.TryWrite(message);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<TeamEvent> ReceiveAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var currentMsg in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (!_members.TryGetValue(currentMsg.Recipient, out var member))
                continue;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? progressTask = null;

            if (currentMsg.NotifyInterval is { TotalMilliseconds: > 0 } interval && _members.ContainsKey(currentMsg.Sender))
            {
                progressTask = RunProgressTimerAsync(member, currentMsg.Sender, interval, cts.Token);
            }

            IReadOnlyList<IContent> reply;
            try
            {
                await foreach (var evt in member.ExecuteAsync(currentMsg.Contents, cts.Token).ConfigureAwait(false))
                    yield return new TeamEvent(Sender: currentMsg.Recipient, Recipient: currentMsg.Sender, Event: evt);

                var contextMessages = await member.Agent.Context.ReadAsync(cts.Token).ConfigureAwait(false);
                var lastAssistant = contextMessages.LastOrDefault(m => m.Role == Role.Assistant);
                var cleanContents = lastAssistant?.Contents.Where(c => c is not ToolCall).ToList();

                reply = cleanContents is { Count: > 0 }
                    ? [new Text($"[{member.Name}]: "), .. cleanContents]
                    : [new Text($"[{member.Name}]: Task completed.")];
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                reply = [new Text($"[{member.Name} Error]: {ex.GetBaseException().Message}")];
            }
            finally
            {
                cts.Cancel();
                if (progressTask != null)
                {
                    try { await progressTask.ConfigureAwait(false); } catch { }
                }
            }

            if (_members.ContainsKey(currentMsg.Sender))
                await SendAsync(new TeamMessage(Sender: currentMsg.Recipient, Recipient: currentMsg.Sender, Contents: reply), ct).ConfigureAwait(false);
        }
    }

    private async Task RunProgressTimerAsync(
        ITeamMember member,
        string callerAgent,
        TimeSpan interval,
        CancellationToken token)
    {
        using var timer = new PeriodicTimer(interval);
        while (!token.IsCancellationRequested && await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            var statusMsg = new TeamMessage(
                Sender: member.Name,
                Recipient: callerAgent,
                Contents: [new Text($"[Progress: Agent '{member.Name}' is {member.Status}.]")]);

            try
            {
                await SendAsync(statusMsg, token).ConfigureAwait(false);
            }
            catch { }
        }
    }
}


// ============================================================================
// FILE: AgentCore.MultiAgent/TeamMember.cs (82 code lines, 91 total)
// ============================================================================

using System.Runtime.CompilerServices;
using AgentCore.LLM.Chat;

namespace AgentCore.MultiAgent;

public interface ITeamMember
{
    string Name { get; }
    IAgent Agent { get; }
    HashSet<string>? Collaborators { get; }
    string Description { get; }
    string Status { get; }
    IAsyncEnumerable<IContentEvent> ExecuteAsync(IEnumerable<IContent> input, CancellationToken ct = default);
}

public sealed class TeamMember(
    string name,
    IAgent agent,
    HashSet<string>? collaborators = null,
    string? description = null) : ITeamMember
{
    private readonly object _sync = new();
    private readonly List<string> _executed = [];
    private string? _runningTool;

    public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));
    public IAgent Agent { get; } = agent ?? throw new ArgumentNullException(nameof(agent));
    public HashSet<string>? Collaborators { get; } = collaborators;
    public string Description { get; } = description
        ?? agent.Instructions.OfType<Text>().FirstOrDefault()?.Value
        ?? string.Empty;

    public string Status
    {
        get
        {
            lock (_sync)
            {
                var done = _executed.Count > 0 ? $"executed [{string.Join(", ", _executed.Select(FormatTool))}] " : "";
                _executed.Clear();
                var current = _runningTool != null ? $"and is currently executing '{FormatTool(_runningTool)}'" : "and is synthesizing response";
                return done.Length > 0
                    ? $"{done}{current}"
                    : (_runningTool != null ? $"is currently executing '{FormatTool(_runningTool)}'" : "is working on your request");
            }
        }
    }

    public async IAsyncEnumerable<IContentEvent> ExecuteAsync(
        IEnumerable<IContent> input,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        lock (_sync)
        {
            _executed.Clear();
            _runningTool = null;
        }

        try
        {
            await foreach (var evt in Agent.InvokeStreamingAsync(input as IReadOnlyList<IContent> ?? input.ToArray(), ct: ct).WithCancellation(ct).ConfigureAwait(false))
            {
                if (evt is ToolCallStart tcs)
                {
                    lock (_sync) _runningTool = tcs.Name;
                }
                else if (evt is ToolCall tc)
                {
                    lock (_sync)
                    {
                        _executed.Add(tc.Name);
                        _runningTool = null;
                    }
                }

                yield return evt;
            }
        }
        finally
        {
            lock (_sync)
            {
                _executed.Clear();
                _runningTool = null;
            }
        }
    }

    private static string FormatTool(string toolName) =>
        string.Equals(toolName, "send_agent", StringComparison.OrdinalIgnoreCase) ? "delegating subtask" : toolName;
}


// ============================================================================
// FILE: AgentCore.MultiAgent/Tools/CreateAgentTool.cs (48 code lines, 58 total)
// ============================================================================

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;
using AgentCore.Tool.Tools;

namespace AgentCore.MultiAgent.Tools;

public sealed class CreateAgentTool(
    IAgentTeam team,
    string sender,
    Agent template) : ITool
{
    private readonly Agent _template = template ?? throw new ArgumentNullException(nameof(template));

    private static readonly JsonSchema Schema = new JsonSchemaBuilder()
        .Type<object>()
        .AddProperty("name", new JsonSchemaBuilder().Type<string>().Description("A unique, concise name for the new agent (e.g. 'coder', 'researcher').").Build(), required: true)
        .AddProperty("role", new JsonSchemaBuilder().Type<string>().Description("The role, responsibilities, and instructions for the new agent.").Build(), required: true)
        .AddProperty("collaborators", new JsonSchemaBuilder().Type<string[]>().Description("Names of other existing agents this new agent is allowed to collaborate with (optional).").Build(), required: false)
        .Build();

    public ToolDefinition Definition { get; } = new(
        "create_agent",
        "Dynamically create a new specialized agent to collaborate in the team.",
        Schema);

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        JsonObject arguments,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        var name = (string)arguments["name"]!;
        var role = (string)arguments["role"]!;
        var collaborators = arguments["collaborators"] is JsonArray cArr
            ? cArr.Select(n => (string?)n).OfType<string>()
            : null;

        var childCollaborators = collaborators != null
            ? new HashSet<string>(collaborators, StringComparer.OrdinalIgnoreCase) { sender }
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sender };

        var tools = await _template.Toolbox.GetToolsAsync(ct).ConfigureAwait(false);
        var tooling = new Toolbox(tools).AddTool(new SendAgentTool(team, name));
        var newAgent = _template
            .With(instructions: [new Text(role)], toolbox: tooling);

        team.Add(new TeamMember(name, newAgent, childCollaborators, description: role));

        if (team.Members.TryGetValue(sender, out var creatorMember) && creatorMember.Collaborators != null)
        {
            creatorMember.Collaborators.Add(name);
        }

        yield return new Text($"Agent '{name}' created successfully and joined the team.");
    }
}


// ============================================================================
// FILE: AgentCore.MultiAgent/Tools/SendAgentTool.cs (50 code lines, 59 total)
// ============================================================================

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.MultiAgent.Tools;

public sealed class SendAgentTool(IAgentTeam team, string sender) : ITool
{
    private static readonly JsonSchema Schema = new JsonSchemaBuilder()
        .Type<object>()
        .AddProperty("agent", new JsonSchemaBuilder().Type<string>().Description("The name of the agent to send the task or question to.").Build(), required: true)
        .AddProperty("task", new JsonSchemaBuilder().Type<string>().Description("The specific task, instruction, or question for the agent.").Build(), required: true)
        .AddProperty("notify_interval_seconds", new JsonSchemaBuilder().Type<int>().Description("Optional interval in seconds to receive progress status updates while the agent executes.").Build(), required: false)
        .Build();

    public ToolDefinition Definition => new(
        "send_agent",
        FormatDescription(),
        Schema);

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        JsonObject arguments,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var recipient = (string)arguments["agent"]!;
        var task = (string)arguments["task"]!;
        TimeSpan? interval = arguments["notify_interval_seconds"] is JsonValue jv && jv.TryGetValue<int>(out var s) && s > 0
            ? TimeSpan.FromSeconds(s)
            : null;

        await team.SendAsync(new TeamMessage(sender, recipient, [new Text(task)], interval), ct).ConfigureAwait(false);
        yield return new Text($"Message delivered to {recipient}.");
    }

    private string FormatDescription()
    {
        team.Members.TryGetValue(sender, out var senderMember);
        var allowed = senderMember?.Collaborators;

        var available = team.Members
            .Where(kv => !string.Equals(kv.Key, sender, StringComparison.OrdinalIgnoreCase))
            .Where(kv => allowed == null || allowed.Contains(kv.Key))
            .ToArray();

        if (available.Length == 0)
            return "Send a task or question to another agent. (No other agents currently available.)";

        var sb = new StringBuilder("Send a task or question to another agent.\nAvailable agents:\n");
        foreach (var (name, entry) in available)
        {
            var desc = !string.IsNullOrWhiteSpace(entry.Description) ? entry.Description : "Collaborator";
            sb.Append($"- {name}: {desc}\n");
        }
        return sb.ToString().TrimEnd();
    }
}


// ============================================================================
// FILE: AgentCore.Sample/Program.cs (100 code lines, 113 total)
// ============================================================================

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
var tools = await agent2.Toolbox.GetDefinitionsAsync();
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

public sealed class MockTool(string name, string desc) : ITool
{
    public ToolDefinition Definition { get; } = new(name, desc, new AgentCore.LLM.Schema.JsonSchema(new JsonObject()));
    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(JsonObject arguments, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new Text("tool output");
    }
}


// ============================================================================
// FILE: AgentCore/Agent.cs (67 code lines, 79 total)
// ============================================================================

using System.Runtime.CompilerServices;
using AgentCore.Context;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.Tool;

namespace AgentCore;

public interface IAgent
{
    IReadOnlyList<IContent> Instructions { get; }
    IContext Context { get; }
    ILLM LLM { get; }
    IToolbox Toolbox { get; }

    IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        IReadOnlyList<IContent> input,
        CancellationToken ct = default);
}

public sealed class Agent(
    Func<ILLM, ILLM> llm,
    Func<IToolbox, IToolbox>? toolbox = null,
    Func<IContext, IContext>? context = null,
    IReadOnlyList<IContent>? instructions = null,
    int maxIterations = 20) : IAgent
{
    public ILLM LLM { get; } = (llm ?? throw new ArgumentNullException(nameof(llm)))(new LLMLayer());
    public IToolbox Toolbox { get; } = toolbox?.Invoke(new ToolboxLayer(new Toolbox())) ?? new ToolboxLayer(new Toolbox());
    public IContext Context { get; } = context?.Invoke(new ContextLayer(new ChatContext())) ?? new ContextLayer(new ChatContext());
    public IReadOnlyList<IContent> Instructions { get; } = instructions ?? [new Text("You are a helpful AI assistant.")];
    public int MaxIterations { get; } = maxIterations;

    public Agent(
        ILLM llm,
        IToolbox? toolbox = null,
        IContext? context = null,
        IReadOnlyList<IContent>? instructions = null,
        int maxIterations = 20)
        : this(_ => llm ?? throw new ArgumentNullException(nameof(llm)), toolbox != null ? _ => toolbox : null, context != null ? _ => context : null, instructions, maxIterations) { }

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        IReadOnlyList<IContent> input,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        await Context.WriteAsync(new Message(Role.User, input), ct).ConfigureAwait(false);
        var messages = await Context.ReadAsync(ct).ConfigureAwait(false);

        int iterations = 0;
        List<ToolCall>? toolCalls;
        do
        {
            ct.ThrowIfCancellationRequested();
            if (++iterations > MaxIterations)
                throw new InvalidOperationException($"Execution exceeded maximum limit of {MaxIterations} iterations.");

            var toolDefs = await Toolbox.GetDefinitionsAsync(ct).ConfigureAwait(false);
            List<Message> prompt = [new Message(Role.System, Instructions), .. messages];

            toolCalls = null;
            await foreach (var evt in Context.WriteAsync(LLM.GenerateAsync(prompt, toolDefs, ct: ct), ct))
            if (evt is MessageDelta { Content: { } c })
            {
                if (c is ToolCall tc) (toolCalls ??= []).Add(tc);
                yield return c;
            }

            if (toolCalls is not null)
            {
                await foreach (var evt in Context.WriteAsync(Toolbox.ExecuteAsync(toolCalls, ct), ct))
                    if (evt is MessageDelta { Content: { } c }) yield return c;

                messages = await Context.ReadAsync(ct).ConfigureAwait(false);
            }
        } while (toolCalls is not null);
    }
}


// ============================================================================
// FILE: AgentCore/AgentExtensions.cs (34 code lines, 38 total)
// ============================================================================

using AgentCore.Context;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.Tool;

namespace AgentCore;

public static class AgentExtensions
{
    public static Agent With(
        this IAgent agent,
        Func<ILLM, ILLM>? llm = null, Func<IToolbox, IToolbox>? toolbox = null, Func<IContext, IContext>? context = null,
        IReadOnlyList<IContent>? instructions = null, int? maxIterations = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return new(
            llm != null ? _ => llm(agent.LLM) : _ => agent.LLM,
            toolbox != null ? _ => toolbox(agent.Toolbox) : _ => agent.Toolbox,
            context != null ? _ => context(agent.Context) : _ => agent.Context,
            instructions ?? agent.Instructions,
            maxIterations ?? (agent as Agent)?.MaxIterations ?? 20);
    }

    public static async Task<string?> GetFinalResponseAsync(this IAsyncEnumerable<IContentEvent> stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string? text = null;
        await foreach (var evt in stream.WithCancellation(ct).ConfigureAwait(false))
            if (evt is Text t) text = t.Value;
        return text;
    }
}

public interface ILayer<T> where T : class
{
    T Inner { get; }
    void Attach(T inner);
}


// ============================================================================
// FILE: AgentCore/Context/ChatContext.cs (126 code lines, 143 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AgentCore.Context.Primitives;
using AgentCore.LLM.Chat;
using Microsoft.Extensions.Logging;

namespace AgentCore.Context;

public interface IContext
{
    Task<IReadOnlyList<Message>> ReadAsync(CancellationToken ct = default);
    IAsyncEnumerable<IMessageEvent> WriteAsync(IAsyncEnumerable<IMessageEvent> events, CancellationToken ct = default);
}

public sealed class ChatContext(
    int contextWindow = 50000, int? reserveTokens = null, int? maxSingleMessageTokens = null,
    ICompactor? compactor = null, ITokenizer? counter = null, ITruncator? truncator = null,
    IAssembler? assembler = null, INormalizer? normalizer = null, ILogger<ChatContext>? logger = null,
    IEnumerable<Message>? messages = null) : IContext
{
    private Message[] _chat = messages?.ToArray() ?? [];
    private readonly Dictionary<string, IAssembler> _open = new(StringComparer.Ordinal);
    private readonly IAssembler _assembler = assembler ?? new Assembler();
    private readonly object _lock = new();
    private ITokenizer _counter = counter ?? new Tokenizer();
    private ITruncator _truncator = truncator ?? new Truncator(counter ?? new Tokenizer());
    private INormalizer _normalizer = normalizer ?? new ChatNormalizer();
    private ICompactor? _compactor = compactor;
    private int _contextWindow = contextWindow;
    private int? _reserveTokens = reserveTokens;
    private int _limit = Math.Max(1, contextWindow - (reserveTokens ?? Math.Min(4_000, contextWindow / 10)));
    private int _maxTokens = maxSingleMessageTokens ?? Math.Max(125, Math.Min(10_000, contextWindow / 5));
    private string? _activeId;
    private int _tokens = messages != null ? messages.Sum(m => (int)((1 + m.Contents.Sum((counter ?? new Tokenizer()).Estimate)) * 1.15)) : 0;

    public int ContextWindow { get { lock (_lock) return _contextWindow; } set { lock (_lock) { _contextWindow = value; RecalculateLimit(); } } }
    public int? ReserveTokens { get { lock (_lock) return _reserveTokens; } set { lock (_lock) { _reserveTokens = value; RecalculateLimit(); } } }
    public int MaxSingleMessageTokens { get { lock (_lock) return _maxTokens; } set { lock (_lock) _maxTokens = value; } }
    public ITruncator Truncator { get { lock (_lock) return _truncator; } set { lock (_lock) _truncator = value ?? throw new ArgumentNullException(nameof(value)); } }
    public ICompactor? Compactor { get { lock (_lock) return _compactor; } set { lock (_lock) _compactor = value; } }
    public ITokenizer Counter { get { lock (_lock) return _counter; } set { lock (_lock) _counter = value ?? throw new ArgumentNullException(nameof(value)); } }
    private void RecalculateLimit() => _limit = Math.Max(1, _contextWindow - (_reserveTokens ?? Math.Min(4_000, _contextWindow / 10)));

    public async IAsyncEnumerable<IMessageEvent> WriteAsync(
        IAsyncEnumerable<IMessageEvent> events,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        try
        {
            await foreach (var evt in events.WithCancellation(ct).ConfigureAwait(false))
            {
                IMessageEvent? completed;
                lock (_lock) completed = AppendLocked(evt);

                yield return evt;
                if (completed is not null) yield return completed;
            }
        }
        finally
        {
            lock (_lock)
            {
                foreach (var (id, asm) in _open.ToList())
                    if (asm.ToMessage(new MessageEnd(id)) is { Contents.Count: > 0 } msg)
                        Commit(msg);
                _open.Clear();
                _activeId = null;
            }
        }
    }

    private IMessageEvent? AppendLocked(IMessageEvent evt)
    {
        if (evt is Message m)
        {
            Commit(m, m.Metadata.Get<TokenUsage>()?.TotalTokens);
            return null;
        }

        var id = evt.Id;

        if (evt is MessageStart ms)
        {
            id ??= Guid.NewGuid().ToString("N");
            if (ms.Role != Role.Tool) _activeId = id;
            _open[id] = _assembler.Create(ms);
            return null;
        }

        id ??= _activeId ??= Guid.NewGuid().ToString("N");
        if (!_open.TryGetValue(id, out var asm))
            asm = _open[id] = _assembler.Create();

        if (evt is MessageEnd me)
        {
            _open.Remove(id);
            if (id == _activeId) _activeId = null;
            var msg = asm.ToMessage(me);
            Commit(msg, msg.Metadata.Get<TokenUsage>()?.TotalTokens);
            return msg;
        }

        return evt is MessageDelta md && asm.Push(md) is { } c ? new MessageDelta(id, Content: c) : null;
    }

    public async Task<IReadOnlyList<Message>> ReadAsync(CancellationToken ct = default)
    {
        Message[] snapshot;
        lock (_lock) snapshot = _chat;

        if (_tokens > _limit && _compactor != null)
        {
            logger?.LogInformation("Context overflow ({Tokens}/{Limit}). Compacting via {Compactor}...", _tokens, _limit, _compactor.GetType().Name);
            var compacted = await _compactor.CompactAsync(_normalizer.Normalize(snapshot), _limit, ct).ConfigureAwait(false);
            lock (_lock)
            {
                _chat = [.. compacted, .. _chat.Skip(snapshot.Length)];
                _tokens = _chat.Sum(Estimate);
                snapshot = _chat;
            }
            logger?.LogInformation("Compacted: {Count} messages ({Tokens} tokens).", snapshot.Length, _tokens);
        }

        var normalized = _normalizer.Normalize(snapshot);
        logger?.LogDebug("Context staged: {Count} messages ({Tokens}/{Limit} tokens).", normalized.Count, _tokens, _limit);
        return normalized;
    }

    private Message Commit(Message m, int? tokens = null)
    {
        var truncated = m.Role == Role.System ? m : new Message(m.Role, m.Contents.Select(c => _truncator.Truncate(c, _maxTokens)).ToList(), m.Id, m.Metadata);
        _chat = [.. _chat, truncated];
        _tokens = tokens ?? (_tokens + Estimate(truncated));
        return truncated;
    }

    private int Estimate(Message m) => (int)((1 + m.Contents.Sum(_counter.Estimate)) * 1.15);
}


// ============================================================================
// FILE: AgentCore/Context/ContextExtensions.cs (36 code lines, 41 total)
// ============================================================================

using AgentCore.Context.Primitives;
using AgentCore.LLM.Chat;

namespace AgentCore.Context;

public static class ContextExtensions
{
    public static async Task WriteAsync(this IContext context, IMessageEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(evt);
        await foreach (var _ in context.WriteAsync(Stream(evt), ct).ConfigureAwait(false)) { }
        static async IAsyncEnumerable<IMessageEvent> Stream(IMessageEvent e) { yield return e; }
    }

    public static IContext Add(this IContext pipeline, IContext layer)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(layer);
        if (pipeline is ILayer<IContext> head && layer is ILayer<IContext> next) { next.Attach(head.Inner); head.Attach(layer); return pipeline; }
        if (layer is ILayer<IContext> l) l.Attach(pipeline);
        return layer;
    }

    public static TTarget? Find<TTarget>(this IContext? context, Action<TTarget>? configure = null) where TTarget : class
    {
        for (var curr = context; curr != null; curr = curr is ILayer<IContext> l ? l.Inner : null)
            if (curr is TTarget match) { configure?.Invoke(match); return match; }
        return null;
    }

    public static IReadOnlyList<Message> Snapshot(this IReadOnlyList<Message> messages, string? upToMessageId = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (upToMessageId == null) return messages;
        for (int i = 0; i < messages.Count; i++)
            if (string.Equals(messages[i].Id, upToMessageId, StringComparison.Ordinal))
                return messages.Take(i + 1).ToList();
        return messages;
    }
}


// ============================================================================
// FILE: AgentCore/Context/ContextLayer.cs (14 code lines, 19 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;

namespace AgentCore.Context;

public class ContextLayer(IContext? inner = null) : IContext, ILayer<IContext>
{
    public IContext Inner { get; private set; } = inner!;

    public void Attach(IContext inner) => Inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public virtual Task<IReadOnlyList<Message>> ReadAsync(CancellationToken ct = default)
        => Inner.ReadAsync(ct);

    public virtual IAsyncEnumerable<IMessageEvent> WriteAsync(
        IAsyncEnumerable<IMessageEvent> events,
        CancellationToken ct = default)
        => Inner.WriteAsync(events, ct);
}


// ============================================================================
// FILE: AgentCore/Context/Primitives/Assembler.cs (145 code lines, 171 total)
// ============================================================================

using AgentCore.LLM.Chat;
using System.Text;

namespace AgentCore.Context.Primitives;

public interface IAssembler
{
    IAssembler Create(MessageStart? start = null);
    IContent? Push(MessageDelta delta);
    Message ToMessage(MessageEnd? end = null);
}

public sealed class Assembler : IAssembler
{
    private readonly SortedDictionary<int, (IContentStart Start, StringBuilder Buffer)> _blocks = [];
    private readonly SortedDictionary<int, (ToolResultStart Start, List<IToolResultContent> Contents, StringBuilder TextBuffer)> _toolResultBlocks = [];
    private readonly List<IContent> _contents = [];
    private readonly List<IMetadata> _metadata = [];
    private Role _role = Role.Assistant;
    private string? _id;

    public IAssembler Create(MessageStart? start = null) => new Assembler
    {
        _role = start?.Role ?? Role.Assistant,
        _id = start?.Id
    };

    public IContent? Push(MessageDelta delta)
    {
        if (delta.Metadata != null) _metadata.Add(delta.Metadata);
        if (delta.Content is null) return null;

        switch (delta.Content)
        {
            case ToolResultStart trs:
                _toolResultBlocks[trs.Index] = (trs, [], new StringBuilder());
                return null;

            case ToolResultDelta trd when _toolResultBlocks.TryGetValue(trd.Index, out var tr):
                if (trd.Content is IToolResultContent c)
                {
                    if (tr.TextBuffer.Length > 0)
                    {
                        tr.Contents.Add(new Text(tr.TextBuffer.ToString()));
                        tr.TextBuffer.Clear();
                    }
                    tr.Contents.Add(c);
                }
                else if (trd.Content is TextDelta td) tr.TextBuffer.Append(td.Text);
                return null;

            case ToolResultEnd tre:
                return CompleteToolResultBlock(tre.Index, tre.IsError);

            case IContent content:
                _contents.Add(content);
                return content;

            case IContentStart s:
                _blocks[s.Index] = (s, new StringBuilder());
                return null;

            case TextDelta d when _blocks.TryGetValue(d.Index, out var b):
                b.Buffer.Append(d.Text);
                return null;

            case ReasoningDelta d when _blocks.TryGetValue(d.Index, out var b):
                b.Buffer.Append(d.Thought);
                return null;

            case ToolCallDelta d when _blocks.TryGetValue(d.Index, out var b):
                b.Buffer.Append(d.Arguments);
                return null;

            case IContentEnd end:
                return CompleteBlock(end.Index);

            default:
                return null;
        }
    }

    public Message ToMessage(MessageEnd? end = null)
    {
        if (end != null)
        {
            if (end.Id != null) _id ??= end.Id;
            CompleteAllBlocks();
            return new Message(_role, _contents, _id, _metadata);
        }

        var snapshotContents = new List<IContent>(_contents);
        foreach (var b in _blocks.Values)
        {
            if (b.Buffer.Length > 0)
                snapshotContents.Add(CreateContent(b.Start, b.Buffer.ToString()));
        }
        foreach (var tr in _toolResultBlocks.Values)
        {
            var contents = new List<IToolResultContent>(tr.Contents);
            if (tr.TextBuffer.Length > 0) contents.Add(new Text(tr.TextBuffer.ToString()));
            if (contents.Count > 0) snapshotContents.Add(new ToolResult(tr.Start.ToolCallId, contents, isError: true));
        }
        return new Message(_role, snapshotContents, _id, _metadata);
    }

    private void CompleteAllBlocks()
    {
        foreach (var index in _blocks.Keys.ToList())
        {
            CompleteBlock(index);
        }
        foreach (var index in _toolResultBlocks.Keys.ToList())
        {
            CompleteToolResultBlock(index, isError: true);
        }
    }

    private IContent? CompleteToolResultBlock(int index, bool isError = false)
    {
        if (!_toolResultBlocks.Remove(index, out var tr)) return null;
        if (tr.TextBuffer.Length > 0) tr.Contents.Add(new Text(tr.TextBuffer.ToString()));
        var res = new ToolResult(tr.Start.ToolCallId, tr.Contents, isError);
        _contents.Add(res);
        return res;
    }

    private IContent? CompleteBlock(int index)
    {
        if (!_blocks.Remove(index, out var b)) return null;
        var content = CreateContent(b.Start, b.Buffer.ToString());
        _contents.Add(content);
        return content;
    }

    private static IContent CreateContent(IContentStart start, string text) => start switch
    {
        TextStart => new Text(text),
        ReasoningStart => new Reasoning(text),
        ToolCallStart tc => new ToolCall(tc.Id, tc.Name, text),
        _ => new Text(text)
    };
}

public static class AssemblerExtensions
{
    public static async Task<IReadOnlyList<Message>> ToMessagesAsync(
        this IAsyncEnumerable<IMessageEvent> stream,
        IAssembler? assembler = null,
        CancellationToken ct = default)
    {
        var factory = assembler ?? new Assembler();
        var open = new Dictionary<string, IAssembler>(StringComparer.Ordinal);
        var messages = new List<Message>();

        await foreach (var e in stream.WithCancellation(ct).ConfigureAwait(false))
        {
            if (e is Message m) { messages.Add(m); continue; }
            var key = e.Id ?? string.Empty;
            if (e is MessageStart ms) open[key] = factory.Create(ms);
            else if (e is MessageDelta md && open.TryGetValue(key, out var asm)) asm.Push(md);
            else if (e is MessageEnd me && open.Remove(key, out var endAsm)) messages.Add(endAsm.ToMessage(me));
        }

        foreach (var remaining in open.Values)
            if (remaining.ToMessage() is { Contents.Count: > 0 } partial) messages.Add(partial);

        return messages;
    }
}



// ============================================================================
// FILE: AgentCore/Context/Primitives/Normalizer.cs (89 code lines, 101 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface INormalizer
{
    IReadOnlyList<Message> Normalize(IReadOnlyList<Message> messages);
}

public sealed class ChatNormalizer(
    bool ensureToolPairing = true,
    bool coalesceAdjacentRoles = true,
    bool stripPastReasoning = true) : INormalizer
{
    public IReadOnlyList<Message> Normalize(IReadOnlyList<Message> messages)
    {
        if (messages.Count == 0) return messages;

        var list = messages.ToList();
        if (ensureToolPairing) list = PairTools(list);
        if (stripPastReasoning) list = StripReasoning(list);
        if (coalesceAdjacentRoles) list = Coalesce(list);

        return list;
    }

    private static List<Message> PairTools(List<Message> list)
    {
        var toolIds = list.Where(m => m.Role == Role.Assistant)
            .SelectMany(m => m.Contents.OfType<ToolCall>().Select(c => c.Id)).ToHashSet(StringComparer.Ordinal);
        var doneIds = list.Where(m => m.Role == Role.Tool)
            .SelectMany(GetToolCallIds).Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.Ordinal);

        var result = new List<Message>(list.Count);
        foreach (var msg in list)
        {
            if (msg.Role == Role.Tool)
            {
                var ids = GetToolCallIds(msg).ToList();
                if (ids.Count > 0 && !ids.Any(toolIds.Contains)) continue;
                if (ids.Count == 0 && (string.IsNullOrEmpty(msg.Id) || !toolIds.Contains(msg.Id))) continue;
            }

            result.Add(msg);

            if (msg.Role == Role.Assistant)
            {
                foreach (var call in msg.Contents.OfType<ToolCall>().Where(c => !doneIds.Contains(c.Id)))
                {
                    result.Add(new Message(Role.Tool, [new ToolResult(call.Id, [new Text($"Tool call '{call.Name}' was aborted.")], isError: true)], call.Id));
                    doneIds.Add(call.Id);
                }
            }
        }
        return result;

        static IEnumerable<string> GetToolCallIds(Message m)
        {
            var fromResults = m.Contents.OfType<ToolResult>().Select(tr => tr.ToolCallId);
            return fromResults.Any() ? fromResults : (m.Id != null ? [m.Id] : []);
        }
    }

    private static List<Message> Coalesce(List<Message> list)
    {
        var result = new List<Message>(list.Count);
        foreach (var msg in list)
        {
            if (result.Count > 0 && result[^1].Role == msg.Role && msg.Role is Role.User or Role.Assistant)
            {
                var prev = result[^1];
                var combined = new List<IContent>(prev.Contents);
                foreach (var c in msg.Contents)
                {
                    if (c is Text t && combined.Count > 0 && combined[^1] is Text prevText)
                        combined[^1] = new Text(prevText.Value + "\n" + t.Value);
                    else
                        combined.Add(c);
                }
                result[^1] = new Message(prev.Role, combined, prev.Id, prev.Metadata);
            }
            else
            {
                result.Add(msg);
            }
        }
        return result;
    }

    private static List<Message> StripReasoning(List<Message> list)
    {
        int lastUserIdx = list.FindLastIndex(m => m.Role == Role.User);
        for (int i = 0; i < list.Count; i++)
            if (i < lastUserIdx && list[i].Role == Role.Assistant && list[i].Contents.Any(c => c is Reasoning))
                list[i] = new Message(list[i].Role, list[i].Contents.Where(c => c is not Reasoning).ToList(), list[i].Id, list[i].Metadata);
        return list;
    }
}


// ============================================================================
// FILE: AgentCore/Context/Primitives/Summarizer.cs (60 code lines, 72 total)
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentCore.LLM;
using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface ICompactor
{
    Task<IReadOnlyList<Message>> CompactAsync(
        IReadOnlyList<Message> messages,
        int tokenLimit,
        CancellationToken ct = default);
}

public sealed class Summarizer(
    ILLM llm,
    string prompt = "Please summarize our conversation so far, focusing on key details, facts, preferences, and decisions. Keep it concise.",
    INormalizer? normalizer = null) : ICompactor
{
    private readonly ILLM _llm = llm ?? throw new ArgumentNullException(nameof(llm));
    private readonly string _prompt = prompt;
    private readonly INormalizer _normalizer = normalizer ?? new ChatNormalizer();

    public async Task<IReadOnlyList<Message>> CompactAsync(
        IReadOnlyList<Message> messages,
        int tokenLimit,
        CancellationToken ct = default)
    {
        if (messages.Count == 0) return messages;

        var request = _normalizer.Normalize([.. messages, new Message(Role.User, [new Text(_prompt)])]);

        var summaryMsgs = await _llm.GenerateAsync(request, ct: ct).ToMessagesAsync(ct: ct).ConfigureAwait(false);
        var summaryText = summaryMsgs.FirstOrDefault()?.Contents.OfType<Text>().FirstOrDefault()?.Value?.Trim() ?? string.Empty;

        return BuildCompactedHistory(messages, summaryText);
    }

    private static IReadOnlyList<Message> BuildCompactedHistory(IReadOnlyList<Message> original, string summary)
    {
        var result = new List<Message>();
        var systemMessage = original.FirstOrDefault(m => m.Role == Role.System);
        if (systemMessage != null) result.Add(systemMessage);

        result.Add(new Message(
            Role.User, 
            [new Text($"Context compacted due to overflow. Summary of previous interactions:\n{summary}")],
            metadata: [new Summary(original.Count, original.LastOrDefault()?.Id)]));

        foreach (var msg in GetTrailingTurn(original))
            if (msg.Role != Role.System)
                result.Add(msg);

        return result;
    }

    private static IReadOnlyList<Message> GetTrailingTurn(IReadOnlyList<Message> original)
    {
        if (original.Count == 0) return [];
        int i = original.Count - 1;
        if (original[i].Role == Role.Tool)
        {
            while (i > 0 && original[i].Role == Role.Tool) i--;
            return original.Skip(i).ToList();
        }
        return [original[^1]];
    }
}


// ============================================================================
// FILE: AgentCore/Context/Primitives/Tokenizer.cs (38 code lines, 43 total)
// ============================================================================

using System;
using System.Linq;
using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface ITokenizer
{
    int CharsPerToken { get; }
    int Estimate(IContent content);
}

public sealed class Tokenizer(
    int charsPerToken = 4,
    double pixelsPerToken = 750.0,
    int defaultImageTokens = 1000,
    int minImageTokens = 85,
    int defaultAudioTokens = 1000,
    int defaultVideoTokens = 2000) : ITokenizer
{
    public int CharsPerToken { get; } = charsPerToken > 0 ? charsPerToken : 4;

    public int Estimate(IContent content) => content switch
    {
        Text t => (int)Math.Ceiling(t.Value.Length / (double)CharsPerToken),
        Reasoning r => (int)Math.Ceiling(r.Thought.Length / (double)CharsPerToken),
        ToolCall tc => (int)Math.Ceiling((tc.Name.Length + (tc.Arguments?.Length ?? 0)) / (double)CharsPerToken),
        Image img => EstimateImage(img),
        Audio a => a.Duration is { TotalSeconds: > 0 and var sec } ? (int)Math.Ceiling(sec * 25) : defaultAudioTokens,
        Video v => v.Duration is { TotalSeconds: > 0 and var sec } ? (int)Math.Ceiling(sec * 300) : defaultVideoTokens,
        _ => 0
    };

    private int EstimateImage(Image img)
    {
        if (img.Width is > 0 && img.Height is > 0)
        {
            long pixels = (long)img.Width.Value * img.Height.Value;
            return (int)Math.Min(int.MaxValue, Math.Max(minImageTokens, Math.Ceiling(pixels / pixelsPerToken)));
        }
        return defaultImageTokens;
    }
}


// ============================================================================
// FILE: AgentCore/Context/Primitives/Truncator.cs (44 code lines, 54 total)
// ============================================================================

using System;
using System.Collections.Generic;
using AgentCore.LLM.Chat;

namespace AgentCore.Context.Primitives;

public interface ITruncator
{
    IContent Truncate(IContent content, int maxTokens);
}

public sealed class Truncator(
    ITokenizer tokenizer, 
    double headRatio = 0.5, 
    string notice = "\n... [truncated]") : ITruncator
{
    private readonly ITokenizer _tokenizer = tokenizer ?? throw new ArgumentNullException(nameof(tokenizer));
    private readonly double _headRatio = headRatio is >= 0.0 and <= 1.0 
        ? headRatio 
        : throw new ArgumentOutOfRangeException(nameof(headRatio), "headRatio must be between 0.0 and 1.0.");
    private readonly string _notice = notice ?? string.Empty;

    public IContent Truncate(IContent content, int maxTokens)
    {
        if (_tokenizer.Estimate(content) <= maxTokens)
            return content;

        return content switch
        {
            Text t => new Text(SliceString(t.Value, maxTokens)),
            Reasoning r => new Reasoning(SliceString(r.Thought, maxTokens)),
            _ => new Text($"[{content.GetType().Name} omitted: exceeds context budget]")
        };
    }

    private string SliceString(string text, int maxTokens)
    {
        if (maxTokens <= 0) return string.Empty;

        int maxChars = maxTokens * _tokenizer.CharsPerToken;
        if (maxChars <= _notice.Length)
            return _notice[..Math.Min(_notice.Length, maxChars)];

        int available = maxChars - _notice.Length;
        if (available >= text.Length) return text;

        int head = (int)(available * _headRatio);
        int tail = available - head;

        if (head == 0) return _notice + text[^tail..];
        if (tail == 0) return text[..head] + _notice;
        return text[..head] + _notice + text[^tail..];
    }
}


// ============================================================================
// FILE: AgentCore/LLM/Chat/Content.cs (61 code lines, 69 total)
// ============================================================================

using AgentCore.LLM;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace AgentCore.LLM.Chat;

public interface IToolResultContent : IContent, IToolResultContentEvent;

public sealed class Text(string value) : IContent, IToolResultContent
{
    public string Value { get; } = value ?? "";
    public static implicit operator Text(string text) => new(text);
}

public sealed class Reasoning(string thought) : IContent
{
    public string Thought { get; } = thought ?? "";
}

public sealed class ToolCall(string id, string name, string? arguments = null) : IContent
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Arguments { get; } = arguments ?? string.Empty;
}
public static class ToolCallExtensions
{
    public static (JsonObject? Args, string? Error) ParseArguments(this ToolCall call)
    {
        if (string.IsNullOrWhiteSpace(call.Arguments)) return ([], null);
        try
        {
            return JsonNode.Parse(call.Arguments) is JsonObject obj
                ? (obj, null)
                : (null, $"Tool arguments must be a JSON object, got non-object payload: '{call.Arguments}'.");
        }
        catch (JsonException ex)
        {
            return (null, $"Invalid JSON ({ex.Message}). Raw payload: '{call.Arguments}'.");
        }
    }
}

public sealed class ToolResult(string toolCallId, IReadOnlyList<IToolResultContent> contents, bool isError = false) : IContent
{
    public string ToolCallId { get; } = toolCallId;
    public IReadOnlyList<IToolResultContent> Contents { get; } = contents ?? [];
    public bool IsError { get; } = isError;
}

public sealed record Image(
    ReadOnlyMemory<byte>? Data = null,
    Uri? Uri = null,
    string MediaType = "image/png",
    int? Width = null,
    int? Height = null) : IContent, IToolResultContent;

public sealed record Audio(
    ReadOnlyMemory<byte>? Data = null,
    Uri? Uri = null,
    string MediaType = "audio/wav",
    TimeSpan? Duration = null) : IContent, IToolResultContent;

public sealed record Video(
    ReadOnlyMemory<byte>? Data = null,
    Uri? Uri = null,
    string MediaType = "video/mp4",
    int? Width = null,
    int? Height = null,
    TimeSpan? Duration = null) : IContent, IToolResultContent;

// ============================================================================
// FILE: AgentCore/LLM/Chat/Message.cs (23 code lines, 30 total)
// ============================================================================

using AgentCore.LLM;

namespace AgentCore.LLM.Chat; 

public enum Role { System, Assistant, User, Tool }

public interface IContent : IContentEvent;

public interface IMetadata;

public sealed record TokenUsage(int InputTokens = 0, int OutputTokens = 0, int TotalTokens = 0) : IMetadata;
public sealed record Summary(int CompactedMessages = 0, string? ThroughMessageId = null) : IMetadata;

public sealed class Message(
    Role role,
    IReadOnlyList<IContent>? contents = null,
    string? id = null,
    IReadOnlyList<IMetadata>? metadata = null) : IMessageEvent
{
    public Role Role { get; } = role;
    public IReadOnlyList<IContent> Contents { get; } = contents ?? [];
    public string? Id { get; } = id;
    public IReadOnlyList<IMetadata> Metadata { get; } = metadata ?? [];
}

public static class MetadataExtensions
{
    public static T? Get<T>(this Message message) where T : class, IMetadata => message.Metadata.OfType<T>().FirstOrDefault();
    public static T? Get<T>(this IEnumerable<IMetadata>? metadata) where T : class, IMetadata => metadata?.OfType<T>().FirstOrDefault();
}


// ============================================================================
// FILE: AgentCore/LLM/ILLM.cs (12 code lines, 15 total)
// ============================================================================

using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.LLM;

public interface ILLM
{
    IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        CancellationToken ct = default);
}



// ============================================================================
// FILE: AgentCore/LLM/LLMExtensions.cs (18 code lines, 20 total)
// ============================================================================

namespace AgentCore.LLM;

public static class LLMExtensions
{
    public static ILLM Add(this ILLM pipeline, ILLM layer)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(layer);
        if (pipeline is ILayer<ILLM> head && layer is ILayer<ILLM> next) { next.Attach(head.Inner); head.Attach(layer); return pipeline; }
        if (layer is ILayer<ILLM> l) l.Attach(pipeline);
        return layer;
    }

    public static TTarget? Find<TTarget>(this ILLM? llm, Action<TTarget>? configure = null) where TTarget : class
    {
        for (var curr = llm; curr != null; curr = curr is ILayer<ILLM> l ? l.Inner : null)
            if (curr is TTarget match) { configure?.Invoke(match); return match; }
        return null;
    }
}


// ============================================================================
// FILE: AgentCore/LLM/LLMLayer.cs (15 code lines, 19 total)
// ============================================================================

using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.LLM;

public class LLMLayer(ILLM? inner = null) : ILLM, ILayer<ILLM>
{
    public ILLM Inner { get; private set; } = inner!;

    public void Attach(ILLM inner) => Inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public virtual IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        CancellationToken ct = default)
        => Inner.GenerateAsync(messages, tools, responseSchema, ct);
}


// ============================================================================
// FILE: AgentCore/LLM/Schema/JsonSchema.cs (28 code lines, 39 total)
// ============================================================================

using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentCore.LLM.Schema;

public sealed class JsonSchema
{
    private readonly JsonObject _schema;
    private readonly string[] _parameterNames;
    private string? _cachedJson;

    public JsonSchema(JsonObject schema)
    {
        _schema = schema ?? throw new ArgumentNullException(nameof(schema));

        var props = _schema["properties"] as JsonObject;
        _parameterNames = props?.Select(p => p.Key).ToArray() ?? Array.Empty<string>();
    }

    public IReadOnlyList<string> ParameterNames => _parameterNames;

    public IReadOnlyList<string> Validate(JsonNode? node, string path = "")
        => _schema.Validate(node, path);

    public void WriteTo(Utf8JsonWriter writer)
        => _schema.WriteTo(writer);

    public JsonNode ToJsonNode() => _schema.DeepClone();

    public JsonElement ToJsonElement()
    {
        using var document = JsonDocument.Parse(_schema.ToJsonString());
        return document.RootElement.Clone();
    }

    public override string ToString() => _cachedJson ??= _schema.ToString();

    public static JsonSchema For<T>() => typeof(T).GetSchemaForType();
}


// ============================================================================
// FILE: AgentCore/LLM/Schema/JsonSchemaBuilder.cs (50 code lines, 56 total)
// ============================================================================

using System.Text.Json.Nodes;

namespace AgentCore.LLM.Schema;

public static class JsonSchemaConstants
{
    public const string TypeKey = "type";
    public const string PropertiesKey = "properties";
    public const string RequiredKey = "required";
    public const string DescriptionKey = "description";
    public const string EnumKey = "enum";
    public const string AdditionalPropertiesKey = "additionalProperties";
    public const string ItemsKey = "items";
    public const string DefaultKey = "default";
}

public class JsonSchemaBuilder
{
    private readonly JsonObject _schema;

    public JsonSchemaBuilder()
    {
        _schema = new JsonObject();
    }

    public JsonSchemaBuilder(JsonSchema existingSchema)
    {
        ArgumentNullException.ThrowIfNull(existingSchema);
        _schema = (JsonObject)existingSchema.ToJsonNode();
    }

    public JsonSchemaBuilder Type(string type) { _schema[JsonSchemaConstants.TypeKey] = type; return this; }
    public JsonSchemaBuilder Type<T>() { _schema[JsonSchemaConstants.TypeKey] = typeof(T).MapClrTypeToJsonType(); return this; }
    public JsonSchemaBuilder Description(string description) { if (!string.IsNullOrWhiteSpace(description)) _schema[JsonSchemaConstants.DescriptionKey] = description; return this; }
    public JsonSchemaBuilder Enum(string[] values) { _schema[JsonSchemaConstants.EnumKey] = new JsonArray(values.Select(v => JsonValue.Create(v)).ToArray()); return this; }
    public JsonSchemaBuilder AdditionalProperties(bool allow) { _schema[JsonSchemaConstants.AdditionalPropertiesKey] = allow; return this; }
    public JsonSchemaBuilder AdditionalProperties(JsonSchema additionalProps) { _schema[JsonSchemaConstants.AdditionalPropertiesKey] = additionalProps.ToJsonNode(); return this; }
    public JsonSchemaBuilder Items(JsonSchema items) { _schema[JsonSchemaConstants.ItemsKey] = items.ToJsonNode(); return this; }
    public JsonSchemaBuilder AddProperty(string name, JsonSchema schema, bool required = true)
    {
        if (!_schema.ContainsKey(JsonSchemaConstants.PropertiesKey))
            _schema[JsonSchemaConstants.PropertiesKey] = new JsonObject();
        ((JsonObject)_schema[JsonSchemaConstants.PropertiesKey]!)[name] = schema.ToJsonNode();
        if (required)
        {
            if (!_schema.ContainsKey(JsonSchemaConstants.RequiredKey))
                _schema[JsonSchemaConstants.RequiredKey] = new JsonArray();
            ((JsonArray)_schema[JsonSchemaConstants.RequiredKey]!).Add(name);
        }
        return this;
    }
    public JsonSchemaBuilder Properties(JsonObject properties) { _schema[JsonSchemaConstants.PropertiesKey] = properties; return this; }
    public JsonSchemaBuilder Required(JsonArray required) { if (required?.Count > 0) _schema[JsonSchemaConstants.RequiredKey] = required; return this; }
    public JsonObject BuildObject() => _schema;
    public JsonSchema Build() => new JsonSchema(_schema);
}


// ============================================================================
// FILE: AgentCore/LLM/Schema/JsonSchemaExtensions.cs (169 code lines, 200 total)
// ============================================================================

using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentCore.LLM.Schema;

public static class JsonSchemaExtensions
{
    private static readonly ConcurrentDictionary<Type, JsonObject> _schemaCache = new();

    public static JsonSchema GetSchemaFor<T>() => typeof(T).GetSchemaForType();

    public static JsonSchema GetSchemaForType(this Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (_schemaCache.TryGetValue(type, out var cached)) return new JsonSchema((JsonObject)cached.DeepClone());
        var result = BuildSubSchema(type, []);
        _schemaCache.TryAdd(type, (JsonObject)result.DeepClone());
        return new JsonSchema(result);
    }

    private static JsonObject BuildSubSchema(Type type, HashSet<Type> visited)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsEnum)
        {
            var typeDesc = type.GetCustomAttribute<DescriptionAttribute>()?.Description;
            return new JsonSchemaBuilder()
                .Type<string>()
                .Enum(Enum.GetNames(type))
                .Description(typeDesc ?? $"One of: {string.Join(", ", Enum.GetNames(type))}")
                .BuildObject();
        }

        if (type.IsSimpleType())
            return new JsonSchemaBuilder().Type(type.MapClrTypeToJsonType()).BuildObject();

        if (type.IsArray)
            return new JsonSchemaBuilder().Type<Array>().Items(new JsonSchema(BuildSubSchema(type.GetElementType()!, visited))).BuildObject();

        if (typeof(IEnumerable).IsAssignableFrom(type) && type.IsGenericType)
            return new JsonSchemaBuilder().Type<Array>().Items(new JsonSchema(BuildSubSchema(type.GetGenericArguments()[0], visited))).BuildObject();

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) && type.GetGenericArguments()[0] == typeof(string))
            return new JsonSchemaBuilder().Type<Object>().AdditionalProperties(new JsonSchema(BuildSubSchema(type.GetGenericArguments()[1], visited))).BuildObject();

        if (visited.Contains(type))
            return new JsonSchemaBuilder().Type<object>().BuildObject();

        visited.Add(type);

        var props = new JsonObject();
        var required = new JsonArray();

        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetCustomAttribute<JsonIgnoreAttribute>() != null) continue;

            var propType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            var propSchema = BuildSubSchema(propType, visited);

            if (prop.GetCustomAttribute<DescriptionAttribute>() is { } descAttr && !string.IsNullOrEmpty(descAttr.Description))
                propSchema[JsonSchemaConstants.DescriptionKey] = descAttr.Description;

            if (prop.GetCustomAttribute<DefaultValueAttribute>() is { } dv)
                propSchema[JsonSchemaConstants.DefaultKey] = JsonSerializer.SerializeToNode(dv.Value!);

            props[prop.Name] = propSchema;
            if (!prop.IsOptional()) required.Add(prop.Name);
        }

        return new JsonSchemaBuilder()
            .Type<object>()
            .Properties(props)
            .Required(required)
            .AdditionalProperties(false)
            .BuildObject();
    }

    private static bool IsOptional(this PropertyInfo prop)
        => Nullable.GetUnderlyingType(prop.PropertyType) != null
        || prop.GetCustomAttribute<DefaultValueAttribute>() != null
        || IsNullableReference(prop);

    private static bool IsNullableReference(PropertyInfo prop)
    {
        return new NullabilityInfoContext().Create(prop).WriteState == NullabilityState.Nullable;
    }

    public static bool IsSimpleType(this Type type) =>
        type.IsPrimitive || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(Guid);

    public static string MapClrTypeToJsonType(this Type type)
    {
        if (type == null) throw new ArgumentNullException(nameof(type));
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsEnum) return "string";
        if (type == typeof(string) || type == typeof(char)) return "string";
        if (type == typeof(bool)) return "boolean";
        if (type == typeof(float) || type == typeof(double) || type == typeof(decimal)) return "number";
        if (type == typeof(void) || type == typeof(DBNull)) return "null";
        if (type.IsArray || typeof(IEnumerable).IsAssignableFrom(type) && type != typeof(string)) return "array";
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte) ||
            type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte))
            return "integer";
        return "object";
    }

    public static List<string> Validate(this JsonObject schema, JsonNode? node, string path = "")
    {
        var errors = new List<string>();

        if (node == null)
        {
            if (schema["required"] is JsonArray arr && arr.Count > 0)
                errors.Add(string.IsNullOrEmpty(path) ? "Value required but missing." : $"Value required at '{path}' but missing.");
            return errors;
        }

        var type = schema["type"]?.ToString();
        var kind = node.GetValueKind();

        switch (type)
        {
            case "string":
                if (kind != JsonValueKind.String)
                    errors.Add(string.IsNullOrEmpty(path) ? $"Expected string, got {kind}." : $"Expected string at '{path}', got {kind}.");
                break;
            case "integer":
                if (kind != JsonValueKind.Number)
                    errors.Add(string.IsNullOrEmpty(path) ? $"Expected integer, got {kind}." : $"Expected integer at '{path}', got {kind}.");
                break;
            case "number":
                if (kind != JsonValueKind.Number)
                    errors.Add(string.IsNullOrEmpty(path) ? $"Expected number, got {kind}." : $"Expected number at '{path}', got {kind}.");
                break;
            case "boolean":
                if (kind != JsonValueKind.True && kind != JsonValueKind.False)
                    errors.Add(string.IsNullOrEmpty(path) ? $"Expected boolean, got {kind}." : $"Expected boolean at '{path}', got {kind}.");
                break;
            case "array":
                if (kind != JsonValueKind.Array)
                    errors.Add(string.IsNullOrEmpty(path) ? $"Expected array, got {kind}." : $"Expected array at '{path}', got {kind}.");
                else if (schema["items"] is JsonObject itemSchema)
                    for (int i = 0; i < node.AsArray().Count; i++)
                        errors.AddRange(itemSchema.Validate(node.AsArray()[i], $"{path}[{i}]"));
                break;
            case "object":
                if (kind != JsonValueKind.Object)
                    errors.Add(string.IsNullOrEmpty(path) ? $"Expected object, got {kind}." : $"Expected object at '{path}', got {kind}.");
                else if (schema["properties"] is JsonObject props)
                {
                    var objNode = node.AsObject();
                    foreach (var kvp in props)
                    {
                        var key = kvp.Key;
                        var childSchema = kvp.Value as JsonObject;

                        if (!objNode.ContainsKey(key))
                        {
                            if (schema["required"] is JsonArray reqArr && reqArr.Any(r => r?.ToString() == key))
                            {
                                var msg = string.IsNullOrEmpty(path) ? $"Missing required parameter '{key}'." : $"Missing required field '{key}' at '{path}'.";
                                errors.Add(msg);
                            }
                        }
                        else
                        {
                            if (childSchema != null)
                                errors.AddRange(childSchema.Validate(objNode[key], $"{path}.{key}".Trim('.')));
                        }
                    }

                    if (schema[JsonSchemaConstants.AdditionalPropertiesKey] is JsonValue ap
                        && ap.GetValue<bool>() == false)
                    {
                        var schemaKeys = props.Select(p => p.Key).ToHashSet();
                        foreach (var key in objNode.Select(k => k.Key))
                        {
                            if (!schemaKeys.Contains(key))
                            {
                                errors.Add(string.IsNullOrEmpty(path)
                                    ? $"Unknown parameter '{key}'. Expected parameters: [{string.Join(", ", schemaKeys)}]."
                                    : $"Unknown property '{key}' at '{path}'. Expected properties: [{string.Join(", ", schemaKeys)}].");
                            }
                        }
                    }
                }
                break;
        }

        return errors;
    }
}


// ============================================================================
// FILE: AgentCore/MessageEvents.cs (23 code lines, 26 total)
// ============================================================================

using AgentCore.LLM.Chat;

namespace AgentCore;

public interface IMessageEvent { string? Id => null; } 
public sealed record MessageStart(Role Role = Role.Assistant, string? Id = null) : IMessageEvent;
public sealed record MessageDelta(string? Id = null, IContentEvent? Content = null, IMetadata? Metadata = null) : IMessageEvent;
public sealed record MessageEnd(string? Id = null) : IMessageEvent;

public interface IContentEvent { int Index => 0; }
public interface IToolResultContentEvent : IContentEvent;
public interface IContentStart : IContentEvent;
public interface IContentDelta : IContentEvent;
public interface IContentEnd : IContentEvent; 
public sealed record TextStart(int Index = 0) : IContentStart, IToolResultContentEvent;
public sealed record TextDelta(int Index, string Text) : IContentDelta, IToolResultContentEvent;
public sealed record TextEnd(int Index = 0) : IContentEnd, IToolResultContentEvent;  
public sealed record ReasoningStart(int Index = 0) : IContentStart;
public sealed record ReasoningDelta(int Index, string Thought) : IContentDelta;
public sealed record ReasoningEnd(int Index = 0) : IContentEnd; 
public sealed record ToolCallStart(int Index, string Id, string Name) : IContentStart;
public sealed record ToolCallDelta(int Index, string Arguments) : IContentDelta;
public sealed record ToolCallEnd(int Index = 0) : IContentEnd;
public sealed record ToolResultStart(int Index, string ToolCallId) : IContentStart;
public sealed record ToolResultDelta(int Index, IToolResultContentEvent Content) : IContentDelta;
public sealed record ToolResultEnd(int Index = 0, bool IsError = false) : IContentEnd;


// ============================================================================
// FILE: AgentCore/Tool/Toolbox.cs (122 code lines, 140 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AgentCore.Tool;
public sealed record ToolDefinition(
    string Name,
    string Description,
    JsonSchema ParametersSchema,
    IReadOnlyList<IMetadata>? Metadata = null);

public interface ITool
{
    ToolDefinition Definition { get; }
    IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(JsonObject arguments, CancellationToken ct = default);
}
public interface IToolbox
{
    ValueTask<IReadOnlyList<ITool>> GetToolsAsync(CancellationToken ct = default);
    IAsyncEnumerable<IMessageEvent> ExecuteAsync(IReadOnlyList<ToolCall> calls, CancellationToken ct = default);
}

public sealed class Toolbox : IToolbox
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ITool> _tools;

    public IReadOnlyList<ITool> Tools => _tools.Values.ToArray();
    public ValueTask<IReadOnlyList<ITool>> GetToolsAsync(CancellationToken ct = default) => new(_tools.Values.ToArray());
    public ILogger Logger { get; }
    public bool ParallelExecution { get; }
    public int? MaxConcurrency { get; }
    public TimeSpan? Timeout { get; }

    public Toolbox(
        IEnumerable<ITool>? tools = null,
        ILogger<Toolbox>? logger = null,
        bool parallel = true,
        int? maxConcurrency = null,
        TimeSpan? timeout = null)
    {
        Logger = logger ?? NullLogger<Toolbox>.Instance;
        ParallelExecution = parallel;
        MaxConcurrency = maxConcurrency;
        Timeout = timeout;
        _tools = new System.Collections.Concurrent.ConcurrentDictionary<string, ITool>(StringComparer.OrdinalIgnoreCase);
        if (tools != null)
        {
            foreach (var t in tools)
                _tools[t.Definition.Name] = t;
        }
    }

    public void Add(IEnumerable<ITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var t in tools)
            _tools[t.Definition.Name] = t;
    }


    public async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (calls is not { Count: > 0 }) yield break;

        var messageId = Guid.NewGuid().ToString("N");
        yield return new MessageStart(Role.Tool, Id: messageId);

        var channel = Channel.CreateUnbounded<IMessageEvent>();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = ParallelExecution ? (MaxConcurrency is > 0 and int max ? max : -1) : 1,
            CancellationToken = ct
        };

        _ = Parallel.ForEachAsync(calls.Select((call, index) => (call, index)), options, (item, token) => new ValueTask(ExecuteCallAsync(item.call, item.index, messageId, channel.Writer, token)))
            .ContinueWith(t => channel.Writer.TryComplete(t.Exception?.InnerException));

        await foreach (var evt in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return evt;

        yield return new MessageEnd(Id: messageId);
    }

    private async Task ExecuteCallAsync(ToolCall call, int index, string messageId, ChannelWriter<IMessageEvent> writer, CancellationToken ct)
    {
        var (args, parseError) = call.ParseArguments();
        if (parseError != null || string.IsNullOrWhiteSpace(call.Name) || !_tools.TryGetValue(call.Name, out var tool))
        {
            var err = parseError ?? (string.IsNullOrWhiteSpace(call.Name) ? "Tool name cannot be empty." : $"Tool '{call.Name}' not registered.");
            await writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResult(call.Id, [Fail(call.Name, err)], isError: true)), ct).ConfigureAwait(false);
            return;
        }

        if (tool.Definition.ParametersSchema.Validate(args!) is { Count: > 0 } errors)
        {
            await writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResult(call.Id, [Fail(call.Name, string.Join("; ", errors))], isError: true)), ct).ConfigureAwait(false);
            return;
        }

        using var cts = Timeout > TimeSpan.Zero ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        cts?.CancelAfter(Timeout!.Value);

        bool isError = false;
        await writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultStart(index, call.Id)), ct).ConfigureAwait(false);
        try
        {
            await foreach (var evt in tool.InvokeStreamingAsync(args!, cts?.Token ?? ct).ConfigureAwait(false))
            {
                if (evt is IToolResultContentEvent e)
                    await writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultDelta(index, e)), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts?.IsCancellationRequested == true && !ct.IsCancellationRequested)
        {
            isError = true;
            await writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultDelta(index, Fail(call.Name, $"Tool execution timed out after {Timeout!.Value.TotalSeconds}s."))), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            isError = true;
            Logger.LogError(ex, "Tool '{Tool}' failed: {Error}", call.Name, ex.GetBaseException().Message);
            await writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultDelta(index, Fail(call.Name, ex.GetBaseException().Message))), ct).ConfigureAwait(false);
        }
        await writer.WriteAsync(new MessageDelta(messageId, Content: new ToolResultEnd(index, IsError: isError)), ct).ConfigureAwait(false);
    }

    private Text Fail(string name, string message)
    {
        Logger.LogWarning("Tool '{Tool}' error: {Error}", name, message);
        return new Text($"Error calling tool '{name}': {message}");
    }
}


// ============================================================================
// FILE: AgentCore/Tool/ToolboxExtensions.cs (38 code lines, 43 total)
// ============================================================================

namespace AgentCore.Tool;

public static class ToolboxExtensions
{
    public static async ValueTask<IReadOnlyList<ToolDefinition>> GetDefinitionsAsync(this IToolbox toolbox, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        var tools = await toolbox.GetToolsAsync(ct).ConfigureAwait(false);
        return tools.Select(t => t.Definition).ToArray();
    }

    public static IToolbox AddTool(this IToolbox toolbox, ITool tool)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(tool);
        toolbox.Find<Toolbox>()?.Add([tool]);
        return toolbox;
    }

    public static IToolbox AddTool(this IToolbox toolbox, IEnumerable<ITool> tools)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(tools);
        toolbox.Find<Toolbox>()?.Add(tools);
        return toolbox;
    }

    public static IToolbox Add(this IToolbox pipeline, IToolbox layer)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(layer);
        if (pipeline is ILayer<IToolbox> head && layer is ILayer<IToolbox> next) { next.Attach(head.Inner); head.Attach(layer); return pipeline; }
        if (layer is ILayer<IToolbox> l) l.Attach(pipeline);
        return layer;
    }

    public static TTarget? Find<TTarget>(this IToolbox? toolbox, Action<TTarget>? configure = null) where TTarget : class
    {
        for (var curr = toolbox; curr != null; curr = curr is ILayer<IToolbox> l ? l.Inner : null)
            if (curr is TTarget match) { configure?.Invoke(match); return match; }
        return null;
    }
}


// ============================================================================
// FILE: AgentCore/Tool/ToolboxLayer.cs (13 code lines, 18 total)
// ============================================================================

using AgentCore.LLM.Chat;

namespace AgentCore.Tool;

public class ToolboxLayer(IToolbox? inner = null) : IToolbox, ILayer<IToolbox>
{
    public IToolbox Inner { get; private set; } = inner!;

    public void Attach(IToolbox inner) => Inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public virtual ValueTask<IReadOnlyList<ITool>> GetToolsAsync(CancellationToken ct = default)
        => Inner != null ? Inner.GetToolsAsync(ct) : new(Array.Empty<ITool>());

    public virtual IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        CancellationToken ct = default)
        => Inner.ExecuteAsync(calls, ct);
}


// ============================================================================
// FILE: AgentCore/Tool/Tools/MethodTool.cs (110 code lines, 131 total)
// ============================================================================

using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentCore.Tool.Tools;

[AttributeUsage(AttributeTargets.Method)]
public sealed class ToolAttribute(string? name = null, string? description = null) : Attribute
{
    public string? Name { get; } = name;
    public string? Description { get; } = description;
}

/// <summary>
/// An <see cref="ITool"/> that wraps any C# method via <see cref="MethodInfo"/> + optional target instance.
/// </summary>
public sealed class MethodTool : ITool
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: true) }
    };

    private readonly MethodInvoker _invoker;
    private readonly object? _target;
    private readonly ParameterInfo[] _parameters;
    private readonly Func<Task, object?>? _taskResultGetter;

    public ToolDefinition Definition { get; }

    public MethodTool(MethodInfo method, object? target = null, string? name = null, string? description = null, IEnumerable<IMetadata>? extraMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (!method.IsStatic && target == null)
            throw new ArgumentException("Instance methods require a target instance.", nameof(target));

        _invoker = MethodInvoker.Create(method);
        _target = target;
        _parameters = method.GetParameters();

        var metadata = method.GetCustomAttributes().OfType<IMetadata>().Concat(extraMetadata ?? []).ToList();
        Definition = new(GetName(method, name), GetDescription(method, description), BuildSchema(method), metadata.Count > 0 ? metadata : null);

        if (typeof(Task).IsAssignableFrom(method.ReturnType) && method.ReturnType.IsGenericType)
        {
            var taskParam = Expression.Parameter(typeof(Task), "task");
            var castTask = Expression.Convert(taskParam, method.ReturnType);
            var propAccess = Expression.Property(castTask, "Result");
            var castResult = Expression.Convert(propAccess, typeof(object));
            _taskResultGetter = Expression.Lambda<Func<Task, object?>>(castResult, taskParam).Compile();
        }
    }

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        JsonObject arguments,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var args = _parameters.Length == 0 ? [] : new object?[_parameters.Length];
        for (int i = 0; i < _parameters.Length; i++)
        {
            var p = _parameters[i];
            args[i] = p.ParameterType == typeof(CancellationToken) ? ct : GetParameterValue(arguments, p);
        }

        var result = _invoker.Invoke(_target, args);

        if (result is Task task)
        {
            await task.ConfigureAwait(false);
            result = _taskResultGetter != null
                ? _taskResultGetter(task)
                : (task.GetType().IsGenericType ? task.GetType().GetProperty("Result")?.GetValue(task) : null);
        }

        var contents = ToContentList(result);
        for (int i = 0; i < contents.Count; i++)
            yield return contents[i];
    }

    private static object? GetParameterValue(JsonObject obj, ParameterInfo p)
    {
        if (obj.TryGetPropertyValue(p.Name!, out var node) && node != null)
            return JsonSerializer.Deserialize(node, p.ParameterType, JsonOptions);

        return p.HasDefaultValue ? p.DefaultValue : (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null);
    }

    private static IReadOnlyList<IContent> ToContentList(object? raw) => raw switch
    {
        null => [new Text(string.Empty)],
        IContent c => [c],
        IReadOnlyList<IContent> list => list,
        IEnumerable<IContent> enumContents => enumContents.ToList(),
        string s => [new Text(s)],
        _ => [new Text(JsonSerializer.Serialize(raw))]
    };

    private static string GetName(MethodInfo method, string? name) =>
        !string.IsNullOrWhiteSpace(name) ? name : method.GetCustomAttribute<ToolAttribute>()?.Name ?? method.Name;

    private static string GetDescription(MethodInfo method, string? description) =>
        description
        ?? method.GetCustomAttribute<ToolAttribute>()?.Description
        ?? method.GetCustomAttribute<DescriptionAttribute>()?.Description
        ?? GetName(method, null);

    private static JsonSchema BuildSchema(MethodInfo method)
    {
        var builder = new JsonSchemaBuilder().Type<object>().AdditionalProperties(false);
        builder.Properties(new JsonObject());

        foreach (var p in method.GetParameters())
        {
            if (p.ParameterType == typeof(CancellationToken)) continue;
            var desc = p.GetCustomAttribute<DescriptionAttribute>()?.Description ?? p.Name!;
            var paramSchema = new JsonSchemaBuilder(p.ParameterType.GetSchemaForType()).Description(desc).Build();
            builder.AddProperty(p.Name!, paramSchema, required: !p.IsOptional);
        }

        return builder.Build();
    }
}


// ============================================================================
// FILE: AgentCore/Tool/Tools/MethodToolExtensions.cs (27 code lines, 34 total)
// ============================================================================

using AgentCore.LLM.Chat;
using System.Reflection;

namespace AgentCore.Tool.Tools;

public static class MethodToolExtensions
{
    public static IToolbox AddTool<T>(this IToolbox toolbox, params IMetadata[] metadata)
        => toolbox.AddTool(typeof(T), null, metadata);

    public static IToolbox AddTool(this IToolbox toolbox, object instance, params IMetadata[] metadata)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(instance);
        if (instance is ITool tool)
            return toolbox.AddTool([tool]);
        if (instance is IEnumerable<ITool> tools)
            return toolbox.AddTool(tools);

        return toolbox.AddTool(instance.GetType(), instance, metadata);
    }

    private static IToolbox AddTool(this IToolbox toolbox, Type type, object? target, IMetadata[] metadata)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        var flags = BindingFlags.Public | BindingFlags.Static | (target != null ? BindingFlags.Instance : 0);

        var tools = type.GetMethods(flags)
            .Where(m => m.GetCustomAttribute<ToolAttribute>() != null)
            .Select(m => (ITool)new MethodTool(m, m.IsStatic ? null : target, extraMetadata: metadata));

        return toolbox.AddTool(tools);
    }
}


// ============================================================================
// FILE: research/runs/agentcore_T02/TelemetryLayer.cs (172 code lines, 196 total)
// ============================================================================

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AgentCore;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCoreT02;

public record TelemetryRecord(
    string Category,
    string Phase,
    DateTimeOffset Timestamp,
    TimeSpan? Duration,
    int? Tokens,
    string? CallerId,
    string? Status,
    string? SanitizedPayload);

public static class SecretSanitizer
{
    private static readonly Regex SecretRegex = new(
        @"(?i)(api[_-]?key|password|secret|bearer\s+|token)["":\s=]+([A-Za-z0-9_\-\.]{8,})",
        RegexOptions.Compiled);

    public static string Sanitize(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        return SecretRegex.Replace(input, "$1: [REDACTED]");
    }
}

public sealed class TelemetryLLMLayer(
    ILLM? inner = null,
    Action<TelemetryRecord>? onEvent = null,
    string? callerId = "default_caller") : LLMLayer(inner)
{
    private readonly Action<TelemetryRecord>? _onEvent = onEvent;
    private readonly string? _callerId = callerId;

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var rawPayload = string.Join(" ", messages.Select(m => string.Join(" ", m.Contents.Select(c => c is Text t ? t.Value : c.ToString()))));
        var sanitizedPayload = SecretSanitizer.Sanitize(rawPayload);

        _onEvent?.Invoke(new TelemetryRecord(
            "LLM",
            "Start",
            DateTimeOffset.UtcNow,
            null,
            null,
            _callerId,
            "Started",
            sanitizedPayload));

        var sw = Stopwatch.StartNew();
        var tokenCount = 0;
        var hasError = false;

        IAsyncEnumerator<IMessageEvent>? enumerator = null;
        try
        {
            enumerator = Inner.GenerateAsync(messages, tools, responseSchema, ct).GetAsyncEnumerator(ct);

            while (true)
            {
                bool hasNext;
                IMessageEvent? item = null;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    if (hasNext) item = enumerator.Current;
                }
                catch
                {
                    hasError = true;
                    throw;
                }

                if (!hasNext) break;

                if (item is Message m && m.Metadata.Get<TokenUsage>() is { } usage)
                {
                    tokenCount = usage.TotalTokens;
                }
                else if (item is MessageDelta md && md.Content is TextDelta td)
                {
                    tokenCount += Math.Max(1, td.Text.Length / 4);
                }
                else if (item is MessageDelta md2 && md2.Content is Text t)
                {
                    tokenCount += Math.Max(1, t.Value.Length / 4);
                }

                yield return item!;
            }
        }
        finally
        {
            sw.Stop();
            if (enumerator != null) await enumerator.DisposeAsync().ConfigureAwait(false);

            _onEvent?.Invoke(new TelemetryRecord(
                "LLM",
                "End",
                DateTimeOffset.UtcNow,
                sw.Elapsed,
                tokenCount,
                _callerId,
                hasError ? "Error" : "Success",
                null));
        }
    }
}

public sealed class TelemetryToolboxLayer(
    IToolbox? inner = null,
    Action<TelemetryRecord>? onEvent = null,
    string? callerId = "default_caller") : ToolboxLayer(inner)
{
    private readonly Action<TelemetryRecord>? _onEvent = onEvent;
    private readonly string? _callerId = callerId;

    public override async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var rawPayload = string.Join("; ", calls.Select(c => $"{c.Name}:{c.Arguments}"));
        var sanitized = SecretSanitizer.Sanitize(rawPayload);

        _onEvent?.Invoke(new TelemetryRecord(
            "Tool",
            "Start",
            DateTimeOffset.UtcNow,
            null,
            null,
            _callerId,
            "Started",
            sanitized));

        var sw = Stopwatch.StartNew();
        var hasError = false;

        IAsyncEnumerator<IMessageEvent>? enumerator = null;
        try
        {
            enumerator = Inner.ExecuteAsync(calls, ct).GetAsyncEnumerator(ct);

            while (true)
            {
                bool hasNext;
                IMessageEvent? item = null;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    if (hasNext) item = enumerator.Current;
                }
                catch
                {
                    hasError = true;
                    throw;
                }

                if (!hasNext) break;

                if (item is MessageDelta md && md.Content is ToolResult tr && tr.IsError)
                {
                    hasError = true;
                }

                yield return item!;
            }
        }
        finally
        {
            sw.Stop();
            if (enumerator != null) await enumerator.DisposeAsync().ConfigureAwait(false);

            _onEvent?.Invoke(new TelemetryRecord(
                "Tool",
                "End",
                DateTimeOffset.UtcNow,
                sw.Elapsed,
                null,
                _callerId,
                hasError ? "Failed" : "Success",
                null));
        }
    }
}


// ============================================================================
// FILE: research/runs/agentcore_T04/CacheLayer.cs (70 code lines, 82 total)
// ============================================================================

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using AgentCore;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCoreT04;

public record CacheEntry(DateTimeOffset Timestamp, IReadOnlyList<IMessageEvent> Events);

public sealed class CacheLayer(
    ILLM? inner = null,
    TimeSpan? ttl = null,
    ConcurrentDictionary<string, CacheEntry>? cacheStore = null) : LLMLayer(inner)
{
    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = cacheStore ?? new();

    public int CacheHitCount { get; private set; }
    public int CacheMissCount { get; private set; }

    public static string DeriveCacheKey(IReadOnlyList<Message> messages, IReadOnlyList<ToolDefinition>? tools = null)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            sb.Append((int)m.Role).Append(':');
            foreach (var c in m.Contents)
            {
                if (c is Text t) sb.Append(t.Value);
                else sb.Append(c);
            }
            sb.Append(';');
        }

        if (tools is { Count: > 0 })
        {
            sb.Append("#TOOLS:");
            foreach (var tool in tools)
            {
                sb.Append(tool.Name).Append(':').Append(tool.Description).Append(';');
            }
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hashBytes);
    }

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var key = DeriveCacheKey(messages, tools);

        if (_cache.TryGetValue(key, out var entry) && (DateTimeOffset.UtcNow - entry.Timestamp) < _ttl)
        {
            CacheHitCount++;
            foreach (var evt in entry.Events)
            {
                yield return evt;
            }
            yield break;
        }

        CacheMissCount++;
        var recordedEvents = new List<IMessageEvent>();

        await foreach (var evt in Inner.GenerateAsync(messages, tools, responseSchema, ct).ConfigureAwait(false))
        {
            recordedEvents.Add(evt);
            yield return evt;
        }

        _cache[key] = new CacheEntry(DateTimeOffset.UtcNow, recordedEvents);
    }
}


// ============================================================================
// FILE: research/runs/agentcore_T05/RateLimitLayer.cs (121 code lines, 136 total)
// ============================================================================

using System.Diagnostics;
using System.Runtime.CompilerServices;
using AgentCore;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCoreT05;

public class RateLimitExceededException(string message) : Exception(message);

public sealed class TokenBucket
{
    private readonly double _capacity;
    private readonly double _refillPerSecond;
    private double _tokens;
    private long _lastRefillTicks;
    private readonly object _lock = new();

    public TokenBucket(double capacity, double refillPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(refillPerSecond);
        _capacity = capacity;
        _refillPerSecond = refillPerSecond;
        _tokens = capacity;
        _lastRefillTicks = Stopwatch.GetTimestamp();
    }

    public double AvailableTokens
    {
        get
        {
            lock (_lock)
            {
                RefillLocked();
                return _tokens;
            }
        }
    }

    public bool TryConsume(double count = 1.0)
    {
        lock (_lock)
        {
            RefillLocked();
            if (_tokens >= count)
            {
                _tokens -= count;
                return true;
            }
            return false;
        }
    }

    public async Task<bool> ConsumeAsync(double count = 1.0, TimeSpan maxWait = default, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delayNeeded;
            lock (_lock)
            {
                RefillLocked();
                if (_tokens >= count)
                {
                    _tokens -= count;
                    return true;
                }

                var deficit = count - _tokens;
                var secondsNeeded = deficit / _refillPerSecond;
                delayNeeded = TimeSpan.FromSeconds(secondsNeeded);

                if (maxWait != TimeSpan.Zero && delayNeeded > maxWait)
                {
                    return false;
                }
            }

            if (delayNeeded > TimeSpan.Zero)
            {
                await Task.Delay(delayNeeded, ct).ConfigureAwait(false);
            }
        }
        return false;
    }

    private void RefillLocked()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsedSeconds = (now - _lastRefillTicks) / (double)Stopwatch.Frequency;
        _lastRefillTicks = now;

        _tokens = Math.Min(_capacity, _tokens + (elapsedSeconds * _refillPerSecond));
    }
}

public sealed class RateLimitLayer(
    TokenBucket bucket,
    bool blocking = true,
    TimeSpan maxWait = default,
    ILLM? inner = null) : LLMLayer(inner)
{
    private readonly TokenBucket _bucket = bucket ?? throw new ArgumentNullException(nameof(bucket));
    private readonly bool _blocking = blocking;
    private readonly TimeSpan _maxWait = maxWait;

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!_blocking)
        {
            if (!_bucket.TryConsume(1.0))
            {
                throw new RateLimitExceededException("Rate limit burst capacity exceeded (non-blocking).");
            }
        }
        else
        {
            var consumed = await _bucket.ConsumeAsync(1.0, _maxWait, ct).ConfigureAwait(false);
            if (!consumed)
            {
                throw new RateLimitExceededException($"Rate limit exceeded: queue wait time exceeds {_maxWait.TotalMilliseconds}ms.");
            }
        }

        await foreach (var evt in Inner.GenerateAsync(messages, tools, responseSchema, ct).ConfigureAwait(false))
        {
            yield return evt;
        }
    }
}


// ============================================================================
// FILE: research/runs/agentcore_T06/GuardrailLayer.cs (80 code lines, 89 total)
// ============================================================================

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AgentCore;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCoreT06;

public record ValidationDiagnostic(
    string Target,
    string RuleName,
    string ViolatingValue,
    string Reason,
    DateTimeOffset Timestamp);

public class ValidationException(string message, ValidationDiagnostic diagnostic) : Exception(message)
{
    public ValidationDiagnostic Diagnostic { get; } = diagnostic;
}

public sealed class InputGuardrailLLMLayer(
    Func<string, (bool IsValid, string Rule, string Reason)> promptValidator,
    Action<ValidationDiagnostic>? onDiagnostic = null,
    ILLM? inner = null) : LLMLayer(inner)
{
    private readonly Func<string, (bool IsValid, string Rule, string Reason)> _validator =
        promptValidator ?? throw new ArgumentNullException(nameof(promptValidator));
    private readonly Action<ValidationDiagnostic>? _onDiagnostic = onDiagnostic;

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                var text = content is Text t ? t.Value : content.ToString() ?? string.Empty;
                var (isValid, rule, reason) = _validator(text);
                if (!isValid)
                {
                    var diag = new ValidationDiagnostic("Prompt", rule, text, reason, DateTimeOffset.UtcNow);
                    _onDiagnostic?.Invoke(diag);
                    throw new ValidationException($"Input validation rejected prompt: {reason}", diag);
                }
            }
        }

        await foreach (var evt in Inner.GenerateAsync(messages, tools, responseSchema, ct).ConfigureAwait(false))
        {
            yield return evt;
        }
    }
}

public sealed class ToolArgumentGuardrailLayer(
    Func<ToolCall, (bool IsValid, string Rule, string Reason)> toolValidator,
    Action<ValidationDiagnostic>? onDiagnostic = null,
    IToolbox? inner = null) : ToolboxLayer(inner)
{
    private readonly Func<ToolCall, (bool IsValid, string Rule, string Reason)> _validator =
        toolValidator ?? throw new ArgumentNullException(nameof(toolValidator));
    private readonly Action<ValidationDiagnostic>? _onDiagnostic = onDiagnostic;

    public override async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var call in calls)
        {
            var (isValid, rule, reason) = _validator(call);
            if (!isValid)
            {
                var diag = new ValidationDiagnostic(call.Name, rule, call.Arguments, reason, DateTimeOffset.UtcNow);
                _onDiagnostic?.Invoke(diag);
                throw new ValidationException($"Tool argument validation failed for '{call.Name}': {reason}", diag);
            }
        }

        await foreach (var evt in base.ExecuteAsync(calls, ct).ConfigureAwait(false))
        {
            yield return evt;
        }
    }
}


// ============================================================================
// FILE: research/runs/agentcore_T10/StreamObservationLayer.cs (72 code lines, 85 total)
// ============================================================================

using System.Runtime.CompilerServices;
using AgentCore;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCoreT10;

public record StreamObservedEvent(string EventType, object? Payload, DateTimeOffset Timestamp);

public sealed class StreamObservationLayer(
    Action<StreamObservedEvent>? onEvent = null,
    ILLM? inner = null) : LLMLayer(inner)
{
    private readonly Action<StreamObservedEvent>? _onEvent = onEvent;

    public List<StreamObservedEvent> ObservedEvents { get; } = [];
    public List<string> TokenDeltas { get; } = [];
    public bool Completed { get; private set; }

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Completed = false;

        await foreach (var evt in Inner.GenerateAsync(messages, tools, responseSchema, ct).ConfigureAwait(false))
        {
            RecordEvent(evt);
            yield return evt;
        }

        Completed = true;
        var compEvt = new StreamObservedEvent("completion", null, DateTimeOffset.UtcNow);
        ObservedEvents.Add(compEvt);
        _onEvent?.Invoke(compEvt);
    }

    private void RecordEvent(IMessageEvent evt)
    {
        switch (evt)
        {
            case MessageDelta { Content: TextDelta td }:
                TokenDeltas.Add(td.Text);
                var textEvt = new StreamObservedEvent("token_delta", td.Text, DateTimeOffset.UtcNow);
                ObservedEvents.Add(textEvt);
                _onEvent?.Invoke(textEvt);
                break;

            case MessageDelta { Content: ToolCall tc }:
                var tcEvt = new StreamObservedEvent("tool_call_delta", tc, DateTimeOffset.UtcNow);
                ObservedEvents.Add(tcEvt);
                _onEvent?.Invoke(tcEvt);
                break;

            case MessageDelta { Content: ToolCallDelta tcd }:
                var tcdEvt = new StreamObservedEvent("tool_call_delta", tcd, DateTimeOffset.UtcNow);
                ObservedEvents.Add(tcdEvt);
                _onEvent?.Invoke(tcdEvt);
                break;

            case MessageDelta { Content: Text t }:
                TokenDeltas.Add(t.Value);
                var fullTextEvt = new StreamObservedEvent("token_delta", t.Value, DateTimeOffset.UtcNow);
                ObservedEvents.Add(fullTextEvt);
                _onEvent?.Invoke(fullTextEvt);
                break;

            case MessageStart ms:
                var startEvt = new StreamObservedEvent("message_start", ms, DateTimeOffset.UtcNow);
                ObservedEvents.Add(startEvt);
                _onEvent?.Invoke(startEvt);
                break;

            case MessageEnd me:
                var endEvt = new StreamObservedEvent("message_end", me, DateTimeOffset.UtcNow);
                ObservedEvents.Add(endEvt);
                _onEvent?.Invoke(endEvt);
                break;
        }
    }
}


// ============================================================================
// FILE: research/runs/agentcore_T11/InterruptionLayer.cs (97 code lines, 114 total)
// ============================================================================

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentCore;
using AgentCore.Context;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.Tool;

namespace AgentCoreT11;

public sealed record InterruptionSnapshot(
    string InterruptionType,
    IReadOnlyList<Message> History,
    IReadOnlyList<ToolCall>? PendingToolCalls = null,
    JsonObject? Metadata = null);

public class AgentInterruptedException(string message, InterruptionSnapshot snapshot) : Exception(message)
{
    public InterruptionSnapshot Snapshot { get; } = snapshot;
}

public interface IInterruptionStore
{
    Task SaveSnapshotAsync(string sessionId, InterruptionSnapshot snapshot, CancellationToken ct = default);
    Task<InterruptionSnapshot?> LoadSnapshotAsync(string sessionId, CancellationToken ct = default);
    Task ClearSnapshotAsync(string sessionId, CancellationToken ct = default);
}

public sealed class InMemoryInterruptionStore : IInterruptionStore
{
    private readonly Dictionary<string, InterruptionSnapshot> _store = new();
    private readonly object _lock = new();

    public Task SaveSnapshotAsync(string sessionId, InterruptionSnapshot snapshot, CancellationToken ct = default)
    {
        lock (_lock) _store[sessionId] = snapshot;
        return Task.CompletedTask;
    }

    public Task<InterruptionSnapshot?> LoadSnapshotAsync(string sessionId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _store.TryGetValue(sessionId, out var snapshot);
            return Task.FromResult(snapshot);
        }
    }

    public Task ClearSnapshotAsync(string sessionId, CancellationToken ct = default)
    {
        lock (_lock) _store.Remove(sessionId);
        return Task.CompletedTask;
    }
}

public sealed class InterruptionLayer(
    Func<IReadOnlyList<ToolCall>, bool>? shouldInterruptTools = null,
    IInterruptionStore? store = null,
    string sessionId = "default_session",
    IToolbox? inner = null) : ToolboxLayer(inner)
{
    private readonly Func<IReadOnlyList<ToolCall>, bool>? _shouldInterruptTools = shouldInterruptTools;
    private readonly IInterruptionStore _store = store ?? new InMemoryInterruptionStore();
    private readonly string _sessionId = sessionId;

    public bool IsInterrupted { get; private set; }
    public InterruptionSnapshot? LastSnapshot { get; private set; }

    public override async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_shouldInterruptTools != null && _shouldInterruptTools(calls))
        {
            IsInterrupted = true;
            LastSnapshot = new InterruptionSnapshot(
                "tool_approval",
                [],
                calls,
                new JsonObject { ["reason"] = "Requires external approval" });

            await _store.SaveSnapshotAsync(_sessionId, LastSnapshot, ct).ConfigureAwait(false);
            throw new AgentInterruptedException("Execution paused for tool approval.", LastSnapshot);
        }

        await foreach (var evt in base.ExecuteAsync(calls, ct).ConfigureAwait(false))
        {
            yield return evt;
        }
    }

    public async Task<IReadOnlyList<IMessageEvent>> ResumeAsync(
        string sessionId,
        JsonObject? resumePayload = null,
        CancellationToken ct = default)
    {
        var snapshot = await _store.LoadSnapshotAsync(sessionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No snapshot found for session {sessionId}");

        await _store.ClearSnapshotAsync(sessionId, ct).ConfigureAwait(false);
        IsInterrupted = false;

        var results = new List<IMessageEvent>();
        if (snapshot.PendingToolCalls != null && snapshot.PendingToolCalls.Count > 0)
        {
            await foreach (var evt in base.ExecuteAsync(snapshot.PendingToolCalls, ct).ConfigureAwait(false))
            {
                results.Add(evt);
            }
        }

        return results;
    }
}


// ============================================================================
// FILE: research/runs/agentcore_T12/DynamicToolboxLayer.cs (116 code lines, 130 total)
// ============================================================================

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentCore;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCoreT12;

public sealed class DynamicToolboxLayer : ToolboxLayer
{
    private readonly Dictionary<string, (ITool Tool, HashSet<string>? AllowedRoles, bool IsActive)> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public DynamicToolboxLayer(IToolbox? inner = null) : base(inner)
    {
    }

    public void RegisterTool(ITool tool, IEnumerable<string>? allowedRoles = null, bool isActive = true)
    {
        lock (_lock)
        {
            var roles = allowedRoles != null ? new HashSet<string>(allowedRoles, StringComparer.OrdinalIgnoreCase) : null;
            _tools[tool.Definition.Name] = (tool, roles, isActive);
        }
    }

    public void SetToolActive(string toolName, bool isActive)
    {
        lock (_lock)
        {
            if (_tools.TryGetValue(toolName, out var entry))
            {
                _tools[toolName] = (entry.Tool, entry.AllowedRoles, isActive);
            }
        }
    }

    public override ValueTask<IReadOnlyList<ITool>> GetToolsAsync(CancellationToken ct = default)
        => GetToolsAsync(role: null, ct);

    public ValueTask<IReadOnlyList<ITool>> GetToolsAsync(string? role, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var list = new List<ITool>();
            foreach (var (_, (tool, roles, isActive)) in _tools)
            {
                if (!isActive) continue;
                if (role != null && roles != null && !roles.Contains(role)) continue;
                list.Add(tool);
            }
            return ValueTask.FromResult<IReadOnlyList<ITool>>(list);
        }
    }

    public override async IAsyncEnumerable<IMessageEvent> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var delegatedCalls = new List<ToolCall>();

        foreach (var call in calls)
        {
            ITool? targetTool = null;
            bool isDeactivated = false;

            lock (_lock)
            {
                if (_tools.TryGetValue(call.Name, out var entry))
                {
                    if (entry.IsActive)
                    {
                        targetTool = entry.Tool;
                    }
                    else
                    {
                        isDeactivated = true;
                    }
                }
            }

            if (isDeactivated)
            {
                yield return new MessageStart(Role.Tool, Id: call.Id);
                yield return new MessageDelta(call.Id, Content: new ToolResult(
                    call.Id,
                    [new Text($"Error: Tool '{call.Name}' is currently deactivated.")],
                    isError: true));
                yield return new MessageEnd(Id: call.Id);
                continue;
            }

            if (targetTool != null)
            {
                var args = !string.IsNullOrWhiteSpace(call.Arguments)
                    ? JsonNode.Parse(call.Arguments)?.AsObject() ?? new JsonObject()
                    : new JsonObject();

                yield return new MessageStart(Role.Tool, Id: call.Id);
                var results = new List<IToolResultContent>();
                await foreach (var evt in targetTool.InvokeStreamingAsync(args, ct))
                {
                    if (evt is IToolResultContent trc)
                    {
                        results.Add(trc);
                    }
                    else if (evt is Text t)
                    {
                        results.Add(t);
                    }
                }
                yield return new MessageDelta(call.Id, Content: new ToolResult(call.Id, results));
                yield return new MessageEnd(Id: call.Id);
            }
            else
            {
                delegatedCalls.Add(call);
            }
        }

        if (delegatedCalls.Count > 0 && Inner != null)
        {
            await foreach (var evt in Inner.ExecuteAsync(delegatedCalls, ct))
            {
                yield return evt;
            }
        }
    }
}


// ============================================================================
// FILE: research/runs/pilot_agentcore_T01_R2/RetryLayer.cs (87 code lines, 102 total)
// ============================================================================

using System.Net;
using System.Runtime.CompilerServices;
using AgentCore;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.LLM;

public class RetryLayer(
    ILLM? inner = null,
    int maxRetries = 3,
    TimeSpan? initialDelay = null,
    double jitterRatio = 0.0,
    Func<Exception, bool>? isTransient = null,
    Func<TimeSpan, CancellationToken, Task>? sleep = null) : LLMLayer(inner)
{
    public int MaxRetries { get; } = maxRetries;
    public TimeSpan InitialDelay { get; } = initialDelay ?? TimeSpan.FromMilliseconds(100);
    public double JitterRatio { get; } = jitterRatio;

    private readonly Func<Exception, bool> _isTransient = isTransient ?? DefaultIsTransient;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleep = sleep ?? Task.Delay;

    public static bool DefaultIsTransient(Exception ex)
    {
        if (ex is AggregateException agg && agg.InnerExceptions.Count == 1)
            ex = agg.InnerExceptions[0];

        return ex switch
        {
            HttpRequestException hre => hre.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable,
            _ => false
        };
    }

    public static TimeSpan CalculateDelay(int attempt, TimeSpan initialDelay, double jitterRatio = 0.0, Random? random = null)
    {
        if (attempt < 1)
            throw new ArgumentOutOfRangeException(nameof(attempt), "Attempt must be at least 1.");

        var factor = Math.Pow(2, attempt - 1);
        var baseMs = initialDelay.TotalMilliseconds * factor;

        if (jitterRatio <= 0.0)
            return TimeSpan.FromMilliseconds(baseMs);

        var rng = random ?? Random.Shared;
        var jitter = rng.NextDouble() * jitterRatio * baseMs;
        return TimeSpan.FromMilliseconds(baseMs + jitter);
    }

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var attempt = 1; attempt <= MaxRetries + 1; attempt++)
        {
            var yieldedAny = false;
            var retryRequired = false;

            IAsyncEnumerator<IMessageEvent>? enumerator = null;
            try
            {
                enumerator = base.GenerateAsync(messages, tools, responseSchema, ct).GetAsyncEnumerator(ct);

                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!yieldedAny && attempt <= MaxRetries && _isTransient(ex))
                    {
                        retryRequired = true;
                        break;
                    }

                    if (!hasNext)
                        yield break;

                    yieldedAny = true;
                    yield return enumerator.Current;
                }
            }
            finally
            {
                if (enumerator != null)
                    await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (retryRequired)
            {
                var delay = CalculateDelay(attempt, InitialDelay, JitterRatio);
                await _sleep(delay, ct).ConfigureAwait(false);
            }
        }
    }
}


// ============================================================================
// FILE: research/runs/pilot_agentcore_T01/RetryLayer.cs (119 code lines, 138 total)
// ============================================================================

using System.Net;
using System.Runtime.CompilerServices;
using AgentCore;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace PilotAgentCoreT01;

public sealed class RetryLayer : LLMLayer
{
    private readonly int _maxRetries;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _maxDelay;
    private readonly double _backoffMultiplier;
    private readonly bool _useJitter;
    private readonly Func<Exception, int, bool>? _shouldRetry;
    private readonly Action<Exception, int, TimeSpan>? _onRetry;

    public RetryLayer(
        ILLM? inner = null,
        int maxRetries = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        bool useJitter = true,
        Func<Exception, int, bool>? shouldRetry = null,
        Action<Exception, int, TimeSpan>? onRetry = null) : base(inner)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        ArgumentOutOfRangeException.ThrowIfLessThan(backoffMultiplier, 1.0);
        if (double.IsNaN(backoffMultiplier) || double.IsInfinity(backoffMultiplier))
            throw new ArgumentOutOfRangeException(nameof(backoffMultiplier));

        _maxRetries = maxRetries;
        _initialDelay = initialDelay ?? TimeSpan.FromSeconds(1);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(30);

        if (_initialDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(initialDelay));
        if (_maxDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maxDelay));

        _backoffMultiplier = backoffMultiplier;
        _useJitter = useJitter;
        _shouldRetry = shouldRetry;
        _onRetry = onRetry;
    }

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var attempt = 1;
        while (true)
        {
            var yielded = false;
            IAsyncEnumerator<IMessageEvent>? enumerator = null;

            try
            {
                enumerator = Inner.GenerateAsync(messages, tools, responseSchema, ct)
                                  .GetAsyncEnumerator(ct);

                while (true)
                {
                    bool hasNext;
                    IMessageEvent? item = null;

                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        if (hasNext)
                        {
                            item = enumerator.Current;
                        }
                    }
                    catch (Exception ex) when (
                        !yielded &&
                        attempt <= _maxRetries &&
                        (_shouldRetry?.Invoke(ex, attempt) ?? IsTransient(ex)))
                    {
                        var delay = CalculateDelay(attempt);
                        _onRetry?.Invoke(ex, attempt, delay);
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                        attempt++;
                        break;
                    }

                    if (!hasNext)
                    {
                        yield break;
                    }

                    yielded = true;
                    yield return item!;
                }
            }
            finally
            {
                if (enumerator != null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    public static bool IsTransient(Exception exception)
    {
        if (exception is TimeoutException or IOException)
            return true;

        if (exception is HttpRequestException http)
        {
            var status = (int?)http.StatusCode;
            return status is null or 408 or 429 or >= 500;
        }

        return false;
    }

    public TimeSpan CalculateDelay(int attempt)
    {
        var exponential = _initialDelay.TotalMilliseconds *
                          Math.Pow(_backoffMultiplier, attempt - 1);

        var delay = Math.Min(exponential, _maxDelay.TotalMilliseconds);

        if (_useJitter)
        {
            delay *= 0.5 + Random.Shared.NextDouble() * 0.5;
        }

        return TimeSpan.FromMilliseconds(delay);
    }
}


