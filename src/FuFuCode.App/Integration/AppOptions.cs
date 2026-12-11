using FuFuCode.Core;

namespace FuFuCode.App.Integration;

/// <summary>会话来源：默认接真实 FUMO 会话；--mock 回到脚本化演示会话。</summary>
public enum AppSessionMode
{
    Real,
    Mock,
}

/// <summary>命令行解析结果。仅组合根消费；视图与视图模型不感知启动参数。</summary>
public sealed record AppOptions(
    AppSessionMode Mode,
    string? ProjectPath,
    string? SessionId,
    // 自测隔离：AppSettingsStore/诊断的根目录覆盖；产品路径为 null（默认 LocalApplicationData/FuFuCode）。
    string? AppDataRootOverride = null,
    // 并行审阅：允许多个实例同时运行，并用标签区分窗口；不影响正常产品启动。
    bool ParallelReview = false,
    string? ReviewLabel = null,
    // 系统通知按钮的协议激活负载（fufucode-approval://...）；普通启动为 null。
    string? ActivationPayload = null,
    // 新窗口专用：忽略该项目最近会话，直接新建一条会话。
    bool NewSession = false,
    // 新窗口专用：与原窗口同时订阅 FumoHost 中的同一会话。
    bool ShareSession = false,
    bool StartGraph = false)
{
    public static readonly AppOptions Mock = new(AppSessionMode.Mock, null, null);

    /// <summary>本进程的设置/布局根目录（供 AppSettingsStore 与诊断摘要使用）。</summary>
    public FuFuCode.Core.AppDataLayout CreateAppDataLayout() => new(AppDataRootOverride);

    /// <summary>
    /// 支持开关：--mock（演示会话）、--project &lt;路径&gt;（工作目录；缺省回退最近项目，
    /// 仍无则进入“选择项目”态，不再以当前目录作缺省）、
    /// --session &lt;id&gt;（恢复指定会话，缺省恢复该项目最近会话）。
    /// </summary>
    public static AppOptions Parse(string[] args)
    {
        var mode = AppSessionMode.Real;
        string? project = null, session = null, dataRoot = null;
        var parallelReview = false;
        var newSession = false;
        var startGraph = false;
        string? reviewLabel = null;
        string? activation = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (ApprovalLink.LooksLikeApprovalLink(args[i]))
            {
                if (!ApprovalLink.TryParse(args[i], out _))
                    throw new System.ArgumentException("无效的 FuFuCode 审批链接");
                activation = args[i];
                continue;
            }
            if (args[i].StartsWith(ProductLinks.SessionScheme + ":", System.StringComparison.OrdinalIgnoreCase))
            {
                if (!SessionDeepLink.TryParse(args[i], out session, out project))
                    throw new System.ArgumentException("无效的 FuFuCode 会话链接");
                continue;
            }
            switch (args[i])
            {
                case "--mock":
                    mode = AppSessionMode.Mock;
                    break;
                case "--project" when i + 1 < args.Length:
                    project = args[++i];
                    break;
                case "--session" when i + 1 < args.Length:
                    session = args[++i];
                    break;
                case "--data-root" when i + 1 < args.Length:
                    dataRoot = System.IO.Path.GetFullPath(args[++i]);
                    break;
                case "--graph":
                    startGraph = true;
                    break;
                case "--new-session":
                    newSession = true;
                    break;
                case "--parallel-review":
                    parallelReview = true;
                    break;
                case "--review-label" when i + 1 < args.Length:
                    reviewLabel = args[++i];
                    parallelReview = true;
                    break;
            }
        }

        return new AppOptions(mode, project, session, dataRoot,
            parallelReview, reviewLabel, activation, newSession, StartGraph: startGraph);
    }
}
