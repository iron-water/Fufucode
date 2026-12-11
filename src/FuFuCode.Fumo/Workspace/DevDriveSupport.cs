using FuFuReFS;

namespace FuFuCode.Core.Backend;

// Workspace roots require a Dev Drive; the general-purpose library also accepts ordinary ReFS.
public sealed record DevDriveSupport(bool Supported, string Reason)
{
    public static DevDriveSupport Probe(string path)
    {
        if (!OperatingSystem.IsWindows()) return new(false, "不支持：Dev Drive 需要 Windows。");
        var volume = ReFS.Probe(path);
        if (!volume.SupportsBlockCloning)
            return new(false, volume.FileSystem is { } fs && fs != "ReFS" ? $"不支持：当前卷为 {fs}，需要 ReFS Dev Drive。" : "无法使用 ReFS 区块克隆：" + volume.UnavailableReason);
        return volume.IsDevDrive switch
        {
            true => new(true, "ReFS Dev Drive"),
            false => new(false, "不支持：ReFS 卷没有 Dev Drive 标志。"),
            null => new(false, "无法确认 ReFS 卷的 Dev Drive 标志。")
        };
    }
}
