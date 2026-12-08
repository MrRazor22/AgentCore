using AgentCore.Tool;
using AgentCore.Tool.Tools;

namespace AgentCore.CLI.Tools;

public static class ToolboxToolsExtensions
{
    public static IToolbox AddFileTools(this IToolbox toolbox, string rootDirectory)
        => toolbox.AddTool(new FileTools(rootDirectory));

    public static IToolbox AddShellTool(this IToolbox toolbox, string workingDirectory, TimeSpan? timeout = null)
        => toolbox.AddTool(new ShellTool(workingDirectory, timeout));

    public static IToolbox AddWebTools(this IToolbox toolbox, HttpClient? httpClient = null)
        => toolbox.AddTool(new WebTools(httpClient));

    public static IToolbox AddBuiltInTools(this IToolbox toolbox, string workspaceRoot)
        => toolbox.AddFileTools(workspaceRoot).AddShellTool(workspaceRoot).AddWebTools();
}
