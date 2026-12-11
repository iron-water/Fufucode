using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Codex;

/// <summary>Codex 后端扩展：激活时登记会话工厂，停用时作用域撤回；不在激活时探测或启动进程。</summary>
public sealed class CodexBackendExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        scope.AddBackend(new CodexSessionFactory());
        return Task.CompletedTask;
    }
}

/// <summary>Codex 官方 CLI 的 `codex exec --json` 协议适配工厂。</summary>
public sealed class CodexSessionFactory : IBackendSessionFactory
{
    public BackendId Backend => BackendId.Codex;

    public async Task<BackendSessionOpenResult> OpenAsync(
        BackendSessionOpenRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ExecutablePath))
            throw new FileNotFoundException(
                "未找到 Codex CLI。请安装官方 Codex（npm 全局或独立安装），或用 --codex-exe 指定可执行文件。");

        var chat = new CodexChatSession(
            request.ExecutablePath, request.ProjectPath, request.PersistFilePath,
            request.ResumeSessionId, request.Settings.Current.SelectedModel);
        var coordinator = new CodexSessionCoordinator(chat);
        await coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
        if (request.SessionIdChanged is not null) chat.SessionIdChanged += id => request.SessionIdChanged(id);

        var messages = CliSessionHistory.Load(request.PersistFilePath);
        chat.RestoreHistory(messages);
        var interrupted = request.WasActive ||
            (messages.Count > 0 && messages[^1].Role == PureAgentRole.User);

        return new BackendSessionOpenResult(coordinator, chat, messages, interrupted, chat.SessionId);
    }
}
