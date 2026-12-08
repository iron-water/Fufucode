using Fufucode.Core;
using Fufucode.Core.Runtimes;
using Fufucode.Daemon;

// FumoHost：按数据根常驻的会话宿主。
// 用法：FumoHost [--app-data <dir>] [--port <n>] [--idle-minutes <n>]
//                [--browser-relay-port <n>] [--browser-relay-bind <ip>] [--no-browser-relay] [--browser-relay-auto-approve]
// 退出码：0 正常退出；2 参数错误；3 该数据根已有宿主在运行；1 启动失败（详见 <数据根>/host/host.log）。
string? dataRoot = null;
var port = 0;
var idle = TimeSpan.FromMinutes(5);
var browserRelayEnabled = true;
int? browserRelayPort = null;
string? browserRelayBind = null;
var browserRelayAutoApprove = false;
for (var i = 0; i < args.Length; i++)
{
    var value = i + 1 < args.Length ? args[i + 1] : null;
    switch (args[i])
    {
        case "--app-data" or "--data-root" when value is not null:
            dataRoot = value;
            i++;
            break;
        case "--port" when int.TryParse(value, out var parsed) && parsed is >= 0 and <= 65535:
            port = parsed;
            i++;
            break;
        case "--idle-minutes" when double.TryParse(value, out var minutes) && minutes > 0:
            idle = TimeSpan.FromMinutes(minutes);
            i++;
            break;
        case "--browser-relay-port" when int.TryParse(value, out var relayPort) && relayPort is >= 0 and <= 65535:
            browserRelayPort = relayPort;
            i++;
            break;
        case "--browser-relay-bind" when value is not null && System.Net.IPAddress.TryParse(value.Trim(), out _):
            browserRelayBind = value.Trim();
            i++;
            break;
        case "--no-browser-relay":
            browserRelayEnabled = false;
            break;
        case "--browser-relay-auto-approve":
            browserRelayAutoApprove = true;
            break;
        default:
            Console.Error.WriteLine("用法：FumoHost [--app-data <dir>] [--port <n>] [--idle-minutes <n>] [--browser-relay-port <n>] [--browser-relay-bind <ip>] [--no-browser-relay]");
            return 2;
    }
}

var layout = new AppDataLayout(dataRoot);
// 与 CLI 一致：工具进程继承宿主环境，先把用户安装的工具链目录加进 PATH。
ToolchainEnvironment.ApplyToProcess(layout);

HostRuntime runtime;
try
{
    runtime = await HostRuntime.StartAsync(new(layout)
    {
        Port = port,
        IdleGrace = idle,
        BrowserRelayEnabled = browserRelayEnabled,
        BrowserRelayPort = browserRelayPort,
        BrowserRelayBind = browserRelayBind,
        BrowserRelayAutoApprove = browserRelayAutoApprove,
    });
}
catch (HostAlreadyRunningException e)
{
    Console.Error.WriteLine(e.Message);
    return 3;
}
catch (Exception e)
{
    Console.Error.WriteLine("FumoHost 启动失败：" + e.Message);
    return 1;
}

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    runtime.RequestShutdown(force: true);
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => runtime.RequestShutdown(force: true);
Console.WriteLine($"FumoHost {runtime.Epoch} listening on 127.0.0.1:{runtime.Port} ({layout.Root})");

await runtime.StopRequested;
await runtime.DisposeAsync();
return 0;
