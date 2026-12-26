#!/usr/bin/env bash
set -Eeuo pipefail

DOMAIN="${1:-}"
PACKAGE_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APP_ROOT="/opt/iceclass"
APP_DIR="$APP_ROOT/app"
VENV_DIR="$APP_ROOT/venv"
DATA_DIR="/var/lib/iceclass"
BACKUP_DIR="/var/backups/iceclass"

fail() {
  echo "错误：$*" >&2
  exit 1
}

require_new_install() {
  local path
  for path in "$APP_DIR" "$VENV_DIR" "$DATA_DIR" "$BACKUP_DIR" /etc/iceclass.env \
    /etc/systemd/system/iceclass.service /etc/systemd/system/iceclass.service.d \
    /etc/systemd/system/iceclass-backup.service /etc/systemd/system/iceclass-backup.timer \
    /etc/nginx/sites-available/iceclass; do
    if [[ -e "$path" || -L "$path" ]]; then
      fail "检测到现有安装或数据（$path）。升级已有服务请使用 scripts/update-ubuntu.sh。"
    fi
  done
  if systemctl is-active --quiet iceclass.service; then
    fail "检测到正在运行的服务。升级请使用 scripts/update-ubuntu.sh。"
  fi
}

read_bootstrap_token() {
  if [[ -t 0 ]]; then
    IFS= read -rs -p '请输入初始化密钥（输入时不显示）：' BOOTSTRAP_TOKEN || fail "未读取到初始化密钥。"
    printf '\n' >&2
  else
    IFS= read -r BOOTSTRAP_TOKEN || fail "未从标准输入读取到初始化密钥。"
    BOOTSTRAP_TOKEN=${BOOTSTRAP_TOKEN%$'\r'}
  fi
  [[ "$BOOTSTRAP_TOKEN" =~ ^[A-Za-z0-9_-]{32,}$ ]] || fail "初始化密钥须至少 32 位，仅使用字母、数字、短横线和下划线。"
}

[[ $EUID -eq 0 ]] || fail "请使用 root 账号运行安装程序。"
[[ $# -eq 1 ]] || fail "用法：sudo bash server/install-ubuntu.sh 域名。初始化密钥从标准输入读取。"
[[ "$DOMAIN" =~ ^([A-Za-z0-9-]+\.)+[A-Za-z]{2,}$ ]] || fail "域名格式不正确：$DOMAIN"
exec 9>/run/lock/iceclass-update.lock
flock -n 9 || fail "另一项班伴安装或升级正在运行。"
require_new_install
[[ -f "$PACKAGE_ROOT/server/app.py" ]] || fail "安装包缺少 server/app.py。"
[[ -f "$PACKAGE_ROOT/server/database_backup.py" ]] || fail "安装包缺少数据库备份工具。"
[[ -f "$PACKAGE_ROOT/web_controller/index.html" ]] || fail "安装包缺少教师网页。"
[[ -f "$PACKAGE_ROOT/cloud/migrations/0001_initial.sql" ]] || fail "安装包缺少数据库结构。"
[[ -f "$PACKAGE_ROOT/receiver_release/manifest.json" ]] || fail "安装包缺少教室端更新信息。"
[[ -f "$PACKAGE_ROOT/scripts/create-client-archives.py" && -f "$PACKAGE_ROOT/receiver_release/update-plan.json" &&
   -d "$PACKAGE_ROOT/receiver_release/payloads" ]] || fail "请使用完整的学校服务发布包。"

if [[ ! -r /etc/os-release ]]; then
  fail "无法识别服务器系统。请重装为 Ubuntu Server 24.04 LTS。"
fi
. /etc/os-release
if [[ "${ID:-}" != "ubuntu" ]] || [[ "${VERSION_ID:-}" != "24.04" ]]; then
  fail "当前系统是 ${PRETTY_NAME:-未知系统}。本一键脚本要求 Ubuntu Server 24.04 LTS。"
fi
read_bootstrap_token

export DEBIAN_FRONTEND=noninteractive
echo "[1/8] 安装系统组件..."
apt-get update
apt-get install -y --no-install-recommends python3 python3-venv nginx certbot python3-certbot-nginx curl sqlite3 ca-certificates

echo "[2/8] 创建独立运行账号和目录..."
if ! id iceclass >/dev/null 2>&1; then
  useradd --system --home-dir "$APP_ROOT" --shell /usr/sbin/nologin iceclass
fi
install -d -m 0755 "$APP_ROOT"
[[ -d "$APP_ROOT" && "$(realpath -e "$APP_ROOT")" == "$APP_ROOT" ]] || fail "应用目录路径无效。"

echo "[3/8] 安装 ICeClass · 班伴..."
STAGING_DIR=$(mktemp -d "$APP_ROOT/app.new.XXXXXX")
install -d -m 0755 "$STAGING_DIR/server" "$STAGING_DIR/web_controller" "$STAGING_DIR/cloud/migrations" "$STAGING_DIR/receiver_release"
for module in "$PACKAGE_ROOT"/server/*.py; do
    case "${module##*/}" in
        test_*|preview.py) continue ;;
    esac
    install -m 0644 "$module" "$STAGING_DIR/server/"
