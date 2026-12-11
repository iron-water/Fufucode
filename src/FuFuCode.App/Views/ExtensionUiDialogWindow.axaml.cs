using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.Core;
using FuFuCode.Core.Approvals;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App;

/// <summary>
/// 扩展 UI 对话框（decisions.md [轨道B] 冻结清单）：confirm/select/input/editor 四种。
/// 关闭按钮（X）一律按取消/拒绝处理（fail-safe）；每个请求只应答一次；
/// 本地超时或会话断开由 Core 发起 <see cref="IExtensionUiSession.ExtensionUiRequestClosed"/>，
/// 宿主据此撤下本窗口（不假设服务端清理）。
/// </summary>
public partial class ExtensionUiDialogWindow : Window
{
    private readonly ExtensionUiRequest? _request;
    private readonly Func<ExtensionUiRequest, PiExtensionUiResponse, Task>? _respond;
    private readonly Action? _alwaysAllow;
    private readonly TextBox? _entryBox;
    private readonly ListBox? _optionsList;
    private bool _answered;

    /// <summary>仅供设计器/XAML 运行时加载器实例化（AVLN3001）；运行时路径必须使用带参构造。</summary>
    public ExtensionUiDialogWindow()
    {
        InitializeComponent();
        DialogTitle.Text = "（设计预览）";
    }

    public ExtensionUiDialogWindow(ExtensionUiRequest request,
        Func<ExtensionUiRequest, PiExtensionUiResponse, Task> respond, Action? alwaysAllow = null)
    {
        _request = request;
        _respond = respond;
        _alwaysAllow = alwaysAllow;
        InitializeComponent();

        DialogTitle.Text = Field("title") ?? $"扩展请求（{request.Method}）";

        switch (request.Method)
        {
            case "confirm":
                AddBodyText(Field("message") ?? "（无说明）");
                AddButton("拒绝", () => Answer(PiExtensionUiResponse.Confirm(false)));
                // “始终允许”与系统通知上的同名按钮同义：落一条按项目 + 工具的记忆规则。
                if (_alwaysAllow is not null)
                    AddButton("始终允许", () => { _alwaysAllow(); Answer(PiExtensionUiResponse.Confirm(true)); });
                // FUMO 工作区外命令起始目录 / 写入隔离外复用前缀：只批准这一次，或授权到本会话。
                if (SharedApprovalGate.AllowsSession(request))
                {
                    var hasDirectory = !string.IsNullOrEmpty(Field("directory"));
                    var hasPrefix = !string.IsNullOrEmpty(Field("prefixRule"));
                    var sessionLabel = (hasDirectory, hasPrefix) switch
                    {
                        (true, true) => "本会话允许此目录与前缀",
                        (false, true) => "本会话允许此前缀",
                        _ => "本会话允许在此启动命令"
                    };
                    AddButton(sessionLabel,
                        () => Answer(PiExtensionUiResponse.WithValue(CommandDirectoryApproval.SessionResponse)));
                    AddButton("仅本次允许", () => Answer(PiExtensionUiResponse.Confirm(true)), accent: true);
                }
                else
                {
                    AddButton("允许", () => Answer(PiExtensionUiResponse.Confirm(true)), accent: true);
                }
                break;

            case "select":
                _optionsList = new ListBox { MinHeight = 60 };
                foreach (var option in Options())
                {
                    _optionsList.Items.Add(new ListBoxItem { Content = option });
                }

                if (_optionsList.Items.Count > 0)
                {
                    _optionsList.SelectedIndex = 0;
                }

                DialogBody.Children.Add(_optionsList);
                AddButton("取消", () => Answer(PiExtensionUiResponse.Cancel()));
                AddButton("确定", () => Answer(_optionsList?.SelectedItem is ListBoxItem { Content: string value }
                    ? PiExtensionUiResponse.WithValue(value)
                    : PiExtensionUiResponse.Cancel()), accent: true);
                break;

            case "input":
                _entryBox = new TextBox
                {
                    PlaceholderText = Field("placeholder") ?? string.Empty,
                    MinWidth = 320,
                };
                DialogBody.Children.Add(_entryBox);
                AddButton("取消", () => Answer(PiExtensionUiResponse.Cancel()));
                AddButton("确定", () => Answer(PiExtensionUiResponse.WithValue(_entryBox?.Text ?? string.Empty)),
                    accent: true);
                break;

            case "editor":
                _entryBox = new TextBox
                {
                    Text = Field("prefill") ?? string.Empty,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MinHeight = 160,
                    MinWidth = 440,
                };
                DialogBody.Children.Add(_entryBox);
                AddButton("取消", () => Answer(PiExtensionUiResponse.Cancel()));
                AddButton("确定", () => Answer(PiExtensionUiResponse.WithValue(_entryBox?.Text ?? string.Empty)),
                    accent: true);
                break;

            case ProductionToolDispatcher.AskUserToolName:
                Title = "FuFuCode 提问";
                Width = 600;
                BuildAskUser(request);
                break;

            default:
                // 契约外的 method 不应到达这里（Core 已忽略未知 method）；兜底按取消处理。
                AddBodyText($"未支持的请求类型 {request.Method}，将按取消处理。");
                AddButton("关闭", () => Answer(PiExtensionUiResponse.Cancel()), accent: true);
                break;
        }
    }

