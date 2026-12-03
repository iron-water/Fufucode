using System.Text.Json;
using Fufucode.Core.Backend;

namespace Fufucode.NativeCore.Tests;

internal static class ScriptLimitsTests
{
    public static async Task RunAsync(Checks checks)
    {
        foreach (var language in new[] { "js", "lua" })
        {
            var schema = JsonSerializer.SerializeToElement(new { type = "object" });
            ScriptTool Tool(string code) => new("fixture", "测试", schema, language, code);
            var runtime = new ScriptRuntime(new(50_000, 24, 1_048_576, 1500));
            checks.Equal("{\"ok\":true}", await runtime.RunAsync(Tool(language == "js" ? "return input;" : "return input"), "{\"ok\":true}", new Empty(), default), language + " JSON 接口");
            foreach (var (reason, program) in new[]
            {
                ("循环", language == "js" ? "while(true){}" : "while true do end"),
                ("递归", language == "js" ? "function f(){return 1+f()} return f();" : "local function f() return 1+f() end return f()"),
                ("内存", language == "js" ? "let a=[]; for(let i=0;i<24;i++) a.push('x'.repeat(200000)+i); return 'true';" : "local s='xxxxxxxxxx'; for i=1,22 do s=s..s end; return 'true'")
            })
            {
                Exception? error = null;
                try { await runtime.RunAsync(Tool(program), "{}", new Empty(), default).WaitAsync(TimeSpan.FromSeconds(6)); }
                catch (Exception e) { error = e; }
                checks.Check(error is not null && error.Message != "The operation has timed out.", $"{language} {reason}被解释器限制：{error?.Message}");
            }
        }
    }
    private sealed class Empty : IScriptServices
    { public string? Read(string name) => null; public void Emit(string topic, string json) => throw new UnauthorizedAccessException(); }
}
