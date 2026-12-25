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
import runpy
import subprocess
import sys
import tempfile
import zipfile

from github_release import verify_archive_index

SCHOOL_MANIFEST = 'ICeClass-school-downloads.json'
SCHOOL_SIGNATURE = 'ICeClass-school-downloads.sig'
CLASSROOM_EXE = 'ICeClass.exe'
DESKTOP_EXE = 'ICeClass.Desktop.exe'
BOOTH_PATH = 'VoiceResources/VideoBooth.zip'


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
    if not isinstance(digest, str) or not re.fullmatch(r'[0-9a-f]{64}', digest):
        raise ValueError(f'{directory.name}: invalid update digest for {filename}')
    payload = directory / 'payloads' / digest
    if payload.stat().st_size != entry['size'] or sha256(payload) != digest:
        raise ValueError(f'{directory.name}: update payload differs from its plan for {filename}')
    return entry, payload


def verified_video_booth(release, entries, install, *, require_signature):
    booth = install.get('videoBooth')
    entry = entries.get(BOOTH_PATH)
    if booth is None and entry is None and not require_signature:
        return None
    if (not isinstance(booth, dict) or entry is None
            or any(booth.get(key) != entry[key] for key in ('sha256', 'size'))):
        raise ValueError('VideoBooth does not match the classroom update plan')
    digest = booth['sha256']
    if not isinstance(digest, str) or not re.fullmatch(r'[0-9a-f]{64}', digest):
        raise ValueError('Invalid VideoBooth update digest')
    payload = release / 'payloads' / digest
    if payload.stat().st_size != booth['size'] or sha256(payload) != digest:
        raise ValueError('VideoBooth update payload checksum or size mismatch')
    if require_signature:
        receipt = release / 'VideoBooth.json'
        signature = release / 'VideoBooth.sig'
        run_signer('verify-video-booth', receipt, signature, 'win-x64', payload)
        signed = json.loads(receipt.read_text('utf-8-sig'))
        if signed['sha256'].lower() != digest or any(signed[key] != booth[key] for key in ('version', 'size')):
            raise ValueError('VideoBooth install metadata differs from the signed receipt')
    return booth


def verify_archive_file(archive, name, metadata):
    if archive.namelist().count(name) != 1 or archive.getinfo(name).file_size != metadata['size']:
        raise ValueError(f'{archive.filename}: missing or incorrect size for {name}')
    with archive.open(name) as stream:
        if hashlib.file_digest(stream, 'sha256').hexdigest() != metadata['sha256']:
            raise ValueError(f'{archive.filename}: checksum mismatch for {name}')


