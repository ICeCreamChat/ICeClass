# GitHub Actions 自动发布

推送 `v主版本.次版本.修订版本` 标签后，仓库的 **Publish release** 工作流会自动检查、构建并发布 GitHub Release。普通代码提交不会生成 Release。

## 发布新版本

1. 将 `Receiver/Receiver.csproj`、`Desktop/ICeClass.Desktop.csproj`、`server/version.py`、`package.json` 和 `package-lock.json` 的版本保持一致。学校服务的 `/api/bootstrap` 会返回实际运行版本。
2. 编写对应的 `docs/releases/发布记录-版本号.md`，提交源码。 旧标签沿用各自树内的原路径，无需回写历史版本。
3. 创建并推送版本标签，例如：

```powershell
git tag -a v2.4.1 -m "ICeClass 2.4.1"
git push --atomic origin main v2.4.1
```

示例版本号仅用于说明。工作流核对各处版本，并要求标签的提交已进入 `main` 历史。

## RSA 发布密钥

在仓库的 `release-signing` 环境配置 `ICECLASS_RELEASE_PUBLIC_KEY_PEM` 变量和 `ICECLASS_RELEASE_PRIVATE_KEY_PEM` 环境密钥，使用同一对至少 2048 位的 RSA PEM 密钥。公钥使用 `BEGIN PUBLIC KEY` 格式，与标签中的[班伴发布公钥](iceclass-release-public.pem)一致。发布公钥的 SPKI SHA-256 为 `71e66ac7e42396086501b4d207a3254b6f1ad6060131441884d15ddd941f8b19`。保护 `main` 和正式发布标签，由发布维护者从独立可信渠道提供公钥或指纹。换钥前先安排客户端信任迁移，再同步发布公钥和签名配置。

CI 先构建展台 ZIP 和收据 JSON，再用发布 RSA 密钥生成同名 `.sig`。教室端构建用公钥核对展台收据及 ZIP，并把收据、签名和公钥嵌入完整教室端和更新核心。发布 RSA 密钥也用于两端的 `update-plan.json`、学校下载清单和发布 ZIP 索引。私钥通过 runner 的临时文件交给打包步骤，使用后立即清理。

