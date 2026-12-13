# 视频展台

ICeClass 教室端的 Windows 视频展台插件，支持电脑、USB 和手机采集。媒体传输代码来源见 [NOTICE.md](NOTICE.md)。

## 使用

在教室端创意工坊导入对应架构的 `ICeClass-VideoBooth-win-x64.zip` 或 `win-x86.zip` 并启用。点击工坊卡片或班班圆环的「展台」打开整屏框选，松手后在原处打开同样大小的无边框置顶浮窗。老师点「打开摄像头」出画，双镜头教室可先点「选择摄像头」挑选 USB 设备，也可点「连接手机」。

浮窗出画后自动收起工具栏。轻点画面或顶部微条可恢复操作，也可用 Tab 和 Enter 操作微条。定格、来源切换、旋转、镜像、点评和停止都从工具栏使用。恢复实时画面后再次进入纯净展示。

「AI 点评」固定当前展台画面。有已授权的 WPS 或 PowerPoint 放映页时自动对照，否则直接点评展台画面。题目在课件上时可点「对照 PPT」，按需授权并继续点评。点「继续展示」恢复实时画面。点评使用当前班主任选择的视觉模型连接和设备额度。

点「连接手机」，用微信或系统相机扫码，在白板核对四位数字并点「允许本次控制」。不需要输入数字。手机允许摄像头后先自己取景，必要时点「开启摄像头」。对准作业后点「开始展示」，白板才会出画。另一部手机扫码不能替换已授权手机。

在手机上点「定格」后，可以带着手机走到学生身边，白板仍显示原作业。需要听讲解时点「听讲题」，再点「AI 点评」会自动结束收音。点「继续展示」后白板收到新画面才换题。取消点评或框选不会换题。

展台 1.2.0 的联网配对需要支持授权的学校服务。电脑连不上服务时可重试，电脑及 USB 摄像头可离线使用。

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
