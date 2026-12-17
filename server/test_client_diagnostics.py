from __future__ import annotations

import json
import unittest
import uuid
from datetime import datetime, timezone, timedelta
from unittest.mock import patch

from test_app import ServerTestCase
import app as service
from banban_agent import BanbanAgent
from client_diagnostics import redact


class DiagnosticRedactionTests(unittest.TestCase):
    def test_http_credentials_and_multiword_passwords_are_redacted(self):
        lines = {
            'Authorization': 'Digest username="example", response="fixture-digest"',
            'authorization': 'ApiKey fixture-key',
            'AUTHORIZATION': 'Token fixture-token',
            'x-iceclass-scanner': 'fixture-scanner',
            'X-ICeClass-Device-Token': 'fixture-device',
            'X-API-Key': 'fixture-api',
            'X-Custom-API-Key': 'fixture custom key',
            'X-Auth-Token': 'fixture-auth',
            'X-Scanner-Token': 'fixture-scan',
            'X-Custom-Secret': 'fixture custom secret',
            'Cookie': 'session=fixture-cookie; other=value',
            'Set-Cookie': 'session=fixture-set-cookie; Secure',
            'password': 'example with spaces',
            'db_password': 'fixture database password',
        }
        original = '\r\n'.join(f'{name}: {value}' for name, value in lines.items())
        expected = '\r\n'.join(f'{name}: [已隐藏]' for name in lines)
        self.assertEqual(redact(original + '\r\n状态：正常'), expected + '\r\n状态：正常')

    def test_json_credentials_preserve_unrelated_fields_and_valid_json(self):
        original = {
            'Authorization': 'Digest username="example", response="fixture-digest"',
            'x-iceclass-scanner': 'fixture-scanner',
            'X-ICeClass-Device-Token': 'fixture-device',
            'X-API-Key': 'fixture-api',
            'Cookie': 'session=fixture-cookie',
            'password': 'example with spaces',
            'count': 2,
            'state': '正常',
        }
        self.assertEqual(
            json.loads(redact(json.dumps(original))),
            {key: '[已隐藏]' for key in original if key not in ('count', 'state')} | {'count': 2, 'state': '正常'},
        )

    def test_prefixed_json_and_inline_credentials_preserve_token_counts(self):
        keys = ('X-Custom-API-Key', 'X-Auth-Token', 'X-Scanner-Token', 'X-Custom-Secret',
                'client_secret', 'deepseek_api_key', 'user_password', 'db_password', 'auth_token',
                'clientSecret', 'deepseekApiKey', 'userPassword', 'sessionToken', 'refreshtoken')
        counts = {'max_tokens': 900, 'prompt_tokens': 17, 'completion_tokens': 9,
                  'inputTokens': 17, 'outputTokens': 9, 'token_count': 26}
        with self.subTest(format='JSON'):
            secrets = dict.fromkeys(keys, 'fixture "quoted" value') | {'numeric_token': 1e+20}
            self.assertEqual(json.loads(redact(json.dumps(secrets | counts))), dict.fromkeys(secrets, '[已隐藏]') | counts)
        with self.subTest(format='inline'):
            stats = ' '.join(f'{key}={value}' for key, value in counts.items())
            log = ' '.join(f'{key}=fixture-value' for key in keys) + ' ' + stats
            self.assertEqual(redact(log), ' '.join(f'{key}=[已隐藏]' for key in keys) + ' ' + stats)

    def test_pem_keys_and_existing_embedded_redactions(self):
        for label in ('PRIVATE KEY', 'RSA PRIVATE KEY', 'OPENSSH PRIVATE KEY', 'ENCRYPTED PRIVATE KEY'):
            with self.subTest(label=label):
                private_key = f'-----BEGIN {label}-----\nfixture-contents\n-----END {label}-----'
                self.assertEqual(redact('before\n' + private_key + '\nafter'), 'before\n[已隐藏]\nafter')
                self.assertEqual(json.loads(redact(json.dumps({'key': private_key, 'state': 'ok'}))),
                                 {'key': '[已隐藏]', 'state': 'ok'})
        self.assertEqual(redact('https://fixture-user:fixture-pass@example.com/?api_key=fixture&mode=demo sk-fixture-not-a-real-key'),
                         'https://[已隐藏]@example.com/?api_key=[已隐藏]&mode=demo [已隐藏]')


