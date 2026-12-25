"""Create complete client ZIPs; reproduce legacy installers only for old releases."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re
import zipfile


ARCHIVE_KINDS = ('classroom', 'classroom-offline', 'teacher', 'teacher-offline')
SCHOOL_MANIFEST = 'ICeClass-school-downloads.json'
SCHOOL_SIGNATURE = 'ICeClass-school-downloads.sig'
VOICE_MANIFESTS = ('manifest.json', 'Asr/manifest.json', 'Tts/manifest.json', 'Vad/manifest.json', 'Speaker/manifest.json')
BOOTH_PATH = 'VoiceResources/VideoBooth.zip'
BOOTH_RECEIPTS = ('VideoBooth.json', 'VideoBooth.sig')
RUNTIME_PATH = 'VoiceResources/WebView2-x64.cab'


def verified(path, metadata):
    if path.is_symlink() or not path.is_file() or path.stat().st_size != metadata['size']:
        raise ValueError(f'Missing or invalid client payload: {path.name}')
    with path.open('rb') as stream:
        if hashlib.file_digest(stream, 'sha256').hexdigest() != metadata['sha256']:
            raise ValueError(f'Client payload checksum mismatch: {path.name}')
    return path


def payload(root, metadata, legacy_program=None):
    digest = metadata.get('sha256')
    if not isinstance(digest, str) or re.fullmatch('[0-9a-f]{64}', digest) is None:
        raise ValueError('Invalid client payload checksum')
    path = root / 'payloads' / digest
    if legacy_program and not path.exists() and not path.is_symlink():
        path = root / legacy_program
    return verified(path, metadata)


def offline_voice_files(root, entries):
    voice = {}
    for name in VOICE_MANIFESTS:
        path = 'VoiceResources/' + name
        entry = entries.get(path)
        if entry is None:
            raise ValueError(f'Missing offline voice manifest: {name}')
        source = payload(root, entry)
        voice[path] = source
        manifest = json.loads(source.read_text('utf-8-sig'))
        files = manifest.get('parts') or manifest.get('files')
        if not isinstance(files, list) or not files:
            raise ValueError(f'Invalid offline voice manifest: {name}')
        for file in files:
            filename = file['name']
            if not isinstance(filename, str) or re.fullmatch(r'[a-zA-Z0-9][a-zA-Z0-9_.-]*', filename) is None:
                raise ValueError(f'Invalid offline voice filename: {filename!r}')
            asset = path.rsplit('/', 1)[0] + '/' + filename
            metadata = entries.get(asset)
            if (metadata is None or asset in voice or filename.endswith('.') or
                    any(metadata[key] != file[key] for key in ('size', 'sha256'))):
                raise ValueError(f'Offline voice resource does not match the update plan: {asset}')
            voice[asset] = payload(root, metadata)
    return voice


def describe_archives(output: Path, version: str, kinds):
    archives = []
    for kind in kinds:
        name = f'ICeClass-{kind}.zip'
        files = []
        with zipfile.ZipFile(output / name) as archive:
            for entry in sorted(archive.infolist(), key=lambda entry: entry.filename):
                with archive.open(entry) as stream:
                    files.append({'name': entry.filename, 'size': entry.file_size,
                                  'sha256': hashlib.file_digest(stream, 'sha256').hexdigest()})
        archives.append({'name': name, 'files': files})
    return {'schema': 1, 'purpose': 'iceclass-school-downloads', 'version': version, 'archives': archives}


def create_archives(root: Path, output: Path, *, write_manifest: bool = False):
    receiver, teacher = root / 'receiver_release', root / 'desktop_release'
    manifest_path, signature_path = (receiver / name for name in (SCHOOL_MANIFEST, SCHOOL_SIGNATURE))
    signed = not write_manifest and any(path.exists() or path.is_symlink() for path in (manifest_path, signature_path))
    if signed and not all(path.is_file() and not path.is_symlink() for path in (manifest_path, signature_path)):
        raise ValueError('Incomplete school download signature files')
    plan_path, plan_signature = (receiver / name for name in ('update-plan.json', 'update-plan.sig'))
    plan = json.loads(plan_path.read_text('utf-8-sig'))
    entries = {entry['path']: entry for entry in plan['files']}
    if len({entry['path'].casefold() for entry in plan['files']}) != len(plan['files']):
        raise ValueError('Duplicate classroom update payload path')
    core = entries['ICeClass.exe']
    classroom_manifest = json.loads((receiver / 'manifest.json').read_text('utf-8-sig'))
    teacher_manifest = json.loads((teacher / 'manifest.json').read_text('utf-8-sig')) if teacher.exists() else None
    teacher_plan = json.loads((teacher / 'update-plan.json').read_text('utf-8-sig')) if teacher_manifest is not None else None
    if classroom_manifest['version'] != plan['version'] or (teacher_manifest is not None and teacher_manifest['version'] != teacher_plan['version']):
        raise ValueError('Client release versions do not match')
    install_manifest = receiver / 'program-manifest.json'
    install = json.loads(install_manifest.read_text('utf-8-sig')) if install_manifest.is_file() else {}
    external_voice = all(classroom_manifest[key] == core[key] for key in ('size', 'sha256'))
    if install.get('offlineVoice') is True and not external_voice:
        raise ValueError('Offline classroom and updates must use the same EXE')
    lightweight = payload(receiver, core)
    full = lightweight if external_voice else payload(receiver, classroom_manifest, 'ICeClass.exe')
    voice = offline_voice_files(receiver, entries) if external_voice else {}
    has_plan_signature = plan_signature.exists() or plan_signature.is_symlink()
    if external_voice and (has_plan_signature or write_manifest or signed):
        if plan_path.is_symlink() or plan_signature.is_symlink() or not plan_signature.is_file():
            raise ValueError('Missing classroom update-plan signature')
    runtime_metadata = install.get('webView2')
    booth_metadata = install.get('videoBooth')
    booth_item = entries.get(BOOTH_PATH)
    booth = None
    if booth_item is not None or booth_metadata is not None:
        if (not isinstance(booth_metadata, dict) or booth_item is None or
                any(booth_item.get(key) != booth_metadata.get(key) for key in ('sha256', 'size'))):
            raise ValueError('VideoBooth update payload does not match the installation manifest')
        booth = payload(receiver, booth_metadata)
    receipts = tuple(receiver / name for name in BOOTH_RECEIPTS)
    if (external_voice and has_plan_signature) or any(path.exists() or path.is_symlink() for path in receipts):
        if booth is None or any(path.is_symlink() or not path.is_file() or not path.stat().st_size for path in receipts):
            raise ValueError('Missing VideoBooth ZIP or signed receipt files')
        receipt = json.loads(receipts[0].read_text('utf-8-sig'))
        if (receipt.get('sha256', '').lower() != booth_metadata['sha256'] or
                any(receipt.get(key) != booth_metadata.get(key) for key in ('size', 'version'))):
            raise ValueError('VideoBooth receipt does not match the installation manifest')
    else:
        receipts = ()
    runtime = None
    runtime_item = entries.get(RUNTIME_PATH)
    if runtime_item is not None:
        if (runtime_metadata is None
                or any(runtime_item[key] != runtime_metadata[key] for key in ('sha256', 'size'))):
            raise ValueError('WebView2 update payload does not match the installation manifest')
        runtime = payload(receiver, runtime_metadata)
    elif runtime_metadata:
        runtime = verified(receiver / 'WebView2-x64.cab', runtime_metadata)
    if external_voice and has_plan_signature and (booth is None or runtime_item is None):
        raise ValueError('The signed classroom release requires VideoBooth and the fixed WebView2 payload')
    teacher_app = payload(teacher, teacher_manifest, 'ICeClass.Desktop.exe') if teacher_manifest is not None else None
    if (write_manifest or signed) and teacher_app is None:
        raise ValueError('The school download manifest requires both clients')
    models = []
    kinds = ARCHIVE_KINDS if teacher_app is not None else ARCHIVE_KINDS[:2]
    if teacher_app is not None:
        for name in ('model.int8.onnx', 'tokens.txt'):
            path = 'VoiceResources/Asr/' + name
            item = entries[path]
            models.append((item, voice.get(path) or payload(receiver, item)))
    direct_launch = install.get('directLaunch') is True
    maintenance = None
    if direct_launch and 'maintenance' in install:
        maintenance = verified(receiver / '重置与卸载.exe', install['maintenance'])
    if direct_launch:
        kinds = tuple(kind for kind in kinds if kind.endswith('-offline'))
    if direct_launch and (not external_voice or runtime_item is None):
        raise ValueError('Direct launch requires voice resources and a verified fixed WebView2 cabinet')
    sheets = root / 'docs' / '纸卡'
    if not sheets.is_dir():
        sheets = receiver / '纸卡'
    output.mkdir(parents=True, exist_ok=True)
    for kind in kinds:
        offline = kind.endswith('-offline')
        classroom = kind.startswith('classroom')
        direct = offline and direct_launch
        destination = output / f'ICeClass-{kind}.zip'
        temporary = destination.with_suffix('.zip.tmp')
        try:
            with zipfile.ZipFile(temporary, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
                if classroom:
                    prefix = 'ICeClass/教室端/'
                    archive.write(full if offline else lightweight, prefix + 'ICeClass.exe')
                    if direct:
                        prefix += 'Resources/'
                    else:
                        for name in ('install.ps1', '安装或升级.cmd'):
                            archive.write(receiver / name, prefix + name)
                    program = dict(classroom_manifest) if offline else {
                        'version': plan['version'], 'size': core['size'], 'sha256': core['sha256'],
                    }
                    if offline and runtime:
                        archive.write(runtime, prefix + (RUNTIME_PATH if direct else 'WebView2-x64.cab'),
                                      compress_type=zipfile.ZIP_STORED)
                        if direct:
                            program['directLaunch'] = True
                            if maintenance:
                                program['maintenance'] = install['maintenance']
                        program['webView2'] = runtime_metadata
                    if external_voice:
                        if offline:
                            program['offlineVoice'] = True
                            for path, source in voice.items():
                                archive.write(source, prefix + path)
                        if has_plan_signature:
                            archive.write(plan_path, prefix + plan_path.name)
                            archive.write(plan_signature, prefix + plan_signature.name)
                    if booth is not None:
                        archive.write(booth, prefix + BOOTH_PATH, compress_type=zipfile.ZIP_STORED)
                        for receipt_path in receipts:
                            archive.write(receipt_path, prefix + receipt_path.name)
                        program['videoBooth'] = booth_metadata
                    archive.writestr(prefix + 'program-manifest.json', json.dumps(program, ensure_ascii=False))
                    if sheets.is_dir():
                        for name in ('通用纸卡-1-2.pdf', '通用纸卡-1-40.pdf', '通用纸卡-1-60.pdf'):
                            archive.write(sheets / name, 'ICeClass/纸卡/' + name)
                else:
                    prefix = 'Windows教师端/'
                    archive.write(teacher_app, prefix + 'ICeClass.Desktop.exe')
                    if direct:
                        prefix += 'Resources/'
                        archive.write(runtime, prefix + RUNTIME_PATH, compress_type=zipfile.ZIP_STORED)
                    else:
                        for name in ('install.ps1', 'install-voice-resources.ps1', '安装到本机.cmd'):
                            archive.write(teacher / name, prefix + name)
                    if offline:
                        for item, source in models:
                            archive.write(source, prefix + item['path'])
                        archive.writestr(prefix + 'voice-resources.json', json.dumps({'files': [
                            {key: item[key] for key in ('path', 'size', 'sha256')} for item, _ in models
                        ]}, ensure_ascii=False))
                if direct:
                    executable = 'ICeClass.exe' if classroom else 'ICeClass.Desktop.exe'
                    instructions = []
                    if maintenance:
                        archive.write(maintenance, prefix + maintenance.name)
                        instructions.append('先同步资料，再在设置的“本机维护”中打开“重置与卸载”。自动检测后核对所选客户端再确认。也可从 Windows“已安装的应用”进入。')
                    archive.writestr(prefix + '一步使用说明.txt', '\ufeff' + '\r\n'.join([
                        f'完整解压到本机固定文件夹，保留 Resources，双击 {executable}。无需安装或运行脚本。',
                        '已有程序先从托盘退出，绑定、账号资料和设置会保留。首次绑定、登录及学校同步仍需联网。',
                        '首次使用自动准备随包网页组件，离线语音资源已包含在本文件夹内。',
                        *instructions,
                    ]))
                else:
                    preparation = ('已包含本客户端所需的全部离线语音资源。' if offline else
                        '这是轻量安装包。语音资源会在课间空闲时自动下载，也可在程序内点击“下载语音资源”。')
                    if classroom and offline and runtime:
                        preparation += ' 旧白板请运行“安装或升级”，安装器会将随包的 Microsoft WebView2 放入教室端程序目录。'
                    elif classroom and runtime_item is not None:
                        preparation += ' 旧白板首次安装请使用教室端完整包，随包准备白板网页组件。'
                    client_version = plan['version'] if classroom else teacher_manifest['version']
                    archive.writestr(prefix + '一步使用说明.txt', '\ufeff' + '\r\n'.join([
                        'ICeClass 班伴 ' + client_version, preparation,
                        '完整解压后，打开“教室端”文件夹，双击“安装或升级.cmd”。' if classroom else
                        '完整解压后，打开“Windows教师端”文件夹，双击“安装到本机.cmd”。',
                        '资源未就绪时仍可使用文字和原声录音等功能；语音准备页面显示进度，可暂停、重试和续传。',
                        '已有程序先从托盘退出再安装，绑定、账号资料和设置会保留。',
                        '首次绑定、账号登录和学校同步需要联网；离线资源不代表学校在线服务可离线使用。',
                    ]))
            temporary.replace(destination)
        finally:
            if temporary.exists():
                temporary.unlink()
    if write_manifest:
        manifest = describe_archives(output, plan['version'], kinds)
        manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + '\n', encoding='utf-8', newline='\n')
    elif signed:
        manifest_bytes = manifest_path.read_bytes()
        if json.loads(manifest_bytes) != describe_archives(output, plan['version'], kinds):
            raise ValueError('Regenerated school downloads differ from the release manifest')
        (output / SCHOOL_MANIFEST).write_bytes(manifest_bytes)
        (output / SCHOOL_SIGNATURE).write_bytes(signature_path.read_bytes())


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--write-manifest', action='store_true', help='write the school download manifest into receiver_release for signing')
    arguments = parser.parse_args()
    create_archives(arguments.root.resolve(), arguments.output.resolve(), write_manifest=arguments.write_manifest)
