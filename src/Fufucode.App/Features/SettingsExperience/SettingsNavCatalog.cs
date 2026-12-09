using System;
using System.Collections.Generic;
using System.Linq;

namespace Fufucode.App.Features.SettingsExperience;

/// <summary>设置左侧栏的一级分类层级（D2 三级架构）。</summary>
public enum SettingsNavTier
{
    /// <summary>基础类：外观、关于、网络、键盘、模型、储存。</summary>
    Basic,

    /// <summary>大功能：扩展、浏览器、终端、文件管理、Graph 与自主开发。</summary>
    Features,

    /// <summary>其他：默认收纳二级小功能配置（通知、配置、性能、工作台模块等）。</summary>
    Other,
}

/// <summary>一条左侧栏条目的定义。Icon 为 Fluent 图标键（不含 <c>Icon.</c> 前缀）。</summary>
public sealed record SettingsNavDefinition(
    string Id,
    string Title,
    SettingsNavTier Tier,
    string SearchTerms,
    string Icon = "Settings",
    string IconColor = "");

/// <summary>二级/三级设置页路由元数据（唯一真源）。</summary>
public sealed record SettingsSubPageDefinition(
    string Id,
    string Title,
    string SearchTerms = "");

/// <summary>
/// 设置左侧栏与子页的权威目录（唯一真源）。三级分类、条目顺序、搜索词与子页标题全部从这里读取；
/// 升降级偏好只在其上做叠加，不改动目录本身。
/// </summary>
public static class SettingsNavCatalog
{
    /// <summary>一级分类的展示顺序与标题。</summary>
    public static readonly IReadOnlyList<SettingsNavTier> TierOrder =
    [
        SettingsNavTier.Basic,
        SettingsNavTier.Features,
        SettingsNavTier.Other,
    ];

    /// <summary>一级目录条目，按展示顺序排列。</summary>
    public static readonly IReadOnlyList<SettingsNavDefinition> All =
    [
        // ── 基础类 ──
        new("appearance", "外观", SettingsNavTier.Basic,
            "主题 皮肤 skin Fluent 亮色 暗色 强调色 字体 英文 中文 font 字号 密度 圆角 阅读宽度 停靠区 页面位置 显隐 入口位置 appearance theme layout dock",
            "Color", "#4CC2FF"),
        new("about", "关于", SettingsNavTier.Basic,
            "版本 数据目录 配置目录 日志 诊断 更新 runtime about update", "Info", "#8A8A8E"),
        new("network", "网络与端点", SettingsNavTier.Basic,
            "代理 自定义端点 API Key 环境变量 URL proxy endpoint provider", "Globe", "#6CCB5F"),
        new("shortcuts", "键盘快捷键", SettingsNavTier.Basic,
            "快捷键 按键 绑定 冲突 keyboard shortcuts", "Keyboard", "#8A8A8E"),
        new("models", "模型与思考", SettingsNavTier.Basic,
            "模型 思考 等级 默认 提供商 model thinking provider", "Brain", "#FF9E4C"),
        new("security", "安全中心", SettingsNavTier.Basic,
            "安全 规则 文件 命令 网络 敏感 密钥 注入 审批 放行 审计 约束 security permissions secrets audit allowlist", "ShieldCheckmark", "#6CCB5F"),
        new("storage", "储存", SettingsNavTier.Basic,
            "空间 占用 缓存 日志 保留 清理 归档 已归档 storage cache logs archive", "Folder", "#8A8A8E"),
        new("performance", "性能与内存", SettingsNavTier.Basic,
            "内存 优化 软件渲染 GPU 动画 玻璃 终端 回滚 performance memory render gpu software",
            "Speedometer", "#FF9E4C"),
        new("advanced", "高级", SettingsNavTier.Basic,
            "高级 FUMO 内核 shell 命令解释器 PowerShell pwsh cmd Git Bash 超时 配置文件 run_command 联网 搜索 web_search native 影子 git 检查点 checkpoint checkpoints 写入隔离 沙箱 sandbox 可写目录 模型授权 子代理 subagent advanced kernel",
            "Wrench", "#8A8A8E"),

        // ── 大功能 ──
        new("marketplace", "扩展", SettingsNavTier.Features,
            "扩展 插件 市场 商店 安装 卸载 浏览器控制 电脑操控 extensions plugins marketplace",
            "PuzzlePiece", "#8B5CF6"),
        new("browser", "浏览器", SettingsNavTier.Features,
            "Browser Use 网页 导航 链接 CDP 控制 下载 历史 缓存 权限 扩展桥 browser cdp web", "Globe", "#3399FF"),
        new("terminal", "终端", SettingsNavTier.Features,
            "终端 命令 shell 输出 复制 粘贴 字体 terminal shell", "Terminal", "#4CC2FF"),
        new("files", "文件管理", SettingsNavTier.Features,
            "文件 管理 预览 目录 打开 资源管理器 files explorer preview", "Document", "#FFC83D"),
        new("automation", "Graph 与自主开发", SettingsNavTier.Features,
            "Graph 图谱 模块 层级 工单 自主开发 预算 并发 模型 扫描 禁用 automation autodev", "Automation", "#F1707B"),

        // ── 其他（默认收纳二级小功能） ──
        new("notifications", "通知", SettingsNavTier.Other,
            "完成 失败 权限 问题 审批 提醒 失焦 notification", "Alert", "#FFC83D"),
        new("background", "后台与托盘", SettingsNavTier.Other,
            "后台 常驻 托盘 关闭窗口 最小化 退出 单实例 tray background close minimize single instance",
            "WindowNew", "#4CC2FF"),
        new("config", "配置文件", SettingsNavTier.Other,
            "JSON 导入 导出 项目覆盖 全局 ui.json config", "Code", "#B48CFF"),
        new("perf-monitor", "性能", SettingsNavTier.Other,
            "性能 监控 耗时 延迟 卡顿 慢 追踪 trace 诊断 perf performance trace latency", "History", "#6CCB5F"),
        new("modules", "工作台模块", SettingsNavTier.Other,
            "浏览器 本地审查 启用 停用 内建 模块 browser module local-review", "PuzzlePiece", "#FF99A4"),
        new("functions", "会话与消息", SettingsNavTier.Other,
            "消息 摘要 头像 名称 输入区 显示 选项 功能 function detail", "AppsList", "#4CC2FF"),
        new("memory", "记忆", SettingsNavTier.Other,
            "记忆 记住 偏好 更正 MEMORY.md memory remember", "Brain", "#B48CFF"),
    ];

