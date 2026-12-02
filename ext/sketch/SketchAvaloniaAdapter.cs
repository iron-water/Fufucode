using System;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Sketch;

/// <summary>草图绘制工具的 Avalonia 视图适配器：向输入栏挂载“绘制草图”动作。</summary>
public sealed class SketchAvaloniaAdapter : IPluginViewAdapter
{
    public string PluginId => "tool.sketch";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        scope.AddComposer(new PluginComposerContribution("绘制草图", ExecuteAsync));
        return Task.CompletedTask;
    }

    private static async Task ExecuteAsync(PluginComposerContext context)
    {
        if (!context.SupportsImages)
        {
            context.Notify?.Invoke("当前会话或模型未声明图片输入能力，无法发送草图。");
            return;
        }

        try
        {
            var editor = new SketchEditorWindow();
            if (!await context.ShowDialogAsync(editor) || string.IsNullOrWhiteSpace(editor.ExportedPath)) return;
            await context.AttachImageAsync(editor.ExportedPath);
        }
        catch (Exception error)
        {
            context.Notify?.Invoke("草图插件失败：" + error.GetBaseException().Message);
        }
    }
}
