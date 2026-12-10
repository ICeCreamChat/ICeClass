"""Browser recording protocol using the school router and real session checks."""
from types import SimpleNamespace
from unittest.mock import patch

from aiohttp import WSServerHandshakeError

from banban_web_asr import VOICE_SOCKET_PATH, WebVoiceRecognition, web_voice_origin
from test_app import ServerTestCase


class TestStream:
    def __init__(self):
        self.text = ''

    def accept_waveform(self, rate, samples):
        if rate == 16000 and samples[0] == 0.5:
            self.text = '打开教室来音'

    def input_finished(self):
        pass


class TestRecognizer:
    def create_stream(self, _terms):
        return TestStream()

    def is_ready(self, _stream):
        return False

    def is_endpoint(self, _stream):
        return False

    def get_result(self, stream):
        return stream.text


class WebVoiceSocketTest(ServerTestCase):
    async def asyncSetUp(self):
        with patch.dict('os.environ', {'ICECLASS_BANBAN_WEB_ASR_DIR': 'test-model'}), \
                patch.object(WebVoiceRecognition, 'load_model', return_value=TestRecognizer()):
            await super().asyncSetUp()
        self.origin = str(self.client.make_url('/').origin())

    async def socket(self, origin=None):
        return await self.client.ws_connect(VOICE_SOCKET_PATH, origin=origin or self.origin, headers=self.headers())

    async def test_origin_uses_forwarded_https_only_on_loopback(self):
        request = SimpleNamespace(scheme='http', host='school.example', remote='192.0.2.10',
                                  headers={'X-Forwarded-Proto': 'https'})
        self.assertEqual(web_voice_origin(request), 'http://school.example')
        request.remote = '::1'
        self.assertEqual(web_voice_origin(request), 'https://school.example')
        request.scheme = 'https'
        request.headers['X-Forwarded-Proto'] = 'http'
        self.assertEqual(web_voice_origin(request), 'https://school.example')

    async def test_requires_origin_session_and_current_csrf(self):
        with self.assertRaises(WSServerHandshakeError) as rejected:
            await self.socket('https://other.example')
        self.assertEqual(rejected.exception.status, 403)
        with self.assertRaises(WSServerHandshakeError) as rejected:
            await self.socket()
        self.assertEqual(rejected.exception.status, 401)
        await self.bootstrap_and_login()
        async with await self.socket() as socket:
            await socket.send_bytes(b'\x00\x40' * 1024)
            self.assertEqual((await socket.receive_json(timeout=2))['type'], 'error')

    async def test_partial_finish_and_parallel_recording_are_bounded(self):
        await self.bootstrap_and_login()
        async with await self.socket() as first:
            await first.send_str(self.csrf)
            self.assertEqual(await first.receive_json(timeout=2), {'type': 'ready'})
            await first.send_bytes(b'\x00\x40' * 1024)
            self.assertEqual(await first.receive_json(timeout=2), {'type': 'partial', 'text': '打开教室来音'})
            async with await self.socket() as duplicate:
                await duplicate.send_str(self.csrf)
                self.assertIn('正忙', (await duplicate.receive_json(timeout=2))['text'])
            await first.send_str('finish')
            self.assertEqual(await first.receive_json(timeout=2), {'type': 'final', 'text': '打开教室来音'})
        async with await self.socket() as fresh:
            await fresh.send_str(self.csrf)
            self.assertEqual(await fresh.receive_json(timeout=2), {'type': 'ready'})
            await fresh.send_str('finish')
            self.assertEqual(await fresh.receive_json(timeout=2), {'type': 'final', 'text': ''})

    async def test_school_switch_invalidates_live_recording_and_routes_new_session(self):
        await self.bootstrap_and_login()
        response, _ = await self.json_request('POST', '/api/schools', {'code': 'maslg', 'name': '马鞍山理工学校'}, csrf=True)
        self.assertEqual(response.status, 201)
        async with await self.socket() as previous:
            await previous.send_str(self.csrf)
            self.assertEqual(await previous.receive_json(timeout=2), {'type': 'ready'})
            response, switched = await self.json_request('PUT', '/api/schools/current', {'code': 'maslg'}, csrf=True)
            self.assertEqual(response.status, 200, switched)
            self.csrf = switched['csrfToken']
            await previous.send_str('finish')
            self.assertIn('学校已变更', (await previous.receive_json(timeout=2))['text'])
        async with await self.socket() as current:
            await current.send_str(self.csrf)
            self.assertEqual(await current.receive_json(timeout=2), {'type': 'ready'})
            await current.send_bytes(b'\x00')
            self.assertEqual((await current.receive_json(timeout=2))['type'], 'error')
