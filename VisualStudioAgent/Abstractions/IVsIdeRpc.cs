using System.Threading.Tasks;

namespace VisualStudioAgent.Abstractions;

public interface IVsIdeRpc
{
    Task<string> ReadFileAsync(string filePath, int startLine = 1, int endLine = 0);
    Task<string> EditFileAsync(string filePath, string targetContent = "", string replacementContent = "", bool safeToAutoRun = false);
    Task<string> SearchAsync(string? path = null, string? query = null, string? include = null, bool isRegex = false, bool caseSensitive = false);
    Task<string> RunCommandAsync(string? commandLine = null, string? commandId = null, string? cwd = null, bool background = false, bool notifyOnCompletion = true, int outputCharacterCount = 20_000, bool safeToAutoRun = false);
    Task<string> TodoListAsync(string[]? todos = null);
}

public interface IAgentClientRpc : IVsIdeRpc
{
    Task OnAgentEventAsync(string jsonMessage);
}

public interface IAgentHostRpc
{
    Task PostClientMessageAsync(string jsonMessage);
}
