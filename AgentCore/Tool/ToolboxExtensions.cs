using System.Text.Json.Nodes;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;

namespace AgentCore.Tool;

public static class ToolboxExtensions
{
    public static IToolbox AddTool(this IToolbox toolbox, Tool tool)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(tool);
        toolbox.Find<Toolbox>()?.Add([tool]);
        return toolbox;
    }

    public static IToolbox AddTool(this IToolbox toolbox, IEnumerable<Tool> tools)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(tools);
        toolbox.Find<Toolbox>()?.Add(tools);
        return toolbox;
    }

    public static IToolbox AddTool(
        this IToolbox toolbox,
        string name,
        string description,
        JsonSchema parameters,
        Func<JsonObject, CancellationToken, IAsyncEnumerable<IContentEvent>> invoker,
        IReadOnlyList<IMetadata>? metadata = null)
        => toolbox.AddTool(new Tool(name, description, parameters, invoker, metadata));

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