本机临时 RSA 联测可使用 `-RequireSignedUpdates`。将 `ICECLASS_UPDATE_PUBLIC_KEY_FILE` 和 `ICECLASS_UPDATE_PRIVATE_KEY_FILE` 指向联测用 PEM 文件，按[视频展台插件打包说明](视频展台插件.md#打包与独立验签)生成配套的 x64 ZIP、JSON 和 `.sig`。`-VideoBoothArchive` 和 `-VideoBoothManifest` 接收 ZIP 和 JSON，打包入口从 JSON 同目录读取同名签名。缺签名或验签失败将中止打包。

```powershell
./scripts/package-release.ps1 -RequireSignedUpdates -VideoBoothArchive $boothZip -VideoBoothManifest $boothJson
```

首批升级到验签版本的设备从可信渠道取得发布公钥、安装 ZIP、同版本 `archives.json` 和 `archives.sig`。将环境变量 `ICECLASS_UPDATE_PUBLIC_KEY_FILE` 指向已核验的公钥，再用可信源码中的工具检查 ZIP，成功后解压安装。

```powershell
dotnet run --project scripts/UpdateSigning -c Release -- verify-archive ICeClass-VERSION-archives.json ICeClass-VERSION-archives.sig VERSION ICeClass-VERSION-classroom-offline.zip
```

### 核验学校平台的安装包

从 2.5.46 起，学校平台提供教室端 `ICeClass-classroom-offline.zip` 和教师端 `ICeClass-teacher-offline.zip` 两份完整版。旧版下载地址也返回对应的完整版。下载所需 ZIP，再从同一学校平台的 `/api/client/download/manifest` 和 `/api/client/download/signature` 取得 `ICeClass-school-downloads.json` 与 `ICeClass-school-downloads.sig`。使用独立核验过的发布公钥，将 `VERSION` 换成期望版本。下面以教室端为例。

```powershell
dotnet run --project scripts/UpdateSigning -c Release -- verify-school-archive ICeClass-school-downloads.json ICeClass-school-downloads.sig VERSION ICeClass-classroom-offline.zip
```

校验通过后用 `Expand-Archive` 解压到空目录，保留 `Resources`。教室端打开 `ICeClass.exe`，教师端打开 `ICeClass.Desktop.exe`。

学校下载清单签名覆盖 ZIP 内所有文件的路径、大小和 SHA256。每台学校服务重新压缩时可以使用本机的压缩库，文件内容必须和签名清单一致。GitHub 发布清单校验附件 ZIP 的完整字节。

## Windows Authenticode

默认发布使用项目 RSA 签名，Windows EXE 可以在没有 Authenticode 证书的情况下出包。首次运行下载的程序时，Windows 可能显示“未知发布者”或 SmartScreen 提示，受学校安全策略管理的设备也可能拦截。发布说明应注明该版本的签名情况，首次安装按上节从可信渠道核对公钥与安装包。

需要 Windows 认可的发布者身份时，在 GitHub **仓库级**设置 `ICECLASS_RELEASE_AUTHENTICODE=true`。工作流在展台收据通过验证、两端构建完毕后，给完整教室端、精简教室端更新核心和教师端 EXE 签名。打包入口使用 Windows SDK 10.0.26100.0 的 x64 SignTool，以 SHA256 签名并请求 SHA256 的 RFC 3161 时间戳。三份程序验签成功后才复制交付文件、计算清单摘要、生成 MSDelta 和压缩。发布前从成品中取出三份程序，检查 Windows 信任链、RFC 3161 时间戳和发布者，并核对安装包及两端更新载荷的程序摘要。

启用后，在 GitHub 的 `release-signing` 环境中设置 `ICECLASS_AUTHENTICODE_PUBLISHER`。值是维护者核准的代码签名证书 Subject 全称，格式和大小写应与可信程序上 `(Get-AuthenticodeSignature -LiteralPath $exe).SignerCertificate.Subject` 一致。配置缺失或签名、时间戳及成品验签任一步失败，工作流即停止。

### GitHub 托管 runner

启用 Authenticode 后，默认使用 `windows-2022`，通过 GitHub OIDC 登录 Azure Artifact Signing。创建通过身份验证的 Public Trust 证书配置文件，并把 `Artifact Signing Certificate Profile Signer` 角色授予发布使用的 Entra 应用，仅限该证书配置文件。应用的联合凭据使用 GitHub OIDC 签发方 `https://token.actions.githubusercontent.com`、受众 `api://AzureADTokenExchange` 和主题 `repo:OWNER/REPO:environment:release-signing`。用 GitHub 环境的分支、标签和审批规则限制发布权限。

| `release-signing` 环境变量 | 值 |
| --- | --- |
| `ICECLASS_AUTHENTICODE_AZURE_CLIENT_ID` | Entra 应用客户端 ID |
| `ICECLASS_AUTHENTICODE_AZURE_TENANT_ID` | Entra 租户 ID |
| `ICECLASS_AUTHENTICODE_ENDPOINT` | 账户所在区域的 HTTPS 终结点，例如 `https://eus.codesigning.azure.net` |
| `ICECLASS_AUTHENTICODE_ACCOUNT` | Artifact Signing 账户名 |
| `ICECLASS_AUTHENTICODE_PROFILE` | Public Trust 证书配置文件名 |

此模式使用锁定版本和 SHA256 的 Microsoft Artifact Signing 客户端，以及 Microsoft 的 RFC 3161 时间戳服务。Authenticode 私钥由签名服务托管。Public Trust 有组织和个人的地区资格要求，按 [Microsoft 的身份验证说明](https://learn.microsoft.com/azure/artifact-signing/quickstart) 核对。

### Windows 证书存储

使用硬件令牌或其他厂商签名服务时，可让其签名证书和关联的私钥提供程序在运行账号的 `CurrentUser\My` 可用。GitHub Actions 使用只向受保护发布工作流开放、带 `iceclass-release-signing-windows` 标签的专用 x64 Windows runner，并在**仓库级**设置变量 `ICECLASS_RELEASE_CERTIFICATE_STORE=true`。runner 需装有 Windows SDK 10.0.26100.0，并能以运行账号非交互调用签名提供程序。在 `release-signing` 环境设置 `ICECLASS_AUTHENTICODE_THUMBPRINT` 和 `ICECLASS_AUTHENTICODE_TIMESTAMP_URL`，分别指向 40 位证书指纹和厂商的 HTTPS RFC 3161 地址。指纹只用于选择证书。

本机要签 Authenticode 时，设置相同的发布者、指纹和时间戳地址环境变量，再传入两个签名开关。

```powershell
./scripts/package-release.ps1 -RequireSignedUpdates -RequireAuthenticode -VideoBoothArchive $boothZip -VideoBoothManifest $boothJson
python scripts/verify-release.py --directory dist/release --version VERSION --require-signatures --require-authenticode
```

## 工作流做什么

- 使用 Windows runner，按源码的 `global.json` 安装 .NET SDK，并安装 Python 3.12 和 Node.js 22。
- 2.5.0 起先准备并校验离线唤醒、SenseVoice、MeloTTS、VAD 和说话人模型。模型按固定上游版本和 SHA256 恢复。完整教室包内置语音资源，旧版轻量安装可在安装后补齐。
- 运行自动发布、Ruff、ESLint、TypeScript、旧 Cloudflare、教室端核心和 Windows 教师端检查。浏览器检查覆盖教师工作台、早读、白板及手机收答。微信小程序另用本地演示库验证学校接口。
- Windows 检查实际的目录联接、硬链接和停止任务行为，启动工坊测试子进程核对进程树退出，并运行原生数学批阅的窗口权限、取消和结果回传测试。
- Ubuntu 24.04 用 Python 3.12 和 Node.js 22 运行完整的学校服务测试，并使用临时数据和模拟的系统服务覆盖首次安装、已有安装保护、升级隔离、开放前回退以及开放后保留写入。Windows 和 Ubuntu 检查都通过后才进入发布任务，缺少显式调用的测试文件会使作业失败。
- 自 2.5.46 起只发布教室端和教师端各自的完整离线包，以及 Windows 合集和学校服务端，共四个 ZIP，并附 ZIP 索引及对应签名。
- 用构建内置的同一公钥校验发布 ZIP 索引、学校下载清单和两端的更新清单签名。重新生成学校下载 ZIP 并核对内容，在隔离进程中启动服务并检查公开下载的清单和签名。
- 生成版本化的 Ubuntu 更新脚本和 SHA256 校验文件。
- 先创建草稿并上传对应版本的所有附件，再核对 GitHub 返回的文件大小与 SHA256，全部正确后才公开发布。失败时保留草稿，可重跑恢复。

已有公开 Release 和手工草稿不会被覆盖；需要更正已发布的程序时使用新的版本标签。补发较旧版本不会把较新版本的 Latest 标记降回旧版。

原生窗口、早读 WebView2 全屏、真实麦克风、教室触控与实体大屏仍按本地和现场验收流程验证，不能用云端构建通过替代。

## 补发已有标签

补发支持 RSA 发布签名的标签时，在 GitHub 仓库打开 **Actions → Publish release → Run workflow**，工作流分支选择 `main`，`tag` 填写已有标签。启用 Authenticode 时，标签也需支持相应的 Windows 签名流程。

工作流工具与待发布源码分别检出，始终构建标签对应的源码。手动构建会恢复与标签清单 SHA256 相符的声纹模型，再交由该标签的构建脚本校验。

## 权限与线上部署

构建任务具备仓库读取权限和 OIDC 令牌请求权限。发布任务通过 GitHub 自带的 `GITHUB_TOKEN` 获取 `contents: write`。使用的官方 Actions 固定到具体提交。

GitHub Release 提供版本记录和安装附件。学校平台、正式下载和客户端自动更新源仍由管理员部署；本工作流不连接学校服务器。教室端从学校服务器检查更新，不从 GitHub Releases 直接升级。
