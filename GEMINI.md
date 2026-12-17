# GEMINI.md — Koprulu 项目协作指南

## 项目定位
**Koprulu（科普鲁战役管理器）** 是基于 `.NET 10 + WPF (WPF-UI 4.3.0) + CommunityToolkit.Mvvm` 的《星际争霸 II》自定义战役管理器，同时兼容 **CCM 包** 与 **非 CCM 标准目录包**。

## 架构概览
- `Koprulu.Core`（`net10.0-windows` 类库，无 UI 依赖）：
  - `Models/CampaignType.cs`：四大战役枚举（`WoL`, `HotS`, `LotV`, `NCO`）及目标相对路径映射。
  - `Models/CampaignPackage.cs` & `AppSettings.cs`：战役包模型、用户配置与自定义元数据覆盖。
  - `Services/StarCraftLocator.cs`：自动定位 `StarCraft II.exe`、同级 `SC2 Campaign Mods` 库目录及进程占用检测。
  - `Services/PackageScanner.cs`：只读扫描 `.zip` / `.7z` / `.rar` 与文件夹；有 `metadata.txt` 按 CCM 解析，无则自动嗅探 `Maps/campaign/...` 与 `.SC2Map` 命名特征，并自动对相同 `(Title, Campaign, Format, MapCount)` 的压缩包与解压文件夹去重。
  - `Services/CampaignInstaller.cs`：异步部署 `.SC2Map` 与 `.SC2Mod` 依赖；切换战役时严格隔离其他战役目录（如清理 WoL 时保留 `swarm`、`void`、`voidprologue`、`nova` 子目录）。
  - `Services/SettingsService.cs`：读写 `%AppData%\Koprulu\settings.json` 与 `active_state.json`。
- `Koprulu.App`（`net10.0-windows` WPF 客户端）：
  - `ViewModels/MainViewModel.cs`：主视图模型，负责筛选、异步安装/还原、拖拽导入与日志。
  - `MainWindow.xaml`：Fluent Mica 主窗口，支持 `GridSplitter` 调整侧边栏宽度、四大战役色标与 `CCM`/`非CCM` 徽章。
- `Koprulu.Tests`（xUnit）：覆盖包扫描、非 CCM 识别、去重逻辑与沙盒目录安装/还原隔离。

## 常用命令
```powershell
# 构建与测试
dotnet build
dotnet test

# 本地运行
dotnet run --project Koprulu.App

# 打包单文件 win-x64 可执行文件
.\publish.ps1
```

## 开发约定
- **核心逻辑归 `Koprulu.Core`**：文件操作、压缩包解析、游戏目录规则不要写进 XAML code-behind。
- **不破坏用户原压缩包**：战役库只读扫描，用户对非 CCM 包的改名/备注/分类修正统一存入 `AppSettings.Overrides`。
- **许可证**：MIT（参见根目录 `LICENSE`，保留对原版 SC2CCM 的致谢，不冒充官方 CCM）。
