#!/usr/bin/env bash
# Update an existing installation without rerunning first-time setup.
set -Eeuo pipefail
umask 077
PACKAGE=${1:?Usage: update-ubuntu.sh server.zip version}
VERSION=${2:?Specify the release version}
[[ $EUID -eq 0 && "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
APP_ROOT=/opt/iceclass
APP="$APP_ROOT/app"
DATA_ROOT=/var/lib/iceclass
DATABASE="$DATA_ROOT/iceclass.db"
VENV="$APP_ROOT/venv"
DOWNLOADS="$APP_ROOT/downloads"
BACKUP_ROOT=/var/backups/iceclass
LATEST_BACKUP="$BACKUP_ROOT/latest"
DAILY_ARCHIVE="$LATEST_BACKUP/daily"
BACKUP_HELPER_INSTALLED=/usr/local/sbin/iceclass-backup
UPGRADE_DROP_IN=/etc/systemd/system/iceclass.service.d/zz-iceclass-upgrade-network.conf
HEALTH_URL=http://127.0.0.1:8865
[[ -d "$APP" && -x "$VENV/bin/python" && -f "$DATABASE" && -f /etc/iceclass.env ]]
for path in "$APP" "$DATA_ROOT" "$DAILY_ARCHIVE" "$DOWNLOADS"; do
    [[ "$(realpath -m "$path")" == "$path" ]] || { printf 'Unexpected symbolic link: %s\n' "$path" >&2; exit 1; }
done
exec 9>/run/lock/iceclass-update.lock
flock -n 9 || { printf 'Another ICeClass maintenance operation is running.\n' >&2; exit 1; }
if [[ -e "$UPGRADE_DROP_IN" || -L "$UPGRADE_DROP_IN" ]]; then
    printf 'An interrupted upgrade needs attention before retrying: %s\n' "$UPGRADE_DROP_IN" >&2
    exit 1
fi
command -v nsenter >/dev/null
HOST_NETWORK=$(readlink /proc/1/ns/net)
systemctl is-active --quiet iceclass.service
STAMP=$(date +%Y%m%d-%H%M%S)
STAGE=$(mktemp -d "$APP_ROOT/update-$VERSION-XXXXXX")
NEW_VENV=
BACKUP=
SERVICE_STOP_REQUESTED=0
NEW_RELEASE_STARTED=0
DOWNLOADS_REPLACING=0
ISOLATION_CONFIGURED=0
ISOLATION_UNSAFE=0

clear_upgrade_isolation() {
    if [[ "$ISOLATION_CONFIGURED" == 1 ]]; then
        rm -f -- "$UPGRADE_DROP_IN" || return
        systemctl daemon-reload || return
        ISOLATION_CONFIGURED=0
    fi
}

restore_previous_release() {
    if [[ "$NEW_RELEASE_STARTED" == 1 ]]; then
        systemctl stop iceclass.service || return
    fi
    # A candidate observed on the host network may have accepted writes.
    [[ "$ISOLATION_UNSAFE" == 0 ]] || return 1
    if [[ -d "$PREVIOUS" ]]; then
        if [[ -e "$APP" ]]; then mv -T -- "$APP" "$STAGE/failed-app" || return; fi
        mv -T -- "$PREVIOUS" "$APP" || return
    fi
    if [[ -e "$PREVIOUS_VENV" || -L "$PREVIOUS_VENV" ]]; then
        if [[ -e "$VENV" || -L "$VENV" ]]; then mv -T -- "$VENV" "$STAGE/failed-venv" || return; fi
        mv -T -- "$PREVIOUS_VENV" "$VENV" || return
    fi
    if [[ "$NEW_RELEASE_STARTED" == 1 ]]; then
        python3 "$BACKUP_HELPER" restore "$DATABASE" "$BACKUP_DATABASE" --offline --with-media || return
    fi
    if [[ "$DOWNLOADS_REPLACING" == 1 ]]; then
        for kind in classroom classroom-offline teacher teacher-offline; do
            local download="ICeClass-$kind.zip"
            if [[ -f "$BACKUP/downloads/$download" ]]; then
                install -m 0644 "$BACKUP/downloads/$download" "$DOWNLOADS/$download.new" || return
                mv -fT -- "$DOWNLOADS/$download.new" "$DOWNLOADS/$download" || return
            else
                rm -f -- "$DOWNLOADS/$download" "$DOWNLOADS/$download.new" || return
            fi
        done
    fi
    clear_upgrade_isolation
}

deployment_failed() {
    local rc=$1
    # ERR also runs inside command substitutions. Only the main shell can roll back.
    if (( BASH_SUBSHELL > 0 )); then exit "$rc"; fi
    trap - ERR INT TERM
    if [[ "$SERVICE_STOP_REQUESTED" == 0 ]]; then
        printf 'Update preparation failed before stopping iceclass.service.\n' >&2
        rm -rf -- "$STAGE"
        if [[ -n "$NEW_VENV" ]]; then rm -rf -- "$NEW_VENV"; fi
    else
        printf 'Update failed; restoring the previous release.\n' >&2
        if restore_previous_release && systemctl start iceclass.service; then
            printf 'Previous release restarted.\n' >&2
        else
            printf 'Automatic rollback incomplete. Keep the service stopped and use the recovery files.\n' >&2
        fi
        printf 'Application: %s\nEnvironment: %s\nStaging: %s\n' "$PREVIOUS" "$PREVIOUS_VENV" "$STAGE" >&2
        if [[ -f "$UPGRADE_DROP_IN" ]]; then printf 'Upgrade isolation: %s\n' "$UPGRADE_DROP_IN" >&2; fi
    fi
    if [[ -n "$BACKUP" ]]; then printf 'Recovery files: %s\n' "$BACKUP" >&2; fi
    exit "$rc"
}

wait_for_release() {
    local attempt
    for attempt in {1..30}; do
        if "$@" -fsS --noproxy '*' --max-time 2 "$HEALTH_URL/api/bootstrap" > "$STAGE/bootstrap.json"; then
            python3 - "$STAGE" "$APP" "$VERSION" <<'PY'
import json, sys
from pathlib import Path
stage, app, expected = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]
bootstrap = json.loads((stage / 'bootstrap.json').read_text())
if bootstrap.get('platform') != 'ICeClass' or bootstrap.get('required') is not False:
    sys.exit('The running service did not report an initialized ICeClass installation.')
if (app / 'server/version.py').is_file() and bootstrap.get('version') != expected:
    sys.exit(f'The running school service did not report version {expected}.')
PY
            return
        fi
        sleep 1
    done
    journalctl -u iceclass.service -n 40 --no-pager >&2
    return 1
}

check_session_status() {
    # Packages predating version.py also predate the maintenance HTTP gate.
    [[ -f "$APP/server/version.py" ]] || return 0
    local expected=$1 status
    shift
    status=$("$@" -sS --noproxy '*' --max-time 10 -o /dev/null -w '%{http_code}' "$HEALTH_URL/api/session")
    if [[ "$status" != "$expected" ]]; then
        printf 'Expected /api/session to return HTTP %s, got %s.\n' "$expected" "$status" >&2
        return 1
    fi
}

trap 'deployment_failed $?' ERR
trap 'deployment_failed 130' INT
trap 'deployment_failed 143' TERM
printf 'Preparing ICeClass %s\n' "$VERSION"
python3 - "$PACKAGE" "$STAGE" "$VERSION" <<'PY'
import ast, json, runpy, sys, zipfile
from pathlib import Path
package, stage, version = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]
with zipfile.ZipFile(package) as archive:
    assert archive.testzip() is None
    for item in archive.infolist():
        assert (stage / item.filename).resolve().is_relative_to(stage.resolve())
    archive.extractall(stage)
