"""Create lightweight and fully offline client ZIPs from a verified server release."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import zipfile


ARCHIVE_KINDS = ('classroom', 'classroom-offline', 'teacher', 'teacher-offline')
SCHOOL_MANIFEST = 'ICeClass-school-downloads.json'
SCHOOL_SIGNATURE = 'ICeClass-school-downloads.sig'


def verified(path, metadata):
    if path.is_symlink() or not path.is_file() or path.stat().st_size != metadata['size']:
        raise ValueError(f'Missing or invalid client payload: {path.name}')
    with path.open('rb') as stream:
        if hashlib.file_digest(stream, 'sha256').hexdigest() != metadata['sha256']:
            raise ValueError(f'Client payload checksum mismatch: {path.name}')
    return path


def describe_archives(output: Path, version: str):
    archives = []
    for kind in ARCHIVE_KINDS:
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
    plan = json.loads((receiver / 'update-plan.json').read_text('utf-8-sig'))
    entries = {entry['path']: entry for entry in plan['files']}
    core = entries['ICeClass.exe']
    classroom_manifest = json.loads((receiver / 'manifest.json').read_text('utf-8-sig'))
    teacher_manifest = json.loads((teacher / 'manifest.json').read_text('utf-8-sig')) if teacher.exists() else None
    teacher_plan = json.loads((teacher / 'update-plan.json').read_text('utf-8-sig')) if teacher_manifest is not None else None
    if classroom_manifest['version'] != plan['version'] or (teacher_manifest is not None and teacher_manifest['version'] != teacher_plan['version']):
        raise ValueError('Client release versions do not match')
    manifests = [core, classroom_manifest]
    if teacher_manifest is not None:
        manifests.append(teacher_manifest)
    for manifest in manifests:
        if len(manifest['sha256']) != 64 or any(c not in '0123456789abcdef' for c in manifest['sha256']):
            raise ValueError('Invalid client checksum')
    full = verified(receiver / 'ICeClass.exe', classroom_manifest)
    lightweight = verified(receiver / 'payloads' / core['sha256'], core)
    install_manifest = receiver / 'program-manifest.json'
    install = json.loads(install_manifest.read_text('utf-8-sig')) if install_manifest.is_file() else {}
    runtime_metadata = install.get('webView2')
    booth_metadata = install.get('videoBooth')
    booth_path = 'VoiceResources/VideoBooth.zip'
    booth_item = entries.get(booth_path)
    booth = None
    if booth_item is not None or booth_metadata is not None:
        digest = booth_item.get('sha256') if booth_item is not None else None
        if (not isinstance(booth_metadata, dict) or not isinstance(digest, str) or
                len(digest) != 64 or any(c not in '0123456789abcdef' for c in digest) or
                any(booth_item.get(key) != booth_metadata.get(key) for key in ('sha256', 'size'))):
            raise ValueError('VideoBooth update payload does not match the installation manifest')
        booth = verified(receiver / 'payloads' / digest, booth_metadata)
    runtime = None
    runtime_item = entries.get('VoiceResources/WebView2-x64.cab')
    if runtime_item is not None:
        digest = runtime_item['sha256']
        if (runtime_metadata is None or len(digest) != 64 or any(c not in '0123456789abcdef' for c in digest)
                or any(runtime_item[key] != runtime_metadata[key] for key in ('sha256', 'size'))):
            raise ValueError('WebView2 update payload does not match the installation manifest')
        runtime = verified(receiver / 'payloads' / digest, runtime_metadata)
    elif runtime_metadata:
        runtime = verified(receiver / 'WebView2-x64.cab', runtime_metadata)
    teacher_app = verified(teacher / 'ICeClass.Desktop.exe', teacher_manifest) if teacher_manifest is not None else None
    if (write_manifest or signed) and teacher_app is None:
        raise ValueError('The school download manifest requires all four client archives')
    models = []
    kinds = ARCHIVE_KINDS if teacher_app is not None else ARCHIVE_KINDS[:2]
    if teacher_app is not None:
        for name in ('model.int8.onnx', 'tokens.txt'):
            item = entries['VoiceResources/Asr/' + name]
            if len(item['sha256']) != 64 or any(c not in '0123456789abcdef' for c in item['sha256']):
                raise ValueError('Invalid model checksum')
            models.append((item, verified(receiver / 'payloads' / item['sha256'], item)))
    output.mkdir(parents=True, exist_ok=True)
    for kind in kinds:
        offline = kind.endswith('-offline')
        classroom = kind.startswith('classroom')
        destination = output / f'ICeClass-{kind}.zip'
        temporary = destination.with_suffix('.zip.tmp')
        try:
            with zipfile.ZipFile(temporary, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
                if classroom:
                    prefix = 'ICeClass/教室端/'
                    archive.write(full if offline else lightweight, prefix + 'ICeClass.exe')
                    for name in ('install.ps1', '安装或升级.cmd'):
                        archive.write(receiver / name, prefix + name)
                    program = dict(classroom_manifest) if offline else {
                        'version': plan['version'], 'size': core['size'], 'sha256': core['sha256'],
                    }
                    if offline and runtime:
                        archive.write(runtime, prefix + 'WebView2-x64.cab', compress_type=zipfile.ZIP_STORED)
                        program['webView2'] = runtime_metadata
                    if booth is not None:
                        archive.write(booth, prefix + booth_path, compress_type=zipfile.ZIP_STORED)
                        program['videoBooth'] = booth_metadata
                    archive.writestr(prefix + 'program-manifest.json', json.dumps(program, ensure_ascii=False))
                    sheets = receiver / '纸卡'
                    if sheets.is_dir():
                        for name in ('通用纸卡-1-2.pdf', '通用纸卡-1-40.pdf', '通用纸卡-1-60.pdf'):
                            archive.write(sheets / name, 'ICeClass/纸卡/' + name)
                else:
                    prefix = 'Windows教师端/'
                    archive.write(teacher_app, prefix + 'ICeClass.Desktop.exe')
                    for name in ('install.ps1', 'install-voice-resources.ps1', '安装到本机.cmd'):
                        archive.write(teacher / name, prefix + name)
                    if offline:
                        for item, source in models:
                            archive.write(source, prefix + item['path'])
                        archive.writestr(prefix + 'voice-resources.json', json.dumps({'files': [
                            {key: item[key] for key in ('path', 'size', 'sha256')} for item, _ in models
                        ]}, ensure_ascii=False))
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
        manifest = describe_archives(output, plan['version'])
        manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + '\n', encoding='utf-8', newline='\n')
    elif signed:
        manifest_bytes = manifest_path.read_bytes()
        if json.loads(manifest_bytes) != describe_archives(output, plan['version']):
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
