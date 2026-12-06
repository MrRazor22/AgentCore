using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;

namespace AgentCore.MultiAgent.Tools;

using Tool = AgentCore.Tool.Tool;

public sealed class CreateAgentTool(
    IAgentTeam team,
    string sender,
    Agent template)
{
    private readonly Agent _template = template ?? throw new ArgumentNullException(nameof(template));

    private static readonly JsonSchema Schema = new JsonSchemaBuilder()
        .Type<object>()
        .AddProperty("name", new JsonSchemaBuilder().Type<string>().Description("A unique, concise name for the new agent (e.g. 'coder', 'researcher').").Build(), required: true)
        .AddProperty("role", new JsonSchemaBuilder().Type<string>().Description("The role, responsibilities, and instructions for the new agent.").Build(), required: true)
        .AddProperty("collaborators", new JsonSchemaBuilder().Type<string[]>().Description("Names of other existing agents this new agent is allowed to collaborate with (optional).").Build(), required: false)
        .Build();

    public Tool ToTool() => new(
        "create_agent",
        "Dynamically create a new specialized agent to collaborate in the team.",
        Schema,
        InvokeStreamingAsync);

    public static implicit operator Tool(CreateAgentTool tool) => tool.ToTool();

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
        var tooling = new Toolbox(tools).AddTool(new SendAgentTool(team, name).ToTool());
        var newAgent = _template
            .With(instructions: [new Text(role)], toolbox: _ => tooling);

        team.Add(new TeamMember(name, newAgent, childCollaborators, description: role));

        yield return new Text($"Specialized agent '{name}' successfully created and added to the team.");
    }
}
