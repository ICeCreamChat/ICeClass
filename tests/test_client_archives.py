import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location('client_archives', ROOT / 'scripts/create-client-archives.py')
generator = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(generator)


def make_release(root):
    receiver = root / 'receiver_release'
    teacher = root / 'desktop_release'
    receiver.mkdir()
    teacher.mkdir()
    files = []
    payloads = [
        ('ICeClass.exe', b'MZ core'),
        ('VoiceResources/Asr/model.int8.onnx', b'model'),
        ('VoiceResources/Asr/tokens.txt', b'tokens'),
    ]
    for name, content in payloads:
        digest = hashlib.sha256(content).hexdigest()
        target = receiver / 'payloads' / digest
        target.parent.mkdir(exist_ok=True)
        target.write_bytes(content)
        files.append({'path': name, 'size': len(content), 'sha256': digest, 'deltas': []})
    (receiver / 'update-plan.json').write_text(json.dumps({'version': '2.5.5', 'files': files}))
    for folder, name, content in [(receiver, 'ICeClass.exe', b'MZ full with voice'), (teacher, 'ICeClass.Desktop.exe', b'MZ teacher')]:
        (folder / name).write_bytes(content)
        (folder / 'manifest.json').write_text(json.dumps({'version': '2.5.5', 'size': len(content), 'sha256': hashlib.sha256(content).hexdigest()}))
        for script in ['install.ps1', '安装或升级.cmd', '安装到本机.cmd', 'install-voice-resources.ps1']:
            (folder / script).write_text('fixture installer')
    (teacher / 'update-plan.json').write_text(json.dumps({'version': '2.5.5', 'files': []}))
    return receiver, teacher, files


