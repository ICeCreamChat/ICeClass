"""Independent student identities and one-time printable credentials."""
from __future__ import annotations

import asyncio
import hmac
import re
import secrets
import sqlite3
from datetime import date, datetime

from aiohttp import web

from card_quiz_models import QuizError, array, fail, identifier, integer, new_id, revision, unique
from homework import SHANGHAI, school_year_start, today
from login_security import DUMMY_PASSWORD_HASH, LoginThrottle, PasswordWorkersBusy
from schools import DEFAULT_SCHOOL, PAPER_CARD_SCHOOL, PLATFORM_KEY, class_name_key, normalize_school_code, token_school
from student_report_demo import PAGE as DEMO_PAGE, TOKEN_PREFIX as DEMO_TOKEN_PREFIX, StudentReportDemo
from student_lesson_analysis import StudentLessonAnalysis
from student_reports import StudentReports
from teacher_capabilities import teacher_action, teacher_manual, teacher_read


SCHEMA = """
CREATE TABLE IF NOT EXISTS student_accounts (
 id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE, password_hash TEXT NOT NULL,
 class_id TEXT NOT NULL REFERENCES classes(id), student_id TEXT NOT NULL,
 holder_card_number INTEGER CHECK(holder_card_number BETWEEN 1 AND 157),
 revision INTEGER NOT NULL DEFAULT 1, enabled INTEGER NOT NULL DEFAULT 1 CHECK(enabled IN (0,1)),
 created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL,
 UNIQUE(class_id,student_id));
CREATE TABLE IF NOT EXISTS student_account_links (
 class_id TEXT NOT NULL REFERENCES classes(id), student_id TEXT NOT NULL,
 account_id TEXT NOT NULL REFERENCES student_accounts(id) ON DELETE CASCADE,
 PRIMARY KEY(class_id,student_id));
CREATE INDEX IF NOT EXISTS idx_student_links_account ON student_account_links(account_id,class_id);
CREATE TABLE IF NOT EXISTS student_account_versions (
 class_id TEXT PRIMARY KEY REFERENCES classes(id), revision INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS student_sessions (
 token_hash TEXT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES student_accounts(id) ON DELETE CASCADE,
 csrf_token TEXT NOT NULL, expires_at INTEGER NOT NULL, created_at INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS idx_student_sessions_account ON student_sessions(account_id);
CREATE INDEX IF NOT EXISTS idx_student_sessions_expiry ON student_sessions(expires_at);
"""
COOKIE = 'iceclass_student_session'
STUDENT_REASON = '学生本人专用入口，使用独立学生会话、本人密码及本人数据范围，不能以教师身份代办。'
LEGACY_NUMBER_CARD_LOGIN = "username GLOB ('[0-9][0-9]1[0-9][0-9][0-9]' || printf('%02d',holder_card_number))"
NEW_NUMBER_CARD_LOGIN = "username GLOB ('[0-9][0-9][0-9][0-9]1[0-9][0-9]' || printf('%02d',holder_card_number))"
NUMBER_CARD_LOGIN = f'({LEGACY_NUMBER_CARD_LOGIN} OR {NEW_NUMBER_CARD_LOGIN})'

# Keep the reservation if a class is removed after its personal accounts transfer.
CLASS_NUMBERS_SCHEMA = '''CREATE TABLE IF NOT EXISTS student_paper_class_numbers (
 entry_year INTEGER NOT NULL CHECK(entry_year BETWEEN 2000 AND 2099),
 class_no INTEGER NOT NULL CHECK(class_no BETWEEN 1 AND 99),
 class_id TEXT NOT NULL,
 PRIMARY KEY(entry_year,class_no), UNIQUE(entry_year,class_id));'''


def password_value(value):
    if not isinstance(value, str) or not re.fullmatch(r'[0-9]{6}', value):
        fail('学生密码须为 6 位数字。')
    return value


def requested_class_no(value):
    if value is None:
        return None
    if type(value) is int and 1 <= value <= 99:
        return value
    if not isinstance(value, str) or not re.fullmatch(r'0[1-9]|[1-9][0-9]', value):
        fail('班号须为 01-99 的两位数字。')
    return int(value)


def migrate_schema_v2(db):
    db.run_schema_script(SCHEMA)
    if 'holder_card_number' not in {col['name'] for col in db.all('PRAGMA table_info(student_accounts)')}:
        db.run('ALTER TABLE student_accounts ADD COLUMN holder_card_number INTEGER CHECK(holder_card_number BETWEEN 1 AND 157)')
    db.run('''CREATE UNIQUE INDEX IF NOT EXISTS idx_student_holder_cards
        ON student_accounts(class_id,holder_card_number) WHERE holder_card_number IS NOT NULL''')


