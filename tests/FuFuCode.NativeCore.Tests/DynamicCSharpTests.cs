using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

internal static class DynamicCSharpTests
{
    public static Task RunAsync(Checks checks)
    {
        var compiler = new DynamicCSharp();
        var tool = new ScriptTool("fixture", "测试", JsonSerializer.SerializeToElement(new { type = "object" }), "csharp", "return input;");
        var one = compiler.Compile(tool, 1); var two = compiler.Compile(tool, 2);
        checks.Check(one.AssemblyName != two.AssemblyName && one.Implementation.Assembly.GetName().Name == one.AssemblyName, "不同代有真实的不同程序集身份");
        foreach (var (caseName, source) in new[] {
            ("嵌套类型静态字段", "return input; } class Inner { static int state; } void Other(){"),
            ("using 别名", "using Alias = System.Reflection.Assembly; return input;"),
            ("反射", "return input.GetType().Assembly.FullName;"),
            ("partial", "return input; } } partial class Shared { public string Other() { return input;"),
            ("裸 Task", "System.Threading.Tasks.Task.Run(() => 1); return input;"),
            ("默认序列化", "return JsonSerializer.Serialize(input);"),
            ("篡改预算", "FuFuCode.Core.Backend.CSharpBudget.Step(); return input;") })
            checks.Throws<InvalidDataException>(() => compiler.Compile(tool with { Source = source }, 1), "语义方言拒绝：" + caseName);
        var limit = new ScriptLimits(80, 8, Milliseconds: 2000);
        checks.Equal("{}", compiler.Run(tool with { Source = "outer: while (true) { while (true) { break outer; } } return input;" }, 1, "{}", new Services(), limit, default), "C# 15 带标签的 break 可从嵌套循环退出");
        checks.Throws<TimeoutException>(() => compiler.Run(tool with { Source = "outer: while (true) { while (true) { continue outer; } }" }, 1, "{}", new Services(), limit, default), "带标签的 continue 仍受迭代预算控制");
        checks.Throws<TimeoutException>(() => compiler.Run(tool with { Source = "while (true) { continue; }" }, 1, "{}", new Services(), limit, default), "循环后跳受迭代预算控制");
        checks.Throws<InvalidOperationException>(() => compiler.Run(tool with { Source = "int F(int n) { return F(n+1); } return F(0).ToString();" }, 1, "{}", new Services(), limit, default), "局部递归也受入口预算控制");
        checks.Equal("{}", compiler.Run(tool, 1, "{}", new Services(), limit, default), "故障不污染下一次调用预算");
        return Task.CompletedTask;
    }
    private sealed class Services : IScriptServices { public string? Read(string name) => null; public void Emit(string topic, string json) => throw new UnauthorizedAccessException(); }
}
