"""Short, authenticated microphone streams. Audio stays in memory on the school server."""
from __future__ import annotations

import asyncio
import hmac
import os
import re
import sys
from array import array
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from aiohttp import WSMsgType, web

from login_security import request_scheme
from teacher_capabilities import teacher_manual

VOICE_SOCKET_PATH = '/ws/banban-voice'
SAMPLE_RATE = 16000
MAX_SAMPLES = SAMPLE_RATE * 20
MAX_RECORDINGS = 4
HOST = re.compile(r'(?:[a-z0-9.-]+|\[[0-9a-f:.]+\])(?::[0-9]{1,5})?', re.I)
TERMS = '教 室 来 音 :4.0/早 读 :2.0/查 高 :1.5'


def web_voice_origin(request):
    scheme = request_scheme(request)
    if scheme in {'http', 'https'} and HOST.fullmatch(request.host):
        return f'{scheme}://{request.host}'
    return None


class WebVoiceRecognition:
    def __init__(self, service):
        self.service = service
        self.directory = os.environ.get('ICECLASS_BANBAN_WEB_ASR_DIR')
        self.recognizer = None
        self.worker = None
        self.recordings = set()
        self.sockets = set()

    def load_model(self):
        from sherpa_onnx import OnlineRecognizer

        directory = Path(self.directory)
        components = {kind: directory / f'{kind}-epoch-99-avg-1.int8.onnx' for kind in ('encoder', 'decoder', 'joiner')}
        components['tokens'] = directory / 'tokens.txt'
        for path in components.values():
            if not path.is_file():
                raise FileNotFoundError(path)
        return OnlineRecognizer.from_transducer(
            **{kind: str(path) for kind, path in components.items()}, num_threads=1,
            decoding_method='modified_beam_search', enable_endpoint_detection=True,
            rule1_min_trailing_silence=7.0, rule2_min_trailing_silence=0.65, rule3_min_utterance_length=25.0,
        )

    async def start(self, app):
        if not self.directory:
            return
        self.worker = ThreadPoolExecutor(max_workers=1, thread_name_prefix='banban-web-asr')
        try:
            self.recognizer = await asyncio.get_running_loop().run_in_executor(self.worker, self.load_model)
        except (ImportError, OSError, RuntimeError, ValueError):
            app[self.service.LOGGER_KEY].exception('Could not load Banban web voice recognition')

    async def shutdown(self, _app):
        await asyncio.gather(*(socket.close(code=1001) for socket in tuple(self.sockets)))
        if self.worker:
            self.worker.shutdown(cancel_futures=True)

    def decode(self, stream, pcm):
        if pcm is None:
            stream.accept_waveform(SAMPLE_RATE, [0.0] * (SAMPLE_RATE // 3))
            stream.input_finished()
        else:
            samples = array('h', pcm)
            if sys.byteorder != 'little':
                samples.byteswap()
            stream.accept_waveform(SAMPLE_RATE, [sample / 32768 for sample in samples])
        while self.recognizer.is_ready(stream):
            self.recognizer.decode_stream(stream)
        return self.recognizer.get_result(stream).strip(), self.recognizer.is_endpoint(stream)

    async def recognize(self, request, user, socket):
        loop = asyncio.get_running_loop()
        stream = await loop.run_in_executor(self.worker, self.recognizer.create_stream, TERMS)
        deadline = loop.time() + 23
        count, partial = 0, ''
        await socket.send_json({'type': 'ready'})
        while loop.time() < deadline:
            try:
                message = await socket.receive(timeout=deadline - loop.time())
            except asyncio.TimeoutError:
                break
            if message.type == WSMsgType.BINARY and message.data and len(message.data) % 2 == 0:
                pcm = message.data
                count += len(pcm) // 2
                if count > MAX_SAMPLES:
                    break
            elif message.type == WSMsgType.TEXT and message.data == 'finish':
                pcm = None
            elif message.type in {WSMsgType.CLOSE, WSMsgType.CLOSING, WSMsgType.CLOSED, WSMsgType.ERROR}:
                return
            else:
                await socket.send_json({'type': 'error', 'text': '录音数据不完整，请重新说一遍。'})
                return

            text, endpoint = await loop.run_in_executor(self.worker, self.decode, stream, pcm)
            if pcm is None or endpoint:
                if pcm is not None and text:
                    text, _ = await loop.run_in_executor(self.worker, self.decode, stream, None)
                current = self.service.current_user(request)
                if not current or current['csrfToken'] != user['csrfToken']:
                    await socket.send_json({'type': 'error', 'text': '登录或学校已变更，请刷新后重试。'})
                    return
                await socket.send_json({'type': 'final', 'text': text})
                return
            if text and text != partial:
                partial = text
                await socket.send_json({'type': 'partial', 'text': text})
        await socket.send_json({'type': 'error', 'text': '录音已超时，请分短句重试。'})

    @teacher_manual('网页语音转写需要本人授权麦克风并实时发送音频，由网页录音按钮发起。')
    async def listen(self, request):
        origin = web_voice_origin(request)
        if not origin or request.headers.get('Origin') != origin or self.service.is_classroom_request(request):
            return self.service.json_response({'error': '此页面无法打开语音连接。'}, 403)
        user = self.service.require_user(request)
        if isinstance(user, web.Response):
            return user
        socket = web.WebSocketResponse(max_msg_size=8192)
        await socket.prepare(request)
        self.sockets.add(socket)
        key = user['school']['code'], user['id']
        reserved = False
        try:
            proof = await socket.receive(timeout=4)
            if (proof.type != WSMsgType.TEXT or not proof.data.isascii()
                    or not hmac.compare_digest(proof.data, user['csrfToken'])):
                await socket.send_json({'type': 'error', 'text': '页面凭证已失效，请刷新后重试。'})
            elif not self.recognizer:
                await socket.send_json({'type': 'error', 'text': '学校语音服务暂未启用，您可以继续打字。'})
            elif key in self.recordings or len(self.recordings) >= MAX_RECORDINGS:
                await socket.send_json({'type': 'error', 'text': '语音服务正忙，请稍后再试。'})
            else:
                self.recordings.add(key)
                reserved = True
                await self.recognize(request, user, socket)
        except (asyncio.TimeoutError, ConnectionError):
            pass
        except RuntimeError:
            request.app[self.service.LOGGER_KEY].exception('Banban web voice recognition failed')
            if not socket.closed:
                await socket.send_json({'type': 'error', 'text': '语音识别暂时失败，请重新说一遍。'})
        finally:
            if reserved:
                self.recordings.discard(key)
            self.sockets.discard(socket)
            await socket.close()
        return socket