class ClientArchiveTests(unittest.TestCase):
    def test_lightweight_and_offline_contents_match_their_promises(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            receiver, teacher, files = make_release(root)
            output = root / 'downloads'
            generator.create_archives(root, output)
            self.assertFalse((output / generator.SCHOOL_MANIFEST).exists())
            self.assertFalse((output / generator.SCHOOL_SIGNATURE).exists())
            with zipfile.ZipFile(output / 'ICeClass-classroom.zip') as archive:
                prefix = 'ICeClass/教室端/'
                self.assertEqual(archive.read(prefix + 'ICeClass.exe'), b'MZ core')
                metadata = json.loads(archive.read(prefix + 'program-manifest.json'))
                self.assertEqual(metadata['sha256'], files[0]['sha256'])
                self.assertNotIn('config.json', archive.namelist())
            with zipfile.ZipFile(output / 'ICeClass-classroom-offline.zip') as archive:
                self.assertEqual(archive.read(prefix + 'ICeClass.exe'), b'MZ full with voice')
            with zipfile.ZipFile(output / 'ICeClass-teacher.zip') as archive:
                self.assertFalse(any('model.int8.onnx' in name for name in archive.namelist()))
                self.assertIn('Windows教师端/install-voice-resources.ps1', archive.namelist())
            with zipfile.ZipFile(output / 'ICeClass-teacher-offline.zip') as archive:
                self.assertEqual(archive.read('Windows教师端/VoiceResources/Asr/model.int8.onnx'), b'model')
                metadata = json.loads(archive.read('Windows教师端/voice-resources.json'))
                self.assertEqual([f['path'] for f in metadata['files']], [f['path'] for f in files[1:]])
            teacher_manifest = json.loads((teacher / 'manifest.json').read_text())
            teacher_manifest['version'] = '2.5.4'
            (teacher / 'manifest.json').write_text(json.dumps(teacher_manifest))
            (teacher / 'update-plan.json').write_text(json.dumps({'version': '2.5.4', 'files': []}))
            runtime_name = 'WebView2-x64.cab'
            runtime_bytes = b'fixture fixed WebView2 cabinet'
            runtime_meta = {'version': '158.0.4370.45', 'size': len(runtime_bytes), 'sha256': hashlib.sha256(runtime_bytes).hexdigest()}
            (receiver / runtime_name).write_bytes(runtime_bytes)
            (receiver / 'program-manifest.json').write_text(json.dumps({'webView2': runtime_meta}))
            independent = root / 'independent-downloads'
            generator.create_archives(root, independent)
            for kind in ('teacher', 'teacher-offline'):
                with zipfile.ZipFile(independent / f'ICeClass-{kind}.zip') as archive:
                    instructions = archive.read('Windows教师端/一步使用说明.txt').decode('utf-8-sig')
                    self.assertIn('ICeClass 班伴 2.5.4', instructions)
                    self.assertNotIn('2.5.5', instructions)
            with zipfile.ZipFile(independent / 'ICeClass-classroom.zip') as archive:
                self.assertIn('ICeClass 班伴 2.5.5', archive.read(prefix + '一步使用说明.txt').decode('utf-8-sig'))
                self.assertNotIn(prefix + runtime_name, archive.namelist())
                self.assertNotIn('webView2', json.loads(archive.read(prefix + 'program-manifest.json')))
            with zipfile.ZipFile(independent / 'ICeClass-classroom-offline.zip') as archive:
                self.assertEqual(archive.read(prefix + runtime_name), runtime_bytes)
                self.assertEqual(json.loads(archive.read(prefix + 'program-manifest.json'))['webView2'], runtime_meta)
            (receiver / runtime_name).write_bytes(b'x' * len(runtime_bytes))
            with self.assertRaisesRegex(ValueError, 'checksum mismatch'):
                generator.create_archives(root, root / 'invalid-runtime')
            (receiver / runtime_name).write_bytes(runtime_bytes)
            (teacher / 'update-plan.json').write_text(json.dumps({'version': '2.5.3', 'files': []}))
            with self.assertRaises(ValueError):
                generator.create_archives(root, root / 'mismatched-downloads')
            (teacher / 'update-plan.json').write_text(json.dumps({'version': '2.5.4', 'files': []}))
            (receiver / 'payloads' / files[1]['sha256']).write_bytes(b'wrong')
            with self.assertRaises(ValueError):
                generator.create_archives(root, root / 'invalid-downloads')

    def test_school_signature_files_match_and_follow_the_regenerated_archives(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            receiver, _, _ = make_release(root)
            packaged = root / 'packaging'
            generator.create_archives(root, packaged, write_manifest=True)
            manifest_path = receiver / generator.SCHOOL_MANIFEST
            signature_path = receiver / generator.SCHOOL_SIGNATURE
            manifest_bytes = manifest_path.read_bytes()
            self.assertTrue(manifest_bytes.startswith(b'{'))
            manifest = json.loads(manifest_bytes)
            self.assertEqual((manifest['schema'], manifest['purpose'], manifest['version']),
                             (1, 'iceclass-school-downloads', '2.5.5'))
            self.assertEqual({entry['name'] for entry in manifest['archives']}, {
                'ICeClass-classroom.zip', 'ICeClass-classroom-offline.zip',
                'ICeClass-teacher.zip', 'ICeClass-teacher-offline.zip',
            })
            for entry in manifest['archives']:
                with zipfile.ZipFile(packaged / entry['name']) as archive:
                    actual = {}
                    for member in archive.infolist():
                        content = archive.read(member)
                        actual[member.filename] = (len(content), hashlib.sha256(content).hexdigest())
                self.assertEqual(len(actual), len(entry['files']))
                self.assertEqual(actual, {file['name']: (file['size'], file['sha256']) for file in entry['files']})
            output = root / 'client-downloads'
            with self.assertRaisesRegex(ValueError, 'Incomplete school download signature files'):
                generator.create_archives(root, output)
            signature_path.write_bytes(b'c3ludGhldGlj\n')
            generator.create_archives(root, output)
            self.assertEqual((output / manifest_path.name).read_bytes(), manifest_bytes)
            self.assertEqual((output / signature_path.name).read_bytes(), signature_path.read_bytes())
            (receiver / 'install.ps1').write_text('changed installer')
            rejected = root / 'rejected-downloads'
            with self.assertRaisesRegex(ValueError, 'Regenerated school downloads differ'):
                generator.create_archives(root, rejected)
            self.assertFalse((rejected / manifest_path.name).exists())
            self.assertFalse((rejected / signature_path.name).exists())


if __name__ == '__main__':
    unittest.main()
