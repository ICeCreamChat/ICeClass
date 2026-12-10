"""Exercise the Windows release signature gate without access to a signing key."""
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
import zipfile


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'scripts'))
verify_script = runpy.run_path(str(ROOT / 'scripts/verify-release.py'))
verify_authenticode = verify_script['verify_authenticode']
MICROSOFT_PUBLISHER = 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
PROGRAMS = ('receiver/ICeClass.exe', 'desktop/ICeClass.Desktop.exe')


def newest_sdk_signtool(bin_directory):
    candidates = {}
    for path in bin_directory.glob('*/x64/signtool.exe'):
        version = path.parent.parent.name.split('.')
        if path.is_file() and len(version) == 4 and all(part.isascii() and part.isdecimal() for part in version):
            candidates[tuple(map(int, version))] = path
    return candidates[max(candidates)] if candidates else None


class SdkSelectionTests(unittest.TestCase):
    def test_uses_highest_numeric_version_with_an_x64_signtool(self):
        with tempfile.TemporaryDirectory(prefix='iceclass-sdk-selection-') as directory:
            root = Path(directory)
            self.assertIsNone(newest_sdk_signtool(root))
            for entry in ('10.0.9.0/x64', '10.0.10.0/x64', '10.0.11.0/x86', 'preview/x64'):
                path = root / entry / 'signtool.exe'
                path.parent.mkdir(parents=True)
                path.touch()
            self.assertEqual(newest_sdk_signtool(root), root / '10.0.10.0/x64/signtool.exe')


