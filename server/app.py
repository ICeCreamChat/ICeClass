#!/usr/bin/env python3
"""ICeClass classroom learning and management service."""

from __future__ import annotations

import asyncio
import base64
import csv
import hashlib
import hmac
import io
import json
import logging
import mimetypes
import os
import re
import secrets
import signal
import sqlite3
import stat
import sys
import time
import uuid
import wave
from collections import defaultdict
from collections.abc import Iterable
from contextlib import contextmanager, suppress
from datetime import datetime
from pathlib import Path
from typing import Any

from aiohttp import ETag, WSMsgType, web
from aiohttp.web_response import ContentCoding
from reading import SHANGHAI, install_reading
from permissions import (GRADES, STAFF_ROLES, SCHOOL_ROLES, MANAGER_ROLES, scope_sql,
                         class_ids, can_manage_user, managed_roles, capabilities, class_grade, can_manage_grade,
                         director_scope_sql, managed_class_grade, migrate_user_grades, normalize_grade as normalize_class_grade)
from management import install_management, check_enrollment_limit, check_school_code, record_computer_info, device_summary
from banban import install_banban
from banban_math_reviews import install_math_reviews
from banban_history import HISTORY_KEY as BANBAN_HISTORY_KEY
from banban_web_asr import VOICE_SOCKET_PATH, WebVoiceRecognition, web_voice_origin
from desktop_release import install_desktop_updates
from update_payloads import PayloadResponse, UpdatePayloads, install_update_payloads, install_desktop_update_activity
from client_downloads import install_client_downloads
from island import install_island
from feedback import install_feedback
from client_diagnostics import install_client_diagnostics, cleanup_client_diagnostics
from ideas import IDEAS_KEY, install_ideas
from homework import install_homework
from card_quiz import CardQuizImageResponse, install as install_card_quiz
from student_accounts import install as install_student_accounts
from acknowledgements import install_acknowledgements
from teacher_capabilities import teacher_action, teacher_read, teacher_manual
from self_study import install_self_study
from schools import DEFAULT_SCHOOL, PLATFORM_KEY, PLATFORM_PATHS, PLATFORM_SESSION_PATHS, SchoolPlatform, class_name_key, seed_default_classes, token_school
from login_security import DUMMY_PASSWORD_HASH, LOGIN_FAILURE_LIMIT, LoginThrottle, PasswordWorkersBusy
from videobooth_connect import install as install_videobooth_connect
from version import SERVER_VERSION


ROOT = Path(__file__).resolve().parent.parent
WEB_ROOT = ROOT / "web_controller"
RECEIVER_RELEASE_ROOT = ROOT / "receiver_release"
RECEIVER_EXECUTABLE_NAME = "ICeClass.exe"
SCHEMA_PATH = ROOT / "cloud" / "migrations" / "0001_initial.sql"
CORE_SCHEMA_VERSION = 7
DATABASE_PATH = Path(os.environ.get("ICECLASS_DATABASE_PATH", ROOT / "data" / "iceclass.db"))
BOOTSTRAP_TOKEN = os.environ.get("ICECLASS_BOOTSTRAP_TOKEN", "").strip()
SESSION_DAYS = max(1, min(30, int(os.environ.get("ICECLASS_SESSION_DAYS", "14"))))
HISTORY_DAYS = max(0, min(3650, int(os.environ.get("ICECLASS_HISTORY_DAYS", "0"))))
HOST = os.environ.get("ICECLASS_HOST", "127.0.0.1")
PORT = int(os.environ.get("ICECLASS_PORT", "8865"))
MAX_AUDIO_BYTES = 4 * 1024 * 1024
MAX_AUDIO_DURATION_MS = 30_000
MIN_AUDIO_DURATION_MS = 500
AUDIO_TTL_MS = 30 * 60_000
CLASSROOM_VOICE_TTL_MS = 30 * 60_000
CLASSROOM_VOICE_RATE_WINDOW_MS = 60_000
CLASSROOM_VOICE_RATE_LIMIT = 3

JSON_HEADERS = {"Content-Type": "application/json; charset=utf-8"}
SECURITY_HEADERS = {
    "Cache-Control": "no-store",
    "X-Content-Type-Options": "nosniff",
    "X-Frame-Options": "DENY",
    "Referrer-Policy": "no-referrer",
}
PASSWORD_RE = re.compile(r"^(?=.*[A-Za-z])(?=.*\d).{10,128}$", re.DOTALL)
USERNAME_RE = re.compile(r"^[A-Za-z0-9_.@-]{3,64}$")
CLASS_NAME_RE = re.compile(r"^高([一二三])(?:（|\()(\d+)(?:）|\))班$")


def now_ms() -> int:
    return int(time.time() * 1000)


def b64url(value: bytes) -> str:
    return base64.urlsafe_b64encode(value).decode("ascii").rstrip("=")


def b64url_decode(value: str) -> bytes:
    return base64.urlsafe_b64decode(value + "=" * (-len(value) % 4))


def sha256(value: str) -> str:
    return b64url(hashlib.sha256(value.encode("utf-8")).digest())


def random_token(byte_count: int = 32) -> str:
    return b64url(secrets.token_bytes(byte_count))


def hash_password(password: str) -> str:
    salt = secrets.token_bytes(16)
    iterations = 100_000
    digest = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, iterations, dklen=32)
    return f"pbkdf2-sha256${iterations}${b64url(salt)}${b64url(digest)}"


def verify_password(password: str, encoded: str) -> bool:
    try:
        algorithm, iterations_text, salt_text, expected_text = encoded.split("$")
        iterations = int(iterations_text)
        if algorithm != "pbkdf2-sha256" or not 100_000 <= iterations <= 1_000_000:
            return False
        expected = b64url_decode(expected_text)
        actual = hashlib.pbkdf2_hmac(
            "sha256", password.encode("utf-8"), b64url_decode(salt_text), iterations, dklen=32
        )
        return hmac.compare_digest(actual, expected)
    except (ValueError, TypeError):
        return False


def json_response(value: Any, status: int = 200, headers: dict[str, str] | None = None) -> web.Response:
    return web.Response(
        text=json.dumps(value, ensure_ascii=False, separators=(",", ":")),
        status=status,
        headers={**JSON_HEADERS, **(headers or {})},
    )


async def read_json(request: web.Request) -> dict[str, Any] | None:
    if "application/json" not in request.headers.get("Content-Type", "").lower():
        return None
    try:
        value = await request.json()
        return value if isinstance(value, dict) else None
    except (json.JSONDecodeError, UnicodeDecodeError):
        return None


def normalize_class_name(value: Any) -> str | None:
    if not isinstance(value, str):
        return None
    name = " ".join(value.strip().split())
    return name if 1 <= len(name) <= 40 else None


def class_sort_key(name: Any) -> tuple[int, int, str]:
    match = CLASS_NAME_RE.match(str(name or ""))
    if not match:
        return (99, 0, str(name or ""))
    return ({"一": 1, "二": 2, "三": 3}[match.group(1)], int(match.group(2)), str(name))


def class_row_sort_key(row):
    grade = managed_class_grade(row['name'], row['grade'])
    grade_order = GRADES.index(grade) if grade in GRADES else len(GRADES) + (grade is None)
    return grade_order, grade or '', class_sort_key(row['name'])


def normalize_code(value: Any) -> str:
    return re.sub(r"[^A-Z0-9]", "", str(value or "").upper())


def validate_password(value: Any) -> str | None:
    if not isinstance(value, str) or len(value) < 10:
        return "密码至少需要 10 个字符。"
    if len(value) > 128:
        return "密码不能超过 128 个字符。"
    if not PASSWORD_RE.match(value):
        return "密码需同时包含字母和数字。"
    return None


def clamp(value: Any, minimum: float, maximum: float, fallback: float) -> float:
    try:
        number = float(value)
        return max(minimum, min(maximum, number))
    except (TypeError, ValueError):
        return fallback


def row_dict(row: sqlite3.Row | None) -> dict[str, Any] | None:
    return dict(row) if row is not None else None


