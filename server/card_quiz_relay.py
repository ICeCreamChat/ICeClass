"""Bounded, authenticated phone-to-board transport; only the board confirms a command."""
from __future__ import annotations

import asyncio
import json
import re
import secrets
from collections import OrderedDict
from functools import cached_property
from urllib.parse import urlencode

from card_quiz_events import public_state, replay
from card_quiz_models import (DEVICE_REASON, MAX_EVENTS, PHONE_ACTIONS, PHONE_REASON, QuizError, array, dumps,
                              fail, fingerprint, identifier, integer, new_id, obj, string, unique)
from schools import DEFAULT_SCHOOL
from teacher_capabilities import teacher_manual


PAIR_CODE_MS = 5 * 60 * 1000
PAIR_SESSION_MS = 4 * 60 * 60 * 1000
CONNECTED_MS = 15000
PHONE_POLL_MS = 1000
MAX_PHONE_POLLS = 4096
STATE_KEYS = {'sessionId', 'className', 'subjectId', 'questionId', 'questionNumber', 'questionType',
              'optionCount', 'roundId', 'roundStatus', 'source', 'sourceId', 'generation', 'seq',
              'received', 'expected', 'ended'}
MULTIPLE_STATE_KEYS = {'activeOption', 'optionReceived'}
MAX_RECEIPT_BYTES = 16 * 1024


def business_state(value):
    # Class names can change independently of the Journal's business sequence.
    return {key: item for key, item in value.items() if key != 'className'}


def native_json_size(value):
    """Upper bound for default JsonNode.ToJsonString() UTF-8 wire encoding.

    Its Basic Latin encoder escapes non-ASCII and HTML-sensitive characters,
    including quotes inside the canonical fingerprint. Count UTF-16 surrogate
    pairs as two six-byte escapes. Numbers reserve 32 bytes for JS/.NET formats.
    """
    if isinstance(value, str):
        size = 2
        for char in value:
            code = ord(char)
            if char in '\b\f\n\r\t\\':
                size += 2
            elif char in '\"&\'+<>`' or code < 32 or code > 126:
                size += 12 if code > 0xFFFF else 6
            else:
                size += 1
        return size
    if value is None:
        return 4
    if type(value) is bool:
        return 4 if value else 5
    if isinstance(value, (int, float)):
        return max(32, len(dumps(value)))
    if isinstance(value, list):
        return 2 + max(0, len(value) - 1) + sum(native_json_size(item) for item in value)
    return 2 + max(0, len(value) - 1) + sum(
        native_json_size(key) + 1 + native_json_size(item) for key, item in value.items())


def command_receipt_size(command, state):
    # All supported phone actions retain these classroom/source IDs, and only
    # add_question/start_round can introduce a fresh 36-character UUID. Reserve
    # the largest public-state variants, counters and any legal future class name.
    result_state = dict(state)
    for key in ('questionId', 'roundId'):
        result_state[key] = max((state[key], '0' * 36), key=native_json_size)
    result_state.update(className=max((state['className'], '\U0010ffff' * 40), key=native_json_size),
                        questionNumber=100, questionType='multiple', optionCount=4,
                        roundStatus='collecting', seq=MAX_EVENTS, generation=2_147_483_647,
                        received=300, expected=300, ended=False, activeOption='D', optionReceived=300,
                        noCardPolicy='abstain')
    # Python's JSON float notation and JS canonical notation may differ. Each
    # numeric leaf can add at most 32 characters; nested JSON string escaping
    # can expand each added character to six bytes in the native encoder.
    def numbers(value):
        if type(value) in (int, float):
            return 1
        if isinstance(value, list):
            return sum(numbers(item) for item in value)
        if isinstance(value, dict):
            return sum(numbers(item) for item in value.values())
        return 0

    return native_json_size({'id': command['id'], 'fingerprint': dumps(command),
                             'result': {'seq': MAX_EVENTS, 'status': 'confirmed', 'state': result_state}}) + numbers(command) * 32 * 6


