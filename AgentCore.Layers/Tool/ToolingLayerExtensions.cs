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
