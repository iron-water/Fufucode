using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Abstractions;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;
using Fufucode.Plugins.AutoDev.Graph;

namespace Fufucode.App.Integration;

/// <summary>Runs a project ticket through the same persistent FUMO sessions as Chat.</summary>
public sealed class GraphNativeExecutor : IGraphRunExecutor, IGraphIndependentReviewer
{
    public GraphNativeExecutor(AppDataLayout layout, Func<GraphRunRequest, IPluginToolHandler?> tools,
        Func<PersistentSession, Task<IDisposable?>>? attachApproval = null,
        Func<string, bool>? sessionInUse = null, Func<GraphRunRequest, bool>? authorize = null,
        Func<GraphRunRequest, Task<GraphIntegrationRepairBinding?>>? resolveRepair = null,
        Func<string, bool>? toolAllowed = null, string? thinkingLevel = null, int? maxIterations = null) { }

    // 旧 Native* 挂钩已移除。不能以不受角色约束的 Chat 代替受管执行。
    public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken token) =>
        throw new NotSupportedException("Graph 执行器待对接新的 FUMO 宿主契约。");

    Task<GraphRunResult> IGraphIndependentReviewer.ReviewAsync(GraphIndependentReviewRun review, CancellationToken token) =>
        throw new NotSupportedException("Graph 独立验证器待对接新的 FUMO 宿主契约。");
}
