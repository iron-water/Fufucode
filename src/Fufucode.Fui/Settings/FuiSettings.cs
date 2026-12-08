using System.Text.Json;

namespace Fufucode.Fui;

internal enum FuiEnterAction
{
    Newline,
    Send,
    Steer,
    Queue
}

internal sealed record FuiEnterProfile(
    string Id,
    string Label,
    IReadOnlyDictionary<string, FuiEnterAction> Bindings);

// The selected profile is persisted by id. Bindings stay action-oriented so a later
// per-action editor can override one chord without inventing controller-side switches.
internal static class FuiEnterProfiles
{
    internal const string IdleSendId = "send";
    internal const string IdleNewlineId = "newline";

    internal static readonly FuiEnterProfile IdleSend = new(
        IdleSendId,
        "Enter 发送",
        Bindings(
            ("idle.enter", FuiEnterAction.Send),
            ("idle.shift-enter", FuiEnterAction.Newline),
            ("idle.ctrl-enter", FuiEnterAction.Newline),
            ("idle.ctrl-shift-enter", FuiEnterAction.Newline),
            ("busy.enter", FuiEnterAction.Steer),
            ("busy.shift-enter", FuiEnterAction.Newline),
            ("busy.ctrl-enter", FuiEnterAction.Queue),
            ("busy.ctrl-shift-enter", FuiEnterAction.Queue)));

    internal static readonly FuiEnterProfile IdleNewline = new(
        IdleNewlineId,
        "Enter 换行 (Ctrl+Enter 提交/插队 · Shift+Enter 排队)",
        Bindings(
            ("idle.enter", FuiEnterAction.Newline),
            ("idle.shift-enter", FuiEnterAction.Newline),
            ("idle.ctrl-enter", FuiEnterAction.Send),
            ("idle.ctrl-shift-enter", FuiEnterAction.Send),
            ("busy.enter", FuiEnterAction.Newline),
            ("busy.shift-enter", FuiEnterAction.Queue),
            ("busy.ctrl-enter", FuiEnterAction.Steer),
            ("busy.ctrl-shift-enter", FuiEnterAction.Steer)));

    internal static readonly FuiEnterProfile[] All = [IdleNewline, IdleSend];
    internal static readonly string[] Ids = All.Select(profile => profile.Id).ToArray();

    internal static FuiEnterProfile Find(string id) =>
        All.FirstOrDefault(profile => profile.Id == id) ?? IdleNewline;

    internal static FuiEnterAction Resolve(FuiSettings settings, bool busy, bool control, bool shift, bool alt)
    {
        if (alt) return FuiEnterAction.Newline;
        var profile = Find(settings.EnterScheme);
        var key = (busy ? "busy." : "idle.") + (control ? "ctrl-" : "") +
            (shift ? "shift-" : "") + "enter";
        return profile.Bindings.GetValueOrDefault(key, FuiEnterAction.Newline);
    }

    internal static string Help(string id) => id == IdleSendId
        ? "Enter 方案：空闲 Enter 发送，Shift+Enter 换行；运行中 Enter 插话，Shift+Enter 换行，Ctrl+Enter 排队"
        : "Enter 方案：空闲 Enter 换行，Ctrl+Enter 提交；运行中 Enter 换行，Ctrl+Enter 插队，Shift+Enter 排队";

    private static IReadOnlyDictionary<string, FuiEnterAction> Bindings(
        params (string Key, FuiEnterAction Action)[] values) =>
        values.ToDictionary(item => item.Key, item => item.Action, StringComparer.Ordinal);
}

internal sealed record FuiSettings
{
    internal const int CurrentVersion = 2;