class Store:
    def __init__(self, path: Path, school_code: str = DEFAULT_SCHOOL):
        self.school_code = school_code
        path.parent.mkdir(parents=True, exist_ok=True)
        self.db = sqlite3.connect(path, check_same_thread=False, isolation_level=None)
        self.db.row_factory = sqlite3.Row
        self.db.create_function('class_grade', 2, class_grade, deterministic=True)
        self.db.create_function('managed_class_grade', 2, managed_class_grade, deterministic=True)
        self.db.execute("PRAGMA foreign_keys=ON")
        self.db.execute("PRAGMA journal_mode=WAL")
        self.db.execute("PRAGMA synchronous=NORMAL")
        self.db.execute("PRAGMA busy_timeout=5000")
        try:
            self._migrate_core_schema()
        except BaseException:
            self.db.close()
            raise

    def _migrate_core_schema(self) -> None:
        migrations = {1: self._upgrade_legacy_schema, 2: self._upgrade_module_schema,
                      3: self._upgrade_review_indexes, 4: self._upgrade_card_quiz_schema,
                      5: self._upgrade_school_settings, 6: self._upgrade_delivery_schema,
                      7: self._upgrade_card_quiz_trash}
        # SQLite must suspend foreign keys before opening a transaction that can rebuild a parent table.
        self.db.execute('PRAGMA foreign_keys=OFF')
        try:
            with self.transaction():
                version = self.db.execute('PRAGMA user_version').fetchone()[0]
                if version < 0 or version > CORE_SCHEMA_VERSION:
                    raise RuntimeError(f'此学校数据库的结构版本为 {version}，请使用相应版本的学校服务。')
                if version == CORE_SCHEMA_VERSION:
                    return
                for target in range(version + 1, CORE_SCHEMA_VERSION + 1):
                    migrations[target]()
                if self.db.execute('PRAGMA foreign_key_check').fetchone():
                    raise sqlite3.IntegrityError('学校数据库升级后外键检查失败。')
                if self.db.execute('PRAGMA integrity_check(1)').fetchone()[0] != 'ok':
                    raise sqlite3.IntegrityError('学校数据库升级后完整性检查失败。')
                self.db.execute(f'PRAGMA user_version={CORE_SCHEMA_VERSION}')
        finally:
            self.db.execute('PRAGMA foreign_keys=ON')

    def _upgrade_card_quiz_trash(self):
        if 'deleted_at' not in {row['name'] for row in self.all('PRAGMA table_info(card_quiz_sessions)')}:
            self.run('ALTER TABLE card_quiz_sessions ADD COLUMN deleted_at INTEGER')

    def _upgrade_delivery_schema(self):
        if 'binding_version' not in {row['name'] for row in self.all('PRAGMA table_info(devices)')}:
            self.run('ALTER TABLE devices ADD COLUMN binding_version INTEGER NOT NULL DEFAULT 0')
        self.run_schema_script("""
            CREATE TABLE IF NOT EXISTS enrollment_receipts (
                proof_hash TEXT PRIMARY KEY, intent_hash TEXT NOT NULL, device_id TEXT NOT NULL UNIQUE
                REFERENCES devices(id) ON DELETE CASCADE, expires_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS shout_targets (
                message_id TEXT NOT NULL REFERENCES shouts(id) ON DELETE CASCADE,
                device_id TEXT NOT NULL, terminal TEXT, PRIMARY KEY(message_id,device_id));
            CREATE TABLE IF NOT EXISTS shout_operations (
                sender_id TEXT NOT NULL, class_id TEXT NOT NULL, operation_id TEXT NOT NULL,
                digest TEXT NOT NULL, message_id TEXT NOT NULL, created_at INTEGER NOT NULL,
                PRIMARY KEY(sender_id,class_id,operation_id));
            CREATE TABLE IF NOT EXISTS math_review_reservations (
                review_id TEXT PRIMARY KEY, device_id TEXT NOT NULL, month TEXT NOT NULL);
        """)

    def run_schema_script(self, sql: str) -> None:
        # sqlite3.executescript commits the migration transaction before it runs the script.
        if not self.db.in_transaction:
            raise RuntimeError('学校数据库结构脚本必须在迁移事务内执行。')
        parts = sql.split(';')
        statement = ''
        for part in parts[:-1]:
            statement += part + ';'
            if sqlite3.complete_statement(statement):
                self.run(statement)
                statement = ''
        if (statement + parts[-1]).strip():
            raise RuntimeError('学校数据库结构脚本包含未结束的语句。')

    def _upgrade_legacy_schema(self) -> None:
        if not self._has_schema():
            self.run_schema_script(SCHEMA_PATH.read_text(encoding='utf-8'))
        self._ensure_staff_roles()
        self._ensure_feature_schema()
        self.db.execute('''CREATE TABLE IF NOT EXISTS login_scope_failures (
            key TEXT PRIMARY KEY, failures INTEGER NOT NULL,
            window_started_at INTEGER NOT NULL, blocked_until INTEGER)''')
        aliases = {row['name'] for row in self.all('PRAGMA table_xinfo(student_card_login_aliases)')}
        if aliases:
            if aliases != {'username', 'account_id'} or self.one("""SELECT 1 FROM main.sqlite_master
                WHERE name<>'student_card_login_aliases' COLLATE NOCASE
                AND instr(lower(sql), 'student_card_login_aliases') > 0"""):
                raise RuntimeError('已退役的学生登录别名表存在扩展字段或依赖，请核对其迁移方式。')
            self.run('DROP TABLE student_card_login_aliases')

    def _upgrade_module_schema(self) -> None:
        import acknowledgements
        import banban
        import banban_connections
        import banban_history
        import banban_operations
        import banban_quota
        import card_quiz
        import card_quiz_recognition
        import client_diagnostics
        import homework
        import ideas
        import island
        import management
        import offline_reading
        import reading
        import schools
        import self_study
        import student_accounts
        import student_lesson_analysis
        import student_report_demo

        self._ensure_quiet_override()
        migrated_at = now_ms()
        if self.school_code == DEFAULT_SCHOOL:
            self.run_schema_script(schools.SCHEMA)
        reading.migrate_schema_v2(self)
        offline_reading.migrate_schema_v2(self)
        management.migrate_schema_v2(self)
        island.migrate_schema_v2(self)
        banban.migrate_schema_v2(self, migrated_at)
        self.run_schema_script(banban_connections.SCHEMA)
        banban_quota.migrate_schema_v2(self, migrated_at)
        banban_history.migrate_schema_v2(self, migrated_at)
        self.run_schema_script(banban_operations.SCHEMA)
        self_study.migrate_schema_v2(self)
        self.run_schema_script(client_diagnostics.SCHEMA)
        ideas.migrate_schema_v2(self)
        self.run_schema_script(homework.SCHEMA)
        card_quiz.migrate_schema_v2(self)
        self.run_schema_script(card_quiz_recognition.SCHEMA)
        student_accounts.migrate_schema_v2(self)
        self.run_schema_script(student_report_demo.SCHEMA)
        self.run_schema_script(student_lesson_analysis.SCHEMA)
        self.run_schema_script(acknowledgements.SCHEMA)

    def _upgrade_review_indexes(self) -> None:
        self.run_schema_script('''
            CREATE INDEX IF NOT EXISTS idx_teacher_classes_class ON teacher_classes(class_id);
            CREATE INDEX IF NOT EXISTS idx_banban_quota_usage_month ON banban_quota_usage(month);
        ''')

    def _upgrade_card_quiz_schema(self) -> None:
        from card_quiz import migrate_schema_v4
        from student_lesson_analysis import SHARED_SCHEMA

        migrate_schema_v4(self)
        self.run_schema_script(SHARED_SCHEMA)

    def _upgrade_school_settings(self) -> None:
        self.run('''CREATE TABLE IF NOT EXISTS quiet_schedule (
            id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL DEFAULT 0 CHECK(revision>=0))''')
        self.run('INSERT OR IGNORE INTO quiet_schedule(id) VALUES(1)')
        if 'revision' not in {row['name'] for row in self.all('PRAGMA table_info(reading_settings)')}:
            self.run('ALTER TABLE reading_settings ADD COLUMN revision INTEGER NOT NULL DEFAULT 0 CHECK(revision>=0)')
        migrate_user_grades(self.db)

    def _table_definition(self, table: str) -> str:
        return self.db.execute("""SELECT sql FROM main.sqlite_master
            WHERE type='table' AND name=? COLLATE NOCASE""", (table,)).fetchone()[0]

    @staticmethod
    def _schema_code(definition: str) -> str:
        # Mask quoted text and comments while keeping the offsets into the table definition.
        quoted = r"""--[^\r\n]*|/\*[\s\S]*?\*/|'(?:''|[^'])*'|"(?:""|[^"])*"|\x60(?:\x60\x60|[^\x60])*\x60|\[[^]]*\]"""
        return re.sub(quoted, lambda match: ' ' * len(match[0]), definition)

    def _rebuild_table(self, table: str, definition: str) -> None:
        replacement = f'{table}_schema_upgrade'
        extras = self.db.execute('''SELECT sql FROM main.sqlite_master
            WHERE tbl_name=? COLLATE NOCASE AND type IN ('index','trigger') AND sql IS NOT NULL
            ORDER BY rowid''', (table,)).fetchall()
        columns = self.all(f'PRAGMA main.table_xinfo({table})')
        names = ['"' + col['name'].replace('"', '""') + '"' for col in columns if not col['hidden']]
        code = self._schema_code(definition)
        if not re.search(r'\bWITHOUT\s+ROWID\b', code.rpartition(')')[2], re.IGNORECASE):
            used = {col['name'].lower() for col in columns}
            rowid = next((name for name in ('rowid', '_rowid_', 'oid') if name not in used), None)
            if rowid:
                names.insert(0, rowid)
        selected = ','.join(names)
        self.run(f'CREATE TABLE {replacement} {definition[code.index("("):]}')
        self.run(f'INSERT INTO {replacement} ({selected}) SELECT {selected} FROM {table}')
        self.run(f'DROP TABLE {table}')
        legacy_alter = self.db.execute('PRAGMA legacy_alter_table').fetchone()[0]
        self.run('PRAGMA legacy_alter_table=ON')
        try:
            # Views and foreign keys keep the original table name while it is temporarily absent.
            self.run(f'ALTER TABLE {replacement} RENAME TO {table}')
        finally:
            self.run(f'PRAGMA legacy_alter_table={legacy_alter}')
        for (sql,) in extras:
            self.run(sql)

    def _ensure_staff_roles(self) -> None:
        definition = self._table_definition('users')
        code = self._schema_code(definition)
        pattern = r'\bCHECK\s*\(\s*(?:role|"role"|\[role\]|\x60role\x60)\s+IN\s*\(([^()]+)\)\s*\)'
        roles = next((match for match in re.finditer(pattern, definition, re.IGNORECASE)
                      if code[match.start()] != ' '), None)
        if not roles:
            raise RuntimeError('旧账号表的角色约束无法识别。')
        allowed = {role.strip() for role in roles[1].split(',')}
        missing = [f"'{role}'" for role in ('director', 'principal', 'grade_leader', 'subject_teacher')
                   if f"'{role}'" not in allowed]
        if missing:
            end = roles.end(1)
            self._rebuild_table('users', definition[:end] + ', ' + ', '.join(missing) + definition[end:])

    def _ensure_quiet_override(self) -> None:
        if 'quiet_override' not in {row['name'] for row in self.all('PRAGMA table_info(shouts)')}:
            self.run('ALTER TABLE shouts ADD COLUMN quiet_override INTEGER NOT NULL DEFAULT 0 CHECK (quiet_override IN (0,1))')
            return
        definition = self._table_definition('shouts')
        code = self._schema_code(definition)
        # The core migration and the original shared schema extension use this inline form.
        if re.search(r',\s*quiet_override\s+INTEGER\s+NOT\s+NULL\s+DEFAULT\s+0\s+CHECK\s*'
                     r'\(\s*quiet_override\s+IN\s*\(\s*0\s*,\s*1\s*\)\s*\)', code, re.IGNORECASE):
            return
        if self.one('SELECT 1 FROM shouts WHERE quiet_override IS NULL OR quiet_override NOT IN (0,1) LIMIT 1'):
            raise sqlite3.IntegrityError('通知历史包含不符合约束的 quiet_override，请核对原值后再升级。')
        end = code.rindex(')')
        self._rebuild_table('shouts', f'{definition[:end]}, CHECK (quiet_override IS NOT NULL AND quiet_override IN (0,1)){definition[end:]}')

    def _ensure_feature_schema(self) -> None:
        if 'grade' not in {row['name'] for row in self.all('PRAGMA table_info(classes)')}:
            self.run('ALTER TABLE classes ADD COLUMN grade TEXT')
        if 'active_school' not in {row['name'] for row in self.all('PRAGMA table_info(sessions)')}:
            self.run("ALTER TABLE sessions ADD COLUMN active_school TEXT NOT NULL DEFAULT 'mas22'")
        self.db.execute("""CREATE TABLE IF NOT EXISTS teaching_classes (
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            class_id TEXT NOT NULL REFERENCES classes(id) ON DELETE CASCADE,
            PRIMARY KEY (user_id, class_id)
        )""")
        self.db.execute("""CREATE TABLE IF NOT EXISTS user_grades (
            user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
            grade TEXT NOT NULL CHECK(grade IN ('高一','高二','高三'))
        )""")
        columns = {row[1] for row in self.db.execute("PRAGMA table_info(shouts)").fetchall()}
        additions = {
            "content_type": "TEXT NOT NULL DEFAULT 'text'",
            "audio_path": "TEXT",
            "audio_size": "INTEGER",
            "audio_duration_ms": "INTEGER",
            "quiet_override": "INTEGER NOT NULL DEFAULT 0 CHECK (quiet_override IN (0,1))",
            "acknowledged_at": "INTEGER",
        }
        for name, definition in additions.items():
            if name not in columns:
                self.db.execute(f"ALTER TABLE shouts ADD COLUMN {name} {definition}")
        self.db.execute(
            """CREATE TABLE IF NOT EXISTS quiet_periods (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                weekdays TEXT NOT NULL,
                start_minute INTEGER NOT NULL CHECK (start_minute >= 0 AND start_minute < 1440),
                end_minute INTEGER NOT NULL CHECK (end_minute > 0 AND end_minute <= 1440),
                sort_order INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL
            )"""
        )
        self.db.execute(
            """CREATE TABLE IF NOT EXISTS classroom_voice_messages (
                id TEXT PRIMARY KEY,
                class_id TEXT NOT NULL REFERENCES classes(id) ON DELETE CASCADE,
                device_id TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
                audio_path TEXT,
                audio_size INTEGER NOT NULL,
                audio_duration_ms INTEGER NOT NULL,
                created_at INTEGER NOT NULL,
                expires_at INTEGER NOT NULL
            )"""
        )
        self.db.execute("CREATE INDEX IF NOT EXISTS idx_classroom_voice_class_time ON classroom_voice_messages(class_id, created_at DESC)")
        self.db.execute(
            """CREATE TABLE IF NOT EXISTS classroom_voice_receipts (
                message_id TEXT NOT NULL REFERENCES classroom_voice_messages(id) ON DELETE CASCADE,
                user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                played_at INTEGER NOT NULL,
                PRIMARY KEY (message_id, user_id)
            )"""
        )

    def _has_schema(self) -> bool:
        return self.db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='users'").fetchone() is not None

    def one(self, sql: str, params: tuple[Any, ...] = ()) -> dict[str, Any] | None:
        return row_dict(self.db.execute(sql, params).fetchone())

    def all(self, sql: str, params: tuple[Any, ...] = ()) -> list[dict[str, Any]]:
        return [dict(row) for row in self.db.execute(sql, params).fetchall()]

    def run(self, sql: str, params: tuple[Any, ...] = ()) -> sqlite3.Cursor:
        return self.db.execute(sql, params)

    @contextmanager
    def transaction(self):
        self.db.execute("BEGIN IMMEDIATE")
        try:
            yield
            self.db.execute("COMMIT")
        except BaseException:
            if self.db.in_transaction:
                try:
                    self.db.execute("ROLLBACK")
                except sqlite3.Error:
                    logging.getLogger("iceclass").exception("Could not roll back database transaction")
            raise

    def close(self) -> None:
        self.db.close()

    def issue_token(self) -> str:
        token = random_token()
        return token if self.school_code == DEFAULT_SCHOOL else f"{self.school_code}.{token}"


class Rooms:
    def __init__(self, store: Store, audio_root: Path):
        self.store = store
        self.audio_root = audio_root
        self.sockets: dict[str, dict[web.WebSocketResponse, str]] = defaultdict(dict)
        self.reading = None
        self.operations = None
        self.voice_deadlines: dict[str, asyncio.TimerHandle] = {}

    def cancel_voice_deadline(self, message_id):
        deadline = self.voice_deadlines.pop(message_id, None)
        if deadline:
            deadline.cancel()

    def prune_voice_deadlines(self):
        # A bulk cleanup or class deletion can retire a message before its timer fires.
        for mid in list(self.voice_deadlines):
            if not self.store.one("SELECT 1 FROM shouts WHERE id=? AND audio_path IS NOT NULL", (mid,)):
                self.cancel_voice_deadline(mid)

    def schedule_voice_deadline(self, message_id, class_id, expires_at):
        # The hourly retention sweep is too late for the teacher's live delivery panel.
        def expire():
            self.voice_deadlines.pop(message_id, None)
            try:
                clear_shout_audio(self, message_id, class_id, expired=True)
            except sqlite3.Error:
                logging.getLogger("iceclass").exception("Could not settle voice delivery; periodic cleanup will retry")

        self.cancel_voice_deadline(message_id)
        delay = max(0, expires_at - now_ms()) / 1000
        self.voice_deadlines[message_id] = asyncio.get_running_loop().call_later(delay, expire)

    def online(self, class_id: str) -> bool:
        return any(not ws.closed for ws in self.sockets.get(class_id, {}))

    async def broadcast(self, class_id: str, payload: dict[str, Any], *, unreached: set[str] | None = None) -> int:
        delivered = 0
        encoded = json.dumps(payload, ensure_ascii=False, separators=(",", ":"))
        for socket, device_id in list(self.sockets.get(class_id, {}).items()):
            if socket.closed:
                self.sockets[class_id].pop(socket, None)
                continue
            try:
                await socket.send_str(encoded)
                delivered += 1
                if unreached is not None:
                    unreached.discard(device_id)  # Any live socket reaches this screen.
            except (OSError, RuntimeError):
                self.sockets[class_id].pop(socket, None)
        return delivered

    async def disconnect_device(self, class_id: str, device_id: str) -> int:
        count = 0
        for socket, connected_device_id in list(self.sockets.get(class_id, {}).items()):
            if connected_device_id == device_id:
                await socket.close(code=4001, message=b"Device disabled")
                count += 1
        return count

    async def disconnect_all(self, class_id: str) -> int:
        sockets = list(self.sockets.get(class_id, {}))
        for socket in sockets:
            await socket.close(code=4002, message=b"Class disabled")
        return len(sockets)

    async def connect(self, request: web.Request, device: dict[str, Any]) -> web.WebSocketResponse:
        socket = web.WebSocketResponse(heartbeat=45, max_msg_size=768 * 1024)
        await socket.prepare(request)
        class_id = str(device["class_id"])
        device_id = str(device["id"])
        if authenticate_device(request) != device:
            await socket.close(code=4001, message=b"Binding changed")
            return socket
        self.sockets[class_id][socket] = device_id
        binding = self.store.one('SELECT d.name,c.name class_name FROM devices d JOIN classes c ON c.id=d.class_id WHERE d.id=?', (device_id,))
        await socket.send_json({"type": "connected", "timestamp": now_ms(), "deviceId": device_id,
                                "bindingVersion": device['binding_version'], "classId": class_id, "className": binding['class_name'], "deviceName": binding['name']})
        try:
            if self.reading:
                await self.reading.on_connect(socket, class_id)
            async for message in socket:
                if authenticate_device(request) != device:
                    await socket.close(code=4001, message=b"Binding changed")
                    break
                if message.type != WSMsgType.TEXT or len(message.data) > 768 * 1024:
                    continue
                try:
                    parsed = json.loads(message.data)
                except json.JSONDecodeError:
                    continue
                if not isinstance(parsed, dict):
                    continue
                # Computer snapshots are larger than heartbeats and status
                # reports. Operations removes the bounded, transient image
                # before enforcing the 48 KB persisted-result limit.
                if parsed.get('type') != 'device_command_ack' and len(message.data) > 4096:
                    continue
                if parsed.get("type") == "heartbeat":
                    timestamp = now_ms()
                    self.store.run(
                        "UPDATE devices SET last_seen_at=?, updated_at=? WHERE id=?",
                        (timestamp, timestamp, device_id),
                    )
                    await socket.send_json({"type": "heartbeat_ack", "timestamp": timestamp})
                elif parsed.get("type") == "ack":
                    self._record_ack(class_id, parsed, device_id)
                elif self.reading and parsed.get("type") in {"device_status", "device_command_ack"}:
                    if parsed.get('type') == 'device_status':
                        record_computer_info(self.store, device_id, parsed.get('computer'), now_ms())
                    self.reading.telemetry(device_id, parsed)
                    if self.operations and parsed.get('type') == 'device_command_ack':
                        self.operations.acknowledge(device_id, class_id, parsed)
        finally:
            self.sockets[class_id].pop(socket, None)
            if not self.sockets[class_id]:
                self.sockets.pop(class_id, None)
        return socket

    def _record_ack(self, class_id: str, message: dict[str, Any], device_id=None) -> None:
        message_id = message.get("message_id")
        status = message.get("status")
        if not isinstance(message_id, str) or status not in {"received", "displayed", "acknowledged", "failed"}:
            return
        timestamp = now_ms()
        detail = message.get("detail")
        detail = detail[:300] if isinstance(detail, str) else None
        if device_id and status != "received":
            # Late failure of interrupted playback must not undo a screen's acknowledgement.
            self.store.run("""UPDATE shout_targets SET terminal=CASE
                           WHEN terminal='acknowledged' OR (terminal='displayed' AND ?='failed') THEN terminal
                           ELSE ? END WHERE message_id=? AND device_id=?
                           AND EXISTS(SELECT 1 FROM shouts WHERE id=? AND class_id=?)""",
                           (status, status, message_id, device_id, message_id, class_id))
        if status == "received":
            self.store.run(
                """UPDATE shouts SET status=CASE WHEN status='sent' THEN 'received' ELSE status END,
                   received_at=COALESCE(received_at, ?),
                   status_detail=CASE WHEN status='sent' AND NOT EXISTS (
                       SELECT 1 FROM shout_targets WHERE message_id=shouts.id AND terminal='failed'
                   ) THEN ? ELSE status_detail END WHERE id=? AND class_id=?""",
                (timestamp, detail, message_id, class_id),
            )
        elif status == "acknowledged":
            self.store.run(
                """UPDATE shouts SET status='displayed', acknowledged_at=COALESCE(acknowledged_at, ?),
                   displayed_at=COALESCE(displayed_at, ?), received_at=COALESCE(received_at, ?),
                   status_detail='教室已点击“已知晓”' WHERE id=? AND class_id=?""",
                (timestamp, timestamp, timestamp, message_id, class_id),
            )
            clear_shout_audio(self, message_id, class_id)
        elif status == "displayed":
            self.store.run(
                """UPDATE shouts SET status='displayed', displayed_at=COALESCE(displayed_at, ?), received_at=COALESCE(received_at, ?),
                   status_detail=CASE WHEN acknowledged_at IS NULL THEN ? ELSE status_detail END WHERE id=? AND class_id=?""",
                (timestamp, timestamp, detail, message_id, class_id),
            )
            clear_shout_audio(self, message_id, class_id)
        else:
            self.store.run(
                "UPDATE shouts SET status='failed', status_detail=? WHERE id=? AND class_id=? AND status!='displayed'",
                (detail or "教室端处理失败", message_id, class_id),
            )
            clear_shout_audio(self, message_id, class_id)


