"""Verify release archives and boot the packaged backend in an isolated process."""
from __future__ import annotations

import argparse
import asyncio
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile

from github_release import verify_archive_index

SCHOOL_MANIFEST = 'ICeClass-school-downloads.json'
SCHOOL_SIGNATURE = 'ICeClass-school-downloads.sig'


def run_signer(*arguments):
    signer = Path(__file__).resolve().parent / 'UpdateSigning/UpdateSigning.csproj'
    subprocess.run([os.environ.get('ICECLASS_DOTNET') or 'dotnet', 'run', '--project', str(signer),
                    '-c', 'Release', '--no-launch-profile', '--', *map(str, arguments)], check=True, timeout=120)


def verify_signature(manifest):
    run_signer('verify-manifest', manifest, manifest.with_suffix('.sig'))


def verify_authenticode(*executables):
    if os.name != 'nt':
        raise RuntimeError('Authenticode release verification requires Windows and the Windows SDK')
    system = ctypes.create_unicode_buffer(32768)
    length = ctypes.WinDLL('kernel32', use_last_error=True).GetSystemDirectoryW(system, len(system))
    if not 0 < length < len(system):
        raise ctypes.WinError(ctypes.get_last_error())
    powershell = Path(system.value) / 'WindowsPowerShell/v1.0/powershell.exe'
    script = Path(__file__).resolve().with_name('release-authenticode.ps1')
    environment = os.environ.copy()
    environment.pop('PSMODULEPATH', None)
    subprocess.run([str(powershell), '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                    '-File', str(script), '-Operation', 'Verify', *map(str, executables)],
                   check=True, timeout=300, env=environment)


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verified_update_program(directory, plan, filename):
    entries = [item for item in plan['files'] if item['path'] == filename]
    if len(entries) != 1:
        raise ValueError(f'{directory.name}: expected one update entry for {filename}')
    entry = entries[0]
    digest = entry['sha256']
    if not re.fullmatch(r'[0-9a-f]{64}', digest):
        raise ValueError(f'{directory.name}: invalid update digest for {filename}')
    payload = directory / 'payloads' / digest
    if payload.stat().st_size != entry['size'] or sha256(payload) != digest:
        raise ValueError(f'{directory.name}: update payload differs from its plan for {filename}')
    return entry, payload


async def boot_packaged_server(root, version):
    # This process imports only the extracted modules, not the working tree.
    sys.path.insert(0, str(root / "server"))
    import app as service
    from aiohttp import ClientSession, web
    with tempfile.TemporaryDirectory(prefix="iceclass-package-db-") as database:
        application = service.create_app(Path(database) / "test.db", root / "receiver_release")
        assert "/api/island/device" in {route.resource.canonical for route in application.router.routes()}
        assert "/api/receiver/computer/stop" in {route.resource.canonical for route in application.router.routes()}
        runner = web.AppRunner(application)
        await runner.setup()
        try:
            site = web.TCPSite(runner, "127.0.0.1", 0)
            await site.start()
            port = site._server.sockets[0].getsockname()[1]
            async with ClientSession() as client:
                async with client.get(f"http://127.0.0.1:{port}/api/bootstrap") as response:
                    assert response.status == 200, await response.text()
                    status = await response.json()
                    assert status.get("platform") == "ICeClass"
                    if (root / 'server/version.py').is_file():
                        assert status.get("version") == version, "Packaged server reports the wrong version"
                async with client.get(f"http://127.0.0.1:{port}/api/island/device?deviceId=unbound") as response:
                    assert response.status == 401, await response.text()
                downloads = root / 'client-downloads'
                if (downloads / SCHOOL_MANIFEST).is_file():
                    for kind, filename in [('manifest', SCHOOL_MANIFEST), ('signature', SCHOOL_SIGNATURE)]:
                        async with client.get(f'http://127.0.0.1:{port}/api/client/download/{kind}') as response:
                            assert response.status == 200, await response.text()
                            assert await response.read() == (downloads / filename).read_bytes(), filename
        finally:
            await runner.cleanup()
    print("PASS extracted backend imports, database initialization, HTTP startup and island routes")


def verify(args):
    root, version = args.directory.resolve(), args.version
    checks, artifacts = [], []
    lightweight = tuple(map(int, version.split('.'))) >= (2, 5, 5)
    if args.require_authenticode and not lightweight:
        raise ValueError('Authenticode verification requires the full and lightweight Windows packages')
    kinds = ['windows-x64', 'server', 'classroom', 'desktop-windows-x64']
    if lightweight: kinds += ['classroom-offline', 'desktop-windows-x64-offline']
    if args.require_signatures:
        verify_signature(root / f'ICeClass-{version}-archives.json')
    for kind in kinds:
        path = root / f"ICeClass-{version}-{kind}.zip"
        with zipfile.ZipFile(path) as archive:
            assert archive.testzip() is None, path.name
            for name in archive.namelist():
                parts = Path(name.replace("\\", "/")).parts
                assert ".." not in parts and not Path(name).is_absolute(), name
                assert Path(name).name.lower() not in {"config.json", ".env", "iceclass.db", "island-settings.json", "banban-settings.json", "credentials.dpapi", "agents.md", "腾讯云api运维.md"}, name
        checks.append(path.name + ": CRC, safe paths and no machine binding/preferences")
        artifacts.append({"file": path.name, "size": path.stat().st_size, "sha256": sha256(path)})
    if args.require_signatures:
        verify_archive_index(root, version, [dict(name=item['file'], size=item['size'], sha256=item['sha256'])
                                             for item in artifacts])
        checks.append('pinned release key verifies the index for every packaged ZIP')
    with tempfile.TemporaryDirectory(prefix="iceclass-package-") as temporary:
        with zipfile.ZipFile(root / f"ICeClass-{version}-server.zip") as archive:
            archive.extractall(temporary)
        server = Path(temporary) / "ICeClass-server"
        if args.require_signatures:
            assert (server / 'server/version.py').is_file(), 'Signed package is missing the server version'
            verify_signature(server / 'receiver_release' / SCHOOL_MANIFEST)
            checks.append('pinned release key verifies the school download index')
        hashes = {}
        for directory, filename in [("receiver_release", "ICeClass.exe"), ("desktop_release", "ICeClass.Desktop.exe")]:
            if args.require_signatures:
                verify_signature(server / directory / 'update-plan.json')
                checks.append(directory + ': pinned release key verifies the packaged update plan')
            manifest = json.loads((server / directory / "manifest.json").read_text("utf-8-sig"))
            executable = server / directory / filename
            assert manifest["version"] == version, directory
            assert manifest["size"] == executable.stat().st_size, directory
            digest = sha256(executable)
            if manifest["sha256"] != digest:
                raise ValueError(f'{directory}: executable differs from its manifest')
            with executable.open('rb') as stream: assert stream.read(2) == b'MZ', filename
            hashes[filename] = digest
            checks.append(directory + ": version, size and executable checksum")
        voice_files = []
        runtime = None
        if lightweight:
            receiver_release = server / 'receiver_release'
            plan = json.loads((receiver_release / 'update-plan.json').read_text('utf-8-sig'))
            core, core_payload = verified_update_program(receiver_release, plan, 'ICeClass.exe')
            voice_files = [item for item in plan['files'] if item['path'] in (
                'VoiceResources/Asr/model.int8.onnx', 'VoiceResources/Asr/tokens.txt')]
            assert len(voice_files) == 2
            if tuple(map(int, version.split('.'))) >= (2, 5, 31):
                runtime = json.loads((receiver_release / 'program-manifest.json').read_text('utf-8-sig'))['webView2']
                update = next(item for item in plan['files'] if item['path'] == 'VoiceResources/WebView2-x64.cab')
                assert all(update[key] == runtime[key] for key in ('size', 'sha256')), 'WebView2 update metadata mismatch'
                cabinet = receiver_release / 'payloads' / update['sha256']
                assert cabinet.stat().st_size == runtime['size'] and sha256(cabinet) == runtime['sha256']
                checks.append('classroom update includes the installation package WebView2 cabinet')
        if args.require_authenticode:
            desktop_release = server / 'desktop_release'
            desktop_exe = desktop_release / 'ICeClass.Desktop.exe'
            desktop_plan = json.loads((desktop_release / 'update-plan.json').read_text('utf-8-sig'))
            desktop_entry, _ = verified_update_program(desktop_release, desktop_plan, desktop_exe.name)
            if desktop_entry['sha256'] != hashes[desktop_exe.name]:
                raise ValueError('Teacher update payload differs from the packaged teacher executable')
            core_exe = Path(temporary) / 'ICeClass.exe'
            shutil.copyfile(core_payload, core_exe)
            verify_authenticode(receiver_release / 'ICeClass.exe', core_exe, desktop_exe)
            checks.append('full classroom, classroom update core and teacher EXEs have trusted SHA256 Authenticode, the approved publisher and RFC 3161 timestamps')
        if tuple(map(int, version.split("."))) >= (2, 5, 1):
            for filename in ("install.ps1", "安装或升级.cmd", "program-manifest.json", "一步使用说明.txt"):
                assert (server / "receiver_release" / filename).is_file(), "server classroom download missing " + filename
            checks.append("server classroom download includes the installation and upgrade entry point")
        assert (server / "web_controller/island-admin.js").is_file()
        assert (server / "web_controller/island-ribbon.css").is_file()
        assert (server / "web_controller/banban-voice.js").is_file()
        assert (server / "web_controller/banban-voice.css").is_file()
        assert (server / "server/banban_speech.py").is_file()
        assert (server / "server/banban_math_speech.py").is_file()
        assert (server / "server/banban_operations.py").is_file()
        assert (server / "server/banban_vision.py").is_file()
        assert (server / "web_controller/banban-operations.js").is_file()
        assert (server / "web_controller/banban-operations.css").is_file()
        assert (server / "web_controller/island-schedule.js").is_file()
        for notice in ["THIRD_PARTY_NOTICES.md", "SenseVoice-MODEL-LICENSE.txt", "MeloTTS-LICENSE.txt", "SileroVAD-LICENSE.txt",
                       "sherpa-onnx-LICENSE.txt", "ONNXRuntime-LICENSE.txt", "3D-Speaker-LICENSE.txt"]:
            assert (server / "docs/licenses" / notice).is_file(), notice
        checks.append("voice sentence protocol, client assets and third-party notices are included")
        boot_root = server
        if tuple(map(int, version.split("."))) >= (2, 5, 1):
            # Run only the update script's Python package-preparation block.
            # No shell commands, service changes or deployment are performed.
            update_script = (server / "scripts/update-ubuntu.sh").read_text("utf-8-sig")
            command = '''python3 - "$PACKAGE" "$STAGE" "$VERSION" <<'PY'\n'''
            _, start, remainder = update_script.partition(command)
            preflight, end, _ = remainder.partition("\nPY\n")
            assert start and end, 'Missing Ubuntu package-preparation block'
            prepared = Path(temporary) / "server-download"
            prepared.mkdir()
            # Rebuilding all four client downloads includes the offline models and fixed runtimes.
            result = subprocess.run([sys.executable, "-c", preflight,
                str(root / f"ICeClass-{version}-server.zip"), str(prepared), version],
                capture_output=True, text=True, encoding="utf-8", timeout=600)
            assert result.returncode == 0, result.stdout + result.stderr
            download_root = prepared / 'ICeClass-server/client-downloads' if lightweight else prepared
            with zipfile.ZipFile(download_root / "ICeClass-classroom.zip") as download, \
                    zipfile.ZipFile(root / f"ICeClass-{version}-classroom.zip") as classroom:
                assert download.testzip() is None
                for filename in ("install.ps1", "安装或升级.cmd", "program-manifest.json", "一步使用说明.txt"):
                    name = "ICeClass/教室端/" + filename
                    assert download.read(name) == classroom.read(name), filename
            checks.append("Ubuntu preparation generates the same classroom installer and instructions without deploying")
            if lightweight:
                for public, release in [('classroom', 'classroom'), ('classroom-offline', 'classroom-offline'),
                                        ('teacher', 'desktop-windows-x64'), ('teacher-offline', 'desktop-windows-x64-offline')]:
                    with zipfile.ZipFile(download_root / f'ICeClass-{public}.zip') as generated, \
                            zipfile.ZipFile(root / f'ICeClass-{version}-{release}.zip') as packaged:
                        assert [(f.filename, f.file_size, f.CRC) for f in generated.infolist()] == [
                            (f.filename, f.file_size, f.CRC) for f in packaged.infolist()], release
                checks.append('Ubuntu preparation regenerates all four identical client package contents')
            if args.require_signatures:
                for filename in (SCHOOL_MANIFEST, SCHOOL_SIGNATURE):
                    assert (download_root / filename).read_bytes() == (server / 'receiver_release' / filename).read_bytes(), filename
                for kind in ('classroom', 'classroom-offline', 'teacher', 'teacher-offline'):
                    run_signer('verify-school-archive', download_root / SCHOOL_MANIFEST, download_root / SCHOOL_SIGNATURE,
                               version, download_root / f'ICeClass-{kind}.zip')
                checks.append('all four regenerated school downloads pass the public installer verification command')
                boot_root = prepared / 'ICeClass-server'
        result = subprocess.run([sys.executable, str(Path(__file__).resolve()), "--server-root", str(boot_root), "--version", version],
            cwd=temporary, capture_output=True, text=True, encoding="utf-8", timeout=40)
        assert result.returncode == 0, result.stdout + result.stderr
        checks.append("extracted backend imports, initializes a fresh database and serves authenticated island routes")
        if args.require_signatures:
            checks.append('school HTTP download endpoints serve the original detached manifest and signature')
        clients = [("classroom", "ICeClass.exe"), ("desktop-windows-x64", "ICeClass.Desktop.exe"),
                   ("windows-x64", "ICeClass.exe"), ("windows-x64", "ICeClass.Desktop.exe")]
        if lightweight: clients += [('classroom-offline', 'ICeClass.exe'), ('desktop-windows-x64-offline', 'ICeClass.Desktop.exe')]
        for kind, filename in clients:
            with zipfile.ZipFile(root / f"ICeClass-{version}-{kind}.zip") as archive:
                names = [name for name in archive.namelist() if name.endswith("/" + filename)]
                if len(names) != 1:
                    raise ValueError(f'{kind}: expected one {filename}')
                expected = core['sha256'] if lightweight and kind == 'classroom' else hashes[filename]
                with archive.open(names[0]) as stream:
                    if hashlib.file_digest(stream, 'sha256').hexdigest() != expected:
                        raise ValueError(f'{kind}: {filename} differs from the verified executable')
                directory = names[0].rsplit('/', 1)[0] + '/'
                if filename == "ICeClass.exe" and tuple(map(int, version.split("."))) >= (2, 5, 1):
                    directory = names[0].rsplit("/", 1)[0] + "/"
                    install = archive.read(directory + "install.ps1")
                    assert install.startswith(b"\xef\xbb\xbf"), "Windows PowerShell installer requires UTF-8 BOM"
                    assert b"powershell.exe" in archive.read(directory + "安装或升级.cmd")
                    manifest = json.loads(archive.read(directory + "program-manifest.json").decode("utf-8-sig"))
                    assert tuple(map(int, manifest["version"].split(".")))[:3] == tuple(map(int, version.split(".")))
                    assert manifest["size"] == archive.getinfo(names[0]).file_size
                    assert manifest["sha256"] == expected
                    if runtime is not None:
                        assert manifest.get('webView2') == (None if kind == 'classroom' else runtime), kind
                    if 'webView2' in manifest:
                        assert kind != 'classroom', 'Lightweight classroom includes a runtime prerequisite'
                        cabinet_name = directory + 'WebView2-x64.cab'
                        assert archive.getinfo(cabinet_name).file_size == manifest['webView2']['size']
                        with archive.open(cabinet_name) as stream:
                            assert hashlib.file_digest(stream, 'sha256').hexdigest() == manifest['webView2']['sha256']
                    checks.append(kind + ": classroom installer encoding, entry point and verified program manifest")
                if lightweight and filename == 'ICeClass.Desktop.exe':
                    assert 'install-voice-resources.ps1' in archive.read(directory + 'install.ps1').decode('utf-8-sig')
                    assert directory + 'install-voice-resources.ps1' in archive.namelist()
                    if kind in ('windows-x64', 'desktop-windows-x64-offline'):
                        manifest = json.loads(archive.read(directory + 'voice-resources.json').decode('utf-8-sig'))
                        assert sorted(manifest['files'], key=lambda f: f['path']) == sorted([
                            {key: item[key] for key in ('path', 'size', 'sha256')} for item in voice_files], key=lambda f: f['path'])
                        for item in voice_files:
                            name = directory + item['path']
                            assert archive.getinfo(name).file_size == item['size']
                            with archive.open(name) as stream:
                                assert hashlib.file_digest(stream, 'sha256').hexdigest() == item['sha256']
                        checks.append(kind + ': complete, verified teacher ASR resources and installer')
                    else:
                        assert not any('/VoiceResources/' in name for name in archive.namelist())
                        checks.append(kind + ': lightweight teacher package contains no models')
            checks.append(kind + ": client executable matches server update manifest")
    report = {"version": version, "checks": checks, "artifacts": artifacts, "executables": hashes}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    for check in checks:
        print("PASS " + check)
    print(f"Verified {version} archives; {args.output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--directory", type=Path, default=Path(__file__).resolve().parent.parent / "dist/release")
    parser.add_argument("--version", default="2.4.0")
    parser.add_argument("--require-signatures", action="store_true")
    parser.add_argument("--require-authenticode", action="store_true")
    parser.add_argument("--output", type=Path, default=Path("output/release-verification.json"))
    parser.add_argument("--server-root", type=Path, help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.server_root:
        asyncio.run(boot_packaged_server(args.server_root, args.version))
    else:
        verify(args)
