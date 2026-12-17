"""Student history through the installed HTTP handlers and an isolated school database."""
import asyncio
import base64
import json
from unittest.mock import patch

import app as service
from schools import PLATFORM_KEY
from test_card_quiz import CardQuizHttpCase, PNG, STAMP, question


class StudentHistoryTests(CardQuizHttpCase):
    async def asyncSetUp(self):
        await super().asyncSetUp()
        await self.initialize()
        self.lesson = self.session()['session']

    async def credentials(self, *, numbered=False):
        path = f'/classes/{self.cid}/students'
        state = await self.api('GET', path)
        versions = {k: state[k] for k in ('revision', 'rosterRevision', 'cardRevision')}
        if numbered:
            result = await self.api('POST', path + '/number-cards', {**versions, 'firstNumber': 1, 'lastNumber': 2})
        else:
            result = await self.api('POST', path, {**versions, 'entryYear': 2026, 'classCode': '101'})
        return result['credentials']

    async def signin(self, card, school='mas22'):
        async with self.client.post('/api/student/login', json={'schoolCode': school, **{
                k: card[k] for k in ('username', 'password')}}) as response:
            self.assertEqual(response.status, 200)
            return {'Cookie': response.headers['Set-Cookie'].split(';', 1)[0],
                    'X-CSRF-Token': (await response.json())['student']['csrfToken']}

    async def request(self, method, path, auth, status=200, body=None):
        async with self.client.request(method, '/api/student' + path, headers=auth, json=body) as response:
            if response.status != status:
                reason = (await response.read())[:256].decode('utf-8', errors='replace')
                self.fail(f'{method} {path}: expected {status}, got {response.status}: {reason}')
            if response.content_type == 'application/json':
                return await response.json()
            self.assertEqual(response.content_type, 'image/png')
            return await response.read()

    async def image_id(self):
        image = await self.api('POST', '/images', {'dataUrl': 'data:image/png;base64,' + base64.b64encode(PNG).decode()})
        return image['id']

    def insert_lesson(self, sid, source, *, cid=None, image_refs=True, db=None):
        db = self.db if db is None else db
        value = {**source, 'id': sid, 'classId': cid or self.cid}
        encoded = json.dumps(value)
        db.run('''INSERT INTO card_quiz_sessions
            (id,class_id,device_id,subject_id,started_at,ended_at,seq,revision,raw_value,value,updated_at,attendance_mode)
            VALUES(?,?,?,?,?,?,?,1,?,?,?,?)''', (sid, value['classId'], value['deviceId'], value['subjectId'],
                                                value['startedAt'], value['endedAt'], value['seq'], encoded, encoded, STAMP,
                                                value.get('attendanceMode', 'roster')))
        if image_refs:
            for iid in {q['imageId'] for q in value['questions'] if q['imageId']}:
                db.run("INSERT INTO card_quiz_image_refs VALUES(?,'session',?,?)", (iid, sid, value['classId']))

    async def test_removed_lesson_cannot_authorize_named_report_image_or_analysis(self):
        student = await self.signin((await self.credentials())[0])
        image = await self.image_id()
        self.insert_lesson('removed', {**self.lesson, 'questions': [
            {**self.lesson['questions'][0], 'imageId': image, 'answer': None}]})
        _, teacher = await self.account('math-teacher', teaching=[self.cid])
        self.assertEqual(await self.request('GET', '/images/' + image, student), PNG)
        await self.api('GET', '/images/' + image, headers=teacher)
        await self.api('DELETE', '/sessions/removed', {'classId': self.cid, 'revision': 1})
        self.assertEqual((await self.request('GET', '/report', student))['sessions'], [])
        await self.request('GET', '/images/' + image, student, 403)
        await self.api('GET', '/images/' + image, status=403, headers=teacher)
        await self.request('POST', '/report/removed/analysis', student, 404, {})
        await self.api('POST', '/sessions/removed/restore', {'classId': self.cid, 'revision': 2})
        self.assertEqual(await self.request('GET', '/images/' + image, student), PNG)
        self.assertEqual((await self.request('GET', '/report', student))['sessions'][0]['id'], 'removed')

    async def test_1001_named_lessons_across_linked_classes_keep_only_own_outcomes(self):
        one, two, *_ = await self.credentials()
        own, peer = await self.signin(one), await self.signin(two)
        former = await self.other_class()
        # This account used s2 in its former class and uses s1 in its current class.
        self.db.run('INSERT INTO student_account_links(class_id,student_id,account_id) VALUES(?,?,?)',
                    (former, 's2', one['accountId']))
        ids = [f'math-{i:04}' for i in range(1001)]
        with self.db.transaction():
            for sid in ids[1:]:
                self.insert_lesson(sid, self.lesson)
        at_limit = await self.request('GET', '/report?subjectId=math', own)
        self.assertEqual((len(at_limit['sessions']), at_limit['totals']['correct']), (1000, 1000))
        old_image = await self.image_id()
        old_question = {**self.lesson['questions'][0], 'imageId': old_image}
        self.insert_lesson(ids[0], {**self.lesson, 'questions': [old_question]}, cid=former)
        self.insert_lesson('unclosed', {**self.lesson, 'endedAt': None})
        self.insert_lesson('not-on-roster', {**self.lesson, 'roster': self.lesson['roster'][:1]}, cid=former)

        result = await self.request('GET', '/report?subjectId=math&studentId=s2', own)
        self.assertEqual(set(result), {'accountId', 'sessions', 'records', 'knowledge', 'totals'})
        self.assertEqual(result['accountId'], one['accountId'])
        self.assertEqual([s['id'] for s in result['sessions']], ids)
        self.assertEqual([r['sessionId'] for r in result['records']], ids)
        self.assertEqual((result['records'][0]['classId'], result['records'][0]['option']), (former, 'B'))
        self.assertEqual((result['totals']['correct'], result['totals']['wrong']), (1000, 1))
        self.assertEqual(result['knowledge'][0]['samples'], 1001)
        self.assertEqual(await self.request('GET', '/images/' + old_image, own), PNG)
        await self.request('GET', '/images/' + old_image, peer, 403)
        self.assertEqual((await self.request('GET', '/report?subjectId=english', own))['sessions'], [])
        peer_report = await self.request('GET', '/report', peer)
        self.assertEqual([s['id'] for s in peer_report['sessions']], ids[1:])
        self.assertEqual(peer_report['totals']['wrong'], 1000)
        await self.request('POST', '/report/math-0000/analysis', own, 409, {'revision': 0})
        self.insert_lesson('old-ungraded', {**self.lesson, 'questions': [{**old_question, 'answer': None}]}, cid=former)
        analysis = await self.request('POST', '/report/old-ungraded/analysis', own, body={'revision': 1})
        self.assertEqual((analysis['sessionId'], analysis['accountId'], analysis['status']),
                         ('old-ungraded', one['accountId'], 'insufficient'))
        for sid in ('math-0000', 'old-ungraded', 'not-on-roster', 'unclosed'):
            await self.request('POST', f'/report/{sid}/analysis', peer, 404, {})

    async def test_named_image_after_1000_respects_class_roster_and_closed_lesson(self):
        own = await self.signin((await self.credentials())[0])
        oldest, newest, private = await self.image_id(), await self.image_id(), await self.image_id()
        unindexed, stale, mismatch = await self.image_id(), await self.image_id(), await self.image_id()

        def with_image(iid):
            return {**self.lesson, 'questions': [{**self.lesson['questions'][0], 'imageId': iid}]}

        with self.db.transaction():
            self.insert_lesson('a-oldest', with_image(oldest))
            for i in range(999):
                self.insert_lesson(f'lesson-{i:04}', self.lesson)
            self.insert_lesson('z-newest', with_image(newest))
        other = await self.other_class()
        self.insert_lesson('foreign', with_image(private), cid=other)
        self.insert_lesson('classmate', {**with_image(private), 'roster': self.lesson['roster'][1:]})
        self.insert_lesson('open', {**with_image(private), 'endedAt': None})
        self.insert_lesson('unindexed', with_image(unindexed), image_refs=False)
        self.insert_lesson('stale-ref', self.lesson)
        self.insert_lesson('wrong-class-ref', with_image(mismatch), image_refs=False)
        self.db.run("INSERT INTO card_quiz_image_refs VALUES(?,'session','stale-ref',?)", (stale, self.cid))
        self.db.run("INSERT INTO card_quiz_image_refs VALUES(?,'session','wrong-class-ref',?)", (mismatch, other))
        for iid in (oldest, newest):
            self.assertEqual(await self.request('GET', '/images/' + iid, own), PNG)
        for iid in (private, unindexed, stale, mismatch):
            await self.request('GET', '/images/' + iid, {**own, 'If-None-Match': '*'}, 403)
        await self.request('GET', '/images/' + oldest, self.dh, 401)

    async def test_number_card_images_reports_and_analysis_follow_latest_participation(self):
        one, two = [await self.signin(c) for c in await self.credentials(numbered=True)]
        older, first, second = await self.image_id(), await self.image_id(), await self.image_id()

        def add(iid):
            return {'action': 'add_question', 'payload': question(imageId=iid, answer=None)}

        def answer(number):
            return {'action': 'answer', 'payload': {'cardNumber': number, 'option': 'A'}}

        old = self.journal([add(older), {'action': 'start_round'}, answer(2), {'action': 'end_session'}],
                           card_mode='scanned')['session']
        current = self.journal([add(first), {'action': 'start_round'}, answer(1), {'action': 'end_round'},
                                add(second), {'action': 'start_round'}, answer(2), {'action': 'end_session'}],
                               started=STAMP + 20000, card_mode='scanned')['session']
        with self.db.transaction():
            for i in range(1000):
                self.insert_lesson(f'old-{i:04}', old)
        self.insert_lesson('current', current)
        result = await self.request('GET', '/report', two)
        self.assertEqual([s['id'] for s in result['sessions']], ['current'])
        self.assertEqual([r['imageId'] for r in result['records']], [second])
        self.assertEqual(await self.request('GET', '/images/' + second, two), PNG)
        self.assertEqual(await self.request('GET', '/images/' + first, one), PNG)
        for iid in (older, first):
            await self.request('GET', '/images/' + iid, two, 403)
        self.assertEqual((await self.request('POST', '/report/current/analysis', two, body={}))['status'], 'insufficient')
        await self.request('POST', '/report/old-0999/analysis', two, 404, {})
        latest = self.journal([add(first), {'action': 'start_round'}, answer(1), {'action': 'end_session'}],
                              started=STAMP + 40000, card_mode='scanned')['session']
        self.insert_lesson('latest', latest)
        self.assertEqual((await self.request('GET', '/report?subjectId=math', two))['sessions'], [])
        await self.request('GET', '/images/' + second, two, 403)
        await self.request('POST', '/report/current/analysis', two, 404, {})
        await self.api('DELETE', '/sessions/latest', {'classId': self.cid, 'revision': 1})
        self.assertEqual([s['id'] for s in (await self.request('GET', '/report', two))['sessions']], ['current'])
        await self.api('POST', '/sessions/latest/restore', {'classId': self.cid, 'revision': 2})
        self.assertEqual((await self.request('GET', '/report', two))['sessions'], [])

    async def test_identical_school_resource_ids_keep_image_validators_and_ai_results_separate(self):
        card = (await self.credentials())[0]
        primary = await self.signin(card)
        iid = await self.image_id()
        image = self.db.one('SELECT * FROM card_quiz_images WHERE id=?', (iid,))
        value = {**self.lesson, 'questions': [{**self.lesson['questions'][0], 'imageId': iid}]}
        self.insert_lesson('shared-id', value)
        async with self.client.get('/api/student/images/' + iid, headers=primary) as response:
            self.assertEqual(response.status, 200)
            primary_tag = response.headers['ETag']
            self.assertEqual(await response.read(), PNG)

        response = await self.client.post('/api/schools', json={'code': 'reportqa', 'name': '回归测试学校'}, headers=self.admin)
        self.assertEqual(response.status, 201, await response.text())
        school_app = self.app[PLATFORM_KEY].runners['reportqa'].app
        secondary_db = school_app[service.STORE_KEY]
        secondary_db.run('INSERT INTO classes(id,name,created_at,updated_at) VALUES(?,?,?,?)',
                         (self.cid, '回归班', STAMP, STAMP))
        secondary_db.run('INSERT INTO devices(id,class_id,name,token_hash,created_at,updated_at) VALUES(?,?,?,?,?,?)',
                         (self.device['deviceId'], self.cid, '回归白板', 'secondary-test-token-hash', STAMP, STAMP))
        account = self.db.one('SELECT * FROM student_accounts WHERE id=?', (card['accountId'],))
        secondary_db.run('''INSERT INTO student_accounts(id,username,password_hash,class_id,student_id,created_at,updated_at)
            VALUES(:id,:username,:password_hash,:class_id,:student_id,:created_at,:updated_at)''', account)
        secondary_db.run('INSERT INTO student_account_links(class_id,student_id,account_id) VALUES(?,?,?)',
                         (self.cid, account['student_id'], account['id']))
        secondary_db.run('INSERT INTO card_quiz_images VALUES(:id,:owner_id,:mime,:data,:created_at)', image)
        self.insert_lesson('shared-id', value, db=secondary_db)
        secondary = await self.signin(card, 'reportqa')

        async with self.client.get('/api/student/images/' + iid, headers={**secondary, 'If-None-Match': primary_tag}) as response:
            self.assertEqual(response.status, 200)
            self.assertNotEqual(response.headers['ETag'], primary_tag)
            self.assertEqual(await response.read(), PNG)

        async def complete(cfg, messages):
            return json.dumps({'strengths': cfg['model'], 'review': '复习', 'nextStep': '练习'})

        cfg = {'enabled': True, 'baseUrl': 'https://api.deepseek.com', 'apiKey': 'fixture'}
        with patch('banban.Banban.config', lambda banban: {**cfg, 'model': banban.db.school_code}), \
                patch('banban.Banban.complete', side_effect=complete) as model:
            endpoint = '/report/shared-id/analysis'
            first, second = await asyncio.gather(*(self.request('POST', endpoint, headers, body={})
                                                   for headers in (primary, secondary)))
            self.assertEqual((first['analysis']['strengths'], second['analysis']['strengths']), ('mas22', 'reportqa'))
            self.assertEqual(model.await_count, 2)
            self.assertEqual(await self.request('POST', endpoint, secondary, body={}), second)
            self.assertEqual(model.await_count, 2)
        for db in (self.db, secondary_db):
            self.assertEqual(db.one('SELECT used FROM banban_quota_usage')['used'], 1)

    async def test_personal_answer_limit_accepts_100000_and_rejects_100001(self):
        own = await self.signin((await self.credentials())[0])
        # 100 closed rounds per lesson, one observation per round for this student.
        operations = [{'action': 'add_question', 'payload': question()}]
        for _ in range(100):
            operations.extend([{'action': 'start_round'}, {'action': 'answer', 'payload': {'cardNumber': 1, 'option': 'A'}},
                               {'action': 'end_round'}])
        hundred = self.journal(operations + [{'action': 'end_session'}])['session']
        with self.db.transaction():
            for i in range(1000):
                self.insert_lesson(f'full-{i:04}', hundred)
        report = await self.request('GET', '/report', own)
        self.assertEqual(len(report['records']), 100000)
        del report
        self.insert_lesson('extra', self.lesson)
        error = await self.request('GET', '/report', own, 400)
        self.assertIn('100000', error['error'])
