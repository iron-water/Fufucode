using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Speech;

/// <summary>
/// 独立物理插件实现的 Windows SAPI 语音朗读服务。
/// </summary>
public sealed class ReplySpeechService : ISpeechService
{
    private Process? _process;
    public bool IsSpeaking => _process is not null;
    public bool IsPaused { get; private set; }
    public int Rate { get; set; }
    public int Volume { get; set; } = 100;
    public string Status { get; private set; } = "未朗读";
    public event Action? Changed;
    private void Update(string status, bool paused = false)
    { Status = status; IsPaused = paused; Changed?.Invoke(); }
    public async Task SpeakAsync(string text)
    {
        Stop();
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("朗读需要 Windows SAPI");
        var script = """
            try {
                $ErrorActionPreference='Stop'
                $inputReader=[IO.StreamReader]::new([Console]::OpenStandardInput(),[Text.UTF8Encoding]::new($false))
                $request=$inputReader.ReadLine() | ConvertFrom-Json
                $voice=New-Object -ComObject SAPI.SpVoice
                $voice.Rate=$request.rate
                $voice.Volume=$request.volume
                [void]$voice.Speak($request.text,1)
                [Console]::Out.WriteLine('speaking')
                $paused=$false
                $command=$inputReader.ReadLineAsync()
                while ($paused -or -not $voice.WaitUntilDone(0)) {
                    if ($command.Wait(50)) {
                        switch ($command.Result) {
                            'pause' { if (-not $paused) { $voice.Pause(); $paused=$true; [Console]::Out.WriteLine('paused') } }
                            'resume' { if ($paused) { $voice.Resume(); $paused=$false; [Console]::Out.WriteLine('speaking') } }
                            'stop' { [void]$voice.Speak('',2); [Console]::Out.WriteLine('stopped'); exit 0 }
                            $null { exit 0 }
                        }
                        $command=$inputReader.ReadLineAsync()
                    }
                }
                [Console]::Out.WriteLine('done')
            } catch { [Console]::Error.Write($_.Exception.Message); exit 1 }
            """;
        var start = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false) };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(arg);
        var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动朗读");
        _process = process; Update("正在启动朗读");
        try
        {
            var error = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { text, rate = Math.Clamp(Rate, -10, 10), volume = Math.Clamp(Volume, 0, 100) }));
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (!ReferenceEquals(_process, process)) break;
                Update(line switch { "speaking" => "正在朗读", "paused" => "已暂停", "done" => "朗读完成", "stopped" => "已停止", _ => Status }, line == "paused");
                if (line is "done" or "stopped") process.StandardInput.Close();
            }
            await process.WaitForExitAsync();
            if (ReferenceEquals(_process, process) && process.ExitCode != 0)
            { Update("朗读失败"); throw new InvalidOperationException(await error); }
        }
        finally { if (ReferenceEquals(_process, process)) { _process = null; IsPaused = false; Changed?.Invoke(); } process.Dispose(); }
    }
    public Task PauseAsync() => SendAsync("pause");
    public Task ResumeAsync() => SendAsync("resume");
    private async Task SendAsync(string command)
    {
        var process = _process;
        if (process is null || process.HasExited) return;
        await process.StandardInput.WriteLineAsync(command);
    }
    public void Stop() { var process = _process; _process = null; if (process is not null && !process.HasExited) process.Kill(entireProcessTree: true); Update("已停止"); }
    public void Dispose() => Stop();
}

/// <summary>
/// 语音朗读插件包入口：激活时向作用域登记朗读服务、参数设置与状态面板，
/// 停用/卸载时自动撤回登记并释放持有的朗读进程。
/// </summary>
public sealed class SpeechPluginPackage : IPluginPackage
{
    public string Id => "service.speech-synthesis";
    public string Version => "1.0.0";

