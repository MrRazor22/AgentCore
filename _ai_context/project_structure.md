# Project Structure

```text
AgentCore-Main/
├── AgentCore/
│   ├── Context/
│   │   ├── Primitives/
│   │   │   ├── Assembler.cs
│   │   │   ├── Normalizer.cs
│   │   │   ├── Summarizer.cs
│   │   │   ├── Tokenizer.cs
│   │   │   └── Truncator.cs
│   │   ├── ChatContext.cs
│   │   ├── ContextExtensions.cs
│   │   └── ContextLayer.cs
│   ├── LLM/
│   │   ├── Chat/
│   │   │   ├── Content.cs
│   │   │   └── Message.cs
│   │   ├── Schema/
│   │   │   ├── JsonSchema.cs
│   │   │   ├── JsonSchemaBuilder.cs
│   │   │   └── JsonSchemaExtensions.cs
│   │   ├── ILLM.cs
│   │   ├── LLMExtensions.cs
│   │   └── LLMLayer.cs
│   ├── Tool/
│   │   ├── InternalTools/
│   │   ├── Tools/
│   │   │   ├── MethodTool.cs
│   │   │   └── MethodToolExtensions.cs
│   │   ├── Toolbox.cs
│   │   ├── ToolboxExtensions.cs
│   │   └── ToolboxLayer.cs
│   ├── Agent.cs
│   ├── AgentExtensions.cs
│   └── MessageEvents.cs
├── AgentCore.Host/
│   ├── Abstractions/
│   │   └── IVsIdeRpc.cs
│   ├── Ipc/
│   ├── Properties/
│   ├── Skills/
│   │   ├── codeagent/
│   │   ├── Skill.cs
│   │   ├── SkillManager.cs
│   │   └── SkillTool.cs
│   ├── Tools/
│   │   ├── OutputHelpers.cs
│   │   ├── ScheduleTool.cs
│   │   └── WebTools.cs
│   ├── App.cs
│   ├── GlobalUsings.cs
│   └── VsStudioTools.cs
├── AgentCore.Layers/
│   ├── Chat/
│   │   ├── Store/
│   │   │   ├── ChatStore.cs
│   │   │   ├── StoreJson.cs
│   │   │   └── WalStore.cs
│   │   ├── ChatPersistenceLayer.cs
│   │   └── ContextLayerExtensions.cs
│   ├── LLM/
│   │   ├── InputGuardrailLayer.cs
│   │   ├── LLMLayerExtensions.cs
│   │   ├── RateLimitLayer.cs
│   │   ├── RetryLayer.cs
│   │   └── ToolCallDetectionLayer.cs
│   ├── Tool/
│   │   ├── ToolApprovalLayer.cs
│   │   ├── ToolDiscoveryLayer.cs
│   │   └── ToolingLayerExtensions.cs
│   └── LayerMutationExtensions.cs
├── AgentCore.LLM.Tornado/
│   ├── TornadoAdapterExtensions.cs
│   └── TornadoLLM.cs
├── AgentCore.MCP/
│   ├── McpTool.cs
│   └── McpToolBuilderExtensions.cs
├── agentcore_T02/
│   └── TelemetryLayer.cs
├── agentcore_T04/
│   └── CacheLayer.cs
├── agentcore_T05/
│   └── RateLimitLayer.cs
├── agentcore_T06/
│   └── GuardrailLayer.cs
├── agentcore_T10/
│   └── StreamObservationLayer.cs
├── agentcore_T11/
│   └── InterruptionLayer.cs
├── agentcore_T12/
│   └── DynamicToolboxLayer.cs
├── pilot_agentcore_T01/
│   └── RetryLayer.cs
├── pilot_agentcore_T01_R2/
│   └── RetryLayer.cs
```
