using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using FuFuCode.App.Integration;
using FuFuCode.Core.Hosting;
using SkiaSharp;

namespace FuFuCode.App.Features.FilePreview;

/// <summary>
/// 扩展认领的图表文件（如 .puml、.drawio）：交给 FumoHost 里对应的图表扩展渲染，
/// 结果按图片预览显示。SVG 结果走与图片预览同一道脚本/外链过滤后再栅格化。
/// </summary>
internal sealed class ExtensionDiagramFilePreviewProvider : FilePreviewProviderBase
{
    private readonly ImageFilePreviewProvider _image = new();

    public override FilePreviewKind Kind => FilePreviewKind.Image;

    public override bool CanPreview(FilePreviewRequest request) => Renderer(request) is not null;

    private static HostDiagramRendererInfo? Renderer(FilePreviewRequest request)
    {
        if (Program.SelfTestMode || AppExtensionHost.Current is not { } host) return null;
        var suffix = Path.GetExtension(request.Path);
        if (suffix.Length == 0) return null;
        return host.HostDiagrams.FirstOrDefault(info =>
            info.FileSuffixes.Any(s => string.Equals(s, suffix, StringComparison.OrdinalIgnoreCase)));
    }

    public override async Task<FilePreviewResult> LoadAsync(FilePreviewRequest request, CancellationToken cancellationToken)
    {
        var read = await Reader.ReadAsync(request, 4 * 1024 * 1024, cancellationToken);
        if (!read.Success) return ReadFailure(request, read);
        if (AppExtensionHost.Current is not { } host || Renderer(request) is not { } renderer)
            return FilePreviewResult.Failure(read.FullPath, "图表扩展已不可用。", Kind);
        var suffix = Path.GetExtension(request.Path).ToLowerInvariant();
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        HostDiagramRenderResult result;
        try
        {
            result = await host.HostClient.RenderDiagramAsync(new HostDiagramRenderArgs(
                suffix, SourceText: read.Text, FilePath: read.FullPath, IsDark: dark), cancellationToken);
        }
        catch (Exception error) when (error is HostUnavailableException or HostRequestException or TimeoutException)
        {
            return FilePreviewResult.Failure(read.FullPath, error.Message, Kind);
        }
        if (!result.Supported) return FilePreviewResult.Failure(read.FullPath, "图表扩展已不可用。", Kind);
        if (!result.Ok || result.DataBase64 is null)
            return FilePreviewResult.Failure(read.FullPath, result.Error ?? "图表渲染失败。", Kind);

        var data = Convert.FromBase64String(result.DataBase64);
        byte[]? png;
        string? failure = null;
        if (result.MediaType.Contains("svg", StringComparison.OrdinalIgnoreCase))
            png = ImageFilePreviewProvider.RenderSvg(data, out failure);
        else
        {
            using var codec = SKCodec.Create(new MemoryStream(data));
            png = codec is null || (long)codec.Info.Width * codec.Info.Height > 64L * 1024 * 1024 ? null : data;
            if (png is null) failure = "图表扩展返回的图片无法解码或过大。";
        }
        if (png is null) return FilePreviewResult.Failure(read.FullPath, failure ?? "图表渲染失败。", Kind);
        return new(Kind, read.FullPath, read.Size, $"{suffix.TrimStart('.').ToUpperInvariant()} 图表 · {renderer.ExtensionId}",
            read.Encoding, read.IsTruncated, null, Bytes: png);
    }

    public override Control CreateView(FilePreviewResult result) => _image.CreateView(result);

    public override void Dispose() => _image.Dispose();
}