    private void BuildAskUser(ExtensionUiRequest request)
    {
        if (!AskUserDialogModel.TryCreate(request.Payload, out var model) || model is null)
        {
            DialogTitle.Text = "模型提问";
            AddBodyText("问答参数无效。");
            AddButton("关闭", () => Answer(PiExtensionUiResponse.Cancel()), accent: true);
            return;
        }

        void RenderCurrentQuestion()
        {
            var questionIndex = model.ActiveIndex;
            var question = model.CurrentQuestion;

            DialogTitle.Text = model.DialogTitleFor(questionIndex);
            DialogBody.Children.Clear();
            DialogButtons.Children.Clear();

            if (model.QuestionCount > 1)
            {
                var tabStrip = new WrapPanel { Orientation = Orientation.Horizontal };
                for (var i = 0; i < model.QuestionCount; i++)
                {
                    var target = i;
                    var label = model.IsAnswered(i)
                        ? $"✓ {model.TabLabel(i)}"
                        : model.TabLabel(i);
                    var tabButton = new Button
                    {
                        Content = label,
                        Margin = new Thickness(0, 0, 6, 6),
                        Padding = new Thickness(10, 4),
                    };
                    if (i == questionIndex)
                    {
                        tabButton.Classes.Add("accent");
                    }

                    tabButton.Click += (_, _) =>
                    {
                        if (model.SelectQuestion(target))
                        {
                            RenderCurrentQuestion();
                        }
                    };
                    tabStrip.Children.Add(tabButton);
                }

                DialogBody.Children.Add(tabStrip);
            }

            var questionBlock = new TextBlock
            {
                Text = question.Question,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeight.SemiBold,
                FontSize = 14,
            };
            DialogBody.Children.Add(questionBlock);

            RadioButton? customRadio = null;
            TextBox? customBox = null;

            if (question.Options.Count > 0)
            {
                var optionsPanel = new StackPanel { Spacing = 8 };
                var groupName = $"ask_user_{request.Id}_{questionIndex}";

                if (question.MultiSelect)
                {
                    for (var i = 0; i < question.Options.Count; i++)
                    {
                        var optionIndex = i;
                        var option = question.Options[i];
                        var check = new CheckBox
                        {
                            IsChecked = model.IsChecked(questionIndex, optionIndex),
                            Content = BuildOptionContent(option.Label, option.Description, option.Recommended),
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                        };
                        check.IsCheckedChanged += (_, _) =>
                            model.SetChecked(questionIndex, optionIndex, check.IsChecked == true);
                        optionsPanel.Children.Add(check);
                    }
                }
                else
                {
                    var selectedIndex = model.GetSelectedIndex(questionIndex);
                    for (var i = 0; i < question.Options.Count; i++)
                    {
                        var optionIndex = i;
                        var option = question.Options[i];
                        var radio = new RadioButton
                        {
                            GroupName = groupName,
                            IsChecked = selectedIndex == optionIndex,
                            Content = BuildOptionContent(option.Label, option.Description, option.Recommended),
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                        };
                        radio.IsCheckedChanged += (_, _) =>
                        {
                            if (radio.IsChecked == true)
                            {
                                model.SelectOption(questionIndex, optionIndex);
                            }
                        };
                        optionsPanel.Children.Add(radio);
                    }

                    if (question.AllowCustom)
                    {
                        var customIndex = question.Options.Count;
                        customRadio = new RadioButton
                        {
                            GroupName = groupName,
                            IsChecked = selectedIndex == customIndex,
                            Content = BuildOptionContent("其他", null, recommended: false),
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                        };
                        customRadio.IsCheckedChanged += (_, _) =>
                        {
                            if (customRadio.IsChecked == true)
                            {
                                model.SelectOption(questionIndex, customIndex);
                                customBox?.Focus();
                            }
                        };
                        optionsPanel.Children.Add(customRadio);
                    }
                }

                DialogBody.Children.Add(optionsPanel);
            }

            if (question.Options.Count == 0 || question.AllowCustom)
            {
                customBox = new TextBox
                {
                    Text = model.GetCustomText(questionIndex),
                    PlaceholderText = question.Options.Count == 0 ? "输入回答" : "自定义回答",
                    TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = false,
                };
                customBox.TextChanged += (_, _) =>
                {
                    if (model.SetCustomText(questionIndex, customBox.Text) && customRadio is not null)
                    {
                        customRadio.IsChecked = true;
                    }
                };
                customBox.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        e.Handled = true;
                        if (questionIndex < model.QuestionCount - 1)
                        {
                            if (model.MoveNext())
                            {
                                RenderCurrentQuestion();
                            }
                        }
                        else
                        {
                            Answer(PiExtensionUiResponse.WithValue(model.BuildResponseJson()));
                        }
                    }
                };
                DialogBody.Children.Add(customBox);
            }

