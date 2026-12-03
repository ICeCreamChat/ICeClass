"""Image draft recovery through the installed teacher and classroom routes."""
import asyncio
import base64
import sqlite3
from unittest.mock import patch

import app as service
from test_card_quiz import CardQuizHttpCase, PNG, PREFIX, question


DATA_URL = 'data:image/png;base64,' + base64.b64encode(PNG).decode('ascii')
OTHER_IMAGE = 'data:image/png;base64,' + base64.b64encode(PNG + b'\x00').decode('ascii')


class CardQuizImageDraftTests(CardQuizHttpCase):
    async def upload(self, key, *, data=DATA_URL, status=200, headers=None):
        return await self.api('POST', '/images', {'draftKey': key, 'dataUrl': data}, status, headers)

    async def abandon(self, key, *, status=200, headers=None):
        return await self.api('POST', '/images', {'draftKey': key, 'abandon': True}, status, headers)

    def images(self):
        return self.db.all('SELECT id,data,created_at FROM card_quiz_images ORDER BY rowid')

    async def test_legacy_upload_and_unfinished_draft_keep_original_time_on_retry(self):
        now = service.now_ms()
        uploaded_at = now - 180 * 86_400_000
        legacy_request = {'requestKey': 'same-key', 'dataUrl': DATA_URL}
        with patch.object(service, 'now_ms', return_value=uploaded_at):
            legacy = await self.api('POST', '/images', legacy_request)
            unkeyed = await self.api('POST', '/images', {'dataUrl': DATA_URL})
            self.assertEqual(await self.upload('same-key'), {'draftKey': 'same-key'})
        originals = self.images()
        self.assertEqual([row['created_at'] for row in originals], [uploaded_at] * 3)
        self.assertEqual(await self.api('POST', '/images', legacy_request), legacy)
        self.assertEqual(await self.upload('same-key'), {'draftKey': 'same-key'})
        await self.upload('same-key', data=OTHER_IMAGE, status=409)
        await self.abandon(unkeyed['id'], status=404)
        self.assertEqual(self.images(), originals)

        # The old draft can still be saved, including a retry after the save response is lost.
        body = {'requestKey': 'create', 'draftKey': 'same-key', 'value': question()}
        saved = await self.api('POST', '/questions', body)
        self.assertEqual(await self.api('POST', '/questions', body), saved)
        self.assertEqual(await self.upload('same-key'), {'draftKey': 'same-key'})
        await self.upload('same-key', data=OTHER_IMAGE, status=409)
        self.assertEqual(self.images()[:2], originals[:2])
        promoted = self.images()[2]
        self.assertEqual(promoted, {'id': saved['imageId'], 'data': PNG, 'created_at': uploaded_at})
        self.assertEqual(await self.api('GET', '/images/' + legacy['id']), PNG)

    async def test_only_confirmed_owner_abandon_releases_bytes_and_closes_key(self):
        legacy = await self.api('POST', '/images', {'requestKey': 'draft', 'dataUrl': DATA_URL})
        await self.abandon('draft', status=404)
        await self.upload('draft')
        before = self.images()
        storage_id = before[1]['id']
        _, other = await self.account('other-draft-owner', teaching=[self.cid])
        await self.abandon('draft', status=404, headers=other)
        await self.abandon('draft', status=401, headers=self.dh)
        await self.abandon('draft', status=403, headers={'Cookie': self.admin['Cookie']})
        await self.api('POST', '/images', {'draftKey': 'draft', 'abandon': False}, 400)
        await self.api('POST', '/images', {'requestKey': 'draft', 'abandon': True}, 400)
        await self.api('GET', '/images/' + storage_id, status=400)
        await self.api('POST', '/questions', {'value': question(imageId=storage_id)}, 400)
        public_id = storage_id.rsplit(':', 1)[-1]
        await self.api('GET', '/images/' + public_id, status=404)
        await self.api('POST', '/questions', {'value': question(imageId=public_id)}, 403)
        journal = self.journal([{'action': 'add_question', 'payload': question(imageId=storage_id)},
                                {'action': 'edit_question', 'payload': {'revision': 1, 'imageId': None}}])
        await self.sync(self.batch(journal), status=400)
        await self.api('POST', '/questions', {'draftKey': 'draft', 'value': question()}, 409, other)
        self.assertEqual(self.images(), before)

        self.assertEqual(await self.abandon('draft'), {'draftKey': 'draft', 'abandoned': True})
        self.assertEqual(await self.abandon('draft'), {'draftKey': 'draft', 'abandoned': True})
        self.assertEqual((await self.upload('draft', status=409))['code'], 'image_draft_abandoned')
        rejected = await self.api('POST', '/questions', {'draftKey': 'draft', 'value': question()}, 409)
        self.assertEqual(rejected['code'], 'image_draft_unavailable')
        self.assertEqual(self.images(), [before[0], {**before[1], 'data': b''}])
        self.assertEqual(await self.api('GET', '/images/' + legacy['id']), PNG)
        self.assertEqual(self.db.one("SELECT COUNT(*) AS n FROM audit_events WHERE action='card-quiz.image.abandon'")['n'], 1)

    async def test_version_conflict_and_failed_question_write_leave_draft_retryable(self):
        saved = await self.new_question()
        path = '/questions/' + saved['id']
        await self.upload('replace')
        staged = self.images()
        body = {'draftKey': 'replace', 'revision': 1, 'value': question(text='改题')}
        await self.api('PUT', path, {**body, 'revision': 0}, 409)
        await self.api('PUT', path, {**body, 'value': question(answer='C')}, 400)
        self.db.run('''CREATE TEMP TRIGGER fail_question_version BEFORE INSERT ON card_quiz_question_versions
            BEGIN SELECT RAISE(ABORT, 'test question version failure'); END''')
        try:
            with self.assertLogs('iceclass', level='ERROR'):
                await self.api('PUT', path, body, 500)
        finally:
            self.db.run('DROP TRIGGER fail_question_version')
        self.assertEqual(self.images(), staged)
        self.assertEqual((await self.api('GET', '/questions'))['questions'], [saved])
        updated = await self.api('PUT', path, body)
        self.assertEqual(updated['revision'], 2)
        self.assertEqual(await self.api('GET', '/images/' + updated['imageId']), PNG)
        self.assertEqual((await self.abandon('replace', status=409))['code'], 'image_draft_in_use')

    async def test_failed_abandon_rolls_back_bytes_until_request_is_retried(self):
        await self.upload('discard')
        staged = self.images()
        with patch.object(service, 'audit', side_effect=sqlite3.OperationalError('test audit failure')):
            with self.assertLogs('iceclass', level='ERROR'):
                await self.abandon('discard', status=500)
        self.assertEqual(self.images(), staged)
        await self.upload('discard')
        await self.abandon('discard')
        self.assertEqual(self.images(), [{**staged[0], 'data': b''}])

    async def test_concurrent_upload_retries_and_save_or_abandon(self):
        key = 'race'
        self.assertEqual(await asyncio.gather(self.upload(key), self.upload(key)), [{'draftKey': key}] * 2)
        self.assertEqual(len(self.images()), 1)
        body = {'requestKey': 'race-question', 'draftKey': key, 'value': question()}

        async def post(path, payload):
            async with self.client.post(PREFIX + path, json=payload, headers=self.admin) as response:
                return response.status, await response.json()

        (save_status, saved), (abandon_status, abandoned) = await asyncio.gather(
            post('/questions', body),
            post('/images', {'draftKey': key, 'abandon': True}),
        )
        self.assertIn((save_status, abandon_status), ((200, 409), (409, 200)))
        if save_status == 200:
            self.assertEqual(abandoned['code'], 'image_draft_in_use')
            self.assertEqual(await self.api('GET', '/images/' + saved['imageId']), PNG)
            self.assertEqual(await self.api('POST', '/questions', body), saved)
        else:
            self.assertEqual(saved['code'], 'image_draft_unavailable')
            self.assertEqual((await self.api('GET', '/questions'))['questions'], [])
            self.assertEqual((await self.upload(key, status=409))['code'], 'image_draft_abandoned')

    async def test_versions_cross_class_publications_and_offline_report_keep_promoted_image(self):
        await self.initialize()
        await self.upload('shared')
        bank = await self.api('POST', '/questions', {'draftKey': 'shared', 'value': question()})
        path = '/images/' + bank['imageId']
        self.assertEqual((await self.abandon('shared', status=409))['code'], 'image_draft_in_use')

        other_class = await self.other_class()
        _, other = await self.account('other-image-reader', teaching=[other_class])
        deck = await self.api('POST', '/decks', {'title': '共享图题', 'questionIds': [bank['id']]})
        publish_path = f"/decks/{deck['id']}/publish"
        first = await self.api('POST', publish_path, {'revision': 1, 'classId': self.cid})
        second = await self.api('POST', publish_path, {'revision': 1, 'classId': other_class})
        offline = await self.api('GET', '/device/publications/' + first['id'], headers=self.dh)
        self.assertEqual(await self.api('GET', path, headers=self.dh), PNG)
        batch = {**self.session(bank=offline['questions'][0]), 'publicationId': first['id']}

        await self.api('PUT', '/questions/' + bank['id'], {'revision': 1, 'value': question()})
        await self.api('DELETE', '/questions/' + bank['id'], {'revision': 2})
        await self.api('DELETE', '/publications/' + first['id'])
        await self.abandon('shared', status=409)
        await self.api('GET', path, status=403, headers=self.dh)
        self.assertEqual(await self.api('GET', path, headers=other), PNG)
        await self.api('DELETE', '/publications/' + second['id'])
        await self.abandon('shared', status=409)

        await self.sync(batch)
        await self.sync(batch)
        detail = await self.api('GET', '/sessions/session-1')
        self.assertEqual(detail['session']['questions'][0]['imageId'], bank['imageId'])
        self.assertEqual(await self.api('GET', path, headers=self.dh), PNG)
        await self.api('GET', path, status=403, headers=other)

        students_path = f'/classes/{self.cid}/students'
        state = await self.api('GET', students_path)
        versions = {k: state[k] for k in ('revision', 'rosterRevision', 'cardRevision')}
        issued = await self.api('POST', students_path, {**versions, 'entryYear': 2026, 'classCode': '101'})
        credentials = issued['credentials'][0]
        login = await self.client.post('/api/student/login',
                                       json={k: credentials[k] for k in ('username', 'password')})
        self.assertEqual(login.status, 200, await login.text())
        auth = {'Cookie': login.headers['Set-Cookie'].split(';', 1)[0]}
        async with self.client.get('/api/student' + path, headers=auth) as response:
            self.assertEqual(response.status, 200, await response.text() if response.status != 200 else '')
            self.assertEqual(await response.read(), PNG)
