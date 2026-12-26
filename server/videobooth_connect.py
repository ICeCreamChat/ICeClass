"""Ephemeral VideoBooth rooms and signalling. Camera media travels over WebRTC."""
import asyncio
import base64
from contextlib import suppress
from dataclasses import dataclass, field
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import time
from urllib.parse import urlencode

from aiohttp import WSMsgType, web

from login_security import login_source, request_scheme


PREFIX = '/videobooth-connect'
ROOM_LIMIT = 256
ROOM_IDLE = TURN_LIFETIME = 7200
TURN_REFRESH = 3600
APPROVAL_TIMEOUT = 60
BODY_LIMIT = 64 * 1024
RATE_LIMIT = 30
RATE_WINDOW = 60
ROLES = ('viewer', 'sender')
MESSAGES = frozenset(('offer', 'answer', 'candidate', 'state', 'ready', 'pause', 'orientation', 'media-stats'))
TOKEN = re.compile(r'[A-Za-z0-9_-]+')
AUTHORITY = re.compile(r'(?:[A-Za-z0-9.-]+|\[[A-Fa-f0-9:.]+\])(?::[0-9]{1,5})?')
ROOT = Path(__file__).resolve().parent.parent
ASSETS = {
    'styles.css': 'text/css', 'control-focus.css': 'text/css',
    'phone.js': 'text/javascript', 'shared.js': 'text/javascript', 'phone-tools.css': 'text/css',
    'orientation.js': 'text/javascript', 'phone-camera.js': 'text/javascript',
    'preparation-client.js': 'text/javascript', 'banban-portrait.webp': 'image/webp',
    'process-recorder.js': 'text/javascript', 'lesson-audio.js': 'text/javascript',
    'lesson-audio-worklet.js': 'text/javascript', 'booth-media.js': 'text/javascript',
}
PRIVATE = {'Cache-Control': 'no-store', 'Referrer-Policy': 'no-referrer', 'X-Content-Type-Options': 'nosniff'}


class TurnCredentials:
    def __init__(self):
        self.secret = os.environ.get('ICECLASS_VIDEOBOOTH_TURN_SECRET', '').strip().encode()
        self.urls = [url.strip() for url in os.environ.get('ICECLASS_VIDEOBOOTH_TURN_URLS', '').split(',') if url.strip()]

    @property
    def ready(self):
        return bool(self.secret and self.urls)

    def issue(self):
        if not self.ready:
            return []
        # coturn REST auth accepts a timestamp followed by an opaque username.
        username = f'{int(time.time()) + TURN_LIFETIME}:{secrets.token_urlsafe(18)}'
        credential = base64.b64encode(hmac.digest(self.secret, username.encode(), 'sha1')).decode('ascii')
        return [{'urls': self.urls, 'username': username, 'credential': credential}]


def valid_token(value, minimum, maximum):
    return isinstance(value, str) and minimum <= len(value) <= maximum and TOKEN.fullmatch(value) is not None


def reply(data, status=200):
    return web.json_response(data, status=status, headers=PRIVATE)


def failure(status):
    return web.Response(status=status, headers=PRIVATE)


def signal_origin(request):
    if not AUTHORITY.fullmatch(request.host):
        return None
    return ('wss://' if request_scheme(request) == 'https' else 'ws://') + request.host


async def send(socket, message):
    if socket is not None and not socket.closed:
        with suppress(OSError, asyncio.TimeoutError):
            await asyncio.wait_for(socket.send_str(message), 5)


@dataclass
class Room:
    viewer_key: str
    join_key: str
    last_activity: float
    approval: bool = False
    controller: str | None = None
    pending: dict = field(default_factory=dict)
    peers: dict = field(default_factory=dict)
    turn: dict = field(default_factory=dict)
    notify_lock: asyncio.Lock = field(default_factory=asyncio.Lock)

    def authorize(self, role, key):
        if role not in ROLES or not valid_token(key, 24, 128):
            return False
        return hmac.compare_digest(self.viewer_key if role == 'viewer' else self.join_key, key)

    def servers(self, role, issuer, now):
        entry = self.turn.get(role)
        if entry is None or entry[0] <= now:
            entry = self.turn[role] = (now + TURN_REFRESH, issuer.issue())
        return entry[1]

    async def notify(self):
        async with self.notify_lock:
            sockets = tuple(self.peers.values())
            message = '{"type":"peer","present":' + ('true}' if len(sockets) == 2 else 'false}')
            await asyncio.gather(*(send(socket, message) for socket in sockets))

    async def candidates(self):
        await send(self.peers.get('viewer'), json.dumps({'type': 'auth_request', 'payload': [
            {'candidateId': key, 'code': item[1]} for key, item in self.pending.items()]}))

    async def expire_candidate(self, socket):
        await asyncio.sleep(APPROVAL_TIMEOUT)
        for ident, item in list(self.pending.items()):
            if item[0] is socket:
                del self.pending[ident]
                await self.candidates()
                await socket.close(code=4003, message=b'Approval expired')
                break

    async def close(self):
        sockets = (*self.peers.values(), *(item[0] for item in self.pending.values()))
        self.pending.clear()
        self.controller = None
        self.peers.clear()
        await asyncio.gather(*(socket.close(code=4004 if self.approval else 1001, message=b'Room closed') for socket in sockets))


