using Fufucode.Core.Plugins;
using Fufucode.Core.Backend;

namespace Fufucode.Core;

/// <summary>组合根在打开会话时提供宿主契约与外部插件调度器。</summary>
public sealed record ChatKernelBinding(KernelHost Host, Func<IReadOnlyList<IPureToolDispatcher>>? Plugins = null,
    IPluginSystemPromptProvider? Prompt = null);
