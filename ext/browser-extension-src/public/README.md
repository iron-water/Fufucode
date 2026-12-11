# FuFuCode Browser Assistant (MV3)

Chrome / Edge MV3 浏览器协同驾驶舱扩展，统一连接 **FuFuCode Desktop App**、**FuFuCode FUI**、**CLI / 远程网关** 以及免端口 **Chrome Native Messaging** 本机直连模式。

## 核心能力
- **零静态 Content Script 污染**：`manifest.json` 零静态注入，所有页面覆层、录制器、Inspect Pro、Markdown 提取与反向代理脚本均按需动态注入。
- **双通道连接**：
  - 本机一键发现（Chrome Native Messaging `sh.fufucode.browser`）：自动列举正在运行的 App / FUI / CLI 宿主并零 PIN 直连，同时支持直接在侧栏启动独立 FUMO 会话。
  - 远程 / 局域网多主机：6 位一次性配对码换取可撤销设备令牌，支持 `seq` 断线续传 WebSocket。
- **双模式工作台**：Side Panel 伴随侧栏 + 一键弹出新标签页 **三栏全屏控制台**（主机/项目/会话树 + 实时流式对话与 4 类交互弹窗 + 只读 Git Diff 审查）。
- **Inspect Pro & F12 诊断**：盒模型、Computed Style、Flex/Grid、ARIA 语义、React/Vue 组件与源码线索探测、F12 无黄条被动 HAR 抓错 + 按标签页显式授权 Debugger 报错捕获（自动脱敏 Authorization/Cookie/Token）。
- **Teach 工作流与定时任务**：操作录制 + 语音旁白生成可复用 `/shortcut`，支持 Chrome Alarms 定时巡检与运行截图导出 GIF。
- **受控反向 Browser-Use**：支持标签组视觉隔离（渐变边框 + 自动避让状态胶囊 + 平滑仿真光标），提交/支付/删除/`evaluate`/敏感域名强制扩展侧人工二次确认。

## 构建（仅扩展开发需要）
```bash
cd ext/browser-extension-src
bun install
bun run typecheck
bun run build
bun test
```
构建产物直接输出到本目录，`.NET` 构建不依赖 Node.js / Bun。
