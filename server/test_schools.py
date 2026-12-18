import asyncio
import json
import sqlite3
from contextlib import closing
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

from aiohttp import WSMsgType
from aiohttp.test_utils import TestClient, TestServer

import app as service
from banban import Banban
from banban_agent import BanbanAgent
from homework import defaults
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

    async def test_custom_grade_roles_are_scoped_to_their_school_and_exclude_archives(self):
        await self.bootstrap_and_login()
        first = await self.create_class('汽修一班', '2026 级')
        await self.create_school()
        await self.switch('maslg')
        own = await self.create_class('汽修一班', '2026 级')
        other = await self.create_class('融通一班', '初一')
        archive = await self.create_class('毕业留存班', '　 ')
        password = 'CustomGrade2026'

        async def create_staff(username, role, **assignment):
            response, result = await self.json_request('POST', '/api/teachers', {
                'username': username, 'displayName': username, 'password': password, 'role': role, **assignment,
            }, csrf=True)
            self.assertEqual(response.status, 201, result)
            return result['id']

        async def login_staff(username):
            response, result = await self.json_request('POST', '/api/auth/login', {
                'username': username, 'password': password, 'schoolCode': 'maslg',
            })
            self.assertEqual(response.status, 200, result)
            self.cookie = response.headers['Set-Cookie'].split(';', 1)[0]
            self.csrf = result['user']['csrfToken']
            return result['user']

        await create_staff('scope.director', 'director')
        await login_staff('scope.director')
        self.assertEqual({row['id']: row['managedGrade'] for row in await self.class_list()},
                         {own['id']: '2026 级', other['id']: '初一'})
        leader = await create_staff('scope.leader', 'grade_leader', grade=' 2026　级 ')
        await create_staff('scope.other', 'grade_leader', grade='初一')
        staff = await create_staff('scope.teacher', 'teacher', classIds=[own['id']])
        response, result = await self.json_request('GET', '/api/teachers')
        self.assertEqual(response.status, 200, result)
        self.assertTrue(next(row for row in result['teachers'] if row['id'] == leader)['canManage'])
        for invalid in ('　 ', '年' * 21, '初\x00一', 2026):
            response, result = await self.json_request('POST', '/api/teachers', {
                'username': 'scope.invalid', 'displayName': 'Fixture', 'password': password,
                'role': 'grade_leader', 'grade': invalid,
            }, csrf=True)
            self.assertEqual(response.status, 400, result)
        response, result = await self.json_request('POST', '/api/classes', {'name': '无年级归档'}, csrf=True)
        self.assertEqual(response.status, 403, result)
        response, result = await self.json_request('POST', '/api/classes/rename-batch', {
            'changes': [{'id': own['id'], 'name': own['name'], 'grade': ''}],
        }, csrf=True)
        self.assertEqual(response.status, 403, result)

        user = await login_staff('scope.leader')
        self.assertEqual(user['grade'], '2026 级')
        self.assertEqual({row['id'] for row in await self.class_list()}, {own['id']})
        for cid, expected in ((other['id'], 403), (archive['id'], 403), (first['id'], 404)):
            response, result = await self.json_request('PATCH', f'/api/classes/{cid}', {'enabled': False}, csrf=True)
            self.assertEqual(response.status, expected, result)
        response, result = await self.json_request('PATCH', f"/api/classes/{own['id']}", {'grade': '初一'}, csrf=True)
        self.assertEqual(response.status, 403, result)
        response, result = await self.json_request('PATCH', f'/api/teachers/{staff}', {'displayName': '本年级教师'}, csrf=True)
        self.assertEqual(response.status, 200, result)
        response, result = await self.json_request('POST', '/api/classes/batch', {'grade': '2026 级', 'start': 2, 'end': 2}, csrf=True)
        self.assertEqual(response.status, 200, result)
        self.assertEqual({row['grade'] for row in await self.class_list()}, {'2026 级'})
        response, result = await self.json_request('POST', '/api/classes/batch', {'grade': '初一', 'start': 2, 'end': 2}, csrf=True)
        self.assertEqual(response.status, 403, result)

    async def test_banban_identity_tracks_the_authenticated_school_in_both_chat_paths(self):
        await self.bootstrap_and_login()
        await self.create_school()
        attribution = '由马鞍山市第二十二中学数学学科的许斌老师开发'
        for code, expected in (('mas22', '服务于马鞍山市第二十二中学'), ('maslg', '当前服务于马鞍山市理工学校')):
            if code == 'maslg':
                await self.switch(code)
            request = {'message': '你是谁？', 'schoolName': '不可信的自报学校'}
            response, data = await self.json_request('POST', '/api/banban/chat', request, csrf=True)
            self.assertEqual(response.status, 200, data)
            stream = await self.client.post('/api/banban/chat/stream', json=request, headers=self.headers(csrf=True))
            self.assertEqual(stream.status, 200)
            self.assertIn(expected, data['answer'])
            self.assertIn(expected, await stream.text())
            if code == 'maslg':
                self.assertIn(attribution, data['answer'])
            self.assertIn('AI 建模社参与共建', data['answer'])

    async def test_banban_connected_identity_uses_bound_classroom_school_and_filters_wrong_attribution(self):
        await self.bootstrap_and_login()
        school = await self.create_school()
        await self.switch('maslg')
        room = await self.create_class('融通一班', '初一')
        response, data = await self.json_request('POST', '/api/teachers', {
            'username': 'fixture.head', 'displayName': 'Fixture', 'password': 'FixturePassword123',
            'role': 'teacher', 'classIds': [room['id']],
        }, csrf=True)
        self.assertEqual(response.status, 201, data)
        response, settings = await self.json_request('PUT', '/api/banban/settings', {
            'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only',
        }, csrf=True)
        self.assertEqual(response.status, 200, settings)
        response, binding = await self.json_request('POST', f"/api/classes/{room['id']}/enrollment-code", {}, csrf=True)
        self.assertEqual(response.status, 200, binding)
        response, board = await self.json_request('POST', '/api/device/enroll', {'code': binding['code'], 'deviceName': 'Fixture board'})
        self.assertEqual(response.status, 200, board)
        headers = {'Authorization': 'Bearer ' + board['deviceToken'], 'X-ICeClass-Device': board['deviceId'],
                   'X-ICeClass-Class': room['id']}
        await self.switch('mas22')
        response = await self.client.get('/api/session', headers={**headers, 'Cookie': self.cookie})
        session = (await response.json())['user']
        self.assertEqual(session['school']['code'], 'maslg')
        headers['X-CSRF-Token'] = session['csrfToken']
        prompts = []

        async def complete(_feature, _cfg, messages, *, school_name):
            prompts.append(messages)
            self.assertEqual(school_name, school['name'])
            return '我是班班。'

        async def provider(_agent, _cfg, messages, allow_tools=True):
            prompts.append(messages.copy())
            yield {'text': '我是班班，服务于马鞍山市第二十二中学。'}

        with patch.object(Banban, 'complete', complete), patch.object(BanbanAgent, 'provider', provider):
            for path in ('/api/banban/chat', '/api/banban/chat/stream'):
                response = await self.client.post(path, json={'message': '介绍一下你自己'}, headers=headers)
                self.assertEqual(response.status, 200, await response.text())
                if path.endswith('/stream'):
                    self.assertIn('当前服务于' + school['name'], await response.text())
        self.assertEqual(len(prompts), 2, prompts)
        for messages in prompts:
            system = '\n'.join(m['content'] for m in messages if m['role'] == 'system')
            context = messages[1]
            self.assertEqual(context['role'], 'user')
            self.assertIn('"currentSchoolName": "' + school['name'] + '"', context['content'])
            self.assertNotIn(school['name'], system)
            self.assertIn('由马鞍山市第二十二中学数学学科的许斌老师开发', system)
            self.assertEqual(messages[-1], {'role': 'user', 'content': '介绍一下你自己'})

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

    async def test_switch_school_keeps_notice_receipts_history_and_export_with_the_sending_school(self):
        original = await self.enroll_test_device()
        body = {'classId': original['classId'], 'text': '原校通知', 'quietAcknowledged': True,
                'operationId': 'same-request-number'}
        response, first = await self.json_request('POST', '/api/shouts', body, csrf=True)
        self.assertEqual(response.status, 202, first)
        self.assertEqual(first['status'], 'offline')
        await self.create_school()
        await self.switch('maslg')
        other = await self.create_class('高一（1）班')
        _, invite = await self.json_request('POST', f"/api/classes/{other['id']}/enrollment-code", {}, csrf=True)
        _, board = await self.json_request('POST', '/api/device/enroll', {'code': invite['code']})
        async with self.client.ws_connect('/ws/device?deviceId=' + board['deviceId'],
                                          headers={'Authorization': 'Bearer ' + board['deviceToken']}) as screen:
            self.assertEqual((await screen.receive_json(timeout=2))['classId'], other['id'])
            response, second = await self.json_request('POST', '/api/shouts',
                {**body, 'classId': other['id'], 'text': '分校通知'}, csrf=True)
            self.assertEqual(response.status, 202, second)
            self.assertEqual((await screen.receive_json(timeout=2))['message_id'], second['id'])
            await self.switch('mas22')
            await screen.send_json({'type': 'ack', 'message_id': second['id'], 'status': 'acknowledged'})
            await screen.send_json({'type': 'heartbeat'})
            self.assertEqual((await screen.receive_json(timeout=2))['type'], 'heartbeat_ack')

        async def check_history(expected_id, text, excluded, acknowledged):
            response, data = await self.json_request('GET', '/api/history')
            self.assertEqual(response.status, 200, data)
            self.assertEqual([item['id'] for item in data['history']], [expected_id])
            self.assertEqual(bool(data['history'][0]['acknowledged_at']), acknowledged)
            async with self.client.get('/api/history/export', headers=self.headers()) as export:
                self.assertEqual(export.status, 200)
                contents = await export.text()
                self.assertIn(text, contents)
                self.assertNotIn(excluded, contents)

        await check_history(first['id'], '原校通知', '分校通知', False)
        await self.switch('maslg')
        await check_history(second['id'], '分校通知', '原校通知', True)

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
        self.assertNotEqual(first_card['username'], second_card['username'])
        self.assertRegex(second_card['username'], r'^02[0-9]{2}10101$')
        self.assertEqual(second_card['schoolCode'], school['code'])
        self.assertEqual((second_card['schoolNo'], second_card['schoolName']), (2, school['name']))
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

    async def test_cross_school_reenrollment_registers_new_board_and_preserves_original(self):
        original = await self.enroll_test_device()
        old_headers = {'Authorization': 'Bearer ' + original['deviceToken']}
        await self.create_school()
        await self.switch('maslg')
        room = await self.create_class('职普融通2班', '2026 级')
        response, invitation = await self.json_request('POST', f"/api/classes/{room['id']}/enrollment-code", {}, csrf=True)
        self.assertEqual(response.status, 200)
        enroll = '/api/device/enroll'
        body = {'code': invitation['code'], 'deviceName': '跨校测试白板'}
        response = await self.client.post(enroll, headers=old_headers, json={**body, 'replaceDeviceId': original['deviceId']})
        self.assertEqual(response.status, 403)
        self.assertEqual((await response.json())['error'], '原设备与绑定码属于不同学校，请核对学校。')
        # The school mismatch must be reported before consuming the single-use code.
        response = await self.client.post(enroll, json=body)
        self.assertEqual(response.status, 200)
        current = await response.json()
        self.assertNotEqual(current['deviceId'], original['deviceId'])
        self.assertEqual(current['classId'], room['id'])
        self.assertTrue(current['deviceToken'].startswith('maslg.'))
        self.assertEqual((await self.client.post(enroll, json=body)).status, 404)
        for board in (original, current):
            async with self.client.ws_connect('/ws/device?deviceId=' + board['deviceId'],
                                              headers={'Authorization': 'Bearer ' + board['deviceToken']}) as socket:
                self.assertEqual((await socket.receive_json())['classId'], board['classId'])

    async def test_recover_consumed_secondary_school_invite_then_return_to_original_board(self):
        original = await self.enroll_test_device()
        await self.create_school()
        await self.switch('maslg')
        room = await self.create_class('演练二班', '2026 级')
        path = '/api/device/enroll'

        async def invite(cid):
            response, data = await self.json_request('POST', f'/api/classes/{cid}/enrollment-code', {}, csrf=True)
            self.assertEqual(response.status, 200)
            return data['code']

        body = {'code': await invite(room['id']), 'enrollmentProof': '1a' * 32}
        response = await self.client.post(path, json=body)
        self.assertEqual(response.status, 200)
        secondary = await response.json()
        self.assertEqual(secondary['classId'], room['id'])
        await self.switch('mas22')
        # The old invite is gone and the admin is no longer in that school.
        for request in [body, {'recoverOnly': True, 'enrollmentProof': body['enrollmentProof']}]:
            recovered = await self.client.post(path, json=request)
            self.assertEqual(recovered.status, 200)
            self.assertTrue(await recovered.json() == secondary)

        back = {'code': await invite(original['classId']), 'replaceDeviceId': original['deviceId'],
                'enrollmentProof': '2b' * 32}
        response = await self.client.post(path, json=back, headers={'Authorization': 'Bearer ' + original['deviceToken']})
        self.assertEqual(response.status, 200)
        result = await response.json()
        self.assertEqual((result['deviceId'], result['classId'], result['bindingVersion']),
                         (original['deviceId'], original['classId'], 1))
        self.assertEqual(self.app[service.STORE_KEY].one('SELECT count(*) n FROM devices')['n'], 1)
        with patch.object(service, 'now_ms', return_value=service.now_ms() + 86_400_001):
            expired = await self.client.post(path, json={'recoverOnly': True, 'enrollmentProof': back['enrollmentProof']})
            self.assertEqual(expired.status, 409)

    async def test_binding_is_scoped_with_custom_grades_and_survives_restart(self):
        old_board = await self.enroll_test_device()
        original_code = 'OLD-BOARD-123'
        response, _ = await self.json_request('POST', '/api/enrollment/school-code', {'code': original_code}, csrf=True)
        self.assertEqual(response.status, 200)
        school = await self.create_school()
        await self.switch('maslg')
        room = await self.create_class('汽修一班', '2026 级')
        stopped = await self.create_class('临时走班')
        await self.json_request('PATCH', '/api/classes/' + stopped['id'], {'enabled': False}, csrf=True)
        response, _ = await self.json_request('POST', '/api/enrollment/school-code', {'code': original_code}, csrf=True)
        self.assertEqual(response.status, 409)
        response, _ = await self.json_request('POST', '/api/enrollment/school-code', {'code': 'mas22'}, csrf=True)
        self.assertEqual(response.status, 409)
        response, binding = await self.json_request('POST', '/api/enrollment/school-code', {'validDays': 1}, csrf=True)
        self.assertEqual(response.status, 200, binding)
        code = binding['code']
        for unset in ('MAS22', 'MAS-LG'):
            self.assertEqual((await self.client.post('/api/device/enrollment/classes', json={'code': unset})).status, 403)
            self.assertEqual((await self.client.post('/api/device/enroll', json={'code': unset})).status, 404)
        response = await self.client.post('/api/device/enrollment/classes', json={'code': code})
        self.assertEqual(await response.json(), {'school': school, 'classes': [room]})
        for token, cid in ((code, old_board['classId']), (original_code, room['id']), (code, stopped['id'])):
            response = await self.client.post('/api/device/enroll', json={'code': token, 'classId': cid})
            self.assertEqual(response.status, 404)
        response, own_binding = await self.json_request('POST', '/api/enrollment/school-code', {'code': 'maslg', 'validDays': 7}, csrf=True)
        self.assertEqual(response.status, 200, own_binding)
        self.assertEqual(own_binding['code'], 'maslg')
        for own_code in ('maslg', 'MAS-LG'):
            response = await self.client.post('/api/device/enrollment/classes', json={'code': own_code})
            self.assertEqual(response.status, 200)
            self.assertEqual(await response.json(), {'school': school, 'classes': [room]})
        self.assertEqual((await self.client.post('/api/device/enroll', json={'code': 'maslg', 'classId': old_board['classId']})).status, 404)
        response = await self.client.post('/api/device/enroll', json={'code': 'maslg', 'classId': room['id']})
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
        response = await self.client.post('/api/device/enrollment/classes', json={'code': 'maslg'})
        self.assertEqual(response.status, 200)
        self.assertEqual(await response.json(), {'school': school, 'classes': [room]})
        _, session = await self.json_request('GET', '/api/session')
        self.assertEqual(session['user']['school']['code'], 'maslg')
        response, _ = await self.json_request('DELETE', '/api/enrollment/school-code', {}, csrf=True)
        self.assertEqual(response.status, 200)
        self.assertEqual((await self.client.post('/api/device/enrollment/classes', json={'code': 'maslg'})).status, 403)
        self.assertEqual(len(await self.class_list()), 2)
        for device in (board, old_board):
            headers = {'Authorization': 'Bearer ' + device['deviceToken']}
            response = await self.client.post('/api/reading/launch?deviceId=' + device['deviceId'], headers=headers)
            self.assertEqual(response.status, 200)
            self.assertEqual((await self.client.post('/api/reading/device/connect', json=await response.json())).status, 200)
            response = await self.client.get('/api/reading/device/settings')
            self.assertEqual((await response.json())['className'], device['className'])

    async def test_paper_card_school_number_migration_is_idempotent_and_only_applies_to_maslg(self):
        await self.bootstrap_and_login()
        await self.create_school('maslg')
        await self.create_school('mashs3')
        await self.client.close()
        path = Path(self.temp.name) / 'test.db'
        with closing(sqlite3.connect(path)) as db, db:
            db.execute('DROP INDEX idx_schools_number')
            db.execute('ALTER TABLE schools DROP COLUMN school_no')
        for _ in range(2):
            self.app = service.create_app(path)
            self.client = TestClient(TestServer(self.app))
            await self.client.start_server()
            db = self.app[service.STORE_KEY]
            self.assertEqual(db.all('SELECT code,school_no FROM schools ORDER BY code'),
                             [{'code': 'mas22', 'school_no': None}, {'code': 'mashs3', 'school_no': None},
                              {'code': 'maslg', 'school_no': 2}])
            with self.assertRaises(sqlite3.IntegrityError):
                db.run("UPDATE schools SET school_no=2 WHERE code='mashs3'")
            response, result = await self.json_request('GET', '/api/schools')
            self.assertEqual(response.status, 200)
            self.assertEqual({s['code']: s.get('schoolNo') for s in result['schools']},
                             {'mas22': None, 'maslg': 2, 'mashs3': None})
            await self.client.close()

    async def test_maslg_previews_and_issues_card_numbers_with_a_stable_class_number(self):
        await self.bootstrap_and_login()
        await self.create_school()
        await self.switch('maslg')
        first = await self.create_class('职普融通2班')
        second = await self.create_class('职普融通实验2班')
        versions = ('revision', 'rosterRevision', 'cardRevision')

        async def accounts(room):
            path = f"/api/card-quiz/classes/{room['id']}/students"
            response, state = await self.json_request('GET', path)
            self.assertEqual(response.status, 200)
            return path, state

        async def issue(room, low, high, **options):
            path, state = await accounts(room)
            return await self.json_request('POST', path + '/number-cards', {
                **{key: state[key] for key in versions}, 'firstNumber': low, 'lastNumber': high, **options,
            }, csrf=True)

        with patch('student_accounts.today', return_value='2026-12-08'):
            self.assertEqual((await accounts(first))[1]['numberCardPlan']['classNo'], '02')
            self.assertEqual((await issue(first, 1, 1, classNo='00'))[0].status, 400)
            response, batch = await issue(first, 1, 1)
            self.assertEqual(response.status, 200)
            first_card = batch['credentials'][0]
            self.assertEqual(first_card['username'], '022610201')
            first_plan = (await accounts(first))[1]['numberCardPlan']
            self.assertEqual(first_plan['classNosByYear']['2026']['assigned'], 2)
            second_plan = (await accounts(second))[1]['numberCardPlan']
            self.assertEqual((second_plan['classNo'], second_plan['personalClassNo']), ('03', '03'))
            response, batch = await issue(second, 100, 100, classNo='02')
            self.assertEqual(response.status, 200)
            self.assertEqual(batch['credentials'][0]['username'], '0226103100')
        with patch('student_accounts.today', return_value='2027-12-08'):
            response, batch = await issue(first, 157, 157)
            self.assertEqual(response.status, 200)
            last_card = batch['credentials'][0]
            self.assertEqual(last_card['username'], '0226102157')
        for card, raw in ((first_card, ' 02 26102-01 '), (last_card, '02\t26102-157')):
            response = await self.client.post('/api/student/login', json={
                'schoolCode': 'maslg', 'username': raw, 'password': card['password'],
            })
            self.assertEqual(response.status, 200)
            result = (await response.json())['student']
            self.assertEqual((result['username'], result['schoolNo'], result['classId']),
                             (card['username'], 2, first['id']))
        response = await self.client.post('/api/student/login', json={
            'schoolCode': 'maslg', 'username': '02错误', 'password': '000000',
        })
        self.assertEqual((response.status, (await response.json())['error']), (401, '纸卡登录号或密码错误'))

    async def test_maslg_number_cards_reject_explicit_changes_to_a_locked_class_number(self):
        await self.bootstrap_and_login()
        await self.create_school()
        await self.switch('maslg')
        cid = (await self.create_class('职普融通2班'))['id']
        db = self.app[service.PLATFORM_KEY].runners['maslg'].app[service.STORE_KEY]
        db.run('INSERT INTO student_paper_class_numbers VALUES(2026,7,?)', (cid,))
        path = f'/api/card-quiz/classes/{cid}/students'

        async def issue(number, **options):
            _, state = await self.json_request('GET', path)
            body = {key: state[key] for key in ('revision', 'rosterRevision', 'cardRevision')}
            return await self.json_request('POST', path + '/number-cards', {
                **body, 'firstNumber': number, 'lastNumber': number, **options,
            }, csrf=True)

        with patch('student_accounts.today', return_value='2026-12-08'):
            denied, error = await issue(1, classNo='02')
            self.assertEqual(denied.status, 409)
            self.assertIn('2026 年入学已分配班号 07', error['error'])
            self.assertIsNone(db.one('SELECT id FROM student_accounts WHERE class_id=?', (cid,)))
            accepted, batch = await issue(1)
            self.assertEqual(accepted.status, 200)
            self.assertEqual([card['username'] for card in batch['credentials']], ['022610701'])

        with patch('student_accounts.today', return_value='2027-12-08'):
            denied, error = await issue(2, classNo='02')
            self.assertEqual(denied.status, 409)
            self.assertIn('2026 年入学已分配班号 07', error['error'])
            accepted, batch = await issue(2, classNo='07')
            self.assertEqual(accepted.status, 200)
            self.assertEqual([card['username'] for card in batch['credentials']], ['022610702'])

        self.assertEqual(db.all('SELECT entry_year,class_no FROM student_paper_class_numbers WHERE class_id=?',
                                (cid,)), [{'entry_year': 2026, 'class_no': 7}])

    async def test_maslg_personal_card_plan_locks_the_selected_year_reservation(self):
        await self.bootstrap_and_login()
        await self.create_school()
        await self.switch('maslg')
        cid = (await self.create_class('职普融通2班'))['id']
        other = (await self.create_class('实验2班'))['id']
        db = self.app[service.PLATFORM_KEY].runners['maslg'].app[service.STORE_KEY]
        db.run('INSERT INTO student_paper_class_numbers VALUES(2026,2,?),(2025,7,?)', (other, cid))
        profile = defaults()
        profile['students'] = [{'id': 's1', 'name': '测试学生'}]
        response, _ = await self.json_request('PUT', f'/api/homework/classes/{cid}/profile',
                                              {'revision': 0, 'value': profile}, csrf=True)
        self.assertEqual(response.status, 200)
        path = f'/api/card-quiz/classes/{cid}'
        response, _ = await self.json_request('PUT', path + '/cards', {'revision': 0, 'initialize': True}, csrf=True)
        self.assertEqual(response.status, 200)
        path += '/students'
        with patch('student_accounts.today', return_value='2026-12-08'):
            _, state = await self.json_request('GET', path)
            plan = state['numberCardPlan']
            self.assertEqual((plan['entryYear'], plan['personalClassNo']), (2026, '03'))
            self.assertEqual(plan['classNosByYear'], {'2025': {'assigned': 7, 'taken': []}, '2026': {'taken': [2]}})
            body = {key: state[key] for key in ('revision', 'rosterRevision', 'cardRevision')}
            denied, error = await self.json_request('POST', path, {**body, 'entryYear': 2025, 'classNo': '02'}, csrf=True)
            self.assertEqual(denied.status, 409)
            self.assertIn('2025 年入学已分配班号 07', error['error'])
            self.assertIsNone(db.one('SELECT id FROM student_accounts WHERE class_id=?', (cid,)))
            ok, result = await self.json_request('POST', path, {**body, 'entryYear': 2025, 'classNo': '07'}, csrf=True)
            self.assertEqual(ok.status, 200)
            self.assertEqual([card['username'] for card in result['credentials']], ['022520701'])
        with patch('student_accounts.today', return_value='2025-12-08'):
            _, state = await self.json_request('GET', path)
            self.assertEqual(state['numberCardPlan']['personalClassNo'], '07')

    async def test_maslg_uses_legacy_common_prefix_and_personal_logins_remain_valid(self):
        await self.bootstrap_and_login()
        await self.create_school()
        await self.switch('maslg')
        room = await self.create_class('职普融通2班')
        cid = room['id']
        db = self.app[service.PLATFORM_KEY].runners['maslg'].app[service.STORE_KEY]
        common, personal = '26100001', '2610901'
        for username, number in ((common, 1), (personal, None)):
            db.run('''INSERT INTO student_accounts(id,username,password_hash,class_id,student_id,holder_card_number,created_at,updated_at)
                      VALUES(?,?,?,?,?,?,1,1)''', (username, username, service.hash_password('659043'), cid, username, number))
        path = f'/api/card-quiz/classes/{cid}/students'
        _, state = await self.json_request('GET', path)
        self.assertEqual(state['numberCardPlan']['prefix'], '261000')
        response, batch = await self.json_request('POST', path + '/number-cards', {
            **{key: state[key] for key in ('revision', 'rosterRevision', 'cardRevision')},
            'firstNumber': 1, 'lastNumber': 2, 'classNo': '02',
        }, csrf=True)
        self.assertEqual(response.status, 200)
        self.assertEqual([c['username'] for c in batch['credentials']], ['26100002'])
        for username in (common, personal):
            response = await self.client.post('/api/student/login', json={
                'schoolCode': 'maslg', 'username': username, 'password': '659043',
            })
            self.assertEqual(response.status, 200)
            self.assertEqual((await response.json())['student']['username'], username)

    async def test_upgrade_preserves_legacy_class_binding_and_active_school_code(self):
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
        self.assertTrue(data['enabled'])
        response = await self.client.post('/api/device/enrollment/classes', json={'code': 'mas22'})
        self.assertEqual(response.status, 200)
        self.assertEqual(len((await response.json())['classes']), 44)
        response, _ = await self.json_request('DELETE', '/api/enrollment/school-code', {}, csrf=True)
        self.assertEqual(response.status, 200)
        self.assertEqual((await self.client.post('/api/device/enrollment/classes', json={'code': 'mas22'})).status, 403)
        async with self.client.ws_connect('/ws/device?deviceId=' + device['deviceId'],
                                          headers={'Authorization': 'Bearer ' + device['deviceToken']}) as socket:
            self.assertEqual((await socket.receive_json())['className'], '高一(1)班')
