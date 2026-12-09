"""Relay hot paths and TURN lifecycle through isolated SQLite and HTTP fixtures."""
import asyncio
import json
import unittest
from unittest.mock import patch
from urllib.parse import parse_qs, urlencode, urlsplit

from aiohttp import ClientSession, web
from aiohttp.test_utils import TestServer

import app as service
import card_quiz_relay as relay_module
import card_quiz_turn as turn_module
from card_quiz_events import public_state
from card_quiz_models import QuizError, dumps
from test_card_quiz import PREFIX, CardQuizHttpCase


class RelayPerformanceTests(CardQuizHttpCase):
    @property
    def feature(self):
        return next(route.handler.__self__ for route in self.app.router.routes()
                    if route.resource.canonical == PREFIX + '/device/relay')

    async def board_poll(self, state, receipts=(), *, stamp):
        with patch.object(service, 'now_ms', return_value=stamp):
            return await self.api('POST', '/device/relay', {'sessionId': state['sessionId'], 'state': state,
                                                           'receipts': list(receipts)}, headers=self.dh)

    async def test_full_receipt_batch_reuses_snapshot_and_phone_queries_once(self):
        pair, previous, board = await self.active_pair()
        pid = pair['pairId']
        path = '/pairs/' + pid
        opened = self.advance(board, 'start_round')
        state = public_state(opened['session'], previous['className'])
        await self.sync(opened)
        stamp = service.now_ms() + 1000
        self.db.run('UPDATE card_quiz_pairs SET activated=0 WHERE id=?', (pid,))
        self.db.run('UPDATE card_quiz_sessions SET public_state=NULL WHERE id=?', (state['sessionId'],))

        statements = []
        self.db.db.set_trace_callback(statements.append)
        try:
            await self.board_poll(state, stamp=stamp)
            commands = [self.command(pair, id=f'answer-{n:03}', action='answer', roundId=state['roundId'],
                                     generation=state['generation'], payload={'cardNumber': 1, 'option': 'AB'[n % 2]})
                        for n in range(128)]
            opening = self.feature.session_row(state['sessionId'])['raw_value']
            with patch.object(service, 'now_ms', return_value=stamp):
                with patch.object(relay_module, 'json', wraps=json) as decoder:
                    self.assertEqual((await self.api('POST', path + '/commands', commands[0]))['status'], 'pending')
                self.assertEqual([call.args[0] for call in decoder.loads.call_args_list].count(opening), 1)
                for command in commands[1:]:
                    self.assertEqual((await self.api('POST', path + '/commands', command))['status'], 'pending')
            operations = [{'action': 'answer', 'command': command, 'id': command['id']} for command in commands]
            start = state['seq'] + 1
            middle = self.journal(operations[:64], base=opened['session'])
            await self.sync(self.batch(middle, start))
            complete = self.journal(operations, base=opened['session'])
            receipts = []
            for key, item in complete['receipts'].items():
                result = item['result']
                result['state']['className'] = state['className']
                receipts.append({'id': key, 'result': result})
            self.assertEqual(len(receipts), 128)
            self.db.run('UPDATE card_quiz_sessions SET public_state=NULL WHERE id=?', (state['sessionId'],))
            raw = self.feature.session_row(state['sessionId'])['raw_value']
            old = self.feature.relay_state(state['sessionId'])['state']
            with patch.object(relay_module, 'json', wraps=json) as decoder:
                await self.board_poll(public_state(complete['session'], state['className']), receipts, stamp=stamp + 1000)
            decoded = [call.args[0] for call in decoder.loads.call_args_list]
            self.assertEqual((decoded.count(raw), decoded.count(old)), (1, 1))
            activations = [sql for sql in statements if 'SET activated=1' in sql]
            self.assertEqual(len(activations), 1)

            statements.clear()
            ids = [command['id'] for command in reversed(commands)]
            query = urlencode([('commandId', cid) for cid in ids])
            with patch.object(service, 'now_ms', return_value=stamp + 1000):
                result = await self.api('GET', path + '?' + query)
                await self.api('GET', path + '/commands/' + ids[0], status=429)
            self.assertEqual([receipt['id'] for receipt in result['receipts']], ids)
            self.assertEqual({receipt['status'] for receipt in result['receipts']}, {'confirmed'})
            lookups = [sql for sql in statements if sql.startswith('SELECT') and 'FROM card_quiz_commands' in sql]
            self.assertEqual(len(lookups), 1)
            self.assertIn('id IN (', lookups[0])
            self.assertFalse(any(sql.lstrip().upper().startswith(('UPDATE', 'INSERT', 'DELETE')) for sql in statements))
        finally:
            self.db.db.set_trace_callback(None)

    async def test_summary_uses_live_class_name_and_legacy_snapshot_is_decoded_once(self):
        pair, state, board = await self.active_pair()
        sid = state['sessionId']
        row = self.feature.session_row(sid)
        summary = dict(state)
        del summary['className']
        self.db.run('UPDATE card_quiz_sessions SET public_state=? WHERE id=?', (dumps(summary), sid))
        self.db.run('UPDATE classes SET name=? WHERE id=?', ('高一（改名）班', self.cid))
        path = '/pairs/' + pair['pairId']
        stamp = service.now_ms()
        with patch.object(relay_module, 'json', wraps=json) as decoder:
            with patch.object(service, 'now_ms', return_value=stamp):
                cached = await self.api('GET', path)
        self.assertEqual(cached['state'], {**state, 'className': '高一（改名）班'})
        self.assertNotIn(row['raw_value'], [call.args[0] for call in decoder.loads.call_args_list])

        self.db.run('UPDATE card_quiz_sessions SET public_state=NULL WHERE id=?', (sid,))
        with patch.object(relay_module, 'json', wraps=json) as decoder:
            with patch.object(service, 'now_ms', return_value=stamp + 1000):
                self.assertEqual(await self.api('GET', path), cached)
            legacy = self.feature.session_row(sid)
            del legacy['public_state']
            self.assertEqual(self.feature.effective_state(legacy, session=board['session'])[0], cached['state'])
        self.assertEqual([call.args[0] for call in decoder.loads.call_args_list].count(row['raw_value']), 1)

    async def test_command_body_cannot_outlive_pair_and_other_pair_receipts_stay_scoped(self):
        pair, state, _ = await self.active_pair()
        path = '/pairs/' + pair['pairId']
        old = self.command(pair, id='first-pair')
        await self.api('POST', path + '/commands', old)
        with patch.object(self.feature, 'body') as read_body:
            await self.api('POST', path + '/commands', old, status=403,
                           headers={**self.admin, 'X-CSRF-Token': 'invalid'})
            read_body.assert_not_called()

        waiting, release = asyncio.Event(), asyncio.Event()
        body = self.feature.body

        async def delayed_body(request, *args, **kwargs):
            value = await body(request, *args, **kwargs)
            if request.path == PREFIX + path + '/commands':
                waiting.set()
                await release.wait()
            return value

        with patch.object(self.feature, 'body', side_effect=delayed_body):
            command = asyncio.create_task(self.api('POST', path + '/commands', self.command(pair), status=403))
            try:
                await asyncio.wait_for(waiting.wait(), 5)
                replacement = await self.api('POST', '/device/pair', {'sessionId': state['sessionId']}, headers=self.dh)
            finally:
                release.set()
                self.assertEqual((await command)['code'], 'pair_invalid')
        self.assertIsNone(self.db.one('SELECT id FROM card_quiz_commands WHERE id=?', ('command-1',)))

        await self.api('POST', '/pair', {'code': replacement['code']})
        new_path = '/pairs/' + replacement['pairId']
        state = {**state, 'sourceId': replacement['pairId'], 'generation': state['generation'] + 1, 'seq': state['seq'] + 1}
        await self.board_poll(state, stamp=service.now_ms() + 1000)
        await self.api('POST', new_path + '/commands', self.command(replacement, generation=state['generation']))
        result = await self.api('GET', new_path + '?commandId=first-pair&commandId=command-1')
        self.assertEqual(result['receipts'], [{'id': 'command-1', 'status': 'pending'}])

    async def test_cancel_clears_prewarm_after_commit_and_expiry_clears_phone_limits(self):
        await self.initialize()
        await self.sync(self.session(ended=False))
        turn = self.feature.preview_turn
        turn.endpoint = 'https://turn-fixture.invalid'
        gate = asyncio.Event()

        async def issue():
            await gate.wait()
            return {'board': [{'urls': 'turn:fixture.invalid'}]}

        mobile = {'X-ICeClass-Scanner': 'd' * 64}
        request = {'sessionId': 'session-1', 'quickScan': True}
        with patch.object(turn, 'issue', side_effect=issue):
            try:
                offer = await self.api('POST', '/device/pair', request, headers=self.dh)
                pid = offer['pairId']
                invite = {'invite': parse_qs(urlsplit(offer['url']).fragment)['scan'][0]}
                await self.api('POST', '/scan', invite, headers=mobile)
                self.assertIsNone((await self.api('GET', '/pairs/' + pid, headers=mobile))['state'])
                issuing = turn.tasks[pid]

                run = self.db.run

                def fail_insert(sql, params=()):
                    if 'INSERT INTO card_quiz_pairs' in sql:
                        raise QuizError('测试回滚', 409)
                    return run(sql, params)

                with patch.object(self.db, 'run', side_effect=fail_insert):
                    await self.api('POST', '/device/pair', request, status=409, headers=self.dh)
                self.assertFalse(self.db.one('SELECT revoked FROM card_quiz_pairs WHERE id=?', (pid,))['revoked'])
                self.assertIn(pid, self.feature._phone_polls)
                self.assertIs(turn.tasks[pid], issuing)

                await self.api('POST', '/device/pair/cancel', {'sessionId': request['sessionId'], 'pairId': pid},
                               headers=self.dh)
                self.assertNotIn(pid, self.feature._phone_polls)
                self.assertNotIn(pid, turn.tasks)
                gate.set()
                await issuing
                self.assertNotIn(pid, turn.expiry)

                offer = await self.api('POST', '/device/pair', request, headers=self.dh)
                pid = offer['pairId']
                invite = {'invite': parse_qs(urlsplit(offer['url']).fragment)['scan'][0]}
                await self.api('POST', '/scan', invite, headers=mobile)
                await self.api('GET', '/pairs/' + pid, headers=mobile)
                with patch.object(service, 'now_ms', return_value=offer['expiresAt']):
                    await self.api('GET', '/pairs/' + pid, status=403, headers=mobile)
                self.assertNotIn(pid, self.feature._phone_polls)
                self.assertNotIn(pid, turn.tasks)
            finally:
                gate.set()

    async def test_sync_source_switch_clears_preview_only_after_commit(self):
        pair, previous, board = await self.active_pair()
        pid = pair['pairId']
        opened = self.advance(board, 'start_round')
        await self.sync(opened)
        state = public_state(opened['session'], previous['className'])
        offer = {'id': 'preview-1', 'offer': 'v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n'}
        stamp = service.now_ms() + 1000
        with patch.object(service, 'now_ms', return_value=stamp):
            await self.api('POST', '/device/relay', {'sessionId': state['sessionId'], 'state': state,
                                                     'receipts': [], 'preview': offer}, headers=self.dh)
            await self.api('GET', '/pairs/' + pid + '?preview=open')
        timer = self.feature.preview_offers[state['sessionId']]['timer']
        turn = self.feature.preview_turn
        turn.endpoint = 'https://turn-fixture.invalid'
        with patch.object(turn, 'issue', return_value={'board': [{'urls': 'turn:fixture.invalid'}]}):
            turn.servers(pid, 'board', prepare=True)
            await turn.tasks[pid]

        closed = self.advance(opened, 'end_round')
        await self.sync(closed)
        handoff = self.advance(closed, 'set_source', {'source': 'board', 'sourceId': 'board'})
        receipt = {'id': 'not-a-recorded-event', 'fingerprint': '{}', 'result': {}}
        failed = await self.sync({**handoff, 'receipts': [receipt]}, 409)
        self.assertIn('持久化事件证明', failed['error'])
        self.assertFalse(self.db.one('SELECT revoked FROM card_quiz_pairs WHERE id=?', (pid,))['revoked'])
        self.assertFalse(timer.cancelled())
        self.assertIn(pid, turn.tasks)
        self.assertIn(pid, self.feature._phone_polls)

        await self.sync(handoff)
        self.assertTrue(self.db.one('SELECT revoked FROM card_quiz_pairs WHERE id=?', (pid,))['revoked'])
        self.assertNotIn(state['sessionId'], self.feature.preview_offers)
        self.assertTrue(timer.cancelled())
        self.assertNotIn(pid, turn.tasks)
        self.assertNotIn(pid, self.feature._phone_polls)

    def test_phone_poll_limit_bounds_memory_without_evicting_live_pairs(self):
        with patch.object(relay_module, 'MAX_PHONE_POLLS', 2):
            self.feature.phone_poll('one', 10)
            self.feature.phone_poll('two', 500)
            with self.assertRaises(QuizError) as busy:
                self.feature.phone_poll('three', 1009)
            self.assertEqual(busy.exception.status, 429)
            self.assertEqual(list(self.feature._phone_polls), ['one', 'two'])
            self.feature.phone_poll('three', 1010)
            self.assertEqual(list(self.feature._phone_polls), ['two', 'three'])

    async def test_app_cleanup_cancels_offer_timer_and_clears_phone_limits(self):
        pair, _, board = await self.active_pair()
        opened = self.advance(board, 'start_round')
        state = public_state(opened['session'], '高一（1）班')
        timer_offer = {'id': 'shutdown-preview', 'offer': 'v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n'}
        self.feature.board_preview(state, timer_offer)
        self.feature.phone_poll(pair['pairId'], service.now_ms())
        feature = self.feature
        timer = feature.preview_offers[state['sessionId']]['timer']
        await self.client.close()
        self.assertTrue(timer.cancelled())
        self.assertFalse(feature.preview_offers or feature._phone_polls)
        self.assertTrue(feature.preview_turn.closed)


