---
name: fumo-plugin-author
description: 在 FUMO 会话中设计、验证、挂载或撤回 JSON、JavaScript 和 Lua 工具时使用。
---

先用 `kernel_inspect` 查看当前工具、错误和人类授予的权限。用 `plugin_scaffold` 取得所选语言的模板与当前运行时导出的类型说明，不猜测宿主方法。

`input` 是 JSON 字符串。JavaScript 和 Lua 都须返回 JSON 字符串。`service("kernel")` 和 `emit(topic, json)` 只有在清单声明相应的 `requires` / `optional` 服务后可用。返回值不是 shell 命令，不会被自动执行。

用与真实输入相同结构的 `sample` 调用 `plugin_test`。通过后用 `plugin_mount` 挂到 `session`；本代用 `plugin_call` 调用。下一次换代才会更新固定工具清单。保存到 `project` 或 `global` 需要单独授权；用 `plugin_unmount` 撤回指定层的覆盖。
