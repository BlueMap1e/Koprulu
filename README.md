# Koprulu · 科普鲁战役管理器

基于 **.NET 10 + WPF (WPF-UI Fluent Design)** 构建的现代化《星际争霸 II》自定义战役管理器，同时兼容 **CCM 规范战役包** 与 **非 CCM 标准目录结构战役包**。

## 核心特性
- **双模式兼容**：
  - **CCM 包**：自动读取 `metadata.txt` 中的战役信息与 `.SC2Mod` 依赖。
  - **非 CCM 包**：无 `metadata.txt` 时自动嗅探 `Maps/campaign/...` 与 `Mods/...` 目录结构，精准识别所属战役（自由之翼 / 虫群之心 / 虚空之遗 / 诺娃隐秘行动）。
- **不破坏原压缩包归档**：支持配置独立的战役库目录（如 `E:\Battle.net\SC2 Campaign Mods`），支持 `.zip` / `.7z` / `.rar` 与已解压目录，按需异步解压部署，不移动或删除原始压缩包。
- **安全切换与还原**：切换单个战役时仅清理对应战役目录（不影响其他 3 个战役），支持一键还原暴雪原版战役。
- **自定义元数据**：可在界面中为非 CCM 包编辑显示名称、作者、版本、分类与备注（保存在本地配置，不修改原压缩包）。
- **现代化 Win11 Fluent 界面**：Mica 云母材质、深浅色主题切换、拖拽导入 `.zip` / `.7z` / `.rar`、实时进度条与操作日志。

## 运行与构建
```powershell
dotnet build
dotnet test
dotnet run --project Koprulu.App
```

## 许可证
本项目采用 [MIT License](LICENSE) 开源，设计灵感与部分机制参考自 [SC2CCM](https://github.com/7thAce)（Copyright (c) 2022 by 7thAce and GiantGrantGames）。