class VideoBoothConnect:
    def __init__(self, *, clock=time.monotonic):
        self.clock = clock
        self.turn = TurnCredentials()
        self.rooms = {}
        self.window = 0
        self.requests = {}
        self.closed = False

    def source_allowed(self, source, now):
        if self.window != int(now // RATE_WINDOW):
            self.window = int(now // RATE_WINDOW)
            self.requests.clear()
        if source not in self.requests and len(self.requests) >= 4096:
            return False
        count = self.requests.get(source, 0)
        if count >= RATE_LIMIT:
            return False
        self.requests[source] = count + 1
        return True

    def lookup(self, room_id):
        room = self.rooms.get(room_id)
        return room if room is not None and self.clock() - room.last_activity < ROOM_IDLE else None

    async def prune(self):
        expired = [room_id for room_id in self.rooms if self.lookup(room_id) is None]
        await asyncio.gather(*(self.rooms.pop(room_id).close() for room_id in expired))

    async def cleanup(self, _):
        async def sweep():
            while True:
                await asyncio.sleep(RATE_WINDOW)
                await self.prune()

        task = asyncio.create_task(sweep())
        try:
            yield
        finally:
            task.cancel()
            with suppress(asyncio.CancelledError):
                await task

    async def shutdown(self, _):
        self.closed = True
        rooms = tuple(self.rooms.values())
        self.rooms.clear()
        await asyncio.gather(*(room.close() for room in rooms))

    async def availability(self, _):
        return reply({'product': 'VideoBooth Online', 'ready': True})

    async def register(self, request):
        if not self.source_allowed(login_source(request), self.clock()):
            return web.Response(status=429, headers={**PRIVATE, 'Retry-After': str(RATE_WINDOW)})
        if request.content_type != 'application/json':
            return failure(400)
        try:
            data = await request.clone(client_max_size=BODY_LIMIT + 1).json()
        except web.HTTPRequestEntityTooLarge:
            return failure(413)
        except (ValueError, LookupError, RecursionError):
            return failure(400)
        if not isinstance(data, dict):
            return failure(400)
        room_id, viewer, join = (data.get(name) for name in ('id', 'viewerKey', 'joinKey'))
        if not valid_token(room_id, 16, 80) or not all(valid_token(key, 24, 128) for key in (viewer, join)):
            return failure(400)
        if len(self.rooms) >= ROOM_LIMIT or room_id in self.rooms and self.lookup(room_id) is None:
            await self.prune()
        if self.closed:
            return failure(503)
        now = self.clock()
        room = self.rooms.get(room_id)
        if room is not None:
            if not (room.authorize('viewer', viewer) and room.authorize('sender', join)):
                return failure(409)
        elif len(self.rooms) >= ROOM_LIMIT:
            return failure(503)
        else:
            room = self.rooms[room_id] = Room(viewer, join, now, approval=data.get("requireApproval") is True)
        room.last_activity = now
        return reply({'requireApproval': True, 'iceServers': []} if room.approval else
                     {'iceServers': room.servers('viewer', self.turn, now)})

    async def remove(self, request):
        room_id = request.match_info['room_id']
        room = self.lookup(room_id)
        auth = request.headers.get('Authorization', '')
        if room is None or not auth.startswith('Bearer ') or not room.authorize('viewer', auth[7:]):
            return failure(401)
        del self.rooms[room_id]
        await room.close()
        return failure(204)

    async def viewer(self, request):
        room = self.lookup(request.query.get('room', ''))
        if room is None or not room.authorize('viewer', request.query.get('key')):
            return failure(401)
        room.last_activity = self.clock()
        return reply({'iceServers': [] if room.approval and not room.controller else
                      room.servers('viewer', self.turn, room.last_activity)})

    async def phone(self, request):
        room_id = request.query.get('room', '')
        room = self.lookup(room_id)
        join = request.query.get('join')
        if room is None:
            return failure(401 if request.query.get('resume') == '1' else 503)
        if not room.authorize('sender', join):
            return failure(401)
        origin = signal_origin(request)
        if origin is None:
            return failure(400)
        room.last_activity = self.clock()
        if room.approval:
            return reply({'room': room_id, 'key': join, 'signalUrl': origin + PREFIX + '/signal',
                          'iceServers': [], 'online': True, 'requireApproval': True})
        return reply({'room': room_id, 'key': join, 'signalUrl': origin + PREFIX + '/signal',
                      'iceServers': room.servers('sender', self.turn, room.last_activity), 'online': True,
                      'iceRefreshUrl': 'api/phone?' + urlencode({'room': room_id, 'join': join})})

    async def phone_status(self, request):
        room = self.lookup(request.query.get('room', ''))
        if room is None or not room.authorize('sender', request.query.get('join')):
            return failure(401)
        room.last_activity = self.clock()
        return failure(204)

    async def grant(self, room, socket):
        previous = room.peers.get('sender')
        room.peers['sender'] = socket
        now = self.clock()
        await send(socket, json.dumps({'type': 'auth_granted', 'payload': {
            'controllerToken': room.controller, 'iceServers': room.servers('sender', self.turn, now)}}))
        if previous is not None and previous is not socket:
            await previous.close(code=4001, message=b'Session resumed')
        await send(room.peers.get('viewer'), json.dumps({'type': 'auth_active', 'payload': {
            'iceServers': room.servers('viewer', self.turn, now)}}))
        await room.notify()

    async def request_control(self, room, socket):
        # No token in URL, access logs, QR or messages forwarded to the other peer.
        try:
            packet = await asyncio.wait_for(socket.receive_json(), 8)
            if packet.get('type') != 'auth_request':
                return False
            token = packet['payload'].get('controllerToken')
        except (asyncio.TimeoutError, ValueError, KeyError, TypeError, AttributeError, RecursionError):
            return False
        if socket.closed or self.closed:
            return False
        if room.controller:
            if valid_token(token, 43, 43) and hmac.compare_digest(token, room.controller):
                await self.grant(room, socket)
                return True
            await send(socket, '{"type":"auth_busy"}')
            return False
        if token or len(room.pending) >= 2:
            await send(socket, '{"type":"auth_busy"}')
            return False
        ident = secrets.token_urlsafe(32)
        code = f'{secrets.randbelow(10000):04}'
        while any(item[1] == code for item in room.pending.values()):
            code = f'{secrets.randbelow(10000):04}'
        room.pending[ident] = socket, code
        await send(socket, json.dumps({'type': 'auth_pending', 'payload': {'code': code}}))
        await room.candidates()
        return True

    async def decide(self, room, action, payload):
        ident = payload.get('candidateId') if isinstance(payload, dict) else None
        if not isinstance(ident, str) or ident not in room.pending or room.controller:
            return
        socket, _ = room.pending.pop(ident)
        if action == 'auth_approve' and not socket.closed:
            room.controller = secrets.token_urlsafe(32)
            rejected = [item[0] for item in room.pending.values()]
            room.pending.clear()
            await self.grant(room, socket)
        else:
            rejected = [socket]
        await room.candidates()
        for waiting in rejected:
            await waiting.close(code=4003, message=b'Not authorized')

    async def signal(self, request):
        room_id, role, key = (request.query.get(name, '') for name in ('room', 'role', 'key'))
        room = self.lookup(room_id)
        if room is None or not room.authorize(role, key):
            return failure(401)
        socket = web.WebSocketResponse(heartbeat=30, max_msg_size=BODY_LIMIT + 1, compress=False, timeout=3)
        if not socket.can_prepare(request).ok:
            return failure(400)
        await socket.prepare(request)
        if self.lookup(room_id) is not room:
            await socket.close(code=1001, message=b'Room closed')
            return socket

        expiry = None
        other = 'sender' if role == 'viewer' else 'viewer'
        try:
            if room.approval and role == 'sender':
                if not await self.request_control(room, socket) or self.lookup(room_id) is not room:
                    await socket.close(code=4003, message=b'Not authorized')
                    return socket
            else:
                previous = room.peers.get(role)
                room.peers[role] = socket
                room.last_activity = self.clock()
                if previous is not None:
                    await previous.close(code=4001, message=b'Connection replaced')
                if room.approval:
                    await room.candidates()
                    if room.controller:
                        await send(socket, json.dumps({'type': 'auth_active', 'payload': {
                            'iceServers': room.servers('viewer', self.turn, self.clock())}}))
                await room.notify()
            if room.approval and role == 'sender' and room.peers.get(role) is not socket:
                expiry = asyncio.create_task(room.expire_candidate(socket))
            async for packet in socket:
                if room.peers.get(role) is not socket:
                    if any(item[0] is socket for item in room.pending.values()):
                        continue
                    break
                if packet.type == WSMsgType.ERROR:
                    break
                if packet.type == WSMsgType.BINARY:
                    await socket.close(code=1003, message=b'Text signalling only')
                    break
                if packet.type != WSMsgType.TEXT:
                    continue
                try:
                    value = json.loads(packet.data)
                except (ValueError, RecursionError):
                    continue
                message = value.get('type') if isinstance(value, dict) else None
                if not isinstance(message, str):
                    continue
                if message == 'ping':
                    room.last_activity = self.clock()
                    await send(socket, '{"type":"pong"}')
                elif room.approval and role == 'viewer' and message in ('auth_approve', 'auth_reject'):
                    await self.decide(room, message, value.get('payload'))
                elif room.approval and role == 'viewer' and message == 'auth_revoke':
                    if self.rooms.get(room_id) is room:
                        del self.rooms[room_id]
                    await room.close()
                    break
                elif room.approval and role == 'sender' and message == 'ice_refresh':
                    await send(socket, json.dumps({'type': 'ice_update', 'payload': room.servers('sender', self.turn, self.clock())}))
                elif message in MESSAGES or (room.approval and (
                        role == 'viewer' and message in ('board_state', 'cmd_ack') or
                        role == 'sender' and message == 'control_cmd')):
                    room.last_activity = self.clock()
                    await send(room.peers.get(other), packet.data)
        finally:
            if expiry is not None and not expiry.done():
                expiry.cancel()
                with suppress(asyncio.CancelledError):
                    await expiry
            for ident, item in list(room.pending.items()):
                if item[0] is socket:
                    del room.pending[ident]
                    await room.candidates()
            if room.peers.get(role) is socket:
                del room.peers[role]
                room.last_activity = self.clock()
                # The closing transport can cancel this handler while the surviving peer is notified.
                notification = asyncio.create_task(room.notify())
                try:
                    await asyncio.shield(notification)
                except asyncio.CancelledError:
                    await notification
                    raise
        return socket


def static_headers(request, *, phone=False):
    origin = signal_origin(request)
    images = "'self' blob:" if phone else "'self'"
    connect = "'self'" if origin is None else "'self' " + origin
    return {
        **PRIVATE,
        'Permissions-Policy': 'camera=(self), microphone=(self)' if phone else 'camera=(self), microphone=()',
        'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'self'; "
        f"img-src {images}; media-src 'self' blob:; connect-src {connect}; "
        "object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'",
    }


async def static_file(request):
    name = request.match_info.get('name')
    if name is not None and name not in ASSETS:
        return failure(404)
    site = ROOT / 'plugins' / 'VideoBooth' / 'Site'
    path = ROOT / 'web_controller' / 'assets' / 'banban' / 'portrait.webp' if name == 'banban-portrait.webp' else site / (name or 'phone.html')
    if not path.is_file():
        return failure(404)
    headers = static_headers(request, phone=name is None)
    headers['Content-Type'] = (ASSETS[name] if name else 'text/html') + ('' if name == 'banban-portrait.webp' else '; charset=utf-8')
    return web.FileResponse(path, headers=headers)


async def not_found(_):
    return failure(404)


def install(app):
    booth = VideoBoothConnect()
    routes = app.router
    routes.add_get(PREFIX + '/availability', booth.availability)
    routes.add_post(PREFIX + '/api/rooms', booth.register)
    routes.add_delete(PREFIX + '/api/rooms/{room_id}', booth.remove)
    routes.add_get(PREFIX + '/api/viewer', booth.viewer)
    routes.add_get(PREFIX + '/api/phone', booth.phone)
    routes.add_post(PREFIX + '/api/phone-status', booth.phone_status)
    routes.add_get(PREFIX + '/signal', booth.signal, allow_head=False)
    routes.add_get(PREFIX + '/phone', static_file)
    routes.add_get(PREFIX + '/assets/{name}', static_file)
    routes.add_get(PREFIX + '/{path:.*}', not_found)
    app.cleanup_ctx.append(booth.cleanup)
    app.on_shutdown.append(booth.shutdown)
    return booth
