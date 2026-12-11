namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession : IFuiSessionTitleSession
{
    // 只读持久化原始标题（未命名时为 null）；不能回退到 _remote.Info.Name，
    // 因为 HubSession.Describe 用 SessionTitles.Display 把未命名会话填成了占位词“新会话”，会误判为已命名。
    public string? SessionTitle => string.IsNullOrWhiteSpace(_remote.State.Title) ? null : _remote.State.Title;

    /// <summary>应用自动生成的标题；用户亲自命名走工作台的 rename。</summary>
    public Task RenameSessionAsync(string title, CancellationToken ct) =>
        RenameSessionByAiAsync(title, unlockUserSet: false, ct);

    public async Task RenameSessionByAiAsync(string title, bool unlockUserSet, CancellationToken ct)
    {
        var clean = FuiTerminalTitle.NormalizeSessionTitle(title)
            ?? throw new ArgumentException("会话标题不能为空。");
        using var operation = BeginOperation(ct);
        await FuiHostCalls.Run(() => _remote.RenameAsync(clean, userSet: false, operation.Token, clearUserSet: unlockUserSet));
    }

    public async Task<string?> GenerateAutoTitleAsync(string userPrompt, string assistantReply,
        string? preferredModel, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userPrompt) || _closing) return null;
        using var operation = BeginOperation(ct);
        var title = await FuiHostCalls.Run(() => _remote.GenerateTitleAsync(userPrompt, assistantReply, preferredModel, operation.Token));
        return title is null ? null : FuiTerminalTitle.NormalizeSessionTitle(title);
    }
}