root = stage / 'ICeClass-server'
assert (root / 'server/requirements.txt').is_file(), 'server/requirements.txt'
for required in ('server/desktop_release.py', 'server/permissions.py', 'server/island.py', 'server/island_xlsx.py', 'server/banban_operations.py', 'server/banban_speech.py', 'server/banban_math_speech.py', 'web_controller/banban-operations.js', 'web_controller/banban-operations.css', 'web_controller/banban-voice.js', 'web_controller/banban-voice.css', 'web_controller/island-admin.js', 'web_controller/island-admin.css', 'web_controller/island-ribbon.js', 'web_controller/island-ribbon.css'):
    assert (root / required).is_file(), required
for name in ('server/app.py', 'server/schools.py', 'server/database_backup.py', 'server/reading.py', 'server/reading_xlsx.py', 'server/offline_reading.py', 'server/management.py', 'server/banban.py', 'server/banban_agent.py', 'server/banban_connections.py', 'server/banban_history.py', 'server/banban_platform.py', 'server/banban_policy.py', 'web_controller/banban.js', 'web_controller/banban.css', 'web_controller/assets/banban/portrait.webp', 'web_controller/reading/desktop.js', 'web_controller/reading/offline-integration.js', 'web_controller/reading/particle-relief.js'):
    assert (root / name).is_file(), name
