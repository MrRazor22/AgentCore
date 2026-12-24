using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;
using AgentCore.Tool;
using LlmTornado;
using LlmTornado.Chat;
using LlmTornado.Chat.Models;
using LlmTornado.ChatFunctions;
using LlmTornado.Code;
using LlmTornado.Code.Vendor;
using LlmTornado.Responses.Events;

namespace AgentCore.LLM.Tornado;

using Tool = AgentCore.Tool.Tool;

/// <summary>
/// Adapts LLMTornado to the AgentCore ILLM event-streaming interface via direct SSE streaming.
/// Preserves real-time token-by-token streaming for reasoning, text, and tool-call deltas.
/// </summary>
public sealed class TornadoLLM(TornadoApi api, ChatModel model) : ILLM
{
    public ChatModel Model { get; set; } = model ?? throw new ArgumentNullException(nameof(model));

    public TornadoLLM(string apiKey, string model, string? baseUrl = null, LLmProviders provider = LLmProviders.Custom)
        : this(CreateApi(apiKey, baseUrl, provider), new ChatModel(model, provider))
    {
    }

    private static TornadoApi CreateApi(string apiKey, string? baseUrl, LLmProviders provider)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return new TornadoApi(provider, apiKey);
        var cleanUrl = baseUrl.TrimEnd('/');
        if (cleanUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) cleanUrl = cleanUrl[..^3];

        // OpenCode Go (opencode.ai/zen/go) rejects requests without an
        // x-opencode-session header ("MissingSessionID"). Send one stable id
        // per TornadoLLM instance (per agent) via a custom endpoint provider.
        if (cleanUrl.Contains("opencode.ai", StringComparison.OrdinalIgnoreCase))
        {
            var sessionId = Guid.NewGuid().ToString("N");
            return new TornadoApi(new OpenAiEndpointProvider
            {
                Auth = new ProviderAuthentication(apiKey),
                UrlResolver = (endpoint, url, ctx) => $"{cleanUrl}/v1/{{0}}{{1}}",
                RequestResolver = (request, data, streaming) =>
                    request.Headers.TryAddWithoutValidation("x-opencode-session", sessionId)
            });
        }

        return new TornadoApi(new Uri(cleanUrl + "/"), apiKey, provider);
    }
    public async IAsyncEnumerable<IMessageEvent> GenerateAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<Tool>? tools = null,
        JsonSchema? responseSchema = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var conv = api.Chat.CreateConversation();
        conv.Model = Model;
        
        // Populate messages cleanly
        conv.AddMessage(messages.Select(m => m.ToTornadoMessage()));

        conv.RequestParameters.Tools = tools?.Select(t => t.ToTornadoTool()).ToList();
        conv.RequestParameters.ResponseFormat = responseSchema != null ? ChatRequestResponseFormats.StructuredJson("response", responseSchema.ToJsonElement()) : null;
        conv.RequestParameters.StreamOptions = ChatStreamOptions.KnownOptionsIncludeUsage;
        conv.RequestParameters.MaxTokens = 4096;

        var channel = Channel.CreateUnbounded<IMessageEvent>();

        _ = Task.Run(async () =>
        {
            try
            {
                int nextId = 0;
                int? textBlockId = null;
                int? reasoningBlockId = null;
                bool started = false;

                // Tool mapping for deltas
                var toolBlocks = new Dictionary<int, int>(); // LlmTornado Index -> AgentCore blockId

                async ValueTask EnsureStarted()
                {
                    if (!started)
                    {
                        started = true;
                        await channel.Writer.WriteAsync(new MessageStart(Role.Assistant), ct);
                    }
                }

                ValueTask WriteContent(IContentEvent content) =>
                    channel.Writer.WriteAsync(new MessageDelta(Content: content), ct);

                async ValueTask CloseActiveBlocks(bool closeReasoning = true, bool closeText = true)
                {
                    if (closeText && textBlockId != null)
                    {
                        await WriteContent(new TextEnd(textBlockId.Value));
                        textBlockId = null;
                    }
                    if (closeReasoning && reasoningBlockId != null)
                    {
                        await WriteContent(new ReasoningEnd(reasoningBlockId.Value));
                        reasoningBlockId = null;
                    }
                }

                var handler = new ChatStreamEventHandler
                {
                    MessageTypeResolvedHandler = async (role) => await EnsureStarted(),
                    ReasoningTokenHandler = async (data) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks(closeReasoning: false);
                        
                        if (reasoningBlockId == null)
                        {
                            reasoningBlockId = nextId++;
                            await WriteContent(new ReasoningStart(reasoningBlockId.Value));
                        }
                        if (!string.IsNullOrEmpty(data.Content))
                        {
                            await WriteContent(new ReasoningDelta(reasoningBlockId.Value, data.Content));
                        }
                    },
                    MessageTokenExHandler = async (tokenData) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks(closeText: false);
                        
                        if (textBlockId == null)
                        {
                            textBlockId = nextId++;
                            await WriteContent(new TextStart(textBlockId.Value));
                        }
                        if (!string.IsNullOrEmpty(tokenData.Content))
                        {
                            await WriteContent(new TextDelta(textBlockId.Value, tokenData.Content));
                        }
                    },
                    FunctionCallDeltaHandler = async (delta) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks();

                        int toolIndex = delta.Index ?? 0;
                        if (!toolBlocks.TryGetValue(toolIndex, out int blockId))
                        {
                            blockId = nextId++;
                            toolBlocks[toolIndex] = blockId;
                            
                            var callId = delta.CallId ?? $"call_{blockId}";
                            await WriteContent(new ToolCallStart(blockId, callId, delta.Name ?? ""));
                        }

                        if (!string.IsNullOrEmpty(delta.ArgumentsDelta))
                        {
                            await WriteContent(new ToolCallDelta(blockId, delta.ArgumentsDelta));
                        }

                        if (delta.IsComplete)
                        {
                            await WriteContent(new ToolCallEnd(blockId));
                            toolBlocks.Remove(toolIndex);
                        }
                    },
                    OnFinished = async (data) =>
                    {
                        await EnsureStarted();
                        await CloseActiveBlocks();

                        foreach (var kvp in toolBlocks.OrderBy(x => x.Value))
                        {
                            await WriteContent(new ToolCallEnd(kvp.Value));
                        }
                        toolBlocks.Clear();

                        if (data.Usage != null)
                        { 
                            await channel.Writer.WriteAsync(new MessageDelta(Metadata: new TokenUsage(data.Usage.PromptTokens, data.Usage.CompletionTokens, data.Usage.TotalTokens)), ct);
                            await channel.Writer.WriteAsync(new MessageDelta(Metadata: new TornadoUsage(data.Usage)), ct);
                        }

                        await channel.Writer.WriteAsync(new MessageEnd(), ct);
                    }
                };

                await conv.StreamResponseRich(handler, ct);
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, ct);

        await foreach (var evt in channel.Reader.ReadAllAsync(ct))
        {
            yield return evt;
        }
    }
}
