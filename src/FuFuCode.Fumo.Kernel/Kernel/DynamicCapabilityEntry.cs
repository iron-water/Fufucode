namespace FuFuCode.Core.Backend;

public enum DynamicCapabilityKind { Mcp, Script, Skill }

public enum DynamicCapabilityAction { SaveProject, SaveGlobal, Remove }

/// <summary>一条动态能力来源及其当前状态，可交给本机管理界面显示。</summary>
public sealed record DynamicCapabilityEntry(
    DynamicCapabilityKind Kind, string Name, string Scope, string Status,
    string? Detail = null, bool CanSave = false, bool CanRemove = false,
    string? ProjectSaveBlockedReason = null);