class RelayHandlers:
    @cached_property
    def _phone_polls(self):
        return OrderedDict()

    def drop_relay_pairs(self, pair_ids):
        if not pair_ids:
            return
        for pair_id in pair_ids:
            self._phone_polls.pop(pair_id, None)
            self.preview_turn.discard(pair_id)
        for sid, entry in list(self.preview_offers.items()):
            if entry['scope'][1] in pair_ids:
                entry['timer'].cancel()
                del self.preview_offers[sid]

    async def close_relay(self, app):
        for entry in self.preview_offers.values():
            entry['timer'].cancel()
        self.preview_offers.clear()
        self._phone_polls.clear()
        await self.preview_turn.close(app)

    @staticmethod
    def preview_scope(state):
        return (state['sessionId'], state['sourceId'], state['roundId'], state['generation'])

    @staticmethod
    def preview_sdp(value, *, offered_media=None):
        sdp = string(value, '取景连接参数', 16384)
        lines = sdp.replace('\r\n', '\n')
        session, *sections = lines.split('\nm=')
        if (session.partition('\n')[0] != 'v=0' or '\r' in lines or len(sdp.encode('utf-8')) > 16384
                or not 1 <= len(sections) <= 2):
            fail('取景连接参数无效。')

        def direction(attributes, default):
            values = [line for line in attributes if line in ('a=recvonly', 'a=sendonly', 'a=inactive', 'a=sendrecv')]
            if len(values) > 1:
                fail('取景媒体方向不明确。')
            return values[0] if values else default

        session_direction = direction(session.splitlines(), 'a=sendrecv')
        answering = offered_media is not None
        media = []
        for section in sections:
            heading, _, body = section.partition('\n')
            fields = heading.split()
            if len(fields) < 4 or not re.fullmatch(r'[0-9]{1,5}', fields[1]) or int(fields[1]) > 65535:
                fail('取景媒体参数无效。')
            kind, port, transport, *formats = fields
            attributes = body.split('\n')
            # A zero port with bundle-only is still offered on the shared ICE transport.
            rejected = int(port) == 0 and (answering or 'a=bundle-only' not in attributes)
            if kind == 'application':
                if (rejected or transport not in ('UDP/DTLS/SCTP', 'TCP/DTLS/SCTP')
                        or formats != ['webrtc-datachannel']):
                    fail('取景需要 WebRTC 数据通道。')
            elif kind == 'video':
                if (transport not in ('UDP/TLS/RTP/SAVPF', 'TCP/TLS/RTP/SAVPF')
                        or any(not re.fullmatch(r'[0-9]{1,3}', fmt) or int(fmt) > 127 for fmt in formats)):
                    fail('取景视频参数无效。')
                allowed = ('a=sendonly', 'a=inactive') if answering else ('a=recvonly',)
                video_direction = direction(attributes, session_direction)
                # Old phones may reject the video m-line and still accept the data channel.
                if not (answering and rejected) and video_direction not in allowed:
                    fail('取景视频仅允许手机发送、白板接收。')
            else:
                fail('取景媒体类型无效。')
            media.append(kind)
        if media.count('application') != 1 or (answering and media != offered_media):
            fail('取景媒体通道与请求不符。')
        return sdp, media

    def board_preview(self, state, signal):
        # Only SDP is exchanged. One expiring offer per classroom, outside its journal and database.
        sid = state['sessionId']
        entry = self.preview_offers.get(sid)
        collecting = state['source'] == 'phone' and state['roundStatus'] == 'collecting' and not state['ended']
        scope = self.preview_scope(state)
        if entry and (not collecting or not signal or entry['scope'] != scope):
            entry['timer'].cancel()
            del self.preview_offers[sid]
            entry = None
        if not collecting or not isinstance(signal, dict):
            return None
        key = identifier(signal.get('id'))
        if signal.get('prepare') is True:
            servers = self.preview_turn.servers(state['sourceId'], 'board', prepare=True)
            if servers is None:
                return {'id': key, 'preparing': True}
            return {'id': key, 'iceServers': servers, 'video': True}
        if not entry or entry['id'] != key:
            if 'offer' not in signal:
                return {'id': key, 'needOffer': True}
            offer, media = self.preview_sdp(signal['offer'])
            if entry:
                entry['timer'].cancel()
            entry = self.preview_offers[sid] = {'scope': scope, 'id': key, 'offer': offer, 'media': media, 'answer': None}
        else:
            if 'offer' in signal and signal['offer'] != entry['offer']:
                fail('取景连接参数已变化。', 409)
            entry['timer'].cancel()
        entry['timer'] = asyncio.get_running_loop().call_later(CONNECTED_MS / 1000, self.preview_offers.pop, sid, None)
        result = {'id': key}
        if entry['answer'] and not signal.get('answered'):
            result['answer'] = entry['answer']
        return result

    @teacher_manual(PHONE_REASON)
    async def answer_preview(self, request):
        body = await self.body(request, 20 * 1024)
        stamp = self.service.now_ms()
        pair, row = self.pair_session(request, stamp)
        state, _, connected = self.pair_context(pair, row, stamp)
        entry = self.preview_offers.get(pair['session_id'])
        if (not connected or state['roundStatus'] != 'collecting' or not entry
                or entry['scope'] != self.preview_scope(state) or entry['id'] != body.get('id')):
            fail('取景连接已更新。', 409)
        answer, _ = self.preview_sdp(body.get('answer'), offered_media=entry['media'])
        if entry['answer'] and entry['answer'] != answer:
            fail('取景连接已由其他页面接通。', 409)
        entry['answer'] = answer
        return self.reply({'id': entry['id']})

    def login_hash(self, request):
        token = request.cookies.get('iceclass_session')
        if not token:
            fail('请使用真实教师会话。', 401)
        return self.service.sha256(token)

    def relay_state(self, sid):
        return self.db.one('SELECT * FROM card_quiz_relay_states WHERE session_id=?', (sid,))

    @teacher_manual(DEVICE_REASON)
    async def receipt_ids(self, request):
        device = self.device(request)
        body = await self.body(request)
        if set(body) != {'sessionId', 'ids'}:
            fail('命令来源查询只接受课堂编号和请求编号列表。')
        self.device(request, device)
        row = self.device_session(identifier(body['sessionId']), device)
        ids = [identifier(cid) for cid in array(body['ids'], 128, '历史请求编号')]
        unique(ids, '历史请求编号')
        if not ids:
            return self.reply({'commandIds': []})
        placeholders = ','.join('?' for _ in ids)
        registered = {command['id'] for command in self.db.all(f'''SELECT c.id FROM card_quiz_commands c
            JOIN card_quiz_pairs p ON p.id=c.pair_id
            WHERE p.session_id=? AND p.device_id=? AND p.class_id=? AND c.id IN ({placeholders})''',
            (row['id'], device['id'], device['class_id'], *ids))}
        return self.reply({'commandIds': [cid for cid in ids if cid in registered]})

    def reject_pending(self, pair_id, error):
        self.db.run("UPDATE card_quiz_commands SET status='rejected',error=?,rejection_origin='transport' WHERE pair_id=? AND status='pending'",
                    (error, pair_id))

    def saved_public_state(self, row, *, session=None):
        if row.get('public_state') is not None:
            saved = json.loads(row['public_state'])
            saved['className'] = self.class_name(row['class_id'])
            return saved
        if session is None:
            session = json.loads(row['raw_value'])
        return self.public_from_session(session)

    def effective_state(self, row, *, session=None):
        saved = self.saved_public_state(row, session=session)
        relay = self.relay_state(row['id'])
        if not relay:
            return saved, None
        return self.merge_public_state(saved, json.loads(relay['state'])), relay

    @staticmethod
    def merge_public_state(saved, live):
        if live['seq'] == saved['seq']:
            if business_state(live) != business_state(saved):
                fail('相同序号的同步与中转状态不一致。', 409)
            return saved
        newer, older = (live, saved) if live['seq'] > saved['seq'] else (saved, live)
        if newer['generation'] < older['generation'] or older['ended'] and not newer['ended']:
            fail('同步与中转状态的采集许可冲突。', 409)
        return {**newer, 'className': saved['className']}

    @teacher_manual(DEVICE_REASON)
    async def device_pair(self, request):
        device = self.device(request)
        body = await self.body(request)
        sid = identifier(body.get('sessionId'))
        quick = body.get('quickScan') is True
        stamp = self.service.now_ms()
        with self.db.transaction():
            self.device(request, device)
            row = self.device_session(sid, device, active=True)
            state, _ = self.effective_state(row)
            if state['ended']:
                fail('课堂已经结束。', 409)
            if state['source'] == 'phone' and state['roundStatus'] not in (None, 'closed'):
                fail('请先封存当前轮次，再更换手机。', 409)
            replaced = {old['id'] for old in self.db.all(
                'SELECT id FROM card_quiz_pairs WHERE device_id=? AND revoked=0', (device['id'],))}
            for old in replaced:
                self.db.run('UPDATE card_quiz_pairs SET revoked=1 WHERE id=?', (old,))
                self.reject_pending(old, '设备已更换手机配对。')
            pid = new_id()
            code = secrets.token_urlsafe(24) if quick else secrets.token_hex(6).upper()
            digest = self.service.sha256(('scan:' if quick else '') + code)
            self.db.run('''INSERT INTO card_quiz_pairs(id,code_hash,session_id,class_id,device_id,code_expires_at)
                VALUES(?,?,?,?,?,?)''', (pid, digest, sid, device['class_id'], device['id'], stamp + PAIR_CODE_MS))
        self.drop_relay_pairs(replaced)
        school = {'school': self.db.school_code} if self.db.school_code != DEFAULT_SCHOOL else {}
        if quick:
            # The QR secret stays in the fragment, out of HTTP access logs and redirects.
            query = '?' + urlencode(school) if school else ''
            return self.reply({'pairId': pid, 'mode': 'scan', 'expiresAt': stamp + PAIR_CODE_MS,
                               'url': str(request.url.origin()) + '/card-quiz/phone.html' + query + '#scan=' + code})
        url = str(request.url.origin()) + '/card-quiz/phone/?' + urlencode({'code': code, 'school': self.db.school_code})
        return self.reply({'pairId': pid, 'code': code, 'url': url, 'expiresAt': stamp + PAIR_CODE_MS})

    def scan_key_hash(self, request):
        key = request.headers.get('X-ICeClass-Scanner', '')
        if not re.fullmatch(r'[0-9a-f]{64}', key):
            fail('请用手机重新扫描白板上的二维码。', 403, 'pair_invalid')
        return self.service.sha256(key)

    @teacher_manual(PHONE_REASON)
    async def claim_scan(self, request):
        key_hash = self.scan_key_hash(request)
        invite = string((await self.body(request, 1024)).get('invite'), '扫码邀请', 128)
        stamp = self.service.now_ms()
        with self.db.transaction():
            pair = self.db.one('SELECT * FROM card_quiz_pairs WHERE code_hash=?',
                               (self.service.sha256('scan:' + invite),))
            if not pair or pair['user_id'] is not None:
                fail('二维码已失效，请重新扫描白板上的新码。', 410, 'pair_invalid')
            if pair['revoked']:
                self.drop_relay_pairs({pair['id']})
                fail('二维码已失效，请重新扫描白板上的新码。', 410, 'pair_invalid')
            if (pair['code_expires_at'] <= stamp and not pair['activated']
                    or pair['expires_at'] is not None and pair['expires_at'] <= stamp):
                self.drop_relay_pairs({pair['id']})
                fail('二维码已过期，请在白板重新打开扫码。', 410, 'pair_invalid')
            if pair['scan_key_hash'] and not secrets.compare_digest(pair['scan_key_hash'], key_hash):
                fail('已有手机连接，请在白板重新打开扫码。', 409, 'pair_invalid')
            device = self.pair_device(pair)
            session = self.device_session(pair['session_id'], device, active=True)
            state, _ = self.effective_state(session)
            if state['ended']:
                fail('本堂课已结束。', 409)
            expires = pair['expires_at'] or stamp + PAIR_SESSION_MS
            if not pair['scan_key_hash']:
                self.db.run('UPDATE card_quiz_pairs SET scan_key_hash=?,expires_at=? WHERE id=?',
                            (key_hash, expires, pair['id']))
        # Prepare while the board selects this phone; permission and answer collection run independently.
        self.preview_turn.servers(pair['id'], 'board', prepare=True)
        return self.reply({'pairId': pair['id'], 'mode': 'scan', 'expiresAt': expires})

    @teacher_manual(DEVICE_REASON)
    async def cancel_pair(self, request):
        device = self.device(request)
        body = await self.body(request, 1024)
        cancelled = False
        with self.db.transaction():
            self.device(request, device)
            session = self.device_session(identifier(body.get('sessionId')), device)
            pid = identifier(body.get('pairId'))
            state, _ = self.effective_state(session)
            if state['sourceId'] != pid:
                cancelled = self.db.run('''UPDATE card_quiz_pairs SET revoked=1
                    WHERE id=? AND session_id=? AND device_id=? AND class_id=? AND activated=0 AND revoked=0''',
                                        (pid, session['id'], device['id'], device['class_id'])).rowcount
        if cancelled:
            self.drop_relay_pairs({pid})
        return self.reply({'ok': True})

    def pair_device(self, pair):
        device = self.db.one('''SELECT d.id,d.class_id FROM devices d JOIN classes c ON c.id=d.class_id
            WHERE d.id=? AND d.enabled=1 AND d.deleted_at IS NULL AND c.enabled=1''', (pair['device_id'],))
        if not device or device['class_id'] != pair['class_id']:
            fail('配对设备已停用或改绑。', 403, 'pair_invalid')
        return device

    def live_pair(self, pair, stamp):
        if pair['revoked'] or not pair['expires_at'] or pair['expires_at'] <= stamp:
            return False
        if pair['scan_key_hash']:
            return bool(pair['activated'] or pair['code_expires_at'] > stamp)
        user = self.platform.staff_session(self.db, pair['login_hash'], user_id=pair['user_id'])
        return bool(user and self.service.can_access_class(self.db, user, pair['class_id']))

    @teacher_manual(PHONE_REASON)
    async def claim_pair(self, request):
        user = self.staff(request)
        code = string((await self.body(request)).get('code'), '配对码', 128).upper()
        if not re.fullmatch(r'[0-9A-F]{12}', code):
            fail('配对码无效。', 404)
        login_hash = self.login_hash(request)
        stamp = self.service.now_ms()
        with self.db.transaction():
            pair = self.db.one('SELECT * FROM card_quiz_pairs WHERE code_hash=?', (self.service.sha256(code),))
            if not pair:
                fail('配对码无效。', 404)
            self.access(user, pair['class_id'])
            if pair['revoked'] or pair['user_id'] is not None or pair['code_expires_at'] <= stamp:
                fail('配对码已使用、撤回或过期。', 409)
            self.device_session(pair['session_id'], self.pair_device(pair), active=True)
            login = self.platform.staff_session(self.db, login_hash, user_id=user['id'])
            if not login:
                fail('登录已失效或学校已切换，请重新连接。', 401)
            expires = min(stamp + PAIR_SESSION_MS, login['expires_at'])
            self.db.run('UPDATE card_quiz_pairs SET user_id=?,login_hash=?,expires_at=? WHERE id=?',
                        (user['id'], login_hash, expires, pair['id']))
        return self.reply({'pairId': pair['id'], 'classId': pair['class_id'], 'sessionId': pair['session_id'], 'expiresAt': expires})

    def authorized_pair(self, request, stamp):
        pair = self.db.one('SELECT * FROM card_quiz_pairs WHERE id=?', (identifier(request.match_info['pair_id']),))
        if not pair:
            fail('配对不存在。', 404)
        if pair['scan_key_hash']:
            if not secrets.compare_digest(pair['scan_key_hash'], self.scan_key_hash(request)):
                fail('请用已扫码的手机连接。', 403, 'pair_invalid')
            if not pair['activated'] and pair['code_expires_at'] <= stamp:
                self.drop_relay_pairs({pair['id']})
                fail('本次连接已过期，请重新扫码。', 403, 'pair_invalid')
        else:
            user = self.staff(request)
            if pair['user_id'] != user['id'] or pair['login_hash'] != self.login_hash(request):
                fail('配对仅限领取配对码的本人登录会话。', 403, 'pair_invalid')
            try:
                self.access(user, pair['class_id'])
            except QuizError:
                self.drop_relay_pairs({pair['id']})
                raise
        if pair['revoked'] or pair['expires_at'] is None or pair['expires_at'] <= stamp:
            self.drop_relay_pairs({pair['id']})
            fail('配对已撤回或过期。', 403, 'pair_invalid')
        return pair

    def pair_session(self, request, stamp):
        pair = self.authorized_pair(request, stamp)
        try:
            row = self.device_session(pair['session_id'], self.pair_device(pair))
        except QuizError:
            self.drop_relay_pairs({pair['id']})
            raise
        return pair, row

    def pair_context(self, pair, row, stamp, *, session=None):
        state, relay = self.effective_state(row, session=session)
        matches = state['source'] == 'phone' and state['sourceId'] == pair['id']
        if pair['activated'] and not matches:
            self.drop_relay_pairs({pair['id']})
            fail('课堂采集来源已撤回或更换。', 403, 'stale_context')
        connected = bool(relay and stamp - relay['last_seen'] <= CONNECTED_MS
                         and matches and not state['ended'] and row['ended_at'] is None)
        return state, relay, connected

    def class_name(self, class_id):
        return self.db.one('SELECT name FROM classes WHERE id=?', (class_id,))['name']

    def public_from_session(self, session):
        return public_state(session, self.class_name(session['classId']))

    def historical_pair(self, pair_id, session):
        return self.require_historical_pair(pair_id, session['id'], session['deviceId'], session['classId'])

    def require_historical_pair(self, pair_id, session_id, device_id, class_id):
        pair = self.db.one('SELECT * FROM card_quiz_pairs WHERE id=?', (pair_id,))
        if (not pair or pair['session_id'] != session_id or pair['device_id'] != device_id
                or pair['class_id'] != class_id or not (pair['user_id'] or pair['scan_key_hash'])):
            fail('历史来源不属于本设备、本班、已领取的课堂配对。', 409)
        return pair

    def sync_receipts(self, values):
        receipts = array(values, 128, '历史设备回执')
        ids = []
        for receipt in receipts:
            obj(receipt, '历史设备回执')
            if set(receipt) != {'id', 'fingerprint', 'result'}:
                fail('历史回执必须包含原请求指纹和成功结果。')
            ids.append(identifier(receipt['id']))
            if len(dumps(receipt).encode('utf-8')) > MAX_RECEIPT_BYTES:
                fail('单条设备回执最多 16 KiB。', 413)
            string(receipt['fingerprint'], '原请求指纹', 16 * 1024)
            obj(receipt['result'], '原确认结果')
        unique(ids, '回执编号')
        return receipts

    def prove_command(self, command, event, session):
        obj(command, '原命令')
        if (set(command) - {'id', 'sessionId', 'questionId', 'roundId', 'generation', 'sourceId', 'action', 'payload'}
                or command.get('sessionId') != session['id']
                or type(command.get('generation')) is not int
                or any(command.get(k) != event[k] for k in ('id', 'action', 'questionId', 'roundId', 'generation', 'sourceId'))
                or dumps(command.get('payload', {})) != dumps(event['payload'])):
            fail('历史回执的原命令与持久化事件不一致。', 409)

    def finish_command(self, command, *, result=None, error=None, proven=False):
        status = 'confirmed' if result is not None else 'rejected'
        encoded = dumps(result) if result is not None else None
        if command['status'] != 'pending':
            auto = command['status'] == 'rejected' and command['rejection_origin'] == 'transport'
            explicit_rejection = auto and status == 'rejected'
            if not explicit_rejection and (command['status'], command['result'], command['error']) == (status, encoded, error):
                return
            if not explicit_rejection and not (proven and status == 'confirmed' and auto):
                fail('相同命令的设备回执内容不一致。', 409)
        self.db.run('''UPDATE card_quiz_commands SET status=?,result=?,error=?,rejection_origin=?
            WHERE pair_id=? AND id=?''',
                    (status, encoded, error, 'device' if status == 'rejected' else None, command['pair_id'], command['id']))

    def restore_receipts(self, row, receipts, *, session=None):
        if not receipts:
            return []
        if session is None:
            session = json.loads(row['raw_value'])
        events = [json.loads(e['value']) for e in self.db.all(
            'SELECT value FROM card_quiz_events WHERE session_id=? ORDER BY seq', (row['id'],))]
        by_id = {event['id']: event for event in events}
        wanted = []
        for receipt in receipts:
            if receipt['id'] not in by_id:
                fail('历史回执缺少本课堂的持久化事件证明。', 409)
            wanted.append(by_id[receipt['id']]['seq'])
        expected = replay(session, events, wanted=wanted, class_name=self.class_name(row['class_id']),
                          check_phone=lambda pid: self.historical_pair(pid, session))
        for receipt in receipts:
            event = by_id[receipt['id']]
            try:
                command = json.loads(receipt['fingerprint'])
                dumps(command).encode('utf-8')
            except (ValueError, TypeError, RecursionError, UnicodeError):
                fail('原请求指纹必须是 Journal 规范 JSON 命令字符串。')
            self.prove_command(command, event, session)
            if event['sourceId'] != 'board':
                self.historical_pair(event['sourceId'], session)
            result = receipt['result']
            state = obj(result.get('state'), '原确认状态')
            string(state.get('className'), '班级名称', 40)
            original = expected[event['seq']]
            if dumps({**result, 'state': business_state(state)}) != dumps(
                    {**original, 'state': business_state(original['state'])}):
                fail('历史回执不是该事件的原始确认后状态。', 409)
            registered = self.db.one('''SELECT c.*,p.device_id,p.class_id FROM card_quiz_commands c
                JOIN card_quiz_pairs p ON p.id=c.pair_id WHERE p.session_id=? AND c.id=?''',
                                     (row['id'], event['id']))
            if registered:
                if (registered['device_id'] != row['device_id'] or registered['class_id'] != row['class_id']
                        or registered['pair_id'] != event['sourceId'] or registered['fingerprint'] != fingerprint(command)):
                    fail('历史回执与已注册手机命令不一致。', 409)
                self.finish_command(registered, result=receipt['result'], proven=True)
        return [receipt['id'] for receipt in receipts]

    def pending_commands(self, state, stamp, *, invalidated=None):
        """The caller clears invalidated pair caches after committing these changes."""
        commands = []
        for pair in self.db.all('SELECT * FROM card_quiz_pairs WHERE session_id=?', (state['sessionId'],)):
            matches = state['source'] == 'phone' and state['sourceId'] == pair['id']
            # A claimed invitation can prewarm TURN while the board still uses its own camera.
            changed_source = pair['activated'] and not matches
            live = not state['ended'] and not changed_source and self.live_pair(pair, stamp)
            if not live or not matches:
                self.reject_pending(pair['id'], '课堂已结束、手机来源已更换或配对已过期。')
                if changed_source and not pair['revoked']:
                    self.db.run('UPDATE card_quiz_pairs SET revoked=1 WHERE id=? AND revoked=0', (pair['id'],))
                if not live and invalidated is not None:
                    invalidated.add(pair['id'])
                continue
            if not pair['activated']:
                self.db.run('UPDATE card_quiz_pairs SET activated=1 WHERE id=? AND activated=0', (pair['id'],))
            for command in self.db.all("SELECT * FROM card_quiz_commands WHERE pair_id=? AND status='pending' ORDER BY created_at,rowid", (pair['id'],)):
                value = json.loads(command['value'])
                stale = value['generation'] != state['generation'] or any(
                    key in value and value[key] != state[key] for key in ('questionId', 'roundId'))
                stale = stale or value['action'] == 'answer' and state['roundStatus'] != 'collecting'
                if value['action'] == 'set_multi_option':
                    stale = stale or state['questionType'] != 'multiple' or state['roundStatus'] != 'collecting'
                if value['action'] == 'answer' and state['questionType'] == 'multiple':
                    stale = stale or value['payload'].get('targetOption') != state['activeOption']
                if stale:
                    self.db.run("UPDATE card_quiz_commands SET status='rejected',error=?,rejection_origin='transport' WHERE pair_id=? AND id=?",
                                ('题目、轮次或采集代次已变化。', pair['id'], command['id']))
                else:
                    commands.append(value)
        return commands

    def phone_poll(self, pair_id, stamp):
        polls = self._phone_polls
        if pair_id in polls and stamp - polls[pair_id] < PHONE_POLL_MS:
            fail('手机轮询最多每 1 秒一次，请稍后重试。', 429)
        while polls and stamp - next(iter(polls.values())) >= PHONE_POLL_MS:
            polls.popitem(last=False)
        # Retain existing rate limits when many authenticated phones poll at once.
        if pair_id not in polls and len(polls) >= MAX_PHONE_POLLS:
            fail('手机轮询较多，请稍后重试。', 429)
        polls[pair_id] = stamp
        polls.move_to_end(pair_id)

    @teacher_manual(PHONE_REASON)
    async def get_pair(self, request):
        stamp = self.service.now_ms()
        pair, row = self.pair_session(request, stamp)
        state, relay, connected = self.pair_context(pair, row, stamp)
        self.phone_poll(pair['id'], stamp)
        if pair['scan_key_hash'] and state['sourceId'] != pair['id']:
            if state['ended']:
                fail('本堂课已结束，请扫描下一堂课的新码。', 410, 'pair_invalid')
            last_contact = max(pair['code_expires_at'] - PAIR_CODE_MS, relay['last_seen'] if relay else 0)
            return self.reply({'state': None, 'connected': False, 'boardOnline': stamp - last_contact <= CONNECTED_MS,
                               'expiresAt': pair['code_expires_at'], 'receipts': []})
        ids = [identifier(cid) for cid in array(request.query.getall('commandId', []), 128, '待确认命令')]
        unique(ids, '待确认命令')
        commands = {}
        if ids:
            placeholders = ','.join('?' for _ in ids)
            commands = {command['id']: command for command in self.db.all(
                f'''SELECT id,status,result,error,rejection_origin FROM card_quiz_commands
                    WHERE pair_id=? AND id IN ({placeholders})''', (pair['id'], *ids))}
        receipts = [{'id': cid, **self.command_result(commands[cid])} for cid in ids if cid in commands]
        result = {'state': state, 'connected': connected, 'expiresAt': pair['expires_at'], 'receipts': receipts}
        if connected and state['roundStatus'] == 'collecting' and 'preview' in request.query:
            entry = self.preview_offers.get(pair['session_id'])
            if entry and entry['scope'] == self.preview_scope(state):
                result['preview'] = {'id': entry['id']}
                if request.query['preview'] != entry['id']:
                    result['preview']['offer'] = entry['offer']
                    servers = self.preview_turn.servers(pair['id'], 'phone')
                    if servers:
                        result['preview']['iceServers'] = servers
        return self.reply(result)

    def command_result(self, row, *, post=False):
        if row['status'] == 'confirmed':
            result = json.loads(row['result'])
            return result if post else {'status': 'confirmed', 'result': result}
        if row['status'] == 'rejected':
            return {'status': 'rejected', 'error': row['error'],
                    'code': 'stale_context' if row['rejection_origin'] == 'transport' else 'invalid_command'}
        return {'status': 'pending', **({'id': row['id']} if post else {})}

    @teacher_manual(PHONE_REASON)
    async def post_command(self, request):
        # Authenticate before reading the body, then recheck after the upload in the write transaction.
        self.authorized_pair(request, self.service.now_ms())
        body = await self.body(request, 16 * 1024)
        with self.db.transaction():
            stamp = self.service.now_ms()
            pair, row = self.pair_session(request, stamp)
            if pair['scan_key_hash'] and body.get('action') != 'answer':
                fail('扫码手机只负责收答，请在白板操作课堂。', 403)
            cid = identifier(body.get('id'))
            content = fingerprint(body)
            session = json.loads(row['raw_value']) if row.get('public_state') is None else None
            state, _, connected = self.pair_context(pair, row, stamp, session=session)
            old = self.db.one('SELECT * FROM card_quiz_commands WHERE pair_id=? AND id=?', (pair['id'], cid))
            # Lost acknowledgements remain retryable after the board advanced its round/generation.
            if old:
                if old['fingerprint'] != content:
                    fail('相同请求编号的命令内容不一致。', 409, 'invalid_command')
                return self.reply(self.command_result(old, post=True))
            if self.db.one('''SELECT 1 FROM card_quiz_commands c JOIN card_quiz_pairs p ON p.id=c.pair_id
                WHERE p.session_id=? AND c.id=?''', (pair['session_id'], cid)):
                fail('相同请求编号已用于本课堂的其他手机配对。', 409, 'invalid_command')
            if not isinstance(body.get('action'), str) or body['action'] not in PHONE_ACTIONS:
                fail('手机不允许执行这个动作。')
            if set(body) - {'id', 'sessionId', 'questionId', 'roundId', 'generation', 'sourceId', 'action', 'payload'}:
                fail('命令字段无效。')
            if (body.get('sessionId') != pair['session_id'] or body.get('sourceId') != pair['id']
                    or type(body.get('generation')) is not int or body['generation'] != state['generation']):
                fail('课堂、来源或采集代次已经变化。', 409)
            for key in ('questionId', 'roundId'):
                if key in body and body[key] != state[key]:
                    fail('当前题目或轮次已变化。', 409)
            if state['ended'] or state['source'] != 'phone' or state['sourceId'] != pair['id']:
                fail('课堂已结束或尚未保存手机采集来源。', 409)
            if not connected:
                fail('白板连接已超时，本条命令未投递。', 409, 'command_timeout')
            payload = obj(body.get('payload'), '命令内容')
            try:
                receipt_size = command_receipt_size(body, state)
            except RecursionError:
                fail('命令内容嵌套层次过深。')
            if receipt_size > MAX_RECEIPT_BYTES:
                fail('本条命令的完整原指纹、结果和班名回执超过 16 KiB，请缩短命令内容。', 413)
            if body['action'] == 'answer':
                number = integer(payload.get('cardNumber'), '纸卡编号', 1, 157)
                option = payload.get('option')
                if state['roundStatus'] != 'collecting':
                    fail('当前轮次未采集。', 409)
                multi = state['questionType'] == 'multiple'
                if not isinstance(option, str) or len(option) != 1 or option not in ('AB' if multi else 'ABCD'[:state['optionCount']]):
                    fail('答案选项无效。', 409, 'invalid_command')
                if multi and payload.get('targetOption') != state['activeOption']:
                    fail('多选收答项已变化，请刷新后重试。', 409)
                if 'participantCount' not in state:
                    if session is None:
                        session = json.loads(row['raw_value'])
                    if not any(s['cardNumber'] == number for s in session['roster']):
                        fail('纸卡不在本课堂名单中。')
            elif body['action'] == 'set_multi_option':
                option = payload.get('option')
                if state['questionType'] != 'multiple' or state['roundStatus'] != 'collecting':
                    fail('仅正在收答的多选轮次可以切换收答项。', 409)
                if not isinstance(option, str) or len(option) != 1 or option not in 'ABCD'[:state['optionCount']]:
                    fail('多选收答项无效。', 409, 'invalid_command')
            elif body['action'] == 'resume_round' and state['roundStatus'] != 'paused':
                fail('只有暂停的轮次可以恢复收答。', 409)
            if self.db.one('''SELECT COUNT(*) n FROM card_quiz_commands c JOIN card_quiz_pairs p ON p.id=c.pair_id
                WHERE p.session_id=? AND c.status='pending' ''', (pair['session_id'],))['n'] >= 128:
                fail('待确认队列已满（128 条），请等待白板确认。', 429)
            if self.db.one('SELECT COUNT(*) n FROM card_quiz_commands WHERE pair_id=?', (pair['id'],))['n'] >= MAX_EVENTS:
                fail('本次手机配对命令数量已达上限。', 429)
            self.db.run('''INSERT INTO card_quiz_commands(pair_id,id,fingerprint,value,status,created_at)
                VALUES(?,?,?,?,'pending',?)''', (pair['id'], cid, content, dumps(body), stamp))
        return self.reply({'status': 'pending', 'id': cid})

    @teacher_manual(PHONE_REASON)
    async def get_command(self, request):
        stamp = self.service.now_ms()
        pair, row = self.pair_session(request, stamp)
        self.pair_context(pair, row, stamp)
        self.phone_poll(pair['id'], stamp)
        command = self.db.one('''SELECT id,status,result,error,rejection_origin FROM card_quiz_commands
            WHERE pair_id=? AND id=?''', (pair['id'], identifier(request.match_info['id'])))
        if not command:
            fail('命令不存在。', 404)
        return self.reply(self.command_result(command))

    def validate_public(self, value, row, *, saved, historical=False, min_seq=0):
        obj(value, '匿名课堂状态')
        multi = value.get('questionType') == 'multiple'
        raised_cards = 'noCardPolicy' in value
        if raised_cards and (value['noCardPolicy'] != 'abstain' or not value.get('roundId')):
            fail('匿名状态的未举卡规则无效。')
        scanned = 'participantCount' in saved
        if set(value) != STATE_KEYS | (MULTIPLE_STATE_KEYS if multi else set()) | ({'noCardPolicy'} if raised_cards else set()) | ({'participantCount'} if scanned else set()):
            fail('匿名课堂状态字段不完整或包含不允许公开的内容。')
        string(value['className'], '班级名称', 40)
        if value['sessionId'] != row['id'] or value['subjectId'] != row['subject_id']:
            fail('匿名状态不属于当前班级或课堂。', 403)
        for key in ('questionId', 'roundId'):
            if value[key] is not None:
                identifier(value[key])
        integer(value['questionNumber'], '题号', 0, 100)
        integer(value['optionCount'], '选项数量', 0, 4)
        integer(value['generation'], '采集代次')
        integer(value['seq'], '序号', min_seq, MAX_EVENTS)
        integer(value['expected'], '应答人数', 0, 300)
        if scanned:
            integer(value['participantCount'], '本节已参与人数', value['expected'], 157)
        integer(value['received'], '已答人数', 0, value['expected'])
        if multi:
            if raised_cards:
                integer(value['optionReceived'], '当前项已答人数', 0, value['received'])
            else:
                integer(value['optionReceived'], '当前项已答人数', value['received'], value['expected'])
            active = value['activeOption']
            if (value['roundId'] is None and (active is not None or value['optionReceived'] != 0 or value['received'] != 0)
                    or value['roundId'] is not None and (not isinstance(active, str) or len(active) != 1
                                                          or active not in 'ABCD'[:value['optionCount']])):
                fail('多选匿名状态的当前收答项无效。')
        if (value['source'] not in ('board', 'phone') or value['roundStatus'] not in (None, 'collecting', 'paused', 'closed')
                or type(value['ended']) is not bool or value['questionType'] not in (None, 'single', 'boolean', 'multiple')
                or value['questionId'] is None and (value['questionType'] is not None or value['optionCount'] not in (0, 2, 3, 4))
                or value['questionId'] is not None and (value['questionType'] is None or not 2 <= value['optionCount'] <= (2 if value['questionType'] == 'boolean' else 4))
                or value['roundId'] is None and value['roundStatus'] is not None
                or value['ended'] and value['roundStatus'] == 'collecting'):
            fail('匿名状态的题型、轮次或采集来源无效。')
        identifier(value['sourceId'])
        if value['source'] == 'phone':
            if historical:
                self.require_historical_pair(value['sourceId'], row['id'], row['device_id'], row['class_id'])
                return value
            pair = self.db.one('SELECT * FROM card_quiz_pairs WHERE id=?', (value['sourceId'],))
            if (not pair or pair['session_id'] != row['id'] or pair['device_id'] != row['device_id']
                    or pair['class_id'] != row['class_id']):
                fail('手机来源未配对、已撤回或过期。', 409, 'pair_invalid')
            stamp = self.service.now_ms()
            if pair['revoked'] or not pair['expires_at'] or pair['expires_at'] <= stamp:
                self.drop_relay_pairs({pair['id']})
                fail('手机来源未配对、已撤回或过期。', 409, 'pair_invalid')
            if not self.live_pair(pair, stamp):
                self.drop_relay_pairs({pair['id']})
                fail('手机登录或班级授权已撤销。', 403, 'pair_invalid')
        return value if historical else {**value, 'className': saved['className']}

    @teacher_manual(DEVICE_REASON)
    async def relay(self, request):
        device = self.device(request)
        body = await self.body(request)
        sid = identifier(body.get('sessionId'))
        stamp = self.service.now_ms()
        invalidated = set()
        with self.db.transaction():
            self.device(request, device)
            row = self.device_session(sid, device)
            session = json.loads(row['raw_value']) if row.get('public_state') is None else None
            saved = self.saved_public_state(row, session=session)
            retry_superseded = body.get('retrySuperseded') is True
            state = self.validate_public(body.get('state'), row, saved=saved, min_seq=0 if retry_superseded else row['seq'])
            previous = self.relay_state(sid)
            old_state = json.loads(previous['state']) if previous else None
            effective = self.merge_public_state(saved, old_state) if old_state is not None else saved
            if retry_superseded and state['seq'] < effective['seq']:
                # A newer sync overtook this poll. Acknowledge neither receipts nor signalling.
                return self.reply({'supersededSeq': effective['seq']})
            if state['seq'] == effective['seq'] and business_state(state) != business_state(effective):
                fail('相同序号的匿名状态内容不一致。', 409)
            if (state['roundId'] is not None and state['roundId'] == effective['roundId']
                    and state.get('noCardPolicy') != effective.get('noCardPolicy')):
                fail('当前轮次的未举卡规则不能改变。', 409)
            if (state['seq'] < effective['seq'] or state['generation'] < effective['generation']
                    or effective['ended'] and not state['ended']):
                fail('匿名课堂状态不能回退。', 409)
            if (state['questionType'] == effective['questionType'] == 'multiple'
                    and state['roundId'] is not None and state['roundId'] == effective['roundId']
                    and state['activeOption'] != effective['activeOption']
                    and (effective['roundStatus'] != 'collecting' or state['generation'] <= effective['generation'])):
                fail('多选切换收答项必须在采集中推进采集代次。', 409)
            if (state['source'], state['sourceId']) != (effective['source'], effective['sourceId']):
                if effective['roundStatus'] not in (None, 'closed') or state['generation'] <= effective['generation']:
                    fail('本轮设备切换须先同步已保存的暂停和切换记录。', 409)
            if row['ended_at'] is not None and not state['ended']:
                fail('已结束课堂不能恢复采集。', 409)
            if old_state is not None:
                if state['seq'] == old_state['seq'] and business_state(state) != business_state(old_state):
                    fail('相同序号的匿名状态内容不一致。', 409)
                if state['seq'] < old_state['seq'] or state['generation'] < old_state['generation'] or old_state['ended'] and not state['ended']:
                    fail('匿名课堂状态不能回退。', 409)
                if (state['source'], state['sourceId']) != (old_state['source'], old_state['sourceId']):
                    same_open_round = (state['roundId'] is not None and state['roundId'] == old_state['roundId']
                                       and old_state['roundStatus'] != 'closed')
                    if (old_state['roundStatus'] not in (None, 'closed')
                            and saved['seq'] <= old_state['seq']
                            or state['generation'] <= old_state['generation']):
                        fail('设备切换须先封存或暂停当前轮次，并推进采集代次。', 409)
                    if same_open_round and (saved['source'], saved['sourceId']) != (state['source'], state['sourceId']):
                        fail('本轮设备切换须先同步已保存的切换记录。', 409)
            last_poll = self.db.one('''SELECT MAX(r.polled_at) stamp FROM card_quiz_relay_states r
                JOIN card_quiz_sessions s ON s.id=r.session_id WHERE s.device_id=?''', (device['id'],))['stamp']
            if last_poll is not None and stamp - last_poll < 750:
                fail('设备轮询最多每 750 毫秒一次，请稍后重试。', 429)
            receipts = array(body.get('receipts'), 128, '设备回执')
            receipt_ids = []
            durable = []
            for receipt in receipts:
                obj(receipt, '设备回执')
                cid = identifier(receipt.get('id'))
                receipt_ids.append(cid)
                if ('result' in receipt) == ('error' in receipt) or set(receipt) - {'id', 'result', 'error'}:
                    fail('回执必须明确包含结果或错误。')
                if 'result' in receipt:
                    obj(receipt['result'], '回执结果')
                else:
                    string(receipt['error'], '回执错误', 2000)
                if len(dumps(receipt).encode('utf-8')) > MAX_RECEIPT_BYTES:
                    fail('单条设备回执最多 16 KiB。', 413)
                commands = self.db.all('''SELECT c.* FROM card_quiz_commands c JOIN card_quiz_pairs p ON p.id=c.pair_id
                    WHERE p.session_id=? AND p.device_id=? AND c.id=?''', (sid, device['id'], cid))
                if len(commands) != 1:
                    fail('回执命令不存在或编号不唯一。')
                command = commands[0]
                if 'result' in receipt:
                    result = receipt['result']
                    if set(result) != {'seq', 'status', 'state'} or result['status'] != 'confirmed':
                        fail('成功回执必须包含原序号和匿名确认状态。')
                    integer(result['seq'], '确认序号', 1, state['seq'])
                    result_state = self.validate_public(result['state'], row, saved=saved, historical=True)
                    if result_state['seq'] != result['seq'] or result_state['generation'] > state['generation']:
                        fail('成功回执序号或采集代次无效。', 409)
                    event = self.db.one('SELECT 1 FROM card_quiz_events WHERE session_id=? AND id=?', (sid, cid))
                    if event:
                        durable.append({'id': cid, 'fingerprint': command['value'], 'result': result})
                    else:
                        self.finish_command(command, result=result)
                else:
                    self.finish_command(command, error=receipt['error'])
            unique(receipt_ids, '回执编号')
            self.restore_receipts(row, durable, session=session)
            self.db.run('''INSERT INTO card_quiz_relay_states(session_id,state,last_seen,polled_at) VALUES(?,?,?,?)
                ON CONFLICT(session_id) DO UPDATE SET state=excluded.state,last_seen=excluded.last_seen,polled_at=excluded.polled_at''',
                        (sid, dumps(state), stamp, stamp))
            commands = self.pending_commands(state, stamp, invalidated=invalidated)
        self.drop_relay_pairs(invalidated)
        pairings = []
        for pair in self.db.all('SELECT * FROM card_quiz_pairs WHERE session_id=? AND revoked=0', (sid,)):
            claimed = self.live_pair(pair, stamp)
            pairings.append({'pairId': pair['id'], 'claimed': claimed,
                             'expiresAt': pair['expires_at'] if claimed else pair['code_expires_at']})
        try:
            preview = self.board_preview(state, body.get('preview'))
        except QuizError:
            # Optional signalling must never withhold already committed answer receipts.
            preview = None
        result = {'commands': commands, 'pairings': pairings}
        if preview is not None:
            result['preview'] = preview
        return self.reply(result)