    /// <summary>二级/三级子页唯一真源（供面包屑与子页搜索复用）。</summary>
    public static readonly IReadOnlyList<SettingsSubPageDefinition> SubPages =
    [
        new("appearance", "外观", "主题 皮肤 skin Fluent 亮色 暗色 强调色 字号 密度 圆角 阅读宽度 theme accent font"),
        new("appearance.arrange", "前端功能排布", "停靠区 页面位置 显隐 状态栏 入口位置 dock layout page"),
        new("appearance.arrange.aux", "辅助栏", "辅助 left right auxiliary"),
        new("functions", "会话与消息", "消息 摘要 头像 名称 输入区 显示 message"),
        new("functions.names", "名称", "名称 用户称呼 助手名称 name"),
        new("functions.floating", "通知提示", "通知 提醒 渠道 浮动 notifications"),
        new("models.providers", "提供商", "提供商 端点 provider endpoint 模型 model magpie"),
        new("models.providers.add", "添加提供商", "添加 提供商 预设 provider preset"),
        new("models.providers.edit", "选择模型", "模型 选择 勾选 model select"),
        new("marketplace.backend", "后端内核", "后端 内核 engine backend native"),
        new("marketplace.capability", "智能体能力", "能力 浏览器控制 电脑操控 capability browser computer"),
        new("marketplace.service", "后台服务", "服务 后台 service remote"),
        new("marketplace.automation", "工作流与自动化", "自动化 工作流 automation workflow"),
        new("marketplace.workspace", "工作区", "工作区 终端 文件 workspace terminal layerfs"),
        new("marketplace.tools", "工具扩展", "工具 扩展 tools extension"),
        new("security.files", "文件规则", "路径 文件 权限 file"),
        new("security.commands", "命令规则", "程序 命令 高危 shell command"),
        new("security.network", "网络规则", "域名 HTTP network"),
        new("security.sensitive", "敏感信息保护", "敏感 密钥 token secret"),
        new("security.prompts", "系统提示约束", "提示 约束 prompt review"),
        new("security.allowlist", "始终允许放行表", "始终允许 放行 审批 allowlist approval"),
        new("security.audit", "安全审计", "审计 日志 audit"),
        new("storage.archive", "已归档", "归档 已归档 项目 会话 恢复 打开 列表 archive archived project session restore"),
    ];

    /// <summary>默认选中的分类（第一个基础类条目）。</summary>
    public static string DefaultCategoryId => All[0].Id;

    /// <summary>分类标题（一级分类）。</summary>
    public static string TierTitle(SettingsNavTier tier) => tier switch
    {
        SettingsNavTier.Basic => "基础类",
        SettingsNavTier.Features => "大功能",
        _ => "其他",
    };

    public static SettingsNavDefinition? Find(string id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    public static SettingsSubPageDefinition? FindSubPage(string id) =>
        SubPages.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    /// <summary>目录中的原始层级；未知 id 返回 null。</summary>
    public static SettingsNavTier? TierOf(string id) => Find(id)?.Tier;
}
