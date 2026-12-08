namespace Fufucode.Core;

/// <summary>持久化会话后端标识。当前只有 FUMO。</summary>
public enum BackendId { NativeCSharp }

/// <summary>会话后端的能力清单。</summary>
public sealed record BackendCapabilities(BackendId Id, string Name, string VerifiedVersion,
    bool PersistentHistory, bool ApprovalBridge, bool ProjectFork)
{
    public static BackendCapabilities For(BackendId id) => id switch
    {
        // FUMO：历史持久化在本地事件日志；不使用外部审批桥；分叉在桌面会话层复制历史实现。
        BackendId.NativeCSharp => new(id, "FUMO", "native", true, false, true),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    /// <summary>会话历史落盘格式：事件日志 JSONL。</summary>
    public string SessionFileExtension => ".jsonl";

    public static string StorageId(BackendId id) => id switch
    {
        BackendId.NativeCSharp => "fumo",
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown session backend."),
    };

    /// <summary>解析持久化标识；"csharp"/"native-csharp" 是 FUMO 会话索引里的历史写法。</summary>
    public static BackendId Parse(string id) => id switch
    {
        "fumo" or "csharp" or "native-csharp" => BackendId.NativeCSharp,
        _ => throw new InvalidOperationException($"Unknown session backend '{id}'; refusing to open with another engine.")
    };
}