@unittest.skipUnless(os.name == 'nt', 'Authenticode verification uses Windows and the Windows SDK')
class AuthenticodeReleaseTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix='iceclass-authenticode-tests-')
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.scripts = self.root / 'scripts'
        self.scripts.mkdir()
        for name in ('package-release.ps1', 'release-authenticode.ps1', 'build-desktop.ps1'):
            shutil.copyfile(ROOT / 'scripts' / name, self.scripts / name)
        self.environment = {key: value for key, value in os.environ.items()
                            if key != 'PSMODULEPATH' and not key.startswith(('ICECLASS_AUTHENTICODE_', 'ICECLASS_UPDATE_'))}
        self.windows = Path(os.environ['SystemRoot'])
        self.powershell = self.windows / 'System32/WindowsPowerShell/v1.0/powershell.exe'
        self.sdk_bin = Path(os.environ['ProgramFiles(x86)']) / 'Windows Kits/10/bin'

    def sdk_signed_executable(self):
        executable = newest_sdk_signtool(self.sdk_bin)
        self.assertIsNotNone(executable, f'Install the x64 SignTool from a Windows SDK under {self.sdk_bin}.')
        return executable

    def powershell_script(self, name, *args):
        return subprocess.run([str(self.powershell), '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                               '-File', str(self.scripts / name), *args],
                              env=self.environment, capture_output=True, timeout=90)

    def compile_exe(self):
        source = self.root / 'fixture.cs'
        source.write_text(
            'using System.Reflection;\n[assembly: AssemblyFileVersion("9.8.7.0")]\n'
            'class Program { static void Main() {} }\n', encoding='utf-8')
        executable = self.root / 'fixture.exe'
        compiler = self.windows / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        subprocess.run([str(compiler), '/nologo', '/target:exe', f'/out:{executable}', str(source)],
                       check=True, capture_output=True, timeout=30)
        return executable

    def test_packaging_fails_early_when_signing_is_unconfigured(self):
        flags = ('-RequireSignedUpdates', '-RequireAuthenticode')
        result = self.powershell_script('package-release.ps1', *flags)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b'ICECLASS_AUTHENTICODE_PUBLISHER', result.stderr)
        self.environment['ICECLASS_AUTHENTICODE_PUBLISHER'] = 'CN=ICeClass fixture publisher'
        result = self.powershell_script('package-release.ps1', *flags)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b'ICECLASS_AUTHENTICODE_ENDPOINT', result.stderr)
        self.environment['ICECLASS_AUTHENTICODE_THUMBPRINT'] = '0' * 40
        result = self.powershell_script('package-release.ps1', *flags)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b'configured CurrentUser\\My certificate', result.stderr)
        self.assertFalse((self.root / 'dist/release').exists())

    def test_verifies_sdk_signature_and_rejects_wrong_publisher(self):
        # Use a publicly signed executable from the newest installed x64 SDK.
        signtool = self.sdk_signed_executable()
        payload = self.root / hashlib.sha256(signtool.read_bytes()).hexdigest()
        shutil.copyfile(signtool, payload)
        copied = self.root / 'Microsoft signed fixture.exe'
        os.link(payload, copied)
        with patch.dict(os.environ, ICECLASS_AUTHENTICODE_PUBLISHER=MICROSOFT_PUBLISHER):
            verify_authenticode(copied)
        self.environment['ICECLASS_AUTHENTICODE_PUBLISHER'] = 'CN=Different approved publisher'
        result = self.powershell_script('release-authenticode.ps1', '-Operation', 'Verify', str(copied))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b'approved publisher did not match', result.stderr)

    def test_rejects_unsigned_exe_even_after_two_valid_signatures(self):
        signtool = self.sdk_signed_executable()
        unsigned = self.compile_exe()
        self.environment['ICECLASS_AUTHENTICODE_PUBLISHER'] = MICROSOFT_PUBLISHER
        result = self.powershell_script('release-authenticode.ps1', '-Operation', 'Verify',
                                        str(signtool), str(signtool), str(unsigned))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b'Windows could not verify the signature and timestamp', result.stderr)
        self.assertIn(b'fixture.exe', result.stderr)

    def test_programs_are_signed_before_delivery_and_failure_stops_packaging(self):
        for project in ('Receiver/Receiver.csproj', 'Desktop/ICeClass.Desktop.csproj'):
            path = self.root / project
            path.parent.mkdir()
            path.write_text('<Project><PropertyGroup><Version>9.8.7</Version></PropertyGroup></Project>',
                            encoding='utf-8')
        executable = self.compile_exe()
        for name in PROGRAMS:
            target = self.root / 'dist' / name
            target.parent.mkdir(parents=True)
            shutil.copyfile(executable, target)

        # Use fixture build outputs and the real desktop ProgramOnly build entry point.
        (self.scripts / 'build-classroom.ps1').write_text('param($DistributionDirectory, $BuildScratchDirectory)\n', encoding='utf-8')
        dotnet = self.scripts / 'fixture-dotnet.ps1'
        dotnet.write_text("if ($args[0] -ne 'publish') { exit 1 }\nexit 0\n", encoding='utf-8')
        self.environment['ICECLASS_DOTNET'] = str(dotnet)
        # Simulate the PE mutation and make delivery inspect both inputs.
        (self.scripts / 'release-authenticode.ps1').write_text(
            "param($Operation, [string[]]$Executable)\n"
            "if ($Operation -eq 'Check') { return }\n"
            "if ($env:FIXTURE_FAIL_SIGNING) { throw 'Fixture signing stopped' }\n"
            "foreach ($path in $Executable) { [IO.File]::AppendAllText($path, 'fixture signature') }\n",
            encoding='utf-8')
        checks = ''.join(
            f"if (-not ([IO.File]::ReadAllText((Join-Path $DistributionDirectory '{name}'))"
            ".EndsWith('fixture signature'))) { throw 'Delivery saw an unsigned input' }\n"
            for name in PROGRAMS)
        (self.scripts / 'prepare-delivery.ps1').write_text(
            'param([switch]$Unconfigured, $OutputDirectory, $DistributionDirectory, $WebView2Cab)\n'
            + checks + "throw 'Delivery saw all signed inputs'\n", encoding='utf-8')

        self.environment['FIXTURE_FAIL_SIGNING'] = '1'
        result = self.powershell_script('package-release.ps1', '-RequireAuthenticode')
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b'Fixture signing stopped', result.stderr)
        self.assertFalse((self.root / 'dist/release').exists())
        self.assertFalse((self.root / 'dist/desktop-delivery').exists())
        del self.environment['FIXTURE_FAIL_SIGNING']
        result = self.powershell_script('package-release.ps1', '-RequireAuthenticode')
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b'Delivery saw all signed inputs', result.stderr)
        self.assertFalse(list((self.root / 'dist/release').glob('*.zip')))
        self.assertFalse((self.root / 'dist/desktop-delivery').exists())