class ClientDiagnosticTests(ServerTestCase):
    def report(self, **changes):
        return dict(edition='teacher', kind='manual', version='2.5.6',
                    installationId='11111111-1111-1111-1111-111111111111', deviceName='测试电脑',
                    summary='动画检查', report='Windows 动画：开启\npassword=private-password\n', **changes)

    async def test_teacher_upload_requires_login_and_csrf(self):
        response, _ = await self.json_request('POST', '/api/client-diagnostics', self.report())
        self.assertEqual(response.status, 401)
        await self.bootstrap_and_login()
        response, _ = await self.json_request('POST', '/api/client-diagnostics', self.report())
        self.assertEqual(response.status, 403)

    async def test_manual_report_is_stored_redacted_and_filterable(self):
        await self.bootstrap_and_login()
        response, sent = await self.json_request('POST', '/api/client-diagnostics', self.report(), csrf=True)
        self.assertEqual(response.status, 201, sent)
        response, listed = await self.json_request('GET', '/api/client-diagnostics?edition=teacher&kind=manual&q=测试&version=2.5.6')
        self.assertEqual(response.status, 200, listed)
        self.assertEqual(listed['total'], 1)
        self.assertNotIn('report', listed['items'][0])
        response, detail = await self.json_request('GET', '/api/client-diagnostics/' + sent['id'])
        self.assertEqual(response.status, 200, detail)
        self.assertIn('Windows 动画：开启', detail['report'])
        self.assertNotIn('private-', json.dumps(detail))
        _, empty = await self.json_request('GET', '/api/client-diagnostics?version=2.5.5')
        self.assertEqual(empty['total'], 0)

    async def test_banban_looks_up_the_selected_diagnostic_record(self):
        await self.bootstrap_and_login()
        _, sent = await self.json_request('POST', '/api/client-diagnostics', self.report(), csrf=True)
        await self.json_request('PUT', '/api/banban/settings',
                                {'enabled': True, 'model': 'fixture', 'apiKey': 'fixture-only'}, csrf=True)
        observed = []

        async def provider(agent, config, messages, allow_tools=True):
            if messages[-1]['role'] == 'user':
                yield {'tool_calls': [{'index': 0, 'id': 'read-diagnostic', 'function': {
                    'name': 'inspect_platform', 'arguments': json.dumps({
                        'resource': 'diagnostic.detail', 'targetId': sent['id']})}}]}
                return
            observed.extend(json.loads(message['content']) for message in messages
                            if message.get('tool_call_id') == 'read-diagnostic')
            yield {'text': '已读到这条诊断记录。'}

        with patch.object(BanbanAgent, 'provider', provider):
            response = await self.client.post('/api/banban/chat/stream',
                json={'message': '查看这条客户端诊断详情'}, headers=self.headers(csrf=True))
            self.assertEqual(response.status, 200)
            events = [json.loads(line) async for line in response.content if line.strip()]
        self.assertEqual(events[-1]['type'], 'done', events)
        self.assertEqual(len(observed), 1)
        self.assertEqual(observed[0]['id'], sent['id'])
        self.assertIn('Windows 动画：开启', observed[0]['report'])
        self.assertNotIn('private-password', observed[0]['report'])

    async def test_device_upload_uses_binding_and_rejects_cookie_fallback(self):
        device = await self.enroll_test_device()
        body = self.report(); body.update(edition='classroom', kind='error')
        headers = {'Authorization': 'Bearer ' + device['deviceToken'], 'X-ICeClass-Device': device['deviceId']}
        response = await self.client.post('/api/client-diagnostics', json=body, headers=headers)
        self.assertEqual(response.status, 201, await response.text())
        _, rows = await self.json_request('GET', '/api/client-diagnostics?edition=classroom')
        self.assertEqual(rows['items'][0]['classId'], device['classId'])
        self.assertEqual(rows['items'][0]['deviceId'], device['deviceId'])
        headers.update(self.headers(csrf=True)); headers['Authorization'] = 'Bearer invalid'
        response = await self.client.post('/api/client-diagnostics', json=body, headers=headers)
        self.assertEqual(response.status, 401)

    async def test_retried_batch_is_idempotent(self):
        await self.bootstrap_and_login()
        body = self.report(id=str(uuid.uuid4()))
        for _ in range(4):
            response, sent = await self.json_request('POST', '/api/client-diagnostics', body, csrf=True)
            self.assertEqual(response.status, 201, sent)
            self.assertEqual(sent['id'], body['id'])
        _, listed = await self.json_request('GET', '/api/client-diagnostics')
        self.assertEqual(listed['total'], 1)

    async def test_device_binding_is_rechecked_before_storing(self):
        device = await self.enroll_test_device()
        body = self.report(); body.update(edition='classroom', kind='error')
        headers = {'Authorization': 'Bearer ' + device['deviceToken'], 'X-ICeClass-Device': device['deviceId']}
        authenticate = service.authenticate_device
        calls = 0
        def revoked_after_body(request, device_id):
            nonlocal calls
            calls += 1
            return authenticate(request, device_id) if calls == 1 else None
        with patch.object(service, 'authenticate_device', side_effect=revoked_after_body):
            response = await self.client.post('/api/client-diagnostics', json=body, headers=headers)
            self.assertEqual(response.status, 401, await response.text())
        self.assertEqual(calls, 2)
        self.assertEqual(self.app[service.STORE_KEY].one('SELECT count(*) AS n FROM client_diagnostics')['n'], 0)

    async def test_device_rebound_to_same_class_during_upload_is_rejected(self):
        device = await self.enroll_test_device()
        db = self.app[service.STORE_KEY]
        authenticate = service.authenticate_device

        def rebind_after_snapshot(request, device_id):
            snapshot = authenticate(request, device_id)
            # A -> B -> A leaves the same class but advances the binding twice.
            if snapshot['binding_version'] == device['bindingVersion']:
                db.run('UPDATE devices SET binding_version=binding_version+2 WHERE id=?', (device_id,))
            return snapshot

        headers = {'Authorization': 'Bearer ' + device['deviceToken'], 'X-ICeClass-Device': device['deviceId']}
        with patch.object(service, 'authenticate_device', side_effect=rebind_after_snapshot):
            response = await self.client.post('/api/client-diagnostics',
                json={**self.report(), 'edition': 'classroom', 'kind': 'error'}, headers=headers)
        self.assertEqual(response.status, 401, await response.text())
        self.assertEqual(db.one('SELECT count(*) AS n FROM client_diagnostics')['n'], 0)

    async def test_only_superadmin_can_read_diagnostics(self):
        await self.bootstrap_and_login()
        _, sent = await self.json_request('POST', '/api/client-diagnostics', self.report(), csrf=True)
        self.app[service.STORE_KEY].run("UPDATE users SET role='principal' WHERE username='ICe'")
        for path in ('/api/client-diagnostics', '/api/client-diagnostics/' + sent['id']):
            response, _ = await self.json_request('GET', path)
            self.assertEqual(response.status, 403)

    async def test_limits_identity_validation_and_rate_limit(self):
        await self.bootstrap_and_login()
        for update in ({'report': 'x' * (1024 * 1024 + 1)}, {'edition': 'classroom'}, {'classId': 'forged'}, {'installationId': '../bad'}):
            body = self.report(); body.update(update)
            response, _ = await self.json_request('POST', '/api/client-diagnostics', body, csrf=True)
            self.assertEqual(response.status, 400)
        for _ in range(3):
            response, _ = await self.json_request('POST', '/api/client-diagnostics', self.report(), csrf=True)
            self.assertEqual(response.status, 201)
        response, _ = await self.json_request('POST', '/api/client-diagnostics', self.report(), csrf=True)
        self.assertEqual(response.status, 429)

    async def test_weekly_cleanup_removes_only_old_client_reports_once(self):
        await self.bootstrap_and_login()
        _, sent = await self.json_request('POST', '/api/client-diagnostics', self.report(), csrf=True)
        from client_diagnostics import cleanup_client_diagnostics
        db = self.app[service.STORE_KEY]
        zone = timezone(timedelta(hours=8))
        monday = int(datetime(2026, 11, 9, 3, tzinfo=zone).timestamp() * 1000)
        db.run('UPDATE client_diagnostic_maintenance SET last_week=0')
        db.run('UPDATE client_diagnostics SET received_at=? WHERE id=?', (monday - 8 * 86400000, sent['id']))
        cleanup_client_diagnostics(db, monday - 3600000)
        # Before this Monday's 03:00 the previous week's cleanup cannot delete a newer report.
        self.assertIsNotNone(db.one('SELECT id FROM client_diagnostics WHERE id=?', (sent['id'],)))
        cleanup_client_diagnostics(db, monday)
        self.assertIsNone(db.one('SELECT id FROM client_diagnostics WHERE id=?', (sent['id'],)))
        db.run("INSERT INTO client_diagnostics(id,edition,kind,owner_id,installation_id,device_name,version,summary,report,received_at,byte_size) VALUES('late','teacher','error','test','test','test','2.5.6','','old',?,3)", (monday - 8 * 86400000,))
        cleanup_client_diagnostics(db, monday + 86400000)
        self.assertIsNotNone(db.one("SELECT id FROM client_diagnostics WHERE id='late'"))
