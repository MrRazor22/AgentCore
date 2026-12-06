using System.Reflection;
using AgentCore.LLM.Chat;
using AgentCore.Tool;

namespace AgentCore.Tool.Tools;

using Tool = AgentCore.Tool.Tool;

public static class MethodToolExtensions
{
    public static IToolbox AddTool<T>(this IToolbox toolbox, params IMetadata[] metadata)
        => toolbox.AddTool(typeof(T), null, metadata);

    public static IToolbox AddTool(this IToolbox toolbox, object instance, params IMetadata[] metadata)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(instance);
        if (instance is Tool tool)
            return toolbox.AddTool([tool]);
        if (instance is IEnumerable<Tool> tools)
            return toolbox.AddTool(tools);

        return toolbox.AddTool(instance.GetType(), instance, metadata);
    }

    private static IToolbox AddTool(this IToolbox toolbox, Type type, object? target, IMetadata[] metadata)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        var flags = BindingFlags.Public | BindingFlags.Static | (target != null ? BindingFlags.Instance : 0);

        var tools = type.GetMethods(flags)
            .Where(m => m.GetCustomAttribute<ToolAttribute>() != null)
            .Select(m => new MethodTool(m, m.IsStatic ? null : target, extraMetadata: metadata).ToTool());

        return toolbox.AddTool(tools);
    }
}
