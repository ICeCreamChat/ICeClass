#!/usr/bin/env bash
# Update an existing installation without rerunning first-time setup.
set -Eeuo pipefail
umask 077
PACKAGE=${1:?Usage: update-ubuntu.sh server.zip version}
VERSION=${2:?Specify the release version}
[[ $EUID -eq 0 && "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
APP=/opt/iceclass/app
DATABASE=/var/lib/iceclass/iceclass.db
PYTHON=/opt/iceclass/venv/bin/python
DOWNLOADS=/opt/iceclass/downloads
[[ -d "$APP" && ! -L "$APP" && -f "$DATABASE" && -f /etc/iceclass.env && -x "$PYTHON" ]]
systemctl is-active --quiet iceclass.service
STAMP=$(date +%Y%m%d-%H%M%S)
BACKUP=/var/backups/iceclass/deploy-$VERSION-$STAMP
STAGE=$(mktemp -d /opt/iceclass/update-$VERSION-XXXXXX)
PREVIOUS=/opt/iceclass/app-before-$VERSION-$STAMP
install -d -m 0700 "$BACKUP"
printf 'Preparing ICeClass %s\n' "$VERSION"
python3 - "$PACKAGE" "$STAGE" "$VERSION" <<'PY'
import ast, hashlib, json, sys, zipfile
from pathlib import Path
package, stage, version = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]
with zipfile.ZipFile(package) as archive:
    assert archive.testzip() is None
    for item in archive.infolist():
        assert (stage / item.filename).resolve().is_relative_to(stage.resolve())
    archive.extractall(stage)
root = stage / 'ICeClass-server'
for required in ('server/desktop_release.py', 'server/permissions.py', 'server/island.py', 'server/island_xlsx.py', 'server/banban_operations.py', 'server/banban_speech.py', 'server/banban_math_speech.py', 'web_controller/banban-operations.js', 'web_controller/banban-operations.css', 'web_controller/banban-voice.js', 'web_controller/banban-voice.css', 'web_controller/island-admin.js', 'web_controller/island-admin.css', 'web_controller/island-ribbon.js', 'web_controller/island-ribbon.css'):
    assert (root / required).is_file(), required
for name in ('server/app.py', 'server/schools.py', 'server/database_backup.py', 'server/reading.py', 'server/reading_xlsx.py', 'server/offline_reading.py', 'server/management.py', 'server/banban.py', 'server/banban_agent.py', 'server/banban_connections.py', 'server/banban_history.py', 'server/banban_platform.py', 'server/banban_policy.py', 'web_controller/banban.js', 'web_controller/banban.css', 'web_controller/assets/banban/portrait.webp', 'web_controller/reading/desktop.js', 'web_controller/reading/offline-integration.js', 'web_controller/reading/particle-relief.js'):
    assert (root / name).is_file(), name
for name in root.glob('server/*.py'):
    ast.parse(name.read_text('utf8'), filename=str(name))
for directory, filename in (
    ('receiver_release', 'ICeClass.exe'),
    ('desktop_release', 'ICeClass.Desktop.exe'),
):
    manifest = json.loads((root / directory / 'manifest.json').read_text('utf-8-sig'))
    executable = root / directory / filename
    assert manifest['version'] == version, directory
    assert manifest['size'] == executable.stat().st_size, directory
    with executable.open('rb') as stream:
        checksum = hashlib.sha256()
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            checksum.update(chunk)
        assert checksum.hexdigest() == manifest['sha256'], directory
import runpy
archives = runpy.run_path(str(root / 'scripts/create-client-archives.py'))
archives['create_archives'](root, root / 'client-downloads')
print('Package and four verified client downloads ready.', flush=True)
PY
"$PYTHON" -c 'import aiohttp; assert tuple(map(int, aiohttp.__version__.split(".")[:2])) >= (3,13)'
chown -R root:root "$STAGE/ICeClass-server"
chmod -R a+rX "$STAGE/ICeClass-server"
cp -a /etc/iceclass.env "$BACKUP/iceclass.env"
cp -a /etc/systemd/system/iceclass.service "$BACKUP/iceclass.service"
if [[ -f /etc/nginx/sites-available/iceclass ]]; then cp -a /etc/nginx/sites-available/iceclass "$BACKUP/nginx.conf"; fi
install -d -m 0755 "$DOWNLOADS"
install -d -m 0700 "$BACKUP/downloads"
for kind in classroom classroom-offline teacher teacher-offline; do
    if [[ -f "$DOWNLOADS/ICeClass-$kind.zip" ]]; then cp -a "$DOWNLOADS/ICeClass-$kind.zip" "$BACKUP/downloads/"; fi
done
BACKUP_HELPER="$STAGE/database_backup.py"
install -m 0600 "$STAGE/ICeClass-server/server/database_backup.py" "$BACKUP_HELPER"
STOPPED=0
SWAPPED=0
DATABASE_BACKED_UP=0
rollback() {
    rc=$?
    trap - ERR
    if [[ "$STOPPED" == 1 ]]; then
        printf 'Update failed; restoring the previous application and database.\n'
        systemctl stop iceclass.service || true
        if [[ "$SWAPPED" == 1 ]]; then
            if [[ -d "$APP" ]]; then mv "$APP" "$BACKUP/failed-app"; fi
            mv "$PREVIOUS" "$APP"
        fi
        if [[ "$DATABASE_BACKED_UP" == 1 ]]; then
            python3 "$BACKUP_HELPER" restore "$DATABASE" "$BACKUP"
        fi
        for kind in classroom classroom-offline teacher teacher-offline; do
            if [[ -f "$BACKUP/downloads/ICeClass-$kind.zip" ]]; then
                cp -a "$BACKUP/downloads/ICeClass-$kind.zip" "$DOWNLOADS/"
            else
                rm -f "$DOWNLOADS/ICeClass-$kind.zip"
            fi
        done
        systemctl start iceclass.service || true
    fi
    printf 'Deployment failed. Backup: %s\n' "$BACKUP"
    exit "$rc"
}
trap rollback ERR
STOPPED=1
systemctl stop iceclass.service
python3 "$BACKUP_HELPER" snapshot "$DATABASE" "$BACKUP"
DATABASE_BACKED_UP=1
printf 'Platform and school databases and media backed up.\n'
mv "$APP" "$PREVIOUS"
# If the second move fails, the error handler can still restore the previous app.
SWAPPED=1
mv "$STAGE/ICeClass-server" "$APP"
for kind in classroom classroom-offline teacher teacher-offline; do
    install -m 0644 "$APP/client-downloads/ICeClass-$kind.zip" "$DOWNLOADS/ICeClass-$kind.zip.new"
    mv "$DOWNLOADS/ICeClass-$kind.zip.new" "$DOWNLOADS/ICeClass-$kind.zip"
done
systemctl start iceclass.service
for attempt in {1..30}; do
    if curl -fsS http://127.0.0.1:8865/api/bootstrap > "$STAGE/bootstrap.json"; then break; fi
    if [[ "$attempt" == 30 ]]; then journalctl -u iceclass.service -n 40 --no-pager; false; fi
    sleep 1
done
python3 - "$STAGE" <<'PY'
import json, sys
from pathlib import Path
bootstrap = json.loads((Path(sys.argv[1]) / 'bootstrap.json').read_text())
assert bootstrap['platform'] == 'ICeClass' and bootstrap['required'] is False
PY
python3 "$BACKUP_HELPER" verify "$DATABASE" "$BACKUP"
curl -fsS http://127.0.0.1:8865/reading/desktop.js -o "$STAGE/desktop.js"
cmp "$STAGE/desktop.js" "$APP/web_controller/reading/desktop.js"
curl -fsS http://127.0.0.1:8865/reading-calendar.js -o "$STAGE/calendar.js"
cmp "$STAGE/calendar.js" "$APP/web_controller/reading-calendar.js"
for resource in integration.js resources.js; do
    curl -fsS "http://127.0.0.1:8865/reading/$resource" -o "$STAGE/$resource"
    cmp "$STAGE/$resource" "$APP/web_controller/reading/$resource"
done
systemctl is-active --quiet iceclass.service
install -m 0755 "$APP/server/database_backup.py" /usr/local/sbin/iceclass-backup.new
mv -fT /usr/local/sbin/iceclass-backup.new /usr/local/sbin/iceclass-backup
STOPPED=0
trap - ERR
printf 'ICeClass %s deployed successfully.\nBackup: %s\nPrevious app: %s\n' "$VERSION" "$BACKUP" "$PREVIOUS"
