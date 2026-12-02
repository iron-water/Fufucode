using Fufucode.Core.Plugins;
using Fufucode.Core.Backend;

namespace Fufucode.Core;

/// <summary>组合根仅在打开会话时提供绑定；宿主工具与未受信的插件走不同的注册入口。</summary>
public sealed record ChatKernelBinding(KernelHost Host, Func<IReadOnlyList<IPureToolDispatcher>>? Plugins = null,
    IPluginSystemPromptProvider? Prompt = null);