class StudentAccounts(StudentReports):
    def __init__(self, app, service, quiz):
        self.service, self.quiz, self.db = service, quiz, app[service.STORE_KEY]
        self.platform = app[PLATFORM_KEY]
        self.new_paper_cards = self.db.school_code == PAPER_CARD_SCHOOL
        self.number_card_login = NUMBER_CARD_LOGIN if self.new_paper_cards else LEGACY_NUMBER_CARD_LOGIN
        self.pending_number_cards = f'holder_card_number IS NOT NULL AND NOT ({self.number_card_login})'
        self.demo = StudentReportDemo(self, COOKIE)
        with self.db.transaction():
            if self.new_paper_cards:
                self.db.run(CLASS_NUMBERS_SCHEMA)
            for row in self.db.all(f'''SELECT DISTINCT class_id FROM student_accounts
                    WHERE {self.pending_number_cards} ORDER BY class_id'''):
                cid = row['class_id']
                try:
                    self.migrate_number_card_logins(cid)
                except QuizError as error:
                    if error.status != 409:
                        raise
                    app[service.LOGGER_KEY].warning('班级 %s 的通用卡编号迁移待核对：%s', cid, error)
                else:
                    self.bump(cid)

    async def body(self, request):
        return await self.quiz.body(request, 64 * 1024)

    def class_revision(self, cid):
        row = self.db.one('SELECT revision FROM student_account_versions WHERE class_id=?', (cid,))
        return row['revision'] if row else 0

    def bump(self, cid):
        self.db.run('''INSERT INTO student_account_versions(class_id,revision) VALUES(?,1)
            ON CONFLICT(class_id) DO UPDATE SET revision=revision+1''', (cid,))

    def check_versions(self, cid, body, *, roster_revision=None, card_revision=None):
        current = (self.class_revision(cid),
                   self.quiz.roster(cid)[0] if roster_revision is None else roster_revision,
                   self.quiz.cards(cid)[0] if card_revision is None else card_revision)
        expected = tuple(revision(body.get(key)) for key in ('revision', 'rosterRevision', 'cardRevision'))
        if current != expected:
            fail('学生账号、名单或卡号已变化，请刷新后重新核对。', 409)

    def class_info(self, cid):
        row = self.db.one('SELECT name,enabled FROM classes WHERE id=?', (cid,))
        if not row:
            fail('班级不存在。', 404)
        return row

    def account_for(self, cid, sid):
        return self.db.one('''SELECT a.* FROM student_account_links l
            JOIN student_accounts a ON a.id=l.account_id WHERE l.class_id=? AND l.student_id=?''', (cid, sid))

    def class_code(self, name):
        match = self.service.CLASS_NAME_RE.fullmatch(name)
        if match and 1 <= int(match[2]) <= 99:
            return str({'一': 1, '二': 2, '三': 3}[match[1]]) + f'{int(match[2]):02d}'

    def school_fields(self):
        if not self.new_paper_cards:
            return {}
        school = self.platform.school(self.db.school_code)
        return {'schoolName': school['schoolName'], 'schoolNo': school['schoolNo']}

    @staticmethod
    def suggested_class_no(name):
        match = re.search(r'([0-9]+)\)?(?:班)?$', class_name_key(name))
        number = int(match[1]) if match else 0
        return number if 1 <= number <= 99 else 1

    def class_numbers(self, cid, year):
        rows = self.db.all('SELECT class_id,class_no FROM student_paper_class_numbers WHERE entry_year=?', (year,))
        return (next((row['class_no'] for row in rows if row['class_id'] == cid), None),
                {row['class_no'] for row in rows if row['class_id'] != cid})

    @staticmethod
    def available_class_no(requested, taken):
        return next((n for n in (*range(requested, 100), *range(1, requested)) if n not in taken), None)

    def reserve_class_no(self, cid, year, preferred, *, reject_reassignment=False):
        assigned, taken = self.class_numbers(cid, year)
        if assigned:
            if reject_reassignment and preferred != assigned:
                fail(f'{year} 年入学已分配班号 {assigned:02d}，请刷新后沿用该班号。', 409)
            return assigned
        number = self.available_class_no(preferred, taken)
        if number is None:
            fail('该入学年份的 01-99 班号均已使用。', 409)
        self.db.run('INSERT INTO student_paper_class_numbers(entry_year,class_no,class_id) VALUES(?,?,?)',
                    (year, number, cid))
        return number

    def entry_year(self, class_code, day):
        grade = int(class_code[0]) if class_code else 1
        return school_year_start(day) - (grade - 1)

    def number_card_plan(self, cid, name):
        preferred = self.suggested_class_no(name)
        year = self.entry_year(self.class_code(name), date.fromisoformat(today()))
        class_nos_by_year = {}
        for row in self.db.all('SELECT entry_year,class_id,class_no FROM student_paper_class_numbers ORDER BY entry_year,class_no'):
            choices = class_nos_by_year.setdefault(row['entry_year'], {'taken': []})
            if row['class_id'] == cid:
                choices['assigned'] = row['class_no']
            else:
                choices['taken'].append(row['class_no'])
        current = class_nos_by_year.get(year, {})
        assigned, taken = current.get('assigned'), current.get('taken', [])
        number = assigned or self.available_class_no(preferred, taken)
        plan = {'entryYear': year, 'suggestedClassNo': f'{preferred:02d}',
                'personalClassNo': f'{number:02d}' if number else '', 'classNosByYear': class_nos_by_year}
        prefix = self.issued_number_card_prefix(cid)
        if prefix:
            return {**plan, 'prefix': prefix, 'classNo': prefix[-2:] if len(prefix) == 7 else ''}
        return {**plan, 'stem': f"{self.school_fields()['schoolNo']:02d}{year % 100:02d}1",
                'classNo': plan['personalClassNo'], 'unavailableClassNos': taken, 'assigned': bool(assigned)}

    def roster_state(self, cid):
        room = self.class_info(cid)
        roster_revision, roster = self.quiz.roster(cid)
        card_revision, cards = self.quiz.cards(cid)
        rows = self.db.all('''SELECT l.student_id AS linked_student,a.* FROM student_account_links l
            JOIN student_accounts a ON a.id=l.account_id WHERE l.class_id=?''', (cid,))
        accounts = {row['linked_student']: row for row in rows}
        return room, roster_revision, roster, card_revision, cards['bindings'], accounts

    def payload(self, cid, user):
        room, roster_revision, roster, card_revision, bindings, accounts = self.roster_state(cid)
        students = []
        for student in roster:
            account = accounts.get(student['id'])
            active = bool(account and account['class_id'] == cid and account['student_id'] == student['id'])
            students.append({'studentId': student['id'], 'name': student['name'],
                             'cardNumber': bindings.get(student['id']),
                             'accountId': account['id'] if account else None,
                             'username': account['username'] if account else None,
                             'accountRevision': account['revision'] if account else None,
                             'activeHere': active})
        can_edit = bool(self.service.can_access_class(self.db, user, cid, include_teaching=False))
        number_cards = self.db.all(f'''SELECT id AS accountId,holder_card_number AS cardNumber,
            CASE WHEN ? AND {self.number_card_login} THEN username END AS username FROM student_accounts
            WHERE class_id=? AND holder_card_number IS NOT NULL ORDER BY holder_card_number''', (can_edit, cid))
        plan = {'numberCardPlan': self.number_card_plan(cid, room['name'])} if self.new_paper_cards and can_edit else {}
        return {'classId': cid, 'className': room['name'], 'classCode': self.class_code(room['name']), 'numberCards': number_cards,
                'revision': self.class_revision(cid), 'rosterRevision': roster_revision,
                'cardRevision': card_revision, 'students': students, 'canEdit': can_edit, **self.school_fields(), **plan}

    def teacher(self, request, *, edit=False):
        user = self.quiz.staff(request)
        cid = identifier(request.match_info['class_id'])
        self.quiz.access(user, cid, edit=edit)
        return user, cid

    @teacher_read('student.accounts', '查看班级学生账号', target='class')
    async def get_accounts(self, request):
        user, cid = self.teacher(request)
        return self.quiz.reply(self.payload(cid, user))

    def credential(self, account, password, *, class_name, card_number):
        cid, sid = account['class_id'], account['student_id']
        number = account.get('holder_card_number')
        return {'accountId': account['id'], 'username': account['username'], 'password': password,
                'classId': cid, 'className': class_name, 'studentId': sid, 'cardNumber': card_number,
                **({'schoolCode': self.db.school_code} if self.db.school_code != DEFAULT_SCHOOL else {}),
                **self.school_fields(),
                **({'numberCard': True} if number else {})}

    def credential_batch(self, payload, accounts, prepared):
        bindings = {s['studentId']: s['cardNumber'] for s in payload['students']}
        return [self.credential(account, password, class_name=payload['className'],
                                card_number=account.get('holder_card_number') or bindings.get(account['student_id']))
                for account, (password, _) in zip(accounts, prepared)]

    def class_code_at_issue(self, cid, issued_at, current_code):
        change = self.db.one('''SELECT CASE WHEN action='class.rename' AND json_valid(detail)
                THEN json_extract(detail,'$.previousName') END AS previous_name FROM audit_events
            WHERE target_type='class' AND target_id=? AND action IN ('class.rename','class.update')
            AND created_at>? ORDER BY created_at,rowid LIMIT 1''', (cid, issued_at))
        if not change:
            return current_code
        if change['previous_name']:
            return self.class_code(change['previous_name'])
        # Single-class edits record the resulting name. Find the last name recorded by issuance.
        prior = self.db.one('''SELECT CASE WHEN action='class.create' THEN detail
                WHEN json_valid(detail) THEN json_extract(detail,'$.name') END AS name FROM audit_events
            WHERE target_type='class' AND target_id=? AND action IN ('class.create','class.rename','class.update')
            AND created_at<=? ORDER BY created_at DESC,rowid DESC LIMIT 1''', (cid, issued_at))
        if not prior or not prior['name']:
            fail('缺少首次发卡时的班级名称，请核对通用卡号段。', 409)
        return self.class_code(prior['name'])

    def issued_number_card_prefix(self, cid):
        batch = self.db.one(f'''SELECT substr(username,1,length(username)-length(printf('%02d',holder_card_number))) AS prefix
            FROM student_accounts WHERE class_id=? AND holder_card_number IS NOT NULL AND {self.number_card_login}
            ORDER BY holder_card_number LIMIT 1''', (cid,))
        return batch['prefix'] if batch else None

    def number_card_prefix(self, cid, class_name, preferred):
        issued = self.issued_number_card_prefix(cid)
        if issued:
            if self.new_paper_cards and preferred is not None and len(issued) == 7:
                # Additional cards use the year encoded in the original prefix.
                year = 2000 + int(issued[2:4])
                assigned, _ = self.class_numbers(cid, year)
                if assigned is not None:
                    self.reserve_class_no(cid, year, preferred, reject_reassignment=True)
            return issued
        class_code = self.class_code(class_name)
        first_issued_at = self.db.one('''SELECT MIN(created_at) AS issued_at FROM student_accounts
            WHERE class_id=? AND holder_card_number IS NOT NULL''', (cid,))['issued_at']
        if first_issued_at is None:
            issue_day = date.fromisoformat(today())
            if self.new_paper_cards:
                year = self.entry_year(class_code, issue_day)
                number = self.reserve_class_no(
                    cid, year, preferred or self.suggested_class_no(class_name),
                    reject_reassignment=preferred is not None)
                return f"{self.school_fields()['schoolNo']:02d}{year % 100:02d}1{number:02d}"
        else:
            # The first edition allocated prefixes by class and availability, without an encoded year.
            try:
                issue_day = datetime.fromtimestamp(first_issued_at / 1000, SHANGHAI).date()
            except (OSError, OverflowError, TypeError, ValueError):
                fail('首次发卡时间无效，请核对通用卡号段。', 409)
            class_code = self.class_code_at_issue(cid, first_issued_at, class_code)
        entry_year = self.entry_year(class_code, issue_day)
        if first_issued_at is not None and not 2000 <= entry_year <= 2099:
            fail('首次发卡时间超出入学年份范围，请核对通用卡号段。', 409)
        legacy_only = f' AND NOT ({NEW_NUMBER_CARD_LOGIN})' if self.new_paper_cards else ''
        occupied = {row['prefix'] for row in self.db.all(f'''SELECT DISTINCT substr(username,1,6) AS prefix
            FROM student_accounts WHERE holder_card_number IS NOT NULL AND class_id<>?{legacy_only}''', (cid,))}
        codes = [class_code] if class_code else (f'{n:03d}' for n in range(100))
        for code in codes:
            prefix = f'{entry_year % 100:02d}1{code}'
            if prefix not in occupied:
                return prefix
        fail('该入学年份的通用卡班号已被占用，请核对班级。', 409)

    def number_card_username(self, prefix, number, account_id):
        username = f'{prefix}{number:02d}'
        if self.db.one('SELECT 1 FROM student_accounts WHERE username=? AND id<>?', (username, account_id)):
            fail('该通用卡编号已由其他账号使用，请核对入学年份、班级和卡号。', 409)
        return username

    def migrate_number_card_logins(self, cid, preferred=None):
        pending = self.db.all(f'''SELECT id,holder_card_number FROM student_accounts
            WHERE class_id=? AND {self.pending_number_cards}''', (cid,))
        if pending:
            # Only a known old primary proves that every login for that account used a retired number.
            self.db.run('''DELETE FROM student_sessions WHERE account_id IN (
                SELECT id FROM student_accounts WHERE class_id=? AND holder_card_number IS NOT NULL
                AND username GLOB ('[0-9][0-9]0[0-9][0-9]' || printf('%03d',holder_card_number)))''', (cid,))
        prefix = self.number_card_prefix(cid, self.class_info(cid)['name'], preferred)
        # Check the whole class before renaming any row, including when startup must defer a conflicting class.
        renamed = {card['id']: self.number_card_username(prefix, card['holder_card_number'], card['id'])
                   for card in pending}
        now = self.service.now_ms()
        for aid, username in renamed.items():
            self.db.run('UPDATE student_accounts SET username=?,revision=revision+1,updated_at=? WHERE id=?',
                        (username, now, aid))
        return prefix, renamed

    async def write_number_cards(self, request, *, reset=False):
        user, cid = self.teacher(request, edit=True)
        body = await self.body(request)
        self.check_versions(cid, body)
        first = integer(body.get('firstNumber'), '起始卡号', 1, 157)
        last = integer(body.get('lastNumber'), '结束卡号', first, 157)
        preferred = requested_class_no(body.get('classNo')) if self.new_paper_cards and not reset else None
        existing = {a['holder_card_number']: a for a in self.db.all('''SELECT * FROM student_accounts
                    WHERE class_id=? AND holder_card_number BETWEEN ? AND ?''', (cid, first, last))}
        if reset and len(existing) != last - first + 1:
            fail('所选号段含未发放的纸卡，请先生成或调整号段。', 409)
        accounts = [existing[n] if reset else {'id': new_id(), 'class_id': cid, 'student_id': new_id(), 'holder_card_number': n}
                    for n in range(first, last + 1) if reset or n not in existing]
        prepared = await self.new_passwords(accounts)
        with self.db.transaction():
            user, cid = self.teacher(request, edit=True)
            self.check_versions(cid, body)
            prefix, renamed = self.migrate_number_card_logins(cid, preferred)
            now = self.service.now_ms()
            for account, (_, encoded) in zip(accounts, prepared):
                n = account['holder_card_number']
                if reset:
                    account['username'] = renamed.get(account['id'], account['username'])
                    self.db.run('UPDATE student_accounts SET password_hash=?,revision=revision+1,updated_at=? WHERE id=?',
                                (encoded, now, account['id']))
                    self.db.run('DELETE FROM student_sessions WHERE account_id=?', (account['id'],))
                else:
                    account['username'] = self.number_card_username(prefix, n, account['id'])
                    self.db.run('''INSERT INTO student_accounts
                        (id,username,password_hash,class_id,student_id,holder_card_number,created_at,updated_at)
                        VALUES(?,?,?,?,?,?,?,?)''', (account['id'], account['username'], encoded, cid, account['student_id'], n, now, now))
            if renamed or accounts:
                self.bump(cid)
            if accounts:
                action = 'reset' if reset else 'issue'
                self.quiz.audit(user, 'student.number_cards.' + action, 'class', cid, f'按号发卡 {first}-{last}，共 {len(accounts)} 张')
        result = self.payload(cid, user)
        result['credentials'] = self.credential_batch(result, accounts, prepared)
        return self.quiz.reply(result)

    @teacher_action('student.number_cards.issue', '为本班通用纸卡生成登录编号和密码', target='class', head_only=True,
                    fields='revision rosterRevision cardRevision firstNumber lastNumber classNo', workflow='private-result',
                    impact='仅生成号段内缺失的通用卡账号。密码仅在本次发放表显示。')
    async def issue_number_cards(self, request):
        return await self.write_number_cards(request)

    @teacher_action('student.number_cards.reset', '重置所选通用卡密码并补印', target='class', head_only=True,
                    fields='revision rosterRevision cardRevision firstNumber lastNumber', workflow='private-result',
                    impact='所选通用卡的旧密码和旧登录会话失效，新密码仅在本次发放表显示。')
    async def reset_number_cards(self, request):
        return await self.write_number_cards(request, reset=True)

    async def new_passwords(self, accounts):
        number_accounts = [a['id'] for a in accounts if a.get('holder_card_number')]
        demo_hashes = {}
        if number_accounts:
            placeholders = ','.join('?' for _ in number_accounts)
            demo_hashes = {row['account_id']: row['password_hash'] for row in self.db.all(
                f'SELECT account_id,password_hash FROM student_report_demo_access WHERE account_id IN ({placeholders})',
                number_accounts)}
        def prepare():
            result = []
            for account in accounts:
                password = f'{secrets.randbelow(1_000_000):06d}'
                reserved = (account.get('password_hash'), demo_hashes.get(account['id']))
                while any(encoded and self.service.verify_password(password, encoded) for encoded in reserved):
                    password = f'{(int(password) + 1) % 1_000_000:06d}'
                result.append((password, self.service.hash_password(password)))
            return result
        return await asyncio.to_thread(prepare)

    @teacher_action('student.accounts.create', '批量生成学生账号', target='class', head_only=True,
                    fields='revision rosterRevision cardRevision entryYear classCode classNo', workflow='private-result',
                    impact='为尚未创建账号的学生生成独立初始密码，仅在本次结果中发放。')
    async def create_accounts(self, request):
        user, cid = self.teacher(request, edit=True)
        body = await self.body(request)
        self.check_versions(cid, body)
        year = integer(body.get('entryYear'), '入学年份', 2000, 2099)
        code = body.get('classCode')
        preferred = None
        if self.new_paper_cards:
            preferred = requested_class_no(body.get('classNo'))
            if preferred is None and isinstance(code, str) and re.fullmatch(r'[123](?:0[1-9]|[1-9][0-9])', code):
                preferred = int(code[1:])
        elif not isinstance(code, str) or not re.fullmatch(r'[123][0-9]{2}', code) or code.endswith('00'):
            fail('班级编码须为三位数字，如高一（9）班为 109。')
        snapshot = self.payload(cid, user)
        selected = [s for s in snapshot['students'] if s['cardNumber'] is not None and s['accountId'] is None]
        if not selected and any(s['accountId'] is None for s in snapshot['students']):
            fail('请先给需要生成账号的学生分配并保存卡号。')
        accounts = [{'id': new_id(), 'card_number': s['cardNumber'], 'class_id': cid,
                     'student_id': s['studentId']} for s in selected]
        prepared = await self.new_passwords(accounts)
        timestamp = self.service.now_ms()
        try:
            with self.db.transaction():
                self.teacher(request, edit=True)
                self.check_versions(cid, body)
                prefix = f'{year % 100:02d}{code}'
                if self.new_paper_cards and accounts:
                    number = self.reserve_class_no(
                        cid, year, preferred or self.suggested_class_no(snapshot['className']),
                        reject_reassignment=body.get('classNo') is not None)
                    prefix = f"{self.school_fields()['schoolNo']:02d}{year % 100:02d}2{number:02d}"
                for account, (_, encoded) in zip(accounts, prepared):
                    account['username'] = f'{prefix}{account["card_number"]:02d}'
                    self.db.run('''INSERT INTO student_accounts
                        (id,username,password_hash,class_id,student_id,created_at,updated_at) VALUES(?,?,?,?,?,?,?)''',
                                (account['id'], account['username'], encoded, cid, account['student_id'], timestamp, timestamp))
                    self.db.run('INSERT INTO student_account_links(class_id,student_id,account_id) VALUES(?,?,?)',
                                (cid, account['student_id'], account['id']))
                if accounts:
                    self.bump(cid)
                    self.quiz.audit(user, 'student.accounts.create', 'class', cid, f'生成 {len(accounts)} 个学生账号')
        except sqlite3.IntegrityError:
            fail('账号编号已被使用，请核对入学年份、班级编码和卡号；原有账号与历史均未修改。', 409)
        result = self.payload(cid, user)
        result['credentials'] = self.credential_batch(result, accounts, prepared)
        return self.quiz.reply(result)

    @teacher_action('student.accounts.reset', '重置学生密码并准备发放或打印', target='class', head_only=True,
                    fields='revision rosterRevision cardRevision studentIds', workflow='private-result',
                    impact='所选学生的旧密码及旧登录会话立即失效，新密码仅在本次结果中发放。')
    async def reset_accounts(self, request):
        user, cid = self.teacher(request, edit=True)
        body = await self.body(request)
        ids = [identifier(sid) for sid in array(body.get('studentIds'), 157, '学生编号')]
        if not ids:
            fail('请选择需要重置密码的学生。')
        unique(ids, '学生编号')
        _, roster_revision, roster, card_revision, _, linked = self.roster_state(cid)
        self.check_versions(cid, body, roster_revision=roster_revision, card_revision=card_revision)
        roster_ids = {s['id'] for s in roster}
        accounts = []
        for sid in ids:
            account = linked.get(sid)
            if sid not in roster_ids or not account or account['class_id'] != cid or account['student_id'] != sid:
                fail('只能重置当前关联本班名单的学生账号；请先生成账号或核对转班情况。', 409)
            accounts.append(account)
        prepared = await self.new_passwords(accounts)
        with self.db.transaction():
            user, _ = self.teacher(request, edit=True)
            self.check_versions(cid, body)
            for account, (_, encoded) in zip(accounts, prepared):
                self.db.run('UPDATE student_accounts SET password_hash=?,revision=revision+1,updated_at=? WHERE id=?',
                            (encoded, self.service.now_ms(), account['id']))
                self.db.run('DELETE FROM student_sessions WHERE account_id=?', (account['id'],))
            self.bump(cid)
            self.quiz.audit(user, 'student.accounts.reset', 'class', cid, f'重置 {len(accounts)} 个学生密码')
        result = self.payload(cid, user)
        result['credentials'] = self.credential_batch(result, accounts, prepared)
        return self.quiz.reply(result)

    @teacher_action('student.accounts.link', '升班或转班时关联原学生账号', target='class', head_only=True,
                    fields='revision rosterRevision cardRevision studentId username',
                    impact='保留原账号与历史，将当前纸卡及名单身份关联到目标班级；同时核验原班管理权限。')
    async def link_account(self, request):
        user, cid = self.teacher(request, edit=True)
        body = await self.body(request)
        sid, username = identifier(body.get('studentId')), identifier(body.get('username'))
        with self.db.transaction():
            user, cid = self.teacher(request, edit=True)
            self.check_versions(cid, body)
            if sid not in {s['id'] for s in self.quiz.roster(cid)[1]}:
                fail('目标学生不在当前班级名单中。')
            account = self.db.one('SELECT * FROM student_accounts WHERE username=? AND enabled=1 AND holder_card_number IS NULL', (username,))
            if not account:
                fail('原学生账号不存在。', 404)
            if not self.service.can_access_class(self.db, user, account['class_id'],
                                                 include_disabled=True, include_teaching=False):
                fail('没有原班级的学生管理权限，请由同时管理两个班级的老师关联。', 403)
            existing = self.account_for(cid, sid)
            if existing and existing['id'] != account['id']:
                fail('此名单编号已属于另一个学生账号，不能覆盖其历史。', 409)
            old_cid = account['class_id']
            if old_cid == cid and account['student_id'] == sid:
                return self.quiz.reply(self.payload(cid, user))
            if old_cid == cid and account['student_id'] in {s['id'] for s in self.quiz.roster(cid)[1]}:
                fail('原名单编号仍在本班使用，请先核对名单，不能将两位学生合并。', 409)
            self.db.run('INSERT OR IGNORE INTO student_account_links(class_id,student_id,account_id) VALUES(?,?,?)',
                        (cid, sid, account['id']))
            self.db.run('UPDATE student_accounts SET class_id=?,student_id=?,revision=revision+1,updated_at=? WHERE id=?',
                        (cid, sid, self.service.now_ms(), account['id']))
            for changed_class in {cid, old_cid}:
                self.bump(changed_class)
            self.quiz.audit(user, 'student.accounts.link', 'class', cid, '关联原学生账号 ' + account['username'])
        return self.quiz.reply(self.payload(cid, user))

    def require_student(self, request):
        if ('Authorization' in request.headers or self.service.is_classroom_request(request)
                or 'X-ICeClass-Device-Id' in request.headers):
            fail('请使用学生账号登录。', 401)
        token = request.cookies.get(COOKIE)
        account = self.db.one(f'''SELECT a.*,s.csrf_token,s.token_hash FROM student_sessions s
            JOIN student_accounts a ON a.id=s.account_id JOIN classes c ON c.id=a.class_id
            WHERE s.token_hash=? AND s.expires_at>? AND a.enabled=1 AND c.enabled=1
            AND (holder_card_number IS NULL OR {self.number_card_login})''',
                              (self.service.sha256(token), self.service.now_ms())) if token else None
        if not account:
            fail('学生登录已失效，请重新登录。', 401)
        if request.method not in {'GET', 'HEAD', 'OPTIONS'}:
            supplied = request.headers.get('X-CSRF-Token', '')
            if not supplied or not supplied.isascii() or not hmac.compare_digest(supplied, account['csrf_token']):
                fail('页面凭证已失效，请刷新后重试。', 403)
        return account

    def active_report_account(self, account_id, class_id, holder_card_number):
        return self.db.one(f'''SELECT a.id,a.class_id,a.holder_card_number FROM student_accounts a
            JOIN classes c ON c.id=a.class_id WHERE a.id=? AND a.class_id=? AND a.holder_card_number IS ?
            AND a.enabled=1 AND c.enabled=1 AND (holder_card_number IS NULL OR {self.number_card_login})''',
                           (account_id, class_id, holder_card_number))

    def public_student(self, account):
        sid, cid = account['student_id'], account['class_id']
        number = account.get('holder_card_number')
        active = not number and sid in {s['id'] for s in self.quiz.roster(cid)[1]}
        return {'id': account['id'], 'username': account['username'], 'classId': cid,
                'className': self.class_info(cid)['name'], 'csrfToken': account['csrf_token'],
                'schoolCode': self.db.school_code, **self.school_fields(),
                'numberCard': bool(number),
                'cardNumber': self.quiz.cards(cid)[1]['bindings'].get(sid) if active else number}

    async def check_password(self, request, account, password, username, *, demo_hash=None):
        throttle = LoginThrottle(self.db, request, username, self.service.sha256, student=True)
        if throttle.blocked_until(self.service.now_ms()):
            fail('密码输入错误次数过多，请稍后重试。', 429)
        valid, demo = False, False
        if isinstance(password, str) and re.fullmatch(r'[0-9]{6}', password):
            def verify():
                primary = self.service.verify_password(password, account['password_hash'] if account else DUMMY_PASSWORD_HASH)
                secondary = not primary and self.service.verify_password(password, demo_hash or DUMMY_PASSWORD_HASH)
                return bool(account and primary), bool(demo_hash and secondary)

            try:
                valid, demo = await request.app[PLATFORM_KEY].password_workers.run(verify)
            except PasswordWorkersBusy:
                fail('当前登录请求较多，请稍后重试。', 429)
        timestamp = self.service.now_ms()
        if not (valid or demo):
            _, blocked = throttle.reject(timestamp)
            if blocked:
                fail('密码输入错误次数过多，请稍后重试。', 429)
            message = '纸卡登录号或密码错误' if self.new_paper_cards else '学生编号或密码错误。'
            fail(message, 401, 'invalid_credentials')
        with self.db.transaction():
            if throttle.blocked_until(timestamp):
                fail('密码输入错误次数过多，请稍后重试。', 429)
            throttle.clear()
        return demo

    @teacher_manual(STUDENT_REASON)
    async def login(self, request):
        body = await self.body(request)
        username = body.get('username')
        username = username.strip() if isinstance(username, str) else ''
        if self.new_paper_cards:
            username = re.sub(r'[\s-]+', '', username)
        if not re.fullmatch(r'[0-9]{7,10}' if self.new_paper_cards else r'[0-9]{7,9}', username):
            username = ''
        account = self.db.one(f'''SELECT a.*,d.password_hash AS demo_hash FROM student_accounts a JOIN classes c ON c.id=a.class_id
            LEFT JOIN student_report_demo_access d ON d.account_id=a.id AND a.holder_card_number IS NOT NULL
            WHERE a.username=? AND a.enabled=1 AND c.enabled=1
            AND (holder_card_number IS NULL OR {self.number_card_login})''', (username,))
        demo_hash = account['demo_hash'] if account else None
        demo = await self.check_password(request, account, body.get('password'), username, demo_hash=demo_hash)
        token, csrf = self.db.issue_token(), self.service.random_token(24)
        timestamp = self.service.now_ms()
        expires = timestamp + self.service.SESSION_DAYS * 86_400_000
        with self.db.transaction():
            current = self.db.one('SELECT * FROM student_accounts WHERE id=? AND username=? AND enabled=1',
                                  (account['id'], username))
            if not current or current['revision'] != account['revision'] or not self.class_info(current['class_id'])['enabled']:
                fail('账号已变化，请重新登录。', 401)
            if demo:
                token = DEMO_TOKEN_PREFIX + token
                self.demo.start(account, demo_hash, token, csrf, expires)
                student = {'username': username, 'reportExample': True, 'csrfToken': csrf, 'schoolCode': self.db.school_code}
            else:
                self.db.run('INSERT INTO student_sessions(token_hash,account_id,csrf_token,expires_at,created_at) VALUES(?,?,?,?,?)',
                            (self.service.sha256(token), account['id'], csrf, expires, timestamp))
                account['csrf_token'] = csrf
                student = self.public_student(account)
        response = self.quiz.reply({'student': student})
        response.set_cookie(COOKIE, token, path='/', httponly=True, secure=True, samesite='Strict',
                            max_age=self.service.SESSION_DAYS * 86_400)
        return response

    @teacher_manual(STUDENT_REASON)
    async def session(self, request):
        try:
            account = self.require_student(request)
        except QuizError as error:
            if error.status == 401:
                return self.quiz.reply({'authenticated': False})
            raise
        return self.quiz.reply({'authenticated': True, 'student': self.public_student(account)})

    @teacher_manual(STUDENT_REASON)
    async def logout(self, request):
        if self.demo.has_cookie(request):
            self.demo.logout(request)
        else:
            account = self.require_student(request)
            self.db.run('DELETE FROM student_sessions WHERE token_hash=?', (account['token_hash'],))
        response = self.quiz.reply({'ok': True})
        response.del_cookie(COOKIE, path='/', secure=True, httponly=True, samesite='Strict')
        return response

    @teacher_manual(STUDENT_REASON)
    async def change_password(self, request):
        account = self.require_student(request)
        if account.get('holder_card_number'):
            fail('通用卡使用纸面固定密码，请联系本班老师换发。', 403)
        body = await self.body(request)
        password = password_value(body.get('newPassword'))
        await self.check_password(request, account, body.get('currentPassword'), account['username'])
        encoded = await asyncio.to_thread(self.service.hash_password, password)
        with self.db.transaction():
            current = self.require_student(request)
            if current['revision'] != account['revision']:
                fail('账号已变化，请重新登录后重试。', 409)
            self.db.run('UPDATE student_accounts SET password_hash=?,revision=revision+1,updated_at=? WHERE id=?',
                        (encoded, self.service.now_ms(), account['id']))
            self.db.run('DELETE FROM student_sessions WHERE account_id=?', (account['id'],))
            self.bump(current['class_id'])
        response = self.quiz.reply({'ok': True, 'reauthenticate': True})
        response.del_cookie(COOKIE, path='/', secure=True, httponly=True, samesite='Strict')
        return response

    @teacher_manual(STUDENT_REASON)
    async def card(self, request):
        account = self.require_student(request)
        body = await self.body(request)
        await self.check_password(request, account, body.get('password'), account['username'])
        current = self.require_student(request)
        if current['revision'] != account['revision']:
            fail('账号已变化，请刷新后重新核对。', 409)
        student = self.public_student(current)
        if student['cardNumber'] is None:
            fail('当前名单或卡号尚未关联，请联系班主任。', 409)
        return self.quiz.reply({'card': self.credential(current, body['password'], class_name=student['className'],
                                                         card_number=student['cardNumber'])})


