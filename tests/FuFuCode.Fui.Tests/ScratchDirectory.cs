namespace FuFuCode.Fui.Tests;

internal static class ScratchDirectory
{
    // Git 对象在 Windows 上带只读属性。仅在已知临时目录内清理本次测试创建的独占工作区，不跟随目录链接。
    internal static void Release(DirectoryInfo fixture)
    {
        var root = Path.GetFullPath(fixture.FullName);
        var permitted = new[] { Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT"), Path.GetTempPath() }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Any(p => Path.GetRelativePath(p!, root) is var rel && rel != "." && rel != ".." &&
                !Path.IsPathRooted(rel) && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        if (!permitted) throw new IOException("不是测试临时目录：" + root);
        foreach (var item in fixture.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
            if ((item.Attributes & FileAttributes.ReadOnly) != 0) item.Attributes &= ~FileAttributes.ReadOnly;
        fixture.Delete(true);
    }
}