done
install -m 0644 "$PACKAGE_ROOT/server/requirements.txt" "$STAGING_DIR/server/requirements.txt"
cp -R "$PACKAGE_ROOT/web_controller/." "$STAGING_DIR/web_controller/"
chmod -R a+rX "$STAGING_DIR/web_controller"
if [[ -f "$STAGING_DIR/server/videobooth_connect.py" ]]; then
    booth_site=plugins/VideoBooth/Site
    install -d -m 0755 "$STAGING_DIR/$booth_site"
    for asset in phone.html phone.js phone-camera.js phone-tools.css shared.js orientation.js preparation-client.js \
        booth-media.js process-recorder.js lesson-audio.js lesson-audio-worklet.js styles.css control-focus.css; do
        install -m 0644 "$PACKAGE_ROOT/$booth_site/$asset" "$STAGING_DIR/$booth_site/"
    done
fi
install -m 0644 "$PACKAGE_ROOT"/cloud/migrations/*.sql "$STAGING_DIR/cloud/migrations/"
cp -R "$PACKAGE_ROOT/receiver_release/." "$STAGING_DIR/receiver_release/"
chmod -R a+rX "$STAGING_DIR/receiver_release"
if [[ -d "$PACKAGE_ROOT/docs/纸卡" ]]; then
    install -d -m 0755 "$STAGING_DIR/docs/纸卡"
    install -m 0644 "$PACKAGE_ROOT/docs/纸卡/"*.pdf "$STAGING_DIR/docs/纸卡/"
fi
if [[ -e "$PACKAGE_ROOT/desktop_release" || -L "$PACKAGE_ROOT/desktop_release" ]]; then
    [[ -d "$PACKAGE_ROOT/desktop_release" && ! -L "$PACKAGE_ROOT/desktop_release" &&
       -f "$PACKAGE_ROOT/desktop_release/manifest.json" ]] || fail "安装包缺少有效的教师端更新信息。"
    install -d -m 0755 "$STAGING_DIR/desktop_release"
    cp -R "$PACKAGE_ROOT/desktop_release/." "$STAGING_DIR/desktop_release/"
    chmod -R a+rX "$STAGING_DIR/desktop_release"
fi
install -d -m 0755 "$STAGING_DIR/scripts"
install -m 0644 "$PACKAGE_ROOT/scripts/create-client-archives.py" "$STAGING_DIR/scripts/"
python3 "$STAGING_DIR/scripts/create-client-archives.py" "$STAGING_DIR" "$STAGING_DIR/client-downloads"
chmod -R a+rX "$STAGING_DIR/client-downloads"
chown -R root:root "$STAGING_DIR"
chmod 0755 "$STAGING_DIR"

NEW_VENV=$(mktemp -d "$APP_ROOT/venv-install-XXXXXX")
umask 022
python3 -m venv "$NEW_VENV"
"$NEW_VENV/bin/python" -m pip install --disable-pip-version-check --index-url https://mirrors.cloud.tencent.com/pypi/simple -r "$STAGING_DIR/server/requirements.txt"
"$NEW_VENV/bin/python" -m pip check
chmod 0755 "$NEW_VENV"

[[ "$(realpath -m "$BACKUP_DIR/latest/daily")" == "$BACKUP_DIR/latest/daily" ]] || fail "备份目录路径无效。"
install -d -o iceclass -g iceclass -m 0700 "$DATA_DIR"
install -d -o root -g root -m 0700 "$BACKUP_DIR" "$BACKUP_DIR/latest" "$BACKUP_DIR/latest/daily"
mv -T -- "$STAGING_DIR" "$APP_DIR"
ln -s -- "$NEW_VENV" "$VENV_DIR"

echo "[4/8] 配置开机自启服务..."
umask 077
cat > /etc/iceclass.env <<EOF
ICECLASS_BOOTSTRAP_TOKEN=$BOOTSTRAP_TOKEN
ICECLASS_DATABASE_PATH=$DATA_DIR/iceclass.db
ICECLASS_SESSION_DAYS=14
ICECLASS_HISTORY_DAYS=0
ICECLASS_HOST=127.0.0.1
ICECLASS_PORT=8865
EOF
chmod 0600 /etc/iceclass.env
unset BOOTSTRAP_TOKEN

cat > /etc/systemd/system/iceclass.service <<'EOF'
[Unit]
Description=ICeClass · 班伴 domestic server
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=iceclass
Group=iceclass
UMask=0077
WorkingDirectory=/opt/iceclass/app
EnvironmentFile=/etc/iceclass.env
ExecStart=/opt/iceclass/venv/bin/python /opt/iceclass/app/server/app.py
Restart=always
RestartSec=3
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=/var/lib/iceclass

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now iceclass.service

echo "[5/8] 检查应用服务..."
for attempt in {1..30}; do
  if BOOTSTRAP_RESPONSE=$(curl --fail --silent --show-error --noproxy '*' --max-time 2 http://127.0.0.1:8865/api/bootstrap); then
    break
  fi
  if [[ $attempt -eq 30 ]]; then
    journalctl -u iceclass.service --no-pager -n 80 >&2
    fail "应用服务未正常启动。"
  fi
  sleep 1
done
python3 -c '
import json
from pathlib import Path
import runpy
import sys

bootstrap = json.load(sys.stdin)
if bootstrap.get("platform") != "ICeClass" or bootstrap.get("required") is not True:
    sys.exit("The new installation did not report that it is ready for initialization.")
version_file = Path(sys.argv[1])
if version_file.is_file():
    expected = runpy.run_path(str(version_file))["SERVER_VERSION"]
    if bootstrap.get("version") != expected:
        sys.exit(f"The running school service did not report version {expected}.")
' "$APP_DIR/server/version.py" <<< "$BOOTSTRAP_RESPONSE" || fail "应用服务就绪检查失败。"

echo "[6/8] 配置 Nginx 和 WebSocket..."
cat > /etc/nginx/sites-available/iceclass <<EOF
server {
    listen 80;
    listen [::]:80;
    server_name $DOMAIN;
    client_max_body_size 9m;

    location ^~ /videobooth-connect/ {
        proxy_pass http://127.0.0.1:8865;
        proxy_http_version 1.1;
        proxy_set_header Upgrade \$http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_buffering off;
        proxy_read_timeout 75s;
        client_max_body_size 64k;
        access_log off;
        error_log /var/log/nginx/iceclass-booth-error.log crit;
    }

    location /ws/ {
        proxy_pass http://127.0.0.1:8865;
        proxy_http_version 1.1;
        proxy_set_header Upgrade \$http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_read_timeout 75s;
        proxy_send_timeout 75s;
    }

    location = /api/receiver/update/download {
        proxy_pass http://127.0.0.1:8865;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_buffering off;
        proxy_read_timeout 600s;
        proxy_send_timeout 600s;
    }

    location ^~ /api/banban/math-reviews {
        proxy_pass http://127.0.0.1:8865;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_read_timeout 75s;
        proxy_send_timeout 75s;
    }

    location / {
        proxy_pass http://127.0.0.1:8865;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_read_timeout 30s;
    }
}
EOF
ln -sfn /etc/nginx/sites-available/iceclass /etc/nginx/sites-enabled/iceclass
nginx -t
systemctl enable --now nginx
systemctl reload nginx

echo "[7/8] 申请并启用免费 HTTPS 证书..."
certbot --nginx --non-interactive --agree-tos --register-unsafely-without-email --redirect --hsts -d "$DOMAIN"
systemctl enable --now certbot.timer

echo "[8/8] 配置每日数据库备份..."
BACKUP_HELPER=/usr/local/sbin/iceclass-backup
(
    staged=$(mktemp "$BACKUP_HELPER.XXXXXX")
    trap 'rm -f -- "$staged"' EXIT
    tr -d '\r' < "$APP_DIR/server/database_backup.py" > "$staged"
    chown root:root "$staged"
    chmod 0755 "$staged"
    "$staged" --help >/dev/null
    mv -fT -- "$staged" "$BACKUP_HELPER"
)

cat > /etc/systemd/system/iceclass-backup.service <<'EOF'
[Unit]
Description=Back up ICeClass · 班伴 database

[Service]
Type=oneshot
UMask=0077
ExecStart=/usr/bin/python3 /usr/local/sbin/iceclass-backup daily /var/lib/iceclass/iceclass.db /var/backups/iceclass/latest/daily
EOF

cat > /etc/systemd/system/iceclass-backup.timer <<'EOF'
[Unit]
Description=Daily ICeClass · 班伴 database backup

[Timer]
OnCalendar=*-*-* 03:20:00
Persistent=true
RandomizedDelaySec=10m

[Install]
WantedBy=timers.target
EOF

systemctl daemon-reload
systemctl enable --now iceclass-backup.timer
systemctl start iceclass-backup.service

curl --fail --silent --show-error --dump-header - --output /dev/null "https://$DOMAIN/api/bootstrap" \
  | grep -i '^Strict-Transport-Security:.*max-age=31536000' >/dev/null \
  || fail "HTTPS 或 HSTS 外部检查失败。请检查证书、Nginx 配置和防火墙。"

echo
echo "国内服务器部署完成。"
echo "SYSTEM_URL=https://$DOMAIN"
