# NetSpeedWidget · 玻璃胶囊分流网速悬浮窗

<p align="center">
  <img src="./icon_preview.png" width="110" alt="NetSpeedWidget Icon" />
</p>

一款极致轻量的 Windows 原生 WPF 桌面网速悬浮窗（单文件编译后仅 **~130 KB**，含高清多尺寸图标，零第三方依赖），专为同时使用**国内直连**与**代理加速（Clash Verge Rev / Mihomo / Xray）**的桌面环境设计。

## ✨ 核心特性

- **Clash Verge Rev 原生精准分流**：自动发现 `\\.\pipe\verge-mihomo*` 动态 IPC 管道，按每条活跃连接的 `chains` 精确区分**真·代理节点流量**与 **DIRECT 规则直连流量**，支持实时显示当前活跃节点名。
- **多内核自动降级兼容**：
  1. `Clash Verge Rev (Mihomo IPC)` — 精准分流（蓝点）
  2. `Xray Stats API` — 兼容 v2rayN 统计接口（蓝点）
  3. `TUN 虚拟网卡` — 自动识别虚拟网卡流量（蓝点）
  4. `进程 I/O 估算` — 自动监测 `verge-mihomo` / `mihomo` / `xray` / `sing-box` 进程（橙点）
- **Liquid Glass 琉璃胶囊美学**：
  - 底层内置**实时微型流速波形（Sparkline）**，左绿（直连）/ 右蓝（代理）随网速律动；
  - 启用**等宽数字（Tabular Numerals）**与数值/单位分层排版，跳动绝不晃屏；
  - 内置 3 套精致主题：**浅色琉璃白** / **深色黑曜石** / **赛博暗红黑**。
- **自由交互**：
  - 左键拖动任意停靠，支持始终置顶（可覆盖任务栏）；
  - 四边/四角直接拖拽调大小，或 **`Ctrl + 滚轮`** 无级缩放；
  - 双击切换**横排胶囊 / 竖排桌面卡片**；
  - 右键菜单支持切换主题、透明度、字体大小（88%–130%）、上传显示、开机自启与会话流量统计清零。

## 🚀 快速开始

### 方式一：直接运行
下载或编译后直接双击 `NetSpeedWidget.exe` 即可运行（无需安装 .NET 运行时，复用 Windows 自带 `.NET Framework 4.x`）。

### 方式二：源码一键编译
无需安装 Visual Studio，在 Windows PowerShell 中执行：

```powershell
.\build.ps1
```

即可在当前目录生成独立单文件 `NetSpeedWidget.exe`。

## 📁 项目结构

```text
NetSpeedWidget/
├── NetSpeedWidget.cs   # 核心单文件源码（测速引擎 + Clash IPC + WPF 界面）
├── build.ps1           # Windows 原生 csc.exe 一键编译脚本
├── app.manifest        # DPI 感知与清单配置
├── app.ico             # 多尺寸玻璃胶囊应用图标
├── icon_preview.png    # 图标预览图
├── LICENSE             # MIT 开源协议
└── README.md           # 说明文档
```

## 📄 License

[MIT License](./LICENSE)
