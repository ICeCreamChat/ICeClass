from __future__ import annotations

import asyncio
import json
import hashlib
import io
import tempfile
import unittest
import csv
import sqlite3
import threading
import wave
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from aiohttp import FormData
from aiohttp.test_utils import TestClient, TestServer

import app as service
import school_store
from login_security import request_scheme


class RequestSchemeTest(unittest.TestCase):
    def test_https_forwarding_accepts_first_normalized_value_on_loopback_only(self):
        for peer, scheme, forwarded, expected in (
            ('127.0.0.1', 'http', ' HTTPS ', 'https'),
            ('::1', 'http', ' HtTpS , http', 'https'),
            ('::ffff:127.0.0.1', 'http', 'HTTPS', 'https'),
            ('127.0.0.1', 'http', 'http, https', 'http'),
            ('192.0.2.10', 'http', 'HTTPS', 'http'),
            (None, 'http', 'HTTPS', 'http'),
            ('127.0.0.1', 'https', 'http', 'https'),
        ):
            with self.subTest(peer=peer, scheme=scheme, forwarded=forwarded):
                request = SimpleNamespace(remote=peer, scheme=scheme, headers={'X-Forwarded-Proto': forwarded})
                self.assertEqual(request_scheme(request), expected)


class ServerTestCase(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        service.BOOTSTRAP_TOKEN = "test-bootstrap-token"
        self.release_bytes = b"test receiver executable"
        release_root = Path(self.temp.name) / "receiver_release"
        release_root.mkdir()
        (release_root / "ICeClass.exe").write_bytes(self.release_bytes)
        (release_root / "manifest.json").write_text(json.dumps({
            "version": "1.1.0",
            "sha256": hashlib.sha256(self.release_bytes).hexdigest(),
            "size": len(self.release_bytes),
        }), encoding="utf-8")
        self.app = service.create_app(Path(self.temp.name) / "test.db", release_root)
        self.client = TestClient(TestServer(self.app))
        await self.client.start_server()
        self.cookie = ""
        self.csrf = ""

    async def asyncTearDown(self) -> None:
        await self.client.close()
        self.temp.cleanup()

    def headers(self, *, csrf: bool = False) -> dict[str, str]:
        headers = {"Cookie": self.cookie} if self.cookie else {}
        if csrf:
            headers["X-CSRF-Token"] = self.csrf
        return headers

    async def json_request(self, method: str, path: str, body=None, *, csrf: bool = False):
        response = await self.client.request(method, path, json=body, headers=self.headers(csrf=csrf))
        data = await response.json()
        return response, data

    async def bootstrap_and_login(self, *, keep_presets: bool = False) -> None:
        response, data = await self.json_request(
            "POST", "/api/bootstrap", {"bootstrapToken": "test-bootstrap-token", "password": "AdminPassword123"}
        )
        self.assertEqual(response.status, 200, data)
        if not keep_presets:
            # Existing feature fixtures create their own class roster.
            self.app[service.STORE_KEY].run('DELETE FROM classes')
        response, data = await self.json_request(
            "POST", "/api/auth/login", {"username": "ICe", "password": "AdminPassword123"}
        )
        self.assertEqual(response.status, 200, data)
        self.cookie = response.headers["Set-Cookie"].split(";", 1)[0]
        self.csrf = data["user"]["csrfToken"]

    async def enroll_test_device(self) -> dict:
        await self.bootstrap_and_login()
        response, class_data = await self.json_request(
            "POST", "/api/classes", {"name": "高一（1）班"}, csrf=True
        )
        self.assertEqual(response.status, 201, class_data)
        response, code_data = await self.json_request(
            "POST", f"/api/classes/{class_data['id']}/enrollment-code", {}, csrf=True
        )
        self.assertEqual(response.status, 200, code_data)
        response, device = await self.json_request(
            "POST", "/api/device/enroll", {"code": code_data["code"], "deviceName": "更新测试电脑"}
        )
        self.assertEqual(response.status, 200, device)
        return device

class ICeClassServerTest(ServerTestCase):
    async def test_aliases_keep_query_and_load_relative_assets(self):
        for route, asset in [('/ideas', 'ideas.js'), ('/homework/classroom', 'home.js')]:
            response = await self.client.get(route + '?view=one&view=two', allow_redirects=False)
            self.assertEqual(response.status, 302)
            self.assertEqual(response.headers['Location'], route + '/?view=one&view=two')
            self.assertEqual((await self.client.get(route + '/' + asset)).status, 200)

    async def test_device_move_invalidates_all_late_writes_even_after_return(self):
        device = await self.enroll_test_device()
        db = self.app[service.STORE_KEY]
        did, cid = device['deviceId'], device['classId']
        _, other = await self.json_request('POST', '/api/classes', {'name': '高一（2）班'}, csrf=True)
        suffix = '?deviceId=' + did
        auth = {'Authorization': 'Bearer ' + device['deviceToken']}
        before = {**auth, 'X-ICeClass-Class': cid, 'X-ICeClass-Binding': '0'}
        sync = '/api/reading/offline/sync' + suffix
        self.assertEqual((await self.client.post(sync, headers=before, json={'batches': []})).status, 200)
        self.assertIsNotNone(db.one('SELECT * FROM reading_sync_state WHERE device_id=?', (did,)))
        for version, target in enumerate([other['id'], cid], 1):
            response, _ = await self.json_request('PATCH', '/api/devices/' + did, {'classId': target}, csrf=True)
            self.assertEqual(response.status, 200)
            for headers in (auth, before):
                form = FormData()
                form.add_field('audio', self.wav_bytes(), filename='voice.wav', content_type='audio/wav')
                self.assertEqual((await self.client.post('/api/classroom-voice' + suffix, headers=headers, data=form)).status, 401)
                for path, extra in [('/api/ideas/student', {'X-ICeClass-Device-Id': did}),
                                    ('/api/island/device/ack' + suffix, {}),
                                    ('/api/self-study/device/observe', {'X-ICeClass-Device': did}),
                                    (sync, {})]:
                    response = await self.client.post(path, headers={**headers, **extra}, json={'revision': 1})
                    self.assertEqual(response.status, 401, path)
            for table in ('reading_sync_state', 'island_delivery', 'classroom_voice_messages', 'self_study_usage'):
                self.assertIsNone(db.one('SELECT 1 FROM ' + table))
            async with self.client.ws_connect('/ws/device' + suffix, headers=auth) as socket:
                binding = await socket.receive_json()
                self.assertEqual((binding['classId'], binding['bindingVersion']), (target, version))
            fresh = {**auth, 'X-ICeClass-Class': target, 'X-ICeClass-Binding': str(version)}
            self.assertEqual((await self.client.get('/api/island/device' + suffix, headers=fresh)).status, 200)
            context = await self.client.get('/api/ideas/student/context', headers={**fresh, 'X-ICeClass-Device-Id': did})
            self.assertEqual((await context.json())['classId'], target)
            self.assertEqual((await self.client.post(sync, headers=fresh, json={'batches': []})).status, 200)
        form = FormData()
        form.add_field('audio', self.wav_bytes(), filename='voice.wav', content_type='audio/wav')
        response = await self.client.post('/api/classroom-voice' + suffix, headers=fresh, data=form)
        self.assertEqual(response.status, 202)
        self.assertEqual(db.one('SELECT class_id FROM classroom_voice_messages')['class_id'], cid)

    async def test_lost_enrollment_reply_recovers_without_reusing_invite(self):
        device = await self.enroll_test_device()
        auth = {'Authorization': 'Bearer ' + device['deviceToken']}
        _, other = await self.json_request('POST', '/api/classes', {'name': '高一（2）班'}, csrf=True)
        _, invite = await self.json_request('POST', '/api/classes/' + other['id'] + '/enrollment-code', {}, csrf=True)
        path, proof = '/api/device/enroll', 'ab' * 32
        body = {'code': invite['code'], 'replaceDeviceId': device['deviceId'], 'enrollmentProof': proof}
        first = await self.client.post(path, headers=auth, json=body)
        self.assertEqual(first.status, 200)
        result = await first.json()
        self.assertEqual(result['bindingVersion'], 1)
        for response in [await self.client.post(path, headers=auth, json=body),
                         await self.client.post(path, json={'recoverOnly': True, 'enrollmentProof': proof})]:
            self.assertEqual(response.status, 200)
            self.assertTrue(await response.json() == result)
        self.assertEqual((await self.client.post(path, json={'recoverOnly': True, 'enrollmentProof': 'cd'*32})).status, 404)
        self.assertEqual(result['deviceId'], device['deviceId'])
        self.assertEqual(result['classId'], other['id'])
        self.assertEqual(self.app[service.STORE_KEY].one('SELECT count(*) n FROM devices')['n'], 1)
        await self.json_request('PATCH', '/api/devices/' + device['deviceId'], {'enabled': False}, csrf=True)
        self.assertEqual((await self.client.post(path, json={'recoverOnly': True, 'enrollmentProof': proof})).status, 409)

    async def test_text_notice_retries_only_the_same_confirmed_intent(self):
        device = await self.enroll_test_device()
        body = {'classId': device['classId'], 'text': '同文通知', 'alertLevel': 'info',
                'quietAcknowledged': True, 'operationId': 'first-notice-intent'}

        async def send(payload, status=202):
            response, data = await self.json_request('POST', '/api/shouts', payload, csrf=True)
            self.assertEqual(response.status, status)
            return data

        first = await send(body)
        self.assertEqual(first['status'], 'offline')
        await send({**body, 'text': '另一条通知'}, 409)
        async with self.client.ws_connect('/ws/device?deviceId=' + device['deviceId'],
                                          headers={'Authorization': 'Bearer ' + device['deviceToken']}) as ws:
            await ws.receive_json()
            replay = await send(body)
            self.assertEqual((replay['id'], replay['status']), (first['id'], 'offline'))
            second = await send({**body, 'operationId': 'second-notice-intent'})
            self.assertNotEqual(first['id'], second['id'])
            self.assertEqual((await ws.receive_json(timeout=2))['message_id'], second['id'])
            self.assertEqual(self.app[service.STORE_KEY].one('SELECT count(*) n FROM shouts')['n'], 2)

    async def test_voice_two_screens_and_ambiguous_retry(self):
        first = await self.enroll_test_device()
        cid = first['classId']
        _, invite = await self.json_request('POST', '/api/classes/' + cid + '/enrollment-code', {}, csrf=True)
        _, second = await self.json_request('POST', '/api/device/enroll', {'code': invite['code']})
        db = self.app[service.STORE_KEY]
        def auth(device):
            return {'Authorization': 'Bearer ' + device['deviceToken']}

        async def send():
            form = FormData()
            form.add_field('classId', cid)
            form.add_field('operationId', 'synthetic-intent-123')
            form.add_field('quietAcknowledged', 'true')
            form.add_field('audio', self.wav_bytes(), filename='voice.wav', content_type='audio/wav')
            response = await self.client.post('/api/shouts', data=form, headers=self.headers(csrf=True))
            self.assertEqual(response.status, 202)
            return await response.json()

        async with self.client.ws_connect('/ws/device?deviceId=' + first['deviceId'], headers=auth(first)) as a, \
                self.client.ws_connect('/ws/device?deviceId=' + second['deviceId'], headers=auth(second)) as b:
            await a.receive_json()
            await b.receive_json()
            original, retry = await asyncio.gather(send(), send())
            mid = original['id']
            self.assertEqual(mid, retry['id'])
            self.assertEqual(db.one('SELECT count(*) n FROM shouts')['n'], 1)
            for screen in (a, b):
                self.assertEqual((await screen.receive_json(timeout=2))['message_id'], mid)
            for screen, device in [(a, first), (b, second)]:
                response = await self.client.get('/api/shouts/' + mid + '/audio?deviceId=' + device['deviceId'], headers=auth(device))
                self.assertEqual(await response.read(), self.wav_bytes())
                if screen is a:
                    await screen.send_json({'type': 'ack', 'message_id': mid, 'status': 'failed'})
                    await screen.send_json({'type': 'heartbeat'})
                    await screen.receive_json(timeout=2)
                    partial = db.one('SELECT status,status_detail FROM shouts WHERE id=?', (mid,))
                    self.assertEqual(partial['status'], 'received')
                    self.assertIn('1/2', partial['status_detail'])
                await screen.send_json({'type': 'ack', 'message_id': mid, 'status': 'displayed'})
                if screen is a:
                    await screen.send_json({'type': 'ack', 'message_id': mid, 'status': 'failed'})
                await screen.send_json({'type': 'heartbeat'})
                self.assertEqual((await screen.receive_json(timeout=2))['type'], 'heartbeat_ack')
                service.cleanup_records(db, service.now_ms())
                self.assertEqual(bool(db.one('SELECT audio_path FROM shouts WHERE id=?', (mid,))['audio_path']), screen is a)
            final = await send()
            self.assertEqual((final['id'], final['status'], final['replayed']), (mid, 'displayed', True))
            self.assertIn('2/2，失败 0 台', final['detail'])

    async def test_deleted_voice_notice_retry_does_not_recreate_or_rebroadcast_audio(self):
        device = await self.enroll_test_device()

        async def send(operation):
            form = FormData()
            form.add_field('classId', device['classId'])
            form.add_field('operationId', operation)
            form.add_field('quietAcknowledged', 'true')
            form.add_field('audio', self.wav_bytes(), filename='voice.wav', content_type='audio/wav')
            response = await self.client.post('/api/shouts', data=form, headers=self.headers(csrf=True))
            return response.status, await response.json()

        async with self.client.ws_connect('/ws/device?deviceId=' + device['deviceId'],
                headers={'Authorization': 'Bearer ' + device['deviceToken']}) as screen:
            await screen.receive_json(timeout=2)
            status, first = await send('deleted-voice-request')
            self.assertEqual(status, 202, first)
            self.assertEqual((await screen.receive_json(timeout=2))['message_id'], first['id'])
            response, _ = await self.json_request('DELETE', '/api/history/' + first['id'], csrf=True)
            self.assertEqual(response.status, 200)
            self.assertEqual((await send('deleted-voice-request'))[0], 409)
            self.assertEqual(list(self.app[service.AUDIO_ROOT_KEY].glob('*.wav')), [])
            self.assertEqual((await self.json_request('GET', '/api/history'))[1]['history'], [])
            status, next_notice = await send('another-voice-request')
            self.assertEqual(status, 202, next_notice)
            self.assertNotEqual(first['id'], next_notice['id'])
            self.assertEqual((await screen.receive_json(timeout=2))['message_id'], next_notice['id'])

    async def test_voice_partial_delivery_settles_per_screen_even_with_early_ack(self):
        first = await self.enroll_test_device()
        cid = first['classId']
        _, invite = await self.json_request('POST', '/api/classes/' + cid + '/enrollment-code', {}, csrf=True)
        _, second = await self.json_request('POST', '/api/device/enroll', {'code': invite['code']})
        db, room = self.app[service.STORE_KEY], self.app[service.ROOMS_KEY]
        audio = self.wav_bytes()

        class Screen:
            closed = False

            def __init__(self, *, broken=False, early=None):
                self.broken, self.early = broken, early

            async def close(self, **kwargs):
                self.closed = True

            async def send_str(self, data):
                if self.early:
                    room.delivery.record_ack(cid, {'message_id': json.loads(data)['message_id'],
                                           'status': self.early}, first['deviceId'])
                if self.broken:
                    raise ConnectionResetError()

        async def send(screens):
            room.sockets[cid] = screens
            form = FormData()
            form.add_field('classId', cid)
            form.add_field('quietAcknowledged', 'true')
            form.add_field('audio', audio, filename='voice.wav', content_type='audio/wav')
            response = await self.client.post('/api/shouts', data=form, headers=self.headers(csrf=True))
            self.assertEqual(response.status, 202)
            return (await response.json())['id']

        def result(mid):
            return db.one('SELECT status,status_detail,audio_path FROM shouts WHERE id=?', (mid,))

        mid = await send({Screen(): first['deviceId'], Screen(): second['deviceId']})
        deadline = room.delivery.voice_deadlines[mid]
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'displayed'}, first['deviceId'])
        room.delivery.record_ack('other', {'message_id': mid, 'status': 'displayed'}, second['deviceId'])
        self.assertFalse(deadline.cancelled())
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'acknowledged'}, second['deviceId'])
        self.assertNotIn(mid, room.delivery.voice_deadlines)
        self.assertTrue(deadline.cancelled())
        self.assertIsNone(result(mid)['audio_path'])

        mid = await send({Screen(): first['deviceId']})
        deadline = room.delivery.voice_deadlines[mid]
        response, _ = await self.json_request('DELETE', '/api/history/' + mid, csrf=True)
        self.assertEqual(response.status, 200)
        self.assertTrue(deadline.cancelled())
        self.assertNotIn(mid, room.delivery.voice_deadlines)

        # One broken connection for the reachable device must not count as a second failure.
        mid = await send({Screen(broken=True): first['deviceId'], Screen(): first['deviceId'],
                          Screen(broken=True): second['deviceId']})
        terminals = {t['device_id']: t['terminal'] for t in db.all(
            'SELECT device_id, terminal FROM shout_targets WHERE message_id=?', (mid,))}
        self.assertEqual(terminals, {first['deviceId']: None, second['deviceId']: 'failed'})
        self.assertEqual(result(mid)['status'], 'sent')  # A transport failure is not a device receipt.
        self.assertIn('1/2，失败 1 台', result(mid)['status_detail'])
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'received'}, first['deviceId'])
        self.assertEqual(result(mid)['status'], 'received')
        self.assertIn('1/2，失败 1 台', result(mid)['status_detail'])
        service.cleanup_records(db, service.now_ms())
        response = await self.client.get('/api/shouts/' + mid + '/audio?deviceId=' + first['deviceId'],
                                         headers={'Authorization': 'Bearer ' + first['deviceToken']})
        self.assertEqual(await response.read(), audio)
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'displayed'}, first['deviceId'])
        self.assertIn('2/2，失败 1 台', result(mid)['status_detail'])
        self.assertIsNone(result(mid)['audio_path'])

        mid = await send({Screen(early='received', broken=True): first['deviceId'], Screen(): second['deviceId']})
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'displayed'}, second['deviceId'])
        self.assertIsNotNone(result(mid)['audio_path'])
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'acknowledged'}, first['deviceId'])
        self.assertIsNone(result(mid)['audio_path'])
        self.assertIn('2/2，失败 0 台', result(mid)['status_detail'])

        for ack, status, failed in [('acknowledged', 'displayed', 1), ('failed', 'failed', 2)]:
            mid = await send({Screen(early=ack): first['deviceId'], Screen(broken=True): second['deviceId']})
            row = result(mid)
            self.assertEqual(row['status'], status)
            self.assertIn(f'2/2，失败 {failed} 台', row['status_detail'])
            self.assertIsNone(row['audio_path'])
            self.assertNotIn(mid, room.delivery.voice_deadlines)
            self.assertFalse((self.app[service.AUDIO_ROOT_KEY] / f'{mid}.wav').exists())

        mid = await send({Screen(early='displayed'): first['deviceId'], Screen(): second['deviceId']})
        self.assertIn(mid, room.delivery.voice_deadlines)
        room.delivery.schedule_voice_deadline(mid, cid, service.now_ms())
        await asyncio.sleep(.02)
        self.assertNotIn(mid, room.delivery.voice_deadlines)
        self.assertIn('超时未确认 1 台', result(mid)['status_detail'])
        self.assertIsNone(result(mid)['audio_path'])

        async def pending(mid):
            _, data = await self.json_request('GET', f'/api/history?classId={cid}')
            return next(item['delivery_pending'] for item in data['history'] if item['id'] == mid)

        for early in ('displayed', 'acknowledged', 'failed', None):
            mid = await send({Screen(early=early): first['deviceId'], Screen(): second['deviceId']})
            self.assertTrue(await pending(mid))
            expires = db.one('SELECT expires_at FROM shouts WHERE id=?', (mid,))['expires_at']
            service.cleanup_records(db, expires)
            self.assertFalse(await pending(mid))
            settled = result(mid)
            self.assertEqual(settled['status'], 'displayed' if early in ('displayed', 'acknowledged') else 'failed')
            self.assertIn('超时未确认 1 台' if early else '超时未确认 2 台', settled['status_detail'])
            self.assertIsNone(settled['audio_path'])
            self.assertIsNone(db.one('SELECT 1 FROM shout_targets WHERE message_id=? AND terminal IS NULL', (mid,)))
            service.cleanup_records(db, expires + 1)
            self.assertEqual(result(mid), settled)
            room.delivery.record_ack(cid, {'message_id': mid, 'status': 'displayed'}, second['deviceId'])
            self.assertEqual(result(mid)['status'], 'displayed')
            self.assertIn('2/2' if early else '超时未确认 1 台', result(mid)['status_detail'])

        mid = await send({Screen(broken=True): first['deviceId'], Screen(broken=True): second['deviceId']})
        self.assertEqual(result(mid)['status'], 'offline')
        self.assertNotIn(mid, room.delivery.voice_deadlines)
        self.assertIsNone(result(mid)['audio_path'])

        mid = await send({Screen(): first['deviceId']})
        deadline = room.delivery.voice_deadlines[mid]
        db.run('DELETE FROM shouts WHERE id=?', (mid,))
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'displayed'}, first['deviceId'])
        self.assertTrue(deadline.cancelled())
        self.assertNotIn(mid, room.delivery.voice_deadlines)

        mid = await send({Screen(): first['deviceId']})
        deadline = room.delivery.voice_deadlines[mid]
        response, _ = await self.json_request('DELETE', '/api/classes/' + cid, {'confirmName': '高一（1）班'}, csrf=True)
        self.assertEqual(response.status, 200)
        self.assertTrue(deadline.cancelled())
        self.assertNotIn(mid, room.delivery.voice_deadlines)

    async def test_receipt_before_socket_reset_wins_over_transport_failure(self):
        device = await self.enroll_test_device()
        cid, did = device['classId'], device['deviceId']
        room, db = self.app[service.ROOMS_KEY], self.app[service.STORE_KEY]

        class Screen:
            closed = False

            async def send_str(self, data):
                message = json.loads(data)
                room.delivery.record_ack(cid, {'message_id': message['message_id'], 'status': ack}, did)
                # The frame reached the whiteboard, but the socket failed while draining.
                raise ConnectionResetError()

        for ack in ('received', 'acknowledged'):
            for voice in (False, True):
                with self.subTest(ack=ack, voice=voice):
                    room.sockets[cid] = {Screen(): did}
                    if voice:
                        form = FormData()
                        form.add_field('classId', cid)
                        form.add_field('quietAcknowledged', 'true')
                        form.add_field('audio', self.wav_bytes(), filename='voice.wav', content_type='audio/wav')
                        response = await self.client.post('/api/shouts', data=form, headers=self.headers(csrf=True))
                        result = await response.json()
                    else:
                        response, result = await self.json_request('POST', '/api/shouts', {
                            'classId': cid, 'text': '请带好课本', 'quietAcknowledged': True,
                        }, csrf=True)
                    self.assertEqual(response.status, 202)
                    mid = result['id']
                    row = db.one('SELECT status, acknowledged_at, audio_path FROM shouts WHERE id=?', (mid,))
                    self.assertEqual(row['status'], 'received' if ack == 'received' else 'displayed')
                    self.assertEqual(row['acknowledged_at'] is not None, ack == 'acknowledged')
                    self.assertNotEqual(result['status'], 'offline')
                    if voice:
                        self.assertEqual(bool(row['audio_path']), ack == 'received')
                        self.assertEqual(mid in room.delivery.voice_deadlines, ack == 'received')

    async def test_voice_timer_cleanup_batches_reads_and_keeps_live_messages(self):
        device = await self.enroll_test_device()
        cid = device['classId']
        db, delivery = self.app[service.STORE_KEY], self.app[service.ROOMS_KEY].delivery
        now = service.now_ms()
        for i in range(1100):
            delivery.schedule_voice_deadline(str(i), cid, now + 60_000)
        for mid in ('0', '507', '1099', 'removed'):
            db.run("""INSERT INTO shouts(id,class_id,sender_id,sender_name,text,status,created_at,expires_at,content_type,audio_path)
                      SELECT ?,?,id,'教师','通知','sent',?,?,'audio',? FROM users LIMIT 1""",
                   (mid, cid, now, now + 60_000, mid + '.wav'))
        delivery.schedule_voice_deadline('removed', cid, now + 60_000)
        db.run("UPDATE shouts SET audio_path=NULL WHERE id='removed'")
        old = delivery.voice_deadlines.copy()
        queries = []
        db.db.set_trace_callback(queries.append)
        try:
            delivery.prune_voice_deadlines()
        finally:
            db.db.set_trace_callback(None)
        self.assertEqual(set(delivery.voice_deadlines), {'0', '507', '1099'})
        self.assertTrue(all(timer.cancelled() == (mid not in delivery.voice_deadlines) for mid, timer in old.items()))
        self.assertLessEqual(len(queries), 4)

    async def test_pending_voice_deadline_restarts_until_last_ack(self):
        device = await self.enroll_test_device()
        cid, did = device['classId'], device['deviceId']
        async with self.client.ws_connect('/ws/device?deviceId=' + did,
                headers={'Authorization': 'Bearer ' + device['deviceToken']}) as screen:
            await screen.receive_json()
            form = FormData()
            form.add_field('classId', cid)
            form.add_field('quietAcknowledged', 'true')
            form.add_field('audio', self.wav_bytes(), filename='voice.wav', content_type='audio/wav')
            response = await self.client.post('/api/shouts', data=form, headers=self.headers(csrf=True))
            self.assertEqual(response.status, 202)
            mid = (await screen.receive_json(timeout=2))['message_id']
        old = self.app[service.ROOMS_KEY].delivery.voice_deadlines[mid]
        await self.client.close()
        self.assertTrue(old.cancelled())
        self.app = service.create_app(Path(self.temp.name) / 'test.db', Path(self.temp.name) / 'receiver_release')
        self.client = TestClient(TestServer(self.app))
        await self.client.start_server()
        room = self.app[service.ROOMS_KEY]
        deadline = room.delivery.voice_deadlines[mid]
        self.assertFalse(deadline.cancelled())
        room.delivery.record_ack(cid, {'message_id': mid, 'status': 'displayed'}, did)
        self.assertTrue(deadline.cancelled())
        self.assertNotIn(mid, room.delivery.voice_deadlines)

    async def test_shout_acknowledgment_is_explicit_scoped_and_monotonic(self) -> None:
        device = await self.enroll_test_device()
        class_id = device["classId"]
        ws = await self.client.ws_connect(
            f"/ws/device?deviceId={device['deviceId']}",
            headers={"Authorization": f"Bearer {device['deviceToken']}"},
        )
        await ws.receive_json()
        response, sent = await self.json_request("POST", "/api/shouts", {
            "classId": class_id, "text": "请带好练习册", "alertLevel": "info",
            "displayDurationSec": 8, "ttsVolume": 0, "ttsSpeed": 0,
        }, csrf=True)
        self.assertEqual(response.status, 202, sent)
        payload = await ws.receive_json()
        record = self.app[service.ROOMS_KEY].delivery.record_ack
        record(class_id, {"message_id": sent["id"], "status": "displayed", "detail": "已展示"})
        _, data = await self.json_request("GET", f"/api/history?classId={class_id}")
        self.assertEqual(data["history"][0]["status"], "displayed")
        self.assertIsNone(data["history"][0]["acknowledged_at"])
        record("another-class", {"message_id": sent["id"], "status": "acknowledged"})
        self.assertIsNone(self.app[service.STORE_KEY].one("SELECT acknowledged_at FROM shouts WHERE id=?", (sent["id"],))["acknowledged_at"])
        await ws.send_json({"type": "ack", "message_id": payload["message_id"], "status": "acknowledged"})
        for _ in range(30):
            _, data = await self.json_request("GET", f"/api/history?classId={class_id}")
            if data["history"][0]["acknowledged_at"]:
                break
            await __import__("asyncio").sleep(.01)
        acknowledged = data["history"][0]["acknowledged_at"]
        self.assertIsNotNone(acknowledged)
        for status in ("received", "displayed", "failed", "acknowledged"):
            record(class_id, {"message_id": sent["id"], "status": status, "detail": "晚到回执"})
        _, data = await self.json_request("GET", f"/api/history?classId={class_id}")
        row = data["history"][0]
        self.assertEqual(row["status"], "displayed")
        self.assertEqual(row["acknowledged_at"], acknowledged)
        self.assertEqual(row["status_detail"], "教室已点击“已知晓”")
        exported = await self.client.get(f"/api/history/export?classId={class_id}", headers=self.headers())
        self.assertEqual(exported.status, 200)
        csv_rows = list(csv.reader(io.StringIO(await exported.text())))
        self.assertIn("人工知晓时间", csv_rows[0])
        self.assertTrue(csv_rows[1][csv_rows[0].index("人工知晓时间")])
        await ws.close()

    async def test_login_reports_remaining_attempts_blocks_at_ten_and_expires(self) -> None:
        await self.bootstrap_and_login()
        timestamp = service.now_ms()
        wrong = {"username": "ice", "password": "IncorrectPassword"}
        correct = {"username": "ICE", "password": "AdminPassword123"}
        with patch.object(service, "now_ms", return_value=timestamp):
            for count in range(1, 10):
                response, data = await self.json_request("POST", "/api/auth/login", wrong)
                self.assertEqual(response.status, 401, data)
                self.assertIn(f"已连续输错 {count} 次", data["error"])
                self.assertIn(f"还可尝试 {10 - count} 次", data["error"])
            response, data = await self.json_request("POST", "/api/auth/login", wrong)
            self.assertEqual(response.status, 429, data)
            self.assertIn("已连续输错 10 次", data["error"])
            self.assertIn("5 分钟", data["error"])
            self.assertEqual(response.headers["Retry-After"], "300")
        with patch.object(service, "now_ms", return_value=timestamp + 65_000):
            response, data = await self.json_request("POST", "/api/auth/login", correct)
            self.assertEqual(response.status, 429, data)
            self.assertEqual(data["retryAfterSeconds"], 235)
            self.assertIn("3 分 55 秒", data["error"])
        with patch.object(service, "now_ms", return_value=timestamp + 300_000):
            response, data = await self.json_request("POST", "/api/auth/login", correct)
            self.assertEqual(response.status, 200, data)
        self.assertEqual(self.app[service.STORE_KEY].all("SELECT * FROM login_failures"), [])

    async def test_login_accepts_old_five_attempt_block_and_success_resets_count(self) -> None:
        await self.bootstrap_and_login()
        wrong = {"username": "ice", "password": "IncorrectPassword"}
        await self.json_request("POST", "/api/auth/login", wrong)
        db = self.app[service.STORE_KEY]
        db.run("UPDATE login_failures SET failures=5, blocked_until=?", (service.now_ms() + 300_000,))
        response, data = await self.json_request("POST", "/api/auth/login", {"username": "ICe", "password": "AdminPassword123"})
        self.assertEqual(response.status, 200, data)
        response, data = await self.json_request("POST", "/api/auth/login", wrong)
        self.assertEqual(response.status, 401, data)
        self.assertIn("已连续输错 1 次，还可尝试 9 次", data["error"])

    async def test_login_limits_sources_across_accounts_and_accounts_across_sources(self) -> None:
        await self.bootstrap_and_login()
        with patch('login_security.SOURCE_FAILURE_LIMIT', 3), patch('login_security.ACCOUNT_FAILURE_LIMIT', 3):
            for index in range(3):
                response = await self.client.post('/api/auth/login', headers={'X-Real-IP': '192.0.2.1'},
                    json={'username': f'fixture{index}', 'password': 'IncorrectPassword'})
                self.assertEqual(response.status, 429 if index == 2 else 401)
                await response.read()
            correct = {'username': 'ICe', 'password': 'AdminPassword123'}
            response = await self.client.post('/api/auth/login', headers={'X-Real-IP': '192.0.2.1'}, json=correct)
            self.assertEqual(response.status, 429)
            self.assertIn('Retry-After', response.headers)
            await response.read()
            for index in range(3):
                response = await self.client.post('/api/auth/login', headers={'X-Real-IP': f'192.0.2.{index + 2}'},
                    json={**correct, 'password': 'IncorrectPassword'})
                self.assertEqual(response.status, 429 if index == 2 else 401)
                await response.read()
            response = await self.client.post('/api/auth/login', headers={'X-Real-IP': '192.0.2.6'}, json=correct)
            self.assertEqual(response.status, 429)
            await response.read()

    async def test_unknown_staff_login_still_verifies_off_the_event_loop(self) -> None:
        await self.bootstrap_and_login()
        calls = []
        verify_password = service.verify_password

        def observe(password, encoded):
            calls.append((threading.get_ident(), encoded))
            return verify_password(password, encoded)

        with patch.object(service, 'verify_password', observe):
            for username in ('ICe', 'fixture-unknown'):
                response, _ = await self.json_request('POST', '/api/auth/login',
                    {'username': username, 'password': 'IncorrectPassword'})
                self.assertEqual(response.status, 401)
        self.assertEqual(len(calls), 2)
        self.assertTrue(all(thread != threading.get_ident() for thread, _ in calls))
        self.assertEqual(calls[1][1], service.DUMMY_PASSWORD_HASH)

    async def test_complete_teacher_and_device_flow(self) -> None:
        await self.bootstrap_and_login()

        response, data = await self.json_request(
            "POST", "/api/classes", {"name": "高一（1）班"}, csrf=True
        )
        self.assertEqual(response.status, 201, data)
        class_id = data["id"]

        response, data = await self.json_request(
            "POST", "/api/teachers",
            {"username": "teacher1", "displayName": "测试教师", "password": "TeacherPassword123", "classIds": [class_id]},
            csrf=True,
        )
        self.assertEqual(response.status, 201, data)

        response, data = await self.json_request(
            "POST", f"/api/classes/{class_id}/enrollment-code", {}, csrf=True
        )
        self.assertEqual(response.status, 200, data)
        enrollment_code = data["code"]

        response, device = await self.json_request(
            "POST", "/api/device/enroll", {"code": enrollment_code, "deviceName": "教室测试电脑"}
        )
        self.assertEqual(response.status, 200, device)

        ws = await self.client.ws_connect(
            f"/ws/device?deviceId={device['deviceId']}",
            headers={"Authorization": f"Bearer {device['deviceToken']}"},
        )
        connected = await ws.receive_json()
        self.assertEqual(connected["type"], "connected")

        response, sent = await self.json_request(
            "POST", "/api/shouts",
            {"classId": class_id, "text": "全班保持安静", "ttsVolume": 1, "ttsSpeed": 0, "displayDurationSec": 10, "alertLevel": "warning"},
            csrf=True,
        )
        self.assertEqual(response.status, 202, sent)
        self.assertEqual(sent["status"], "sent")
        payload = await ws.receive_json()
        self.assertEqual(payload["data"]["text"], "全班保持安静")
        await ws.send_str(json.dumps({"type": "ack", "message_id": payload["message_id"], "status": "displayed"}))

        for _ in range(20):
            response, history = await self.json_request("GET", f"/api/history?classId={class_id}")
            if history["history"][0]["status"] == "displayed":
                break
            await __import__("asyncio").sleep(0.01)
        self.assertEqual(response.status, 200, history)
        self.assertEqual(history["history"][0]["status"], "displayed")
        await ws.close()

        shout_id = sent["id"]
        response, denied = await self.json_request("DELETE", f"/api/history/{shout_id}")
        self.assertEqual(response.status, 403, denied)
        response, deleted = await self.json_request("DELETE", f"/api/history/{shout_id}", csrf=True)
        self.assertEqual(response.status, 200, deleted)
        response, history = await self.json_request("GET", f"/api/history?classId={class_id}")
        self.assertEqual(response.status, 200, history)
        self.assertEqual(history["history"], [])

    async def test_csrf_and_teacher_permissions(self) -> None:
        await self.bootstrap_and_login()
        response, data = await self.json_request("POST", "/api/classes", {"name": "高二（1）班"})
        self.assertEqual(response.status, 403, data)

        response, data = await self.json_request("POST", "/api/classes/batch", {"grade": "高三", "start": 1, "end": 20}, csrf=True)
        self.assertEqual(response.status, 200, data)
        self.assertEqual(len(data["created"]), 20)

        response, teacher_class = await self.json_request(
            "POST", "/api/classes", {"name": "高二（2）班"}, csrf=True
        )
        self.assertEqual(response.status, 201, teacher_class)
        response, other_class = await self.json_request(
            "POST", "/api/classes", {"name": "高二（3）班"}, csrf=True
        )
        self.assertEqual(response.status, 201, other_class)
        response, teacher = await self.json_request(
            "POST", "/api/teachers",
            {
                "username": "limited.teacher",
                "displayName": "受限教师",
                "password": "TeacherPassword123",
                "classIds": [teacher_class["id"]],
            },
            csrf=True,
        )
        self.assertEqual(response.status, 201, teacher)

        self.cookie = ""
        self.csrf = ""
        response, login = await self.json_request(
            "POST", "/api/auth/login", {"username": "limited.teacher", "password": "TeacherPassword123"}
        )
        self.assertEqual(response.status, 200, login)
        self.cookie = response.headers["Set-Cookie"].split(";", 1)[0]
        self.csrf = login["user"]["csrfToken"]
        response, denied = await self.json_request(
            "POST", "/api/shouts",
            {"classId": other_class["id"], "text": "无权发送", "alertLevel": "urgent"},
            csrf=True,
        )
        self.assertEqual(response.status, 403, denied)

    async def test_receiver_update_requires_bound_device(self) -> None:
        response = await self.client.get("/api/receiver/update?currentVersion=1.0.0")
        self.assertEqual(response.status, 401)

    async def test_static_page_allows_local_recording_preview(self) -> None:
        response = await self.client.get("/")
        self.assertEqual(response.status, 200)
        page = await response.text()
        self.assertIn("教室来音", page)
        policy = response.headers.get("Content-Security-Policy", "")
        self.assertIn("media-src 'self' blob:", policy)

    async def test_reading_uses_a_fresh_nonce_for_activities_and_styles(self) -> None:
        nonces = set()
        for _ in range(2):
            response = await self.client.get('/reading/')
            self.assertEqual(response.status, 200)
            policy = response.headers['Content-Security-Policy']
            self.assertIn("script-src 'nonce-", policy)
            nonce = policy.split("script-src 'nonce-", 1)[1].split("'", 1)[0]
            self.assertRegex(nonce, r'^[A-Za-z0-9_-]{24}$')
            self.assertNotIn("'unsafe-inline'", policy)
            self.assertIn(f"style-src 'nonce-{nonce}'", policy)
            self.assertEqual(response.headers['X-Frame-Options'], 'SAMEORIGIN')
            page = await response.text()
            self.assertIn(f'<script nonce="{nonce}" src="/reading/activities.js">', page)
            self.assertIn(f'<link nonce="{nonce}" rel="stylesheet" href="/reading/page.css">', page)
            nonces.add(nonce)
        self.assertEqual(len(nonces), 2)

    async def test_static_page_allows_private_photo_blob_preview(self) -> None:
        response = await self.client.get("/")
        self.assertEqual(response.status, 200)
        policy = response.headers.get("Content-Security-Policy", "")
        images = next(part.strip().split()[1:] for part in policy.split(';') if part.strip().startswith('img-src '))
        self.assertEqual(set(images), {"'self'", 'data:', 'blob:'})

    async def test_public_static_compression_and_cache_do_not_affect_private_responses(self) -> None:
        response = await self.client.get('/ui.css?v=fixture', headers={'Accept-Encoding': 'gzip'})
        self.assertEqual(response.status, 200)
        self.assertEqual(response.headers['Content-Encoding'], 'gzip')
        self.assertEqual(response.headers['Vary'], 'Accept-Encoding')
        self.assertEqual(response.headers['Cache-Control'], 'public, max-age=3600')
        compressed_etag = response.headers['ETag']
        self.assertTrue(compressed_etag.startswith('W/'))
        self.assertNotIn('Accept-Ranges', response.headers)
        css = await response.read()
        self.assertEqual(css, (service.WEB_ROOT / 'ui.css').read_bytes())

        response = await self.client.get('/ui.css', headers={'Accept-Encoding': 'gzip;q=0'})
        self.assertNotIn('Content-Encoding', response.headers)
        self.assertEqual(response.headers['Cache-Control'], 'public, no-cache')
        etag = response.headers['ETag']
        self.assertEqual(compressed_etag, 'W/' + etag)
        await response.read()
        response = await self.client.get('/ui.css', headers={'Accept-Encoding': 'identity', 'If-None-Match': etag})
        self.assertEqual(response.status, 304)

        for method, conditional, status in (
                ('GET', f'If-None-Match: {compressed_etag}\r\n', b'304'), ('HEAD', '', b'200')):
            reader, writer = await asyncio.open_connection(self.client.host, self.client.port)
            try:
                writer.write((f'{method} /ui.css HTTP/1.1\r\nHost: localhost\r\nAccept-Encoding: gzip\r\n'
                              f'{conditional}Connection: close\r\n\r\n').encode('ascii'))
                await writer.drain()
                headers, separator, body = (await asyncio.wait_for(reader.read(), 5)).partition(b'\r\n\r\n')
            finally:
                writer.close()
                await writer.wait_closed()
            self.assertTrue(separator)
            self.assertTrue(headers.startswith(b'HTTP/1.1 ' + status))
            self.assertIn(b'Vary: Accept-Encoding', headers)
            self.assertEqual(body, b'')

        for path in ('/', '/api/session'):
            response = await self.client.get(path, headers={'Accept-Encoding': 'gzip'})
            self.assertEqual(response.headers['Cache-Control'], 'no-store')
            self.assertEqual(response.headers.get('Content-Encoding'), 'gzip' if path == '/' else None)
            await response.read()

    async def test_existing_database_is_upgraded_without_losing_history(self) -> None:
        legacy_path = Path(self.temp.name) / "legacy.db"
        connection = sqlite3.connect(legacy_path)
        legacy_schema = school_store.SCHEMA_PATH.read_text(encoding="utf-8").replace(
            "('superadmin', 'teacher', 'director', 'principal', 'grade_leader')", "('superadmin', 'teacher')")
        connection.executescript(legacy_schema)
        connection.execute(
            "INSERT INTO users(id, username, display_name, role, password_hash, enabled, created_at, updated_at) VALUES (?, ?, ?, ?, ?, 1, 1, 1)",
            ("user-1", "legacy", "原有教师", "teacher", "unused"),
        )
        connection.execute(
            "INSERT INTO classes(id, name, enabled, created_at, updated_at) VALUES (?, ?, 1, 1, 1)",
            ("class-1", "高一（1）班"),
        )
        connection.execute("INSERT INTO teacher_classes VALUES('user-1','class-1')")
        connection.execute("INSERT INTO sessions VALUES('session-1','user-1','csrf',9999999999999,1)")
        connection.execute(
            """INSERT INTO shouts(id, class_id, sender_id, sender_name, text, alert_level, tts_volume,
               tts_speed, display_duration_sec, status, created_at, expires_at)
               VALUES (?, ?, ?, ?, ?, ?, 1, 0, 8, 'displayed', 1, 2)""",
            ("shout-1", "class-1", "user-1", "原有教师", "原有历史", "info"),
        )
        connection.commit()
        connection.close()

        ensure_feature_schema = service.Store._ensure_feature_schema

        def add_invalid_reference(store):
            ensure_feature_schema(store)
            store.run("INSERT INTO teaching_classes VALUES('missing-user','class-1')")

        with patch.object(service.Store, '_ensure_feature_schema', add_invalid_reference):
            with self.assertRaisesRegex(sqlite3.IntegrityError, '外键检查失败'), closing(service.Store(legacy_path)):
                pass

        upgraded = service.Store(legacy_path)
        try:
            self.assertEqual(upgraded.db.execute('PRAGMA user_version').fetchone()[0], school_store.CORE_SCHEMA_VERSION)
            existing = upgraded.one("SELECT text, quiet_override, content_type FROM shouts WHERE id=?", ("shout-1",))
            self.assertEqual(existing, {"text": "原有历史", "quiet_override": 0, "content_type": "text"})
            self.assertEqual(upgraded.one("SELECT password_hash FROM users WHERE id='user-1'")["password_hash"], "unused")
            self.assertIsNotNone(upgraded.one("SELECT * FROM teacher_classes WHERE user_id='user-1'"))
            self.assertIsNotNone(upgraded.one("SELECT * FROM sessions WHERE user_id='user-1'"))
            self.assertEqual(upgraded.db.execute("PRAGMA foreign_key_check").fetchall(), [])
            self.assertEqual(upgraded.db.execute("PRAGMA foreign_keys").fetchone()[0], 1)
            upgraded.run("UPDATE users SET role='director' WHERE id='user-1'")
            with self.assertRaises(sqlite3.IntegrityError):
                upgraded.run("INSERT INTO teacher_classes VALUES('missing-user','class-1')")
            self.assertIsNotNone(
                upgraded.one("SELECT name FROM sqlite_master WHERE type='table' AND name='quiet_periods'")
            )
            self.assertIsNotNone(
                upgraded.one("SELECT name FROM sqlite_master WHERE type='table' AND name='classroom_voice_messages'")
            )
        finally:
            upgraded.close()

    async def test_schema_upgrade_failure_rolls_back_and_future_versions_are_preserved(self) -> None:
        path = Path(self.temp.name) / 'migration.db'
        with patch.object(service.Store, '_ensure_feature_schema', side_effect=RuntimeError('fixture migration failure')):
            with self.assertRaisesRegex(RuntimeError, 'fixture migration failure'):
                service.Store(path)
        connection = sqlite3.connect(path, isolation_level=None)
        try:
            self.assertEqual(connection.execute('PRAGMA user_version').fetchone()[0], 0)
            self.assertIsNone(connection.execute("SELECT 1 FROM sqlite_master WHERE name='users'").fetchone())
        finally:
            connection.close()
        with closing(service.Store(path)) as upgraded:
            upgraded.run('PRAGMA user_version=0')

        future_version = school_store.CORE_SCHEMA_VERSION + 1
        transaction = service.Store.transaction
        with closing(sqlite3.connect(path, isolation_level=None)) as writer:
            writer.execute('BEGIN IMMEDIATE')
            writer.execute(f'PRAGMA user_version={future_version}')

            def acquire_after_writer_commits(store):
                writer.execute('COMMIT')
                return transaction(store)

            with patch.object(service.Store, 'transaction', acquire_after_writer_commits):
                with self.assertRaisesRegex(RuntimeError, '数据库的结构版本'), closing(service.Store(path)):
                    pass
            self.assertEqual(writer.execute('PRAGMA user_version').fetchone()[0], future_version)

    async def test_staff_roles_scope_and_rule_permissions(self) -> None:
        await self.bootstrap_and_login()
        admin_cookie, admin_csrf = self.cookie, self.csrf
        class_ids, staff = [], {}
        for number in (1, 2):
            response, result = await self.json_request("POST", "/api/classes", {"name": f"高一（{number}）班"}, csrf=True)
            self.assertEqual(response.status, 201, result)
            class_ids.append(result["id"])
        for role in ("director", "principal"):
            response, result = await self.json_request("POST", "/api/teachers", {
                "username": role, "displayName": role, "password": "StaffPassword123",
                "role": role, "classIds": [class_ids[0]]}, csrf=True)
            self.assertEqual(response.status, 201, result)
            staff[role] = result["id"]
        response, _ = await self.json_request("POST", "/api/teachers", {
            "username": "second.admin", "displayName": "第二管理员", "password": "StaffPassword123", "role": "superadmin"}, csrf=True)
        self.assertEqual(response.status, 400)
        for number, role in enumerate(("director", "principal"), 1):
            response, result = await self.json_request("POST", "/api/auth/login", {"username": role, "password": "StaffPassword123"})
            self.cookie = response.headers["Set-Cookie"].split(";", 1)[0]
            self.csrf = result["user"]["csrfToken"]
            for path, field in [("/api/classes", "classes"), ("/api/reading/report", "rows")]:
                response, result = await self.json_request("GET", path)
                self.assertEqual(response.status, 200, result)
                self.assertEqual({row.get("id", row.get("classId")) for row in result[field]}, set(class_ids))
            response, _ = await self.json_request("PUT", "/api/reading/settings", {}, csrf=True)
            self.assertEqual(response.status, 400 if role == "principal" else 403)
            response, result = await self.json_request("POST", "/api/classes", {"name": f"高二（{number}）班"}, csrf=True)
            self.assertEqual(response.status, 201, result)
            class_ids.append(result['id'])
        principal_cookie = self.cookie
        self.cookie, self.csrf = admin_cookie, admin_csrf
        response, _ = await self.json_request("PATCH", f"/api/teachers/{staff['principal']}", {
            "role": "grade_leader", "grade": "高一"}, csrf=True)
        self.assertEqual(response.status, 200)
        self.cookie = principal_cookie
        response, _ = await self.json_request("GET", "/api/classes")
        self.assertEqual(response.status, 401)
        response, result = await self.json_request("POST", "/api/auth/login", {"username": "principal", "password": "StaffPassword123"})
        self.cookie = response.headers["Set-Cookie"].split(";", 1)[0]
        self.csrf = result["user"]["csrfToken"]
        response, result = await self.json_request("GET", "/api/classes")
        self.assertEqual({row['id'] for row in result['classes']}, set(class_ids[:2]))
        response, _ = await self.json_request("GET", f"/api/reading/report?classId={class_ids[-1]}")
        self.assertEqual(response.status, 403)

    async def test_quiet_hours_conflict_preserves_periods_and_audits_the_winning_update(self):
        await self.bootstrap_and_login()
        path = '/api/quiet-hours'
        _, previous = await self.json_request('GET', path)
        revision = previous.get('revision', 0)
        results = await asyncio.gather(*(self.json_request('PUT', path, {
            'revision': revision, 'periods': [{'name': name, 'weekdays': [1], 'startTime': '08:00', 'endTime': '09:00'}],
        }, csrf=True) for name in ('第一个时段', '第二个时段')))
        saved, rejected = sorted(results, key=lambda result: result[0].status)
        self.assertEqual((saved[0].status, rejected[0].status), (200, 409))
        self.assertEqual(rejected[1]['code'], 'revision_conflict')
        _, actual = await self.json_request('GET', path)
        self.assertEqual(actual['periods'], saved[1]['periods'])
        self.assertEqual(actual['revision'], revision + 1)
        db = self.app[service.STORE_KEY]
        self.assertEqual(db.one("SELECT COUNT(*) n FROM audit_events WHERE action='quiet_hours.update'")['n'], 1)

    async def test_quiet_hours_require_teacher_confirmation_and_mark_history(self) -> None:
        await self.bootstrap_and_login()
        response, created = await self.json_request("POST", "/api/classes", {"name": "高一（1）班"}, csrf=True)
        self.assertEqual(response.status, 201, created)
        schedule = {
            "revision": 0,
            "periods": [{"name": "第一节课", "weekdays": [1, 2, 3, 4, 5, 6, 7], "startTime": "00:00", "endTime": "24:00"}]
        }
        response, saved = await self.json_request("PUT", "/api/quiet-hours", schedule, csrf=True)
        self.assertEqual(response.status, 200, saved)
        self.assertEqual(saved["activePeriod"]["name"], "第一节课")

        shout = {"classId": created["id"], "text": "请查看通知", "alertLevel": "info"}
        response, denied = await self.json_request("POST", "/api/shouts", shout, csrf=True)
        self.assertEqual(response.status, 409, denied)
        self.assertEqual(denied["code"], "quiet_confirmation_required")
        response, sent = await self.json_request("POST", "/api/shouts", {**shout, "quietAcknowledged": True}, csrf=True)
        self.assertEqual(response.status, 202, sent)
        response, history = await self.json_request("GET", f"/api/history?classId={created['id']}")
        self.assertEqual(response.status, 200, history)
        self.assertEqual(history["history"][0]["quiet_override"], 1)

        response, teacher = await self.json_request(
            "POST",
            "/api/teachers",
            {
                "username": "quiet.teacher",
                "displayName": "时间表查看教师",
                "password": "TeacherPassword123",
                "classIds": [created["id"]],
            },
            csrf=True,
        )
        self.assertEqual(response.status, 201, teacher)
        self.cookie = ""
        self.csrf = ""
        response, login = await self.json_request(
            "POST", "/api/auth/login", {"username": "quiet.teacher", "password": "TeacherPassword123"}
        )
        self.assertEqual(response.status, 200, login)
        self.cookie = response.headers["Set-Cookie"].split(";", 1)[0]
        self.csrf = login["user"]["csrfToken"]
        response, visible = await self.json_request("GET", "/api/quiet-hours")
        self.assertEqual(response.status, 200, visible)
        self.assertEqual(visible["periods"][0]["name"], "第一节课")
        response, forbidden = await self.json_request("PUT", "/api/quiet-hours", {"periods": []}, csrf=True)
        self.assertEqual(response.status, 403, forbidden)

    async def test_notification_sound_policy_and_audio_level_validation(self) -> None:
        device = await self.enroll_test_device()
        class_id = device["classId"]
        ws = await self.client.ws_connect(
            f"/ws/device?deviceId={device['deviceId']}", headers={"Authorization": f"Bearer {device['deviceToken']}"}
        )
        await ws.receive_json()
        response, sent = await self.json_request(
            "POST", "/api/shouts", {"classId": class_id, "text": "普通通知", "alertLevel": "info", "ttsVolume": 1}, csrf=True
        )
        self.assertEqual(response.status, 202, sent)
        payload = await ws.receive_json()
        self.assertEqual(payload["data"]["tts_volume"], 0)
        await ws.send_str(json.dumps({"type": "ack", "message_id": payload["message_id"], "status": "displayed"}))

        form = FormData()
        form.add_field("classId", class_id)
        form.add_field("alertLevel", "info")
        form.add_field("audio", self.wav_bytes(), filename="voice.wav", content_type="audio/wav")
        response = await self.client.post("/api/shouts", data=form, headers=self.headers(csrf=True))
        rejected = await response.json()
        self.assertEqual(response.status, 400, rejected)
        await ws.close()
        response = await self.client.get("/api/receiver/update/download")
        self.assertEqual(response.status, 401)

    async def test_bound_device_can_check_and_download_update(self) -> None:
        device = await self.enroll_test_device()
        headers = {"Authorization": f"Bearer {device['deviceToken']}"}
        query = f"deviceId={device['deviceId']}"

        response = await self.client.get(f"/api/receiver/update?{query}&currentVersion=1.0.0", headers=headers)
        manifest = await response.json()
        self.assertEqual(response.status, 200, manifest)
        self.assertTrue(manifest["available"])
        self.assertEqual(manifest["version"], "1.1.0")
        self.assertEqual(manifest["size"], len(self.release_bytes))
        self.assertEqual(manifest["sha256"], hashlib.sha256(self.release_bytes).hexdigest())

        response = await self.client.get(f"/api/receiver/update?{query}&currentVersion=1.1.0", headers=headers)
        latest = await response.json()
        self.assertEqual(response.status, 200, latest)
        self.assertFalse(latest["available"])

        response = await self.client.get(f"/api/receiver/update/download?{query}", headers=headers)
        self.assertEqual(response.status, 200)
        self.assertEqual(await response.read(), self.release_bytes)

    async def test_notification_levels_history_and_csv_export(self) -> None:
        await self.bootstrap_and_login()
        response, class_data = await self.json_request(
            "POST", "/api/classes", {"name": "高二（2）班"}, csrf=True
        )
        self.assertEqual(response.status, 201, class_data)

        for level, duration in (("info", 8), ("warning", 12), ("urgent", 20), ("invalid", 9)):
            response, sent = await self.json_request(
                "POST", "/api/shouts",
                {
                    "classId": class_data["id"],
                    "text": f"{level} 测试通知",
                    "ttsVolume": 1,
                    "ttsSpeed": 0,
                    "displayDurationSec": duration,
                    "alertLevel": level,
                },
                csrf=True,
            )
            self.assertEqual(response.status, 202, sent)

        response, history = await self.json_request("GET", f"/api/history?classId={class_data['id']}")
        self.assertEqual(response.status, 200, history)
        by_text = {item["text"]: item["alert_level"] for item in history["history"]}
        self.assertEqual(by_text["info 测试通知"], "info")
        self.assertEqual(by_text["warning 测试通知"], "warning")
        self.assertEqual(by_text["urgent 测试通知"], "urgent")
        self.assertEqual(by_text["invalid 测试通知"], "warning")

        response = await self.client.get(
            f"/api/history/export?classId={class_data['id']}", headers=self.headers()
        )
        self.assertEqual(response.status, 200)
        rows = list(csv.reader(io.StringIO((await response.read()).decode("utf-8-sig"))))
        self.assertEqual(rows[0][2], "通知级别")
        self.assertEqual({row[2] for row in rows[1:]}, {"普通", "重要", "紧急"})

    async def test_class_list_uses_grade_and_number_order(self) -> None:
        await self.bootstrap_and_login()
        for name in ("高一（10）班", "高三（2）班", "高一（2）班", "高二（1）班", "高一（1）班"):
            response, data = await self.json_request("POST", "/api/classes", {"name": name}, csrf=True)
            self.assertEqual(response.status, 201, data)
        response, data = await self.json_request("GET", "/api/classes")
        self.assertEqual(response.status, 200, data)
        self.assertEqual(
            [item["name"] for item in data["classes"]],
            ["高一（1）班", "高一（2）班", "高一（10）班", "高二（1）班", "高三（2）班"],
        )

    @staticmethod
    def wav_bytes(duration_ms: int = 1000) -> bytes:
        output = io.BytesIO()
        with wave.open(output, "wb") as wav:
            wav.setnchannels(1)
            wav.setsampwidth(2)
            wav.setframerate(16000)
            wav.writeframes(b"\0\0" * round(16000 * duration_ms / 1000))
        return output.getvalue()

    async def test_voice_upload_requires_login_and_device_ack_deletes_audio(self) -> None:
        voice = self.wav_bytes()
        unauth_form = FormData()
        unauth_form.add_field("classId", "missing")
        unauth_form.add_field("audio", voice, filename="voice.wav", content_type="audio/wav")
        response = await self.client.post("/api/shouts", data=unauth_form, headers={"X-CSRF-Token": "bad"})
        self.assertEqual(response.status, 401)

        device = await self.enroll_test_device()
        class_id = device["classId"]
        ws = await self.client.ws_connect(
            f"/ws/device?deviceId={device['deviceId']}",
            headers={"Authorization": f"Bearer {device['deviceToken']}"},
        )
        await ws.receive_json()
        form = FormData()
        form.add_field("classId", class_id)
        form.add_field("alertLevel", "urgent")
        form.add_field("displayDurationSec", "20")
        form.add_field("audio", voice, filename="voice.wav", content_type="audio/wav")
        response = await self.client.post("/api/shouts", data=form, headers=self.headers(csrf=True))
        sent = await response.json()
        self.assertEqual(response.status, 202, sent)
        payload = await ws.receive_json()
        self.assertEqual(payload["data"]["content_type"], "audio")
        audio_headers = {"Authorization": f"Bearer {device['deviceToken']}"}
        audio_response = await self.client.get(
            f"/api/shouts/{payload['message_id']}/audio?deviceId={device['deviceId']}", headers=audio_headers
        )
        self.assertEqual(audio_response.status, 200)
        self.assertEqual(audio_response.headers.get("Content-Type"), "audio/wav")
        self.assertEqual(await audio_response.read(), voice)
        await ws.send_str(json.dumps({"type": "ack", "message_id": payload["message_id"], "status": "displayed"}))
        for _ in range(20):
            response = await self.client.get(
                f"/api/shouts/{payload['message_id']}/audio?deviceId={device['deviceId']}", headers=audio_headers
            )
            if response.status == 404:
                break
            await __import__("asyncio").sleep(0.01)
        self.assertEqual(response.status, 404)
        await ws.close()

    async def test_classroom_voice_reaches_authorized_teacher_and_is_not_public(self) -> None:
        device = await self.enroll_test_device()
        class_id = device["classId"]
        response, teacher = await self.json_request(
            "POST", "/api/teachers",
            {"username": "voice.teacher", "displayName": "语音教师", "password": "TeacherPassword123", "classIds": [class_id]},
            csrf=True,
        )
        self.assertEqual(response.status, 201, teacher)
        voice = self.wav_bytes(1200)
        form = FormData()
        form.add_field("audio", voice, filename="student.wav", content_type="audio/wav")
        response = await self.client.post(
            f"/api/classroom-voice?deviceId={device['deviceId']}",
            data=form,
            headers={"Authorization": f"Bearer {device['deviceToken']}"},
        )
        uploaded = await response.json()
        self.assertEqual(response.status, 202, uploaded)

        self.cookie = ""
        self.csrf = ""
        response, login = await self.json_request(
            "POST", "/api/auth/login", {"username": "voice.teacher", "password": "TeacherPassword123"}
        )
        self.assertEqual(response.status, 200, login)
        self.cookie = response.headers["Set-Cookie"].split(";", 1)[0]
        self.csrf = login["user"]["csrfToken"]
        response, inbox = await self.json_request("GET", f"/api/classroom-voice?classId={class_id}")
        self.assertEqual(response.status, 200, inbox)
        self.assertEqual(len(inbox["messages"]), 1)
        message = inbox["messages"][0]
        self.assertFalse(message["played_by_me"])
        async with self.client.head(message["audio_url"], headers=self.headers()) as probe:
            self.assertEqual(probe.status, 200)
        response = await self.client.get(message["audio_url"], headers=self.headers())
        self.assertEqual(response.status, 200)
        self.assertEqual(await response.read(), voice)
        response, inbox = await self.json_request("GET", f"/api/classroom-voice?classId={class_id}")
        self.assertFalse(inbox["messages"][0]["played_by_me"])
        for _ in range(2):
            response, _ = await self.json_request("POST", f"/api/classroom-voice/{message['id']}/played", {}, csrf=True)
            self.assertEqual(response.status, 200)
        _, inbox = await self.json_request("GET", f"/api/classroom-voice?classId={class_id}")
        self.assertTrue(inbox["messages"][0]["played_by_me"])

        response, denied = await self.json_request("DELETE", f"/api/classroom-voice/{message['id']}")
        self.assertEqual(response.status, 403, denied)
        response, deleted = await self.json_request(
            "DELETE", f"/api/classroom-voice/{message['id']}", csrf=True
        )
        self.assertEqual(response.status, 200, deleted)
        response, inbox = await self.json_request("GET", f"/api/classroom-voice?classId={class_id}")
        self.assertEqual(response.status, 200)
        self.assertEqual(inbox["messages"], [])

        response = await self.client.get(f"/api/classroom-voice/{message['id']}/audio")
        self.assertEqual(response.status, 401)


if __name__ == "__main__":
    unittest.main()
