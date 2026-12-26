# ICeClass 班伴

面向教室大屏、教师、学生和学校管理员的班级伴学与管理平台。早读、课表浮岛、通知、作业登记、班班助手、视频展台和纸卡答题在同一套系统中协作，教室端保留离线展示与早读能力。

[学校平台](https://iceclass.icecreamchat.top/) · [下载教室端完整版](https://iceclass.icecreamchat.top/api/client/download/classroom-offline) · [下载教师端完整版](https://iceclass.icecreamchat.top/api/client/download/teacher-offline) · [GitHub Releases](https://github.com/ICeCreamChat/ICeClass/releases/latest)

由 ICeCreamChat 维护。项目采用[非商业学习参考许可](LICENSE)，运行、部署、修改和再分发等使用须另行取得书面授权。

[第一次安装](#安装与首次使用) · [本地演示](#本地体验) · [开发与检查](#代码与开发) · [按任务查文档](#文档导航) · [发布记录](docs/releases/)

## 当前版本

| 组件 | 源码版本 | 技术 |
| --- | --- | --- |
| Windows 教室端 | 2.5.50 | .NET 8 / Avalonia / WebView2 |
| Windows 教师端 | 2.5.50 | .NET 8 / Avalonia / WebView2 |
| 学校服务 | 2.5.50 | Python / aiohttp / SQLite / WebSocket |
| 视频展台插件 | 1.3.0 | .NET 8 / Windows Forms / WebView2 |

本仓库包含教室端创意工坊中的视频展台和纸卡答题。源码、Release 附件和学校服务器分别更新，公开下载入口以实际发布内容为准。

升级前请先阅读 [2.5.50 变更与升级顺序](docs/releases/发布记录-2.5.50.md)，在学校服务和客户端都升级后再改班或重绑。

## 三端分工

| 入口 | 主要用途 | 运行环境 |
| --- | --- | --- |
| 网页工作台 | 教师与管理员维护班级、课表、通知、作业和权限 | 现代浏览器 |
| Windows 教师端 | 工作台，加桌面来音提醒、本机转文字和自动更新 | Windows 10/11 x64、WebView2 |
| Windows 教室端 | 教室绑定、离线早读、课表浮岛、留言、作业登记、班班和创意工坊 | Windows 10/11 x64、WebView2 |

Windows x64 完整包自带 .NET、固定版 WebView2 和各端所需语音资源。解压到本机固定文件夹，保留 EXE 旁的 `Resources/`，不需要运行脚本。已有旧版请先从托盘退出。教师与管理员使用学校账号登录，教室电脑使用独立设备绑定。

## 安装与首次使用

**教室端**：打开完整包的 `ICeClass.exe`，填写平台地址及学校提供的绑定码，读取并选择班级后绑定。在本机确认声音、麦克风与课表。换校时直接在“教室设置”用新学校的绑定码绑定，成功后本机切换到新学校，无需先解绑。升班或管理员改绑后按平台信息同步。

**教师端**：打开完整包的 `ICeClass.Desktop.exe`，使用学校账号登录。操作范围与网页权限一致，本机选项与语音资源在“桌面设置”管理。

两端关闭窗口后收起到托盘，托盘“退出”才结束程序。正常升级保留原有绑定、登录资料和设置。详见[完整操作流程](docs/完整操作流程.md)和[Windows 教师端](docs/Windows教师端.md)。

**重置与卸载**　在“教室设置”或“桌面设置”里进入“本机维护 → 重置与卸载”。自动检测后，核对所选客户端和资料，再确认操作。换校或重新登录可选“其他操作 → 重置，保留程序”。交还电脑可选“彻底卸载”。请先同步或备份未上传记录。详见[范围和操作步骤](docs/客户端更新说明.md#重置与卸载)。

## 视频展台与 AI 点评

视频展台是独立运行的 Windows 插件，支持电脑、USB 与手机摄像头。在教室端“创意工坊”选择“视频展台”，随包展台会自动准备、启用并居中打开，不用再选大小。需要指定位置时，可从班班圆环框选。停止、禁用和卸载位于“教室设置 → 视频展台管理”。

老师用手机或高拍仪把作业展示到白板。使用手机时，微信或系统相机扫码，在白板核对四位数字，点「允许本次控制」。先在手机上对准作业，点「开始展示」才上屏。无需安装、登录或输入核对码。

~~~mermaid
flowchart LR
    A[对准作业] --> B[AI 点评]
    A -->|只讲一道题| C[长按并框选作答]
    C --> B
    B --> D[白板定格并显示点评]
    D --> E[继续展示]
    E --> A
~~~

- 对准作业直接点「AI 点评」，不用选学科或先定格。算式、短句、习作、多题或混合内容都优先点评能核实的部分。可按麦克风补充「班班，只给提示」等教学要求，再点点评会自动结束收音。
- 定格后手机可继续取景，白板保留原作业。两端点「收起」可隐藏整段点评及结论。老师对准下一份作业再点「继续展示」，白板收到新画面后才切换。
- 读取 PPT 与在手机查看题图分开授权。有权限时优先关联定格时的放映页，课件改变时由老师确认。缺原题才需补题，无关课件不作为判分依据。
- 从更多菜单主动「加入对比」，最多暂存三份同题作业。请先遮住姓名，框选时只保留框内。换题后这些样本留在本机内存，仅点「对比点评」时随本份作业发送，点「清空对比」、换来源、停止或超时会清空。
- 展示、定格和本地框选不调用模型。点评使用该班唯一有效班主任选择的视觉模型连接。首次受理计一次设备月度次数，同次框选课件续评不重复计次，主动对比会新开一轮。
- 打开插件不会自动开启摄像头。电脑与 USB 摄像头可离线展示，手机连接依赖学校服务与网络。插件不接收模型密钥或设备令牌。实际摄像头、手机、放映取图与模型效果需在课堂设备上验收。

安装、额度、卸载保留资料、构建和验证见[视频展台插件](docs/视频展台插件.md)，工程见[plugins/VideoBooth](plugins/VideoBooth/README.md)。

## 纸卡答题与学生课堂分析

Windows 教室端支持在 PPT 放映时用班班收答。单击屏幕边缘的班班，在圆环中点“开始课堂”。老师按课件选题型，学生举卡作答。开始收答时，班班上方即显示取景框。封存会关闭镜头，同一部手机可沿用连接收下一题。手机和白板各自联网时可通过展台中转取景。收答时点“待收”查缺号，也可切到“全班”核对所有卡号。点“结束收答”看匿名分布。单选和判断显示各项人数，多选显示学生实际选出的组合及人数。超过四组时，点图表可翻页查看。

单选和判断各收一轮。多选只在选中项举 A，改为不选可举 B。三种题型整题没举卡都在封存时记弃权。使用教室相机时，切到下一项会自动继续采集。收起班班会暂停，再次展开可从原项继续。教师可在工作台课前组题、课后查看学生作答。

班主任在账号发放表内可直接打印个人纸卡。上沿有学生编号、六位密码和登录二维码，学生扫码可查看本人课堂分析、改密和补印。教师可在“我的题库”粘贴截图，由班班提取图文题并建议答案和知识点，核对后组题发布。课后在课堂报告中按本节知识点查看答错的学生及题号。打印、备课与上课步骤见[纸卡答题](docs/纸卡答题.md)。

## 早读陪伴与统计

教室端内置兔拔萝卜、诗词镌刻、粒子浮雕、火箭升空四种模式。断网可运行，统计先保存在本机，联网后补传。

开始早读后全屏展示，Esc 或白板空白处长按 2 秒退出全屏；返回教室首页才结束采音。学校设置比赛时段与声量门槛，班级按有效发声秒数累计，同班多设备不重复累计同一秒。支持使用情况、排名与 CSV 导出。

声量表示相对出声强度，早读检测不上传原始麦克风音频。详见[早读使用说明](docs/早读使用说明.md)。

## 课表浮岛与批量设置

教师端与网页维护周课表、作息、单双周、临时调课、值班、提醒与自动化，支持 Excel 导入导出；教室端同步后离线显示和运行。

批量设置可以勾选内容同步，或明确选择整套复制。未勾选内容保留各班设置，应用前可预览，版本冲突时重新核对。浮岛提供日期、倒数日、课表、轮播及课前、上下课提醒，并承载班级通知。

详见[课表与自动化](docs/教室岛课表与自动化.md)和[顶部浮岛](docs/教室岛课表与自动化.md#顶部悬浮岛)。

## 通知、来音与教室控制

- 网页和 Windows 教师端可发送普通、重要、紧急三档文字通知，普通文字静音；教师原声仅支持重要和紧急。微信小程序发送静音文字通知。平台保留发送记录与人工知晓回执。
- 学生可向教师发送语音留言；教师端提示新来音，由教师主动收听或在本机转文字。
- 管理员在授权范围内查看设备在线状态、版本与音量，远程调节音量或打开早读；离线音量设置在重连后应用。
- 作业登记支持已交、未交、无作业状态、历史补交、名单快照与 CSV 导出。见[作业统计](docs/作业统计.md)。
- 创意计划收集班级意见和作品，按原有权限与附件保留规则管理。见[创意计划](docs/千人创意计划.md)。

## 班班助手与桌宠

班班复用学校或个人模型连接，在授权范围内查询与维护班级事务；修改等操作通过确认卡及实际处理结果反馈。教室端支持唤醒、对话、语音播报和受控电脑查看，使用本班有效班主任的连接。

超级管理员可设置教师和设备的默认及单独月度次数上限，按北京时间每月切换。晚自习管理复用浮岛课表和既有模型连接，本地筛选后限量复核，默认关闭，启用前完成告知授权。

详见[班班智能交互](docs/班班操作与电脑控制.md)、[功能接入](docs/班班功能接入.md)、[桌宠与响应速度](docs/班班桌宠与响应速度.md)和[晚自习管理](docs/晚自习管理.md)。

## 完整包与语音资源

从 2.5.46 起，教室端和教师端各只提供一个完整版，旧下载链接也返回完整版。此前安装的轻量版仍可在课间补齐语音资源。文字通知、教师原声和来音播放可先使用；语音播报、唤醒和识别按各自资源状态就绪。

教室端从“教室设置 → 更新与测试 → 下载语音资源”，教师端从“桌面设置 → 语音资源”补齐当前客户端所需内容。支持暂停、继续、断点续传和校验复用，课堂活动优先。

集中拷贝可使用[完整语音资源教室包](https://iceclass.icecreamchat.top/api/client/download/classroom-offline)或[教师包](https://iceclass.icecreamchat.top/api/client/download/teacher-offline)。首次绑定、登录、学校同步及在线 AI 仍需联网。

## 后续更新

两端支持文件级增量更新，复用未变化文件，有适用且更小的差分补丁时优先使用。自动下载避开课堂活动，校验后在下次真正启动时安装；“立即更新”会退出旧程序并打开新版。

更新保留绑定、设置和本机数据，安装前校验大小与 SHA256，并提供失败恢复。旧版更新问题及维护方法见[客户端更新说明](docs/客户端更新说明.md)。

## 本地体验

**Windows 三端联调**　安装 Python 3.12、.NET 8 SDK 和 WebView2 后，双击 [start-review.bat](start-review.bat)。教室端和教师端会使用独立的演示资料。网页工作台地址为 `http://127.0.0.1:8838/`。停止服务、模拟断网和逐端启动见[联调指南](docs/验收指南.md#本地演示)。

运行 `.\start-preview.bat` 启动仅监听本机的演示服务，默认端口为 8837。新演示库带有虚构的名单、作业、早读、课表、纸卡报告、创意评审、通知和自习记录。后续启动补充当天样例并保留已有演示数据。

| 演示角色 | 用户名 | 密码 |
| --- | --- | --- |
| 超级管理员 | `ICe` | `LocalDemo2026` |
| 教师 | `teacher1` | `LocalTeacher2026` |
| 学生（高一（1）班 01 号卡） | `2610101` | `260001` |

两套演示服务都使用表中的虚构账号，数据各自独立。请勿输入正式学校的账号和绑定码。

## 代码与开发

先读[业务术语](CONTEXT.md)了解权限、绑定、纸卡与报告的含义。下图以纸卡为例，展示哪些状态由白板保存、哪些数据由学校服务分发。

~~~mermaid
flowchart LR
    P[手机扫码] -->|提交作答| S[学校服务]
    S -->|转发指令| W[教室白板]
    W -->|先保存再计数| J[本地课堂记录]
    J -->|确认与断网补传| S
    S -->|确认结果| P
    S -->|按学校和班级保存| DB[(SQLite)]
    S -->|按授权查班级报告| T[网页与 Windows 教师端]
    S -->|仅本人报告| U[学生]
~~~

沿着一次作答排查时，从[课堂控制](web_controller/card-quiz/classroom.js)进入[本机存储](Receiver/CardQuizStore.cs)，再看[同步服务](Receiver/CardQuizService.cs)与[学校端会话](server/card_quiz_sessions.py)。切班或重绑后要核对设备、绑定版本和班级。统计差异先看[封存规则](docs/纸卡答题.md#保存断线与恢复)和[教师报告](docs/纸卡答题.md#教师报告)。

| 路径 | 职责 |
| --- | --- |
| `server/` | 完整学校服务、身份、业务、AI 与后台维护 |
| `web_controller/` | 原生 JavaScript / CSS 教师工作台、教室嵌入页和早读 |
| [微信教师端](miniprogram/teacher/) | 小程序页面、扫码与课堂控制 |
| `Receiver/` | Windows 教室端与原生控件 |
| `Desktop/`、`Shared/` | Windows 教师端与共享更新、资源逻辑 |
| `plugins/VideoBooth/` | 独立视频展台工程、页面、传输内核及原生检查 |
| `cloud/migrations/` | 数据库结构 |
| `scripts/`、`tests/` | 构建、打包、部署和检查入口 |
| `workflows/` | 视频展台与数学点评的交互、身份和生命周期约定 |

Windows 教室端、教师端和视频展台使用根目录 global.json 锁定的 .NET 8 SDK。完整学校平台运行 server/，cloud/src/ 是旧通知服务参考实现。服务端要求 Python 3.10+，语音准备脚本要求 Python 3.11+；GitHub 构建使用 Python 3.12 与 Node.js 22，运行 ESLint 需要 Node.js 22.13 或兼容版本。

按主题拆分提交。修改业务约束时同步更新对应指南和回归用例。运行检查前先安装开发依赖。

~~~powershell
python -m pip install -r server/requirements.txt
python -m pip install -r server/requirements-dev.txt
python -m ruff check server scripts tests
python scripts/check_docs.py
python -m unittest discover -s server -p "test_*.py"
python -m unittest discover -s tests -p "test_*.py"

npm ci
npm run lint
npm run typecheck
npm test

dotnet run --project tests/ReceiverOfflineChecks/ReceiverOfflineChecks.csproj -c Release -p:EmbedVoiceResources=false
./scripts/test-windows.ps1
~~~

[Windows 检查脚本](scripts/test-windows.ps1)编译所有 .NET 测试工程，执行纸卡存储、后台同步、教师端、更新回退和班班取景框离屏测试。非系统 SDK 可用 `-DotNet` 指定 dotnet.exe 的绝对路径。实际摄像头、麦克风和交互窗口按[验收指南](docs/验收指南.md)另测。

视频展台与宿主的聚焦回归：

~~~powershell
dotnet run --project tests/WorkshopChecks -c Release
dotnet run --project tests/MathReviewChecks -c Release
dotnet run --project tests/ReceiverOfflineChecks/ReceiverOfflineChecks.csproj -c Release -p:EmbedVoiceResources=false -- --workshop-checks
dotnet run --project tests/ReceiverOfflineChecks/ReceiverOfflineChecks.csproj -c Release -p:EmbedVoiceResources=false -- --math-dialog-checks
node --test scripts/test-workshop-ui.cjs scripts/test-video-booth-workbench.cjs scripts/test-video-booth-phone.cjs scripts/test-video-booth-detail.cjs
~~~

纸卡答题与学生账号的聚焦回归：

~~~powershell
node --test scripts/test-card-quiz-model.cjs scripts/test-card-quiz-scanner.cjs scripts/test-card-quiz-journal.cjs
node --test scripts/test-card-quiz-classroom.cjs scripts/test-card-quiz-phone.cjs scripts/test-card-quiz-admin.cjs
node --test scripts/test-card-quiz-video.cjs
node --test scripts/test-card-quiz-recognition.cjs scripts/test-card-quiz-session-knowledge.cjs
node --test scripts/test-student-accounts-ui.cjs scripts/test-student-accounts.cjs
dotnet run --project tests/CardQuizChecks -c Release
dotnet run --project tests/CardQuizServiceChecks -c Release
dotnet run --project tests/ReceiverOfflineChecks/ReceiverOfflineChecks.csproj -c Release -p:EmbedVoiceResources=false -- --card-quiz-wheel-checks output/card-quiz-wheel-checks
~~~

网页界面回归通过 `npm ci` 安装 Playwright，Windows 还需 Microsoft Edge。插件构建、摄像头授权和共享 WebView2 的检查见[插件工程说明](plugins/VideoBooth/README.md)。合成图片、模拟设备和模型契约检查不能代替真实硬件与模型效果验收；完整检查选择见[验收指南](docs/验收指南.md)。

## 构建与打包

在 Windows 仓库根目录运行。视频展台的打包与包校验脚本使用 PowerShell 7+：

~~~powershell
.\build.bat
.\build-desktop.bat
.\package-release.bat
~~~

| 产物 | 内容 |
| --- | --- |
| `dist/receiver/` | 教室端自包含更新核心，不单独分发；使用 classroom-offline 完整包 |
| `dist/desktop/` | 教师端程序；单独构建的完整包在 `dist/desktop-delivery*/` |
| `dist/release/` | 客户端、Windows 完整交付与服务端 ZIP |

构建校验语音资源，模型二进制不进入 Git。打包默认重新构建两端，复用已验收产物时使用 `scripts/package-release.ps1 -SkipBuild`。单独运行 `scripts/package-video-booth-plugin.ps1` 可构建并签发自包含的 x64 和 x86 展台三件套。展台 ZIP 使用教室端提供的 WebView2。服务器包里的两端 EXE 均通过清单指向各自的 SHA-256 载荷，Windows 完整交付包内两端各自携带所需组件，可以单独复制。

完整包首次打开自动准备网页组件。教室端和受管展台共用该用户的固定运行时。首次绑定、登录、学校同步和在线 AI 仍需联网。构建时用 `-WebView2Cab` 可指定 `scripts/classroom-webview2.json` 锁定的微软 x64 CAB 的本地副本。

GitHub Actions 的 **Publish release** 在推送 v* 标签或手动运行时检查、构建和发布；普通分支推送只更新源码。发布步骤见[GitHub 自动发布](docs/GitHub自动发布.md)。

## 部署与维护

学校服务推荐 Ubuntu Server 24.04 LTS、专用域名与 HTTPS。首次部署按[完整操作流程](docs/完整操作流程.md)设置管理员、班级、教师与绑定码，再在一间教室验证后推广。

现有服务使用配套服务器 ZIP 和 scripts/update-ubuntu.sh 更新。默认程序位于 /opt/iceclass/app，数据位于 /var/lib/iceclass，备份位于 /var/backups/iceclass，环境文件为 /etc/iceclass.env，服务为 iceclass.service。

备份同时覆盖数据库与实际媒体目录，保留更新恢复所需资料。凭据、API Key、环境文件、真实数据库、学生图片、个人浏览器资料和构建产物不提交到 Git。

## 文档导航

按使用场景查阅。当前操作和约束维护在下列专题，历史变更见[版本归档](docs/releases/)。素材来源和许可保留在相应工程中。

| 主题 | 文档 |
| --- | --- |
| 安装与验收 | [完整操作流程](docs/完整操作流程.md)、[三端本地演示](docs/验收指南.md#本地演示)、[验收指南](docs/验收指南.md#推荐验收顺序) |
| 微信教师端 | [小程序导入与上线](docs/微信教师端.md) |
| 视频展台 | [安装与维护](docs/视频展台插件.md)、[插件工程](plugins/VideoBooth/README.md)、[插件流程](workflows/video-booth-plugin.md)、[点评流程](workflows/math-classroom-review.md) |
| 纸卡答题 | [纸卡打印、课堂收答和学生报告](docs/纸卡答题.md) |
| 客户端与发布 | [教师端](docs/Windows教师端.md)、[客户端更新](docs/客户端更新说明.md)、[自动发布](docs/GitHub自动发布.md) |
| 教学与班级 | [权限](docs/用户权限与管理.md)、[早读](docs/早读使用说明.md)、[作业](docs/作业统计.md)、[课表](docs/教室岛课表与自动化.md)、[值班](docs/教室岛课表与自动化.md#午间与晚自习值班)、[晚自习](docs/晚自习管理.md) |
| 班班 | [查询与电脑控制](docs/班班操作与电脑控制.md)、[桌宠与动作](docs/班班桌宠与响应速度.md)、[语音助手](docs/班班语音助手.md)、[功能接入](docs/班班功能接入.md) |
| 反馈与维护 | [创意计划](docs/千人创意计划.md)、[反馈邮件](docs/Windows教师端.md#教师反馈邮件配置)、[致谢名单](docs/完整操作流程.md#致谢名单维护) |
| 界面与动效 | [教室端设计](DESIGN.md)、[原生窗口](docs/教室端液态玻璃.md)、[教师端设计](docs/teacher-liquid-glass/DESIGN.md)、[原生动画检查](tests/NativeAnimationChecks/README.md) |

## 许可与第三方来源

项目自身代码和文档采用[非商业学习参考许可](LICENSE)。第三方组件、模型、字体、图标与数据遵循各自许可，见[第三方说明](docs/licenses/THIRD_PARTY_NOTICES.md)；视频展台的有限移植来源及随附组件见[NOTICE](plugins/VideoBooth/NOTICE.md)。
