using System.ComponentModel;
using AgentCore.Tool.Tools;

namespace AgentCore.Plugins;

public sealed class SkillTool(PluginManager pluginManager)
{
    private readonly PluginManager _pluginManager = pluginManager ?? throw new ArgumentNullException(nameof(pluginManager));

    [Tool("ViewSkill", "Load and view the complete instructions for an available skill by name.")]
    public string ViewSkill(
        [Description("Exact name of the skill to view.")] string skillName)
        => _pluginManager.LoadSkillContent(skillName);
}