STORE_KEY = web.AppKey("store", Store)
ROOMS_KEY = web.AppKey("rooms", Rooms)
LOGGER_KEY = web.AppKey("logger", logging.Logger)
CLEANUP_TASK_KEY = web.AppKey("cleanup_task", asyncio.Task)
UPGRADE_PROBE_KEY = web.AppKey("upgrade_probe", bool)
RECEIVER_UPDATES_KEY = web.AppKey("receiver_updates", UpdatePayloads)
AUDIO_ROOT_KEY = web.AppKey("audio_root", Path)


def store(request: web.Request) -> Store:
    return request.app[STORE_KEY]


def rooms(request: web.Request) -> Rooms:
    return request.app[ROOMS_KEY]


def authenticate_device(request: web.Request, device_id: str | None = None) -> dict[str, Any] | None:
    auth = request.headers.get("Authorization", "")
    token = auth[7:] if auth.startswith("Bearer ") else ""
    if device_id is None:
        device_id = request.query.get("deviceId", "")
    if not token or not device_id:
        return None
    return store(request).one(
        """SELECT d.id, d.class_id, d.binding_version FROM devices d JOIN classes c ON c.id=d.class_id
           WHERE d.id=? AND d.token_hash=? AND d.enabled=1 AND d.deleted_at IS NULL AND c.enabled=1""",
        (device_id, sha256(token)),
    )


def classroom_device(request, device_id, class_id, expected=None):
    """Class-scoped clients predating the version header still send a mandatory class ID.

    Pin even those requests to the snapshot taken before reading the upload.
    """
    device = authenticate_device(request, device_id)
    if not device or device['class_id'] != class_id or (expected is not None and device != expected):
        return None
    version = request.headers.get('X-ICeClass-Binding')
    if version is not None and version != str(device['binding_version']):
        return None
    return device


def bound_device(request, device_id=None):
    """Allow legacy clients only before the first binding transition."""
    device = authenticate_device(request, device_id)
    if not device:
        return None
    cid = request.headers.get('X-ICeClass-Class')
    version = request.headers.get('X-ICeClass-Binding')
    if device['binding_version'] == 0 and version is None and cid is None:
        return device
    if cid == device['class_id'] and version == str(device['binding_version']):
        return device
    return None


def rotate_binding(db, device_id, timestamp):
    db.run('UPDATE devices SET binding_version=binding_version+1 WHERE id=?', (device_id,))
    db.run('UPDATE reading_offline_contexts SET closed_at=? WHERE device_id=? AND closed_at IS NULL',
           (timestamp, device_id))
    for table in ('reading_launches', 'reading_browser_sessions', 'reading_sync_state', 'island_delivery',
                  'enrollment_receipts'):
        db.run(f'DELETE FROM {table} WHERE device_id=?', (device_id,))


def parse_release_version(value: Any) -> tuple[int, int, int, int] | None:
    if not isinstance(value, str) or not re.fullmatch(r"\d+(?:\.\d+){1,3}", value):
        return None
    parts = [int(part) for part in value.split(".")]
    if any(part > 2_147_483_647 for part in parts):
        return None
    return tuple(parts + [0] * (4 - len(parts)))  # type: ignore[return-value]


def load_receiver_release(request: web.Request) -> tuple[dict[str, Any], Path] | None:
    return request.app[RECEIVER_UPDATES_KEY].locate_executable()


def is_classroom_request(request: web.Request) -> bool:
    return "X-ICeClass-Device" in request.headers


def classroom_identity(request: web.Request) -> tuple[dict[str, Any] | None, str, str]:
    """Resolve live device -> class -> teacher; never fall back to a browser cookie."""
    device = classroom_device(request, request.headers.get("X-ICeClass-Device", ""), request.headers.get("X-ICeClass-Class"))
    if not device:
        return None, "教室绑定已失效，请在教室设置中重新绑定班级。", "classroom_binding_invalid"
    teachers = store(request).all(
        """SELECT u.id,u.role,u.updated_at,c.name AS class_name
           FROM teacher_classes tc JOIN users u ON u.id=tc.user_id JOIN classes c ON c.id=tc.class_id
           WHERE tc.class_id=? AND u.role='teacher' AND u.enabled=1 AND u.deleted_at IS NULL LIMIT 2""",
        (device['class_id'],),
    )
    if not teachers:
        return None, "此班级尚未分配可用的班主任账号，请联系管理员。", "homeroom_teacher_missing"
    if len(teachers) != 1:
        return None, "此班级关联了多位班主任，请联系管理员保留一位。", "homeroom_teacher_ambiguous"
    teacher = teachers[0]
    # This proof binds every read and write to the account selected at startup.
    # A reassignment, password/role change or token rotation invalidates old pages.
    context = f"classroom-banban:{device['id']}:{device['class_id']}:{teacher['id']}:{teacher['updated_at']}"
    if device['binding_version']:
        context += f":binding:{device['binding_version']}"
    proof = hmac.new(request.headers['Authorization'][7:].encode(), context.encode(), hashlib.sha256).hexdigest()
    return {
        'id': teacher['id'], 'username': '', 'displayName': teacher['class_name'],
        'role': 'teacher', 'csrfToken': proof, 'grade': None, 'permissions': capabilities(teacher),
        'classroom': {'deviceId': device['id'], 'classId': device['class_id'], 'className': teacher['class_name']},
        'school': request.app[PLATFORM_KEY].school(store(request).school_code),
    }, "", ""


def current_user(request: web.Request) -> dict[str, Any] | None:
    if is_classroom_request(request):
        return classroom_identity(request)[0]
    token = request.cookies.get("iceclass_session")
    if not token:
        return None
    db = store(request)
    platform = request.app[PLATFORM_KEY]
    if request.path in PLATFORM_PATHS:
        db = platform.session_store(token)
        if db is None:
            return None
    row = platform.staff_session(db, sha256(token), allow_platform=request.path in PLATFORM_SESSION_PATHS)
    if not row:
        return None
    return {
        "id": row["id"], "username": row["username"], "displayName": row["display_name"],
        "role": row["role"], "csrfToken": row["csrf_token"],
        "grade": (db.one('SELECT grade FROM user_grades WHERE user_id=?', (row['id'],)) or {}).get('grade'),
        "permissions": capabilities(row),
        "school": platform.school(row['active_school'] if row['role'] == 'superadmin' else db.school_code),
    }


def require_user(request: web.Request) -> dict[str, Any] | web.Response:
    classroom = is_classroom_request(request)
    user, error, code = classroom_identity(request) if classroom else (current_user(request), "请先登录。", "")
    if not user:
        return json_response({"error": error, **({"code": code} if classroom else {})}, 401)
    if classroom or request.method not in {"GET", "HEAD", "OPTIONS"}:
        supplied = request.headers.get("X-CSRF-Token", "")
        if not supplied or not supplied.isascii() or not hmac.compare_digest(supplied, str(user["csrfToken"])):
            return json_response({"error": "班主任账号或教室绑定已变化，正在重新关联。" if classroom
                                  else "页面凭证已失效，请刷新后重试。", **({"code": "classroom_proof_stale"} if classroom else {})}, 401 if classroom else 403)
    return user


def require_admin(request: web.Request) -> dict[str, Any] | web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    if user["role"] not in SCHOOL_ROLES:
        return json_response({"error": "没有执行此操作的权限。"}, 403)
    return user


def require_manager(request: web.Request) -> dict[str, Any] | web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    return user if user['role'] in MANAGER_ROLES else json_response({'error': '没有管理权限。'}, 403)


def audit(db: Store, actor_id: str, action: str, target_type: str, target_id: str | None, detail: str | None) -> None:
    db.run(
        "INSERT INTO audit_events(id, actor_id, action, target_type, target_id, detail, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)",
        (str(uuid.uuid4()), actor_id, action, target_type, target_id, detail, now_ms()),
    )


def parse_clock(value: Any) -> int | None:
    if str(value or "") == "24:00":
        return 1440
    match = re.fullmatch(r"([01]\d|2[0-3]):([0-5]\d)", str(value or ""))
    return int(match.group(1)) * 60 + int(match.group(2)) if match else None


def format_clock(minutes: int) -> str:
    return f"{minutes // 60:02d}:{minutes % 60:02d}"


def quiet_period_rows(db: Store) -> list[dict[str, Any]]:
    periods: list[dict[str, Any]] = []
    for row in db.all("SELECT id, name, weekdays, start_minute, end_minute FROM quiet_periods ORDER BY sort_order, start_minute, name"):
        weekdays = sorted({int(value) for value in str(row["weekdays"]).split(",") if value.isdigit() and 1 <= int(value) <= 7})
        periods.append({
            "id": row["id"], "name": row["name"], "weekdays": weekdays,
            "startTime": format_clock(int(row["start_minute"])), "endTime": format_clock(int(row["end_minute"])),
        })
    return periods


def active_quiet_period(db: Store, timestamp: int | None = None) -> dict[str, Any] | None:
    value = timestamp if timestamp is not None else now_ms()
    china_time = time.gmtime(value / 1000 + 8 * 3600)
    weekday = china_time.tm_wday + 1
    minute = china_time.tm_hour * 60 + china_time.tm_min
    for period in quiet_period_rows(db):
        start = parse_clock(period["startTime"])
        end = parse_clock(period["endTime"])
        if weekday in period["weekdays"] and start is not None and end is not None and start <= minute < end:
            return period
    return None


def quiet_schedule_revision(db: Store) -> int:
    return db.one('SELECT revision FROM quiet_schedule WHERE id=1')['revision']


def quiet_schedule_payload(db: Store) -> dict[str, Any]:
    timestamp = now_ms()
    return {
        "revision": quiet_schedule_revision(db),
        "timezone": "Asia/Shanghai", "serverTime": timestamp,
        "periods": quiet_period_rows(db), "activePeriod": active_quiet_period(db, timestamp),
    }


