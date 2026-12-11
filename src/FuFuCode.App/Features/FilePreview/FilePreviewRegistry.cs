using System;
using System.Collections.Generic;
using System.Linq;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Integration;

namespace FuFuCode.App.Features.FilePreview;

public sealed class FilePreviewRegistry : IDisposable
{
    private readonly IReadOnlyList<IFilePreviewProvider> _providers;
    private readonly FilePreviewPluginRegistry _plugins;
    private readonly UiExtensionRegistry? _extensions;

    public FilePreviewRegistry(IEnumerable<IFilePreviewProvider> providers, FilePreviewPluginRegistry? plugins = null,
        UiExtensionRegistry? extensions = null)
    {
        _providers = providers.ToArray();
        _plugins = plugins ?? new FilePreviewPluginRegistry();
        _extensions = extensions;
    }

    public IReadOnlyList<IFilePreviewProvider> Providers => _providers;
    public FilePreviewPluginRegistry Plugins => _plugins;

    /// <summary>插件登记的预览优先（例如扩展预览插件的 PDF 渲染），其次内置复杂格式降级，最后是通用 provider。</summary>
    public IFilePreviewProvider? Resolve(FilePreviewRequest request) =>
        _extensions?.ResolveFilePreview(request) ?? _plugins.Resolve(request)
        ?? _providers.FirstOrDefault(provider => provider.CanPreview(request));

    public void Dispose()
    {
        foreach (var provider in _providers) provider.Dispose();
        _plugins.Dispose();
    }

    public static FilePreviewRegistry CreateDefault() => CreateDefault(AppExtensionHost.CurrentUi);

    /// <summary>
    /// 内置：PDF 文本提取，Office 与音视频为可读降级。安装扩展预览插件后，
    /// 它登记的 PDF 渲染、DOCX/RTF 与音视频播放在 <see cref="Resolve"/> 中优先生效。
    /// </summary>
    public static FilePreviewRegistry CreateDefault(UiExtensionRegistry? extensions)
    {
        var plugins = new FilePreviewPluginRegistry();
        plugins.Register(new PdfPreviewPlugin());
        foreach (var plugin in BuiltInComplexPreviewPlugins.CreateUnavailable()
                     .Where(plugin => plugin.Descriptor.Id != "document.pdf"))
            plugins.Register(plugin);

        return new([
            new MermaidFilePreviewProvider(),
            new ExtensionDiagramFilePreviewProvider(),
            new MarkdownFilePreviewProvider(),
            new StructuredFilePreviewProvider(),
            new CsvFilePreviewProvider(),
            new ImageFilePreviewProvider(),
            new TextFilePreviewProvider(),
            new BinaryFilePreviewProvider(),
        ], plugins, extensions);
    }
}
