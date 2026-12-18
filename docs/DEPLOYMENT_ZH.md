# ICeClass · 班伴部署手册

学校平台的安装、升级及备份恢复见[完整操作流程](完整操作流程.md)。班级早读配置见[早读使用说明](早读使用说明.md)，本机演示和检查见[验收指南](验收指南.md)。

## 旧通知服务的数据库标识

[scripts/deploy-cloud.ps1](../scripts/deploy-cloud.ps1) 仅用于旧版 Cloudflare 通知服务。如果已创建 D1 数据库但脚本未能读取标识，先核对当前账号。在项目根目录运行 `npx wrangler d1 list --json`，找到本次创建的 `iceclass` 数据库。核对创建结果与列表中的 UUID，确认无误后用该值替换本地 `wrangler.toml` 中的 `REPLACE_WITH_D1_DATABASE_ID`。已有标识时不要覆盖，无法确定归属时不要重复创建或执行远端迁移。

完整学校服务由 [server/app.py](../server/app.py) 启动，使用独立的 SQLite 数据库，部署时无需配置 D1。
