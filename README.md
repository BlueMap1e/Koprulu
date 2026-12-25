# Koprulu · 科普鲁战役管理器

一个简单的《星际争霸 II》自定义战役小工具（支持 Windows 10 / 11），用来管理战役压缩包、独立地图和Mod。

## 下载与使用

去 [Releases](https://github.com/BlueMap1e/Koprulu/releases) 下载对应版本就能直接用：

- **`Koprulu-Portable-win-x64.exe`**：单文件绿色版，双击直接打开。
- **`Koprulu-Portable-win-x64.zip`**：解压即用，配置和日志留在同目录 `data` 文件夹里。
- **`Koprulu-Setup-win-x64.exe`**：标准安装版，带快捷方式和卸载功能。

### 使用方法

1. 打开后确认已找到《星际争霸 II》目录（找不到的话去「设置」手动定位一下）。
2. 添加放了战役包的文件夹，或者直接把压缩包 / 文件夹拖进窗口。
3. 选中想玩的战役点「激活此战役」，再点「启动星际争霸 II」就行了。也可以从加速器或者是战网等其他地方启动星际2，一样的。

## 主要功能

- **多种格式兼容**：支持 `.zip`、`.7z`、`.rar` 压缩包、解压后的文件夹，以及散装的 `.SC2Mod` / `.SC2Map` 文件；无论是标准 CCM 包还是没有描述文件的包，都能自动归类到四大战役（自由之翼 / 虫群之心 / 虚空之遗 / 诺娃隐秘行动）。
- **支持独立地图战役**：像 Synergy 换族战役、UED: First Light 或合作地图合集这类不覆盖官方战役的作品，可以直接切换入口地图并通过 Switcher 启动。
- **切换不互相干扰**：切换或还原单个战役时不会动到其它三个战役目录；多个战役共用的 Mod 也会保留，不会误删。

## 开发者构建

```powershell
dotnet test
dotnet run --project Koprulu.App
.\publish.ps1
```

## 开源许可

[MIT License](LICENSE)，设计参考自 [SC2CCM](https://github.com/7thAce)（Copyright (c) 2022 by 7thAce and GiantGrantGames）。