class TurnLifecycleTests(unittest.IsolatedAsyncioTestCase):
    async def test_reuses_session_refreshes_credentials_and_waits_for_background_deletion(self):
        rooms = {}
        deletions = []
        removing, release = asyncio.Event(), asyncio.Event()

        async def register(request):
            room = await request.json()
            rooms[room['id']] = room
            return web.json_response({'iceServers': [{'credential': room['viewerKey']}]})

        async def phone(request):
            room = rooms[request.query['room']]
            self.assertEqual(request.query['join'], room['joinKey'])
            return web.json_response({'iceServers': [{'credential': room['joinKey']}]})

        async def delete(request):
            room = rooms[request.match_info['room']]
            self.assertEqual(request.headers['Authorization'], 'Bearer ' + room['viewerKey'])
            deletions.append(room['id'])
            removing.set()
            await release.wait()
            return web.Response(status=204)

        booth = web.Application()
        booth.add_routes([web.post('/api/rooms', register), web.get('/api/phone', phone),
                         web.delete('/api/rooms/{room}', delete)])
        async with TestServer(booth) as server:
            turn = turn_module.PreviewTurn('https://turn-fixture.invalid')
            turn.endpoint = str(server.make_url('')).rstrip('/')
            expired, discard = asyncio.Event(), turn.discard

            def notify_expiry(pair_id):
                discard(pair_id)
                expired.set()

            with patch.object(turn_module, 'ClientSession', wraps=ClientSession) as make_client:
                try:
                    with patch.object(turn_module, 'CACHE_SECONDS', 0), patch.object(turn, 'discard', notify_expiry):
                        self.assertIsNone(turn.servers('phone-pair', 'board', prepare=True))
                        first = await asyncio.wait_for(asyncio.shield(turn.tasks['phone-pair']), 2)
                        await asyncio.wait_for(removing.wait(), 2)
                        await asyncio.wait_for(expired.wait(), 2)
                    self.assertEqual(turn.servers('phone-pair', 'phone'), [])
                    self.assertIsNone(turn.servers('phone-pair', 'board', prepare=True))
                    second = await asyncio.wait_for(asyncio.shield(turn.tasks['phone-pair']), 2)
                    self.assertNotEqual(first, second)
                    self.assertEqual(turn.servers('phone-pair', 'board', prepare=True), second['board'])
                    self.assertEqual(turn.servers('phone-pair', 'phone'), second['phone'])
                    self.assertNotEqual(second['board'], second['phone'])
                    make_client.assert_called_once()
                    client = turn.client
                    closing = asyncio.create_task(turn.close(None))
                    await asyncio.sleep(0)
                    self.assertFalse(closing.done())
                    release.set()
                    await asyncio.wait_for(closing, 2)
                finally:
                    release.set()
                    await turn.close(None)
            self.assertTrue(client.closed)
            self.assertCountEqual(deletions, rooms)
            self.assertFalse(turn.tasks or turn.expiry or turn.issuing or turn.deleting)
