# AGENTS.md

PCL Symbio Edition（PCLSE）—— 基于 PCL CE 的 Windows Minecraft 启动器分支，WPF / .NET 10。

## 目录

| 路径 | 说明 |
| --- | --- |
| `PCL.Core/` | 核心库：配置、网络、Minecraft 元数据、本地化、日志 |
| `Plain Craft Launcher 2/` | WPF 启动器主程序（`net10.0-windows`，win-x64） |
| `PCL.Core.Test/`、`tests/LauncherServicesRegression/` | 测试工程 |
| `BedrockBoot/`、`BedrockBoot-PCLSE-PR*/` | 第三方源码参考 / PR 物料，**不要修改** |
| `artifact/`、`dist-local/`、`bin/`、`obj/` | 构建产物，**不要手改** |

## 构建与验证

```powershell
# 快速编译检查（基线：约 5700 条警告、0 个错误，不要去修这些历史警告）
dotnet build "Plain Craft Launcher 2\Plain Craft Launcher 2.csproj" -c Debug

# 正式发布（会加载 local-secrets.ps1 注入 PCL_* 密钥；缺少 CIK 时基岩版 GDK 解包会失败）
.\build-local.ps1 -Configuration Release -Platform x64 -OutputDir ./artifact
```

`PCL_WRITE_SECRET=1` 必须存在，否则源生成器不会把 `PCL_*` 环境变量编进程序集。

## 打包约定

1. `artifact\Plain Craft Launcher 2.exe` → 复制并改名 `PCL-Symbio-Edition-<版本>-x64.exe`（仓库根目录）
2. 同名 exe 压成 `PCL-Symbio-Edition-<版本>-local.zip`（压缩包内只放这一个文件）
3. 本地自测副本覆盖到 `dist-local\PCL-Symbio-Edition-beta-x64.exe`（程序运行时会占用，需先关闭）

## 版本号

- 程序版本：`Plain Craft Launcher 2\Plain Craft Launcher 2.csproj` 的 `AssemblyVersion` / `FileVersion`
- 展示版本：`PCL.Core\App\Basics.cs` 的 `VersionName`（来自 `Metadata.Version.BaseName`）

## 代码约定

- 文件内 `namespace PCL;`（file-scoped），4 空格缩进，大括号独占一行
- 注释用中文，只写「为什么」，不写「是什么」
- 日志：`ModBase.Log(msg, ModBase.LogLevel.Xxx)`；需要弹提示时传 `userSummary`
- 界面文案一律走 `Lang.Text("Key")`，**不允许硬编码字符串**

## 本地化

任何新增界面文案都要同时改两个文件，键名保持一致：

- `PCL.Core\App\Localization\Languages\zh-CN.xaml`
- `PCL.Core\App\Localization\Languages\en-US.xaml`

## 基岩版相关

- 页面：`Plain Craft Launcher 2\Pages\PageBedrock\`
- 模块：`Plain Craft Launcher 2\Modules\Minecraft\ModBedrock*.cs`（UWP / GDK / 隔离 / 加载器）
- 启动流程：本地版本 → 切换注册（`Add-AppxPackage -Register`）→ 启动；GDK 便携版直接跑 `Minecraft.Windows.exe`
- 注意 `0x80073D06`：系统已装更高版本时注册会被拒，需保留数据卸载后再注册

## 提交前自检

- `dotnet build` 无新增错误
- 涉及界面的改动确认 zh-CN / en-US 都有对应键
- 不把 `artifact/`、`dist-local/`、构建产物或密钥文件（`local-secrets.ps1`）纳入改动
