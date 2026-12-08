using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.Dsh;

/// <summary>Dsh 后端扩展：激活时登记会话工厂，停用时作用域撤回；不在激活时探测或启动进程。</summary>
public sealed class DshBackendExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        scope.AddBackend(new DshSessionFactory());
        return Task.CompletedTask;
    }
}

/// <summary>DeepSeek Harness 官方 CLI 的 `--profile headless --json` 协议适配工厂。</summary>
public sealed class DshSessionFactory : IBackendSessionFactory
{
    public BackendId Backend => BackendId.Dsh;

    public async Task<BackendSessionOpenResult> OpenAsync(
        BackendSessionOpenRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ExecutablePath))
            throw new FileNotFoundException(
                "未找到 DeepSeek Harness CLI。请安装 DSH，或用 --dsh-exe 指定可执行文件。");

        var chat = new DshChatSession(
            request.ExecutablePath, request.ProjectPath, request.PersistFilePath,
            request.ResumeSessionId);
        var coordinator = new DshSessionCoordinator(chat);
        await coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
        if (request.SessionIdChanged is not null) chat.SessionIdChanged += id => request.SessionIdChanged(id);

        var messages = CliSessionHistory.Load(request.PersistFilePath);
        chat.RestoreHistory(messages);
        var interrupted = request.WasActive ||
            (messages.Count > 0 && messages[^1].Role == PureAgentRole.User);

        return new BackendSessionOpenResult(coordinator, chat, messages, interrupted, chat.SessionId);
    }
}
