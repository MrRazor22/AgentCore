using System.Text;
using System.Text.Json;
using AgentCore.MCP;
using AgentCore.Tool;
using AgentCore.Tool.Tools;
using ModelContextProtocol.Client;

namespace AgentCore.Plugins;

public sealed class PluginManager : IAsyncDisposable
{
    private sealed record ManifestModel(
        string? Name,
        string? Description,
        List<McpServerSpec>? McpServers);

    private sealed class DirectoryPlugin(
        string name,
        string description,
        IReadOnlyList<Skill> skills,
        IReadOnlyList<McpServerSpec> mcpServers) : IPlugin
    {
        public string Name => name;
        public string Description => description;
        public IReadOnlyList<Skill> Skills => skills;
        public IReadOnlyList<McpServerSpec> McpServers => mcpServers;
        public ValueTask ConfigureAsync(IToolbox toolbox, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly Dictionary<string, IPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Skill> _skills = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<McpClient> _mcpClients = [];

    public PluginManager(string? workspaceRoot = null, IEnumerable<string>? additionalPluginDirs = null)
    {
        var pluginDirs = new List<string>();
        var skillDirs = new List<string>();

        void AddIfExists(List<string> list, string path) { if (Directory.Exists(path)) list.Add(path); }

        AddIfExists(pluginDirs, Path.Combine(AppContext.BaseDirectory, "plugins"));
        AddIfExists(skillDirs, Path.Combine(AppContext.BaseDirectory, "skills"));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            AddIfExists(pluginDirs, Path.Combine(userProfile, ".agentcore", "plugins"));
            AddIfExists(skillDirs, Path.Combine(userProfile, ".agentcore", "skills"));
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            AddIfExists(pluginDirs, Path.Combine(workspaceRoot, ".agentcore", "plugins"));
            AddIfExists(skillDirs, Path.Combine(workspaceRoot, ".agentcore", "skills"));
            AddIfExists(skillDirs, Path.Combine(workspaceRoot, ".skills"));
        }

        if (additionalPluginDirs != null)
            foreach (var dir in additionalPluginDirs)
                AddIfExists(pluginDirs, dir);

        foreach (var dir in pluginDirs) LoadPluginsFromDirectory(dir);
        foreach (var dir in skillDirs) LoadSkillsFromDirectory(dir);
    }

    public IReadOnlyCollection<IPlugin> AvailablePlugins => _plugins.Values;
    public IReadOnlyCollection<Skill> AvailableSkills => _skills.Values;

    public void Register(IPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        _plugins[plugin.Name] = plugin;
        foreach (var skill in plugin.Skills) _skills[skill.Name] = skill;
    }

    public Skill? GetSkill(string name) =>
        string.IsNullOrWhiteSpace(name) ? null : (_skills.TryGetValue(name.Trim(), out var skill) ? skill : null);

    public string LoadSkillContent(string name)
    {
        var skill = GetSkill(name);
        if (skill == null)
        {
            var available = _skills.Count > 0 ? string.Join(", ", _skills.Keys) : "(none)";
            return $"Error: Skill '{name}' not found. Available skills: {available}";
        }
        try { return File.ReadAllText(skill.FilePath, Encoding.UTF8); }
        catch (Exception ex) { return $"Error reading skill '{name}': {ex.Message}"; }
    }

    public string FormatSkillIndex()
    {
        if (_skills.Count == 0) return "(No skills available)";
        var sb = new StringBuilder();
        foreach (var skill in _skills.Values)
            sb.AppendLine($"- {skill.Name}: {skill.Description}");
        return sb.ToString().TrimEnd();
    }

    public async Task<IToolbox> MountAsync(IToolbox toolbox, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(toolbox);

        if (_skills.Count > 0)
            toolbox.AddTool(new SkillTool(this));

        foreach (var plugin in _plugins.Values)
        {
            await plugin.ConfigureAsync(toolbox, ct).ConfigureAwait(false);
            foreach (var spec in plugin.McpServers)
            {
                var transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = spec.Name,
                    Command = spec.Command,
                    Arguments = spec.Args?.ToArray() ?? [],
                    EnvironmentVariables = spec.Env != null ? new Dictionary<string, string?>(spec.Env!) : null
                });
                var client = await McpClient.CreateAsync(transport, cancellationToken: ct).ConfigureAwait(false);
                _mcpClients.Add(client);
                await toolbox.AddMcpToolsAsync(client, ct).ConfigureAwait(false);
            }
        }

        return toolbox;
    }

    private void LoadPluginsFromDirectory(string rootDir)
    {
        foreach (var subDir in Directory.EnumerateDirectories(rootDir))
        {
            var manifestPath = Path.Combine(subDir, "plugin.json");
            ManifestModel? manifest = null;
            if (File.Exists(manifestPath))
            {
                try { manifest = JsonSerializer.Deserialize<ManifestModel>(File.ReadAllText(manifestPath), JsonOptions); }
                catch { continue; }
            }

            var skills = CollectSkills(subDir);
            if (manifest == null && skills.Count == 0) continue;

            var name = !string.IsNullOrWhiteSpace(manifest?.Name) ? manifest.Name! : Path.GetFileName(subDir);
            var desc = manifest?.Description ?? $"Plugin '{name}'";
            Register(new DirectoryPlugin(name, desc, skills, manifest?.McpServers ?? []));
        }
    }

    private void LoadSkillsFromDirectory(string dir)
    {
        foreach (var skill in CollectSkills(dir))
            _skills[skill.Name] = skill;
    }

    private static List<Skill> CollectSkills(string dir)
    {
        var list = new List<Skill>();
        var directSkill = Path.Combine(dir, "SKILL.md");
        if (File.Exists(directSkill) && ParseSkill(directSkill, Path.GetFileName(dir)) is { } rootSkill)
            list.Add(rootSkill);

        var skillsSubDir = Directory.Exists(Path.Combine(dir, "skills")) ? Path.Combine(dir, "skills") : dir;
        if (Directory.Exists(skillsSubDir))
        {
            foreach (var file in Directory.EnumerateFiles(skillsSubDir, "*.md", SearchOption.TopDirectoryOnly))
                if (!Path.GetFileName(file).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) &&
                    ParseSkill(file) is { } s)
                    list.Add(s);

            foreach (var subDir in Directory.EnumerateDirectories(skillsSubDir))
            {
                var nested = Path.Combine(subDir, "SKILL.md");
                if (File.Exists(nested) && ParseSkill(nested, Path.GetFileName(subDir)) is { } s)
                    list.Add(s);
            }
        }
        return list;
    }

    private static Skill? ParseSkill(string filePath, string? fallbackName = null)
    {
        try
        {
            using var reader = new StreamReader(filePath, Encoding.UTF8);
            string? firstLine = reader.ReadLine()?.Trim();
            string name = fallbackName ?? Path.GetFileNameWithoutExtension(filePath);
            string description = name;

            if (firstLine == "---")
            {
                while (reader.ReadLine() is { } line)
                {
                    var trimmed = line.Trim();
                    if (trimmed == "---") break;
                    int colon = trimmed.IndexOf(':');
                    if (colon <= 0) continue;
                    var key = trimmed[..colon].Trim().ToLowerInvariant();
                    var val = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
                    if (key == "name" && !string.IsNullOrWhiteSpace(val)) name = val;
                    else if (key == "description" && !string.IsNullOrWhiteSpace(val)) description = val;
                }
            }
            return new Skill(name, description, filePath);
        }
        catch { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _mcpClients)
            await client.DisposeAsync().ConfigureAwait(false);
        _mcpClients.Clear();
    }
}