    public int Version { get; init; } = CurrentVersion;
    private string _toolDetail = "collapsed";
    public string Theme { get; init; } = "auto";
    public string BorderColor { get; init; } = FuiBorderColors.DefaultId;
    public bool ShowThinking { get; init; } = true;
    public string ToolDetail { get => _toolDetail; init => _toolDetail = value; }
    // Legacy source/JSON compatibility. Reading is true for compact or detailed;
    // writing true selects the compact expanded state.
    public bool ExpandTools
    {
        get => _toolDetail != "collapsed";
        init => _toolDetail = value ? "compact" : "collapsed";
    }
    public string Hyperlinks { get; init; } = "auto";
    public string DesktopNotifications { get; init; } = "auto";
    public bool NotificationSound { get; init; } = true;
    public string SoundOnComplete { get; init; } = FuiAudioPlayer.DefaultCompleteId;
    public string SoundOnAttention { get; init; } = FuiAudioPlayer.DefaultAttentionId;
    public string SoundOnError { get; init; } = FuiAudioPlayer.DefaultErrorId;
    public string SoundOnBackground { get; init; } = FuiAudioPlayer.DefaultBackgroundId;
    public IReadOnlyList<string> StatusSegments { get; init; } = FuiStatusSegmentCatalog.DefaultEnabled;
    public bool CompactCards { get; init; } = true;
    public bool CopyOnSelect { get; init; }
    public bool MouseWheel { get; init; } = true;
    public int WheelLines { get; init; }
    public string PlanDockMode { get; init; } = "compact";
    public int TimelinePageSize { get; init; } = FuiSidePanelCatalog.MaxTicksPerPage;
    public int LargePasteLines { get; init; } = Composer.LargePasteMenuLines;
    public int MaxDraftRows { get; init; } = 6;
    public string EmojiAutocomplete { get; init; } = "auto";
    public bool VimMode { get; init; }
    public string ComposerShape { get; init; } = "box";
    public bool ShowWelcome { get; init; } = true;
    public string EnterScheme { get; init; } = FuiEnterProfiles.IdleNewlineId;
    public bool SidePanelOpen { get; init; }
    public string SidePanelId { get; init; } = "info";
    public double SidePanelRatio { get; init; } = FuiSidePanelCatalog.DefaultRatio;
    public bool SidePanelTimeline { get; init; } = true;
    public bool RightPanelOpen { get; init; }
    public string RightPanelId { get; init; } = "plan";
    public double RightPanelRatio { get; init; } = FuiSidePanelCatalog.DefaultRightRatio;
    public bool RightPanelTimeline { get; init; } = true;
    private string _autoTitleMode = "first";
    public string AutoTitleMode { get => _autoTitleMode; init => _autoTitleMode = value; }
    // Legacy bool compatibility: true => "first", false => "off".
    public bool AutoTitle
    {
        get => _autoTitleMode is "first" or "every";
        init => _autoTitleMode = value ? "first" : "off";
    }
    public int AutoTitleInterval { get; init; } = 1;
    public string TitleModel { get; init; } = "";
    public string ExitWhileRunning { get; init; } = "ask";
    public string MathSyntax { get; init; } = "latex";
    public string InlineMathMode { get; init; } = "auto";
    public string MathColorMode { get; init; } = "explicit";
    public double MathScale { get; init; } = 1.0;
    public double MathBrightness { get; init; } = 1.15;
    public string TikzRenderer { get; init; } = "builtin";
    public string GraphicsMode { get; init; } = "auto";
    public bool MarkdownTypographer { get; init; }
    public bool MarkdownNumberedHeadings { get; init; }
    public bool MarkdownCodeLineNumbers { get; init; } = true;
    public IReadOnlyDictionary<string, string> Keybindings { get; init; } = FuiKeyBindingCatalog.DefaultBindings;
    /// <summary>Preserves unknown future JSON fields on read/write round-trips for forward compatibility.</summary>
    internal IReadOnlyDictionary<string, string>? ExtraJsonFields { get; init; }

    internal static FuiSettings Default { get; } = new();
}

internal sealed record FuiSettingsUpdateResult(bool Ok, string? Error)
{
    internal static FuiSettingsUpdateResult Success { get; } = new(true, null);
}

/// <summary>
/// FUI-only presentation settings. This deliberately does not read or mutate the GUI/CLI settings store.
/// </summary>
internal sealed class FuiSettingsStore
{
    private const string RelativePath = "fui/settings.json";
    private readonly object _gate = new();
    private readonly bool _persistent;

    private FuiSettingsStore(string dataRoot, string path, FuiSettings current, string? loadIssue, bool persistent)
    {
        DataRoot = dataRoot;
        Path = path;
        Current = current;
        LoadIssue = loadIssue;
        _persistent = persistent;
    }

    internal string DataRoot { get; }
    internal string Path { get; }
    internal FuiSettings Current { get; private set; }
    internal string? LoadIssue { get; private set; }

