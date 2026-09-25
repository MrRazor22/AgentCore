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
