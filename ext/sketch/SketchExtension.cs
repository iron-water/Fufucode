using System;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Sketch;

/// <summary>草图扩展（App 端）：向输入栏挂载“绘制草图”动作。</summary>
public sealed class SketchExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        scope.AddComposer(new ExtensionComposer("绘制草图", ExecuteAsync));
        return Task.CompletedTask;
    }

    private static async Task ExecuteAsync(ExtensionComposerContext context)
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
            context.Notify?.Invoke("草图失败：" + error.GetBaseException().Message);
        }
    }
}
