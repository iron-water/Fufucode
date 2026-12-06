using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Fufucode.Core.Backend;

namespace Fufucode.Core;

internal static class FumoModuleInitializer
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "标准编码底座加载时向零依赖微内核注册默认原语描述符与 Schema，避免内核反向依赖。")]
    internal static void Initialize()
    {
        KernelToolDefaults.RegisterDefaults(
            name => ProductionToolDispatcher.IsBuiltinToolName(name)
                ? ProductionToolDispatcher.Describe(name)
                : null,
            ProductionToolDispatcher.GetBuiltinToolDefinitions());
    }
}
