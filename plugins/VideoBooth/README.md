# 视频展台

ICeClass 创意工坊的独立 Windows 插件。准备时使用工作台，展示时切换为置顶浮窗；支持电脑、USB 和手机采集。窗口与页面为新实现，必要的媒体传输代码来源见 [NOTICE.md](NOTICE.md)。

## 使用

在教室端创意工坊导入对应架构的 `ICeClass-VideoBooth-win-x64.zip` 或 `win-x86.zip` 并启用。班班圆环的「展台」打开整屏框选，松手后在原处打开同样大小的无边框置顶浮窗。老师点「打开摄像头」出画，双镜头教室可先点「选择摄像头」挑选 USB 设备，也可点「连接手机」。创意工坊打开工作台，可选择来源后开始展示。

浮窗出画后自动收起工具栏。轻点画面或顶部微条可恢复操作，也可用 Tab 和 Enter 操作微条。定格、来源切换、旋转、镜像、点评和停止都从工具栏使用。恢复实时画面后再次进入纯净展示。

“AI 点评”将作答和已授权的 WPS 或 PowerPoint 当前放映题目配对。已定格时沿用原帧，长时间定格需要配套学校服务。点击“继续展示”恢复画面。AI 由教室端宿主管理，使用当前班班连接和设备额度，模型需支持图片。

手机选择后按需准备连接并扫码。辅助准备依赖随包公共服务配置与实际网络；电脑及 USB 摄像头可离线使用。真实手机连接、证书和识别效果需要在课堂设备上验收。

## 构建

展台与教室宿主使用 .NET 8 SDK。本目录可独立于原 VideoBooth 工作区构建。

```powershell
dotnet build ICeClass.VideoBooth.csproj
dotnet run --project tests/NativeChecks/ICeClass.VideoBooth.NativeChecks.csproj
```

在同一项目命令后加 `-- --ui` 运行窗口与管道检查，或加 `-- --camera-permission` 检查摄像头授权和旧拒绝记录恢复。检查使用隔离资料、真实 WebView2 事件和模拟摄像头。实体摄像头在课堂设备上另行验收。

在仓库根目录使用 PowerShell 7+ 打包。

```powershell
./scripts/package-video-booth-plugin.ps1 -Dotnet $dotnet8 -OutputRoot $boothRoot
```

默认生成 x64 和 x86 自包含插件，附简体中文资源和英语回退。用 `-Runtime win-x64` 可单独构建 x64。输出目录必须为新目录。签名和独立验签见教室插件指南。已签 ZIP 声明 `webView2: "host"`，浏览器由配套教室宿主选择。包中包含 WebView2 SDK 加载器、NOTICE、licenses 和公共服务配置。

独立预览使用 `./ICeClass.VideoBooth.exe --preview --data $previewData`。在 EXE 同目录的 `browser/` 放置兼容的完整固定版 WebView2 可离线预览，否则使用系统 WebView2。最低版本为 `122.0.2365.46`。预览使用独立资料目录和启动者的 Windows 权限。

资料默认保存在 `%LOCALAPPDATA%/ICeClass/Receiver/VideoBooth/data`，同一资料目录只允许一个实例使用。旧展台资料保留原位。协议、安装及数学点评维护方法见仓库的 `docs/视频展台插件.md`。
