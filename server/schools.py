"""Route school traffic to the same service with isolated SQLite data and runtime state."""
from __future__ import annotations

import asyncio
import re
import unicodedata
import uuid
from contextlib import suppress
from pathlib import Path

from aiohttp import hdrs, web
from multidict import CIMultiDict

from banban_web_asr import VOICE_SOCKET_PATH
from login_security import PasswordWorkers
from reading import COOKIE as READING_COOKIE
from student_report_demo import TOKEN_PREFIX as REPORT_TOKEN_PREFIX
from teacher_capabilities import teacher_action, teacher_read


DEFAULT_SCHOOL = 'mas22'
DEFAULT_SCHOOL_NAME = '马鞍山市第二十二中学'
PAPER_CARD_SCHOOL = 'maslg'
PAPER_CARD_SCHOOL_NO = 2
DEFAULT_CLASSES = (('高一', 16), ('高二', 14), ('高三', 14))
SCHOOL_CODE = re.compile(r'[a-z0-9]{1,24}')
PLATFORM_KEY = web.AppKey('schools')
PLATFORM_PATHS = {'/api/schools', '/api/schools/current'}
PLATFORM_SESSION_PATHS = PLATFORM_PATHS | {'/api/auth/logout', '/api/auth/password'}
STUDENT_PAGES = {'/student', '/student/', '/card-quiz/student.html', '/card-quiz/student-example.html'}
STAFF_LOGIN = '/api/auth/login'
STUDENT_LOGIN = '/api/student/login'
BIND_CLASSES = '/api/device/enrollment/classes'
BIND_DEVICE = '/api/device/enroll'
READING_CONNECT = '/api/reading/device/connect'
STAFF_SESSION_SQL = '''SELECT u.id,u.username,u.display_name,u.role,s.csrf_token,s.expires_at,s.active_school
    FROM sessions s JOIN users u ON u.id=s.user_id
    WHERE s.token_hash=? AND s.expires_at>? AND u.enabled=1 AND u.deleted_at IS NULL'''


def normalize_school_code(value):
    if isinstance(value, str):
        code = value.strip().lower()
        if SCHOOL_CODE.fullmatch(code):
            return code
    return None


def token_school(token):
    prefix, delimiter, _ = token.partition('.')
    return normalize_school_code(prefix) if delimiter else DEFAULT_SCHOOL


def class_name_key(name):
    return ''.join(unicodedata.normalize('NFKC', name).split())


def seed_default_classes(db, timestamp):
    existing = {class_name_key(row['name']) for row in db.all('SELECT name FROM classes')}
    for grade, count in DEFAULT_CLASSES:
        for number in range(1, count + 1):
            name = f'{grade}（{number}）班'
            if class_name_key(name) not in existing:
                db.run('INSERT INTO classes(id,name,created_at,updated_at) VALUES(?,?,?,?)',
                       (str(uuid.uuid4()), name, timestamp, timestamp))


SCHEMA = '''
CREATE TABLE IF NOT EXISTS schools (
    code TEXT PRIMARY KEY, name TEXT NOT NULL, created_at INTEGER NOT NULL);
'''


