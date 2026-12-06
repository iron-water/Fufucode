---
name: fumo-plugin-author
description: 在 FUMO 会话中设计、验证、挂载或撤回 JSON、JavaScript、Lua 或受限 C# 工具时使用。
---

先用 `kernel(action="inspect")` 查看当前工具、错误和人类授予的权限。用 `script(action="scaffold", language=...)` 取得所选语言的模板与当前运行时导出的类型说明，不猜测宿主方法。

`input` 是 JSON 字符串。JavaScript 和 Lua 都须返回 JSON 字符串。`service("kernel")` 和 `emit(topic, json)` 只有在清单声明相应的 `requires` / `optional` 服务后可用。返回值不是 shell 命令，不会被自动执行。

用与真实输入相同结构的 `sample` 调用 `script(action="test", ...)`。通过后用 `script(action="mount", ...)` 挂到 `session`；本代用 `script(action="call", name=..., arguments=...)` 调用。下一次换代才会更新固定工具清单。保存到 `project` 或 `global` 需要单独授权；用 `script(action="unmount", name=..., scope=...)` 撤回指定层的覆盖。

C# 的 `source` 是返回 JSON 字符串的方法体；读取 `input`，通过 `services.Read` 与 `services.Emit` 使用已声明的接口。不要声明类型、字段、静态事件或别名；循环和局部函数使用普通块语法，便于内核插入预算检查。
