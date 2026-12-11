using FuFuCode.Core;
using System;
using System.Text.Json;

namespace FuFuCode.Core;

/// <summary>
/// 会话命令应答与事件的通用线路契约：会话协调器、历史与诊断都按它们编程。
/// </summary>
public sealed record RpcResponse(string Id, string Command, bool Success, JsonElement? Data, string? Error);

public sealed record RpcEvent(Guid Generation, string Type, JsonElement Record);

public sealed record RpcProcessExit(Guid Generation, int ProcessId, int ExitCode, DateTimeOffset ObservedAtUtc);

public sealed class RpcException(string message, Exception? inner = null) : Exception(message, inner);
