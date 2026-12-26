import asyncio
import base64
import hmac
import json
import os
from unittest import IsolatedAsyncioTestCase
from unittest.mock import patch

from aiohttp import WSMsgType, web
from aiohttp.test_utils import TestClient, TestServer

from card_quiz_turn import PreviewTurn
from videobooth_connect import ASSETS, BODY_LIMIT, PREFIX, RATE_LIMIT, ROOM_IDLE, ROOM_LIMIT, install


class VideoBoothChecks(IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        app = web.Application(client_max_size=9 * 1024 * 1024)
        with patch.dict(os.environ, {'ICECLASS_VIDEOBOOTH_TURN_SECRET': 'test-only',
                                     'ICECLASS_VIDEOBOOTH_TURN_URLS': 'stun:relay.test,turn:relay.test'}):
            self.service = install(app)
        self.now = 0
        self.service.clock = lambda: self.now
        self.client = TestClient(TestServer(app))
        await self.client.start_server()
        self.addAsyncCleanup(self.client.close)
        self.room = 'room-id-example-123'
        self.viewer = 'v' * 24
        self.join = 's' * 24

    async def register(self, *, room=None, viewer=None, join=None, source='192.0.2.1', approval=None):
        return await self.client.post(PREFIX + '/api/rooms', headers={'X-Real-IP': source}, json={
            'id': self.room if room is None else room, 'viewerKey': self.viewer if viewer is None else viewer,
            'joinKey': self.join if join is None else join,
            **({'requireApproval': approval} if approval is not None else {}),
        })

    async def api(self, path, status=200, *, method='GET', **kwargs):
        async with self.client.request(method, PREFIX + path, **kwargs) as response:
            self.assertEqual(response.status, status)
            if status == 200:
                return await response.json()

    def params(self, role):
        return {'room': self.room, 'join' if role == 'sender' else 'key': self.join if role == 'sender' else self.viewer}

    async def websocket(self, role):
        socket = await self.client.ws_connect(PREFIX + '/signal', params={
            'room': self.room, 'role': role, 'key': self.viewer if role == 'viewer' else self.join})
        self.addAsyncCleanup(socket.close)
        return socket

    def verify_turn(self, servers):
        turn, = servers
        self.assertEqual(turn['urls'], ['stun:relay.test', 'turn:relay.test'])
        mac = hmac.digest(b'test-only', turn['username'].encode(), 'sha1')
        self.assertEqual(base64.b64decode(turn['credential']), mac)
        return turn['username']

    async def test_room_routes_and_ephemeral_turn(self):
        self.assertEqual(await self.api('/availability'), {'product': 'VideoBooth Online', 'ready': True})
        await self.api('/api/phone', 503, params=self.params('sender'))
        await self.api('/api/viewer', 401, params=self.params('viewer'))
        self.assertEqual((await self.register(room='short')).status, 400)
        self.assertEqual((await self.register(viewer='key with spaces'.ljust(24))).status, 400)
        self.assertEqual((await self.register(join='s' * 129)).status, 400)
        self.assertEqual((await self.client.post(PREFIX + '/api/rooms', json='x' * BODY_LIMIT)).status, 413)
        created = await (await self.register()).json()
        self.assertEqual(await (await self.register()).json(), created)
        self.assertEqual((await self.register(join='x' * 24)).status, 409)
        self.assertEqual(await self.api('/api/viewer', params=self.params('viewer')), created)
        await self.api('/api/viewer', 401, params={'room': self.room, 'key': self.join})
        await self.api('/api/phone', 401, params={'room': self.room, 'join': self.viewer})
        phone = await self.api('/api/phone', params=self.params('sender'), headers={
            'Host': 'booth.example', 'X-Forwarded-Proto': 'https'})
        self.assertEqual(phone['signalUrl'], 'wss://booth.example' + PREFIX + '/signal')
        self.assertEqual(phone['room'], self.room)
        self.assertEqual(phone['key'], self.join)
        self.assertTrue(phone['online'])
        self.assertEqual(phone['iceRefreshUrl'], f'api/phone?room={self.room}&join={self.join}')
        self.assertNotEqual(self.verify_turn(created['iceServers']), self.verify_turn(phone['iceServers']))
        self.now += 3601
        fresh = await self.api('/api/viewer', params=self.params('viewer'))
        self.assertNotEqual(self.verify_turn(fresh['iceServers']), self.verify_turn(created['iceServers']))
        await self.api('/api/phone-status', 204, method='POST', params=self.params('sender'))
        await self.api('/api/phone-status', 401, method='POST', params=self.params('viewer'))
        path = '/api/rooms/' + self.room
        await self.api(path, 401, method='DELETE', headers={'Authorization': 'Bearer ' + self.join})
        await self.api(path, 204, method='DELETE', headers={'Authorization': 'Bearer ' + self.viewer})
        await self.api('/api/phone', 503, params=self.params('sender'))
        self.service.turn.secret = b''
        self.assertEqual(await (await self.register()).json(), {'iceServers': []})

    async def test_source_limit_capacity_and_idle_reclamation(self):
        for index in range(ROOM_LIMIT):
            response = await self.register(room=f'public-room-{index:04}', source=f'192.0.2.{1 + index // RATE_LIMIT}')
            self.assertEqual(response.status, 200)
        self.assertEqual((await self.register()).status, 429)
        self.assertEqual((await self.register(source='198.51.100.1')).status, 503)
        self.now += 61
        self.assertEqual((await self.register(room='public-room-0000')).status, 200)
        self.now = ROOM_IDLE + 1
        await self.service.prune()
        self.assertEqual(len(self.service.rooms), 1)
        self.assertEqual((await self.register()).status, 200)

    async def test_signal_allowlist_size_and_same_role_reconnect(self):
        await self.register()
        await self.api('/signal', 401, params={'room': self.room, 'role': 'sender', 'key': self.viewer})
        await self.api('/signal', 400, params={**self.params('viewer'), 'role': 'viewer'})
        board = await self.websocket('viewer')
        self.assertEqual(await board.receive_json(timeout=2), {'type': 'peer', 'present': False})
        phone = await self.websocket('sender')
        for socket in (board, phone):
            self.assertEqual(await socket.receive_json(timeout=2), {'type': 'peer', 'present': True})
        for sender, recipient, kind in ((phone, board, 'offer'), (board, phone, 'answer'), (phone, board, 'orientation')):
            message = {'type': kind, 'payload': {'id': 'test'}}
            await sender.send_json(message)
            self.assertEqual(await recipient.receive_json(timeout=2), message)
        await phone.send_json({'type': 'peer', 'present': False})
        await phone.send_json({'type': 'ping'})
        self.assertEqual(await phone.receive_json(timeout=2), {'type': 'pong'})
        new_phone = await self.websocket('sender')
        closing = await phone.receive(timeout=2)
        self.assertEqual((closing.type, closing.data), (WSMsgType.CLOSE, 4001))
        for socket in (board, new_phone):
            self.assertEqual(await socket.receive_json(timeout=2), {'type': 'peer', 'present': True})
        base = json.dumps({'type': 'state', 'payload': ''})
        full = base[:-2] + 'x' * (BODY_LIMIT - len(base)) + base[-2:]
        await new_phone.send_str(full)
        self.assertEqual((await board.receive(timeout=2)).data, full)
        await new_phone.send_str(full + ' ')
        closing = await new_phone.receive(timeout=2)
        self.assertEqual((closing.type, closing.data), (WSMsgType.CLOSE, 1009))
        self.assertEqual(await board.receive_json(timeout=2), {'type': 'peer', 'present': False})
        recovered_phone = await self.websocket('sender')
        for socket in (board, recovered_phone):
            self.assertEqual(await socket.receive_json(timeout=2), {'type': 'peer', 'present': True})
        await self.api('/api/rooms/' + self.room, 204, method='DELETE', headers={'Authorization': 'Bearer ' + self.viewer})
        self.assertEqual((await board.receive(timeout=2)).type, WSMsgType.CLOSE)

    async def approved_room(self):
        self.assertEqual(await (await self.register(approval=True)).json(), {'requireApproval': True, 'iceServers': []})
        phone = await self.api('/api/phone', params=self.params('sender'))
        self.assertTrue(phone['requireApproval'])
        self.assertEqual(phone['iceServers'], [])
        self.assertEqual((await self.api('/api/viewer', params=self.params('viewer')))['iceServers'], [])
        board = await self.websocket('viewer')
        self.assertEqual(await board.receive_json(timeout=2), {'type': 'auth_request', 'payload': []})
        self.assertFalse((await board.receive_json(timeout=2))['present'])
        return board

    async def candidate(self, token=''):
        socket = await self.websocket('sender')
        await socket.send_json({'type': 'auth_request', 'payload': {'controllerToken': token}})
        return socket, await socket.receive_json(timeout=2)

    async def test_approval_locked_controller_reconnect_revoke_and_delayed_turn(self):
        board = await self.approved_room()
        stranger = await self.websocket('sender')
        await stranger.send_json({'type': 'offer', 'payload': {}})
        self.assertEqual((await stranger.receive(timeout=2)).data, 4003)
        teacher, pending = await self.candidate()
        self.assertRegex(pending['payload']['code'], r'^\d{4}$')
        entry, = (await board.receive_json(timeout=2))['payload']
        self.assertEqual(entry['code'], pending['payload']['code'])
        await teacher.send_json({'type': 'control_cmd', 'payload': {'action': 'stop_display'}})
        await teacher.send_json({'type': 'offer'})
        second, waiting = await self.candidate()
        self.assertNotEqual(waiting['payload']['code'], entry['code'])
        self.assertEqual(len((await board.receive_json(timeout=2))['payload']), 2)
        self.assertFalse(self.service.rooms[self.room].turn)
        _, busy = await self.candidate()
        self.assertEqual(busy['type'], 'auth_busy')
        await board.send_json({'type': 'auth_approve', 'payload': {'candidateId': entry['candidateId']}})
        grant = (await teacher.receive_json(timeout=2))['payload']
        token = grant['controllerToken']
        self.assertRegex(token, r'^[a-zA-Z0-9_-]{43}$')
        turn = self.verify_turn(grant['iceServers'])
        self.verify_turn((await board.receive_json(timeout=2))['payload']['iceServers'])
        for peer in (teacher, board):
            self.assertTrue((await peer.receive_json(timeout=2))['present'])
        self.assertEqual((await board.receive_json(timeout=2))['payload'], [])
        self.assertEqual((await second.receive(timeout=2)).data, 4003)
        for wrong in ('', 'x' * 43):
            guest, busy = await self.candidate(wrong)
            self.assertEqual(busy['type'], 'auth_busy')
            self.assertEqual((await guest.receive(timeout=2)).data, 4003)
        self.now += 3601
        await teacher.send_json({'type': 'ice_refresh'})
        self.assertNotEqual(self.verify_turn((await teacher.receive_json(timeout=2))['payload']), turn)
        command = {'type': 'control_cmd', 'payload': {'action': 'freeze'}}
        await teacher.send_json({'type': 'board_state'})
        await teacher.send_json(command)
        self.assertEqual(await board.receive_json(timeout=2), command)
        await teacher.close()
        self.assertFalse((await board.receive_json(timeout=2))['present'])
        recovered, grant = await self.candidate(token)
        self.assertEqual(grant['payload']['controllerToken'], token)
        self.assertEqual((await board.receive_json(timeout=2))['type'], 'auth_active')
        for peer in (recovered, board):
            self.assertTrue((await peer.receive_json(timeout=2))['present'])
        await board.send_json({'type': 'auth_revoke'})
        self.assertEqual((await recovered.receive(timeout=2)).data, 4004)
        self.assertNotIn(self.room, self.service.rooms)
        await self.api('/api/phone', 503, params=self.params('sender'))

    async def test_expired_or_rejected_approval_cannot_grant_late(self):
        board = await self.approved_room()
        with patch('videobooth_connect.APPROVAL_TIMEOUT', .1):
            teacher, _ = await self.candidate()
            entry, = (await board.receive_json(timeout=2))['payload']
            self.assertEqual((await board.receive_json(timeout=2))['payload'], [])
            self.assertEqual((await teacher.receive(timeout=2)).data, 4003)
        await board.send_json({'type': 'auth_approve', 'payload': entry})
        other, _ = await self.candidate()
        new_entry, = (await board.receive_json(timeout=2))['payload']
        await board.send_json({'type': 'auth_reject', 'payload': new_entry})
        self.assertEqual((await board.receive_json(timeout=2))['payload'], [])
        self.assertEqual((await other.receive(timeout=2)).data, 4003)
        self.assertIsNone(self.service.rooms[self.room].controller)

    async def test_public_asset_allowlist_and_camera_policy(self):
        self.assertTrue({'booth-media.js', 'process-recorder.js', 'lesson-audio.js', 'lesson-audio-worklet.js',
                         'phone-tools.css'} <= ASSETS.keys())
        paths = ['/phone', *('/assets/' + name for name in ASSETS)]
        for path in paths:
            async with self.client.get(PREFIX + path) as response:
                self.assertEqual(response.status, 200, path)
                self.assertEqual(response.headers['Cache-Control'], 'no-store')
                self.assertEqual(response.headers['Referrer-Policy'], 'no-referrer')
                microphone = '(self)' if path == '/phone' else '()'
                self.assertEqual(response.headers['Permissions-Policy'], 'camera=(self), microphone=' + microphone)
                self.assertNotIn('unsafe-inline', response.headers['Content-Security-Policy'])
                if path == '/phone':
                    self.assertIn("img-src 'self' blob:;", response.headers['Content-Security-Policy'])
                self.assertTrue(await response.read())
        for path in ('/assets/desktop.js', '/assets/answer-detail.js', '/assets/answer-tools.js',
                     '/assets/app.py', '/assets/%2e%2e%2fapi%2frooms', '/assets/Site%5Cphone.js'):
            await self.api(path, 404)

    async def test_card_quiz_prefers_independent_local_credentials(self):
        with patch.dict(os.environ, {'ICECLASS_VIDEOBOOTH_TURN_SECRET': 'test-only',
                                     'ICECLASS_VIDEOBOOTH_TURN_URLS': 'stun:relay.test,turn:relay.test'}):
            turn = PreviewTurn('https://unused.example')
        self.addAsyncCleanup(turn.close, None)
        with patch.object(turn, 'issue') as external:
            self.assertEqual(turn.servers('classroom-pair', 'phone'), [])
            board = turn.servers('classroom-pair', 'board', prepare=True)
            phone = turn.servers('classroom-pair', 'phone')
            external.assert_not_called()
        self.assertNotEqual(self.verify_turn(board), self.verify_turn(phone))
        self.assertEqual(turn.servers('classroom-pair', 'board'), board)
        turn.discard('classroom-pair')
        self.assertEqual(turn.servers('classroom-pair', 'phone'), [])
