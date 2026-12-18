import asyncio
import csv
import io
import os
import sqlite3
import tempfile
import unittest
import uuid
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import AsyncMock, patch

from aiohttp import FormData
from aiohttp.test_utils import TestClient, TestServer

import app as service
from ideas import IDEAS_KEY
from management import Management
import self_study
import test_app


class TransactionTests(unittest.TestCase):
    def test_commit_busy_rolls_back_and_next_transaction_can_write(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'test.db'
            db = service.Store(path)
            reader = sqlite3.connect(path)
            try:
                db.run('PRAGMA journal_mode=DELETE')
                db.run('PRAGMA busy_timeout=0')
                db.run('CREATE TABLE writes(value TEXT)')
                reader.execute('BEGIN')
                reader.execute('SELECT * FROM writes').fetchall()
                with self.assertRaisesRegex(sqlite3.OperationalError, 'locked'):
                    with db.transaction():
                        db.run("INSERT INTO writes VALUES('rolled back')")
                self.assertFalse(db.db.in_transaction)
                reader.rollback()
                with db.transaction():
                    db.run("INSERT INTO writes VALUES('committed')")
                self.assertEqual(db.all('SELECT value FROM writes'), [{'value': 'committed'}])
            finally:
                reader.close()
                db.close()

    def test_cancelled_transaction_rolls_back(self):
        with tempfile.TemporaryDirectory() as folder:
            db = service.Store(Path(folder) / 'test.db')
            try:
                db.run('CREATE TABLE writes(value TEXT)')
                with self.assertRaises(asyncio.CancelledError):
                    with db.transaction():
                        db.run("INSERT INTO writes VALUES('cancelled')")
                        raise asyncio.CancelledError
                self.assertFalse(db.db.in_transaction)
                self.assertEqual(db.all('SELECT value FROM writes'), [])
            finally:
                db.close()


class AudioIntegrityTests(test_app.ServerTestCase):
    @property
    def db(self):
        return self.app[service.STORE_KEY]

    def seed_audio(self, device, *, voice=False, created=None, expires=None):
        message_id = str(uuid.uuid4())
        relative = ('classroom/' if voice else '') + message_id + '.wav'
        path = self.app[service.AUDIO_ROOT_KEY] / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(test_app.ICeClassServerTest.wav_bytes())
        created = created if created is not None else service.now_ms()
        expires = expires if expires is not None else created + 30_000
        if voice:
            self.db.run('''INSERT INTO classroom_voice_messages(id,class_id,device_id,audio_path,audio_size,
                audio_duration_ms,created_at,expires_at) VALUES(?,?,?,?,?,1000,?,?)''',
                (message_id, device['classId'], device['deviceId'], relative, path.stat().st_size, created, expires))
        else:
            user = self.db.one("SELECT id FROM users WHERE username='ICe'")
            self.db.run('''INSERT INTO shouts(id,class_id,sender_id,sender_name,text,status,created_at,expires_at,content_type,audio_path)
                VALUES(?,?,?,'合成教师','合成语音','sent',?,?,'audio',?)''',
                (message_id, device['classId'], user['id'], created, expires, relative))
        return message_id, path

    async def test_delete_commit_failure_preserves_each_kind_of_audio(self):
        device = await self.enroll_test_device()
        for table, route, voice in [('shouts', 'history', False), ('classroom_voice_messages', 'classroom-voice', True)]:
            with self.subTest(table=table):
                message_id, path = self.seed_audio(device, voice=voice)
                url = f'/api/{route}/{message_id}'
                guard = f'guard_{table}'
                self.db.run(f'CREATE TABLE {guard}(id TEXT REFERENCES {table}(id) DEFERRABLE INITIALLY DEFERRED)')
                self.db.run(f'INSERT INTO {guard} VALUES(?)', (message_id,))
                with self.assertLogs('iceclass', level='ERROR'):
                    response, _ = await self.json_request('DELETE', url, csrf=True)
                self.assertEqual(response.status, 500)
                self.assertFalse(self.db.db.in_transaction)
                self.assertTrue(path.is_file())
                self.assertTrue(self.db.one(f'SELECT audio_path FROM {table} WHERE id=?', (message_id,))['audio_path'])
                self.db.run(f'DELETE FROM {guard}')
                response, result = await self.json_request('DELETE', url, csrf=True)
                self.assertEqual(response.status, 200, result)
                self.assertFalse(path.exists())

    async def test_shout_ack_only_clears_the_receiving_class_audio(self):
        device = await self.enroll_test_device()
        message_id, path = self.seed_audio(device)
        record_ack = self.app[service.ROOMS_KEY].delivery.record_ack
        for status in ('displayed', 'failed', 'acknowledged'):
            record_ack('another-class', {'message_id': message_id, 'status': status})
        self.assertTrue(path.is_file())
        self.assertTrue(self.db.one('SELECT audio_path FROM shouts WHERE id=?', (message_id,))['audio_path'])
        record_ack(device['classId'], {'message_id': message_id, 'status': 'displayed'})
        self.assertFalse(path.exists())
        self.assertIsNone(self.db.one('SELECT audio_path FROM shouts WHERE id=?', (message_id,))['audio_path'])

    async def upload_voice(self, device, duration_ms=1000):
        form = FormData()
        form.add_field('audio', test_app.ICeClassServerTest.wav_bytes(duration_ms),
                       filename='synthetic.wav', content_type='audio/wav')
        response = await self.client.post('/api/classroom-voice?deviceId=' + device['deviceId'],
                                          headers={'Authorization': 'Bearer ' + device['deviceToken']}, data=form)
        return response.status, await response.json()

    async def test_classroom_voice_rate_window_and_expiry_preserve_newer_recordings(self):
        device = await self.enroll_test_device()
        start = service.now_ms()
        with patch.object(service, 'now_ms', return_value=start):
            self.assertEqual((await self.upload_voice(device, 499))[0], 400)
            for duration in (500, 1000, 30_000):
                status, data = await self.upload_voice(device, duration)
                self.assertEqual((status, data['durationMs']), (202, duration))
        with patch.object(service, 'now_ms', return_value=start + 59_999):
            self.assertEqual((await self.upload_voice(device))[0], 429)
        root = self.app[service.AUDIO_ROOT_KEY] / 'classroom'
        self.assertEqual(len(list(root.glob('*.wav'))), 3)
        with patch.object(service, 'now_ms', return_value=start + 60_000):
            status, newest = await self.upload_voice(device)
            self.assertEqual(status, 202, newest)
        with patch.object(service, 'now_ms', return_value=start + 30 * 60_000):
            await service.cleanup(self.app)
            response, inbox = await self.json_request('GET', '/api/classroom-voice')
            self.assertEqual(response.status, 200, inbox)
            self.assertEqual([m['id'] for m in inbox['messages']], [newest['id']])
            self.assertEqual(list(root.glob('*.wav')), [root / (newest['id'] + '.wav')])

    async def test_classroom_voice_insert_failure_removes_only_the_new_recording(self):
        device = await self.enroll_test_device()
        previous, path = self.seed_audio(device, voice=True)
        self.db.run('''CREATE TRIGGER fail_voice BEFORE INSERT ON classroom_voice_messages BEGIN
            SELECT RAISE(ABORT, 'test failed insert'); END''')
        with self.assertLogs('iceclass', level='ERROR'):
            status, _ = await self.upload_voice(device)
        self.assertEqual(status, 500)
        self.assertEqual(self.db.all('SELECT id FROM classroom_voice_messages'), [{'id': previous}])
        self.assertEqual(list(path.parent.iterdir()), [path])

    async def test_shout_insert_failure_cleans_new_recording(self):
        device = await self.enroll_test_device()
        form = FormData()
        form.add_field('classId', device['classId'])
        form.add_field('audio', test_app.ICeClassServerTest.wav_bytes(), filename='synthetic.wav', content_type='audio/wav')
        self.db.run('''CREATE TRIGGER fail_shout BEFORE INSERT ON shouts BEGIN
            SELECT RAISE(ABORT, 'test failed insert'); END''')
        with self.assertLogs('iceclass', level='ERROR'):
            response = await self.client.post('/api/shouts', headers=self.headers(csrf=True), data=form)
        self.assertEqual(response.status, 500)
        self.assertEqual(list(self.app[service.AUDIO_ROOT_KEY].iterdir()), [])

    async def test_retention_retries_unlink_and_keeps_live_paths_and_login_windows(self):
        device = await self.enroll_test_device()
        now, day = service.now_ms(), 86_400_000
        old_id, old_path = self.seed_audio(device, created=now - 31 * day)
        voice_id, voice_path = self.seed_audio(device, voice=True, created=now - day)
        live_id, live_path = self.seed_audio(device, created=now)
        self.db.run('UPDATE shouts SET audio_path=? WHERE id=?', ('./' + live_path.name, live_id))
        retained = old_path.with_name('unmanaged.wav')
        retained.write_bytes(b'fixture outside the generated filename format')
        for table in ('login_failures', 'login_scope_failures'):
            self.db.run(f'INSERT INTO {table} VALUES(?,1,?,NULL)', ('expired', now - day - 1))
            self.db.run(f'INSERT INTO {table} VALUES(?,1,?,NULL)', ('boundary', now - day))

        unlink = Path.unlink

        def fail_old(path, *args, **kwargs):
            if path == old_path:
                self.assertFalse(self.db.db.in_transaction)
                raise PermissionError('temporary test lock')
            return unlink(path, *args, **kwargs)

        with patch.object(service, 'now_ms', return_value=now), patch.object(service, 'HISTORY_DAYS', 30):
            with patch.object(Path, 'unlink', fail_old), self.assertLogs('iceclass', level='WARNING'):
                await service.cleanup(self.app)
            self.assertIsNone(self.db.one('SELECT id FROM shouts WHERE id=?', (old_id,)))
            self.assertIsNone(self.db.one('SELECT id FROM classroom_voice_messages WHERE id=?', (voice_id,)))
            self.assertTrue(old_path.is_file())
            self.assertFalse(voice_path.exists())
            await service.cleanup(self.app)
        self.assertFalse(old_path.exists())
        self.assertTrue(live_path.is_file())
        self.assertTrue(self.db.one('SELECT audio_path FROM shouts WHERE id=?', (live_id,))['audio_path'])
        self.assertTrue(retained.is_file())
        for table in ('login_failures', 'login_scope_failures'):
            self.assertEqual(self.db.all(f'SELECT key FROM {table}'), [{'key': 'boundary'}])

    async def test_rebound_device_does_not_cascade_other_class_voice_on_class_delete(self):
        device = await self.enroll_test_device()
        _, other = await self.json_request('POST', '/api/classes', {'name': '高一（2）班'}, csrf=True)
        message_id, path = self.seed_audio({**device, 'classId': other['id']}, voice=True)
        response, data = await self.json_request('DELETE', '/api/classes/' + device['classId'],
                                                  {'confirmName': '高一（1）班'}, csrf=True)
        self.assertEqual(response.status, 409, data)
        self.assertIsNotNone(self.db.one('SELECT id FROM classroom_voice_messages WHERE id=?', (message_id,)))
        self.assertTrue(path.is_file())

    async def test_removing_a_rebound_device_uses_its_confirmed_class(self):
        device = await self.enroll_test_device()
        _, other = await self.json_request('POST', '/api/classes', {'name': '高一（2）班'}, csrf=True)
        former_id, former_audio = self.seed_audio(device, voice=True)
        current_id, current_audio = self.seed_audio({**device, 'classId': other['id']}, voice=True)
        url = '/api/devices/' + device['deviceId']
        confirmation = {'confirmName': '更新测试电脑'}
        confirmed = Management.confirmed

        async def confirm_and_rebind(management, request, name):
            body = await confirmed(management, request, name)
            self.db.run('UPDATE devices SET class_id=? WHERE id=?', (other['id'], device['deviceId']))
            return body

        with patch.object(Management, 'confirmed', confirm_and_rebind):
            response, result = await self.json_request('DELETE', url, confirmation, csrf=True)
        self.assertEqual(response.status, 409, result)
        self.assertTrue(former_audio.is_file())
        self.assertTrue(current_audio.is_file())

        response, result = await self.json_request('DELETE', url, confirmation, csrf=True)
        self.assertEqual(response.status, 200, result)
        self.assertIsNotNone(self.db.one('SELECT id FROM classroom_voice_messages WHERE id=?', (former_id,)))
        self.assertIsNone(self.db.one('SELECT id FROM classroom_voice_messages WHERE id=?', (current_id,)))
        self.assertTrue(former_audio.is_file())
        self.assertFalse(current_audio.exists())

    async def test_clearing_records_rechecks_the_manager_after_confirmation(self):
        device = await self.enroll_test_device()
        message_id, audio = self.seed_audio(device)
        confirmed = Management.confirmed

        async def confirm_and_revoke_session(management, request, name):
            body = await confirmed(management, request, name)
            self.db.run('DELETE FROM sessions')
            return body

        with patch.object(Management, 'confirmed', confirm_and_revoke_session):
            response, result = await self.json_request('DELETE', f"/api/classes/{device['classId']}/records",
                {'confirmName': '高一（1）班', 'kind': 'history', 'allDates': True}, csrf=True)
        self.assertEqual(response.status, 401, result)
        self.assertIsNotNone(self.db.one('SELECT id FROM shouts WHERE id=?', (message_id,)))
        self.assertTrue(audio.is_file())

    async def test_history_csv_uses_beijing_date_across_midnight(self):
        device = await self.enroll_test_device()
        before_midnight = int(datetime(2026, 12, 2, 15, 59, 59, tzinfo=timezone.utc).timestamp() * 1000)
        message_id, _ = self.seed_audio(device, created=before_midnight)
        self.db.run('UPDATE shouts SET received_at=?,displayed_at=? WHERE id=?',
                    (before_midnight + 1000, before_midnight + 2000, message_id))
        response = await self.client.get('/api/history/export', headers=self.headers())
        self.assertEqual(response.status, 200)
        row, = csv.DictReader(io.StringIO(await response.text()))
        self.assertEqual([row['发送时间'], row['收到时间'], row['展示时间'], row['人工知晓时间']],
                         ['2026-12-02T23:59:59+08:00', '2026-12-03T00:00:00+08:00',
                          '2026-12-03T00:00:01+08:00', ''])


class MaintenanceTests(test_app.ServerTestCase):
    async def test_upgrade_probe_serves_health_and_static_assets_without_background_work(self):
        with patch.dict(os.environ, {'ICECLASS_UPGRADE_PROBE': '1', 'ICECLASS_IDEAS_DIGEST_ENABLED': 'true'}):
            probe = service.create_app(Path(self.temp.name) / 'upgrade-probe' / 'iceclass.db')
        study = probe[self_study.FEATURE_KEY]
        with patch.object(service, 'run_cleanup', AsyncMock()) as cleanup, patch.object(study, 'prune_safely') as prune:
            async with TestClient(TestServer(probe)) as client:
                self.assertEqual((await client.get('/api/bootstrap')).status, 200)
                self.assertEqual((await client.head('/reading/desktop.js')).status, 200)
                self.assertEqual((await client.get('/api/session')).status, 503)
                self.assertEqual((await client.get('/ws/device')).status, 503)
                self.assertEqual((await client.post('/api/bootstrap', json={})).status, 503)
                self.assertNotIn(service.CLEANUP_TASK_KEY, probe)
                self.assertIsNone(study.cleanup_task)
                self.assertIsNone(probe[IDEAS_KEY].task)
        cleanup.assert_not_awaited()
        prune.assert_not_called()

    async def test_transient_retention_failure_allows_startup(self):
        app = service.create_app(Path(self.temp.name) / 'startup' / 'test.db')
        study = app[self_study.FEATURE_KEY]
        failure = sqlite3.OperationalError('temporary test database failure')
        with patch.object(service, 'cleanup_records', side_effect=failure), patch.object(study, 'prune', side_effect=failure):
            with self.assertLogs('iceclass', level='ERROR') as logs:
                async with TestClient(TestServer(app)):
                    self.assertFalse(app[service.CLEANUP_TASK_KEY].done())
                    self.assertFalse(study.cleanup_task.done())
            self.assertTrue(app[service.CLEANUP_TASK_KEY].cancelled())
            self.assertTrue(study.cleanup_task.cancelled())
        self.assertIn('Periodic cleanup failed: records', '\n'.join(logs.output))
        self.assertIn('Self-study retention cleanup failed', '\n'.join(logs.output))

    async def test_background_retention_retries_and_propagates_cancellation(self):
        device = await self.enroll_test_device()
        study = self.app[self_study.FEATURE_KEY]
        db = self.app[service.STORE_KEY]
        now = service.now_ms()
        stamp = now - self_study.PHOTO_TTL
        db.run('''INSERT INTO self_study_events(id,class_id,started_at,last_seen_at,status,photo_status,photo,photo_at,revision,session_key)
            VALUES('event',?,?,?,'reported','ready',?,?,1,'test-session')''', (device['classId'], stamp, stamp, b'synthetic', stamp))
        db.run('INSERT INTO login_scope_failures VALUES(?,1,0,NULL)', ('test-expired',))
        original_cleanup, original_run = service.cleanup_records, db.run
        study.prune_at = 0
        attempts = 0

        def fail_first_prune(sql, params=()):
            nonlocal attempts
            if sql.startswith('DELETE FROM self_study_usage'):
                attempts += 1
                if attempts == 1:
                    raise sqlite3.OperationalError('temporary test database failure')
            return original_run(sql, params)

        failure = sqlite3.OperationalError('temporary test database failure')

        def fail_first_cleanup(db, timestamp):
            if records.call_count == 1:
                raise failure
            original_cleanup(db, timestamp)

        with patch.object(service, 'now_ms', return_value=now), self.assertLogs('iceclass', level='ERROR'):
            with patch.object(service, 'cleanup_records', side_effect=fail_first_cleanup) as records:
                with patch.object(asyncio, 'sleep', AsyncMock(side_effect=[None, None, asyncio.CancelledError])):
                    with self.assertRaises(asyncio.CancelledError):
                        await service.cleanup_loop(self.app)
                self.assertEqual(records.call_count, 2)
            with patch.object(db, 'run', side_effect=fail_first_prune):
                with patch.object(asyncio, 'sleep', AsyncMock(side_effect=[None, None, asyncio.CancelledError])):
                    with self.assertRaises(asyncio.CancelledError):
                        await study.cleanup_loop()
        self.assertEqual(attempts, 2)
        self.assertEqual(db.one("SELECT photo,photo_status FROM self_study_events WHERE id='event'"),
                         {'photo': None, 'photo_status': 'expired'})
        self.assertIsNone(db.one('SELECT key FROM login_scope_failures WHERE key=?', ('test-expired',)))