def verify_classroom_voice(archive, directory, manifest, voice, *, offline):
    if manifest.get('offlineVoice', False) is not offline:
        raise ValueError(f'{archive.filename}: incorrect classroom offline voice mode')
    prefix = directory + 'VoiceResources/'
    separate = {directory + BOOTH_PATH}
    if offline and manifest.get('directLaunch') is True:
        separate.add(prefix + 'WebView2-x64.cab')
    actual = {name for name in archive.namelist()
              if name.startswith(prefix) and not name.endswith('/') and name not in separate}
    expected = {directory + path for path in voice} if offline else set()
    if actual != expected:
        raise ValueError(f'{archive.filename}: unexpected or missing classroom voice resources')
    if offline:
        for path, metadata in voice.items():
            verify_archive_file(archive, directory + path, metadata)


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
    release_version = tuple(map(int, version.split('.')))
    lightweight = release_version >= (2, 5, 5)
    full_only = release_version >= (2, 5, 46)
    if args.require_authenticode and not lightweight:
        raise ValueError('Authenticode verification requires Windows packages with offline resources')
    packages = {} if full_only else {'classroom': 'classroom', 'teacher': 'desktop-windows-x64'}
    if lightweight:
        packages.update({'classroom-offline': 'classroom-offline', 'teacher-offline': 'desktop-windows-x64-offline'})
    kinds = ['windows-x64', 'server', *packages.values()]
    if full_only and any((root / f'ICeClass-{version}-{kind}.zip').exists() for kind in ('classroom', 'desktop-windows-x64')):
        raise ValueError('Unexpected lightweight client package in release directory')
    if args.require_signatures:
        verify_signature(root / f'ICeClass-{version}-archives.json')
    for kind in kinds:
        path = root / f"ICeClass-{version}-{kind}.zip"
        with zipfile.ZipFile(path) as archive:
            assert archive.testzip() is None, path.name
            names = archive.namelist()
            if len(names) != len(set(names)):
                raise ValueError(f'{path.name}: contains duplicate ZIP entries')
            for name in names:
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
        receiver_release = server / 'receiver_release'
        install_path = receiver_release / 'program-manifest.json'
        classroom_install = json.loads(install_path.read_text('utf-8-sig')) if install_path.is_file() else {}
        direct_launch = classroom_install.get('directLaunch') is True
        if full_only and not direct_launch:
            raise ValueError('This release requires complete direct-launch clients')
        addressed = classroom_install.get('offlineVoice') is True or not (receiver_release / CLASSROOM_EXE).exists()
        hashes = {}
        executables = {}
        for directory, filename in [('receiver_release', CLASSROOM_EXE), ('desktop_release', DESKTOP_EXE)]:
            release = server / directory
            plan_path = release / 'update-plan.json'
            if args.require_signatures:
                verify_signature(plan_path)
                checks.append(directory + ': pinned release key verifies the packaged update plan')
            manifest = json.loads((release / "manifest.json").read_text("utf-8-sig"))
            digest = manifest['sha256']
            if not isinstance(digest, str) or not re.fullmatch(r'[0-9a-f]{64}', digest):
                raise ValueError(f'{directory}: invalid executable digest')
            executable = release / filename
            if addressed:
                if executable.exists():
                    raise ValueError(f'{directory}: duplicate loose executable {filename}')
                executable = release / 'payloads' / digest
            assert manifest["version"] == version, directory
            assert manifest["size"] == executable.stat().st_size, directory
            if sha256(executable) != digest:
                raise ValueError(f'{directory}: executable differs from its manifest')
            with executable.open('rb') as stream: assert stream.read(2) == b'MZ', filename
            hashes[filename] = digest
            executables[filename] = executable
            checks.append(directory + ": version, size and executable checksum")
            if lightweight and (addressed or filename == CLASSROOM_EXE or args.require_authenticode):
                update_plan = json.loads(plan_path.read_text('utf-8-sig'))
                entry, update_executable = verified_update_program(release, update_plan, filename)
                if (addressed or filename == DESKTOP_EXE) and any(entry[key] != manifest[key] for key in ('sha256', 'size')):
                    client = 'Classroom' if filename == CLASSROOM_EXE else 'Teacher'
                    raise ValueError(f'{client} update payload differs from the packaged executable')
                if addressed and update_plan['version'] != version:
                    raise ValueError(f'{directory}: update plan version differs from the package')
                if filename == CLASSROOM_EXE:
                    plan, core, core_payload = update_plan, entry, update_executable
        voice_files = []
        runtime = None
        if lightweight:
            voice_files = [item for item in plan['files'] if item['path'] in (
                'VoiceResources/Asr/model.int8.onnx', 'VoiceResources/Asr/tokens.txt')]
            assert len(voice_files) == 2
            if tuple(map(int, version.split('.'))) >= (2, 5, 31):
                runtime = classroom_install['webView2']
                update = next(item for item in plan['files'] if item['path'] == 'VoiceResources/WebView2-x64.cab')
                assert all(update[key] == runtime[key] for key in ('size', 'sha256')), 'WebView2 update metadata mismatch'
                cabinet = receiver_release / 'payloads' / update['sha256']
                assert cabinet.stat().st_size == runtime['size'] and sha256(cabinet) == runtime['sha256']
                checks.append('classroom update includes the installation package WebView2 cabinet')
        if args.require_authenticode:
            inputs = [(executables[CLASSROOM_EXE], CLASSROOM_EXE)]
            if not addressed:
                inputs.append((core_payload, 'ICeClass-core.exe'))
            inputs.append((executables[DESKTOP_EXE], DESKTOP_EXE))
            programs = []
            for source, name in inputs:
                # The Authenticode verifier requires .exe names. Link within the temporary tree.
                if source.suffix.lower() != '.exe':
                    named = Path(temporary) / name
                    os.link(source, named)
                    source = named
                programs.append(source)
            verify_authenticode(*programs)
            checks.append('classroom and teacher EXEs have trusted SHA256 Authenticode, the approved publisher and RFC 3161 timestamps')
        booth = None
        classroom_voice = {}
        if lightweight:
            entries = {item['path']: item for item in plan['files']}
            booth = verified_video_booth(receiver_release, entries, classroom_install,
                                         require_signature=addressed and args.require_signatures)
            if addressed:
                archive_generator = runpy.run_path(str(Path(__file__).resolve().with_name('create-client-archives.py')))
                offline = archive_generator['offline_voice_files'](receiver_release, entries)
                classroom_voice = {path: entries[path] for path in offline}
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
            # Rebuild downloads including the offline models and fixed runtimes.
            result = subprocess.run([sys.executable, "-c", preflight,
                str(root / f"ICeClass-{version}-server.zip"), str(prepared), version],
                capture_output=True, text=True, encoding="utf-8", timeout=600)
            assert result.returncode == 0, result.stdout + result.stderr
            download_root = prepared / 'ICeClass-server/client-downloads' if lightweight else prepared
            sample = 'classroom-offline' if full_only else 'classroom'
            with zipfile.ZipFile(download_root / f"ICeClass-{sample}.zip") as download, \
                    zipfile.ZipFile(root / f"ICeClass-{version}-{sample}.zip") as classroom:
                assert download.testzip() is None
                files = ["program-manifest.json", "一步使用说明.txt"]
                if not full_only:
                    files += ["install.ps1", "安装或升级.cmd"]
                for filename in files:
                    name = "ICeClass/教室端/" + ("Resources/" if full_only else "") + filename
                    assert download.read(name) == classroom.read(name), filename
            checks.append("Ubuntu preparation generates the same classroom installer and instructions without deploying")
            if lightweight:
                assert {p.name for p in download_root.glob('*.zip')} == {f'ICeClass-{k}.zip' for k in packages}
                for public, release in packages.items():
                    with zipfile.ZipFile(download_root / f'ICeClass-{public}.zip') as generated, \
                            zipfile.ZipFile(root / f'ICeClass-{version}-{release}.zip') as packaged:
                        assert [(f.filename, f.file_size, f.CRC) for f in generated.infolist()] == [
                            (f.filename, f.file_size, f.CRC) for f in packaged.infolist()], release
                checks.append('Ubuntu preparation regenerates identical client package contents')
            if args.require_signatures:
                for filename in (SCHOOL_MANIFEST, SCHOOL_SIGNATURE):
                    assert (download_root / filename).read_bytes() == (server / 'receiver_release' / filename).read_bytes(), filename
                for kind in packages:
                    run_signer('verify-school-archive', download_root / SCHOOL_MANIFEST, download_root / SCHOOL_SIGNATURE,
                               version, download_root / f'ICeClass-{kind}.zip')
                checks.append('all regenerated school downloads pass the public installer verification command')
                boot_root = prepared / 'ICeClass-server'
        result = subprocess.run([sys.executable, str(Path(__file__).resolve()), "--server-root", str(boot_root), "--version", version],
            cwd=temporary, capture_output=True, text=True, encoding="utf-8", timeout=40)
        assert result.returncode == 0, result.stdout + result.stderr
        checks.append("extracted backend imports, initializes a fresh database and serves authenticated island routes")
        if args.require_signatures:
            checks.append('school HTTP download endpoints serve the original detached manifest and signature')
        clients = [('windows-x64', CLASSROOM_EXE), ('windows-x64', DESKTOP_EXE)]
        clients += [(kind, CLASSROOM_EXE if kind.startswith('classroom') else DESKTOP_EXE) for kind in packages.values()]
        for kind, filename in clients:
            with zipfile.ZipFile(root / f"ICeClass-{version}-{kind}.zip") as archive:
                names = [name for name in archive.namelist() if name.endswith("/" + filename)]
                if len(names) != 1:
                    raise ValueError(f'{kind}: expected one {filename}')
                expected = core['sha256'] if lightweight and not addressed and kind == 'classroom' else hashes[filename]
                with archive.open(names[0]) as stream:
                    if hashlib.file_digest(stream, 'sha256').hexdigest() != expected:
                        raise ValueError(f'{kind}: {filename} differs from the verified executable')
                directory = names[0].rsplit('/', 1)[0] + '/'
                direct = direct_launch and (kind == 'windows-x64' or kind.endswith('-offline'))
                if direct:
                    members = [name[len(directory):] for name in archive.namelist() if name.startswith(directory)]
                    if {item.split('/')[0] for item in members if item} != {filename, 'Resources'} or any(
                            item.lower().endswith(('.cmd', '.bat', '.ps1')) for item in members):
                        raise ValueError(f'{kind}: expected one EXE and Resources, no installation scripts')
                    directory += 'Resources/'
                    if 'maintenance' in classroom_install:
                        if any(name.rsplit('/', 1)[-1] == '重置与卸载.exe' and not name.endswith('/Resources/重置与卸载.exe')
                               for name in archive.namelist()):
                            raise ValueError(f'{kind}: maintenance helper must stay inside Resources')
                        verify_archive_file(archive, directory + '重置与卸载.exe', classroom_install['maintenance'])
                    verify_archive_file(archive, directory + 'VoiceResources/WebView2-x64.cab', runtime)
                    checks.append(kind + ': direct EXE and pinned fixed WebView2 for ' + filename)
                if filename == "ICeClass.exe" and tuple(map(int, version.split("."))) >= (2, 5, 1):
                    if not direct:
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
                        cabinet_name = directory + ('VoiceResources/' if direct else '') + 'WebView2-x64.cab'
                        assert archive.getinfo(cabinet_name).file_size == manifest['webView2']['size']
                        with archive.open(cabinet_name) as stream:
                            assert hashlib.file_digest(stream, 'sha256').hexdigest() == manifest['webView2']['sha256']
                    if lightweight:
                        if manifest.get('videoBooth') != booth:
                            raise ValueError(f'{kind}: VideoBooth metadata differs from the release')
                        if booth is not None:
                            verify_archive_file(archive, directory + BOOTH_PATH, booth)
                            checks.append(kind + ': VideoBooth matches the verified server payload')
                    if addressed:
                        verify_classroom_voice(archive, directory, manifest, classroom_voice, offline=kind != 'classroom')
                        if args.require_signatures:
                            signed_names = ('update-plan.json', 'update-plan.sig')
                            if kind == 'windows-x64' or direct:
                                signed_names += ('VideoBooth.json', 'VideoBooth.sig')
                            for name in signed_names:
                                if archive.read(directory + name) != (receiver_release / name).read_bytes():
                                    raise ValueError(f'{kind}: classroom installer has different {name}')
                    checks.append(kind + ': classroom entry point and verified program manifest')
                if lightweight and filename == 'ICeClass.Desktop.exe':
                    if not direct:
                        assert 'install-voice-resources.ps1' in archive.read(directory + 'install.ps1').decode('utf-8-sig')
                        assert directory + 'install-voice-resources.ps1' in archive.namelist()
                    if kind in ('windows-x64', 'desktop-windows-x64-offline'):
                        manifest = json.loads(archive.read(directory + 'voice-resources.json').decode('utf-8-sig'))
                        assert sorted(manifest['files'], key=lambda f: f['path']) == sorted([
                            {key: item[key] for key in ('path', 'size', 'sha256')} for item in voice_files], key=lambda f: f['path'])
                        shared_classroom = addressed and kind == 'windows-x64' and not direct
                        if manifest.get('sharedClassroom', False) is not shared_classroom:
                            raise ValueError(f'{kind}: incorrect teacher voice resource source')
                        if shared_classroom:
                            if any(name.startswith(directory + 'VoiceResources/') for name in archive.namelist()):
                                raise ValueError(f'{kind}: duplicate teacher voice resources')
                        else:
                            for item in voice_files:
                                verify_archive_file(archive, directory + item['path'], item)
                        checks.append(kind + ': complete, verified teacher ASR resources')
                    else:
                        assert not any('/VoiceResources/' in name for name in archive.namelist())
                        checks.append(kind + ': lightweight teacher package contains no models')
            checks.append(f'{kind}: {filename} matches the verified server executable')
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