def install(app, service, quiz, banban):
    feature = StudentAccounts(app, service, quiz)
    lesson_analysis = StudentLessonAnalysis(feature, banban)
    app.on_cleanup.append(lesson_analysis.close)

    @web.middleware
    async def errors(request, handler):
        if request.method in {'GET', 'HEAD'}:
            school = normalize_school_code(request.query.get('school'))
            if request.path == DEMO_PAGE and (school and feature.db.school_code != school or not feature.demo.session(request)):
                query = {'school': school} if school else {}
                raise web.HTTPFound(location=request.rel_url.with_path('/student').with_query(query),
                                    headers={'Cache-Control': 'no-store'})
            if request.path in {'/student', '/student/', '/card-quiz/student.html'}:
                token = request.cookies.get(COOKIE, '')
                if not token or school and token_school(token.removeprefix(DEMO_TOKEN_PREFIX)) != school:
                    params = {'login': 'student'}
                    if school:
                        params['school'] = school
                    raise web.HTTPFound(location=request.rel_url.with_path('/').with_query(params),
                                        headers={'Cache-Control': 'no-store'})
                if feature.demo.session(request):
                    code = feature.db.school_code
                    query = {'school': code} if code != DEFAULT_SCHOOL or school else {}
                    raise web.HTTPFound(location=request.rel_url.with_path(DEMO_PAGE).with_query(query),
                                        headers={'Cache-Control': 'no-store'})
        if not request.path.startswith('/api/student/'):
            return await handler(request)
        try:
            return await handler(request)
        except QuizError as error:
            return quiz.reply({'error': str(error), 'code': error.code}, error.status)
        except web.HTTPException as error:
            return quiz.reply({'error': error.reason}, error.status)

    app.middlewares.append(errors)
    base = '/api/card-quiz/classes/{class_id}/students'
    app.router.add_get(base, feature.get_accounts)
    app.router.add_post(base, feature.create_accounts)
    app.router.add_post(base + '/reset', feature.reset_accounts)
    app.router.add_post(base + '/link', feature.link_account)
    app.router.add_post(base + '/number-cards', feature.issue_number_cards)
    app.router.add_post(base + '/number-cards/reset', feature.reset_number_cards)
    for method, path, handler in (
        ('POST', '/login', feature.login), ('GET', '/session', feature.session),
        ('GET', '/report-example', feature.demo.report),
        ('POST', '/logout', feature.logout), ('PUT', '/password', feature.change_password),
        ('POST', '/card', feature.card), ('GET', '/report', feature.report), ('GET', '/images/{id}', feature.image),
        ('POST', '/report/{id}/analysis', lesson_analysis.analyze),
    ):
        app.router.add_route(method, '/api/student' + path, handler)
    return feature
