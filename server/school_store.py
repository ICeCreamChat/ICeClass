"""Per-school SQLite store and ordered, transactional schema migrations."""
from __future__ import annotations

import logging
import re
import secrets
import sqlite3
import time
from contextlib import contextmanager
from pathlib import Path
from typing import Any

from permissions import class_grade, managed_class_grade, migrate_user_grades
from schools import DEFAULT_SCHOOL


SCHEMA_PATH = Path(__file__).resolve().parent.parent / "cloud" / "migrations" / "0001_initial.sql"
CORE_SCHEMA_VERSION = 7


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
        migrated_at = int(time.time() * 1000)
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
        token = secrets.token_urlsafe(32)
        return token if self.school_code == DEFAULT_SCHOOL else f"{self.school_code}.{token}"
