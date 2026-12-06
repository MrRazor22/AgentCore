using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentCore.LLM;
using AgentCore.LLM.Chat;
using AgentCore.LLM.Schema;

namespace AgentCore.Tool.Tools;

using Tool = AgentCore.Tool.Tool;

[AttributeUsage(AttributeTargets.Method)]
public sealed class ToolAttribute(string? name = null, string? description = null) : Attribute
{
    public string? Name { get; } = name;
    public string? Description { get; } = description;
}

public sealed class MethodTool
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: true) }
    };

    private readonly MethodInvoker _invoker;
    private readonly object? _target;
    private readonly Func<JsonObject, CancellationToken, object?>[] _extractors;
    private readonly Func<Task, object?>? _taskResultGetter;

    public string Name { get; }
    public string Description { get; }
    public JsonSchema Parameters { get; }
    public IReadOnlyList<IMetadata>? Metadata { get; }

    public MethodTool(
        MethodInfo method,
        object? target = null,
        string? name = null,
        string? description = null,
        JsonSchema? schema = null,
        IEnumerable<IMetadata>? extraMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (!method.IsStatic && target == null) throw new ArgumentException("Instance methods require target.", nameof(target));

        _invoker = MethodInvoker.Create(method);
        _target = target;
        _extractors = method.GetParameters().Select(CreateExtractor).ToArray();

        var metadata = method.GetCustomAttributes().OfType<IMetadata>().Concat(extraMetadata ?? []).ToList();
        var toolAttr = method.GetCustomAttribute<ToolAttribute>();
        Name = !string.IsNullOrWhiteSpace(name) ? name : toolAttr?.Name ?? method.Name;
        Description = description ?? toolAttr?.Description ?? method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? Name;
        Parameters = schema ?? BuildSchema(method);
        Metadata = metadata.Count > 0 ? metadata : null;

        if (typeof(Task).IsAssignableFrom(method.ReturnType) && method.ReturnType.IsGenericType)
        {
            var p = Expression.Parameter(typeof(Task), "t");
            _taskResultGetter = Expression.Lambda<Func<Task, object?>>(
                Expression.Convert(Expression.Property(Expression.Convert(p, method.ReturnType), "Result"), typeof(object)), p).Compile();
        }
    }

    public Tool ToTool() => new(Name, Description, Parameters, InvokeStreamingAsync, Metadata);
    public static implicit operator Tool(MethodTool mt) => mt.ToTool();

    public static IReadOnlyList<Tool> FromInstance(object instance, IEnumerable<IMetadata>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        return instance.GetType().GetMethods(flags)
            .Where(m => m.GetCustomAttribute<ToolAttribute>() != null)
            .Select(m => new MethodTool(m, m.IsStatic ? null : instance, extraMetadata: metadata).ToTool())
            .ToArray();
    }

    public async IAsyncEnumerable<IContentEvent> InvokeStreamingAsync(
        JsonObject arguments,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var args = _extractors.Length == 0 ? [] : new object?[_extractors.Length];
        for (int i = 0; i < _extractors.Length; i++) args[i] = _extractors[i](arguments, ct);

        var result = _invoker.Invoke(_target, args);
        if (result is Task task)
        {
            await task.ConfigureAwait(false);
            result = _taskResultGetter != null ? _taskResultGetter(task) : null;
        }

        var contents = ToContentList(result);
        for (int i = 0; i < contents.Count; i++) yield return contents[i];
    }

    private static Func<JsonObject, CancellationToken, object?> CreateExtractor(ParameterInfo p)
    {
        var name = p.Name!;
        var type = p.ParameterType;
        if (type == typeof(CancellationToken)) return (_, ct) => ct;
        return (obj, _) => obj.TryGetPropertyValue(name, out var node) && node != null
            ? JsonSerializer.Deserialize(node, type, JsonOptions)
            : (p.HasDefaultValue ? p.DefaultValue : (type.IsValueType ? Activator.CreateInstance(type) : null));
    }

    private static IReadOnlyList<IContent> ToContentList(object? raw) => raw switch
    {
        null => [new Text(string.Empty)],
        IContent c => [c],
        IReadOnlyList<IContent> list => list,
        IEnumerable<IContent> enumContents => enumContents.ToList(),
        string s => [new Text(s)],
        _ => [new Text(JsonSerializer.Serialize(raw))]
    };

    private static JsonSchema BuildSchema(MethodInfo method)
    {
        var builder = new JsonSchemaBuilder().Type<object>().AdditionalProperties(false);
        builder.Properties(new JsonObject());
        foreach (var p in method.GetParameters())
        {
            if (p.ParameterType == typeof(CancellationToken)) continue;
            var desc = p.GetCustomAttribute<DescriptionAttribute>()?.Description ?? p.Name!;
            builder.AddProperty(p.Name!, new JsonSchemaBuilder(p.ParameterType.GetSchemaForType()).Description(desc).Build(), required: !p.IsOptional);
        }
        return builder.Build();
    }
}
