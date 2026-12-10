"""Monthly Banban admission limits use authenticated devices and accounts."""
import asyncio
import json
import sqlite3
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import patch

from aiohttp import TCPConnector, web
from aiohttp.test_utils import TestClient, TestServer

import app as service
from banban_agent import BanbanAgent
from test_app import ServerTestCase


class BanbanQuotaTest(ServerTestCase):
    async def asyncSetUp(self):
        self.env = patch.dict('os.environ', {'DEEPSEEK_API_KEY': ''})
        self.env.start()
        await super().asyncSetUp()
        self.device = await self.enroll_test_device()
        self.admin = self.headers(csrf=True)
        self.db = self.app[service.STORE_KEY]
        self.feature = next(r.handler.__self__ for r in self.app.router.routes()
                            if r.method == 'POST' and r.resource.canonical == '/api/banban/chat')
        response, teacher = await self.json_request('POST', '/api/teachers', {
            'username': 'quota-teacher', 'displayName': '额度教师', 'password': 'TeacherPassword123',
            'role': 'teacher', 'classIds': [self.device['classId']]}, csrf=True)
        self.assertEqual(response.status, 201, teacher)
        self.teacher_id = teacher['id']
        response = await self.client.post('/api/auth/login', json={
            'username': 'quota-teacher', 'password': 'TeacherPassword123'})
        identity = await response.json()
        self.teacher = {'Cookie': response.headers['Set-Cookie'].split(';', 1)[0],
                        'X-CSRF-Token': identity['user']['csrfToken']}
        self.classroom = {'Authorization': 'Bearer ' + self.device['deviceToken'],
                          'X-ICeClass-Device': self.device['deviceId'],
                          'X-ICeClass-Class': self.device['classId']}
        response = await self.client.get('/api/session', headers=self.classroom)
        self.classroom['X-CSRF-Token'] = (await response.json())['user']['csrfToken']

    async def asyncTearDown(self):
        await super().asyncTearDown()
        self.env.stop()

    async def request(self, method, path, body=None, headers=None):
        response = await self.client.request(method, path, json=body,
                                             headers=self.admin if headers is None else headers)
        data = await response.json() if response.content_type == 'application/json' else await response.text()
        return response, data

    async def policy(self, device=None, account=None, overrides=None):
        response, current = await self.request('GET', '/api/banban/quotas')
        self.assertEqual(response.status, 200, current)
        response, value = await self.request('PUT', '/api/banban/quotas', {
            'revision': current['revision'], 'deviceLimit': device, 'accountLimit': account,
            'overrides': overrides or []})
        self.assertEqual(response.status, 200, value)
        return value

    async def own(self, headers=None):
        response, quota = await self.request('GET', '/api/banban/quota', headers=headers)
        self.assertEqual(response.status, 200, quota)
        return quota

    async def chat(self, headers=None, stream=False, message='你好', **extra):
        response = await self.client.post('/api/banban/chat' + ('/stream' if stream else ''),
            json={'message': message, **extra}, headers=self.admin if headers is None else headers)
        if stream and response.status == 200:
            events = [json.loads(line) async for line in response.content if line.strip()]
            self.assertEqual(events[-1]['type'], 'done', events)
            return response, events
        return response, await response.json()

    async def test_only_superadmin_manages_policy_with_csrf_and_version_checks(self):
        response, initial = await self.request('GET', '/api/banban/quotas')
        self.assertEqual(response.status, 200, initial)
        self.assertIsNone(initial['deviceLimit'])
        self.assertIsNone(initial['accountLimit'])
        body = {'revision': initial['revision'], 'deviceLimit': 20, 'accountLimit': 30, 'overrides': []}
        response, _ = await self.request('PUT', '/api/banban/quotas', body,
                                        headers={'Cookie': self.admin['Cookie']})
        self.assertEqual(response.status, 403)
        for identity in (self.teacher, self.classroom, {}):
            for method in ('GET', 'PUT'):
                response, _ = await self.request(method, '/api/banban/quotas', body, identity)
                self.assertIn(response.status, (401, 403))
        response, principal = await self.request('POST', '/api/teachers', {
            'username': 'quota-principal', 'displayName': '校长', 'password': 'TeacherPassword123',
            'role': 'principal', 'classIds': []})
        self.assertEqual(response.status, 201, principal)
        response = await self.client.post('/api/auth/login', json={
            'username': 'quota-principal', 'password': 'TeacherPassword123'})
        principal = await response.json()
        principal_headers = {'Cookie': response.headers['Set-Cookie'].split(';', 1)[0],
                             'X-CSRF-Token': principal['user']['csrfToken']}
        for method in ('GET', 'PUT'):
            response, _ = await self.request(method, '/api/banban/quotas', body, principal_headers)
            self.assertEqual(response.status, 403)
        response, updated = await self.request('PUT', '/api/banban/quotas', body)
        self.assertEqual(response.status, 200, updated)
        response, _ = await self.request('PUT', '/api/banban/quotas', body)
        self.assertEqual(response.status, 409)
        _, preserved = await self.request('GET', '/api/banban/quotas')
        self.assertEqual(preserved['revision'], updated['revision'])
        self.assertEqual(preserved['deviceLimit'], 20)

    async def test_invalid_policy_is_rejected_without_partial_writes(self):
        current = await self.policy(device=5, account=6)
        body = {key: current[key] for key in ('revision', 'deviceLimit', 'accountLimit', 'overrides')}
        invalid = [dict(body, deviceLimit=value) for value in (-1, True, 1.5, '2', 1_000_001)]
        invalid += [dict(body, overrides=[{'kind': kind, 'id': ident, 'limit': limit}])
                    for kind, ident, limit in [('other', self.teacher_id, 2), ('account', 'missing', 2),
                                               ('device', self.device['deviceId'], False)]]
        invalid += [dict(body, revision=True), dict(body, unexpected=True),
                    dict(body, overrides=[{'kind': 'account', 'id': self.teacher_id, 'limit': 2}] * 2)]
        for value in invalid:
            response, data = await self.request('PUT', '/api/banban/quotas', value)
            self.assertEqual(response.status, 400, data)
        _, after = await self.request('GET', '/api/banban/quotas')
        self.assertEqual(after, current)

    async def test_both_chat_routes_share_device_budget_separate_from_teacher_account(self):
        await self.policy(device=2, account=1)
        response, data = await self.chat(self.classroom)
        self.assertEqual(response.status, 200, data)
        self.assertEqual(data['quota']['remaining'], 1)
        response, events = await self.chat(self.classroom, stream=True)
        self.assertEqual(events[0]['quota']['remaining'], 0)
        for stream in (False, True):
            response, data = await self.chat(self.classroom, stream=stream)
            self.assertEqual(response.status, 429, data)
            self.assertEqual(data['code'], 'banban_quota_exhausted')
            self.assertEqual(data['quota']['used'], 2)
            self.assertGreater(int(response.headers['Retry-After']), 0)
        self.assertEqual((await self.own(self.teacher))['used'], 0)
        response, _ = await self.chat(self.teacher, stream=True,
                                      voice={'mode': 'voice', 'deviceId': self.device['deviceId'],
                                             'classId': self.device['classId']})
        self.assertEqual(response.status, 200)
        response, data = await self.chat(self.teacher)
        self.assertEqual(response.status, 429, data)
        self.assertEqual((await self.own(self.teacher))['used'], 1)
        self.assertEqual((await self.own())['used'], 0)

    async def test_override_inherit_and_limit_changes_keep_monthly_used_count(self):
        await self.policy(account=0, overrides=[{'kind': 'account', 'id': self.teacher_id, 'limit': 2}])
        response, _ = await self.chat(self.teacher)
        self.assertEqual(response.status, 200)
        quota = await self.own(self.teacher)
        self.assertEqual((quota['used'], quota['remaining'], quota['source']), (1, 1, 'custom'))
        await self.policy(account=1)
        quota = await self.own(self.teacher)
        self.assertEqual((quota['used'], quota['remaining'], quota['source']), (1, 0, 'default'))
        await self.policy(account=0, overrides=[{'kind': 'account', 'id': self.teacher_id, 'limit': None}])
        response, _ = await self.chat(self.teacher)
        self.assertEqual(response.status, 200)
        quota = await self.own(self.teacher)
        self.assertEqual(quota['used'], 2)
        self.assertIsNone(quota['remaining'])

    async def test_concurrent_last_credit_is_admitted_once(self):
        await self.policy(account=1)
        results = await asyncio.gather(*(self.chat(self.teacher) for _ in range(4)))
        self.assertEqual(sorted(response.status for response, _ in results), [200, 429, 429, 429])
        self.assertEqual((await self.own(self.teacher))['used'], 1)

    async def test_month_rollover_is_beijing_midnight_including_new_year(self):
        from banban_quota import month_bounds
        before = int(datetime(2026, 12, 31, 15, 59, 59, tzinfo=timezone.utc).timestamp() * 1000)
        boundary = before + 1000
        self.assertEqual(month_bounds(before), ('2026-12', boundary))
        self.assertEqual(month_bounds(boundary)[0], '2027-01')
        await self.policy(account=1)
        with patch.object(self.feature.quotas, 'period', return_value=('2026-12', boundary)):
            self.assertEqual((await self.chat(self.teacher))[0].status, 200)
            self.assertEqual((await self.chat(self.teacher))[0].status, 429)
        with patch.object(self.feature.quotas, 'period', return_value=month_bounds(boundary)):
            self.assertEqual((await self.own(self.teacher))['used'], 0)
            self.assertEqual((await self.chat(self.teacher))[0].status, 200)
            self.assertEqual((await self.own(self.teacher))['used'], 1)

    async def test_standalone_operation_retry_and_confirmation_charge_once(self):
        await self.policy(account=1)
        body = {'kind': 'platform', 'args': {'operation': 'class.create', 'payload': {'name': '额度测试班'}},
                'requestKey': 'one-operation'}
        response, operation = await self.request('POST', '/api/banban/operations', body)
        self.assertEqual(response.status, 200, operation)
        self.assertEqual(operation['status'], 'awaiting_confirmation')
        response, repeated = await self.request('POST', '/api/banban/operations', body)
        self.assertEqual(response.status, 200, repeated)
        self.assertEqual(repeated['id'], operation['id'])
        for _ in range(2):
            response, result = await self.request('POST', '/api/banban/operations/' + operation['id'] + '/confirm',
                                                   {'confirmed': True})
            self.assertEqual(response.status, 200, result)
            self.assertEqual(result['status'], 'succeeded')
        self.assertEqual((await self.own())['used'], 1)
        response, blocked = await self.request('POST', '/api/banban/operations', dict(body, requestKey='second'))
        self.assertEqual(response.status, 429, blocked)
        self.assertEqual(blocked['code'], 'banban_quota_exhausted')

    async def test_failed_operation_registration_rolls_back_debit(self):
        await self.policy(account=1)
        self.db.run("""CREATE TRIGGER fixture_unavailable BEFORE INSERT ON banban_operations
            BEGIN SELECT RAISE(ABORT, 'fixture storage error'); END""")
        body = {'kind': 'platform', 'args': {'operation': 'class.create', 'payload': {'name': '存储测试班'}},
                'requestKey': 'fixture-operation'}
        response, _ = await self.request('POST', '/api/banban/operations', body)
        self.assertEqual(response.status, 500)
        self.assertEqual((await self.own())['used'], 0)
        self.assertIsNone(self.db.one('SELECT id FROM banban_operations WHERE request_key=?', (body['requestKey'],)))

        self.db.run('DROP TRIGGER fixture_unavailable')
        response, result = await self.request('POST', '/api/banban/operations', body)
        self.assertEqual(response.status, 200, result)
        self.assertEqual((await self.own())['used'], 1)

    async def test_failed_new_chat_registration_rolls_back_debit(self):
        await self.policy(account=1)
        self.db.run("""CREATE TRIGGER fixture_unavailable BEFORE INSERT ON banban_conversations
            BEGIN SELECT RAISE(ABORT, 'fixture storage error'); END""")
        response, _ = await self.chat(self.teacher, stream=True)
        self.assertEqual(response.status, 500)
        self.assertEqual((await self.own(self.teacher))['used'], 0)

        self.db.run('DROP TRIGGER fixture_unavailable')
        response, result = await self.chat(self.teacher, stream=True)
        self.assertEqual(response.status, 200, result)
        self.assertEqual((await self.own(self.teacher))['used'], 1)

    async def test_invalid_requests_and_history_do_not_consume_and_exhaustion_keeps_safety_paths(self):
        await self.policy(device=1, account=1)
        for stream in (True, False):
            response, _ = await self.chat(self.teacher, stream=stream, message='')
            self.assertEqual(response.status, 400)
        self.assertEqual((await self.own(self.teacher))['used'], 0)
        await self.chat(self.teacher, stream=True)
        for method, path, body in [('GET', '/api/banban/conversation', None),
                                   ('POST', '/api/banban/conversations', {}),
                                   ('POST', '/api/banban/chat/cancel', {})]:
            response, data = await self.request(method, path, body, self.teacher)
            self.assertLess(response.status, 300, data)
        self.assertEqual((await self.own(self.teacher))['used'], 1)
        response, _ = await self.chat(self.teacher)
        self.assertEqual(response.status, 429)
        response, context = await self.request('GET', '/api/banban/context', headers=self.teacher)
        self.assertEqual(response.status, 200, context)
        self.assertEqual(context['quota']['remaining'], 0)

    async def test_settings_and_usage_survive_server_restart(self):
        await self.policy(device=1, account=3)
        await self.chat(self.classroom)
        await self.client.close()
        self.app = service.create_app(Path(self.temp.name) / 'test.db')
        self.client = TestClient(TestServer(self.app))
        await self.client.start_server()
        quota = await self.own(self.classroom)
        self.assertEqual((quota['used'], quota['limit'], quota['remaining']), (1, 1, 0))
        response, data = await self.chat(self.classroom)
        self.assertEqual(response.status, 429, data)
        self.assertEqual((await self.own(self.teacher))['limit'], 3)

    async def test_two_devices_of_one_class_have_independent_quotas(self):
        await self.policy(device=1)
        self.assertEqual((await self.chat(self.classroom))[0].status, 200)
        _, code = await self.request('POST', f"/api/classes/{self.device['classId']}/enrollment-code", {})
        response, device = await self.request('POST', '/api/device/enroll', {
            'code': code['code'], 'deviceName': '第二台测试白板'})
        self.assertEqual(response.status, 200, device)
        headers = {'Authorization': 'Bearer ' + device['deviceToken'], 'X-ICeClass-Device': device['deviceId'],
                   'X-ICeClass-Class': device['classId']}
        _, identity = await self.request('GET', '/api/session', headers=headers)
        headers['X-CSRF-Token'] = identity['user']['csrfToken']
        self.assertEqual((await self.own(headers))['used'], 0)
        self.assertEqual((await self.chat(headers))[0].status, 200)
        self.assertEqual((await self.own(self.classroom))['used'], 1)

    async def test_a_chat_with_multiple_internal_operations_consumes_one_credit(self):
        from banban_agent import BanbanAgent
        await self.request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'})
        await self.policy(account=1)

        async def provider(agent, cfg, messages, allow_tools=True):
            if messages[-1]['role'] == 'user':
                yield {'tool_calls': [{'index': index, 'id': str(index), 'function': {
                    'name': 'operate_platform', 'arguments': json.dumps({
                        'operation': 'quiet.update', 'payload': {'periods': [
                            {'name': f'计次测试{index}', 'weekdays': [1], 'startTime': '08:00', 'endTime': '08:40'}]}})}} for index in range(2)]}
            else:
                yield {'text': '两次修改已完成。'}

        with patch.object(BanbanAgent, 'provider', provider):
            response, events = await self.chat(stream=True, message='连续修改两次禁言设置', voice={'mode': 'voice'})
        self.assertEqual(response.status, 200, events)
        operations = [event['operation'] for event in events if event['type'] == 'operation']
        self.assertEqual(len(operations), 2, events)
        self.assertTrue(all(item['status'] == 'succeeded' for item in operations), operations)
        self.assertIsNotNone(self.db.one('SELECT id FROM quiet_periods WHERE name=?', ('计次测试1',)))
        self.assertEqual((await self.own())['used'], 1)

    async def test_stream_failure_refunds_only_when_no_operation_was_saved(self):
        from banban_agent import BanbanAgent
        await self.request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'})
        await self.policy(account=1)

        async def provider(agent, cfg, messages, allow_tools=True):
            if messages[-1]['role'] == 'user' and messages[-1]['content'] == '更新禁言设置':
                yield {'tool_calls': [{'index': 0, 'id': 'quiet-update', 'function': {
                    'name': 'operate_platform', 'arguments': json.dumps({
                        'operation': 'quiet.update', 'payload': {'periods': [
                            {'name': '原回执保留', 'weekdays': [1], 'startTime': '08:00', 'endTime': '08:40'}]}})}}]}
            else:
                raise asyncio.TimeoutError

        with patch.object(BanbanAgent, 'provider', provider):
            for message, used in (('分析早读记录', 0), ('更新禁言设置', 1)):
                response, stream = await self.request('POST', '/api/banban/chat/stream', {
                    'message': message, 'voice': {'mode': 'voice'}})
                self.assertEqual(response.status, 200, stream)
                events = [json.loads(line) for line in stream.splitlines()]
                self.assertEqual(events[-1]['type'], 'error', events)
                self.assertEqual(events[-1]['quota']['used'], used)
                self.assertEqual((await self.own())['used'], used)
        self.assertIsNotNone(self.db.one('SELECT id FROM quiet_periods WHERE name=?', ('原回执保留',)))

    async def test_unexpected_stream_errors_refund_and_release_busy_state(self):
        await self.policy(account=1)
        for failure in (RuntimeError('fixture runtime error'), sqlite3.OperationalError('fixture database error')):
            with self.subTest(failure=type(failure).__name__), patch.object(BanbanAgent, 'run', side_effect=failure):
                response, stream = await self.request('POST', '/api/banban/chat/stream', {'message': '测试问题'})
                self.assertEqual(response.status, 200)
                event = json.loads(stream.splitlines()[-1])
                self.assertEqual(event['type'], 'error')
                self.assertEqual(event['quota']['used'], 0)
                self.assertNotIn('fixture', event['error'])
                self.assertFalse(self.feature.busy)
                self.assertEqual((await self.own())['used'], 0)

    async def test_prepare_disconnect_refunds_without_starting_work(self):
        await self.policy(account=1)
        prepare = web.StreamResponse.prepare

        async def disconnect(stream, request):
            if stream.content_type == 'application/x-ndjson':
                raise ConnectionResetError()
            return await prepare(stream, request)

        with patch.object(web.StreamResponse, 'prepare', disconnect), patch.object(BanbanAgent, 'run') as run:
            response, data = await self.request('POST', '/api/banban/chat/stream', {'message': '测试问题'})
        self.assertEqual(response.status, 503)
        self.assertEqual(data['quota']['used'], 0)
        run.assert_not_called()
        self.assertFalse(self.feature.busy)
        self.assertEqual((await self.own())['used'], 0)

    async def test_device_stop_refunds_only_without_saved_operation_and_refreshes_done_quota(self):
        await self.request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'})
        await self.policy(account=1)
        for saved in (False, True):
            with self.subTest(saved=saved):
                waiting = asyncio.Event()

                async def provider(agent, cfg, messages, allow_tools=True):
                    if saved and messages[-1]['role'] == 'user':
                        yield {'tool_calls': [{'index': 0, 'id': 'quiet-before-stop', 'function': {
                            'name': 'operate_platform', 'arguments': json.dumps({
                                'operation': 'quiet.update', 'payload': {'periods': [
                                    {'name': '停止前已保存', 'weekdays': [1], 'startTime': '08:00', 'endTime': '08:40'}]}})}}]}
                        return
                    waiting.set()
                    await asyncio.Future()

                voice = {'mode': 'voice', 'deviceId': self.device['deviceId'], 'classId': self.device['classId']}
                with patch.object(BanbanAgent, 'provider', provider):
                    async with self.client.post('/api/banban/chat/stream', headers=self.admin, json={
                            'message': '更新禁言设置' if saved else '说说今天的工作', 'voice': voice}) as stream:
                        self.assertEqual(stream.status, 200)
                        async with asyncio.timeout(5):
                            await waiting.wait()
                            path = '/api/receiver/computer/stop?deviceId=' + voice['deviceId']
                            response, value = await self.request('POST', path, {'classId': voice['classId']}, self.classroom)
                            self.assertEqual(response.status, 200, value)
                            self.assertEqual(value['cancelledTurns'], 1)
                            events = [json.loads(line) async for line in stream.content if line.strip()]
                self.assertEqual(events[-1]['type'], 'done', events)
                self.assertIn('已停止', events[-1]['message']['content'])
                self.assertEqual(events[-1]['quota']['used'], int(saved))
                self.assertEqual((await self.own())['used'], int(saved))
        self.assertIsNotNone(self.db.one('SELECT id FROM quiet_periods WHERE name=?', ('停止前已保存',)))

    async def test_client_disconnect_after_upstream_dispatch_retains_debit(self):
        await self.request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'})
        await self.policy(account=1)
        dispatched, release = asyncio.Event(), asyncio.Event()

        async def completion(request):
            await request.json()
            dispatched.set()
            await release.wait()
            return web.Response()

        upstream = web.Application()
        upstream.router.add_post('/chat/completions', completion)
        async with TestServer(upstream) as server:
            with patch('banban_agent.upstream_connector', side_effect=lambda: TCPConnector()), \
                    patch('banban_agent.completion_url', return_value=str(server.make_url('/chat/completions'))):
                stream = await self.client.post('/api/banban/chat/stream', headers=self.admin,
                                                json={'message': '说说今天的工作'})
                try:
                    async with asyncio.timeout(5):
                        await dispatched.wait()
                        stream.close()
                        while self.feature.busy:
                            await asyncio.sleep(.02)
                    self.assertEqual((await self.own())['used'], 1)
                finally:
                    stream.close()
                    release.set()

    async def test_client_disconnect_before_upstream_dispatch_refunds(self):
        await self.policy(account=1)
        started = asyncio.Event()

        async def wait_before_provider(*args):
            started.set()
            await asyncio.Future()

        with patch.object(BanbanAgent, 'run', wait_before_provider), patch.object(BanbanAgent, 'provider') as provider:
            async with self.client.post('/api/banban/chat/stream', headers=self.admin,
                                        json={'message': '说说今天的工作'}) as stream:
                async with asyncio.timeout(5):
                    await started.wait()
                    stream.close()
                    while self.feature.busy:
                        await asyncio.sleep(.02)
            provider.assert_not_called()
        self.assertEqual((await self.own())['used'], 0)

    async def test_unexpected_plain_chat_and_draft_errors_refund(self):
        await self.request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'})
        await self.policy(account=1)

        async def draft_provider(*args, **kwargs):
            yield {'text': '部分答案'}
            raise sqlite3.OperationalError('fixture draft storage error')

        with patch.object(self.feature, 'complete', side_effect=RuntimeError('fixture chat error')), \
                patch.object(BanbanAgent, 'provider', draft_provider):
            for path, body in (('/api/banban/chat', {'message': '说说今天的工作'}),
                               ('/api/banban/draft/correct', {'text': '草稿'})):
                with self.subTest(path=path):
                    response, data = await self.request('POST', path, body)
                    self.assertEqual(response.status, 500)
                    self.assertEqual(data['quota']['used'], 0)
                    self.assertNotIn('fixture', data['error'])
                    self.assertEqual((await self.own())['used'], 0)

    async def test_exhaustion_keeps_explicit_device_stop_available(self):
        ws = await self.client.ws_connect('/ws/device?deviceId=' + self.device['deviceId'],
            headers={'Authorization': 'Bearer ' + self.device['deviceToken']})
        await ws.receive_json()
        try:
            await self.policy(account=0)
            response, operation = await self.request('POST', '/api/banban/operations', {
                'kind': 'computer', 'args': {'action': 'stop', 'deviceId': self.device['deviceId'],
                                             'classId': self.device['classId']}})
            self.assertEqual(response.status, 200, operation)
            command = await ws.receive_json()
            self.assertEqual(command['parameters']['action'], 'stop')
            self.assertEqual((await self.own())['used'], 0)
        finally:
            await ws.close()

    async def test_quota_capability_confirmation_names_individual_targets(self):
        from teacher_capabilities import actions, reads
        self.assertEqual(actions(self.app)['banban.quotas.update'].roles, ('superadmin',))
        self.assertEqual(reads(self.app)['banban.quotas'].roles, ('superadmin',))
        _, current = await self.request('GET', '/api/banban/quotas')
        response, operation = await self.request('POST', '/api/banban/operations', {
            'kind': 'platform', 'args': {'operation': 'banban.quotas.update', 'payload': {
                'revision': current['revision'], 'deviceLimit': 5, 'accountLimit': None,
                'overrides': [{'kind': 'account', 'id': self.teacher_id, 'limit': 2}]}}})
        self.assertEqual(response.status, 200, operation)
        self.assertIn('额度教师', json.dumps(operation['parameters'], ensure_ascii=False))
        self.assertNotIn(self.teacher_id, json.dumps(operation['parameters']))
        response, result = await self.request('POST', '/api/banban/operations/' + operation['id'] + '/confirm',
                                               {'confirmed': True})
        self.assertEqual(response.status, 200, result)
        self.assertEqual(result['status'], 'succeeded')
        self.assertEqual((await self.own(self.teacher))['limit'], 2)