    /// <summary>
    /// 宿主可能有多个插件管理器（工作台页宿主、设置页市场）先后激活同一插件。
    /// 朗读服务是进程内共享的：后来者复用已登记的服务，只由创建者通过作用域释放，
    /// 避免第二个管理器因“已有宿主”而把一次正常激活记成加载失败。
    /// </summary>
    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (PluginPackageManager.ActiveSpeechService is null)
        {
            var owned = new ReplySpeechService();
            scope.OnDispose(owned.Dispose);
            scope.SetSpeechService(owned);
        }

        scope.AddSettingsSection(new PluginSettingsSection(
            Id,
            "speech",
            "语音朗读",
            [
                new PluginSettingField(
                    "rate",
                    "语速",
                    PluginSettingFieldKind.Number,
                    () => (PluginPackageManager.ActiveSpeechService?.Rate ?? 0).ToString(CultureInfo.InvariantCulture),
                    (value, _) =>
                    {
                        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
                            !double.IsFinite(parsed))
                            throw new ArgumentException("语速必须是数字（-10 到 10）。", nameof(value));
                        if (PluginPackageManager.ActiveSpeechService is not { } service)
                            throw new InvalidOperationException("语音朗读服务当前未就绪。");
                        service.Rate = Math.Clamp((int)Math.Round(parsed), -10, 10);
                        return ValueTask.CompletedTask;
                    },
                    Min: -10,
                    Max: 10,
                    Step: 1),
                new PluginSettingField(
                    "volume",
                    "音量",
                    PluginSettingFieldKind.Number,
                    () => (PluginPackageManager.ActiveSpeechService?.Volume ?? 100).ToString(CultureInfo.InvariantCulture),
                    (value, _) =>
                    {
                        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
                            !double.IsFinite(parsed))
                            throw new ArgumentException("音量必须是数字（0 到 100）。", nameof(value));
                        if (PluginPackageManager.ActiveSpeechService is not { } service)
                            throw new InvalidOperationException("语音朗读服务当前未就绪。");
                        service.Volume = Math.Clamp((int)Math.Round(parsed), 0, 100);
                        return ValueTask.CompletedTask;
                    },
                    Min: 0,
                    Max: 100,
                    Step: 5),
            ]));

        scope.AddDataPanel(new PluginDataPanel(
            Id,
            "speech-status",
            "语音朗读",
            BuildSnapshot));

        return Task.CompletedTask;
    }

    private static PluginDataPanelSnapshot BuildSnapshot()
    {
        var service = PluginPackageManager.ActiveSpeechService;
        var rows = new List<string>();
        var actions = new List<PluginPanelAction>();
        if (service is null)
        {
            rows.Add("语音朗读服务未激活");
        }
        else if (service.IsSpeaking)
        {
            rows.Add(service.IsPaused ? "播放状态：已暂停" : "播放状态：正在朗读");
            if (service.IsPaused)
            {
                actions.Add(new PluginPanelAction("resume", "继续朗读", async _ =>
                {
                    await service.ResumeAsync().ConfigureAwait(false);
                    return $"状态：{service.Status}";
                }));
            }
            else
            {
                actions.Add(new PluginPanelAction("pause", "暂停朗读", async _ =>
                {
                    await service.PauseAsync().ConfigureAwait(false);
                    return $"状态：{service.Status}";
                }));
            }
            actions.Add(new PluginPanelAction("stop", "停止朗读", _ =>
            {
                service.Stop();
                return ValueTask.FromResult($"状态：{service.Status}");
            }));
        }

        return new PluginDataPanelSnapshot(
            "语音朗读",
            [
                new("状态", service?.Status ?? "未就绪"),
                new("正在朗读", service is { IsSpeaking: true } ? "是" : "否"),
                new("语速", (service?.Rate ?? 0).ToString(CultureInfo.InvariantCulture)),
                new("音量", $"{service?.Volume ?? 100}%"),
                new("平台引擎", OperatingSystem.IsWindows() ? "Windows SAPI" : "不支持"),
            ],
            rows,
            actions);
    }
}