    internal static FuiSettingsStore Load(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var root = System.IO.Path.GetFullPath(dataRoot);
        var path = System.IO.Path.Combine(root, RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        var current = FuiSettings.Default;
        string? issue = null;
        var migrated = false;
        if (File.Exists(path))
        {
            try
            {
                current = Parse(File.ReadAllText(path), out migrated);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                          InvalidDataException or ArgumentException)
            {
                issue = $"设置文件损坏或不可读，已使用默认值：{path} · {error.GetBaseException().Message}";
            }
        }
        var store = new FuiSettingsStore(root, path, current, issue, persistent: true);
        if (migrated)
        {
            // Persist migrated v2 settings once so legacy v1 "enterScheme": "send" does not keep
            // overriding the new default while still honoring future explicit user switches back to "send".
            try
            {
                var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                File.WriteAllText(temp, Serialize(current));
                store.Replace(temp);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return store;
    }

    internal static FuiSettingsStore CreateEphemeral()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fui-ephemeral-" + Guid.NewGuid().ToString("N"));
        return new(root, System.IO.Path.Combine(root, RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar)),
            FuiSettings.Default, null, persistent: false);
    }

    internal FuiSettingsUpdateResult Update(Func<FuiSettings, FuiSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            FuiSettings next;
            try
            {
                next = Normalize(change(Current));
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException)
            {
                return new(false, error.Message);
            }
            if (next == Current) return FuiSettingsUpdateResult.Success;
            if (!_persistent)
            {
                Current = next;
                return FuiSettingsUpdateResult.Success;
            }

            var directory = System.IO.Path.GetDirectoryName(Path)!;
            var temp = Path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(temp, Serialize(next));
                if (LoadIssue is not null && File.Exists(Path))
                {
                    var backup = Path + ".before-repair-" +
                        DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture) + ".bak";
                    File.Copy(Path, backup, overwrite: false);
                }
                Replace(temp);
                Current = next;
                LoadIssue = null;
                return FuiSettingsUpdateResult.Success;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new(false, $"设置未保存：{error.GetBaseException().Message}");
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal FuiSettingsUpdateResult Reload()
    {
        lock (_gate)
        {
            if (!_persistent || !File.Exists(Path))
            {
                Current = FuiSettings.Default;
                LoadIssue = null;
                return FuiSettingsUpdateResult.Success;
            }
            try
            {
                Current = Parse(File.ReadAllText(Path), out _);
                LoadIssue = null;
                return FuiSettingsUpdateResult.Success;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                          InvalidDataException or ArgumentException)
            {
                return new(false, $"配置重载失败：{error.GetBaseException().Message}");
            }
        }
    }

    private static FuiSettings Parse(string json, out bool migrated)
    {
        migrated = false;
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("设置根节点必须是 JSON 对象。");
        var version = ReadInt(root, "version", FuiSettings.CurrentVersion);
        if (version < 1)
            throw new InvalidDataException($"不支持的 FUI 设置版本：{version}。");

        var theme = ReadString(root, "theme", "auto");
        RequireOneOf(theme, "theme", FuiSettingCatalog.ThemeValues);
        var rawBorderColor = ReadString(root, "borderColor", FuiBorderColors.DefaultId);
        if (!FuiBorderColors.TryNormalize(rawBorderColor, out var borderColor))
            throw new InvalidDataException($"borderColor 的值无效：{rawBorderColor}（可选：{string.Join(" / ", FuiBorderColors.PresetIds)} 或 #RRGGBB）。");
        var hyperlinks = ReadString(root, "hyperlinks", "auto");
        RequireOneOf(hyperlinks, "hyperlinks", FuiSettingCatalog.HyperlinkValues);
        var notifications = ReadString(root, "desktopNotifications", "auto");
        RequireOneOf(notifications, "desktopNotifications", FuiSettingCatalog.NotificationValues);
        var emoji = ReadString(root, "emojiAutocomplete", "auto");
        RequireOneOf(emoji, "emojiAutocomplete", FuiSettingCatalog.EmojiValues);
        var composerShape = ReadString(root, "composerShape", "box");
        RequireOneOf(composerShape, "composerShape", FuiSettingCatalog.ComposerShapeValues);
        var enterScheme = ReadString(root, "enterScheme", FuiEnterProfiles.IdleNewlineId);
        RequireOneOf(enterScheme, "enterScheme", FuiEnterProfiles.Ids);
        if (version < 2)
        {
            // v1 defaulted to "send" and auto-wrote it on any unrelated setting toggle (theme/sidebar).
            // Upgrade v1 -> v2 to the new default (Enter newline, Ctrl+Enter submit/steer, Shift+Enter queue).
            if (string.Equals(enterScheme, FuiEnterProfiles.IdleSendId, StringComparison.Ordinal))
                enterScheme = FuiEnterProfiles.IdleNewlineId;
            version = FuiSettings.CurrentVersion;
            migrated = true;
        }
        var toolDetail = root.TryGetProperty("toolDetail", out _)
            ? ReadString(root, "toolDetail", "collapsed")
            : ReadBool(root, "expandTools", false) ? "compact" : "collapsed";
        RequireOneOf(toolDetail, "toolDetail", FuiSettingCatalog.ToolDetailValues);

        var segments = new List<string>();
        if (root.TryGetProperty("statusSegments", out var segmentNode))
        {
            if (segmentNode.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("statusSegments 必须是数组。");
            foreach (var item in segmentNode.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("statusSegments 只能包含字符串。");
                var id = item.GetString()!;
                // Forward-compatible: tolerate future status segment ids without failing load.
                if (FuiStatusSegmentCatalog.Find(id) is null) continue;
                if (!segments.Contains(id, StringComparer.Ordinal)) segments.Add(id);
            }
        }
        else
        {
            segments.AddRange(FuiStatusSegmentCatalog.DefaultEnabled);
        }

        var keybindings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("keybindings", out var keyNode))
        {
            if (keyNode.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("keybindings 必须是 JSON 对象。");
            foreach (var property in keyNode.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException($"keybindings.{property.Name} 必须是字符串。");
                keybindings[property.Name] = property.Value.GetString()!;
            }
        }
        else
        {
            foreach (var pair in FuiKeyBindingCatalog.DefaultBindings) keybindings[pair.Key] = pair.Value;
        }
        if (!FuiKeyBindingCatalog.TryNormalizeBindings(keybindings, out var normalizedKeys, out var keyError))
            throw new InvalidDataException(keyError);

        var planDockMode = ReadString(root, "planDockMode", "compact");
        RequireOneOf(planDockMode, "planDockMode", FuiSettingCatalog.PlanDockValues);
        var mathSyntax = ReadString(root, "mathSyntax", "latex");
        RequireOneOf(mathSyntax, "mathSyntax", FuiSettingCatalog.MathSyntaxValues);
        var inlineMathMode = ReadString(root, "inlineMathMode", "auto");
        RequireOneOf(inlineMathMode, "inlineMathMode", FuiSettingCatalog.InlineMathModeValues);
        var mathColorMode = ReadString(root, "mathColorMode", "explicit");
        RequireOneOf(mathColorMode, "mathColorMode", FuiSettingCatalog.MathColorModeValues);
        var tikzRenderer = ReadString(root, "tikzRenderer", "builtin");
        RequireOneOf(tikzRenderer, "tikzRenderer", FuiSettingCatalog.TikzRendererValues);
        var graphicsMode = ReadString(root, "graphicsMode", "auto");
        RequireOneOf(graphicsMode, "graphicsMode", FuiSettingCatalog.GraphicsModeValues);
        var autoTitleMode = root.TryGetProperty("autoTitleMode", out _)
            ? ReadString(root, "autoTitleMode", "first")
            : ReadBool(root, "autoTitle", true) ? "first" : "off";
        if (string.Equals(autoTitleMode, "manual", StringComparison.OrdinalIgnoreCase))
            autoTitleMode = "off";
        RequireOneOf(autoTitleMode, "autoTitleMode", FuiSettingCatalog.AutoTitleModeValues);
        var autoTitleInterval = ReadInt(root, "autoTitleInterval", 1);
        var exitWhileRunning = ReadString(root, "exitWhileRunning", "ask");
        RequireOneOf(exitWhileRunning, "exitWhileRunning", FuiSettingCatalog.ExitWhileRunningValues);
        var soundComplete = FuiAudioPlayer.NormalizeId(ReadString(root, "soundOnComplete", FuiAudioPlayer.DefaultCompleteId), FuiAudioPlayer.DefaultCompleteId);
        var soundAttention = FuiAudioPlayer.NormalizeId(ReadString(root, "soundOnAttention", FuiAudioPlayer.DefaultAttentionId), FuiAudioPlayer.DefaultAttentionId);
        var soundError = FuiAudioPlayer.NormalizeId(ReadString(root, "soundOnError", FuiAudioPlayer.DefaultErrorId), FuiAudioPlayer.DefaultErrorId);
        var soundBackground = FuiAudioPlayer.NormalizeId(ReadString(root, "soundOnBackground", FuiAudioPlayer.DefaultBackgroundId), FuiAudioPlayer.DefaultBackgroundId);

        Dictionary<string, string>? extraJson = null;
        foreach (var property in root.EnumerateObject())
        {
            if (KnownJsonProperties.Contains(property.Name)) continue;
            extraJson ??= new Dictionary<string, string>(StringComparer.Ordinal);
            extraJson[property.Name] = property.Value.GetRawText();
        }

        return Normalize(new FuiSettings
        {
            Version = version,
            Theme = theme,
            BorderColor = borderColor,
            ShowThinking = ReadBool(root, "showThinking", true),
            ToolDetail = toolDetail,
            Hyperlinks = hyperlinks,
            DesktopNotifications = notifications,
            NotificationSound = ReadBool(root, "notificationSound", true),
            SoundOnComplete = soundComplete,
            SoundOnAttention = soundAttention,
            SoundOnError = soundError,
            SoundOnBackground = soundBackground,
            StatusSegments = segments,
            CompactCards = ReadBool(root, "compactCards", true),
            CopyOnSelect = ReadBool(root, "copyOnSelect", false),
            MouseWheel = ReadBool(root, "mouseWheel", true),
            WheelLines = ReadInt(root, "wheelLines", 0),
            PlanDockMode = planDockMode,
            TimelinePageSize = ReadInt(root, "timelinePageSize", FuiSidePanelCatalog.MaxTicksPerPage),
            LargePasteLines = ReadInt(root, "largePasteLines", Composer.LargePasteMenuLines),
            MaxDraftRows = ReadInt(root, "maxDraftRows", 6),
            EmojiAutocomplete = emoji,
            VimMode = ReadBool(root, "vimMode", false),
            ComposerShape = composerShape,
            ShowWelcome = ReadBool(root, "showWelcome", true),
            EnterScheme = enterScheme,
            SidePanelOpen = ReadBool(root, "sidePanelOpen", false),
            SidePanelId = FuiSidePanelCatalog.NormalizeId(ReadString(root, "sidePanelId", "info")),
            SidePanelRatio = ReadDouble(root, "sidePanelRatio", FuiSidePanelCatalog.DefaultRatio),
            SidePanelTimeline = ReadBool(root, "sidePanelTimeline", true),
            RightPanelOpen = ReadBool(root, "rightPanelOpen", false),
            RightPanelId = FuiSidePanelCatalog.NormalizeId(ReadString(root, "rightPanelId", "plan")),
            RightPanelRatio = ReadDouble(root, "rightPanelRatio", FuiSidePanelCatalog.DefaultRightRatio),
            RightPanelTimeline = ReadBool(root, "rightPanelTimeline", true),
            AutoTitleMode = autoTitleMode,
            AutoTitleInterval = autoTitleInterval,
            TitleModel = ReadString(root, "titleModel", ""),
            ExitWhileRunning = exitWhileRunning,
            MathSyntax = mathSyntax,
            InlineMathMode = inlineMathMode,
            MathColorMode = mathColorMode,
            MathScale = ReadDouble(root, "mathScale", 1.0),
            MathBrightness = ReadDouble(root, "mathBrightness", 1.15),
            TikzRenderer = tikzRenderer,
            GraphicsMode = graphicsMode,
            MarkdownTypographer = ReadBool(root, "markdownTypographer", false),
            MarkdownNumberedHeadings = ReadBool(root, "markdownNumberedHeadings", false),
            MarkdownCodeLineNumbers = ReadBool(root, "markdownCodeLineNumbers", true),
            Keybindings = normalizedKeys,
            ExtraJsonFields = extraJson
        });
    }

    private static readonly HashSet<string> KnownJsonProperties = new(StringComparer.Ordinal)
    {
        "version", "theme", "borderColor", "showThinking", "toolDetail", "expandTools",
        "planDockMode", "timelinePageSize", "hyperlinks", "desktopNotifications",
        "notificationSound", "soundOnComplete", "soundOnAttention", "soundOnError", "soundOnBackground",
        "statusSegments", "compactCards", "copyOnSelect", "mouseWheel", "wheelLines",
        "largePasteLines", "maxDraftRows", "emojiAutocomplete", "vimMode", "composerShape",
        "showWelcome", "enterScheme", "sidePanelOpen", "sidePanelId", "sidePanelRatio",
        "sidePanelTimeline", "rightPanelOpen", "rightPanelId", "rightPanelRatio",
        "rightPanelTimeline", "autoTitle", "autoTitleMode", "autoTitleInterval", "titleModel", "exitWhileRunning", "mathSyntax", "inlineMathMode",
        "mathColorMode", "mathScale", "mathBrightness", "tikzRenderer", "graphicsMode",
        "markdownTypographer", "markdownNumberedHeadings", "markdownCodeLineNumbers", "keybindings"
    };

    private static FuiSettings Normalize(FuiSettings settings)
    {
        if (settings.Version < 1)
            throw new InvalidDataException($"不支持的 FUI 设置版本：{settings.Version}。");
        if (!FuiSettingCatalog.ThemeValues.Contains(settings.Theme, StringComparer.Ordinal))
            throw new ArgumentException($"无效主题：{settings.Theme}。");
        if (!FuiBorderColors.TryNormalize(settings.BorderColor, out var normalizedBorderColor))
            throw new ArgumentException($"无效框线配色：{settings.BorderColor}（可选：{string.Join(" / ", FuiBorderColors.PresetIds)} 或 #RRGGBB）。");
        if (!FuiSettingCatalog.HyperlinkValues.Contains(settings.Hyperlinks, StringComparer.Ordinal))
            throw new ArgumentException($"无效链接设置：{settings.Hyperlinks}。");
        if (!FuiSettingCatalog.NotificationValues.Contains(settings.DesktopNotifications, StringComparer.Ordinal))
            throw new ArgumentException($"无效通知设置：{settings.DesktopNotifications}。");
        if (!FuiSettingCatalog.EmojiValues.Contains(settings.EmojiAutocomplete, StringComparer.Ordinal))
            throw new ArgumentException($"无效 Emoji 补全设置：{settings.EmojiAutocomplete}。");
        if (!FuiSettingCatalog.ComposerShapeValues.Contains(settings.ComposerShape, StringComparer.Ordinal))
            throw new ArgumentException($"无效输入框样式：{settings.ComposerShape}。");
        if (!FuiSettingCatalog.ToolDetailValues.Contains(settings.ToolDetail, StringComparer.Ordinal))
            throw new ArgumentException($"无效工具卡片显示：{settings.ToolDetail}。");
        if (!FuiSettingCatalog.PlanDockValues.Contains(settings.PlanDockMode, StringComparer.Ordinal))
            throw new ArgumentException($"无效待办底栏模式：{settings.PlanDockMode}。");
        if (!FuiEnterProfiles.Ids.Contains(settings.EnterScheme, StringComparer.Ordinal))
            throw new ArgumentException($"无效 Enter 方案：{settings.EnterScheme}。");
        if (!FuiSettingCatalog.MathSyntaxValues.Contains(settings.MathSyntax, StringComparer.Ordinal))
            throw new ArgumentException($"无效公式语法：{settings.MathSyntax}。");
        if (!FuiSettingCatalog.InlineMathModeValues.Contains(settings.InlineMathMode, StringComparer.Ordinal))
            throw new ArgumentException($"无效行内公式渲染模式：{settings.InlineMathMode}。");
        if (!FuiSettingCatalog.MathColorModeValues.Contains(settings.MathColorMode, StringComparer.Ordinal))
            throw new ArgumentException($"无效公式配色模式：{settings.MathColorMode}。");
        if (!FuiSettingCatalog.TikzRendererValues.Contains(settings.TikzRenderer, StringComparer.Ordinal))
            throw new ArgumentException($"无效 TikZ 渲染器：{settings.TikzRenderer}。");
        if (!FuiSettingCatalog.GraphicsModeValues.Contains(settings.GraphicsMode, StringComparer.Ordinal))
            throw new ArgumentException($"无效终端图形协议：{settings.GraphicsMode}。");
        var normalizedAutoTitleMode = string.Equals(settings.AutoTitleMode, "manual", StringComparison.OrdinalIgnoreCase)
            ? "off"
            : settings.AutoTitleMode;
        if (!FuiSettingCatalog.AutoTitleModeValues.Contains(normalizedAutoTitleMode, StringComparer.Ordinal))
            throw new ArgumentException($"无效自动命名模式：{settings.AutoTitleMode}。");
        if (!FuiSettingCatalog.ExitWhileRunningValues.Contains(settings.ExitWhileRunning, StringComparer.Ordinal))
            throw new ArgumentException($"无效退出策略：{settings.ExitWhileRunning}。");
        if (!FuiAudioPlayer.TryNormalizeId(settings.SoundOnComplete, out var normComplete))
            throw new ArgumentException($"无效完成提示音：{settings.SoundOnComplete}。");
        if (!FuiAudioPlayer.TryNormalizeId(settings.SoundOnAttention, out var normAttention))
            throw new ArgumentException($"无效确认提示音：{settings.SoundOnAttention}。");
        if (!FuiAudioPlayer.TryNormalizeId(settings.SoundOnError, out var normError))
            throw new ArgumentException($"无效错误提示音：{settings.SoundOnError}。");
        if (!FuiAudioPlayer.TryNormalizeId(settings.SoundOnBackground, out var normBackground))
            throw new ArgumentException($"无效后台任务提示音：{settings.SoundOnBackground}。");

        var segments = new List<string>();
        foreach (var id in settings.StatusSegments)
        {
            if (FuiStatusSegmentCatalog.Find(id) is null) throw new ArgumentException($"未知状态分段：{id}。");
            if (!segments.Contains(id, StringComparer.Ordinal)) segments.Add(id);
        }
        if (!FuiKeyBindingCatalog.TryNormalizeBindings(settings.Keybindings, out var keys, out var keyError))
            throw new ArgumentException(keyError);
        return settings with
        {
            Version = Math.Max(settings.Version, FuiSettings.CurrentVersion),
            BorderColor = normalizedBorderColor,
            WheelLines = Math.Clamp(settings.WheelLines, 0, 20),
            TimelinePageSize = Math.Clamp(settings.TimelinePageSize, 6, 40),
            LargePasteLines = Math.Clamp(settings.LargePasteLines, 20, 2000),
            MaxDraftRows = Math.Clamp(settings.MaxDraftRows, 2, 16),
            StatusSegments = segments,
            SidePanelId = FuiSidePanelCatalog.NormalizeId(settings.SidePanelId),
            SidePanelRatio = Math.Clamp(double.IsFinite(settings.SidePanelRatio) ? settings.SidePanelRatio : FuiSidePanelCatalog.DefaultRatio,
                FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio),
            RightPanelId = FuiSidePanelCatalog.NormalizeId(settings.RightPanelId),
            RightPanelRatio = Math.Clamp(double.IsFinite(settings.RightPanelRatio) ? settings.RightPanelRatio : FuiSidePanelCatalog.DefaultRightRatio,
                FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio),
            AutoTitleMode = normalizedAutoTitleMode,
            AutoTitleInterval = Math.Clamp(settings.AutoTitleInterval, 1, 20),
            TitleModel = (settings.TitleModel ?? "").Trim(),
            SoundOnComplete = normComplete,
            SoundOnAttention = normAttention,
            SoundOnError = normError,
            SoundOnBackground = normBackground,
            MathScale = Math.Round(Math.Clamp(double.IsFinite(settings.MathScale) ? settings.MathScale : 1.0, 0.4, 2.5), 2),
            MathBrightness = Math.Round(Math.Clamp(double.IsFinite(settings.MathBrightness) ? settings.MathBrightness : 1.15, 0.8, 1.6), 2),
            Keybindings = keys
        };
    }

    private static string Serialize(FuiSettings settings)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", settings.Version);
            writer.WriteString("theme", settings.Theme);
            writer.WriteString("borderColor", settings.BorderColor);
            writer.WriteBoolean("showThinking", settings.ShowThinking);
            writer.WriteString("toolDetail", settings.ToolDetail);
            writer.WriteBoolean("expandTools", settings.ExpandTools);
            writer.WriteString("planDockMode", settings.PlanDockMode);
            writer.WriteNumber("timelinePageSize", settings.TimelinePageSize);
            writer.WriteString("hyperlinks", settings.Hyperlinks);
            writer.WriteString("desktopNotifications", settings.DesktopNotifications);
            writer.WriteBoolean("notificationSound", settings.NotificationSound);
            writer.WriteString("soundOnComplete", settings.SoundOnComplete);
            writer.WriteString("soundOnAttention", settings.SoundOnAttention);
            writer.WriteString("soundOnError", settings.SoundOnError);
            writer.WriteString("soundOnBackground", settings.SoundOnBackground);
            writer.WriteStartArray("statusSegments");
            foreach (var segment in settings.StatusSegments) writer.WriteStringValue(segment);
            writer.WriteEndArray();
            writer.WriteBoolean("compactCards", settings.CompactCards);
            writer.WriteBoolean("copyOnSelect", settings.CopyOnSelect);
            writer.WriteBoolean("mouseWheel", settings.MouseWheel);
            writer.WriteNumber("wheelLines", settings.WheelLines);
            writer.WriteNumber("largePasteLines", settings.LargePasteLines);
            writer.WriteNumber("maxDraftRows", settings.MaxDraftRows);
            writer.WriteString("emojiAutocomplete", settings.EmojiAutocomplete);
            writer.WriteBoolean("vimMode", settings.VimMode);
            writer.WriteString("composerShape", settings.ComposerShape);
            writer.WriteBoolean("showWelcome", settings.ShowWelcome);
            writer.WriteString("enterScheme", settings.EnterScheme);
            writer.WriteBoolean("sidePanelOpen", settings.SidePanelOpen);
            writer.WriteString("sidePanelId", settings.SidePanelId);
            writer.WriteNumber("sidePanelRatio", Math.Round(settings.SidePanelRatio, 3));
            writer.WriteBoolean("sidePanelTimeline", settings.SidePanelTimeline);
            writer.WriteBoolean("rightPanelOpen", settings.RightPanelOpen);
            writer.WriteString("rightPanelId", settings.RightPanelId);
            writer.WriteNumber("rightPanelRatio", Math.Round(settings.RightPanelRatio, 3));
            writer.WriteBoolean("rightPanelTimeline", settings.RightPanelTimeline);
            writer.WriteBoolean("autoTitle", settings.AutoTitle);
            writer.WriteString("autoTitleMode", settings.AutoTitleMode);
            writer.WriteNumber("autoTitleInterval", settings.AutoTitleInterval);
            if (!string.IsNullOrWhiteSpace(settings.TitleModel))
                writer.WriteString("titleModel", settings.TitleModel);
            writer.WriteString("exitWhileRunning", settings.ExitWhileRunning);
            writer.WriteString("mathSyntax", settings.MathSyntax);
            writer.WriteString("inlineMathMode", settings.InlineMathMode);
            writer.WriteString("mathColorMode", settings.MathColorMode);
            writer.WriteNumber("mathScale", Math.Round(settings.MathScale, 2));
            writer.WriteNumber("mathBrightness", Math.Round(settings.MathBrightness, 2));
            writer.WriteString("tikzRenderer", settings.TikzRenderer);
            writer.WriteString("graphicsMode", settings.GraphicsMode);
            writer.WriteBoolean("markdownTypographer", settings.MarkdownTypographer);
            writer.WriteBoolean("markdownNumberedHeadings", settings.MarkdownNumberedHeadings);
            writer.WriteBoolean("markdownCodeLineNumbers", settings.MarkdownCodeLineNumbers);
            writer.WriteStartObject("keybindings");
            foreach (var action in FuiKeyBindingCatalog.All)
            {
                if (FuiKeyBindingCatalog.TryResolve(settings.Keybindings, action.Id, out var chord, out _))
                    writer.WriteString(action.Id, chord.Format());
            }
            writer.WriteEndObject();
            if (settings.ExtraJsonFields is { Count: > 0 } extras)
            {
                foreach (var (key, rawJson) in extras)
                {
                    if (KnownJsonProperties.Contains(key)) continue;
                    writer.WritePropertyName(key);
                    writer.WriteRawValue(rawJson);
                }
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray()) + Environment.NewLine;
    }

    private void Replace(string temp)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, Path, overwrite: true);
                return;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && attempt < 4 &&
                                             (error.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    private static string ReadString(JsonElement root, string name, string fallback)
    {
        if (!root.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException($"{name} 必须是字符串。");
        return value.GetString()!;
    }

    private static bool ReadBool(JsonElement root, string name, bool fallback)
    {
        if (!root.TryGetProperty(name, out var value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException($"{name} 必须是布尔值。")
        };
    }

    private static int ReadInt(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw new InvalidDataException($"{name} 必须是整数。");
        return number;
    }

    private static double ReadDouble(JsonElement root, string name, double fallback)
    {
        if (!root.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
            throw new InvalidDataException($"{name} 必须是数字。");
        return number;
    }

    private static void RequireOneOf(string value, string name, IReadOnlyList<string> allowed)
    {
        if (!allowed.Contains(value, StringComparer.Ordinal))
            throw new InvalidDataException($"{name} 的值无效：{value}。");
    }
}
