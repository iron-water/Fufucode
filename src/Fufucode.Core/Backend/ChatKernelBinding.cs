using Fufucode.Core.Backend;

namespace Fufucode.Core;

/// <summary>
/// 组合根在打开会话时提供的绑定。宿主工具走 <see cref="KernelHost.Tools"/>（受信）；
/// 扩展工具走 <see cref="Tools"/>，一律按外部能力登记；<see cref="Prompt"/> 是扩展 System 段，每轮拉取。
/// </summary>
public sealed record ChatKernelBinding(KernelHost Host, Func<IEnumerable<Capability>>? Tools = null, Func<string?>? Prompt = null);
