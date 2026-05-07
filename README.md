# TranslateBall

TranslateBall 是一个 Windows 桌面悬浮翻译工具。它把 WPF 桌面宿主、WebView2 React 面板和 Python 翻译 sidecar 组合在一起，目标是提供一个可以贴边悬浮、快速输入、离线优先的中英翻译面板。

当前项目处于测试版阶段，默认语言对是中文和英文。

## 功能

- 桌面悬浮翻译窗口，支持固定、隐藏和窗口尺寸预设。
- 左右双栏编辑和翻译显示，支持复制结果。
- 中英分段翻译和简单词段高亮，方便对照原文与译文。
- Argos Translate 离线翻译，模型下载一次后本地运行。
- 在线 provider 路由：百度翻译、Google 网页翻译、Microsoft 网页翻译。
- 自动模式：优先在线 provider，失败时回退到 Argos 离线翻译。
- 发布包内置 Python 运行时和 Python 依赖，不要求用户另装 Python。

## 项目结构

```text
src/DesktopHost        WPF net8.0-windows 桌面宿主、WebView2 面板、托盘和 sidecar 管理
src/PanelApp           React + TypeScript 翻译面板
src/TranslatorSidecar  Python stdio JSON sidecar，负责模型安装和翻译请求
scripts                开发环境、嵌入式 Python 和发布脚本
installer              Inno Setup 安装包脚本
```

## 运行要求

开发环境：

- Windows x64
- .NET 8 SDK
- Node.js 和 npm
- Python 3，用于本地 sidecar 开发环境

用户运行环境：

- Windows x64
- Microsoft Edge WebView2 Runtime
- 首次使用离线翻译时需要联网下载模型

## 开发

安装 sidecar 开发环境：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\setup-sidecar-dev.ps1
```

构建整个桌面应用：

```powershell
dotnet build .\TranslateBall.sln -p:Platform=x64
```

单独构建前端面板：

```powershell
Set-Location .\src\PanelApp
npm install
npm run build
```

运行 sidecar 单元测试：

```powershell
Set-Location .\src\TranslatorSidecar
python -m unittest test_translator_sidecar.py
```

## 数据位置

TranslateBall 的运行数据写入当前 Windows 用户目录：

```text
%LOCALAPPDATA%\TranslateBall
```

主要内容：

- `models`：Argos 离线模型包。
- `settings.json`：窗口、翻译路由和 provider 配置。provider 密钥会通过 Windows DPAPI 保护后保存。
- `webview`：WebView2 用户数据。

## 打包

准备嵌入式 Python 运行时：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\prepare-embedded-python.ps1
```

发布桌面应用：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
```

发布目录：

```text
publish\TranslateBall
```

如果安装了 Inno Setup，可以使用脚本生成安装器：

```powershell
ISCC.exe .\installer\TranslateBall.iss
```

没有 Inno Setup 时，可以把发布目录压成便携包：

```powershell
Compress-Archive -LiteralPath .\publish\TranslateBall -DestinationPath .\installer-output\TranslateBall-portable-win-x64.zip -CompressionLevel Optimal
```

便携包解压后运行：

```text
TranslateBall\DesktopHost.exe
```

## 发布检查

推荐在分发前至少运行：

```powershell
dotnet build .\TranslateBall.sln -p:Platform=x64
Set-Location .\src\PanelApp
npm run build
Set-Location ..\TranslatorSidecar
python -m unittest test_translator_sidecar.py
Set-Location ..\..
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
```

发布脚本会检查这些关键文件：

- `DesktopHost.exe`
- `PanelApp\dist\index.html`
- `TranslatorSidecar\translator_sidecar.py`
- `TranslatorSidecar\runtime\python\python.exe`

## 说明

在线网页翻译 provider 依赖第三方网页接口，可能受到网络、地区和第三方页面变化影响。稳定测试和离线使用建议先安装 Argos 中英模型。
