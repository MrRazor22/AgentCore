using AgentCore.Context;
using AgentCore.LLM;
using AgentCore.Tool;

namespace AgentCore.Layers;

public static class LayerMutationExtensions
{
    private static readonly object _sync = new();

    public static ILLM AddBefore<TTarget>(this ILLM pipeline, ILLM layer) where TTarget : class => AddBeforeCore(pipeline, layer);
    public static IToolbox AddBefore<TTarget>(this IToolbox pipeline, IToolbox layer) where TTarget : class => AddBeforeCore(pipeline, layer);
    public static IContext AddBefore<TTarget>(this IContext pipeline, IContext layer) where TTarget : class => AddBeforeCore(pipeline, layer);

    public static ILLM AddAfter<TTarget>(this ILLM pipeline, ILLM layer) where TTarget : class => AddAfterCore<ILLM, TTarget>(pipeline, layer);
    public static IToolbox AddAfter<TTarget>(this IToolbox pipeline, IToolbox layer) where TTarget : class => AddAfterCore<IToolbox, TTarget>(pipeline, layer);
    public static IContext AddAfter<TTarget>(this IContext pipeline, IContext layer) where TTarget : class => AddAfterCore<IContext, TTarget>(pipeline, layer);

    public static ILLM Replace<TTarget>(this ILLM pipeline, ILLM replacement) where TTarget : class => ReplaceCore<ILLM, TTarget>(pipeline, replacement);
    public static IToolbox Replace<TTarget>(this IToolbox pipeline, IToolbox replacement) where TTarget : class => ReplaceCore<IToolbox, TTarget>(pipeline, replacement);
    public static IContext Replace<TTarget>(this IContext pipeline, IContext replacement) where TTarget : class => ReplaceCore<IContext, TTarget>(pipeline, replacement);

    public static ILLM Remove<TTarget>(this ILLM pipeline) where TTarget : class => RemoveCore<ILLM, TTarget>(pipeline);
    public static IToolbox Remove<TTarget>(this IToolbox pipeline) where TTarget : class => RemoveCore<IToolbox, TTarget>(pipeline);
    public static IContext Remove<TTarget>(this IContext pipeline) where TTarget : class => RemoveCore<IContext, TTarget>(pipeline);

    private static T AddBeforeCore<T>(T pipeline, T layer) where T : class
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(layer);
        lock (_sync)
        {
            if (layer is ILayer<T> l) l.Attach(pipeline);
            return layer;
        }
    }

    private static T AddAfterCore<T, TTarget>(T pipeline, T layer) where T : class where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(layer);
        lock (_sync)
        {
            for (var curr = pipeline; curr != null; curr = curr is ILayer<T> l ? l.Inner : null)
                if (curr is TTarget && curr is ILayer<T> match && layer is ILayer<T> next)
                {
                    next.Attach(match.Inner);
                    match.Attach(layer);
                    break;
                }
            return pipeline;
        }
    }

    private static T ReplaceCore<T, TTarget>(T pipeline, T replacement) where T : class where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(replacement);
        lock (_sync)
        {
            if (pipeline is TTarget && pipeline is ILayer<T> self && replacement is ILayer<T> head)
            {
                head.Attach(self.Inner);
                return replacement;
            }
            for (var curr = pipeline; curr != null; curr = curr is ILayer<T> l ? l.Inner : null)
                if (curr is ILayer<T> parent && parent.Inner is TTarget && parent.Inner is ILayer<T> target && replacement is ILayer<T> next)
                {
                    next.Attach(target.Inner);
                    parent.Attach(replacement);
                    break;
                }
            return pipeline;
        }
    }

    private static T RemoveCore<T, TTarget>(T pipeline) where T : class where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        lock (_sync)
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
}
