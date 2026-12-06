using System.Runtime.CompilerServices;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;

namespace AgentCore.Layers.LLM;

using Tool = AgentCore.Tool.Tool;

public sealed class RetryLayer : LLMLayer
{
    private int _maxRetries;
    private TimeSpan _initialDelay;
    private TimeSpan _maxDelay;
    private double _backoffMultiplier;
    private bool _useJitter;
    private Func<Exception, int, bool>? _shouldRetry;
    private Action<Exception, int, TimeSpan>? _onRetry;
    private Func<int, TimeSpan>? _backoff;

    public RetryLayer(
        ILLM inner,
        int maxRetries = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        bool useJitter = true,
        Func<Exception, int, bool>? shouldRetry = null,
        Action<Exception, int, TimeSpan>? onRetry = null,
        Func<int, TimeSpan>? backoff = null) : base(inner)
    {
        Configure(maxRetries, initialDelay, maxDelay, backoffMultiplier, useJitter, shouldRetry, onRetry, backoff);
    }

    public void Configure(
        int maxRetries = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        bool useJitter = true,
        Func<Exception, int, bool>? shouldRetry = null,
        Action<Exception, int, TimeSpan>? onRetry = null,
        Func<int, TimeSpan>? backoff = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        ArgumentOutOfRangeException.ThrowIfLessThan(backoffMultiplier, 1.0);
        if (double.IsNaN(backoffMultiplier) || double.IsInfinity(backoffMultiplier))
            throw new ArgumentOutOfRangeException(nameof(backoffMultiplier));

        _maxRetries = maxRetries;
        _initialDelay = initialDelay ?? TimeSpan.FromSeconds(1);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(30);
        if (_initialDelay < TimeSpan.Zero || _maxDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException();

        _backoffMultiplier = backoffMultiplier;
        _useJitter = useJitter;
        _shouldRetry = shouldRetry;
        _onRetry = onRetry;
        _backoff = backoff;
    }

    public override async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<Tool>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var attempt = 1;
        while (true)
        {
            var yielded = false;
            IAsyncEnumerator<IMessageEvent>? enumerator = null;
            try
            {
                enumerator = Inner.GenerateAsync(messages, tools, responseSchema, ct).GetAsyncEnumerator(ct);
                while (true)
                {
                    bool hasNext;
                    IMessageEvent? item = null;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        if (hasNext) item = enumerator.Current;
                    }
                    catch (Exception ex) when (!yielded && attempt <= _maxRetries && (_shouldRetry?.Invoke(ex, attempt) ?? IsTransient(ex)))
                    {
                        var delay = _backoff?.Invoke(attempt) ?? TimeSpan.FromMilliseconds(
                            Math.Min(_initialDelay.TotalMilliseconds * Math.Pow(_backoffMultiplier, attempt - 1), _maxDelay.TotalMilliseconds)
                            * (_useJitter ? 0.5 + Random.Shared.NextDouble() * 0.5 : 1.0));
                        _onRetry?.Invoke(ex, attempt, delay);
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                        attempt++;
                        break;
                    }

                    if (!hasNext) yield break;
                    yielded = true;
                    yield return item!;
                }
            }
            finally
            {
                if (enumerator != null) await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public static bool IsTransient(Exception exception)
    {
        if (exception is TimeoutException or IOException) return true;
        if (exception is HttpRequestException http)
        {
            var status = (int?)http.StatusCode;
            return status is null or 408 or 429 or >= 500;
        }
        return false;
    }
}