            AddButton("取消", () => Answer(PiExtensionUiResponse.Cancel()));
            if (model.QuestionCount > 1 && questionIndex > 0)
            {
                AddButton("上一题", () =>
                {
                    if (model.MovePrevious())
                    {
                        RenderCurrentQuestion();
                    }
                });
            }

            if (model.QuestionCount > 1 && questionIndex < model.QuestionCount - 1)
            {
                AddButton("提交", () => Answer(PiExtensionUiResponse.WithValue(model.BuildResponseJson())));
                AddButton("下一题", () =>
                {
                    if (model.MoveNext())
                    {
                        RenderCurrentQuestion();
                    }
                }, accent: true);
            }
            else
            {
                AddButton("提交", () => Answer(PiExtensionUiResponse.WithValue(model.BuildResponseJson())),
                    accent: true);
            }
        }

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Answer(PiExtensionUiResponse.Cancel());
            }
        };

        RenderCurrentQuestion();
    }

    private Control BuildOptionContent(string label, string? description, bool recommended)
    {
        var panel = new StackPanel { Spacing = 2 };
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        var titleBlock = new TextBlock
        {
            Text = label,
            TextWrapping = TextWrapping.Wrap,
        };
        titleBlock.Classes.Add("body");
        header.Children.Add(titleBlock);

        if (recommended)
        {
            var badge = new TextBlock
            {
                Text = "推荐",
                VerticalAlignment = VerticalAlignment.Center,
            };
            badge.Classes.Add("caption");
            if (this.TryFindResource("AppAccentText", ActualThemeVariant, out var brushObj) &&
                brushObj is IBrush accentBrush)
            {
                badge.Foreground = accentBrush;
            }
            header.Children.Add(badge);
        }

        panel.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(description))
        {
            var descBlock = new TextBlock
            {
                Text = description,
                TextWrapping = TextWrapping.Wrap,
            };
            descBlock.Classes.Add("caption");
            descBlock.Classes.Add("secondary");
            panel.Children.Add(descBlock);
        }

        return panel;
    }

    private void AddBodyText(string text)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
        };
        textBlock.Classes.Add("body");
        textBlock.Classes.Add("secondary");
        DialogBody.Children.Add(textBlock);
    }

    private void AddButton(string label, Action onClick, bool accent = false)
    {
        var button = new Button
        {
            Content = label,
            MinWidth = 76,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        if (accent)
        {
            button.Classes.Add("accent");
        }

        button.Click += (_, _) => onClick();
        DialogButtons.Children.Add(button);
    }

    private void Answer(PiExtensionUiResponse response)
    {
        if (_answered)
        {
            return;
        }

        _answered = true;
        _ = RespondAndCloseAsync(response);
    }

    private async Task RespondAndCloseAsync(PiExtensionUiResponse response)
    {
        try
        {
            if (_respond is not null && _request is not null)
            {
                await _respond(_request, response);
            }
        }
        finally
        {
            Close();
        }
    }

    /// <summary>请求已失效（超时/会话断开/已应答）：不补应答，直接撤下。</summary>
    public void Dismiss()
    {
        _answered = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // 用户点 X：按取消/拒绝应答（fail-safe），每个请求仅一次。
        if (!_answered)
        {
            _answered = true;
            _ = RespondAndCloseAsync(PiExtensionUiResponse.Cancel());
        }

        base.OnClosing(e);
    }

    private string? Field(string name) =>
        _request is not null &&
        _request.Payload.ValueKind == JsonValueKind.Object &&
        _request.Payload.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()
            : null;

    private string[] Options() =>
        _request is not null &&
        _request.Payload.ValueKind == JsonValueKind.Object &&
        _request.Payload.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray()
                .Where(option => option.ValueKind == JsonValueKind.String)
                .Select(option => option.GetString()!)
                .ToArray()
            : [];
}