for name in root.glob('server/*.py'):
    ast.parse(name.read_text('utf8'), filename=str(name))
version_file = root / 'server/version.py'
if version_file.is_file() and runpy.run_path(str(version_file))['SERVER_VERSION'] != version:
    sys.exit('The packaged school service version differs from the requested release.')
archives = runpy.run_path(str(root / 'scripts/create-client-archives.py'))
for directory, filename in (
    ('receiver_release', 'ICeClass.exe'),
    ('desktop_release', 'ICeClass.Desktop.exe'),
):
    release = root / directory
    manifest = json.loads((release / 'manifest.json').read_text('utf-8-sig'))
    assert manifest['version'] == version, directory
    archives['payload'](release, manifest, filename)
archives['create_archives'](root, root / 'client-downloads')
print('Package and verified client downloads ready.', flush=True)
PY
NEW_VENV=$(mktemp -d "$APP_ROOT/venv-$VERSION-XXXXXX")
printf 'Installing Python dependencies before stopping the service.\n'
umask 022
python3 -m venv "$NEW_VENV"
"$NEW_VENV/bin/python" -m pip install --disable-pip-version-check --index-url https://mirrors.cloud.tencent.com/pypi/simple -r "$STAGE/ICeClass-server/server/requirements.txt"
"$NEW_VENV/bin/python" -m pip check
"$NEW_VENV/bin/python" -c 'import aiohttp; import PIL'
umask 077
chmod 0755 "$NEW_VENV"
chown -R root:root "$STAGE/ICeClass-server"
chmod -R a+rX "$STAGE/ICeClass-server"
chmod 0700 "$DATA_ROOT"
chmod 0600 /etc/iceclass.env
install -d -o root -g root -m 0700 "$BACKUP_ROOT" "$LATEST_BACKUP" "$DAILY_ARCHIVE"
BACKUP=$(mktemp -d "$BACKUP_ROOT/deploy-$VERSION-$STAMP-XXXXXX")
BACKUP_DATABASE="$BACKUP/databases"
PREVIOUS="$APP_ROOT/app-before-${BACKUP##*/deploy-}"
PREVIOUS_VENV="$APP_ROOT/venv-before-${BACKUP##*/deploy-}"
printf '%s\n' "$PREVIOUS_VENV" > "$BACKUP/previous-venv-path.txt"
install -m 0600 /etc/iceclass.env "$BACKUP/iceclass.env"
install -m 0600 /etc/systemd/system/iceclass.service "$BACKUP/iceclass.service"
if [[ -f /etc/nginx/sites-available/iceclass ]]; then install -m 0600 /etc/nginx/sites-available/iceclass "$BACKUP/nginx.conf"; fi
install -d -m 0755 "$DOWNLOADS"
install -d -m 0700 "$BACKUP/downloads"
for kind in classroom classroom-offline teacher teacher-offline; do
    if [[ -f "$DOWNLOADS/ICeClass-$kind.zip" ]]; then cp -a "$DOWNLOADS/ICeClass-$kind.zip" "$BACKUP/downloads/"; fi