class PackagedSignatureInputsTests(unittest.TestCase):
    def test_verifies_one_program_per_client_and_accepts_historical_distinct_receiver(self):
        version = '2.5.30'
        classroom, core, teacher = b'MZ full classroom', b'MZ classroom core', b'MZ teacher'

        def metadata(data):
            return {'size': len(data), 'sha256': hashlib.sha256(data).hexdigest()}

        def write_server_zip(path, *, addressed, classroom_payload, teacher_payload):
            with zipfile.ZipFile(path, 'w') as server:
                if addressed:
                    server.writestr('ICeClass-server/receiver_release/program-manifest.json', json.dumps({'offlineVoice': True}))
                for directory, name, full, update in (
                    ('receiver_release', 'ICeClass.exe', classroom, classroom_payload),
                    ('desktop_release', 'ICeClass.Desktop.exe', teacher, teacher_payload),
                ):
                    prefix = f'ICeClass-server/{directory}/'
                    entries = [{'path': name, **metadata(update)}]
                    if directory == 'receiver_release':
                        entries += [{'path': f'VoiceResources/Asr/{name}'} for name in ('model.int8.onnx', 'tokens.txt')]
                    full_name = 'payloads/' + metadata(full)['sha256'] if addressed else name
                    server.writestr(prefix + full_name, full)
                    server.writestr(prefix + 'manifest.json', json.dumps({'version': version, **metadata(full)}))
                    server.writestr(prefix + 'update-plan.json', json.dumps({'version': version, 'files': entries}))
                    update_name = 'payloads/' + entries[0]['sha256']
                    if full_name != update_name:
                        server.writestr(prefix + update_name, update)

        with tempfile.TemporaryDirectory(prefix='iceclass-authenticode-archives-') as directory:
            root = Path(directory)
            for kind in ('windows-x64', 'classroom', 'desktop-windows-x64', 'classroom-offline', 'desktop-windows-x64-offline'):
                with zipfile.ZipFile(root / f'ICeClass-{version}-{kind}.zip', 'w'):
                    pass
            server = root / f'ICeClass-{version}-server.zip'
            args = SimpleNamespace(directory=root, version=version, require_signatures=False, require_authenticode=True)
            verify = verify_script['verify']

            for addressed in (False, True):
                with self.subTest(addressed=addressed):
                    classroom_payload = classroom if addressed else core
                    expected = [classroom, teacher] if addressed else [classroom, core, teacher]

                    def check_inputs(*programs):
                        self.assertEqual([path.read_bytes() for path in programs], expected)
                        self.assertTrue(all(path.suffix == '.exe' for path in programs))
                        raise RuntimeError('Reached Authenticode check')

                    write_server_zip(server, addressed=addressed, classroom_payload=classroom_payload, teacher_payload=teacher)
                    with patch.dict(verify.__globals__, verify_authenticode=check_inputs):
                        with self.assertRaisesRegex(RuntimeError, 'Reached Authenticode check'):
                            verify(args)
                        write_server_zip(server, addressed=addressed, classroom_payload=classroom_payload,
                                         teacher_payload=b'MZ different signed-plan teacher payload')
                        with self.assertRaisesRegex(ValueError, 'Teacher update payload differs'):
                            verify(args)

            write_server_zip(server, addressed=True, classroom_payload=core, teacher_payload=teacher)
            with self.assertRaisesRegex(ValueError, 'Classroom update payload differs'):
                verify(args)
            write_server_zip(server, addressed=True, classroom_payload=classroom, teacher_payload=teacher)
            with zipfile.ZipFile(server, 'a') as archive:
                archive.writestr('ICeClass-server/receiver_release/ICeClass.exe', classroom)
            with self.assertRaisesRegex(ValueError, 'duplicate loose executable'):
                verify(args)

    def test_classroom_archives_share_the_booth_verified_with_its_detached_receipt(self):
        check = verify_script['verified_video_booth']
        verify_file = verify_script['verify_archive_file']
        verify_voice = verify_script['verify_classroom_voice']
        booth_path = 'VoiceResources/VideoBooth.zip'
        booth_bytes = b'video booth fixture'
        model_path = 'VoiceResources/Asr/model.int8.onnx'
        model = b'classroom model fixture'
        booth = {'version': '1.2.3', 'size': len(booth_bytes), 'sha256': hashlib.sha256(booth_bytes).hexdigest()}
        voice = {model_path: {'size': len(model), 'sha256': hashlib.sha256(model).hexdigest()}}
        with tempfile.TemporaryDirectory(prefix='iceclass-booth-receipt-') as directory:
            release = Path(directory)
            receipt, signature = (release / name for name in ('VideoBooth.json', 'VideoBooth.sig'))
            receipt.write_text(json.dumps({**booth, 'sha256': booth['sha256'].upper()}), encoding='utf-8')
            signature.write_bytes(b'fixture detached signature')
            payload = release / 'payloads' / booth['sha256']
            payload.parent.mkdir()
            payload.write_bytes(booth_bytes)
            entries = {booth_path: booth}
            signer = Mock()
            with patch.dict(check.__globals__, run_signer=signer):
                verified = check(release, entries, {'videoBooth': booth}, require_signature=True)
            signer.assert_called_once_with('verify-video-booth', receipt, signature, 'win-x64', payload)

            prefix = 'ICeClass/教室端/'
            for offline in (False, True):
                with self.subTest(offline=offline), zipfile.ZipFile(io.BytesIO(), 'w') as archive:
                    archive.writestr(prefix + booth_path, booth_bytes)
                    if offline:
                        archive.writestr(prefix + model_path, model)
                    verify_file(archive, prefix + booth_path, verified)
                    verify_voice(archive, prefix, {'offlineVoice': offline}, voice, offline=offline)
                    with self.assertRaisesRegex(ValueError, 'checksum mismatch'):
                        verify_file(archive, prefix + booth_path, {**verified, 'sha256': '0' * 64})


if __name__ == '__main__':
    unittest.main()
