using System.Diagnostics;
using System.Text.Json;
using FuFuCode.Core.Services;
using Jint;
using Lua;

namespace FuFuCode.Core.Backend;

public sealed record ScriptTool(string Name, string Description, JsonElement Parameters, string Language, string Source,
    string[]? Requires = null, string[]? Optional = null, string? Topic = null);
public sealed record ScriptNotice(string Publisher, string Topic, string Json);
public sealed record ScriptLimits(int Statements = 100_000, int Depth = 48, long AllocatedBytes = 8_388_608, int Milliseconds = 1000);

/// <summary>只向两种解释器公开 JSON 字符串。脚本看不到宿主对象、CLR、文件、网络或事件循环。</summary>
public interface IScriptServices { string? Read(string name); void Emit(string topic, string json); }
public sealed class ScriptRuntime(ScriptLimits? limits = null)
{
    private readonly ScriptLimits _limits = limits ?? new();
    private readonly DynamicCSharp _csharp = new();
    public async Task<string> RunAsync(ScriptTool tool, string json, IScriptServices services, CancellationToken ct, long generation = 1)
    {
        if (tool.Source.Length > 32_768 || json.Length > 262_144) throw new InvalidDataException("脚本或输入过大。");
        // 冷编译与工具执行分别计时，不能让 Roslyn 第一次初始化消耗脚本自己的运行预算。
        if (tool.Language == "csharp") _csharp.Compile(tool, generation);
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct); time.CancelAfter(_limits.Milliseconds);
        var result = await Task.Run(async () => tool.Language switch
        {
            "js" => JavaScript(tool, json, services, time.Token),
            "lua" => await LuaScript(tool, json, services, time.Token).ConfigureAwait(false),
            "json" => Declarative(tool, json),
            "csharp" => _csharp.Run(tool, generation, json, services, _limits, time.Token),
            _ => throw new NotSupportedException("不支持的脚本语言：" + tool.Language)
        }, time.Token).ConfigureAwait(false);
        if (result.Length > 262_144) throw new InvalidDataException("脚本返回值过大。");
        using var parsed = JsonDocument.Parse(result);
        return parsed.RootElement.GetRawText();
    }
    private string JavaScript(ScriptTool tool, string json, IScriptServices services, CancellationToken ct)
    {
        using var js = new Engine(o => o.LimitMemory(_limits.AllocatedBytes).LimitRecursion(_limits.Depth)
            .TimeoutInterval(TimeSpan.FromMilliseconds(_limits.Milliseconds)).MaxStatements(_limits.Statements).CancellationToken(ct));
        js.SetValue("input", json); js.SetValue("service", new Func<string, string?>(services.Read));
        js.SetValue("emit", new Action<string, string>(services.Emit));
        var result = js.Evaluate("(function(){'use strict';\n" + tool.Source + "\n})()");
        return result.IsString() ? result.AsString() : throw new InvalidDataException("脚本必须返回 JSON 字符串。");
    }
    private async Task<string> LuaScript(ScriptTool tool, string json, IScriptServices services, CancellationToken ct)
    {
        var state = LuaState.Create(); // 不打开标准库，尤其不提供 debug.sethook、io、os、package、load 或协程。
        state.Environment["input"] = json;
        state.Environment["service"] = new LuaFunction((context, _) => new(context.Return(services.Read(context.GetArgument<string>(0)) ?? "null")));
        state.Environment["emit"] = new LuaFunction((context, _) => { services.Emit(context.GetArgument<string>(0), context.GetArgument<string>(1)); return new(context.Return()); });
        int instructions = 0; long start = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        state.SetHook(new LuaFunction((context, _) =>
        {
            ct.ThrowIfCancellationRequested();
            if (++instructions > _limits.Statements || clock.ElapsedMilliseconds >= _limits.Milliseconds) throw new TimeoutException("Lua 执行预算耗尽。");
            if (state.CallStackFrameCount > _limits.Depth) throw new InvalidOperationException("Lua 递归深度超限。");
            if (GC.GetAllocatedBytesForCurrentThread() - start > _limits.AllocatedBytes) throw new InvalidOperationException("Lua 内存预算耗尽。");
            return new(context.Return());
        }), "", 1);
        var result = await state.DoStringAsync(tool.Source, tool.Name, ct).ConfigureAwait(false);
        return result.Length == 1 && result[0].TryRead<string>(out var value) ? value : throw new InvalidDataException("脚本必须返回 JSON 字符串。");
    }
    private static string Declarative(ScriptTool tool, string json)
    {
        // 声明式投影只从输入取值或返回常量；外部效应需走已授权的实际能力，而非脚本自行启动进程。
        using var spec = JsonDocument.Parse(tool.Source); using var args = JsonDocument.Parse(json);
        return spec.RootElement.TryGetProperty("property", out var key) ? args.RootElement.GetProperty(key.GetString()!).GetRawText() : spec.RootElement.GetProperty("constant").GetRawText();
    }
}
