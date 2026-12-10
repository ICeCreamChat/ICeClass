from __future__ import annotations

import asyncio
import json
import base64
import io
import smtplib
import threading
from types import SimpleNamespace
from unittest.mock import Mock, patch

from aiohttp import FormData

import feedback
from test_app import ServerTestCase


SETTINGS = {'SMTP_HOST': 'smtp.example.test', 'SMTP_PORT': 465, 'SMTP_USER': 'support@example.test',
            'SMTP_PASSWORD': 'test-only', 'RECIPIENT': 'owner@example.test'}
PNG = base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aPrsAAAAASUVORK5CYII=')


class FeedbackTests(ServerTestCase):
    async def asyncSetUp(self):
        await super().asyncSetUp()
        self.mail = Mock()
        self.settings_patch = patch.object(feedback, 'mail_settings', return_value=SETTINGS)
        self.mail_patch = patch.object(feedback, 'send_mail', self.mail)
        self.settings_patch.start()
        self.mail_patch.start()

    async def asyncTearDown(self):
        self.mail_patch.stop()
        self.settings_patch.stop()
        await super().asyncTearDown()

    async def send(self, *, description='', logs=b'diagnostic log', image=None, report=None, csrf=True, extra=None, headers=None):
        form = FormData()
        form.add_field('report', json.dumps(report if report is not None else {
            'description': description, 'version': '2.5.1',
            'page': 'https://school.example/#account', 'occurredAt': '2026-10-31T23:30:00+08:00',
        }), content_type='application/json')
        if logs is not None:
            form.add_field('logs', io.BytesIO(logs), filename='desktop.txt', content_type='text/plain')
        if image is not None:
            form.add_field('screenshot', image, filename='untrusted-name.exe', content_type='image/png')
        if extra:
            form.add_field(*extra)
        response = await self.client.post('/api/feedback', data=form,
                                          headers=self.headers(csrf=csrf) if headers is None else headers)
        return response, await response.json()

    async def another_teacher(self, number):
        username = f'feedback-test-{number}'
        response, data = await self.json_request('POST', '/api/teachers', {
            'username': username, 'displayName': '反馈测试教师', 'password': 'TestPassword123',
            'role': 'teacher', 'classIds': []}, csrf=True)
        self.assertEqual(response.status, 201, data)
        response = await self.client.post('/api/auth/login', json={'username': username, 'password': 'TestPassword123'})
        data = await response.json()
        self.assertEqual(response.status, 200, data)
        return {'Cookie': response.headers['Set-Cookie'].split(';', 1)[0],
                'X-CSRF-Token': data['user']['csrfToken']}

    async def test_login_and_csrf_are_required(self):
        response, _ = await self.send()
        self.assertEqual(response.status, 401)
        await self.bootstrap_and_login()
        response, _ = await self.send(csrf=False)
        self.assertEqual(response.status, 403)
        self.mail.assert_not_called()

    async def test_classroom_mode_cannot_use_a_teacher_cookie_to_submit(self):
        await self.bootstrap_and_login()
        response = await self.client.post('/api/feedback', headers={**self.headers(csrf=True), 'X-ICeClass-Device': 'device-token'})
        self.assertEqual(response.status, 401)
        self.mail.assert_not_called()

    async def test_maximum_chinese_metadata_fits_json_encoding(self):
        await self.bootstrap_and_login()
        report = {key: '中' * size for key, size in {'description': 2000, 'contact': 120, 'system': 200,
                  'version': 40, 'scaling': 40, 'occurredAt': 60, 'page': 500}.items()}
        response, data = await self.send(report=report, logs=None)
        self.assertEqual(response.status, 201, data)

    async def test_screenshot_count_and_truncated_png_are_rejected(self):
        await self.bootstrap_and_login()
        response, data = await self.send(image=PNG[:33])
        self.assertEqual(response.status, 400, data)
        form = FormData()
        form.add_field('report', '{}', content_type='application/json')
        for _ in range(4):
            form.add_field('screenshot', io.BytesIO(PNG), filename='image.png', content_type='image/png')
        response = await self.client.post('/api/feedback', data=form, headers=self.headers(csrf=True))
        self.assertEqual(response.status, 400)
        self.mail.assert_not_called()

    async def test_mail_uses_authenticated_identity_and_fixed_recipient(self):
        await self.bootstrap_and_login()
        response, data = await self.send(image=PNG)
        self.assertEqual(response.status, 201, data)
        settings, message = self.mail.call_args.args
        self.assertEqual(settings['RECIPIENT'], 'owner@example.test')
        self.assertEqual(message['To'], 'owner@example.test')
        self.assertIn('ICe', message.get_body(preferencelist=('plain',)).get_content())
        self.assertIn(data['id'], message.get_body(preferencelist=('plain',)).get_content())
        attachments = list(message.iter_attachments())
        self.assertEqual(len(attachments), 2)
        self.assertEqual(attachments[0].get_payload(decode=True), b'diagnostic log')
        self.assertEqual(attachments[1].get_filename(), '截图1.png')
        self.assertNotIn('test-only', message.as_string())

    async def test_log_attachment_is_redacted_before_smtp(self):
        await self.bootstrap_and_login()
        response, data = await self.send(logs=b'Authorization: Bearer test-auth\n'
                                              b'X-ICeClass-Scanner: test-scanner\nCookie: session=test-cookie\n'
                                              b'diagnostic log')
        self.assertEqual(response.status, 201, data)
        attachment = next(self.mail.call_args.args[1].iter_attachments())
        self.assertEqual(attachment.get_payload(decode=True).decode(), 'Authorization: [已隐藏]\n'
                         'X-ICeClass-Scanner: [已隐藏]\nCookie: [已隐藏]\ndiagnostic log')

    async def test_description_only_is_valid_and_empty_feedback_is_rejected(self):
        await self.bootstrap_and_login()
        response, data = await self.send(description='浮岛日期发虚', logs=None)
        self.assertEqual(response.status, 201, data)
        response, _ = await self.send(logs=None)
        self.assertEqual(response.status, 400)
        self.assertEqual(self.mail.call_count, 1)

    async def test_invalid_images_unknown_fields_and_overlong_content_are_rejected(self):
        await self.bootstrap_and_login()
        for arguments in ({'image': b'not a picture'}, {'report': {'description': 'x' * 2001}},
                          {'report': {'recipient': 'attacker@example.test'}}, {'extra': ('other', 'ignored')}):
            response, data = await self.send(**arguments)
            self.assertEqual(response.status, 400, data)
        self.mail.assert_not_called()

    async def test_oversized_logs_are_rejected(self):
        await self.bootstrap_and_login()
        response, _ = await self.send(logs=b'x' * (feedback.MAX_LOG_BYTES + 1))
        self.assertEqual(response.status, 400)
        self.mail.assert_not_called()

    async def test_missing_mail_configuration_does_not_claim_success(self):
        await self.bootstrap_and_login()
        with patch.object(feedback, 'mail_settings', return_value=None):
            response, _ = await self.send()
        self.assertEqual(response.status, 503)
        self.mail.assert_not_called()

    async def test_mail_failure_is_retryable_without_exposing_smtp_detail(self):
        await self.bootstrap_and_login()
        self.mail.side_effect = smtplib.SMTPAuthenticationError(535, b'private credential detail')
        response, data = await self.send()
        self.assertEqual(response.status, 503)
        self.assertNotIn('private', json.dumps(data))
        self.mail.side_effect = None
        response, data = await self.send()
        self.assertEqual(response.status, 201, data)

    async def test_three_smtp_failures_do_not_count_toward_success_limit(self):
        await self.bootstrap_and_login()
        self.mail.side_effect = [OSError('fixture unavailable')] * 3 + [None]
        for status in (503, 503, 503, 201):
            response, data = await self.send()
            self.assertEqual(response.status, status, data)
        self.assertEqual(self.mail.call_count, 4)

    async def test_smtp_limit_and_timed_out_workers_keep_capacity_until_they_finish(self):
        await self.bootstrap_and_login()
        users = [self.headers(csrf=True)]
        users += [await self.another_teacher(index) for index in range(feedback.SMTP_WORKERS)]
        loop, all_started, release = asyncio.get_running_loop(), asyncio.Event(), threading.Event()
        started = 0

        def started_one():
            nonlocal started
            started += 1
            if started == feedback.SMTP_WORKERS:
                all_started.set()

        def blocked_mail(*args):
            loop.call_soon_threadsafe(started_one)
            if not release.wait(10):
                raise OSError('fixture wait expired')

        self.mail.side_effect = blocked_mail
        with patch.object(feedback, 'SMTP_TOTAL_TIMEOUT', .5):
            requests = [asyncio.create_task(self.send(headers=user)) for user in users[:-1]]
            try:
                async with asyncio.timeout(5):
                    await all_started.wait()
                    response, _ = await self.send(headers=users[-1])
                    self.assertEqual(response.status, 503)
                    for response, _ in await asyncio.gather(*requests):
                        self.assertEqual(response.status, 503)
                    self.assertEqual((await self.send(headers=users[0]))[0].status, 429)
                    self.assertEqual((await self.send(headers=users[-1]))[0].status, 503)
                    self.assertEqual(self.mail.call_count, feedback.SMTP_WORKERS)
            finally:
                release.set()
                await asyncio.gather(*requests, return_exceptions=True)

    async def test_circuit_opens_then_allows_one_probe_and_recovers(self):
        await self.bootstrap_and_login()
        other = await self.another_teacher(1)
        now = 100
        clock = SimpleNamespace(monotonic=lambda: now)
        with patch.object(feedback, 'time', clock):
            self.mail.side_effect = OSError('fixture unavailable')
            for _ in range(feedback.SMTP_FAILURE_LIMIT + 1):
                self.assertEqual((await self.send())[0].status, 503)
            self.assertEqual(self.mail.call_count, feedback.SMTP_FAILURE_LIMIT)

            loop, started, release = asyncio.get_running_loop(), asyncio.Event(), threading.Event()

            def probe(*args):
                loop.call_soon_threadsafe(started.set)
                if not release.wait(10):
                    raise OSError('fixture probe expired')

            now += feedback.SMTP_COOLDOWN + 1
            self.mail.side_effect = probe
            trial = asyncio.create_task(self.send())
            try:
                await asyncio.wait_for(started.wait(), 5)
                self.assertEqual((await self.send(headers=other))[0].status, 503)
            finally:
                release.set()
                response, data = await trial
            self.assertEqual(response.status, 201, data)
            self.mail.side_effect = None
            self.assertEqual((await self.send(headers=other))[0].status, 201)
            self.assertEqual(self.mail.call_count, feedback.SMTP_FAILURE_LIMIT + 2)

    async def test_authenticated_mail_attempts_are_rate_limited(self):
        await self.bootstrap_and_login()
        for _ in range(3):
            response, data = await self.send()
            self.assertEqual(response.status, 201, data)
        response, _ = await self.send()
        self.assertEqual(response.status, 429)
        self.assertEqual(self.mail.call_count, 3)

    def test_accepted_mail_remains_successful_when_quit_fails(self):
        client = Mock()
        client.send_message.return_value = {}
        client.quit.side_effect = smtplib.SMTPServerDisconnected('server closed')
        with patch.object(feedback.smtplib, 'SMTP_SSL', return_value=client):
            # Use the actual function beneath this test fixture's send_mail patch.
            self.mail_patch.stop()
            try:
                feedback.send_mail(SETTINGS, feedback.build_message(SETTINGS,
                    {'displayName': '教师', 'username': 'teacher', 'role': 'teacher'}, {}, b'', [], 'test-id'))
            finally:
                self.mail_patch.start()
        client.close.assert_called_once()

    def test_page_drops_query_credentials_and_non_route_fragment(self):
        self.assertEqual(feedback.safe_page('https://school.example/?token=hidden#account'), 'https://school.example/#account')
        self.assertEqual(feedback.safe_page('https://user:secret@school.example/'), '')
        self.assertEqual(feedback.safe_page('https://school.example/#token=hidden'), 'https://school.example/')
