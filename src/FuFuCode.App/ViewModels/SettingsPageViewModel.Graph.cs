namespace FuFuCode.App.ViewModels;

public sealed partial class SettingsPageViewModel
{
    private object? _graphSettingsContent;
    public bool ShowGraphSettings => SelectedCategory?.Id == "automation";
    /// <summary>「Graph 与自主开发」只在有打开项目（即有 Graph 设置内容）时出现在侧栏与搜索中。</summary>
    private bool IsCategoryAvailable(string id) => id != "automation" || _graphSettingsContent is not null;

    public object? GraphSettingsContent
    {
        get => _graphSettingsContent;
        set
        {
            if (ReferenceEquals(_graphSettingsContent, value)) return;
            var availabilityChanged = (_graphSettingsContent is null) != (value is null);
            _graphSettingsContent = value;
            OnPropertyChanged();
            if (availabilityChanged) UpdateCategoryFilter();
        }
    }
}
