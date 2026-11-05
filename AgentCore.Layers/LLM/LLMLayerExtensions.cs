using AgentCore.LLM;
using AgentCore.LLM.Chat;

namespace AgentCore.Layers.LLM;

public static class LLMLayerExtensions
{
    public static ILLM UseRetry(
        this ILLM llm,
        int maxRetries = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        bool useJitter = true,
        Func<Exception, int, bool>? shouldRetry = null,
        Action<Exception, int, TimeSpan>? onRetry = null)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (llm.Find<RetryLayer>() is { } existing)
        {
            existing.Configure(maxRetries, initialDelay, maxDelay, backoffMultiplier, useJitter, shouldRetry, onRetry);
            return llm;
        }
        return llm.Add(new RetryLayer(
            llm,
            maxRetries,
            initialDelay,
            maxDelay,
            backoffMultiplier,
            useJitter,
            shouldRetry,
            onRetry));
    }

    public static ILLM UseToolCallDetection(this ILLM llm, bool stopAfterFirstToolCall = false)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (llm.Find<ToolCallDetectionLayer>() is { } existing)
        {
            existing.StopAfterFirstToolCall = stopAfterFirstToolCall;
            return llm;
        }
        return llm.Add(new ToolCallDetectionLayer(stopAfterFirstToolCall, llm));
    }

    public static ILLM UseInputGuardrail(this ILLM llm, InputGuardrail guardrail)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(guardrail);
        if (llm.Find<InputGuardrailLayer>() is { } existing)
        {
            existing.Guardrail = guardrail;
            return llm;
        }
        return llm.Add(new InputGuardrailLayer(guardrail, llm));
    }

    public static ILLM UseRateLimit(
        this ILLM llm,
        IRateLimitPolicy policy,
        TimeSpan maxWait = default)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(policy);
        if (llm.Find<RateLimitLayer>() is { } existing)
        {
            existing.Policy = policy;
            existing.MaxWait = maxWait;
            return llm;
        }
        return llm.Add(new RateLimitLayer(policy, maxWait, llm));
    }

    public static ILLM UseRateLimit(
        this ILLM llm,
        double capacity,
        double refillPerSecond,
        TimeSpan maxWait = default)
    {
        return llm.UseRateLimit(new TokenBucket(capacity, refillPerSecond), maxWait);
    }
}


