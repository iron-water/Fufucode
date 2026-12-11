using System.Text;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>宿主没有控制台可看：启动、退出与异常写进 &lt;数据根&gt;/host/host.log，超过上限（默认 4 MB）自动轮换一份旧档。</summary>
internal sealed class HostLog
{
    public const long DefaultMaxBytes = 4 * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly long _maxBytes;
    private long _currentBytes;

    public HostLog(AppDataLayout layout, long maxBytes = DefaultMaxBytes)
    {
        _maxBytes = Math.Max(1024, maxBytes);
        _path = Path.Combine(Directory.CreateDirectory(HostEndpointFile.DirectoryOf(layout)).FullName, "host.log");
        try
        {
            if (File.Exists(_path))
            {
                var length = new FileInfo(_path).Length;
                if (length >= _maxBytes)
                {
                    File.Move(_path, _path + ".1", overwrite: true);
                    _currentBytes = 0;
                }
                else
                {
                    _currentBytes = length;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public string FilePath => _path;

    public string RotatedFilePath => _path + ".1";

    public void Write(string line)
    {
        var entry = $"{DateTimeOffset.Now:O} [{Environment.ProcessId}] {line}{Environment.NewLine}";
        var byteCount = Encoding.UTF8.GetByteCount(entry);
        lock (_gate)
        {
            try
            {
                if (_currentBytes > 0 && _currentBytes + byteCount > _maxBytes && File.Exists(_path))
                {
                    File.Move(_path, _path + ".1", overwrite: true);
                    _currentBytes = 0;
                }
                File.AppendAllText(_path, entry, Encoding.UTF8);
                _currentBytes += byteCount;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
