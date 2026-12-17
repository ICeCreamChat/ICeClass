"""Exercise deployment scripts against a synthetic filesystem and stub services."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest
import zipfile
from contextlib import closing


ROOT = Path(__file__).resolve().parents[1]
INSTALLER = ROOT / "server/install-ubuntu.sh"
UPDATER = ROOT / "scripts/update-ubuntu.sh"
PAPER_SHEETS = ("通用纸卡-1-2.pdf", "通用纸卡-1-40.pdf", "通用纸卡-1-60.pdf")


def find_bash():
    if os.name == "nt":
        candidate = Path(os.environ.get("ProgramFiles", "C:/Program Files")) / "Git/bin/bash.exe"
        return str(candidate) if candidate.is_file() else None
    return shutil.which("bash")


@unittest.skipUnless(find_bash(), "Bash and coreutils are required (Git Bash on Windows)")
class ServerInstallerTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="iceclass-install-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.package = self.root / "package with spaces"
        self.destination = self.root / "installed"
        self.modules = (
            "app", "desktop_release", "reading", "reading_xlsx", "offline_reading",
            "management", "banban", "banban_agent", "banban_operations",
            "banban_connections", "banban_history", "banban_platform", "banban_policy",
            "banban_speech", "banban_math_speech", "banban_vision", "feedback", "ideas",
            "island", "island_timetable_xlsx", "island_xlsx", "permissions", "update_payloads",
            "client_diagnostics", "client_downloads", "version",
            "new_runtime_module",
        )
        for name in self.modules:
            self.write(f"server/{name}.py", f"NAME = {name!r}\n".encode())
        self.write("server/version.py", b'SERVER_VERSION = "2.5.2"\n')
        # A real import verifies that the installed application can resolve its modules.
        self.write("server/app.py", ("\n".join(
            f"import {name}" for name in self.modules if name != "app") + "\n").encode())
        self.write("server/requirements.txt", b"aiohttp>=3.13,<4\n")
        for name in ("test_private.py", "preview.py", ".env", "credentials.dpapi"):
            self.write(f"server/{name}", b"not a runtime file")
        self.migrations = (
            "0001_initial.sql", "0002_voice_messages.sql", "0003_quiet_hours.sql",
            "0004_fixture.sql",
        )
        for name in self.migrations:
            self.write(f"cloud/migrations/{name}", f"-- {name}\nSELECT 1;\n".encode())
        self.write("cloud/migrations/notes.txt", b"not a migration")
        self.write("web_controller/index.html", b"<!doctype html><title>fixture</title>")
        self.write("web_controller/assets/nested.js", b"window.fixture = true;\n")
        for directory, executable in (
            ("receiver_release", "ICeClass.exe"),
            ("desktop_release", "ICeClass.Desktop.exe"),
        ):
            full = b"MZ complete offline application\x00" + directory.encode()
            core = b"MZ incremental core\x00" + directory.encode() if directory == "receiver_release" else full
            digest = hashlib.sha256(core).hexdigest()
            patch = b"delta fixture\x00" + directory.encode()
            patch_digest = hashlib.sha256(patch).hexdigest()
            self.write(f"{directory}/{executable}", full)
            self.write(f"{directory}/manifest.json", json.dumps({
                "version": "2.5.2", "size": len(full),
                "sha256": hashlib.sha256(full).hexdigest(),
            }).encode())
            self.write(f"{directory}/update-plan.json", json.dumps({
                "version": "2.5.2", "files": [{
                    "path": executable, "size": len(core), "sha256": digest,
                    "deltas": [{"sourceSha256": "0" * 64, "size": len(patch),
                                "sha256": patch_digest}],
                }],
            }).encode())
            self.write(f"{directory}/payloads/{digest}", core)
            self.write(f"{directory}/payloads/{patch_digest}", patch)
        receiver = self.package / "receiver_release"
        program = json.loads((receiver / "manifest.json").read_bytes())
        runtime = b"fixture WebView2 cabinet"
        program["webView2"] = {
            "version": "1.2.3.4", "size": len(runtime), "sha256": hashlib.sha256(runtime).hexdigest(),
        }
        self.write("receiver_release/WebView2-x64.cab", runtime)
        self.write("receiver_release/program-manifest.json", json.dumps(program).encode())
        for name in ("install.ps1", "安装或升级.cmd", "一步使用说明.txt"):
            self.write(f"receiver_release/{name}", name.encode("utf-8"))
        for name in ("install.ps1", "install-voice-resources.ps1", "安装到本机.cmd"):
            self.write(f"desktop_release/{name}", name.encode("utf-8"))
        plan_path = self.package / "receiver_release/update-plan.json"
        plan = json.loads(plan_path.read_text(encoding="utf-8"))
        for name, content in (("model.int8.onnx", b"verified model fixture"), ("tokens.txt", b"token fixture")):
            digest = hashlib.sha256(content).hexdigest()
            self.write(f"receiver_release/payloads/{digest}", content)
            plan["files"].append({"path": f"VoiceResources/Asr/{name}", "size": len(content),
                                  "sha256": digest, "deltas": []})
        plan_path.write_text(json.dumps(plan), encoding="utf-8")
        self.write("scripts/create-client-archives.py", (ROOT / "scripts/create-client-archives.py").read_bytes())

    def use_content_addressed_programs(self):
        for directory, filename in (("receiver_release", "ICeClass.exe"), ("desktop_release", "ICeClass.Desktop.exe")):
            root = self.package / directory
            manifest_path = root / "manifest.json"
            manifest = json.loads(manifest_path.read_bytes())
            plan = json.loads((root / "update-plan.json").read_bytes())
            manifest.update({key: plan["files"][0][key] for key in ("sha256", "size")})
            manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
            (root / filename).unlink()

        receiver = self.package / "receiver_release"
        plan_path = receiver / "update-plan.json"
        plan = json.loads(plan_path.read_bytes())

        def add_payload(path, content):
            digest = hashlib.sha256(content).hexdigest()
            self.write(f"receiver_release/payloads/{digest}", content)
            plan["files"].append({"path": f"VoiceResources/{path}", "size": len(content), "sha256": digest, "deltas": []})

        for folder, filename in (("", "wake.onnx"), ("Tts/", "part.pack"), ("Vad/", "vad.onnx"),
                                 ("Speaker/", "speaker.onnx")):
            add_payload(folder + filename, f"fixture {filename}".encode())
        for folder in ("", "Asr/", "Tts/", "Vad/", "Speaker/"):
            prefix = f"VoiceResources/{folder}"
            assets = [{"name": entry["path"][len(prefix):], "size": entry["size"], "sha256": entry["sha256"]}
                      for entry in plan["files"] if entry["path"].startswith(prefix) and "/" not in entry["path"][len(prefix):]]
            add_payload(folder + "manifest.json", json.dumps({"files": assets}).encode())
        cab = receiver / "WebView2-x64.cab"
        add_payload(cab.name, cab.read_bytes())
        cab.unlink()
        plan_path.write_text(json.dumps(plan), encoding="utf-8")
        program_path = receiver / "program-manifest.json"
        program = json.loads(program_path.read_bytes())
        program.update(json.loads((receiver / "manifest.json").read_bytes()), offlineVoice=True)
        program_path.write_text(json.dumps(program), encoding="utf-8")
        for name in PAPER_SHEETS:
            self.write(f"docs/纸卡/{name}", name.encode("utf-8"))

    def write(self, relative, content):
        path = self.package / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)

    def bash(self, commands, *args, input_text=None):
        script = self.root / "installer-fixture.sh"
        script.write_text(commands, encoding="utf-8", newline="\n")
        result = subprocess.run(
            [find_bash(), "--noprofile", "--norc", script.name, *args],
            cwd=self.root, input=input_text.encode("utf-8") if input_text is not None else None,
            capture_output=True, timeout=45,
        )
        return subprocess.CompletedProcess(result.args, result.returncode, result.stdout.decode("utf-8"),
                                           result.stderr.decode("utf-8"))

    def stage(self, *, expected=0):
        # Execute the actual staging phase, stopping before venv/network/service work.
        # Do not run the root-only installer or rewrite any of its copy commands.
        source = INSTALLER.read_text(encoding="utf-8")
        start = source.index('STAGING_DIR=$(mktemp')
        end = source.index('NEW_VENV=$(mktemp', start)
        commands = source[start:end]
        harness = '''set -Eeuo pipefail
PACKAGE_ROOT="$(cd "$1" && pwd)"
APP_ROOT="$PWD/installed"
INSTALLER_TEST_PYTHON="$2"
# Git Bash has no python3 executable; use the interpreter running these tests.
python3() { "$INSTALLER_TEST_PYTHON" "$@"; }
mkdir -p "$APP_ROOT"
# Ownership changes require root; all copy/install/chmod commands stay real.
chown() { :; }
''' + commands
        result = self.bash(harness, self.package.as_posix(), Path(sys.executable).as_posix())
        self.assertEqual(result.returncode, expected, result.stdout + result.stderr)
        if expected:
            return result
        installed, = self.destination.glob("app.new.*")
        return installed

    def assert_file_equal(self, installed, relative):
        self.assertTrue((installed / relative).is_file(), f"Not installed: {relative}")
        self.assertEqual((installed / relative).read_bytes(), (self.package / relative).read_bytes())

    def test_installed_runtime_can_import_all_packaged_modules(self):
        installed = self.stage()
        for name in self.modules:
            self.assert_file_equal(installed, f"server/{name}.py")
        self.assert_file_equal(installed, "server/requirements.txt")
        result = subprocess.run(
            [sys.executable, "-B", str(installed / "server/app.py")],
            capture_output=True, text=True, timeout=30,
        )
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_installs_all_sql_migrations_including_0002_and_0003(self):
        installed = self.stage()
        for name in self.migrations:
            self.assert_file_equal(installed, f"cloud/migrations/{name}")
        self.assertFalse((installed / "cloud/migrations/notes.txt").exists())

    def test_installs_both_update_plans_full_downloads_and_payloads_unchanged(self):
        self.use_content_addressed_programs()
        installed = self.stage()
        for directory in ("receiver_release", "desktop_release", "web_controller"):
            for path in (self.package / directory).rglob("*"):
                if path.is_file():
                    self.assert_file_equal(installed, path.relative_to(self.package).as_posix())
        receiver = self.package / "receiver_release"
        prefix = "ICeClass/教室端/"
        self.assertFalse((installed / "receiver_release/ICeClass.exe").exists())
        self.assertFalse((installed / "desktop_release/ICeClass.Desktop.exe").exists())
        for name in PAPER_SHEETS:
            self.assert_file_equal(installed, f"docs/纸卡/{name}")
        program = json.loads((receiver / "program-manifest.json").read_bytes())
        for kind in ("classroom", "classroom-offline", "teacher", "teacher-offline"):
            with zipfile.ZipFile(installed / f"client-downloads/ICeClass-{kind}.zip") as archive:
                self.assertIsNone(archive.testzip())
                if kind.startswith("classroom"):
                    for name in PAPER_SHEETS:
                        self.assertEqual(archive.read(f"ICeClass/纸卡/{name}"), name.encode("utf-8"))
                if kind == "classroom":
                    core = archive.read(prefix + "ICeClass.exe")
                    self.assertEqual(core, b"MZ incremental core\x00receiver_release")
                    lightweight = json.loads(archive.read(prefix + "program-manifest.json"))
                    self.assertEqual(lightweight["version"], "2.5.2")
                    self.assertEqual(lightweight["size"], len(core))
                    self.assertEqual(lightweight["sha256"], hashlib.sha256(core).hexdigest())
                    self.assertNotIn("webView2", lightweight)
                    self.assertNotIn("offlineVoice", lightweight)
                    self.assertNotIn(prefix + "WebView2-x64.cab", archive.namelist())
                elif kind == "classroom-offline":
                    for name, metadata in (("ICeClass.exe", program), ("WebView2-x64.cab", program["webView2"])):
                        self.assertEqual(archive.read(prefix + name), (receiver / "payloads" / metadata["sha256"]).read_bytes())
                    self.assertEqual(json.loads(archive.read(prefix + "program-manifest.json")), program)
                    self.assertEqual(archive.read(prefix + "VoiceResources/Asr/model.int8.onnx"), b"verified model fixture")
                else:
                    self.assertEqual(archive.read("Windows教师端/ICeClass.Desktop.exe"),
                                     b"MZ complete offline application\x00desktop_release")
                    if kind == "teacher-offline":
                        self.assertEqual(archive.read("Windows教师端/VoiceResources/Asr/model.int8.onnx"),
                                         b"verified model fixture")

    def test_previous_release_retains_its_distinct_offline_receiver(self):
        for name in PAPER_SHEETS:
            self.write(f"receiver_release/纸卡/{name}", name.encode("utf-8"))
        installed = self.stage()
        with zipfile.ZipFile(installed / "client-downloads/ICeClass-classroom-offline.zip") as archive:
            self.assertEqual(archive.read("ICeClass/教室端/ICeClass.exe"),
                             (self.package / "receiver_release/ICeClass.exe").read_bytes())
            for name in PAPER_SHEETS:
                self.assertEqual(archive.read(f"ICeClass/纸卡/{name}"), name.encode("utf-8"))

    def test_staging_rejects_a_missing_desktop_executable_payload(self):
        self.use_content_addressed_programs()
        release = self.package / "desktop_release"
        manifest = json.loads((release / "manifest.json").read_bytes())
        (release / "payloads" / manifest["sha256"]).unlink()
        self.assertIn("Missing or invalid client payload", self.stage(expected=1).stderr)

    def test_optional_teacher_release_may_be_absent(self):
        shutil.rmtree(self.package / "desktop_release")
        installed = self.stage()
        self.assert_file_equal(installed, "receiver_release/ICeClass.exe")
        self.assertFalse((installed / "desktop_release").exists())
        self.assertEqual(sorted(path.name for path in (installed / "client-downloads").glob("*.zip")),
                         ["ICeClass-classroom-offline.zip", "ICeClass-classroom.zip"])

    def test_does_not_install_server_tests_preview_or_local_configuration(self):
        installed = self.stage()
        for name in ("test_private.py", "preview.py", ".env", "credentials.dpapi"):
            self.assertFalse((installed / "server" / name).exists(), name)

    def installer_preflight(self):
        source = INSTALLER.read_text(encoding="utf-8")
        definitions = source[source.index("fail() {"):source.index("[[ $EUID -eq 0 ]]")]
        return '''set -Eeuo pipefail
APP_DIR="$PWD/installed/app"
VENV_DIR="$PWD/installed/venv"
DATA_DIR="$PWD/data"
BACKUP_DIR="$PWD/backups"
systemctl() { [[ "${FIXTURE_ACTIVE:-0}" == 1 ]]; }
''' + definitions.replace("/etc/", '"$PWD"/etc/')

    def test_reinstall_rejects_stopped_apps_and_orphan_data(self):
        for relative in ("installed/app/server/app.py", "installed/venv/bin/python",
                         "data/iceclass.db", "backups/latest/rollback/files.json", "etc/iceclass.env",
                         "etc/systemd/system/iceclass.service.d/custom.conf",
                         "etc/systemd/system/iceclass-backup.timer"):
            with self.subTest(path=relative), tempfile.TemporaryDirectory(dir=self.root) as folder:
                fixture = Path(folder)
                marker = fixture / relative
                marker.parent.mkdir(parents=True, exist_ok=True)
                marker.write_bytes(b"original fixture")
                result = self.bash('cd "$1"\n' + self.installer_preflight() + "require_new_install\n",
                                   fixture.as_posix())
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("scripts/update-ubuntu.sh", result.stderr)
                self.assertEqual(marker.read_bytes(), b"original fixture")

    def test_reinstall_rejects_an_active_service_with_nonstandard_paths(self):
        result = self.bash(self.installer_preflight() + "FIXTURE_ACTIVE=1 require_new_install\n")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("scripts/update-ubuntu.sh", result.stderr)

    def test_installer_reads_hidden_bootstrap_secret_from_standard_input(self):
        fixture = "Synthetic_" + "A" * 32
        commands = self.installer_preflight() + 'read_bootstrap_token\nprintf "%s\\n" "${#BOOTSTRAP_TOKEN}"\n'
        result = self.bash(commands, input_text=fixture + "\r\n")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.strip(), str(len(fixture)))
        self.assertNotIn(fixture, result.stdout + result.stderr)
        rejected = self.bash(commands, input_text=fixture + " 'invalid'\n")
        self.assertNotEqual(rejected.returncode, 0)
        self.assertNotIn(fixture, rejected.stdout + rejected.stderr)

    def test_installer_checks_the_running_version_for_versioned_packages(self):
        source = INSTALLER.read_text(encoding="utf-8")
        ready = source[source.index('echo "[5/8]'):source.index('echo "[6/8]')]
        harness = r'''set -Eeuo pipefail
APP_DIR="$1"
FIXTURE_PYTHON="$2"
FIXTURE_BOOTSTRAP="$3"
python3() { "$FIXTURE_PYTHON" "$@"; }
curl() { printf '%s\n' "$FIXTURE_BOOTSTRAP"; }
fail() { printf '%s\n' "$*" >&2; exit 1; }
'''
        for packaged, running, expected in (
            (True, "2.5.2", 0),
            (True, "2.5.1", 1),
            (False, None, 0),
        ):
            with self.subTest(packaged=packaged, running=running):
                if not packaged:
                    (self.package / "server/version.py").unlink()
                response = {"platform": "ICeClass", "required": True}
                if running is not None:
                    response["version"] = running
                result = self.bash(harness + ready, self.package.as_posix(),
                                   Path(sys.executable).as_posix(), json.dumps(response))
                self.assertEqual(result.returncode, expected, result.stdout + result.stderr)
                if expected:
                    self.assertIn("did not report version 2.5.2", result.stderr)

    def test_installs_a_crlf_backup_helper_as_lf_and_runs_it_via_python_in_systemd(self):
        original = b"#!/usr/bin/env bash\r\nexit 0\r\n"
        self.write("server/database_backup.py", original)
        source = INSTALLER.read_text(encoding="utf-8")
        start = source.index("BACKUP_HELPER=/usr/local/sbin/iceclass-backup")
        end = source.index("cat > /etc/systemd/system/iceclass-backup.timer", start)
        install = source[start:end].replace("BACKUP_HELPER=/usr/local/sbin/iceclass-backup",
                                            'BACKUP_HELPER="$PWD/sbin/iceclass-backup"')
        install = install.replace("cat > /etc/systemd/system/iceclass-backup.service",
                                  'cat > "$PWD/etc/systemd/system/iceclass-backup.service"')
        harness = '''set -Eeuo pipefail
APP_DIR="$1"
mkdir -p sbin etc/systemd/system
chown() { [[ "$1" == root:root ]]; }
'''
        result = self.bash(harness + install, self.package.as_posix())
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual((self.root / "sbin/iceclass-backup").read_bytes(), original.replace(b"\r", b""))
        self.assertEqual((self.package / "server/database_backup.py").read_bytes(), original)
        service = (self.root / "etc/systemd/system/iceclass-backup.service").read_text(encoding="utf-8")
        self.assertIn("ExecStart=/usr/bin/python3 /usr/local/sbin/iceclass-backup daily "
                      "/var/lib/iceclass/iceclass.db /var/backups/iceclass/latest/daily\n", service)

    def stage_update_package(self):
        source = UPDATER.read_text(encoding="utf-8")
        validation = source[source.index("root = stage / 'ICeClass-server'"):source.index("for name in root.glob")]
        # Fixture only the stage files the update script checks for and serves.
        for relative in re.findall(r"'((?:server|web_controller)/[^']+)'", validation):
            if not (self.package / relative).exists():
                self.write(relative, b"# synthetic contents\n")
        helper = (ROOT / "server/database_backup.py").read_bytes()
        self.write("server/database_backup.py", helper.replace(b"\n", b"\r\n"))
        self.write("server/release-marker", b"new app")
        for relative in ("reading-calendar.js", "reading/integration.js", "reading/resources.js"):
            self.write("web_controller/" + relative, b"window.fixture = true;\n")
        archive = self.root / "server.zip"
        with zipfile.ZipFile(archive, "w") as package:
            for file in self.package.rglob("*"):
                if file.is_file() and file.name not in {"preview.py", "test_private.py", ".env", "credentials.dpapi"}:
                    package.write(file, "ICeClass-server/" + file.relative_to(self.package).as_posix())
        return archive

    def run_update(self, mode):
        archive = self.stage_update_package()
        for path, contents in {
            "opt/app/server/app.py": b"# old app\n",
            "opt/app/server/release-marker": b"old app",
            "opt/venv/bin/python": b"#!/usr/bin/env bash\n# old interpreter\n",
            "opt/downloads/ICeClass-classroom.zip": b"old downloads",
            "data/audio/first.wav": b"old audio",
            "data/banban-settings.json": b"old settings",
            "backups/latest/rollback/files.json": b"{}",
            "backups/latest/iceclass-20261201-032000/legacy-marker": b"legacy archive",
            "etc/iceclass.env": b"# fixture environment\n",
            "etc/systemd/system/iceclass.service": b"# fixture unit\n",
            "etc/systemd/system/iceclass.service.d/custom.conf": b"# fixture customization\n",
            "sbin/iceclass-backup-rolling": b"# legacy helper\n",
        }.items():
            target = self.root / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(contents)
        (self.root / "opt/venv/bin/python").chmod(0o755)
        with closing(sqlite3.connect(self.root / "data/iceclass.db")) as connection, connection:
            connection.execute("CREATE TABLE classes (id TEXT, name TEXT, enabled INTEGER)")
            connection.execute("INSERT INTO classes VALUES ('1', 'old class', 1)")

        if mode == "interrupted-upgrade":
            self.upgrade_drop_in.write_text("[Service]\nPrivateNetwork=yes\n", encoding="utf-8")

        source = UPDATER.read_text(encoding="utf-8")
        replacements = {
            "$EUID -eq 0 && ": "",
            "/opt/iceclass": '"$FIXTURE_ROOT"/opt',
            "/var/lib/iceclass": '"$FIXTURE_ROOT"/data',
            "/var/backups/iceclass": '"$FIXTURE_ROOT"/backups',
            "/usr/local/sbin/": '"$FIXTURE_ROOT"/sbin/',
            "/etc/": '"$FIXTURE_ROOT"/etc/',
            "/run/lock/iceclass-update.lock": '"$FIXTURE_ROOT"/maintenance.lock',
        }
        for name, replacement in replacements.items():
            source = source.replace(name, replacement)

        harness = r'''export FIXTURE_PYTHON=$3
export FIXTURE_MODE=$4
export FIXTURE_LOG="$PWD/commands.log"
WINDOWS_FIXTURE=$5
FIXTURE_ROOT=$PWD
DROP_IN="$PWD/etc/systemd/system/iceclass.service.d/zz-iceclass-upgrade-network.conf"
mkdir -p "$PWD/fixture-bin"
# The installed helper resolves python3 through its shebang, outside shell functions.
cat > "$PWD/fixture-bin/python3" <<'STUB'
#!/usr/bin/env bash
if [[ "$1" == */iceclass-backup ]]; then
    printf 'backup %s\n' "$2" >> "$FIXTURE_LOG"
    if [[ "$FIXTURE_MODE" == daily-failure && "$2" == daily ]]; then exit 10; fi
fi
exec "$FIXTURE_PYTHON" "$@"
STUB
chmod 0755 "$PWD/fixture-bin/python3"
export PATH="$PWD/fixture-bin:$PATH"
printf 'public\n' > "$PWD/configured-network"
printf 'public\n' > "$PWD/service-network"
if [[ "$WINDOWS_FIXTURE" == 1 ]]; then
    # The updater records a venv path for Python to read later. MSYS rewrites
    # arguments to native Python, but paths written into files need the same form.
    FIXTURE_ROOT=$(pwd -W)
    realpath() { cygpath -am "$(command realpath "$@")"; }
fi
flock() { :; }
chown() { :; }
install() {
    if [[ "$1" != -d ]]; then
        command install "$@"
        return $?
    fi
    shift
    if [[ "$1" == -o ]]; then shift 4; fi
    if [[ "$WINDOWS_FIXTURE" == 1 ]]; then
        command mkdir -p "${@:3}"
    else
        command install -d "$@"
    fi
}
ln() {
    if [[ "$WINDOWS_FIXTURE" == 1 && "$1" == "-s" ]]; then command cp -a "$3" "$4"; else command ln "$@"; fi
}
python3() {
    if [[ "$1" == "-m" && "$2" == "venv" ]]; then
        mkdir -p "$3/bin"
        cat > "$3/bin/python" <<'STUB'
#!/usr/bin/env bash
printf 'venv %s\n' "$*" >> "$FIXTURE_LOG"
if [[ "$FIXTURE_MODE" == pip-failure && "$3" == install ]]; then exit 9; fi
STUB
        chmod 0755 "$3/bin/python"
    else
        if [[ "$1" == */database_backup.py ]]; then
            printf 'backup %s\n' "$2" >> "$FIXTURE_LOG"
        fi
        "$FIXTURE_PYTHON" "$@"
    fi
}
fixture_write() {
    printf '%s audio' "$1" > "$PWD/data/audio/first.wav"
    printf '%s settings' "$1" > "$PWD/data/banban-settings.json"
    "$FIXTURE_PYTHON" -c "import sqlite3,sys; db=sqlite3.connect(sys.argv[1]); db.execute('UPDATE classes SET name=?', (sys.argv[2],)); db.commit()" "$PWD/data/iceclass.db" "$1 class"
}
fixture_client_write() {
    if [[ "$(cat "$PWD/service-network")" == public ]]; then
        printf 'client write: accepted\n' >> "$FIXTURE_LOG"
        fixture_write live
    else
        printf 'client write: blocked\n' >> "$FIXTURE_LOG"
    fi
}
systemctl() {
    printf 'systemctl %s\n' "$*" >> "$FIXTURE_LOG"
    case "$1" in
        daemon-reload)
            local scope=public
            if [[ -f "$DROP_IN" ]]; then
                grep -qx 'PrivateNetwork=yes' "$DROP_IN" || return 1
                grep -qx 'Type=exec' "$DROP_IN" || return 1
                grep -qx 'Restart=no' "$DROP_IN" || return 1
                grep -qx 'Environment=ICECLASS_UPGRADE_PROBE=1' "$DROP_IN" || return 1
                grep -q '^ExecStartPre=!' "$DROP_IN" || return 1
                grep -qF 'test "$$ICECLASS_UPGRADE_PROBE" = 1' "$DROP_IN" || return 1
                scope=isolated
            fi
            printf '%s\n' "$scope" > "$PWD/configured-network"
            ;;
        show)
            case "$2" in
                --property=PrivateNetwork)
                    if [[ "$(cat "$PWD/configured-network")" == isolated ]]; then
                        printf 'yes\n'
                    else
                        printf 'no\n'
                    fi
                    ;;
                --property=Type)
                    if [[ "$FIXTURE_MODE" == overridden-service-type ]]; then
                        printf 'simple\n'
                    else
                        printf 'exec\n'
                    fi
                    ;;
                --property=Restart) printf 'no\n' ;;
                --property=MainPID) printf '4321\n' ;;
                *) return 91 ;;
            esac
            ;;
        stop)
            if [[ "$FIXTURE_MODE" == stop-failure && "$(cat "$PWD/service-network")" == isolated ]]; then
                return 12
            fi
            if [[ "$FIXTURE_MODE" == shutdown-data-failure && "$(cat "$PWD/service-network")" == isolated ]]; then
                fixture_write candidate
            fi
            printf 'stopped\n' > "$PWD/service-network"
            ;;
        start)
            local scope=$(cat "$PWD/configured-network")
            local app=$(cat "$PWD/opt/app/server/release-marker")
            if [[ "$FIXTURE_MODE" == unexpected-host-network ]]; then scope=public; fi
            printf '%s\n' "$scope" > "$PWD/service-network"
            printf 'start %s: %s\n' "$app" "$scope" >> "$FIXTURE_LOG"
            if [[ "$app" == 'new app' ]]; then
                if [[ "$scope" == isolated && "$FIXTURE_MODE" =~ ^(health-failure|data-failure)$ ]]; then
                    fixture_write candidate
                fi
                fixture_client_write
            elif [[ "$FIXTURE_MODE" == probe-transport-failure && ! -f "$PWD/client-wrote-after-rollback" ]]; then
                fixture_client_write
                touch "$PWD/client-wrote-after-rollback"
            fi
            ;;
        is-active) [[ "$(cat "$PWD/service-network")" != stopped ]] ;;
        *) return 92 ;;
    esac
}
readlink() {
    if [[ "$1" == /proc/1/ns/net ]]; then
        printf 'net:[1]\n'
    elif [[ "$1" == /proc/4321/ns/net ]]; then
        if [[ "$(cat "$PWD/service-network")" == isolated ]]; then
            printf 'net:[4321]\n'
        else
            printf 'net:[1]\n'
        fi
    else
        command readlink "$@"
    fi
}
nsenter() {
    [[ "$*" == "--target 4321 --net -- curl "* && "$(cat "$PWD/service-network")" == isolated ]] || return 93
    shift 5
    IN_NAMESPACE=1 curl "$@"
}
sleep() { :; }
journalctl() { printf 'fixture service logs\n'; }
curl() {
    local resource= output= required=false version=2.5.2
    while (( $# )); do
        case "$1" in
            --noproxy|--max-time|-w) shift 2 ;;
            -o) output=$2; shift 2 ;;
            -fsS|-sS) shift ;;
            http://127.0.0.1:8865/*) resource=${1#http://127.0.0.1:8865/}; shift ;;
            *) printf 'Unexpected fixture curl argument: %q\n' "$1" >&2; return 94 ;;
        esac
    done
    local scope=$(cat "$PWD/service-network")
    [[ "$scope" == public || ( "$scope" == isolated && "${IN_NAMESPACE:-0}" == 1 ) ]] || return 7
    printf 'probe %s: %s\n' "$scope" "$resource" >> "$FIXTURE_LOG"
    if [[ "$resource" == api/bootstrap ]]; then
        if [[ "$FIXTURE_MODE" == daily-failure ]]; then
            printf '%s\n' '{"platform":"ICeClass","required":false}'
            return
        fi
        if [[ "$FIXTURE_MODE" == health-failure || ( "$FIXTURE_MODE" == public-health-failure && "$scope" == public ) ]]; then required=true; fi
        if [[ "$FIXTURE_MODE" == version-mismatch ]]; then version=2.5.1; fi
        printf '{"platform":"ICeClass","required":%s,"version":"%s"}\n' "$required" "$version"
    elif [[ "$resource" == api/session ]]; then
        if [[ "$FIXTURE_MODE" == probe-transport-failure ]]; then return 94; fi
        if [[ "$scope" == isolated && "$FIXTURE_MODE" != probe-gate-failure ]]; then
            printf '503'
        else
            printf '200'
        fi
    elif [[ "$FIXTURE_MODE" == static-failure && "$resource" == reading/resources.js ]]; then
        printf 'stale asset' > "$output"
    else
        cp "$PWD/opt/app/web_controller/$resource" "$output"
    fi
}
'''
        return self.bash(harness + source, archive.as_posix(), "2.5.2", Path(sys.executable).as_posix(),
                         mode, str(int(os.name == "nt")))

    @property
    def upgrade_drop_in(self):
        return self.root / "etc/systemd/system/iceclass.service.d/zz-iceclass-upgrade-network.conf"

    def assert_class_name(self, name):
        with closing(sqlite3.connect(self.root / "data/iceclass.db")) as connection:
            self.assertEqual(connection.execute("SELECT name FROM classes").fetchone(), (name,))

    def assert_previous_service_running(self):
        self.assertEqual((self.root / "opt/app/server/release-marker").read_bytes(), b"old app")
        self.assertEqual((self.root / "service-network").read_text().strip(), "public")
        self.assertFalse(self.upgrade_drop_in.exists())

    def test_failed_dependency_install_never_stops_service_or_changes_environment(self):
        result = self.run_update("pip-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("before stopping", result.stderr)
        commands = (self.root / "commands.log").read_text()
        self.assertIn("-m pip install", commands, result.stderr)
        self.assertNotIn("systemctl stop", commands)
        self.assertEqual((self.root / "opt/app/server/release-marker").read_bytes(), b"old app")
        self.assertIn("old interpreter", (self.root / "opt/venv/bin/python").read_text())

    def test_failed_release_restores_legacy_environment_database_and_files(self):
        result = self.run_update("health-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Previous release restarted", result.stderr)
        commands = (self.root / "commands.log").read_text()
        self.assertLess(commands.index("-m pip check"), commands.index("systemctl stop"))
        self.assertIn("client write: blocked", commands)
        self.assertNotIn("client write: accepted", commands)
        self.assertLess(commands.index("backup restore"), commands.index("start old app: public"))
        self.assert_previous_service_running()
        self.assertIn("old interpreter", (self.root / "opt/venv/bin/python").read_text())
        self.assertEqual((self.root / "opt/downloads/ICeClass-classroom.zip").read_bytes(), b"old downloads")
        self.assertEqual((self.root / "data/audio/first.wav").read_bytes(), b"old audio")
        self.assertEqual((self.root / "data/banban-settings.json").read_bytes(), b"old settings")
        self.assert_class_name("old class")

    def test_failed_database_verification_rolls_back_before_public_start(self):
        result = self.run_update("data-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Existing data changed", result.stderr)
        self.assert_previous_service_running()
        self.assert_class_name("old class")

    def test_checks_database_after_the_isolated_service_finishes_shutting_down(self):
        result = self.run_update("shutdown-data-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Existing data changed", result.stderr)
        self.assertNotIn("start new app: public", (self.root / "commands.log").read_text())
        self.assert_previous_service_running()
        self.assert_class_name("old class")

    def test_rejects_an_isolated_service_that_does_not_enable_the_application_gate(self):
        result = self.run_update("probe-gate-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Expected /api/session to return HTTP 503, got 200", result.stderr)
        self.assertNotIn("start new app: public", (self.root / "commands.log").read_text())
        self.assert_previous_service_running()

    def test_failed_probe_command_rolls_back_only_once(self):
        result = self.run_update("probe-transport-failure")
        self.assertEqual(result.returncode, 94, result.stdout + result.stderr)
        commands = (self.root / "commands.log").read_text()
        self.assertEqual(commands.count("backup restore"), 1, commands)
        self.assertEqual(commands.count("start old app: public"), 1, commands)
        self.assert_previous_service_running()
        self.assert_class_name("live class")

    def test_failed_static_check_rolls_back_before_public_start(self):
        result = self.run_update("static-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Previous release restarted", result.stderr)
        commands = (self.root / "commands.log").read_text()
        self.assertIn("probe isolated: reading/resources.js", commands)
        self.assertNotIn("start new app: public", commands)
        self.assert_previous_service_running()

    def test_failed_stop_retains_isolation_and_recovery_files(self):
        result = self.run_update("stop-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Automatic rollback incomplete", result.stderr)
        self.assertTrue(self.upgrade_drop_in.is_file())
        commands = (self.root / "commands.log").read_text()
        self.assertNotIn("backup restore", commands)
        self.assertNotIn("start new app: public", commands)
        recovery, = (self.root / "backups").glob("deploy-*")
        self.assertTrue((recovery / "databases/iceclass.db").is_file())

    def test_interrupted_upgrade_requires_recovery_before_retry(self):
        result = self.run_update("interrupted-upgrade")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("interrupted upgrade", result.stderr)
        self.assertTrue(self.upgrade_drop_in.is_file())
        self.assertFalse((self.root / "commands.log").exists())

    def test_overridden_probe_start_type_leaves_the_old_release_in_place(self):
        result = self.run_update("overridden-service-type")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("temporary systemd settings", result.stderr)
        commands = (self.root / "commands.log").read_text()
        self.assertNotIn("start new app", commands)
        self.assertNotIn("backup restore", commands)
        self.assert_previous_service_running()
        self.assert_class_name("old class")

    def test_unexpected_host_network_stops_candidate_and_retains_current_data(self):
        result = self.run_update("unexpected-host-network")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("candidate started on the host network", result.stderr)
        self.assertEqual((self.root / "service-network").read_text().strip(), "stopped")
        self.assertTrue(self.upgrade_drop_in.is_file())
        self.assertNotIn("backup restore", (self.root / "commands.log").read_text())
        self.assert_class_name("live class")

    def test_failed_public_health_check_preserves_writes_and_recovery_files(self):
        result = self.run_update("public-health-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("public activation failed", result.stderr)
        self.assertFalse(self.upgrade_drop_in.exists())
        commands = (self.root / "commands.log").read_text()
        self.assertLess(commands.index("client write: blocked"), commands.index("backup verify"))
        self.assertLess(commands.index("probe isolated: reading/resources.js"), commands.index("client write: accepted"))
        self.assertNotIn("backup restore", commands)
        self.assertNotIn("start old app", commands)
        self.assertEqual((self.root / "opt/app/server/release-marker").read_bytes(), b"new app")
        self.assert_class_name("live class")
        self.assertEqual((self.root / "data/audio/first.wav").read_bytes(), b"live audio")
        self.assertEqual((self.root / "data/banban-settings.json").read_bytes(), b"live settings")
        recovery, = (self.root / "backups").glob("deploy-*")
        with closing(sqlite3.connect(recovery / "databases/iceclass.db")) as connection:
            self.assertEqual(connection.execute("SELECT name FROM classes").fetchone(), ("old class",))

    def test_post_update_backup_failure_keeps_current_release_and_both_recovery_locations(self):
        # Legacy packages omit the module and the response field. The upgrade
        # still reaches the post-start backup step.
        (self.package / "server/version.py").unlink()
        result = self.run_update("daily-failure")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("passed public checks", result.stderr)
        self.assertEqual((self.root / "opt/app/server/release-marker").read_bytes(), b"new app")
        self.assert_class_name("live class")
        self.assertTrue((self.root / "backups/latest/rollback/files.json").is_file())
        report, = (self.root / "backups").glob("deploy-*")
        self.assertTrue((report / "databases/iceclass.db").is_file())
        self.assertTrue((report / "previous-venv-path.txt").is_file())

    def test_failed_version_check_rolls_back(self):
        result = self.run_update("version-mismatch")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("did not report version 2.5.2", result.stderr)
        self.assertIn("Previous release restarted", result.stderr)
        self.assert_previous_service_running()

    def test_direct_launch_upgrade_replaces_legacy_downloads_with_full_aliases(self):
        self.use_content_addressed_programs()
        program = self.package / "receiver_release/program-manifest.json"
        program.write_text(json.dumps({**json.loads(program.read_bytes()), "directLaunch": True}))
        result = self.run_update("success")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        downloads = self.root / "opt/downloads"
        generated = self.root / "opt/app/client-downloads"
        for kind in ("classroom", "teacher"):
            full = f"ICeClass-{kind}-offline.zip"
            legacy = f"ICeClass-{kind}.zip"
            self.assertFalse((generated / legacy).exists())
            self.assertEqual((downloads / full).read_bytes(), (generated / full).read_bytes())
            self.assertTrue((downloads / legacy).samefile(downloads / full))
        self.assertEqual((self.root / "backups/latest/rollback/downloads/ICeClass-classroom.zip").read_bytes(),
                         b"old downloads")

    def test_successful_upgrade_publishes_previous_environment_and_a_verified_daily_backup(self):
        self.use_content_addressed_programs()
        result = self.run_update("success")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        installed = self.root / "opt/app"
        self.assertFalse((installed / "receiver_release/ICeClass.exe").exists())
        self.assertFalse((installed / "desktop_release/ICeClass.Desktop.exe").exists())
        with zipfile.ZipFile(installed / "client-downloads/ICeClass-classroom-offline.zip") as archive:
            self.assertEqual(archive.read("ICeClass/教室端/ICeClass.exe"), b"MZ incremental core\x00receiver_release")
            for name in PAPER_SHEETS:
                self.assertEqual(archive.read(f"ICeClass/纸卡/{name}"), name.encode("utf-8"))
        self.assertFalse(self.upgrade_drop_in.exists())
        self.assertEqual((self.root / "etc/systemd/system/iceclass.service.d/custom.conf").read_bytes(),
                         b"# fixture customization\n")
        self.assert_class_name("live class")
        commands = (self.root / "commands.log").read_text()
        self.assertLess(commands.index("probe isolated: api/session"), commands.index("backup verify"))
        self.assertLess(commands.index("backup verify"), commands.index("start new app: public"))
        self.assertLess(commands.index("probe isolated: reading/resources.js"), commands.index("start new app: public"))
        self.assertLess(commands.index("probe public: api/session"), commands.index("backup daily"))
        latest = self.root / "backups/latest"
        rollback = latest / "rollback"
        self.assertEqual((rollback / "previous-app/server/release-marker").read_bytes(), b"old app")
        previous, = (self.root / "opt").glob("venv-before-*")
        self.assertTrue((rollback / "previous-venv-path.txt").read_text().strip().endswith(previous.name))
        self.assertTrue((rollback / "databases/iceclass.db").is_file())
        self.assertTrue((latest / "iceclass-20261201-032000/legacy-marker").is_file())
        snapshot, = (latest / "daily").glob("iceclass-*")
        self.assertTrue((snapshot / "iceclass.db").is_file())
        packaged_helper = (installed / "server/database_backup.py").read_bytes()
        self.assertTrue(packaged_helper.startswith(b"#!/usr/bin/env python3\r\n"))
        self.assertEqual((self.root / "sbin/iceclass-backup").read_bytes(), packaged_helper.replace(b"\r", b""))
        daily_unit = self.root / "etc/systemd/system/iceclass-backup.service.d/zz-iceclass-daily.conf"
        self.assertIn("\nExecStart=\nExecStart=/usr/bin/python3 ", daily_unit.read_text(encoding="utf-8"))
        self.assertEqual((self.root / "sbin/iceclass-backup-rolling").read_bytes(), b"# legacy helper\n")


if __name__ == "__main__":
    unittest.main()