done
BACKUP_HELPER="$STAGE/database_backup.py"
tr -d '\r' < "$STAGE/ICeClass-server/server/database_backup.py" > "$BACKUP_HELPER"
install -d -m 0755 /etc/systemd/system/iceclass.service.d
printf '[Service]\nUMask=0077\n' > "$STAGE/privacy.conf"
install -m 0644 "$STAGE/privacy.conf" /etc/systemd/system/iceclass.service.d/iceclass-privacy.conf
systemctl daemon-reload
SERVICE_STOP_REQUESTED=1
systemctl stop iceclass.service
python3 "$BACKUP_HELPER" snapshot "$DATABASE" "$BACKUP_DATABASE"
printf 'Platform and school databases and media backed up.\n'
cat > "$STAGE/upgrade-network.conf" <<'EOF'
[Service]
Type=exec
Restart=no
PrivateNetwork=yes
Environment=ICECLASS_UPGRADE_PROBE=1
ExecStartPre=!/bin/sh -ec 'test "$$ICECLASS_UPGRADE_PROBE" = 1; service_net=$$(/usr/bin/readlink /proc/self/ns/net); host_net=$$(/usr/bin/readlink /proc/1/ns/net); test "$$service_net" != "$$host_net"'
EOF
# Keep the fence across an interruption or reboot. Type=exec makes start wait
# for namespace setup, and Restart=no keeps it tied to a single candidate PID.
ISOLATION_CONFIGURED=1
install -m 0644 "$STAGE/upgrade-network.conf" "$UPGRADE_DROP_IN"
systemctl daemon-reload
if [[ "$(systemctl show --property=PrivateNetwork --value iceclass.service)" != yes ||
      "$(systemctl show --property=Type --value iceclass.service)" != exec ||
      "$(systemctl show --property=Restart --value iceclass.service)" != no ]]; then
    printf 'The temporary systemd settings for the isolated upgrade did not take effect.\n' >&2
    false
fi
mv -T -- "$APP" "$PREVIOUS"
mv -T -- "$STAGE/ICeClass-server" "$APP"
# Venv scripts embed the creation path. Switch the stable service path, keeping
# the new environment in place and the previous directory or link available.
mv -T -- "$VENV" "$PREVIOUS_VENV"
ln -s -- "$NEW_VENV" "$VENV"

NEW_RELEASE_STARTED=1
systemctl start iceclass.service
TRIAL_PID=$(systemctl show --property=MainPID --value iceclass.service)
[[ "$TRIAL_PID" =~ ^[1-9][0-9]*$ ]]
TRIAL_NETWORK=$(readlink "/proc/$TRIAL_PID/ns/net")
if [[ "$TRIAL_NETWORK" == "$HOST_NETWORK" ]]; then
    ISOLATION_UNSAFE=1
    printf 'The candidate started on the host network. Review current data before recovery.\n' >&2
    false
fi
TRIAL_CURL=(nsenter --target "$TRIAL_PID" --net -- curl)
wait_for_release "${TRIAL_CURL[@]}"
check_session_status 503 "${TRIAL_CURL[@]}"
for resource in reading/desktop.js reading-calendar.js reading/integration.js reading/resources.js; do
    "${TRIAL_CURL[@]}" -fsS --noproxy '*' --max-time 10 "$HEALTH_URL/$resource" -o "$STAGE/static-response"
    cmp "$STAGE/static-response" "$APP/web_controller/$resource"
done
[[ "$(systemctl show --property=MainPID --value iceclass.service)" == "$TRIAL_PID" ]]
systemctl is-active --quiet iceclass.service
systemctl stop iceclass.service
python3 "$BACKUP_HELPER" verify "$DATABASE" "$BACKUP_DATABASE"

DOWNLOADS_REPLACING=1
for kind in classroom-offline teacher-offline classroom teacher; do
    # Older Nginx configurations serve the two original names directly.
    # Bind them to the complete ZIPs without storing a second copy.
    if [[ "$kind" != *-offline && ! -f "$APP/client-downloads/ICeClass-$kind.zip" ]]; then
        ln -- "$DOWNLOADS/ICeClass-$kind-offline.zip" "$DOWNLOADS/ICeClass-$kind.zip.new"
        mv -fT -- "$DOWNLOADS/ICeClass-$kind.zip.new" "$DOWNLOADS/ICeClass-$kind.zip"
        continue
    fi
    install -m 0644 "$APP/client-downloads/ICeClass-$kind.zip" "$DOWNLOADS/ICeClass-$kind.zip.new"
    mv -fT -- "$DOWNLOADS/ICeClass-$kind.zip.new" "$DOWNLOADS/ICeClass-$kind.zip"
done

activation_failed() {
    local rc=$1
    if (( BASH_SUBSHELL > 0 )); then exit "$rc"; fi
    printf 'ICeClass %s passed isolated verification, but public activation failed. Current data retained for recovery.\nRecovery files: %s\nPrevious app: %s\nPrevious environment: %s\nStaging: %s\n' \
        "$VERSION" "$BACKUP" "$PREVIOUS" "$PREVIOUS_VENV" "$STAGE" >&2
    exit "$rc"
}