@teacher_read('quiet', '查看禁言时间')
async def get_quiet_hours(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    return json_response(quiet_schedule_payload(store(request)))


@teacher_action('quiet.update', '修改禁言时间', fields='periods revision', roles=tuple(sorted(SCHOOL_ROLES)),
                impact='将替换学校禁言时间表。')
async def update_quiet_hours(request: web.Request) -> web.Response:
    user = require_admin(request)
    if isinstance(user, web.Response):
        return user
    body = await read_json(request) or {}
    requested = body.get("periods")
    if not isinstance(requested, list) or len(requested) > 100:
        return json_response({"error": "时间表格式不正确，最多可以添加 100 个时段。"}, 400)
    revision = body.get('revision')
    if type(revision) is not int or not 0 <= revision < 2**63:
        return json_response({'error': '请重新载入禁言时间表，核对后再保存。'}, 400)
    normalized: list[tuple[str, str, str, int, int, int, int, int]] = []
    timestamp = now_ms()
    for index, item in enumerate(requested):
        if not isinstance(item, dict):
            return json_response({"error": "时间表中存在无法识别的时段。"}, 400)
        name = " ".join(str(item.get("name", "")).strip().split())
        weekdays_value = item.get("weekdays")
        weekdays = sorted({int(value) for value in weekdays_value if isinstance(value, int) and not isinstance(value, bool) and 1 <= value <= 7}) if isinstance(weekdays_value, list) else []
        start = parse_clock(item.get("startTime"))
        end = parse_clock(item.get("endTime"))
        if not 1 <= len(name) <= 40:
            return json_response({"error": "每个时段名称应为 1 至 40 个字符。"}, 400)
        if not weekdays:
            return json_response({"error": f"“{name}”至少需要选择一天。"}, 400)
        if start is None or end is None or start >= 1440 or end <= start:
            return json_response({"error": f"“{name}”的结束时间必须晚于开始时间。"}, 400)
        period_id = str(item.get("id", ""))
        if not re.fullmatch(r"[0-9a-fA-F-]{36}", period_id):
            period_id = str(uuid.uuid4())
        normalized.append((period_id, name, ",".join(map(str, weekdays)), start, end, index, timestamp, timestamp))
    db = store(request)
    with db.transaction():
        changed = db.run('UPDATE quiet_schedule SET revision=revision+1 WHERE id=1 AND revision=?', (revision,))
        if not changed.rowcount:
            return json_response({'error': '禁言时间表已被修改，请重新载入后核对。', 'code': 'revision_conflict'}, 409)
        db.run("DELETE FROM quiet_periods")
        for values in normalized:
            db.run(
                "INSERT INTO quiet_periods(id, name, weekdays, start_minute, end_minute, sort_order, created_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)",
                values,
            )
        audit(db, user["id"], "quiet_hours.update", "quiet_hours", None,
              json.dumps({"count": len(normalized), "revision": revision + 1}))
        return json_response(quiet_schedule_payload(db))


def can_access_class(db: Store, user: dict[str, Any], class_id: str, include_disabled: bool = False,
                     *, include_teaching: bool = True) -> bool:
    enabled = "" if include_disabled else " AND c.enabled=1"
    clause, args = scope_sql(user, include_teaching=include_teaching)
    row = db.one(f'SELECT 1 ok FROM classes c WHERE c.id=?{enabled} AND {clause}', (class_id, *args))
    return bool(row)


AUDIO_FILENAME = re.compile(r"(?:classroom/)?(?:preview-)?[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.wav")


def plain_media_path(path: Path, *, directory: bool = False) -> bool:
    info = path.lstat()
    expected_type = stat.S_ISDIR if directory else stat.S_ISREG
    return expected_type(info.st_mode) and not (getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def unlink_audio_files(db: Store, root: Path, paths: Iterable[str | None]) -> None:
    candidates = {path for path in paths if isinstance(path, str) and AUDIO_FILENAME.fullmatch(path)}
    if not candidates or db.db.in_transaction:
        return
    logger = logging.getLogger("iceclass")
    try:
        if not plain_media_path(root, directory=True):
            return
        rows = db.all("""SELECT audio_path FROM shouts WHERE audio_path IS NOT NULL
                         UNION ALL SELECT audio_path FROM classroom_voice_messages WHERE audio_path IS NOT NULL""")
        referenced = {os.path.normcase(os.path.abspath(root / row["audio_path"])) for row in rows
                      if isinstance(row["audio_path"], str)}
    except FileNotFoundError:
        return
    except (OSError, sqlite3.Error):
        logger.exception("Could not check audio files for cleanup")
        return
    for relative in candidates:
        target = root / relative
        if os.path.normcase(os.path.abspath(target)) in referenced:
            continue
        try:
            if target.parent != root and not plain_media_path(target.parent, directory=True):
                continue
            if plain_media_path(target):
                target.unlink(missing_ok=True)
        except FileNotFoundError:
            continue
        except OSError:
            logger.warning("Could not remove audio file: %s", target.name)


def summarize_voice(db: Store, message_id: str, *, expired: bool) -> bool:
    """Return whether every target is settled. A timeout is not a playback failure."""
    if expired:
        db.run("UPDATE shout_targets SET terminal='unconfirmed' WHERE message_id=? AND terminal IS NULL", (message_id,))
    counts = db.one("""SELECT count(*) total,count(terminal) done,
                       count(CASE WHEN terminal='failed' THEN 1 END) failed,
                       count(CASE WHEN terminal='unconfirmed' THEN 1 END) missing
                       FROM shout_targets WHERE message_id=?""", (message_id,))
    total, done, failed, missing = (counts[k] for k in ('total', 'done', 'failed', 'missing'))
    if total > 1 or missing:
        if missing:
            detail = f"教室屏幕共 {total} 台，成功 {done - failed - missing} 台，失败 {failed} 台，超时未确认 {missing} 台"
        else:
            detail = f"教室屏幕已反馈 {done}/{total}，失败 {failed} 台"
        db.run("""UPDATE shouts SET status=CASE WHEN ? AND status!='displayed' THEN 'failed'
                  WHEN status='failed' AND ? THEN 'received' ELSE status END, status_detail=? WHERE id=?""",
               (failed + missing == total, done < total, detail, message_id))
    return done == total


def clear_shout_audio(room: Rooms, message_id: str, class_id: str, *, expired=False) -> None:
    db = room.store
    row = db.one("SELECT class_id,audio_path,status,expires_at FROM shouts WHERE id=? AND content_type='audio'",
                 (message_id,))
    if row and row['class_id'] != class_id:
        return
    if row and row['status'] != 'offline':
        if not summarize_voice(db, message_id, expired=expired or row['expires_at'] <= now_ms()):
            return
    room.cancel_voice_deadline(message_id)
    if row is None or not row["audio_path"]:
        return
    relative = row["audio_path"]
    if db.run("UPDATE shouts SET audio_path=NULL WHERE id=? AND class_id=? AND audio_path=?",
              (message_id, class_id, relative)).rowcount:
        unlink_audio_files(db, room.audio_root, (relative,))


def write_audio_file(db: Store, root: Path, relative: str, contents: bytes) -> None:
    root.mkdir(parents=True, exist_ok=True)
    if not plain_media_path(root, directory=True):
        raise OSError("Invalid audio storage directory")
    target = root / relative
    if target.parent != root:
        target.parent.mkdir(exist_ok=True)
        if not plain_media_path(target.parent, directory=True):
            raise OSError("Invalid classroom audio storage directory")
    created = False
    try:
        with target.open("xb") as output:
            created = True
            output.write(contents)
    except OSError:
        if created:
            unlink_audio_files(db, root, (relative,))
        raise


def validate_wav(data: bytes) -> tuple[int, int] | None:
    if len(data) < 44 or len(data) > MAX_AUDIO_BYTES:
        return None
    try:
        with wave.open(io.BytesIO(data), "rb") as wav:
            channels = wav.getnchannels()
            sample_width = wav.getsampwidth()
            sample_rate = wav.getframerate()
            frames = wav.getnframes()
            duration_ms = round(frames * 1000 / sample_rate) if sample_rate else 0
            if channels != 1 or sample_width != 2 or sample_rate not in {8000, 16000, 22050, 44100, 48000}:
                return None
            if not MIN_AUDIO_DURATION_MS <= duration_ms <= MAX_AUDIO_DURATION_MS:
                return None
            return duration_ms, len(data)
    except (wave.Error, EOFError, ValueError):
        return None


async def read_multipart_shout(request: web.Request) -> tuple[dict[str, str], bytes | None]:
    fields: dict[str, str] = {}
    audio: bytes | None = None
    reader = await request.multipart()
    while True:
        part = await reader.next()
        if part is None:
            break
        if part.name == "audio":
            chunks: list[bytes] = []
            total = 0
            while True:
                chunk = await part.read_chunk(size=64 * 1024)
                if not chunk:
                    break
                total += len(chunk)
                if total > MAX_AUDIO_BYTES:
                    raise web.HTTPRequestEntityTooLarge(max_size=MAX_AUDIO_BYTES, actual_size=total)
                chunks.append(chunk)
            audio = b"".join(chunks)
        elif part.name:
            fields[part.name] = (await part.text()).strip()
    return fields, audio


async def bootstrap_status(request: web.Request) -> web.Response:
    row = store(request).one("SELECT COUNT(*) count FROM users")
    return json_response({"required": int(row["count"] if row else 0) == 0,
                          "platform": "ICeClass", "version": SERVER_VERSION})


async def bootstrap(request: web.Request) -> web.Response:
    db = store(request)
    if int(db.one("SELECT COUNT(*) count FROM users")["count"]) > 0:
        return json_response({"error": "系统已经初始化。"}, 409)
    if not BOOTSTRAP_TOKEN:
        return json_response({"error": "服务器尚未设置初始化密钥。"}, 503)
    body = await read_json(request)
    supplied = str((body or {}).get("bootstrapToken", "")).strip()
    if not supplied or not hmac.compare_digest(supplied, BOOTSTRAP_TOKEN):
        return json_response({"error": "初始化密钥错误。"}, 403)
    password = (body or {}).get("password")
    error = validate_password(password)
    if error:
        return json_response({"error": error}, 400)
    encoded = await asyncio.to_thread(hash_password, password)
    timestamp = now_ms()
    try:
        with db.transaction():
            if db.one("SELECT 1 FROM users LIMIT 1"):
                return json_response({"error": "系统已由另一个请求完成初始化。"}, 409)
            db.run(
                "INSERT INTO users(id, username, display_name, role, password_hash, enabled, created_at, updated_at) VALUES (?, 'ICe', 'ICe', 'superadmin', ?, 1, ?, ?)",
                (str(uuid.uuid4()), encoded, timestamp, timestamp),
            )
            seed_default_classes(db, timestamp)
    except sqlite3.IntegrityError:
        return json_response({"error": "系统已由另一个请求完成初始化。"}, 409)
    return json_response({"ok": True})


def login_blocked_response(blocked_until: int, timestamp: int, failures: int = 0) -> web.Response:
    retry_seconds = max(1, (blocked_until - timestamp + 999) // 1000)
    minutes, seconds = divmod(retry_seconds, 60)
    wait = f"{minutes} 分 {seconds} 秒" if minutes and seconds else f"{minutes} 分钟" if minutes else f"{seconds} 秒"
    reason = f"已连续输错 {LOGIN_FAILURE_LIMIT} 次" if failures >= LOGIN_FAILURE_LIMIT else "登录尝试过多"
    return json_response({
        "error": f"{reason}，请在 {wait} 后重试。",
        "retryAfterSeconds": retry_seconds,
    }, 429, {"Retry-After": str(retry_seconds)})


async def login(request: web.Request) -> web.Response:
    body = await read_json(request) or {}
    username = str(body.get("username", "")).strip()[:64]
    password = str(body.get("password", ""))
    timestamp = now_ms()
    db = store(request)
    platform = request.app[PLATFORM_KEY]
    throttle = LoginThrottle(db, request, username, sha256)
    if blocked_until := throttle.blocked_until(timestamp):
        return login_blocked_response(blocked_until, timestamp)
    account_query = """SELECT * FROM users WHERE username=? COLLATE NOCASE AND enabled=1
        AND deleted_at IS NULL AND (role!='superadmin' OR ?=?)"""
    account_args = (username, db.school_code, DEFAULT_SCHOOL)
    account = db.one(account_query, account_args)
    try:
        verified = await platform.password_workers.run(
            verify_password, password[:128], account["password_hash"] if account else DUMMY_PASSWORD_HASH)
    except PasswordWorkersBusy:
        return json_response({"error": "当前登录请求较多，请稍后重试。"}, 429, {"Retry-After": "1"})
    timestamp = now_ms()
    if not account or not verified or len(password) > 128:
        failures, blocked_until = throttle.reject(timestamp)
        if blocked_until:
            return login_blocked_response(blocked_until, timestamp, failures)
        return json_response({
            "error": f"用户名或密码错误，已连续输错 {failures} 次，还可尝试 {LOGIN_FAILURE_LIMIT - failures} 次。",
        }, 401)
    with db.transaction():
        if blocked_until := throttle.blocked_until(timestamp):
            return login_blocked_response(blocked_until, timestamp)
        current = db.one(account_query, account_args)
        if not current or current['id'] != account['id'] or current['password_hash'] != account['password_hash']:
            return json_response({"error": "账号已变化，请重新登录。"}, 401)
        account = current
        token, csrf = db.issue_token(), random_token(24)
        expires_at = timestamp + SESSION_DAYS * 86_400_000
        active_school = platform.login_school(body) if account['role'] == 'superadmin' else db.school_code
        throttle.clear()
        db.run(
            "INSERT INTO sessions(token_hash,user_id,csrf_token,expires_at,created_at,active_school) VALUES (?,?,?,?,?,?)",
            (sha256(token), account["id"], csrf, expires_at, timestamp, active_school),
        )
    response = json_response({"user": {
        "id": account["id"], "username": account["username"], "displayName": account["display_name"],
        "role": account["role"], "csrfToken": csrf,
        "grade": (db.one('SELECT grade FROM user_grades WHERE user_id=?', (account['id'],)) or {}).get('grade'),
        "permissions": capabilities(account),
        "school": platform.school(active_school),
    }})
    response.set_cookie(
        "iceclass_session", token, path="/", httponly=True, secure=True, samesite="Strict",
        max_age=SESSION_DAYS * 86_400,
    )
    return response


async def session(request: web.Request) -> web.Response:
    if is_classroom_request(request):
        user, error, code = classroom_identity(request)
        return json_response({"authenticated": bool(user), **({"user": user} if user else {"error": error, "code": code})},
                             200 if user else 401)
    user = current_user(request)
    return json_response({"authenticated": bool(user), **({"user": user} if user else {})})


async def logout(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    token = request.cookies.get("iceclass_session")
    if token:
        store(request).run("DELETE FROM sessions WHERE token_hash=?", (sha256(token),))
    response = json_response({"ok": True})
    response.del_cookie("iceclass_session", path="/", secure=True, httponly=True, samesite="Strict")
    return response


async def change_password(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    body = await read_json(request) or {}
    error = validate_password(body.get("newPassword"))
    if error:
        return json_response({"error": error}, 400)
    db = store(request)
    account = db.one("SELECT password_hash FROM users WHERE id=? AND enabled=1", (user["id"],))
    password = str(body.get("currentPassword", ""))
    if not account or len(password) > 128 or not await asyncio.to_thread(verify_password, password, account["password_hash"]):
        return json_response({"error": "当前密码不正确。"}, 403)
    encoded = await asyncio.to_thread(hash_password, body["newPassword"])
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    timestamp = now_ms()
    with db.transaction():
        changed = db.run("""UPDATE users SET password_hash=?,updated_at=?
                         WHERE id=? AND enabled=1 AND deleted_at IS NULL AND password_hash=?""",
                         (encoded, timestamp, user["id"], account["password_hash"])).rowcount
        if not changed:
            return json_response({"error": "账号已变化，请重新登录。"}, 409)
        db.run("DELETE FROM sessions WHERE user_id=?", (user["id"],))
        audit(db, user["id"], "user.password_change", "user", user["id"], None)
    response = json_response({"ok": True})
    response.del_cookie("iceclass_session", path="/", secure=True, httponly=True, samesite="Strict")
    return response


@teacher_read('classes', '查看班级')
async def list_classes(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    db = store(request)
    clause, args = scope_sql(user)
    rows = db.all(f"""SELECT c.*, (SELECT COUNT(*) FROM teacher_classes tc JOIN users u ON u.id=tc.user_id
               WHERE tc.class_id=c.id AND u.deleted_at IS NULL AND u.role='teacher') teacher_count,
               (SELECT MAX(last_seen_at) FROM devices d WHERE d.class_id=c.id AND d.enabled=1) last_seen_at
               FROM classes c WHERE {clause} ORDER BY c.name""", args)
    for row in rows:
        row['managedGrade'] = managed_class_grade(row['name'], row['grade'])
        managed = can_access_class(db, user, row['id'], include_disabled=True, include_teaching=False)
        row['canEditIsland'] = managed
        row['canReceiveVoice'] = managed
    rows.sort(key=class_row_sort_key)
    return json_response({"classes": rows})


@teacher_action('class.create', '创建班级', fields='name grade', roles=tuple(sorted(MANAGER_ROLES)))
async def create_class(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    body = await read_json(request) or {}
    name = normalize_class_name(body.get("name"))
    if not name:
        return json_response({"error": "班级名称应为 1 至 40 个字符。"}, 400)
    class_id = str(uuid.uuid4())
    timestamp = now_ms()
    db = store(request)
    try:
        grade = normalize_class_grade(body.get("grade"))
    except ValueError as error:
        return json_response({"error": str(error)}, 400)
    if not can_manage_grade(db, user, managed_class_grade(name, grade)):
        return json_response({'error': '只能在负责的年级创建班级。'}, 403)
    try:
        with db.transaction():
            db.run("INSERT INTO classes(id,name,grade,enabled,created_at,updated_at) VALUES (?,?,?,1,?,?)",
                   (class_id, name, grade, timestamp, timestamp))
            audit(db, user["id"], "class.create", "class", class_id, name)
    except sqlite3.IntegrityError:
        return json_response({"error": "班级名称已经存在。"}, 409)
    return json_response({"id": class_id, "name": name, "grade": grade}, 201)


@teacher_action('class.batch-create', '批量创建班级', fields='grade start end', roles=tuple(sorted(MANAGER_ROLES)))
async def batch_create_classes(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    body = await read_json(request) or {}
    try:
        grade = normalize_class_grade(body.get("grade"))
    except ValueError as error:
        return json_response({"error": str(error)}, 400)
    try:
        start, end = int(body.get("start")), int(body.get("end"))
    except (TypeError, ValueError):
        start, end = 0, 0
    if not grade or start < 1 or end > 60 or start > end:
        return json_response({"error": "请选择年级，并填写有效的起止班号。"}, 400)
    db = store(request)
    if not can_manage_grade(db, user, grade):
        return json_response({'error': '不能管理其他年级。'}, 403)
    timestamp = now_ms()
    created: list[str] = []
    with db.transaction():
        existing = {class_name_key(row["name"]) for row in db.all("SELECT name FROM classes")}
        for number in range(start, end + 1):
            name = f"{grade}（{number}）班"
            if class_name_key(name) in existing:
                continue
            db.run(
                "INSERT INTO classes(id, name, grade, enabled, created_at, updated_at) VALUES (?, ?, ?, 1, ?, ?)",
                (str(uuid.uuid4()), name, grade, timestamp, timestamp),
            )
            created.append(name)
        audit(db, user["id"], "class.batch_create", "class", None, json.dumps(created, ensure_ascii=False))
    return json_response({"created": created, "skipped": end - start + 1 - len(created)})


@teacher_action('class.update', '修改班级', fields='name grade enabled', target='class',
                roles=tuple(sorted(MANAGER_ROLES)), impact='停用会断开该班设备；更名会同步到教室。')
async def update_class(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    class_id = request.match_info["class_id"]
    db = store(request)
    existing = db.one("SELECT name,grade,enabled FROM classes WHERE id=?", (class_id,))
    if not existing:
        return json_response({"error": "班级不存在。"}, 404)
    if not can_access_class(db, user, class_id, include_disabled=True):
        return json_response({'error': '没有此班级的管理权限。'}, 403)
    body = await read_json(request) or {}
    name = existing["name"] if "name" not in body else normalize_class_name(body.get("name"))
    if not name:
        return json_response({"error": "班级名称应为 1 至 40 个字符。"}, 400)
    try:
        grade = normalize_class_grade(body["grade"]) if "grade" in body else existing["grade"]
    except ValueError as error:
        return json_response({"error": str(error)}, 400)
    if not can_manage_grade(db, user, managed_class_grade(name, grade)):
        return json_response({'error': '不能将班级移动到其他管理范围。'}, 403)
    if 'enabled' in body and type(body['enabled']) is not bool and body['enabled'] not in (0, 1):
        return json_response({'error': '请选择有效的班级状态。'}, 400)
    enabled = existing["enabled"] if "enabled" not in body else int(bool(body["enabled"]))
    try:
        with db.transaction():
            db.run("UPDATE classes SET name=?,grade=?,enabled=?,updated_at=? WHERE id=?",
                   (name, grade, enabled, now_ms(), class_id))
            audit(db, user["id"], "class.update", "class", class_id,
                  json.dumps({"name": name, "grade": grade, "enabled": bool(enabled)}, ensure_ascii=False))
    except sqlite3.IntegrityError:
        return json_response({"error": "班级名称已经存在。"}, 409)
    if enabled == 0 and existing["enabled"] != 0:
        await rooms(request).disconnect_all(class_id)
    elif name != existing['name']:
        await rooms(request).broadcast(class_id, {'type': 'binding_updated', 'classId': class_id, 'className': name})
    return json_response({"ok": True})


@teacher_read('class.status', '查看班级在线状态', target='class')
async def class_status(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    class_id = request.match_info["class_id"]
    if not can_access_class(store(request), user, class_id):
        return json_response({"error": "没有执行此操作的权限。"}, 403)
    return json_response({"online": rooms(request).online(class_id)})


@teacher_action('enrollment.class.create', '生成班级绑定码', target='class',
                roles=tuple(sorted(MANAGER_ROLES)), workflow='private-result',
                impact='将生成有效期为 15 分钟的班级绑定码；绑定码仅在本人界面显示。')
async def enrollment_code(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    class_id = request.match_info["class_id"]
    db = store(request)
    if not can_access_class(db, user, class_id):
        return json_response({'error': '没有此班级的管理权限。'}, 403)
    target = db.one("SELECT name FROM classes WHERE id=? AND enabled=1", (class_id,))
    if not target:
        return json_response({"error": "班级不存在或已停用。"}, 404)
    alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
    platform = request.app[PLATFORM_KEY]
    while True:
        code = "".join(secrets.choice(alphabet) for _ in range(8))
        if platform.available_bind_code(code, single_use=True):
            break
    shown = f"{code[:4]}-{code[4:]}"
    timestamp = now_ms()
    db.run(
        "INSERT INTO enrollment_codes(code_hash, class_id, expires_at, created_by, created_at) VALUES (?, ?, ?, ?, ?)",
        (sha256(code), class_id, timestamp + 900_000, user["id"], timestamp),
    )
    return json_response({"code": shown, "className": target["name"], "expiresAt": timestamp + 900_000})


def enrollment_token(db, proof, device_id):
    # Derive a repeatable credential without persisting either secret in plaintext.
    value = sha256(f'ICeClass/enrollment/{db.school_code}/{device_id}/{proof}')
    return value if db.school_code == DEFAULT_SCHOOL else f'{db.school_code}.{value}'


async def enroll_device(request: web.Request) -> web.Response:
    body = await read_json(request) or {}
    code = normalize_code(body.get("code"))
    db = store(request)
    proof = body.get('enrollmentProof')
    if proof is not None and (not isinstance(proof, str) or not re.fullmatch('[0-9a-f]{64}', proof)):
        return json_response({'error': '请使用本机保存的绑定核对信息。'}, 400)
    if proof:
        intent = sha256(json.dumps([code, body.get('classId'), body.get('replaceDeviceId'),
                                    request.headers.get('Authorization', '')]))
        receipt = db.one("""SELECT r.*,d.token_hash,d.enabled,d.deleted_at,d.class_id,d.binding_version,
                            c.name class_name,c.enabled class_enabled FROM enrollment_receipts r
                            JOIN devices d ON d.id=r.device_id JOIN classes c ON c.id=d.class_id
                            WHERE r.proof_hash=?""", (sha256(proof),))
        if receipt:
            token = enrollment_token(db, proof, receipt['device_id'])
            if (receipt['expires_at'] <= now_ms() or not receipt['enabled'] or receipt['deleted_at'] is not None
                    or not receipt['class_enabled'] or receipt['token_hash'] != sha256(token)
                    or (body.get('recoverOnly') is not True and receipt['intent_hash'] != intent)):
                return json_response({'error': '绑定结果已变化，请联系管理员核对设备。'}, 409)
            return json_response({'deviceId': receipt['device_id'], 'deviceToken': token,
                                  'bindingVersion': receipt['binding_version'], 'classId': receipt['class_id'],
                                  'className': receipt['class_name']})
    if body.get('recoverOnly') is True:
        return json_response({'error': '未找到有效绑定结果，请核对设备后再使用绑定码。'}, 404)
    device_name = str(body.get("deviceName", "")).strip()[:80] or "教室电脑"
    if not code:
        return json_response({"error": "请输入绑定码。"}, 400)
    school_class_id = body.get("classId")
    service = sys.modules[__name__]
    denied = (check_school_code(request, service, code) if school_class_id is not None
              else check_enrollment_limit(request, service))
    if denied is not None:
        return denied
    timestamp = now_ms()
    code_hash = sha256(code)
    token = db.issue_token()
    device_id = str(uuid.uuid4())
    previous = None
    try:
        db.run("BEGIN IMMEDIATE")
        replacement = body.get('replaceDeviceId')
        if replacement is not None:
            authorization = request.headers.get('Authorization', '')
            previous_token = authorization[7:] if authorization.startswith('Bearer ') else ''
            if previous_token and token_school(previous_token) != db.school_code:
                db.run('ROLLBACK')
                return json_response({'error': '原设备与绑定码属于不同学校，请核对学校。',
                                      'schoolCode': db.school_code}, 403)
            previous = db.one('SELECT id,class_id,enabled FROM devices WHERE id=? AND token_hash=? AND deleted_at IS NULL',
                              (str(replacement), sha256(previous_token) if previous_token else ''))
            if not previous or not previous['enabled']:
                db.run('ROLLBACK')
                return json_response({'error': '原设备身份无效或已被管理员停用。'}, 403)
            device_id = previous['id']
        row = (db.one("SELECT id class_id, name class_name FROM classes WHERE id=? AND enabled=1", (str(school_class_id),))
               if school_class_id is not None else db.one(
                   """SELECT e.class_id, c.name class_name FROM enrollment_codes e JOIN classes c ON c.id=e.class_id
                      WHERE e.code_hash=? AND e.expires_at>? AND c.enabled=1""", (code_hash, timestamp)))
        if not row:
            db.run("ROLLBACK")
            if school_class_id is None:
                check_enrollment_limit(request, service, failed=True)
            return json_response({"error": "绑定码无效或已过期。"}, 404)
        deleted = (db.run("DELETE FROM enrollment_codes WHERE code_hash=? AND expires_at>?", (code_hash, timestamp))
                   if school_class_id is None else None)
        if deleted is not None and deleted.rowcount != 1:
            db.run("ROLLBACK")
            return json_response({"error": "绑定码已被使用，请重新生成。"}, 409)
        if proof:
            token = enrollment_token(db, proof, device_id)
        if previous:
            db.run('UPDATE devices SET class_id=?,name=?,token_hash=?,verified_at=NULL,updated_at=? WHERE id=?',
                   (row['class_id'], device_name, sha256(token), timestamp, device_id))
            rotate_binding(db, device_id, now_ms())
        else:
            db.run(
                "INSERT INTO devices(id, class_id, name, token_hash, enabled, created_at, updated_at) VALUES (?, ?, ?, ?, 1, ?, ?)",
                (device_id, row["class_id"], device_name, sha256(token), timestamp, timestamp),
            )
        if proof:
            db.run('INSERT INTO enrollment_receipts VALUES(?,?,?,?)',
                   (sha256(proof), intent, device_id, timestamp + 86_400_000))
        version = db.one('SELECT binding_version FROM devices WHERE id=?', (device_id,))['binding_version']
        record_computer_info(db, device_id, body.get('computer'), timestamp)
        db.run("COMMIT")
    except Exception:
        with suppress(sqlite3.Error):
            db.run("ROLLBACK")
        raise
    if previous:
        await rooms(request).disconnect_device(previous['class_id'], device_id)
    return json_response({"deviceId": device_id, "deviceToken": token, "bindingVersion": version, "classId": row["class_id"], "className": row["class_name"]})


@teacher_read('users', '查看账号与授权', roles=tuple(sorted(MANAGER_ROLES)))
async def list_teachers(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    db = store(request)
    teachers = db.all("SELECT id, username, display_name, role, enabled, created_at FROM users WHERE role!='superadmin' AND deleted_at IS NULL ORDER BY username")
    visible = []
    for teacher in teachers:
        editable = can_manage_user(db, user, teacher)
        if not editable and teacher['id'] != user['id']:
            continue
        clause, args = scope_sql(teacher)
        teacher['classes'] = db.all(f'''SELECT c.id,c.name,c.enabled,c.grade,managed_class_grade(c.name,c.grade) AS managedGrade
            FROM classes c WHERE {clause} ORDER BY c.name''', args)
        teacher['classes'].sort(key=lambda c: class_sort_key(c['name']))
        for key, table in (('headClasses', 'teacher_classes'), ('teachingClasses', 'teaching_classes')):
            teacher[key] = db.all(f'''SELECT c.id,c.name,c.enabled FROM classes c
                JOIN {table} assignment ON assignment.class_id=c.id WHERE assignment.user_id=?''', (teacher['id'],))
            teacher[key].sort(key=lambda c: class_sort_key(c['name']))
        teacher['grade'] = (db.one('SELECT grade FROM user_grades WHERE user_id=?', (teacher['id'],)) or {}).get('grade')
        teacher['canManage'] = editable
        visible.append(teacher)
    return json_response({'teachers': visible, 'assignableRoles': capabilities(user)['assignableRoles']})


def staff_assignment(db, actor, role, body, existing=None):
    if role not in managed_roles(actor):
        raise PermissionError('不能创建或授予此身份。')
    if role == 'grade_leader':
        grade = body.get('grade')
        if grade is None and existing and existing['role'] == role:
            grade = (db.one('SELECT grade FROM user_grades WHERE user_id=?', (existing['id'],)) or {}).get('grade')
        grade = normalize_class_grade(grade)
        if not grade:
            raise ValueError('请为年级部选择负责年级。')
        if not can_manage_grade(db, actor, grade):
            raise PermissionError('不能授权其他年级。')
        return [], [], grade
    if role not in {'teacher', 'subject_teacher'}:
        return [], [], None

    def assignments(key, table, legacy=False, preserve=True):
        requested = body.get(key, body.get('classIds') if legacy else None)
        if requested is None:
            requested = [r['class_id'] for r in db.all(f'SELECT class_id FROM {table} WHERE user_id=?', (existing['id'],))] if existing and preserve else []
        if not isinstance(requested, list) or len(requested) > 200 or any(not isinstance(cid, str) for cid in requested):
            raise ValueError('班级授权格式不正确。')
        if key in body and legacy and 'classIds' in body and body['classIds'] != requested:
            raise ValueError('班级授权字段不一致，请刷新后重试。')
        return list(dict.fromkeys(requested))

    heads = assignments('headClassIds', 'teacher_classes', legacy=role == 'teacher', preserve=role == 'teacher')
    teaching = assignments('teachingClassIds', 'teaching_classes', legacy=role == 'subject_teacher')
    if role == 'subject_teacher' and heads:
        raise ValueError('任课老师不能分配带班班级。')
    assigned = set(heads) | set(teaching)
    if any(not db.one('SELECT id FROM classes WHERE id=?', (cid,)) for cid in assigned):
        raise ValueError('有班级已不存在，请刷新后重试。')
    if actor['role'] not in SCHOOL_ROLES and (not assigned or not assigned.issubset(class_ids(db, actor))):
        raise PermissionError('只能授权本人管理范围内的班级。')
    return heads, teaching, None


def save_staff_assignment(db, teacher_id, heads, teaching, grade):
    for table, assigned in (('teacher_classes', heads), ('teaching_classes', teaching)):
        db.run(f'DELETE FROM {table} WHERE user_id=?', (teacher_id,))
        for cid in assigned:
            db.run(f'INSERT INTO {table}(user_id,class_id) VALUES(?,?)', (teacher_id, cid))
    db.run('DELETE FROM user_grades WHERE user_id=?', (teacher_id,))
    if grade:
        db.run('INSERT INTO user_grades(user_id,grade) VALUES(?,?)', (teacher_id, grade))


@teacher_action('user.create', '创建账号',
                fields='username displayName role classIds headClassIds teachingClassIds grade',
                roles=tuple(sorted(MANAGER_ROLES)), impact='请在确认时填写初始密码；密码不会交给班班。')
async def create_teacher(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    body = await read_json(request) or {}
    username = str(body.get("username", "")).strip()
    display_name = str(body.get("displayName", "")).strip()
    role = body.get("role", "teacher")
    if not isinstance(role, str) or role not in STAFF_ROLES:
        return json_response({"error": "请选择校长、主任、年级部、班主任或任课老师。"}, 400)
    if not USERNAME_RE.match(username):
        return json_response({"error": "用户名需为 3 至 64 位字母、数字或 ._@-。"}, 400)
    if not 1 <= len(display_name) <= 40:
        return json_response({"error": "姓名应为 1 至 40 个字符。"}, 400)
    error = validate_password(body.get("password"))
    if error:
        return json_response({"error": error}, 400)
    encoded = await asyncio.to_thread(hash_password, body["password"])
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    teacher_id = str(uuid.uuid4())
    timestamp = now_ms()
    db = store(request)
    try:
        heads, teaching, grade = staff_assignment(db, user, role, body)
    except (ValueError, PermissionError) as error:
        return json_response({'error': str(error)}, 403 if isinstance(error, PermissionError) else 400)
    try:
        with db.transaction():
            db.run(
                "INSERT INTO users(id, username, display_name, role, password_hash, enabled, created_at, updated_at) VALUES (?, ?, ?, ?, ?, 1, ?, ?)",
                (teacher_id, username, display_name, role, encoded, timestamp, timestamp),
            )
            save_staff_assignment(db, teacher_id, heads, teaching, grade)
            audit(db, user["id"], "teacher.create", "user", teacher_id, username)
    except sqlite3.IntegrityError:
        return json_response({"error": "用户名已经存在。"}, 409)
    return json_response({"id": teacher_id, "username": username, "displayName": display_name, "role": role}, 201)


@teacher_action('user.update', '修改账号与授权',
                fields='displayName role enabled classIds headClassIds teachingClassIds grade', target='user',
                roles=tuple(sorted(MANAGER_ROLES)), impact='停用或调整权限后，该账号需要重新登录。')
async def update_teacher(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    teacher_id = request.match_info["teacher_id"]
    db = store(request)
    existing = db.one("SELECT id, display_name, role, enabled FROM users WHERE id=? AND role!='superadmin' AND deleted_at IS NULL", (teacher_id,))
    if not existing:
        return json_response({"error": "账号不存在。"}, 404)
    if not can_manage_user(db, user, existing):
        return json_response({'error': '不能修改本人、上级或其他范围的账号。'}, 403)
    body = await read_json(request) or {}
    display_name = str(body.get("displayName", existing["display_name"])).strip()
    role = body.get("role", existing["role"])
    if not isinstance(role, str) or role not in STAFF_ROLES:
        return json_response({"error": "请选择校长、主任、年级部、班主任或任课老师。"}, 400)
    if not 1 <= len(display_name) <= 40:
        return json_response({"error": "姓名应为 1 至 40 个字符。"}, 400)
    enabled = existing["enabled"] if "enabled" not in body else int(bool(body["enabled"]))
    try:
        heads, teaching, grade = staff_assignment(db, user, role, body, existing)
    except (ValueError, PermissionError) as error:
        return json_response({'error': str(error)}, 403 if isinstance(error, PermissionError) else 400)
    with db.transaction():
        db.run("UPDATE users SET display_name=?, role=?, enabled=?, updated_at=? WHERE id=?", (display_name, role, enabled, now_ms(), teacher_id))
        assignment_changed = any(key in body for key in ('classIds', 'headClassIds', 'teachingClassIds', 'grade', 'role'))
        if assignment_changed:
            save_staff_assignment(db, teacher_id, heads, teaching, grade)
        if not enabled or assignment_changed:
            db.run("DELETE FROM sessions WHERE user_id=?", (teacher_id,))
        audit(db, user["id"], "teacher.update", "user", teacher_id, json.dumps({"displayName": display_name, "role": role, "enabled": bool(enabled)}, ensure_ascii=False))
    return json_response({"ok": True})


@teacher_action('user.password', '重置账号密码', target='user', roles=tuple(sorted(MANAGER_ROLES)),
                impact='请在确认时填写新密码；原有登录会失效，密码不会交给班班。')
async def reset_teacher_password(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    body = await read_json(request) or {}
    error = validate_password(body.get("password"))
    if error:
        return json_response({"error": error}, 400)
    teacher_id = request.match_info["teacher_id"]
    db = store(request)
    target = db.one('SELECT id,role FROM users WHERE id=? AND deleted_at IS NULL', (teacher_id,))
    if not target or not can_manage_user(db, user, target):
        return json_response({'error': '没有此账号的管理权限。'}, 403)
    encoded = await asyncio.to_thread(hash_password, body["password"])
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    with db.transaction():
        target = db.one('SELECT id,role FROM users WHERE id=? AND deleted_at IS NULL', (teacher_id,))
        if not target or not can_manage_user(db, user, target):
            return json_response({'error': '没有此账号的管理权限。'}, 403)
        cursor = db.run(
            "UPDATE users SET password_hash=?, updated_at=? WHERE id=? AND role!='superadmin' AND deleted_at IS NULL",
            (encoded, now_ms(), teacher_id),
        )
        if cursor.rowcount != 1:
            return json_response({"error": "账号不存在。"}, 404)
        db.run("DELETE FROM sessions WHERE user_id=?", (teacher_id,))
        audit(db, user["id"], "teacher.password_reset", "user", teacher_id, None)
    return json_response({"ok": True})


@teacher_action('user.classes', '修改账号班级授权', fields='classIds headClassIds teachingClassIds grade',
                target='user', roles=tuple(sorted(MANAGER_ROLES)), impact='调整授权后，该账号需要重新登录。')
async def set_teacher_classes(request: web.Request) -> web.Response:
    return await update_teacher(request)


@teacher_read('device.bindings', '查看设备绑定', roles=tuple(sorted(MANAGER_ROLES)))
async def list_devices(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    rows = store(request).all(
        """SELECT d.id, d.class_id, c.name class_name, d.name, d.enabled, d.last_seen_at, d.created_at,
           d.computer_name,d.os_version,d.local_addresses,d.identity_seen_at,d.binding_note,d.verified_at
           FROM devices d JOIN classes c ON c.id=d.class_id WHERE d.deleted_at IS NULL ORDER BY c.name, d.created_at DESC"""
    )
    rows = [r for r in rows if can_access_class(store(request), user, r['class_id'], include_disabled=True)]
    rows.sort(key=lambda row: (*class_sort_key(row.get("class_name")), -int(row.get("created_at") or 0)))
    counts = {r['class_id']: r['n'] for r in store(request).all('SELECT class_id,COUNT(*) n FROM devices WHERE enabled=1 AND deleted_at IS NULL GROUP BY class_id')}
    for row in rows:
        device_summary(row, rooms(request), counts)
    return json_response({"devices": rows})


@teacher_action('device.update', '修改设备绑定', fields='name classId enabled note verified', target='device',
                roles=tuple(sorted(MANAGER_ROLES)), impact='改绑或停用会影响这台教室电脑的连接。')
async def update_device(request: web.Request) -> web.Response:
    user = require_manager(request)
    if isinstance(user, web.Response):
        return user
    body = await read_json(request) or {}
    if not any(key in body for key in ('enabled', 'classId', 'name', 'note', 'verified')):
        return json_response({"error": "请选择需要修改的设备信息。"}, 400)
    for key in ('enabled', 'verified'):
        if key in body and not isinstance(body[key], bool):
            return json_response({"error": "设备状态不正确。"}, 400)
    device_id = request.match_info["device_id"]
    db = store(request)
    device = db.one("SELECT id,class_id,name,enabled,binding_note,verified_at FROM devices WHERE id=? AND deleted_at IS NULL", (device_id,))
    if not device:
        return json_response({"error": "设备不存在。"}, 404)
    if not can_access_class(db, user, device['class_id'], include_disabled=True):
        return json_response({'error': '没有此设备的管理权限。'}, 403)
    cid = body.get('classId', device['class_id'])
    if not isinstance(cid, str) or (cid != device['class_id'] and not db.one('SELECT id FROM classes WHERE id=? AND enabled=1', (cid,))):
        return json_response({'error': '请选择启用的目标班级。'}, 400)
    if not can_access_class(db, user, cid, include_disabled=True):
        return json_response({'error': '没有目标班级的管理权限。'}, 403)
    name, note = body.get('name', device['name']), body.get('note', device['binding_note'])
    if not isinstance(name, str) or not 1 <= len(name.strip()) <= 80 or not isinstance(note, str) or len(note.strip()) > 120:
        return json_response({'error': '设备名称应为 1 至 80 个字符，位置备注最多 120 个字符。'}, 400)
    verified = device['verified_at'] if cid == device['class_id'] else None
    if 'verified' in body:
        verified = now_ms() if body['verified'] else None
    enabled = int(body.get('enabled', bool(device['enabled'])))
    with db.transaction():
        db.run('UPDATE devices SET class_id=?,name=?,binding_note=?,verified_at=?,enabled=?,updated_at=? WHERE id=?',
               (cid, name.strip(), note.strip(), verified, enabled, now_ms(), device_id))
        if cid != device['class_id']:
            rotate_binding(db, device_id, now_ms())
        audit(db, user['id'], 'device.update', 'device', device_id,
              json.dumps({'previousClassId': device['class_id'], 'classId': cid, 'name': name.strip(), 'enabled': bool(enabled), 'verified': bool(verified)}, ensure_ascii=False))
    if not enabled or cid != device['class_id']:
        await rooms(request).disconnect_device(device["class_id"], device_id)
    elif name.strip() != device['name']:
        class_name = db.one('SELECT name FROM classes WHERE id=?', (cid,))['name']
        for ws, did in list(rooms(request).sockets.get(cid, {}).items()):
            if did == device_id and not ws.closed:
                await ws.send_json({'type': 'binding_updated', 'classId': cid, 'className': class_name, 'deviceName': name.strip()})
    return json_response({"ok": True})


@teacher_action('notice.send', '发送班级通知', fields='text alertLevel ttsVolume ttsSpeed displayDurationSec',
                target='class', confirm=False)
async def send_shout(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    is_multipart = request.headers.get("Content-Type", "").lower().startswith("multipart/form-data")
    if is_multipart:
        fields, audio_bytes = await read_multipart_shout(request)
        body: dict[str, Any] = fields
        body["audio"] = audio_bytes
    else:
        body = await read_json(request) or {}
    class_id = str(body.get("classId", ""))
    db = store(request)
    if not can_access_class(db, user, class_id):
        return json_response({"error": "没有执行此操作的权限。"}, 403)
    audio_bytes = body.get("audio") if isinstance(body.get("audio"), bytes) else None
    is_audio = audio_bytes is not None
    alert_level = body.get("alertLevel") if body.get("alertLevel") in {"info", "warning", "urgent"} else "warning"
    text = str(body.get("text", "")).strip()
    if is_audio:
        if alert_level == "info":
            return json_response({"error": "语音喊话会播放教师原声，请选择“重要”或“紧急”。"}, 400)
        validation = validate_wav(audio_bytes)
        if validation is None:
            return json_response({"error": "语音格式不正确，请使用 0.5 至 30 秒的单声道 WAV 录音。"}, 400)
        text = "语音喊话"
    elif not 1 <= len(text) <= 500:
        return json_response({"error": "喊话内容应为 1 至 500 个字符。"}, 400)
    operation = body.get("operationId")
    if operation is not None:
        if not isinstance(operation, str) or not re.fullmatch(r'[a-zA-Z0-9_-]{16,80}', operation):
            return json_response({"error": "发送请求编号无效，请重新确认。"}, 400)
        key = (user['id'], class_id, operation)
        digest = sha256(json.dumps([text, alert_level, body.get('ttsVolume'), body.get('ttsSpeed'),
                                    body.get('displayDurationSec'), hashlib.sha256(audio_bytes or b'').hexdigest()]))
        prior = db.one("""SELECT o.digest,o.message_id,s.status,s.status_detail FROM shout_operations o
                        LEFT JOIN shouts s ON s.id=o.message_id
                        WHERE o.sender_id=? AND o.class_id=? AND o.operation_id=?""", key)
        if prior:
            if prior['digest'] != digest or not prior['status']:
                return json_response({'error': '本次发送已处理或内容已变更，请核对通知记录。'}, 409)
            return json_response({'id': prior['message_id'], 'status': prior['status'],
                                  'detail': prior['status_detail'], 'replayed': True}, 202)
    timestamp = now_ms()
    quiet_period = active_quiet_period(db, timestamp)
    quiet_acknowledged = body.get("quietAcknowledged") is True or str(body.get("quietAcknowledged", "")).lower() == "true"
    if quiet_period is not None and not quiet_acknowledged:
        return json_response({
            "error": "当前是禁言上课时间，请确认后再发送。",
            "code": "quiet_confirmation_required",
            "quietPeriod": quiet_period,
        }, 409)
    quiet_override = int(quiet_period is not None)
    volume = 0 if alert_level == "info" else clamp(body.get("ttsVolume", 1), 0, 1, 1)
    speed = round(clamp(body.get("ttsSpeed", 0), -10, 10, 0))
    duration = round(clamp(body.get("displayDurationSec", 10), 5, 60, 10))
    message_id = str(uuid.uuid4())
    expires_at = timestamp + 30_000
    room = rooms(request)
    online = room.online(class_id)
    unreached = None
    status = "sent" if online else "offline"
    content_type = "audio" if is_audio else "text"
    audio_path: str | None = None
    audio_size: int | None = None
    audio_duration_ms: int | None = None
    audio_root = request.app[AUDIO_ROOT_KEY]
    if is_audio:
        audio_duration_ms, audio_size = validate_wav(audio_bytes) or (None, None)
        audio_path = f"{message_id}.wav"
        try:
            write_audio_file(db, audio_root, audio_path, audio_bytes)
        except OSError:
            return json_response({"error": "语音暂存失败，请稍后重试。"}, 503)
    try:
        with db.transaction():
            db.run(
                """INSERT INTO shouts(id, class_id, sender_id, sender_name, text, alert_level, tts_volume, tts_speed,
                   display_duration_sec, status, status_detail, created_at, expires_at, content_type, audio_path, audio_size,
                   audio_duration_ms, quiet_override) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                (message_id, class_id, user["id"], user["displayName"], text, alert_level, volume, speed, duration, status,
                 "已发送到教室实时通道" if online else "教室电脑当前离线", timestamp, expires_at, content_type, audio_path,
                 audio_size, audio_duration_ms, quiet_override),
            )
            if operation:
                db.run('INSERT INTO shout_operations VALUES(?,?,?,?,?,?)', (*key, digest, message_id, timestamp))
            if is_audio and online:
                # Freeze the fan-out before the first await. A fast screen can reply while sending to the next.
                unreached = {did for ws, did in room.sockets.get(class_id, {}).items() if not ws.closed}
                for did in unreached:
                    db.run('INSERT INTO shout_targets(message_id,device_id) VALUES(?,?)', (message_id, did))
    except sqlite3.Error:
        unlink_audio_files(db, audio_root, (audio_path,))
        raise
    if not online:
        if is_audio:
            # Offline voice messages are never replayed; remove the temporary file immediately.
            clear_shout_audio(room, message_id, class_id)
        return json_response({"id": message_id, "status": "offline", "detail": "教室电脑当前离线，消息不会在恢复网络后补播。"}, 202)
    payload = {
        "type": "shout", "version": "1.0", "message_id": message_id, "timestamp": timestamp,
        "expires_at": expires_at, "action": "shout", "data": {
            "sender_name": user["displayName"], "text": text, "tts_volume": volume, "tts_speed": speed,
            "display_duration_sec": duration, "alert_level": alert_level, "content_type": content_type,
            "audio_url": f"/api/shouts/{message_id}/audio" if is_audio else None,
            "audio_duration_ms": audio_duration_ms,
        },
    }
    if is_audio:
        room.schedule_voice_deadline(message_id, class_id, expires_at)
    delivered = await room.broadcast(class_id, payload, unreached=unreached)
    if delivered < 1:
        db.run("UPDATE shouts SET status='offline', status_detail='教室连接已断开' WHERE id=?", (message_id,))
        if is_audio:
            db.run("UPDATE shout_targets SET terminal='failed' WHERE message_id=? AND terminal IS NULL", (message_id,))
            clear_shout_audio(room, message_id, class_id)
        return json_response({"id": message_id, "status": "offline", "detail": "教室连接刚刚断开。"}, 202)
    if unreached:
        # A transport failure is not a receipt. Preserve early feedback and settle the fan-out once.
        with db.transaction():
            for device_id in unreached:
                db.run("""UPDATE shout_targets SET terminal='failed'
                          WHERE message_id=? AND device_id=? AND terminal IS NULL""", (message_id, device_id))
        clear_shout_audio(room, message_id, class_id)
    return json_response({"id": message_id, "status": "sent"}, 202)


@teacher_manual('通知原声需要教室设备凭证并返回原始音频流，由已绑定的教室播放器播放。')
async def shout_audio(request: web.Request) -> web.StreamResponse:
    device = authenticate_device(request)
    if not device:
        return json_response({"error": "教室身份验证失败。"}, 401)
    message_id = request.match_info["message_id"]
    row = store(request).one(
        """SELECT audio_path, content_type FROM shouts WHERE id=? AND class_id=? AND expires_at>?
           AND EXISTS (SELECT 1 FROM shout_targets t WHERE t.message_id=shouts.id AND t.device_id=?)""",
        (message_id, device["class_id"], now_ms(), device["id"]),
    )
    if not row or row["content_type"] != "audio" or not row["audio_path"]:
        return json_response({"error": "语音不存在或已经清理。"}, 404)
    audio_root = request.app[AUDIO_ROOT_KEY]
    target = (audio_root / str(row["audio_path"])).resolve()
    if audio_root.resolve() not in target.parents or not target.is_file():
        return json_response({"error": "语音文件不存在或已经清理。"}, 404)
    return web.FileResponse(target, headers={"Content-Type": "audio/wav", "Cache-Control": "no-store"})


@teacher_manual('教室来音需要设备凭证和现场录制的 WAV 音频，由教室端录音界面上传。')
async def upload_classroom_voice(request: web.Request) -> web.Response:
    device = bound_device(request)
    if not device:
        return json_response({"error": "班级绑定已变更或失效，请更新教室端、重连并核对班级后重新录音。"}, 401)
    if not request.headers.get("Content-Type", "").lower().startswith("multipart/form-data"):
        return json_response({"error": "请上传录音文件。"}, 400)
    try:
        fields, audio_bytes = await read_multipart_shout(request)
    except web.HTTPRequestEntityTooLarge:
        return json_response({"error": "录音文件不能超过 4 MB。"}, 413)
    if audio_bytes is None:
        return json_response({"error": "没有收到录音文件。"}, 400)
    validation = validate_wav(audio_bytes)
    if validation is None:
        return json_response({"error": "录音格式不正确，请使用 0.5 至 30 秒的单声道 WAV 录音。"}, 400)
    if authenticate_device(request) != device:
        return json_response({"error": "教室身份验证失败。"}, 401)
    db = store(request)
    timestamp = now_ms()
    recent = db.one(
        "SELECT COUNT(*) count FROM classroom_voice_messages WHERE device_id=? AND created_at>?",
        (device["id"], timestamp - CLASSROOM_VOICE_RATE_WINDOW_MS),
    )
    if int(recent["count"] if recent else 0) >= CLASSROOM_VOICE_RATE_LIMIT:
        return json_response({"error": "发送太频繁，请稍后再试。"}, 429)
    duration_ms, audio_size = validation
    message_id = str(uuid.uuid4())
    relative_path = f"classroom/{message_id}.wav"
    audio_root = request.app[AUDIO_ROOT_KEY]
    try:
        write_audio_file(db, audio_root, relative_path, audio_bytes)
    except OSError:
        return json_response({"error": "录音暂存失败，请稍后重试。"}, 503)
    try:
        db.run(
            """INSERT INTO classroom_voice_messages(id, class_id, device_id, audio_path, audio_size,
               audio_duration_ms, created_at, expires_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)""",
            (message_id, device["class_id"], device["id"], relative_path, audio_size, duration_ms, timestamp, timestamp + CLASSROOM_VOICE_TTL_MS),
        )
    except sqlite3.Error:
        unlink_audio_files(db, audio_root, (relative_path,))
        raise
    return json_response({"id": message_id, "status": "sent", "durationMs": duration_ms}, 202)


@teacher_read('voice', '查看教室来音记录', fields='classId', head_only=True)
async def list_classroom_voice(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    class_id = request.query.get("classId", "")
    db = store(request)
    if class_id and not can_access_class(db, user, class_id, include_disabled=True, include_teaching=False):
        return json_response({"error": "没有执行此操作的权限。"}, 403)
    conditions = ["m.expires_at>?", "m.audio_path IS NOT NULL"]
    params: list[Any] = [now_ms()]
    if class_id:
        conditions.append("m.class_id=?")
        params.append(class_id)
    clause, args = scope_sql(user, 'm.class_id', include_teaching=False)
    conditions.append(clause)
    params.extend(args)
    where = " AND ".join(conditions)
    rows = db.all(
        f"""SELECT m.id, m.class_id, c.name class_name, m.audio_duration_ms, m.created_at,
               EXISTS (SELECT 1 FROM classroom_voice_receipts r WHERE r.message_id=m.id AND r.user_id=?) played_by_me
               FROM classroom_voice_messages m JOIN classes c ON c.id=m.class_id
               WHERE {where} ORDER BY m.created_at DESC LIMIT 100""",
        (user["id"], *params),
    )
    for row in rows:
        row["played_by_me"] = bool(row["played_by_me"])
        row["audio_url"] = f"/api/classroom-voice/{row['id']}/audio"
    return json_response({"messages": rows})


@teacher_manual('来音包含原始音频，需要有本班管理权限的本人在来音界面收听。')
async def classroom_voice_audio(request: web.Request) -> web.StreamResponse:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    message_id = request.match_info["message_id"]
    db = store(request)
    row = db.one(
        "SELECT id, class_id, audio_path FROM classroom_voice_messages WHERE id=? AND expires_at>?",
        (message_id, now_ms()),
    )
    if not row or not row["audio_path"] or not can_access_class(db, user, row["class_id"], include_disabled=True, include_teaching=False):
        return json_response({"error": "语音不存在、已清理或无权播放。"}, 404)
    target = (request.app[AUDIO_ROOT_KEY] / str(row["audio_path"])).resolve()
    if request.app[AUDIO_ROOT_KEY].resolve() not in target.parents or not target.is_file():
        return json_response({"error": "语音文件不存在或已经清理。"}, 404)
    return web.FileResponse(target, headers={"Content-Type": "audio/wav", "Cache-Control": "no-store"})


@teacher_manual('来音播放或转写成功后由收听端本人确认，不代为标记已听。')
async def classroom_voice_played(request):
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    db = store(request)
    message_id = request.match_info["message_id"]
    row = db.one("SELECT class_id FROM classroom_voice_messages WHERE id=? AND expires_at>?",
                 (message_id, now_ms()))
    if not row or not can_access_class(db, user, row['class_id'], include_disabled=True, include_teaching=False):
        return json_response({"error": "来音已过期或无权确认。"}, 404)
    db.run("INSERT OR IGNORE INTO classroom_voice_receipts(message_id, user_id, played_at) VALUES (?, ?, ?)",
           (message_id, user["id"], now_ms()))
    return json_response({"ok": True})


@teacher_action('voice.delete', '删除来音', target='voice', head_only=True,
                impact='将删除指定来音和音频文件。')
async def delete_classroom_voice(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    message_id = request.match_info["message_id"]
    db = store(request)
    with db.transaction():
        row = db.one("SELECT class_id, audio_path FROM classroom_voice_messages WHERE id=?", (message_id,))
        if not row:
            return json_response({"error": "语音留言不存在或已经删除。"}, 404)
        if not can_access_class(db, user, row["class_id"], include_disabled=True, include_teaching=False):
            return json_response({"error": "没有执行此操作的权限。"}, 403)
        db.run("DELETE FROM classroom_voice_messages WHERE id=?", (message_id,))
        audit(db, user["id"], "classroom_voice.delete", "classroom_voice", message_id, json.dumps({"classId": row["class_id"]}))
    unlink_audio_files(db, request.app[AUDIO_ROOT_KEY], (row["audio_path"],))
    return json_response({"deleted": True, "id": message_id})


def history_query(request: web.Request, export: bool = False) -> tuple[dict[str, Any], str, tuple[Any, ...]] | web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    class_id = request.query.get("classId", "")
    db = store(request)
    if class_id and not can_access_class(db, user, class_id, include_disabled=True):
        return json_response({"error": "没有执行此操作的权限。"}, 403)
    conditions: list[str] = []
    params: list[Any] = []
    if class_id:
        conditions.append("s.class_id=?")
        params.append(class_id)
    join = ""
    clause, args = scope_sql(user, 's.class_id')
    conditions.append(clause)
    params.extend(args)
    where = f"WHERE {' AND '.join(conditions)}" if conditions else ""
    return user, f"{join} {where}", tuple(params)


@teacher_read('history', '查看通知记录', fields='classId limit offset')
async def list_history(request: web.Request) -> web.Response:
    query = history_query(request)
    if isinstance(query, web.Response):
        return query
    _, suffix, params = query
    limit = round(clamp(request.query.get("limit", 50), 1, 200, 50))
    offset = round(clamp(request.query.get("offset", 0), 0, 100_000, 0))
    rows = store(request).all(
        f"""SELECT s.id, s.class_id, c.name class_name, s.sender_name, s.text, s.alert_level, s.status,
            s.status_detail, s.created_at, s.received_at, s.displayed_at, s.acknowledged_at, s.content_type,
            s.audio_duration_ms, s.quiet_override,
            EXISTS(SELECT 1 FROM shout_targets t WHERE t.message_id=s.id AND t.terminal IS NULL) AS delivery_pending
            FROM shouts s JOIN classes c ON c.id=s.class_id {suffix}
            ORDER BY s.created_at DESC LIMIT ? OFFSET ?""",
        (*params, limit + 1, offset),
    )
    return json_response({"history": rows[:limit], "hasMore": len(rows) > limit, "offset": offset})


@teacher_action('history.export', '导出通知记录', fields='classId', confirm=False, workflow='download')
async def export_history(request: web.Request) -> web.Response:
    query = history_query(request, export=True)
    if isinstance(query, web.Response):
        return query
    _, suffix, params = query
    rows = store(request).all(
        f"""SELECT c.name class_name, s.sender_name, s.text, s.alert_level, s.status, s.status_detail, s.created_at,
            s.received_at, s.displayed_at, s.acknowledged_at, s.content_type, s.audio_duration_ms, s.quiet_override
            FROM shouts s JOIN classes c ON c.id=s.class_id {suffix}
            ORDER BY s.created_at DESC LIMIT 10000""",
        params,
    )
    output = io.StringIO()
    writer = csv.writer(output)
    writer.writerow(["班级", "发送教师", "通知级别", "禁言时段确认发送", "内容类型", "时长（秒）", "喊话内容", "状态", "状态说明", "发送时间", "收到时间", "展示时间", "人工知晓时间"])
    for row in rows:
        writer.writerow([
            row["class_name"], row["sender_name"], alert_level_label(row["alert_level"]),
            "是" if row["quiet_override"] else "否",
            "语音" if row["content_type"] == "audio" else "文字",
            round((row["audio_duration_ms"] or 0) / 1000, 1) if row["content_type"] == "audio" else "",
            row["text"], row["status"], row["status_detail"],
            iso_time(row["created_at"]), iso_time(row["received_at"]), iso_time(row["displayed_at"]),
            iso_time(row["acknowledged_at"]),
        ])
    return web.Response(
        body=("\ufeff" + output.getvalue()).encode("utf-8"),
        headers={"Content-Type": "text/csv; charset=utf-8", "Content-Disposition": f'attachment; filename="shout-history-{now_ms()}.csv"'},
    )


@teacher_action('history.delete', '删除通知记录', target='history', impact='将删除指定通知记录。')
async def delete_history(request: web.Request) -> web.Response:
    user = require_user(request)
    if isinstance(user, web.Response):
        return user
    message_id = request.match_info["message_id"]
    db = store(request)
    with db.transaction():
        row = db.one("SELECT class_id, audio_path FROM shouts WHERE id=?", (message_id,))
        if not row:
            return json_response({"error": "喊话记录不存在或已经删除。"}, 404)
        if not can_access_class(db, user, row["class_id"], include_disabled=True):
            return json_response({"error": "没有执行此操作的权限。"}, 403)
        db.run("DELETE FROM shouts WHERE id=?", (message_id,))
        audit(db, user["id"], "history.delete", "shout", message_id, json.dumps({"classId": row["class_id"]}))
    rooms(request).cancel_voice_deadline(message_id)
    unlink_audio_files(db, request.app[AUDIO_ROOT_KEY], (row["audio_path"],))
    return json_response({"deleted": True, "id": message_id})


def iso_time(value: Any) -> str:
    if not isinstance(value, int):
        return ""
    return datetime.fromtimestamp(value / 1000, SHANGHAI).isoformat(timespec="seconds")


def alert_level_label(value: Any) -> str:
    return {"info": "普通", "warning": "重要", "urgent": "紧急"}.get(str(value), "重要")


async def receiver_update(request: web.Request) -> web.Response:
    device = authenticate_device(request)
    if not device:
        return json_response({"error": "教室身份验证失败。"}, 401)
    current_version = parse_release_version(request.query.get("currentVersion", ""))
    if current_version is None:
        return json_response({"error": "当前版本号格式不正确。"}, 400)
    release = await request.app[RECEIVER_UPDATES_KEY].load_executable()
    if release is None:
        return json_response({"available": False})
    manifest, _ = release
    available = parse_release_version(manifest["version"]) > current_version
    if not available:
        return json_response({"available": False, "version": manifest["version"]})
    return json_response({
        "available": True,
        **manifest,
        "downloadUrl": f"/api/receiver/update/download?deviceId={device['id']}",
    })


async def receiver_update_download(request: web.Request) -> web.StreamResponse:
    if not authenticate_device(request):
        return json_response({"error": "教室身份验证失败。"}, 401)
    release = await request.app[RECEIVER_UPDATES_KEY].load_executable()
    if release is None:
        return json_response({"error": "服务器暂未发布教室端更新。"}, 404)
    manifest, executable_path = release
    filename = RECEIVER_EXECUTABLE_NAME if executable_path.name == manifest["sha256"] else executable_path.name
    return PayloadResponse(
        executable_path,
        headers={
            "Content-Type": "application/octet-stream",
            "Content-Disposition": f'attachment; filename="{filename}"',
            "Cache-Control": "no-store",
        },
    )


async def device_socket(request: web.Request) -> web.StreamResponse:
    device = authenticate_device(request)
    if not device:
        return web.Response(text="Unauthorized", status=401)
    timestamp = now_ms()
    store(request).run("UPDATE devices SET last_seen_at=?, updated_at=? WHERE id=?", (timestamp, timestamp, device["id"]))
    return await rooms(request).connect(request, device)


COMPRESSIBLE_ASSETS = {'.css', '.html', '.js', '.json', '.svg', '.txt'}
FILE_PRECONDITIONS = ('If-Match', 'If-None-Match', 'If-Modified-Since', 'If-Unmodified-Since')


def compress_static(request, response):
    response.headers['Vary'] = 'Accept-Encoding'
    if 'Range' in request.headers:
        return response
    # A FileResponse decides whether it has a body only during prepare().
    # Its streaming gzip writer would emit an empty gzip member even for HEAD or 304.
    if isinstance(response, web.FileResponse) and (
            request.method == 'HEAD' or any(name in request.headers for name in FILE_PRECONDITIONS)):
        return response
    for item in request.headers.get('Accept-Encoding', '').lower().split(','):
        coding, _, parameters = item.strip().partition(';')
        if coding.strip() != 'gzip':
            continue
        try:
            quality = float(parameters.strip().removeprefix('q=')) if parameters else 1
        except ValueError:
            break
        if 0 < quality <= 1:
            response.enable_compression(force=ContentCoding.gzip)
        break
    return response


async def prepare_static_etag(request, response):
    if isinstance(response, web.FileResponse) and response.compression and (tag := response.etag):
        # Dynamically encoded bytes share only a weak validator with the identity representation.
        response.etag = ETag(tag.value, is_weak=True)
        response.headers.pop('Accept-Ranges', None)


async def static_file(request: web.Request) -> web.Response:
    relative = request.match_info.get("path", "") or "index.html"
    if relative in {"reading", "reading/"}:
        relative = "reading/index.html"
    if relative in {"ideas", "homework/classroom"}:
        raise web.HTTPFound(location=request.rel_url.with_path("/" + relative + "/").with_query(request.rel_url.query))
    if relative == "ideas/":
        relative = "ideas/index.html"
    if relative.rstrip("/") == "student":
        raise web.HTTPFound(location=request.rel_url.with_path("/card-quiz/student.html").with_query(request.rel_url.query))
    if relative == "homework/classroom/":
        relative = "homework/classroom/index.html"
    if relative.rstrip("/") == "card-quiz":
        relative = "card-quiz/index.html"
        raise web.HTTPFound(location=request.rel_url.with_path("/" + relative).with_query(request.rel_url.query))
    elif relative.rstrip("/") in {"card-quiz/phone", "card-quiz/classroom"}:
        relative = relative.rstrip("/") + ".html"
        raise web.HTTPFound(location=request.rel_url.with_path("/" + relative).with_query(request.rel_url.query))
    if relative == "favicon.svg":
        target = WEB_ROOT / "favicon.svg"
    elif relative == "index.html":
        target = WEB_ROOT / "index.html"
    else:
        target = (WEB_ROOT / relative).resolve()
        if WEB_ROOT.resolve() not in target.parents or not target.is_file():
            return web.Response(text="Not found", status=404)
    if not target.is_file():
        return web.Response(text="Not found", status=404)
    nonce = random_token(18)
    content_type = mimetypes.guess_type(target.name)[0] or "application/octet-stream"
    if target.suffix.lower() == ".html":
        body = target.read_text(encoding="utf-8").replace("__CSP_NONCE__", nonce).encode("utf-8")
        content_type = "text/html"
    else:
        headers = {**SECURITY_HEADERS, "Content-Type": content_type}
        if relative.startswith("reading/assets/v2.2.4/"):
            # Only versioned, public activity resources can be reused offline/in later sessions.
            headers["Cache-Control"] = "public, max-age=86400"
        else:
            headers["Cache-Control"] = "public, max-age=3600" if request.query.get('v') else "public, no-cache"
        resource = web.FileResponse(target, headers=headers)
        return compress_static(request, resource) if target.suffix.lower() in COMPRESSIBLE_ASSETS else resource
    response = web.Response(body=body, content_type=content_type, zlib_executor_size=65536)
    response.headers.update(SECURITY_HEADERS)
    origin = web_voice_origin(request) if relative == 'index.html' else None
    worklet = f' {origin}/banban-pcm-worklet.js' if origin else ''
    response.headers["Content-Security-Policy"] = (
        f"default-src 'self'; script-src 'nonce-{nonce}'{worklet}; style-src 'nonce-{nonce}'; img-src 'self' data: blob:; "
        "media-src 'self' blob:; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'"
    )
    if relative == "ideas/index.html":
        response.headers["Content-Security-Policy"] = (
            f"default-src 'self'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; "
            "img-src 'self' data: blob:; font-src 'self'; media-src 'self' blob:; connect-src 'self'; "
            "frame-src 'none'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'"
        )
    if relative == "reading/index.html":
        response.headers["Content-Security-Policy"] = (
            f"default-src 'self'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; "
            "img-src 'self' data:; font-src 'self' data:; media-src 'self' blob:; connect-src 'self'; "
            "frame-src 'self' blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'self'; form-action 'self'"
        )
        response.headers["X-Frame-Options"] = "SAMEORIGIN"
    if relative.startswith("card-quiz/"):
        response.headers["Content-Security-Policy"] = (
            f"default-src 'self'; script-src 'self' 'nonce-{nonce}'; style-src 'self' 'nonce-{nonce}'; "
            "img-src 'self' data: blob:; font-src 'self'; media-src 'self' blob:; connect-src 'self'; "
            "worker-src 'self' blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'self'; form-action 'self'"
        )
        response.headers["X-Frame-Options"] = "SAMEORIGIN"
    return compress_static(request, response)


@web.middleware
async def error_and_security_middleware(request: web.Request, handler):
    if request.app.get(UPGRADE_PROBE_KEY) and (
            request.method not in {'GET', 'HEAD'} or request.match_info.handler not in {bootstrap_status, static_file}):
        return json_response({"error": "学校服务正在验证升级。"}, 503)
    try:
        response = await handler(request)
    except web.HTTPException as error:
        response = error
    except Exception:
        request.app[LOGGER_KEY].exception("Unhandled request error")
        response = json_response({"error": "服务器处理请求时发生错误。"}, 500)
    if request.path.startswith("/api/"):
        response.headers.update(SECURITY_HEADERS)
        if isinstance(response, CardQuizImageResponse):
            response.headers["Cache-Control"] = "private, no-cache"
    return response


def cleanup_records(db: Store, timestamp: int) -> None:
    with db.transaction():
        db.run("DELETE FROM sessions WHERE expires_at<=?", (timestamp,))
        db.run("DELETE FROM student_sessions WHERE expires_at<=?", (timestamp,))
        db.run("DELETE FROM enrollment_codes WHERE expires_at<=?", (timestamp,))
        db.run("DELETE FROM enrollment_receipts WHERE expires_at<=?", (timestamp,))
        db.run("DELETE FROM shout_operations WHERE created_at<=?", (timestamp - 86_400_000,))
        db.run("DELETE FROM login_failures WHERE window_started_at<?", (timestamp - 86_400_000,))
        db.run("DELETE FROM login_scope_failures WHERE window_started_at<?", (timestamp - 86_400_000,))
        db.run(
            "UPDATE shouts SET status='failed', status_detail='教室端在有效期内未确认' WHERE status IN ('sent', 'received') AND expires_at<=?",
            (timestamp,),
        )
        for row in db.all("""SELECT DISTINCT s.id FROM shouts s JOIN shout_targets t ON s.id=t.message_id
                            WHERE s.content_type='audio' AND s.status!='offline' AND s.expires_at<=?
                            AND t.terminal IS NULL""", (timestamp,)):
            summarize_voice(db, row['id'], expired=True)
        db.run(
            """UPDATE shouts SET audio_path=NULL WHERE content_type='audio' AND audio_path IS NOT NULL
               AND (status='offline' OR expires_at<=? OR created_at<=? OR
                    (status IN ('failed','displayed') AND NOT EXISTS
                     (SELECT 1 FROM shout_targets t WHERE t.message_id=shouts.id AND t.terminal IS NULL)))""",
            (timestamp, timestamp - AUDIO_TTL_MS),
        )
        if HISTORY_DAYS >= 30:
            db.run("DELETE FROM shouts WHERE created_at<?", (timestamp - HISTORY_DAYS * 86_400_000,))
        db.run(
            f"""UPDATE classroom_voice_messages AS m SET audio_path=NULL
               WHERE m.audio_path IS NOT NULL AND (
                   m.expires_at<=? OR NOT EXISTS (
                       SELECT 1 FROM users u
                       WHERE u.enabled=1 AND u.deleted_at IS NULL AND (u.role IN ('principal','superadmin')
                         OR (u.role='director' AND {director_scope_sql('m.class_id')})
                         OR (u.role='grade_leader' AND EXISTS (SELECT 1 FROM classes c JOIN user_grades ug ON ug.grade=managed_class_grade(c.name,c.grade) WHERE c.id=m.class_id AND ug.user_id=u.id))
                         OR (u.role='teacher' AND EXISTS (
                           SELECT 1 FROM teacher_classes tc WHERE tc.user_id=u.id AND tc.class_id=m.class_id)))
                         AND NOT EXISTS (
                             SELECT 1 FROM classroom_voice_receipts r
                             WHERE r.message_id=m.id AND r.user_id=u.id
                         )
                   )
               )""",
            (timestamp,),
        )
        db.run("DELETE FROM classroom_voice_messages WHERE expires_at<=? AND audio_path IS NULL", (timestamp,))


def sweep_audio_files(db: Store, root: Path) -> None:
    # Uploads write and register audio without yielding to this sweep.
    paths = []
    try:
        if not plain_media_path(root, directory=True):
            return
        paths.extend(path.name for path in root.iterdir())
        classroom = root / "classroom"
        if plain_media_path(classroom, directory=True):
            paths.extend("classroom/" + path.name for path in classroom.iterdir())
    except FileNotFoundError:
        pass
    unlink_audio_files(db, root, paths)


async def cleanup(app: web.Application) -> None:
    db, timestamp = app[STORE_KEY], now_ms()
    jobs = [
        ("records", lambda: cleanup_records(db, timestamp)),
        ("voice deadlines", app[ROOMS_KEY].prune_voice_deadlines),
        ("audio files", lambda: sweep_audio_files(db, app[AUDIO_ROOT_KEY])),
        ("student ideas", app[IDEAS_KEY].prune_orphans),
        ("client diagnostics", lambda: cleanup_client_diagnostics(db, timestamp)),
    ]
    if history := app.get(BANBAN_HISTORY_KEY):
        jobs.append(("Banban history", history.cleanup_due))
    for name, run in jobs:
        try:
            run()
        except Exception:
            app[LOGGER_KEY].exception("Periodic cleanup failed: %s", name)


async def run_cleanup(app: web.Application) -> None:
    try:
        await cleanup(app)
    except Exception:
        app[LOGGER_KEY].exception("Could not run periodic cleanup")


async def cleanup_loop(app: web.Application) -> None:
    while True:
        await asyncio.sleep(3600)
        await run_cleanup(app)


async def on_startup(app: web.Application) -> None:
    if app[UPGRADE_PROBE_KEY]:
        return
    await run_cleanup(app)
    for row in app[STORE_KEY].all("""SELECT id,class_id,expires_at FROM shouts
            WHERE content_type='audio' AND audio_path IS NOT NULL AND status!='offline'"""):
        app[ROOMS_KEY].schedule_voice_deadline(row['id'], row['class_id'], row['expires_at'])
    app[CLEANUP_TASK_KEY] = asyncio.create_task(cleanup_loop(app))


async def on_cleanup(app: web.Application) -> None:
    room = app[ROOMS_KEY]
    for deadline in room.voice_deadlines.values():
        deadline.cancel()
    room.voice_deadlines.clear()
    task = app.get(CLEANUP_TASK_KEY)
    if task:
        task.cancel()
        with suppress(asyncio.CancelledError):
            await task
    app[STORE_KEY].close()


async def close_device_sockets(app: web.Application) -> None:
    for class_sockets in list(app[ROOMS_KEY].sockets.values()):
        for socket in list(class_sockets):
            await socket.close(code=1001, message=b"Server shutdown")


def create_app(database_path: Path | None = None, receiver_release_root: Path | None = None, desktop_release_root: Path | None = None) -> web.Application:
    web_voice = WebVoiceRecognition(sys.modules[__name__])

    def build(path, code, platform):
        return _create_school_app(path, receiver_release_root, desktop_release_root, code, platform, build, web_voice)

    return build(database_path or DATABASE_PATH, DEFAULT_SCHOOL, None)


def _create_school_app(resolved_database, receiver_release_root, desktop_release_root, code, platform, build, web_voice):
    audio_root = resolved_database.parent / "audio"
    app = web.Application(middlewares=[error_and_security_middleware], client_max_size=9 * 1024 * 1024)
    app.on_response_prepare.append(prepare_static_etag)
    app[UPGRADE_PROBE_KEY] = os.environ.get('ICECLASS_UPGRADE_PROBE') == '1'
    app[STORE_KEY] = Store(resolved_database, code)
    app[AUDIO_ROOT_KEY] = audio_root
    app[ROOMS_KEY] = Rooms(app[STORE_KEY], audio_root)
    app[LOGGER_KEY] = logging.getLogger("iceclass")
    receiver_root = receiver_release_root or RECEIVER_RELEASE_ROOT
    app[PLATFORM_KEY] = platform or SchoolPlatform(app, resolved_database, sys.modules[__name__], build)
    install_desktop_updates(app, desktop_release_root or ROOT / 'desktop_release', reply=json_response, parse_version=parse_release_version)

    app.router.add_get("/api/bootstrap", bootstrap_status)
    app.router.add_post("/api/bootstrap", bootstrap)
    app.router.add_post("/api/auth/login", login)
    app.router.add_get("/api/session", session)
    app.router.add_post("/api/auth/logout", logout)
    app.router.add_put("/api/auth/password", change_password)
    app.router.add_get("/api/quiet-hours", get_quiet_hours)
    app.router.add_put("/api/quiet-hours", update_quiet_hours)
    app.router.add_post("/api/device/enroll", enroll_device)
    app.router.add_get("/api/receiver/update", receiver_update)
    app.router.add_get("/api/receiver/update/download", receiver_update_download)
    app[RECEIVER_UPDATES_KEY] = install_update_payloads(
        app, receiver_root, executable=RECEIVER_EXECUTABLE_NAME, prefix="/api/receiver/update",
        reply=json_response, parse_version=parse_release_version, authenticate=authenticate_device,
        legacy_aliases=("ICeCreamShouter.exe", "CloudRemoteShouter.exe"),
    )
    install_desktop_update_activity(app, sys.modules[__name__])
    install_client_downloads(app, receiver_root.parent / 'client-downloads', json_response)
    app.router.add_get("/api/classes", list_classes)
    app.router.add_post("/api/classes", create_class)
    app.router.add_post("/api/classes/batch", batch_create_classes)
    app.router.add_patch("/api/classes/{class_id}", update_class)
    app.router.add_get("/api/classes/{class_id}/status", class_status)
    app.router.add_post("/api/classes/{class_id}/enrollment-code", enrollment_code)
    app.router.add_get("/api/teachers", list_teachers)
    app.router.add_post("/api/teachers", create_teacher)
    app.router.add_patch("/api/teachers/{teacher_id}", update_teacher)
    app.router.add_put("/api/teachers/{teacher_id}/password", reset_teacher_password)
    app.router.add_put("/api/teachers/{teacher_id}/classes", set_teacher_classes)
    app.router.add_get("/api/devices", list_devices)
    app.router.add_patch("/api/devices/{device_id}", update_device)
    app.router.add_post("/api/shouts", send_shout)
    app.router.add_get("/api/shouts/{message_id}/audio", shout_audio)
    app.router.add_post("/api/classroom-voice", upload_classroom_voice)
    app.router.add_get("/api/classroom-voice", list_classroom_voice)
    app.router.add_get("/api/classroom-voice/{message_id}/audio", classroom_voice_audio)
    app.router.add_post("/api/classroom-voice/{message_id}/played", classroom_voice_played)
    app.router.add_delete("/api/classroom-voice/{message_id}", delete_classroom_voice)
    app.router.add_get("/api/history", list_history)
    app.router.add_get("/api/history/export", export_history)
    app.router.add_delete("/api/history/{message_id}", delete_history)
    app.router.add_get("/ws/device", device_socket)
    app.router.add_get(VOICE_SOCKET_PATH, web_voice.listen, allow_head=False)
    install_reading(app, app[STORE_KEY], app[ROOMS_KEY], user=require_user, admin=require_admin,
                    authenticate=authenticate_device, bound_device=bound_device, access=can_access_class, reply=json_response,
                    clock=lambda: now_ms(), digest=sha256, audit=audit, class_sort=class_sort_key)
    install_management(app, sys.modules[__name__])
    install_island(app, sys.modules[__name__])
    banban = install_banban(app, sys.modules[__name__])
    install_math_reviews(app, banban)
    install_self_study(app, sys.modules[__name__], banban.connections)
    install_feedback(app, sys.modules[__name__])
    install_client_diagnostics(app, sys.modules[__name__])
    install_ideas(app, sys.modules[__name__])
    install_homework(app, sys.modules[__name__])
    card_quiz = install_card_quiz(app, sys.modules[__name__], banban)
    install_student_accounts(app, sys.modules[__name__], card_quiz, banban)
    install_acknowledgements(app, sys.modules[__name__])
    app[PLATFORM_KEY].register_routes(app)
    if platform is None:
        app.on_startup.append(web_voice.start)
        app.on_shutdown.append(web_voice.shutdown)
        app[PLATFORM_KEY].install()
        install_videobooth_connect(app)
    app.router.add_get("/{path:.*}", static_file)
    app.on_startup.append(on_startup)
    app.on_shutdown.append(close_device_sockets)
    app.on_cleanup.append(on_cleanup)
    return app


if __name__ == "__main__":
    web.run_app(create_app(), host=HOST, port=PORT, print=lambda value: print(value, flush=True))
