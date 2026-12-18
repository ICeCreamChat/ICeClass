# 原生动画检查

用[独立检查工程](NativeAnimationChecks.csproj)对照默认渲染和软件渲染，检查实际窗口的帧回调、场景更新和计时器。该工程引用教室端的展示控件与素材，沿用 `ICeClass.ReceiverOfflineChecks` 友元程序集名。

## 预期行为

- [关于页致谢角色](../../Receiver/AboutThankYouMascot.cs)自动播放约 2.4 秒的鞠躬动作，结束后回到第 0 帧。点击或键盘激活可重播。切换页签、隐藏、最小化和关闭后应停止。
- 通知人物和通知条默认播放。浮岛按本机保存的“播放浮岛动画”设置决定是否显示过渡。分别检查普通、重要、紧急通知的进入、拉宽、打断、隐藏与恢复。手动关闭后应直接显示静态终态。
- 原生语音班班默认有动作。隐藏、暂停、锁屏及恢复流程见[桌宠验收](../../docs/班班桌宠与响应速度.md#本地验收)。网页端另按浏览器的减少动态效果偏好检查。

## 复现命令

在项目根目录使用仓库指定的 .NET SDK 和可交互的 Windows 桌面。下面的命令将构建与两种渲染模式的结果分开保存。重复检查时可换用新的输出目录。

```powershell
dotnet build tests/NativeAnimationChecks/NativeAnimationChecks.csproj --artifacts-path output/native-animation-build -p:EmbedVoiceResources=false --nologo
$animationCheck = Join-Path $PWD 'output/native-animation-build/bin/NativeAnimationChecks/debug/ICeClass.ReceiverOfflineChecks.exe'
& $animationCheck output/native-animation-default
& $animationCheck --software output/native-animation-software
```

用 `--about`、`--island-motion`、`--shout-lifecycle` 或 `--updates` 单独检查关于页、浮岛设置、喊话生命周期或更新进度。人工预览可用 `--preview`。模拟 Windows 动画关闭时运行[独立回归](AboutMotionChecks.csproj)，无需改变系统设置。

```powershell
dotnet run --project tests/NativeAnimationChecks/AboutMotionChecks.csproj -- output/native-animation-motion-off
node --test scripts/test-banban-motion.cjs scripts/test-banban-rig.cjs scripts/test-banban-voice.cjs scripts/test-island-ribbon.cjs scripts/test-reading-controls.cjs
```

## 现场排查

先核对客户端实际版本、浮岛设置和窗口可见性。在出现问题的同一 Windows 会话运行 `./scripts/diagnose-native-animation.ps1`，记录 Windows 版本、动画查询结果、图形驱动、桌面合成与远程会话状态。[只读诊断脚本](../../scripts/diagnose-native-animation.ps1)返回的系统动画开关不能代替客户端实际设置。

在两种渲染模式下观察重播后的前几秒。若计时器和场景更新正常而屏幕仍静止，核对本机显示、远程投屏和显卡驱动。自动检查不能代替学校大屏的实际显示验证。

参考原始资料：[Microsoft 对系统动效标志的定义](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-systemparametersinfow)、[Avalonia 11.2.5 的帧回调](https://github.com/AvaloniaUI/Avalonia/blob/11.2.5/src/Avalonia.Controls/TopLevel.cs)、[计时器](https://github.com/AvaloniaUI/Avalonia/blob/11.2.5/src/Avalonia.Base/Threading/DispatcherTimer.cs)、[Windows 渲染模式及既有软件回退](https://github.com/AvaloniaUI/Avalonia/blob/11.2.5/src/Windows/Avalonia.Win32/Win32PlatformOptions.cs)。
