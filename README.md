# Koprulu · 科普鲁战役管理器

基于 **.NET 10 + WPF (WPF-UI Fluent Design)** 构建的现代化《星际争霸 II》自定义战役管理器（支持 Windows 10 / 11 x64），同时兼容 **CCM 规范包**、**非 CCM 替换包**、**SC2Switcher 独立地图包** 与 **额外 Mod 补丁**。

## 核心特性

- **多格式全面兼容**：
  - **CCM 包**：自动读取 `metadata.txt` 中的战役信息、序章标识与 `.SC2Mod` 依赖。
  - **非 CCM 标准包**：无 `metadata.txt` 时自动嗅探 `Maps/campaign/...` 与 `.SC2Map` 命名特征，识别所属战役（自由之翼 / 虫群之心 / 虚空之遗 / 诺娃隐秘行动）。
  - **Switcher 独立地图包**：自动识别 Synergy 换族战役、UED: First Light、合作任务地图合集等带独立 `Maps/<子目录>/` 的作品以及散装单图（隔离至 `Maps/CustomCampaigns/`），不覆盖官方四大战役，支持多图入口选择并通过 `SC2Switcher` 一键启动。
  - **Mod 补丁**：支持独立 `.SC2Mod` 文件、`.SC2Mod` 目录及纯 Mod 压缩包叠加部署与卸载。
- **内嵌 7-Zip 与大包优化**：
  - 内置 `7z.exe`（24.09 x64），原生支持 `.zip` / `.7z` / `.rar`、RAR5、展开式 `.SC2Map`/`.SC2Mod` 目录树以及遗留 GBK（CP936）压缩包文件名。
  - 归档解压优先在游戏目录同盘中转并秒级移动部署，附带实时解压百分比进度，减少系统盘写入。
- **安全切换、共享 Mod 保护与清理**：
  - 切换或还原单个官方战役时严格隔离其余三大战役目录（保留 `swarm` / `void` / `voidprologue` / `nova`）。
  - 跨战役 / Switcher / Mod 补丁追踪共享 `.SC2Mod` 引用，卸载或切换时不误删仍在使用的依赖；支持将未跟踪旧 Mod 一键归档至 `Mods\.disabled`。
- **不破坏原归档 & 自适应便携模式**：
  - 战役库目录仅做只读扫描（支持多版本压缩包共存，仅对同版本解压目录去重），自定义名称、分类与备注写入本地配置。
  - 同目录存在 `Koprulu.portable` 标记（或本地 `settings.json`）且可写时自动进入**便携模式**（配置、7z 工具与每日日志均存放于同目录 `data\`），否则存入 `%AppData%\Koprulu`。
- **Fluent 界面与 Win10/11 适配**：
  - Win11 启用 Mica 云母材质，Win10 自动降级为纯净主题背景并支持 `PerMonitorV2` 高分屏缩放与长路径；支持深浅色主题、拖拽导入与实时操作日志。

## 运行与构建

```powershell
# 构建与单元测试
dotnet build
dotnet test

# 本地运行
dotnet run --project Koprulu.App

# 本地打包（生成便携单文件 EXE 与便携 Zip；若本机安装 Inno Setup 则一并生成安装包）
.\publish.ps1
```

## 发布产物形态（win-x64）

- **`Koprulu-Portable-win-x64.exe`**：单文件自包含便携可执行程序（无需预装 .NET 运行时）。
- **`Koprulu-Portable-win-x64.zip`**：内置 `Koprulu.portable` 标记的绿色归档，解压即用、配置与日志全留同目录 `data\`。
- **`Koprulu-Setup-win-x64.exe`**：基于 Inno Setup 的标准安装版，支持开始菜单/桌面快捷方式与标准卸载。

## 许可证

本项目采用 [MIT License](LICENSE) 开源，设计灵感与部分机制参考自 [SC2CCM](https://github.com/7thAce)（Copyright (c) 2022 by 7thAce and GiantGrantGames）。
