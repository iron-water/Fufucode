namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession : IFuiSessionTitleSession
{
    public string? SessionTitle => _remote.State.Title ?? _remote.Info.Name;

    /// <summary>应用自动生成的标题；用户亲自命名走工作台的 rename。</summary>
    public async Task RenameSessionAsync(string title, CancellationToken ct)
    {
        var clean = FuiTerminalTitle.NormalizeSessionTitle(title)
            ?? throw new ArgumentException("会话标题不能为空。");
        using var operation = BeginOperation(ct);
        await FuiHostCalls.Run(() => _remote.RenameAsync(clean, userSet: false, operation.Token));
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
