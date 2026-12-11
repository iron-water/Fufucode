namespace FuFuCode.Core.Extensions;

/// <summary>一次图表渲染请求：围栏语言或文件后缀、原文或原始字节、深浅色与像素上限。</summary>
public sealed record DiagramRenderRequest(
    string Format,
    string? SourceText,
    byte[]? SourceBytes,
    string? FilePath,
    bool IsDark,
    int MaxWidthPx,
    int MaxHeightPx);

/// <summary>渲染结果：SVG 或 PNG 字节；失败时 <see cref="Error"/> 给出真实原因。</summary>
public sealed record DiagramRenderResult(bool Ok, string MediaType, byte[] Data, string? Error)
{
    public static DiagramRenderResult Fail(string error) => new(false, "", [], error);
}

/// <summary>扩展贡献的图表渲染器：认领的围栏语言（小写、不带反引号）与文件后缀（带点）。</summary>
public sealed record DiagramRenderer(
    IReadOnlyList<string> Fences,
    IReadOnlyList<string> FileSuffixes,
    Func<DiagramRenderRequest, DiagramRenderResult> Render);

public static class DiagramScopeExtensions
{
    public static void AddDiagramRenderer(this IExtensionScope scope, DiagramRenderer renderer) => scope.Contribute(renderer);
}
