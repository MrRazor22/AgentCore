using System;
using System.IO;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using VisualStudioAgent.Abstractions;

namespace VisualStudioAgent.Services;

public sealed class VsAdapter(
    IVsEditorService editor,
    IVsSearchService search,
    IVsTerminalService terminal,
    ITodoManager todo) : IAgentClientRpc
{
    public event Func<string, Task>? AgentEventReceived;

    private static string GetSlnDir()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var dte = (DTE?)Package.GetGlobalService(typeof(DTE));
        return (!string.IsNullOrEmpty(dte?.Solution?.FullName))
            ? Path.GetDirectoryName(dte!.Solution.FullName) ?? Environment.CurrentDirectory
            : Environment.CurrentDirectory;
    }

    private static string ResolvePath(string path, string slnDir) =>
        Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(slnDir, path));

    public async Task<string> ReadFileAsync(string filePath, int startLine = 1, int endLine = 0)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        return await editor.ReadFileAsync(ResolvePath(filePath, GetSlnDir()), startLine, endLine);
    }

    public async Task<string> EditFileAsync(string filePath, string targetContent = "", string replacementContent = "", bool safeToAutoRun = false)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        return await editor.EditFileAsync(ResolvePath(filePath, GetSlnDir()), targetContent, replacementContent);
    }

    public async Task<string> SearchAsync(string? path = null, string? query = null, string? include = null, bool isRegex = false, bool caseSensitive = false)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        string root = GetSlnDir();
        return await search.SearchAsync(!string.IsNullOrWhiteSpace(path) ? ResolvePath(path!, root) : root, query, include, isRegex, caseSensitive);
    }

    public async Task<string> RunCommandAsync(string? commandLine = null, string? commandId = null, string? cwd = null, bool background = false, bool notifyOnCompletion = true, int outputCharacterCount = 20_000, bool safeToAutoRun = false)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        string root = GetSlnDir();
        var (result, isError) = await terminal.RunCommandAsync(commandLine ?? "", !string.IsNullOrWhiteSpace(cwd) ? ResolvePath(cwd!, root) : root, outputCharacterCount);
        return isError ? $"Error: {result}" : result;
    }

    public Task<string> TodoListAsync(string[]? todos = null) =>
        Task.FromResult(todo.Update(todos));

    public Task OnAgentEventAsync(string jsonMessage) =>
        AgentEventReceived?.Invoke(jsonMessage) ?? Task.CompletedTask;
}
