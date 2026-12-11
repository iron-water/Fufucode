using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace FuFuCode.Core.Extensions;

/// <summary>
/// 一个扩展一个可回收加载上下文。程序集经流加载，不锁载荷文件，部署可以原地覆盖。
/// 宿主已加载的程序集（Core、Fumo、Avalonia 等）始终取宿主那份，保证类型同一。
/// </summary>
internal sealed class ExtensionLoadContext(string id, string directory) : AssemblyLoadContext("ext:" + id, isCollectible: true)
{
    public Assembly LoadFile(string fileName)
    {
        var path = ExtensionPathGuard.Within(directory, ExtensionPathGuard.Segment(fileName));
        if (!File.Exists(path)) throw new FileNotFoundException("扩展程序集不存在。", path);
        var name = Path.GetFileNameWithoutExtension(path);
        if (Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) is { } loaded)
            return loaded;
        using var stream = File.OpenRead(path);
        return LoadFromStream(stream);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (string.IsNullOrWhiteSpace(name.Name)) return null;
        if (Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase)) is { } own)
            return own;
        if (Default.Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase)) is { } host)
            return host;
        var local = Path.Combine(directory, name.Name + ".dll");
        if (File.Exists(local))
        {
            using var stream = File.OpenRead(local);
            return LoadFromStream(stream);
        }
        var shared = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
        return File.Exists(shared) ? Default.LoadFromAssemblyPath(shared) : null;
    }

    /// <summary>扩展自带的原生库：目录根，再 runtimes/&lt;rid&gt;/native。</summary>
    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var file = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? unmanagedDllName : unmanagedDllName + ".dll";
        foreach (var candidate in new[]
                 {
                     Path.Combine(directory, file),
                     Path.Combine(directory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file),
                     Path.Combine(directory, "runtimes", "win-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "native", file),
                 })
        {
            if (File.Exists(candidate)) return LoadUnmanagedDllFromPath(candidate);
        }
        return IntPtr.Zero;
    }

    public IExtension CreatePart(string fileName)
    {
        var assembly = LoadFile(fileName);
        var types = assembly.GetTypes().Where(t => typeof(IExtension).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }).ToArray();
        if (types.Length != 1)
            throw new InvalidDataException($"{fileName} 必须恰好包含一个 IExtension 实现（找到 {types.Length} 个）。");
        return (IExtension)(Activator.CreateInstance(types[0])
            ?? throw new InvalidDataException($"无法创建 {types[0].FullName}。"));
    }
}
