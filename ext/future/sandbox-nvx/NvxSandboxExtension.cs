using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Nvx;

/// <summary>
/// NVX 沙箱扩展。NVX/OpenVMM 载荷由统一 runtime/nvx 工具链提供，不随默认 Core 分发。
/// </summary>
public sealed class NvxSandboxExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISandboxExecutionService)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var service = scope.Get<ISandboxExecutionService>();
        scope.AddPanel(new ExtensionPanel("nvx-sandbox", "NVX 沙箱", () => BuildSnapshot(service)));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(ISandboxExecutionService? service)
    {
        // 不用普通主机进程冒充 NVX 微虚拟机。此版本没有 NVX 启动器，也不向模型声明空工具。
        string[] rows = ["NVX 微虚拟机执行器未实现"];
        return new ExtensionPanelSnapshot(
            "NVX 沙箱",
            [
                new("宿主接线", service is not null ? "已接线" : "未接线"),
                new("NVX 可用状态", "不可用"),
                new("提供方", service?.ProviderId ?? "无"),
            ],
            rows,
            Array.Empty<ExtensionPanelAction>());
    }
}
