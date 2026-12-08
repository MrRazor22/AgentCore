using AgentCore.Tool;

namespace AgentCore.Plugins;

public sealed record Skill(string Name, string Description, string FilePath);

public sealed record McpServerSpec(
    string Name,
    string Command,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null);

public interface IPlugin
{
    string Name { get; }
    string Description { get; }
    IReadOnlyList<Skill> Skills { get; }
    IReadOnlyList<McpServerSpec> McpServers { get; }
    ValueTask ConfigureAsync(IToolbox toolbox, CancellationToken ct = default);
}
