using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.Daemon;

/// <summary>宿主没有控制台可看：启动、退出与异常写进 &lt;数据根&gt;/host/host.log，超过 4 MB 轮换一份旧档。</summary>
internal sealed class HostLog
{
    private const long MaxBytes = 4 * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly string _path;

    public HostLog(AppDataLayout layout)
    {
        _path = Path.Combine(Directory.CreateDirectory(HostEndpointFile.DirectoryOf(layout)).FullName, "host.log");
        try
        {
            if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes) File.Move(_path, _path + ".1", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public string FilePath => _path;

    public void Write(string line)
    {
        lock (_gate)
        {
            try { File.AppendAllText(_path, $"{DateTimeOffset.Now:O} [{Environment.ProcessId}] {line}{Environment.NewLine}"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
