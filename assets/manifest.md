# Fufucode 资产清单

本目录仅保留实际被桌面端、安装器、本地宿主与浏览器扩展消费的 45 个生成资产及 2 份第三方许可文本。逐文件清单及尺寸见 [exports.json](exports.json)，生成入口为 [generate.py](generate.py)，校验入口为 [verify_assets.py](verify_assets.py)，依赖固定于 [requirements.txt](requirements.txt)。

## 生产资产

| 路径 / 族 | 规格 | 消费方 | 说明 |
|---|---|---|---|
| `icon/icon.svg` / `icon/icon-small.svg` | 96×96 主矢量、32×32 小尺寸光学矢量 | 构建期光栅化源 | 生成 PNG 与 `fufucode.ico` |
| `icon/icon-{16,32,48,128}.png` | 方形 PNG | 浏览器扩展 MV3 | `ext/browser-extension-src/build.mjs` 复制进扩展包 |
| `icon/icon-256.png` / `icon/icon-small-32.png` | 256×256、32×32 PNG | `Fufucode.App`、`package-native.ps1` | 应用内关于页、顶栏、桌面图标 |
| `icon/icon-{light,dark}.svg` | 96×96 明暗主题矢量 | 品牌矢量留存源 | 浅色/深色主题品牌源 |
| `icon/fufucode.ico` | 16/20/24/32/48/64/128/256 八帧原生 PNG | `Fufucode.App`、`FumoHost`、`fufucode.exe` | Windows 可执行文件与窗口/托盘图标 |
| `empty/interrupted-{light,dark}@2x.png` | 640×400 透明通道 PNG | `MainWindow.axaml` | 启动引导背景插图 |
| `titlebar/{light,dark}/{minimize,maximize,restore,close}-{normal,hover,pressed,disabled}@2x.png` | 92×64 `@2x` PNG（32 个） | `CaptionAssetButton.cs` | 自绘窗口标题栏按钮 |
| `licenses/*.txt` | 纯文本许可 | `Fufucode.App`、安装包 | Fluent System Icons 与内置运行时声明 |