# Releasing the fence can allow real requests. From here only report failures
# and retain both current data and the recovery point.
trap 'activation_failed $?' ERR
trap 'activation_failed 130' INT
trap 'activation_failed 143' TERM
clear_upgrade_isolation
systemctl start iceclass.service
wait_for_release curl
check_session_status 200 curl
systemctl is-active --quiet iceclass.service
trap - ERR INT TERM

recovery_failed() {
    local rc=$1
    if (( BASH_SUBSHELL > 0 )); then exit "$rc"; fi
    printf 'ICeClass %s passed public checks. Recovery archive update incomplete.\nStaged recovery files: %s\nPublished recovery files: %s\nPrevious app before archiving: %s\nPrevious environment: %s\n' \
        "$VERSION" "$BACKUP" "$LATEST_BACKUP/rollback" "$PREVIOUS" "$PREVIOUS_VENV" >&2
    exit "$rc"
}
trap 'recovery_failed $?' ERR
trap 'recovery_failed 130' INT
trap 'recovery_failed 143' TERM
install -m 0755 "$BACKUP_HELPER" "$BACKUP_HELPER_INSTALLED.new"
"$BACKUP_HELPER_INSTALLED.new" --help >/dev/null
mv -fT -- "$BACKUP_HELPER_INSTALLED.new" "$BACKUP_HELPER_INSTALLED"
# The higher-priority override preserves existing units, including the legacy
# rolling helper. Its old archive is separate from the new daily history.
install -d -m 0755 /etc/systemd/system/iceclass-backup.service.d
printf '[Service]\nUMask=0077\nExecStart=\nExecStart=/usr/bin/python3 %s daily %s %s\n' "$BACKUP_HELPER_INSTALLED" "$DATABASE" "$DAILY_ARCHIVE" > "$STAGE/daily.conf"
install -m 0644 "$STAGE/daily.conf" /etc/systemd/system/iceclass-backup.service.d/zz-iceclass-daily.conf
systemctl daemon-reload
"$BACKUP_HELPER_INSTALLED" daily "$DATABASE" "$DAILY_ARCHIVE"
python3 - "$BACKUP_HELPER" "$BACKUP" "$PREVIOUS" "$LATEST_BACKUP" <<'PY'
from pathlib import Path
import os
import runpy
import shutil
import sys
import tempfile

helper, staged, previous_app, archive = map(Path, sys.argv[1:])
lock_directory = runpy.run_path(str(helper))['lock_directory']
current = archive / 'rollback'
database_snapshot = staged / 'databases'
mount_info = Path('/proc/self/mountinfo')
mounts = {line.split()[4].replace(r'\040', ' ') for line in mount_info.read_text().splitlines()} if mount_info.is_file() else set()

def check_tree(path):
    assert path.is_dir() and path.resolve(strict=True) == path, path
    for entry in (path, *path.rglob('*')):
        assert str(entry) not in mounts and not entry.is_symlink() and (entry.is_dir() or entry.is_file()), entry

assert staged.parent == archive.parent and previous_app.name.startswith('app-before-')
assert archive.resolve(strict=True) == archive and staged.resolve(strict=True) == staged
assert (previous_app / 'server/app.py').is_file() and (database_snapshot / 'iceclass.db').is_file()
previous_venv = Path((staged / 'previous-venv-path.txt').read_text().strip())
assert previous_venv.parent == previous_app.parent and previous_venv.name.startswith('venv-before-')
assert (previous_venv / 'bin/python').is_file()
check_tree(previous_app)
check_tree(database_snapshot)
with lock_directory(archive):
    retired = None
    if os.path.lexists(current):
        assert (current/'files.json').is_file() or (current/'previous-app/server/app.py').is_file()
        check_tree(current)
    shutil.move(previous_app, staged/'previous-app')
    if current.exists():
        retired = Path(tempfile.mkdtemp(prefix='.retired-release-', dir=archive))
        current.rename(retired/'rollback')
    try:
        staged.rename(current)
    except OSError:
        if retired is not None:
            (retired/'rollback').rename(current)
            retired.rmdir()
        raise
    if retired is not None:
        shutil.rmtree(retired)
PY
trap - ERR INT TERM
rm -rf -- "$STAGE"
printf 'ICeClass %s deployed successfully.\nRecovery: %s\n' "$VERSION" "$LATEST_BACKUP"
