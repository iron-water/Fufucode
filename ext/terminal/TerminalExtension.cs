using Fufucode.App.Features.Extensions;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.Terminal;

/// <summary>交互终端的 App 部件：登记终端停靠页，设置存于扩展数据目录。</summary>
public sealed class TerminalExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var dataDirectory = scope.Context.DataDirectory;
        scope.AddPage(new ExtensionPage("terminal", "终端", "Terminal", () => new TerminalDockPage(dataDirectory)));
        return Task.CompletedTask;
    }
}
