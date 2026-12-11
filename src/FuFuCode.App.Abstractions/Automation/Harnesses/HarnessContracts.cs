using System.Collections.Generic;

namespace FuFuCode.App.Abstractions.Automation.Harnesses;

// 执行基库（宿主契约）：外部编码运行时/执行环境描述。具体协议与会话调度由宿主层实现。

// Deployment (installed CLI, bundled runtime, remote host) is distinct from protocol.
public sealed record HarnessRuntime(string Id, string Harness, string Executable,
    string[] PrefixArguments, string Version, Dictionary<string, string>? Environment = null)
{
    // Deployment owner opt-in, never a repair-client override. Null preserves old payload hashes.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CodexSandbox { get; init; }
}
