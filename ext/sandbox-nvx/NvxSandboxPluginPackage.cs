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
        scope.AddTools(new NvxSandboxToolHandler(scope.Context.GetService<ISandboxExecutionService>()));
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
        var rows = service switch
        {
            null => new[] { "未接线 ISandboxExecutionService" },
            { IsAvailable: false } => new[] { service.UnavailableReason ?? "沙箱运行环境不可用" },
            _ => Array.Empty<string>(),
        };
        return new PluginDataPanelSnapshot(
            "NVX 沙箱",
            [
                new("宿主接线", service is not null ? "已接线" : "未接线"),
                new("可用状态", service?.IsAvailable == true ? "可用" : "不可用"),
                new("提供方", service?.ProviderId ?? "无"),
            ],
            rows,
            Array.Empty<PluginPanelAction>());
    }
}

/// <summary>NVX 工具适配器骨架；真实宿主接线前拒绝执行并给出明确原因。</summary>
public sealed class NvxSandboxToolHandler : IPluginToolHandler
{
    private const string ExecuteTool = "sandbox_nvx_execute";
    private static readonly PluginToolRegistration Registration = new(
        ExecuteTool,
        "在 NVX 硬件隔离微虚拟机中执行一次工作负载。",
        "{\"type\":\"object\",\"properties\":{\"argv\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"cwd\":{\"type\":\"string\"},\"timeoutMs\":{\"type\":\"integer\"}},\"required\":[\"argv\"]}",
        PluginCapability.SandboxExecution);
    private readonly ISandboxExecutionService? _service;

    public NvxSandboxToolHandler(ISandboxExecutionService? service) => _service = service;
    public IReadOnlyList<PluginToolRegistration> Registrations => [Registration];
    public PluginCapability? Capability => PluginCapability.SandboxExecution;

    public Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
        Task.FromResult(new PureToolResult(call.Id, false,
            _service is null ? "NVX 沙箱宿主尚未接线。" : "NVX 沙箱执行适配器尚未完成请求解析接线。"));
}
