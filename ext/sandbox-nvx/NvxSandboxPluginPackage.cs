using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Nvx;

/// <summary>
/// NVX 沙箱的可选插件入口。NVX/OpenVMM 载荷由统一 runtime/nvx 工具链提供，
/// 不随默认 Fufucode Core 程序集分发。
/// </summary>
public sealed class NvxSandboxPluginPackage : IPluginPackage
{
    public System.Collections.Generic.IReadOnlyList<System.Type> Optional => [typeof(ISandboxExecutionService)];
    public string Id => "sandbox.nvx";
    public string Version => "0.1.0";

    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.AddDataPanel(new PluginDataPanel(
            Id,
            "nvx-sandbox",
            "NVX 沙箱",
            () => BuildSnapshot(scope.Context)));
        return Task.CompletedTask;
    }

    private static PluginDataPanelSnapshot BuildSnapshot(PluginPackageContext context)
    {
        var service = context.GetService<ISandboxExecutionService>();
        // 不用普通主机进程冒充 NVX 微虚拟机。此版本没有 NVX 启动器，也不向模型声明空工具。
        string[] rows = ["NVX 微虚拟机执行器未实现"];
        return new PluginDataPanelSnapshot(
            "NVX 沙箱",
            [
                new("宿主接线", service is not null ? "已接线" : "未接线"),
                new("NVX 可用状态", "不可用"),
                new("提供方", service?.ProviderId ?? "无"),
            ],
            rows,
            Array.Empty<PluginPanelAction>());
    }
}
