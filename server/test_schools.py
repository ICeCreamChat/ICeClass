import asyncio
import json
import sqlite3
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

from aiohttp import WSMsgType
from aiohttp.test_utils import TestClient, TestServer

import app as service
from banban_agent import BanbanAgent
from test_app import ServerTestCase


class SchoolPlatformTest(ServerTestCase):
    async def prepare_operation(self, action, payload):
        return await self.json_request('POST', '/api/banban/operations', {
            'kind': 'platform', 'args': {'operation': action, 'payload': payload},
        }, csrf=True)

    async def confirm_operation(self, operation):
        return await self.json_request('POST', f"/api/banban/operations/{operation['id']}/confirm",
                                       {'confirmed': True}, csrf=True)

    async def switch(self, code):
        response, data = await self.json_request('PUT', '/api/schools/current', {'code': code}, csrf=True)
        self.assertEqual(response.status, 200, data)
        self.assertNotEqual(data['csrfToken'], self.csrf)
        self.csrf = data['csrfToken']
        return data['school']

    async def create_school(self, code='maslg'):
        response, data = await self.json_request('POST', '/api/schools', {'name': '马鞍山市理工学校', 'code': code}, csrf=True)
        self.assertEqual(response.status, 201, data)
        return data['school']

    async def class_list(self):
        response, data = await self.json_request('GET', '/api/classes')
        self.assertEqual(response.status, 200, data)
        return data['classes']

    async def create_class(self, name, grade=None):
        response, data = await self.json_request('POST', '/api/classes', {'name': name, 'grade': grade}, csrf=True)
        self.assertEqual(response.status, 201, data)
        return data

    async def test_banban_creates_school_from_a_secondary_school_and_creates_its_class(self):
        await self.bootstrap_and_login()
        await self.create_class('汽修一班')
        await self.create_school()
        await self.switch('maslg')
        _, catalog = await self.json_request('GET', '/api/banban/operations/catalog')
        self.assertIn('schools', {item['id'] for item in catalog['resources']})
        self.assertTrue({'school.create', 'school.switch'} <= {item['id'] for item in catalog['business']})
        response, operation = await self.prepare_operation('school.create', {'name': '含山县第三中学', 'schoolCode': 'MASHs3'})
        self.assertEqual((response.status, operation['status']), (200, 'awaiting_confirmation'))
        self.assertEqual(operation['parameters']['schoolCode'], 'mashs3')
        self.assertIsNone(self.app[service.PLATFORM_KEY].school('mashs3'))
        _, created = await self.confirm_operation(operation)
        self.assertEqual((created['status'], created['result']['school']),
                         ('succeeded', {'schoolCode': 'mashs3', 'name': '含山县第三中学'}))
        self.assertNotIn('csrfToken', json.dumps(created))
        _, pending = await self.prepare_operation('class.create', {'name': '旧确认卡'})
        _, operation = await self.prepare_operation('school.switch', {'schoolCode': 'mashs3'})
        _, switched = await self.confirm_operation(operation)
        self.assertEqual(switched['status'], 'succeeded')
        self.assertNotIn('csrfToken', json.dumps(switched))
        stale = await self.client.post(f"/api/banban/operations/{pending['id']}/confirm", json={'confirmed': True},
                                       headers={**self.headers(csrf=True), 'X-ICeClass-School': 'maslg'})
        self.assertEqual(stale.status, 409)
        _, session = await self.json_request('GET', '/api/session')
        self.csrf = session['user']['csrfToken']
        self.assertEqual(session['user']['school']['code'], 'mashs3')
        _, operation = await self.prepare_operation('class.create', {'name': '汽修一班'})
        self.assertEqual(operation['school']['schoolCode'], 'mashs3')
        self.assertEqual((await self.confirm_operation(operation))[1]['status'], 'succeeded')
        self.assertEqual([row['name'] for row in await self.class_list()], ['汽修一班'])
        await self.switch('maslg')
        self.assertEqual((await self.confirm_operation(pending))[0].status, 403)
        self.assertEqual(await self.class_list(), [])
        await self.switch('mas22')
        self.assertEqual([row['name'] for row in await self.class_list()], ['汽修一班'])

    async def test_banban_switch_returns_receipt_and_stops_the_old_turn(self):
        await self.bootstrap_and_login()
        await self.create_school()
        await self.json_request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'}, csrf=True)
        calls = [('school.switch', {'schoolCode': 'maslg'}), ('class.create', {'name': '错误学校班级'})]

        async def provider(_agent, _cfg, messages, allow_tools=True):
            self.assertEqual(messages[-1]['role'], 'user')
            yield {'tool_calls': [{'index': index, 'id': str(index), 'function': {
                'name': 'operate_platform', 'arguments': json.dumps({'operation': name, 'payload': payload}),
            }} for index, (name, payload) in enumerate(calls)]}

        events = []
        with patch.object(BanbanAgent, 'provider', provider):
            async with asyncio.timeout(5):
                response = await self.client.post('/api/banban/chat/stream', json={'message': '请切换到理工学校'},
                                                  headers=self.headers(csrf=True))
                async for line in response.content:
                    event = json.loads(line)
                    events.append(event)
                    if event['type'] == 'operation' and event['operation']['status'] == 'awaiting_confirmation':
                        confirmed, result = await self.confirm_operation(event['operation'])
                        self.assertEqual((confirmed.status, result['status']), (200, 'succeeded'))
        self.assertEqual([event['operation']['action'] for event in events if event['type'] == 'operation'],
                         ['school.switch', 'school.switch'])
        self.assertEqual(events[-1]['type'], 'done', events)
        self.assertIn('maslg', events[-1]['message']['content'])
        self.assertEqual(await self.class_list(), [])
        _, session = await self.json_request('GET', '/api/session')
        self.csrf = session['user']['csrfToken']
        await self.switch('mas22')
        self.assertEqual(await self.class_list(), [])

    async def test_banban_continues_a_confirmed_task_once_in_the_target_school(self):
        await self.bootstrap_and_login()
        created, _ = await self.json_request('POST', '/api/schools', {
            'code': 'mashs3', 'name': '含山县第三中学'}, csrf=True)
        self.assertEqual(created.status, 201)
        _, switch = await self.prepare_operation('school.switch', {
            'schoolCode': 'mashs3', 'continueTask': '创建汽修一班'})
        self.assertEqual(switch['parameters']['continueTask'], '创建汽修一班')
        url = '/api/banban/operations/school-continuation'
        body = {'operationId': switch['id']}
        self.assertEqual((await self.json_request('POST', url, body, csrf=True))[0].status, 400)
        _, receipt = await self.confirm_operation(switch)
        self.assertIs(receipt['result']['continuationReady'], True)
        self.assertEqual((await self.json_request('POST', url, body, csrf=True))[0].status, 403)
        _, session = await self.json_request('GET', '/api/session')
        self.csrf = session['user']['csrfToken']
        consumed, task = await self.json_request('POST', url, body, csrf=True)
        self.assertEqual(consumed.status, 200, task)
        self.assertEqual(task, {'message': '创建汽修一班', 'canResume': False})
        self.assertEqual((await self.json_request('POST', url, body, csrf=True))[0].status, 400)
        self.assertEqual(await self.class_list(), [])
        await self.json_request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'}, csrf=True)

        async def provider(_agent, _cfg, messages, allow_tools=True):
            if messages[-1]['role'] == 'user':
                yield {'tool_calls': [{'index': 0, 'id': 'create-target-class', 'function': {
                    'name': 'operate_platform', 'arguments': json.dumps({
                        'operation': 'class.create', 'payload': {'name': '汽修一班'}})
                }}]}
            else:
                yield {'text': '已创建汽修一班。'}

        async with asyncio.timeout(5):
            with patch.object(BanbanAgent, 'provider', provider):
                response = await self.client.post('/api/banban/chat/stream', json=task, headers=self.headers(csrf=True))
                async for line in response.content:
                    event = json.loads(line)
                    operation = event.get('operation', {})
                    if operation.get('status') == 'awaiting_confirmation':
                        self.assertEqual(operation['school']['schoolCode'], 'mashs3')
                        self.assertEqual(await self.class_list(), [])
                        self.assertEqual((await self.confirm_operation(operation))[1]['status'], 'succeeded')
                self.assertEqual(event['type'], 'done')
        self.assertEqual([row['name'] for row in await self.class_list()], ['汽修一班'])
        await self.switch('mas22')
        self.assertEqual(await self.class_list(), [])

    async def test_new_school_and_presets_are_independent(self):
        await self.bootstrap_and_login(keep_presets=True)
        initial = await self.class_list()
        self.assertEqual([row['name'] for row in initial], [f'{grade}（{n}）班'
                         for grade, count in (('高一', 16), ('高二', 14), ('高三', 14)) for n in range(1, count + 1)])
        extra = await self.create_class('数学走班 A')
        self.assertEqual(len(await self.class_list()), 45)
        school = await self.create_school('MASLG')
        self.assertEqual(school['code'], 'maslg')
        response, _ = await self.json_request('POST', '/api/schools', {'name': '同码学校', 'code': 'maslg'}, csrf=True)
        self.assertEqual(response.status, 409)
        old_csrf = self.csrf
        self.assertEqual(await self.switch('maslg'), school)
        self.assertEqual(await self.class_list(), [])
        response = await self.client.get('/api/classes', headers={**self.headers(), 'X-ICeClass-School': 'mas22'})
        self.assertEqual(response.status, 409)
        self.assertEqual((await response.json())['code'], 'school_changed')
        headers = {**self.headers(), 'X-ICeClass-School': 'mas22'}
        for path in ('/api/session', '/api/reading/export?format=xlsx', '/api/history/export',
                     '/api/card-quiz/classes/' + extra['id'] + '/students'):
            response = await self.client.get(path, headers=headers)
            self.assertEqual(response.status, 409, path)
        response = await self.client.get('/api/card-quiz/images/any?school=mas22', headers=self.headers())
        self.assertEqual(response.status, 409)
        response = await self.client.post('/api/classes', json={'name': '旧页提交'}, headers={**self.headers(), 'X-CSRF-Token': old_csrf})
        self.assertEqual(response.status, 403)
        self.assertNotEqual((await self.create_class('数学走班 A', '2026 级'))['id'], extra['id'])
        response, data = await self.json_request('GET', '/api/session')
        self.assertEqual(data['user']['school'], school)
        await self.switch('mas22')
        self.assertIn(extra['id'], {row['id'] for row in await self.class_list()})
        self.assertEqual(len(await self.class_list()), 45)

    async def test_staff_and_student_login_are_school_scoped(self):
        await self.bootstrap_and_login()
        school = await self.create_school()

        async def prepare_accounts():
            cid = (await self.create_class('高一（1）班'))['id']
            response, data = await self.json_request('POST', '/api/teachers', {
                'username': 'schoolstaff', 'displayName': '学校老师', 'role': 'teacher',
                'password': 'TeacherPassword123', 'classIds': [cid],
            }, csrf=True)
            self.assertEqual(response.status, 201, data)
            path = f'/api/card-quiz/classes/{cid}/students/number-cards'
            response, data = await self.json_request('POST', path, {
                'revision': 0, 'rosterRevision': 0, 'cardRevision': 0, 'firstNumber': 1, 'lastNumber': 1,
            }, csrf=True)
            self.assertEqual(response.status, 200, data)
            return cid, data['credentials'][0]

        first_id, first_card = await prepare_accounts()
        await self.switch(school['code'])
        second_id, second_card = await prepare_accounts()
        self.assertEqual(first_card['username'], second_card['username'])
        self.assertEqual(second_card['schoolCode'], school['code'])
        for code, cid, card in (('mas22', first_id, first_card), ('maslg', second_id, second_card)):
            response = await self.client.post('/api/auth/login', json={
                'schoolCode': code, 'username': 'schoolstaff', 'password': 'TeacherPassword123',
            })
            self.assertEqual(response.status, 200)
            tokens = (await response.json())['user']
            self.assertEqual(tokens['school']['code'], code)
            teacher = {'Cookie': response.headers['Set-Cookie'].split(';')[0], 'X-CSRF-Token': tokens['csrfToken']}
            response = await self.client.get('/api/classes', headers=teacher)
            self.assertEqual([row['id'] for row in (await response.json())['classes']], [cid])
            response = await self.client.put('/api/schools/current', json={'code': 'mas22'}, headers=teacher)
            self.assertEqual(response.status, 403)
            response = await self.client.post('/api/student/login', json={
                'schoolCode': code, 'username': card['username'], 'password': card['password'],
            })
            self.assertEqual(response.status, 200, await response.text())
            student = {'Cookie': response.headers['Set-Cookie'].split(';')[0]}
            response = await self.client.get('/api/student/session', headers=student)
            self.assertEqual((await response.json())['student']['classId'], cid)
        response = await self.client.get('/student?school=maslg', headers={'Cookie': 'iceclass_student_session='}, allow_redirects=False)
        self.assertEqual(parse_qs(urlsplit(response.headers['Location']).query), {'login': ['student'], 'school': ['maslg']})

    async def test_binding_is_scoped_with_custom_grades_and_survives_restart(self):
        old_board = await self.enroll_test_device()
        original_code = 'OLD-BOARD-123'
        response, _ = await self.json_request('POST', '/api/enrollment/school-code', {'code': original_code}, csrf=True)
        self.assertEqual(response.status, 200)
        await self.create_school()
        await self.switch('maslg')
        room = await self.create_class('汽修一班', '2026 级')
        stopped = await self.create_class('临时走班')
        await self.json_request('PATCH', '/api/classes/' + stopped['id'], {'enabled': False}, csrf=True)
        response, _ = await self.json_request('POST', '/api/enrollment/school-code', {'code': original_code}, csrf=True)
        self.assertEqual(response.status, 409)
        response, binding = await self.json_request('POST', '/api/enrollment/school-code', {'validDays': 1}, csrf=True)
        self.assertEqual(response.status, 200, binding)
        code = binding['code']
        for fixed in ('MAS22', 'MAS-LG'):
            self.assertEqual((await self.client.post('/api/device/enrollment/classes', json={'code': fixed})).status, 403)
            self.assertEqual((await self.client.post('/api/device/enroll', json={'code': fixed})).status, 403)
        response = await self.client.post('/api/device/enrollment/classes', json={'code': code})
        self.assertEqual(await response.json(), {'school': {'code': 'maslg', 'name': '马鞍山市理工学校'}, 'classes': [room]})
        for token, cid in ((code, old_board['classId']), (original_code, room['id']), (code, stopped['id'])):
            response = await self.client.post('/api/device/enroll', json={'code': token, 'classId': cid})
            self.assertEqual(response.status, 404)
        response = await self.client.post('/api/device/enroll', json={'code': code, 'classId': room['id']})
        self.assertEqual(response.status, 200, await response.text())
        board = await response.json()
        async with self.client.ws_connect('/ws/device?deviceId=' + board['deviceId'],
                                          headers={'Authorization': 'Bearer ' + board['deviceToken']}) as socket:
            self.assertEqual((await socket.receive_json())['className'], room['name'])
            shutting_down = asyncio.create_task(self.client.server.runner.shutdown())
            self.assertIn((await socket.receive(timeout=5)).type, (WSMsgType.CLOSE, WSMsgType.CLOSED))
            await shutting_down
        await self.client.close()
        self.app = service.create_app(Path(self.temp.name) / 'test.db')
        self.client = TestClient(TestServer(self.app))
        await self.client.start_server()
        _, session = await self.json_request('GET', '/api/session')
        self.assertEqual(session['user']['school']['code'], 'maslg')
        self.assertEqual(len(await self.class_list()), 2)
        for device in (board, old_board):
            headers = {'Authorization': 'Bearer ' + device['deviceToken']}
            response = await self.client.post('/api/reading/launch?deviceId=' + device['deviceId'], headers=headers)
            self.assertEqual(response.status, 200)
            self.assertEqual((await self.client.post('/api/reading/device/connect', json=await response.json())).status, 200)
            response = await self.client.get('/api/reading/device/settings')
            self.assertEqual((await response.json())['className'], device['className'])

    async def test_upgrade_preserves_legacy_class_binding_and_revokes_fixed_code(self):
        device = await self.enroll_test_device()
        old_class = device['classId']
        await self.client.close()
        path = Path(self.temp.name) / 'test.db'
        connection = sqlite3.connect(path)
        try:
            connection.execute('DROP TABLE schools')
            connection.execute('ALTER TABLE sessions DROP COLUMN active_school')
            connection.execute('ALTER TABLE classes DROP COLUMN grade')
            connection.execute('UPDATE classes SET name=? WHERE id=?', ('高一(1)班', old_class))
            connection.execute('INSERT INTO school_enrollment VALUES(1,?,?,?)',
                               (service.sha256('MAS22'), service.now_ms()+60000, service.now_ms()))
            connection.execute('PRAGMA user_version=0')
            connection.commit()
        finally:
            connection.close()
        self.app = service.create_app(path)
        self.client = TestClient(TestServer(self.app))
        await self.client.start_server()
        classes = await self.class_list()
        self.assertEqual(len(classes), 44)
        self.assertEqual(classes[0]['id'], old_class)
        response, result = await self.json_request('POST', '/api/classes/batch',
                                                    {'grade': '高一', 'start': 1, 'end': 16}, csrf=True)
        self.assertEqual(response.status, 200)
        self.assertEqual(result, {'created': [], 'skipped': 16})
        _, data = await self.json_request('GET', '/api/enrollment/school-code')
        self.assertFalse(data['enabled'])
        async with self.client.ws_connect('/ws/device?deviceId=' + device['deviceId'],
                                          headers={'Authorization': 'Bearer ' + device['deviceToken']}) as socket:
            self.assertEqual((await socket.receive_json())['className'], '高一(1)班')
