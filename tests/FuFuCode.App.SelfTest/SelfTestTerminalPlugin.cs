using System;
using System.IO;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.SelfTest;

/// <summary>
/// 自测专用：终端已是可选扩展，界面自测需要启用它。只在 <c>--selftest</c> 时
/// 写入隔离数据根的扩展启停状态；生产路径不受影响。
/// </summary>
internal static class SelfTestTerminalPlugin
{
    public static void EnsureInstalled(string dataRoot)
    {
        try
        {
            using var state = new ExtensionStateStore(new AppDataLayout(dataRoot).Root, watch: false);
            state.SetEnabled("workspace.terminal", true);
        }
        catch (InvalidOperationException) { }
        catch (IOException) { }
    }
}
