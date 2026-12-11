using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace FuFuCode.HeadlessUi;

/// <summary>
/// 独立无头 UI 宿主入口。安装版载荷只有本程序：App 程序集与原生库从桌面端安装目录解析
/// （<see cref="AppDirectoryVariable"/>，缺省为 &lt;安装根&gt;/app）。开发构建的输出目录自带全部依赖，不需要解析。
/// </summary>
internal static class HostProgram
{
    public const string AppDirectoryVariable = "FUFUCODE_APP_DIR";

    [STAThread]
    public static int Main(string[] args)
    {
        // 解析器必须在任何 App 类型被触碰之前挂上，所以真正的入口放在不内联的方法里。
        if (ResolveAppDirectory() is { } appDirectory) AttachAppDirectory(appDirectory);
        return Run(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string[] args) => HeadlessUiRunner.RunProcess(args);

    private static string? ResolveAppDirectory()
    {
        var local = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(local, "FuFuCode.App.dll"))) return null;
        if (Environment.GetEnvironmentVariable(AppDirectoryVariable) is { Length: > 0 } configured)
            return Path.GetFullPath(configured);
        var installed = Path.GetFullPath(Path.Combine(local, "..", "..", "app"));
        if (File.Exists(Path.Combine(installed, "FuFuCode.App.dll"))) return installed;
        Console.Error.WriteLine("Desktop App was not found. Set " + AppDirectoryVariable + " to the App directory.");
        Environment.Exit(4);
        return null;
    }

    private static void AttachAppDirectory(string directory)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        var nativeDirectories = new[]
        {
            directory,
            Path.Combine(directory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native"),
        };
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
        {
            foreach (var folder in nativeDirectories)
            foreach (var candidate in new[] { name, name + ".dll", "lib" + name + ".so", name + ".so", "lib" + name + ".dylib" })
            {
                var path = Path.Combine(folder, candidate);
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle)) return handle;
            }
            return IntPtr.Zero;
        };
    }
}