class SchoolPlatform:
    def __init__(self, app, database_path: Path, service, build):
        self.app, self.service, self.build = app, service, build
        self.db = app[service.STORE_KEY]
        self.data_root = database_path.parent / (database_path.name + '.schools')
        self.runners: dict[str, web.AppRunner] = {}
        self.banban_handoffs = {}
        self.lock = asyncio.Lock()
        self.password_workers = PasswordWorkers()
        with self.db.transaction():
            now = service.now_ms()
            added = self.db.run('INSERT OR IGNORE INTO schools(code,name,created_at) VALUES(?,?,?)',
                                (DEFAULT_SCHOOL, DEFAULT_SCHOOL_NAME, now)).rowcount
            if 'school_no' not in {column['name'] for column in self.db.all('PRAGMA table_info(schools)')}:
                self.db.run('ALTER TABLE schools ADD COLUMN school_no INTEGER CHECK(school_no BETWEEN 1 AND 99)')
            if not self.db.one("SELECT 1 FROM sqlite_schema WHERE type='index' AND name='idx_schools_number'"):
                self.db.run('CREATE UNIQUE INDEX idx_schools_number ON schools(school_no)')
            if self.db.one('SELECT 1 FROM schools WHERE code=? AND school_no IS NULL', (PAPER_CARD_SCHOOL,)):
                self.db.run('UPDATE schools SET school_no=? WHERE code=?', (PAPER_CARD_SCHOOL_NO, PAPER_CARD_SCHOOL))
            if added and self.db.one('SELECT 1 FROM users LIMIT 1'):
                seed_default_classes(self.db, now)

    def install(self):
        self.app.middlewares.insert(1, self.route_school)
        self.app.on_startup.append(self.start)
        self.app.on_shutdown.append(self.shutdown)
        self.app.on_cleanup.insert(0, self.close)

    def register_routes(self, app):
        app.router.add_get('/api/schools', self.list_schools)
        app.router.add_post('/api/schools', self.create_school)
        app.router.add_put('/api/schools/current', self.switch_school)

    def school(self, code):
        row = self.db.one('SELECT code,name,school_no FROM schools WHERE code=?', (code,))
        return self.school_payload(row) if row else None

    @staticmethod
    def school_payload(row):
        data = {'code': row['code'], 'name': row['name']}
        if row['code'] == PAPER_CARD_SCHOOL:
            data.update(schoolName=row['name'], schoolNo=row['school_no'])
        return data

    def save_banban_handoff(self, operation_id, user, school_code, csrf, task):
        scope = self.service.sha256(csrf)
        self.banban_handoffs[scope] = (operation_id, user['id'], school_code, task)
        asyncio.get_running_loop().call_later(120, self.banban_handoffs.pop, scope, None)

    def take_banban_handoff(self, operation_id, user, school_code):
        scope = self.service.sha256(user['csrfToken'])
        item = self.banban_handoffs.get(scope)
        if item and item[:3] == (operation_id, user['id'], school_code):
            return self.banban_handoffs.pop(scope)[3]

    def login_school(self, body):
        code = normalize_school_code(body.get('schoolCode', DEFAULT_SCHOOL))
        return code if code == DEFAULT_SCHOOL or code in self.runners else None

    def session_store(self, token):
        code = token_school(token)
        if code == DEFAULT_SCHOOL:
            return self.db
        runner = self.runners.get(code)
        return runner.app[self.service.STORE_KEY] if runner else None

    def reserved_school_code(self, binding_code, *, replacing=None):
        school = self.school(binding_code.lower())
        return school is not None and school['code'] != replacing

    def available_bind_code(self, code, *, replacing=None, single_use=False):
        if self.reserved_school_code(code, replacing=None if single_use else replacing):
            return False
        key = self.service.sha256(code), self.service.now_ms()
        return not any(
            db.one('SELECT 1 FROM enrollment_codes WHERE code_hash=? AND expires_at>?',
                   (key[0], 0) if single_use else key)
            or (school != replacing and db.one(
                'SELECT 1 FROM school_enrollment WHERE code_hash=? AND expires_at>?', key))
            for school, db in self.school_stores()
        )

    def school_stores(self):
        yield DEFAULT_SCHOOL, self.db
        for code, runner in self.runners.items():
            yield code, runner.app[self.service.STORE_KEY]

    def binding_school(self, code, reusable):
        if not code or len(code) > 40:
            return DEFAULT_SCHOOL
        table = 'school_enrollment' if reusable else 'enrollment_codes'
        key = self.service.sha256(code), self.service.now_ms()
        for school, db in self.school_stores():
            if db.one(f'SELECT 1 FROM {table} WHERE code_hash=? AND expires_at>?', key):
                return school
        return DEFAULT_SCHOOL

    def staff_session(self, db, token_hash, *, user_id=None, allow_platform=False):
        args = (token_hash, self.service.now_ms())
        if db is self.db:
            row = db.one(STAFF_SESSION_SQL, args)
            if row and row['role'] == 'superadmin' and not allow_platform and row['active_school'] != DEFAULT_SCHOOL:
                return None
        else:
            row = self.db.one(STAFF_SESSION_SQL + " AND u.role='superadmin' AND s.active_school=?", (*args, db.school_code))
            if not row:
                row = db.one(STAFF_SESSION_SQL + " AND u.role<>'superadmin'", args)
        return row if row and (user_id is None or row['id'] == user_id) else None

    def staff_school(self, request):
        token = request.cookies.get('iceclass_session', '')
        school = token_school(token)
        if school != DEFAULT_SCHOOL or not token or request.path in PLATFORM_SESSION_PATHS:
            return school
        row = self.staff_session(self.db, self.service.sha256(token), allow_platform=True)
        if row and row['role'] == 'superadmin':
            return row['active_school']
        return DEFAULT_SCHOOL

    @web.middleware
    async def route_school(self, request, handler):
        path = request.path
        if (path == '/api/bootstrap' or path in PLATFORM_PATHS
                or not (path.startswith('/api/') or path in {'/ws/device', VOICE_SOCKET_PATH} or path in STUDENT_PAGES)):
            return await handler(request)

        # The outer application has already handled Expect before reaching middleware.
        # Forward a fresh header view so the selected application handles it once.
        if hdrs.EXPECT in request.headers:
            headers = CIMultiDict(request.headers)
            headers.popall(hdrs.EXPECT)
            forwarded = request.clone(headers=headers)
        else:
            forwarded = request

        if path in {STAFF_LOGIN, STUDENT_LOGIN} and request.method == 'POST':
            body = await self.service.read_json(forwarded) or {}
            code = self.login_school(body)
            if code is None:
                return self.service.json_response({'error': '请选择有效的学校。'}, 400)
            if path == STAFF_LOGIN and str(body.get('username', '')).strip().lower() == 'ice':
                code = DEFAULT_SCHOOL
        elif path in {BIND_CLASSES, BIND_DEVICE} and request.method == 'POST':
            body = await self.service.read_json(forwarded) or {}
            code = self.binding_school(self.service.normalize_code(body.get('code')),
                                       path == BIND_CLASSES or body.get('classId') is not None)
            # A single-use invitation may already have been consumed. Route a retry
            # by the hash of the independent device proof, never by device name.
            proof = body.get('enrollmentProof')
            if path == BIND_DEVICE and isinstance(proof, str) and re.fullmatch('[0-9a-f]{64}', proof):
                digest = self.service.sha256(proof)
                for school, db in self.school_stores():
                    if db.one('SELECT 1 FROM enrollment_receipts WHERE proof_hash=?', (digest,)):
                        code = school
                        break
        elif path == READING_CONNECT and request.method == 'POST':
            body = await self.service.read_json(forwarded) or {}
            token = body.get('launchToken')
            code = token_school(token) if isinstance(token, str) else DEFAULT_SCHOOL
        elif path.startswith('/api/student/') or path in STUDENT_PAGES:
            token = request.cookies.get('iceclass_student_session', '').removeprefix(REPORT_TOKEN_PREFIX)
            code = token_school(token)
        elif path.startswith('/api/reading/device/'):
            code = token_school(request.cookies.get(READING_COOKIE, ''))
        elif 'X-ICeClass-Scanner' in request.headers and (
                path == '/api/card-quiz/scan' or path.startswith('/api/card-quiz/pairs/')):
            code = normalize_school_code(request.query.get('school', DEFAULT_SCHOOL))
        else:
            authorization = request.headers.get('Authorization', '')
            code = token_school(authorization[7:]) if authorization.startswith('Bearer ') else self.staff_school(request)
            expected = request.headers.get('X-ICeClass-School')
            if expected is None and path.startswith('/api/card-quiz/images/'):
                expected = request.query.get('school')
            if expected and expected != code and path not in PLATFORM_SESSION_PATHS and (
                    authorization or request.cookies.get('iceclass_session')):
                return self.service.json_response({
                    'error': '当前学校已切换，请刷新页面后重试。', 'code': 'school_changed',
                }, 409)

        if code == DEFAULT_SCHOOL:
            return await handler(forwarded)
        runner = self.runners.get(code)
        if not runner:
            return self.service.json_response({'error': '学校会话已失效，请重新连接。'}, 401)
        # A child runner owns its routes, middleware, WebSockets and background tasks.
        # Use its aiohttp request entry point without a second listener or HTTP hop.
        return await runner.server.request_handler(forwarded)

    async def open_school(self, code, *, existing=False):
        account = self.db.one("SELECT id,username,display_name,created_at FROM users WHERE username='ICe' AND role='superadmin'")
        if not account:
            raise RuntimeError('缺少平台主管理员账号。')
        database = self.data_root / ('school-' + code) / 'iceclass.db'
        if existing and not database.is_file():
            raise RuntimeError(f'学校 {code} 的数据库不存在。')
        app = self.build(database, code, self)
        db = app[self.service.STORE_KEY]
        # The local row owns audit and other foreign keys. Authentication stays in the platform store.
        db.run("""INSERT OR IGNORE INTO users(id,username,display_name,role,password_hash,enabled,created_at,updated_at)
                  VALUES(?,?,?,'superadmin','!',1,?,?)""",
               (account['id'], account['username'], account['display_name'], account['created_at'], self.service.now_ms()))
        app.on_response_prepare.extend(self.app.on_response_prepare)
        runner = web.AppRunner(app)
        try:
            await runner.setup()
        except BaseException:
            with suppress(Exception):
                await runner.cleanup()
            with suppress(Exception):
                db.close()
            raise
        return runner

    async def start(self, _app):
        for row in self.db.all('SELECT code FROM schools WHERE code<>?', (DEFAULT_SCHOOL,)):
            self.runners[row['code']] = await self.open_school(row['code'], existing=True)

    async def shutdown(self, _app):
        await asyncio.gather(*(runner.shutdown() for runner in self.runners.values()))

    async def close(self, _app):
        for runner in self.runners.values():
            await runner.cleanup()
        self.runners.clear()

    @teacher_read('schools', '查看学校名称和学校编码', roles=('superadmin',))
    async def list_schools(self, _request):
        return self.service.json_response({
            'schools': [self.school_payload(row) for row in
                        self.db.all('SELECT code,name,school_no FROM schools ORDER BY created_at,code')],
        })

    def administrator(self, request):
        user = self.service.require_user(request)
        if isinstance(user, web.Response):
            return user
        if user['role'] != 'superadmin':
            return self.service.json_response({'error': '只有超级管理员能管理学校。'}, 403)
        return user

    @teacher_action('school.create', '创建学校', fields='name schoolCode', roles=('superadmin',),
                    impact='将建立独立的学校和班级空间。')
    async def create_school(self, request):
        user = self.administrator(request)
        if isinstance(user, web.Response):
            return user
        body = await self.service.read_json(request) or {}
        name = body.get('name')
        name = ' '.join(name.split()) if isinstance(name, str) else ''
        code = normalize_school_code(body.get('code'))
        if not 1 <= len(name) <= 50:
            return self.service.json_response({'error': '请填写 1 至 50 个字符的学校名称。'}, 400)
        if code is None:
            return self.service.json_response({'error': '学校编码需为 1 至 24 位英文字母或数字。'}, 400)
        async with self.lock:
            if self.school(code):
                return self.service.json_response({'error': '该学校编码已在使用。'}, 409)
            if not self.available_bind_code(code.upper()):
                return self.service.json_response({'error': '该编码正用作白板绑定码，请更换学校编码。'}, 409)
            runner = await self.open_school(code)
            try:
                user = self.administrator(request)
                if isinstance(user, web.Response):
                    await runner.cleanup()
                    return user
                # Validate again after initialization, which can yield to another request.
                if not self.available_bind_code(code.upper()):
                    await runner.cleanup()
                    return self.service.json_response({'error': '该编码正用作白板绑定码，请更换学校编码。'}, 409)
                with self.db.transaction():
                    self.db.run('INSERT INTO schools(code,name,created_at,school_no) VALUES(?,?,?,?)',
                                (code, name, self.service.now_ms(), PAPER_CARD_SCHOOL_NO if code == PAPER_CARD_SCHOOL else None))
                    self.service.audit(self.db, user['id'], 'school.create', 'school', code, name)
            except BaseException:
                await runner.cleanup()
                raise
            self.runners[code] = runner
        return self.service.json_response({'school': self.school(code)}, 201)

    @teacher_action('school.switch', '切换当前学校', fields='schoolCode continueTask', roles=('superadmin',),
                    impact='将切换当前账号进入的学校。确认列出的后续任务后，班班会在目标学校继续处理。')
    async def switch_school(self, request):
        body = await self.service.read_json(request) or {}
        user = self.administrator(request)
        if isinstance(user, web.Response):
            return user
        code = normalize_school_code(body.get('code'))
        school = self.school(code)
        if not school:
            return self.service.json_response({'error': '学校不存在。'}, 404)
        csrf = self.service.random_token(24)
        self.db.run('UPDATE sessions SET active_school=?,csrf_token=? WHERE token_hash=?',
                    (code, csrf, self.service.sha256(request.cookies['iceclass_session'])))
        return self.service.json_response({'school': school, 'csrfToken': csrf})
