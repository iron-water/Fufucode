using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Fufucode.App.Features.Plugins;
using Fufucode.Core.Extensions;

namespace Fufucode.App.SelfTest;

/// <summary>
/// 语音朗读验收探针（--speech-probe）：经 <see cref="ExtensionRuntime"/> 加载真实语音扩展，而不是宿主内的替身。
/// 扩展载荷缺失时明确报告错误，不能用替身的空返回值伪造通过。
/// </summary>
internal static class SpeechAcceptance
{
    internal static async Task<int> RunAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fufucode-speech-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        await using var runtime = new ExtensionRuntime(new()
        {
            DataRoot = tempRoot,
            Face = ExtensionFaces.App,
            WatchState = false,
        });
        try
        {
            var id = PluginAccess.SpeechPluginId;
            if (runtime.Catalog.Find(id) is null)
                throw new FileNotFoundException($"未找到 {id} 扩展载荷；先构建 ext/speech 或安装扩展。");

            await runtime.StartAsync(Environment.CurrentDirectory);
            await runtime.SetEnabledAsync(id, true);
            var service = runtime.Services.Get<ISpeechService>()
                ?? throw new InvalidOperationException("扩展已激活但没有登记朗读服务。");

            async Task Wait(string status)
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
                while (service.Status != status && DateTimeOffset.UtcNow < deadline) await Task.Delay(50);
                if (service.Status != status) throw new InvalidOperationException("Expected " + status + ", actual " + service.Status);
            }

            service.Volume = 0; // 静音验收：只验证进程与状态机，不声称音频听感
            var speech = service.SpeakAsync(string.Join(" ", Enumerable.Repeat("Windows speech acceptance pause resume test.", 30)));
            await Wait("正在朗读"); Console.WriteLine("PASS SAPI worker started with muted volume");
            await service.PauseAsync(); await Wait("已暂停");
            await Task.Delay(200);
            if (!service.IsPaused || !service.IsSpeaking) throw new InvalidOperationException("Paused speech was lost.");
            Console.WriteLine("PASS SAPI pause acknowledgement and paused state");
            await service.ResumeAsync(); await Wait("正在朗读"); Console.WriteLine("PASS SAPI resume acknowledgement");
            service.Stop(); await speech.WaitAsync(TimeSpan.FromSeconds(8));
            if (service.IsSpeaking || service.IsPaused || service.Status != "已停止") throw new InvalidOperationException("Stop did not release worker.");
            Console.WriteLine("PASS SAPI stop releases worker");
            service.Rate = 10; service.Volume = 0;
            await service.SpeakAsync("Completed.").WaitAsync(TimeSpan.FromSeconds(8));
            if (service.IsSpeaking || service.Status != "朗读完成") throw new InvalidOperationException("Completion was not reported.");
            Console.WriteLine("PASS SAPI natural completion and speed setting");
            return 0;
        }
        catch (Exception error) { Console.WriteLine("FAIL SAPI " + error.GetBaseException().Message); return 1; }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
