"""School migration tests use isolated SQLite files and the production app factory."""
import json
import os
import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from aiohttp import web

import app as service
import school_store
import student_accounts
from banban_quota import BanbanQuota
from database_backup import copy_database, verify_upgrade
from schools import SCHEMA as PLATFORM_SCHEMA


MODULE_TABLES = {
    'reading_settings', 'reading_rule_history', 'school_enrollment', 'island_visibility', 'quiet_schedule',
    'banban_meta', 'banban_connections', 'banban_quota_policy', 'banban_history_policy',
    'banban_operations', 'self_study_events', 'client_diagnostics', 'ideas', 'homework_records',
    'card_quiz_images', 'card_quiz_recognition_requests', 'student_accounts',
    'student_report_demo_access', 'student_lesson_analyses', 'about_acknowledgements',
}


class SchoolSchemaTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        tree = tempfile.TemporaryDirectory()
        self.addCleanup(tree.cleanup)
        self.root = Path(tree.name)
        env = patch.dict(os.environ, {'ICECLASS_UPGRADE_PROBE': '0', 'ICECLASS_BANBAN_WEB_ASR_DIR': ''})
        env.start()
        self.addCleanup(env.stop)

    def check_schema(self, db, *, platform):
        self.assertEqual(db.db.execute('PRAGMA user_version').fetchone()[0], 7)
        self.assertEqual(db.db.execute('PRAGMA foreign_keys').fetchone()[0], 1)
        self.assertEqual(db.all('PRAGMA foreign_key_check'), [])
        self.assertEqual(db.db.execute('PRAGMA integrity_check(1)').fetchone()[0], 'ok')
        tables = {row['name'] for row in db.all("SELECT name FROM sqlite_master WHERE type='table'")}
        self.assertFalse(MODULE_TABLES - tables)
        self.assertEqual('schools' in tables, platform)
        for index, table, column in (
            ('idx_teacher_classes_class', 'teacher_classes', 'class_id'),
            ('idx_banban_quota_usage_month', 'banban_quota_usage', 'month'),
        ):
            self.assertIn(index, {row['name'] for row in db.all(f'PRAGMA index_list({table})')})
            self.assertEqual([row['name'] for row in db.all(f'PRAGMA index_info({index})')], [column])

    def legacy_db(self, path, version):
        path.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(path, isolation_level=None)) as db:
            if version == 0:
                db.executescript(school_store.SCHEMA_PATH.read_text(encoding='utf-8'))
            else:
                # Finish just the registered core upgrade to reproduce installations with no module DDL.
                core = service.Store.__new__(service.Store)
                core.db = db
                db.row_factory = sqlite3.Row
                with core.transaction():
                    core._upgrade_legacy_schema()
                    db.execute('PRAGMA user_version=1')
            self.seed(db)

    @staticmethod
    def seed(db):
        db.execute('''INSERT INTO users(id,username,display_name,role,password_hash,created_at,updated_at)
            VALUES('admin','ICe','Fixture','superadmin','!',1,1)''')
        db.execute("INSERT INTO classes(id,name,created_at,updated_at) VALUES('class','Fixture Class',1,1)")

    @staticmethod
    def snapshot(path):
        with closing(sqlite3.connect(path)) as db:
            return db.execute('PRAGMA user_version').fetchone()[0], list(db.iterdump())

    def test_v5_existing_device_and_dual_assignments_survive_upgrade_and_reopen(self):
        for code in (service.DEFAULT_SCHOOL, 'school2'):
            path = self.root / f'{code}.db'
            with patch.object(school_store, 'CORE_SCHEMA_VERSION', 5), closing(service.Store(path, code)) as db:
                self.seed(db.db)
                db.run("INSERT INTO classes(id,name,created_at,updated_at) VALUES('other','Other',1,1)")
                db.run("""INSERT INTO users(id,username,display_name,role,password_hash,created_at,updated_at)
                          VALUES('teacher','teacher','Teacher','teacher','!',1,1)""")
                db.run("INSERT INTO teacher_classes VALUES('teacher','class')")
                db.run("INSERT INTO teaching_classes VALUES('teacher','other')")
                db.run("""INSERT INTO devices(id,class_id,name,token_hash,created_at,updated_at)
                          VALUES('screen','class','Board','fixture',1,1)""")
                self.assertNotIn('binding_version', db.one("SELECT * FROM devices"))
            for version in (0, 1):
                with closing(service.Store(path, code)) as db:
                    self.check_schema(db, platform=code == service.DEFAULT_SCHOOL)
                    self.assertEqual(db.one("SELECT class_id,token_hash,binding_version FROM devices WHERE id='screen'"),
                                     {'class_id': 'class', 'token_hash': 'fixture', 'binding_version': version})
                    for table, cid in (('teacher_classes', 'class'), ('teaching_classes', 'other')):
                        self.assertEqual(db.all(f"SELECT class_id FROM {table} WHERE user_id='teacher'"), [{'class_id': cid}])
                    if version == 0:
                        db.run("UPDATE devices SET binding_version=1 WHERE id='screen'")

    async def test_v6_existing_lessons_stay_visible_in_main_and_child_school(self):
        for code in (service.DEFAULT_SCHOOL, 'school2'):
            path = self.root / f'{code}.db'
            with patch.object(school_store, 'CORE_SCHEMA_VERSION', 6), closing(service.Store(path, code)) as db:
                self.seed(db.db)
                db.run("""INSERT INTO devices(id,class_id,name,token_hash,created_at,updated_at)
                    VALUES('board','class','Fixture','hash',1,1)""")
                db.run("""INSERT INTO card_quiz_sessions(id,class_id,device_id,subject_id,started_at,seq,revision,raw_value,value,updated_at)
                    VALUES('lesson','class','board','math',1,0,2,'{}','{}',1)""")
                self.assertNotIn('deleted_at', db.one('SELECT * FROM card_quiz_sessions'))
            backup = self.root / 'backup'
            copy_database(path, backup / path.name)
            for _ in range(2):
                with closing(service.Store(path, code)) as db:
                    self.check_schema(db, platform=code == service.DEFAULT_SCHOOL)
                    self.assertEqual(db.one('SELECT id,revision,deleted_at FROM card_quiz_sessions'),
                                     {'id': 'lesson', 'revision': 2, 'deleted_at': None})
            with patch('builtins.print'):
                verify_upgrade(path, backup)

    async def test_v4_school_settings_are_preserved_and_get_independent_revisions(self):
        for code in (service.DEFAULT_SCHOOL, 'school2'):
            path = self.root / f'{code}.db'
            with patch.object(school_store, 'CORE_SCHEMA_VERSION', 4), closing(service.Store(path, code)) as db:
                previous = json.loads(db.one('SELECT value FROM reading_settings WHERE id=1')['value'])
                previous['threshold'] = 35
                db.run('UPDATE reading_settings SET value=? WHERE id=1', (json.dumps(previous),))
                db.run("INSERT INTO quiet_periods VALUES('p1','上课','1',480,520,0,1,1)")
            for _ in range(2):
                with closing(service.Store(path, code)) as db:
                    self.check_schema(db, platform=code == service.DEFAULT_SCHOOL)
                    self.assertEqual(service.quiet_schedule_revision(db), 0)
                    self.assertEqual(service.quiet_period_rows(db)[0]['id'], 'p1')
                    reading = db.one('SELECT value,revision FROM reading_settings WHERE id=1')
                    self.assertEqual(reading['revision'], 0)
                    self.assertEqual(json.loads(reading['value']), previous)

    async def test_v3_upgrade_backfills_history_columns_and_image_references(self):
        path = self.root / 'v3.db'
        with patch.object(school_store, 'CORE_SCHEMA_VERSION', 3), closing(service.Store(path)) as db:
            self.seed(db.db)
            db.run("""INSERT INTO devices(id,class_id,name,token_hash,created_at,updated_at)
                VALUES('board','class','Fixture','hash',1,1)""")
            db.run("""INSERT INTO card_quiz_images VALUES('old-image','admin','image/png',X'0102',1)""")
            scanned = json.dumps({'attendanceMode': 'scanned', 'roster': [{'id': 'card-1'}],
                                  'questions': [{'imageId': 'old-image'}, {'imageId': None}]})
            assigned = json.dumps({'roster': [{'id': 's1'}, {'id': 's2'}], 'questions': []})
            for identifier, value in (('scanned', scanned), ('assigned', assigned)):
                db.run("""INSERT INTO card_quiz_sessions(id,class_id,device_id,subject_id,started_at,seq,revision,raw_value,value,updated_at)
                    VALUES(?,'class','board','math',1,0,2,?,?,1)""", (identifier, value, value))
            db.run("INSERT INTO card_quiz_events VALUES('scanned',1,'event-1','{}')")
            db.run("INSERT INTO card_quiz_batches VALUES('scanned',1,'fingerprint')")

        backup = self.root / 'backup'
        copy_database(path, backup / path.name)
        for _ in range(2):
            with closing(service.Store(path)) as db:
                self.assertEqual(db.db.execute('PRAGMA user_version').fetchone()[0], 7)
                self.assertEqual(db.all('PRAGMA foreign_key_check'), [])
                self.assertEqual(db.all('''SELECT id,attendance_mode,question_count,student_count,public_state,value
                    FROM card_quiz_sessions ORDER BY id'''), [
                    dict(id='assigned', attendance_mode='roster', question_count=0, student_count=2, public_state=None, value=assigned),
                    dict(id='scanned', attendance_mode='scanned', question_count=2, student_count=1, public_state=None, value=scanned)])
                self.assertEqual(db.all('SELECT * FROM card_quiz_image_refs'), [
                    dict(image_id='old-image', kind='session', ref_id='scanned', class_id='class')])
                self.assertEqual(db.one('SELECT value FROM card_quiz_events'), {'value': '{}'})
                self.assertEqual(db.one('SELECT fingerprint FROM card_quiz_batches'), {'fingerprint': 'fingerprint'})
                for table, index, columns, partial in (
                    ('card_quiz_sessions', 'idx_card_quiz_session_device', ['device_id', 'id'], 0),
                    ('card_quiz_commands', 'idx_card_quiz_commands_pending', ['pair_id', 'created_at'], 1),
                    ('card_quiz_pairs', 'idx_card_quiz_pairs_device_active', ['device_id'], 1),
                    ('card_quiz_decks', 'idx_card_quiz_decks_owner', ['owner_id'], 0),
                    ('audit_events', 'idx_audit_target_time', ['target_type', 'target_id', 'created_at'], 0),
                ):
                    added = next(row for row in db.all(f'PRAGMA index_list({table})') if row['name'] == index)
                    self.assertEqual(added['partial'], partial)
                    self.assertEqual([row['name'] for row in db.all(f'PRAGMA index_info({index})')], columns)
            with patch('builtins.print'):
                verify_upgrade(path, backup)

    async def test_fresh_main_new_child_and_restart_without_ddl(self):
        path = self.root / 'test.db'
        app = service.create_app(path)
        platform = app[service.PLATFORM_KEY]
        db = app[service.STORE_KEY]
        self.seed(db.db)
        runner = web.AppRunner(app)
        await runner.setup()
        try:
            platform.runners['child'] = await platform.open_school('child')
            db.run("INSERT INTO schools(code,name,created_at) VALUES('child','Fixture Child',1)")
            self.check_schema(db, platform=True)
            self.check_schema(platform.runners['child'].app[service.STORE_KEY], platform=False)
            db.run('''INSERT INTO banban_operations(id,actor_id,kind,title,args,target,status,created_at,updated_at,
                expires_at,request_key,fingerprint) VALUES('running','admin','test','Fixture','{}','{}','running',1,1,2,'key','digest')''')
        finally:
            await runner.cleanup()

        connect = sqlite3.connect
        trace = []

        def traced_connect(*args, **kwargs):
            db = connect(*args, **kwargs)
            db.set_trace_callback(trace.append)
            return db

        with patch.object(service.sqlite3, 'connect', side_effect=traced_connect):
            restarted = service.create_app(path)
            runner = web.AppRunner(restarted)
            await runner.setup()
            try:
                db = restarted[service.STORE_KEY]
                self.assertEqual(db.one("SELECT status FROM banban_operations WHERE id='running'"), {'status': 'unconfirmed'})
                self.assertIn('child', restarted[service.PLATFORM_KEY].runners)
            finally:
                await runner.cleanup()
        ddl = ('CREATE ', 'ALTER ', 'DROP ', 'PRAGMA USER_VERSION=', 'PRAGMA INTEGRITY_CHECK')
        self.assertFalse([sql for sql in trace if sql.lstrip().upper().startswith(ddl)])

    async def test_v0_and_core_only_v1_upgrade_main_and_registered_child_and_pass_backup_check(self):
        for version in (0, 1):
            with self.subTest(version=version):
                path = self.root / str(version) / 'test.db'
                child = path.parent / 'test.db.schools' / 'school-child' / 'iceclass.db'
                self.legacy_db(path, version)
                self.legacy_db(child, version)
                with closing(sqlite3.connect(path, isolation_level=None)) as db:
                    db.executescript(PLATFORM_SCHEMA)
                    db.executemany('INSERT INTO schools VALUES(?,?,1)',
                                   [(service.DEFAULT_SCHOOL, 'Fixture Main'), ('child', 'Fixture Child')])
                    db.execute("ALTER TABLE users ADD COLUMN local_note TEXT DEFAULT 'retained'")
                    db.execute('CREATE VIEW local_accounts AS SELECT id,local_note FROM users')
                backup = path.parent / 'backup'
                copy_database(path, backup / path.name)
                copy_database(child, backup / child.relative_to(path.parent))
                with patch.dict(os.environ, {'ICECLASS_UPGRADE_PROBE': '1'}):
                    app = service.create_app(path)
                    runner = web.AppRunner(app)
                    await runner.setup()
                    try:
                        main_db = app[service.STORE_KEY]
                        child_db = app[service.PLATFORM_KEY].runners['child'].app[service.STORE_KEY]
                        self.check_schema(main_db, platform=True)
                        self.check_schema(child_db, platform=False)
                        self.assertEqual(main_db.one('SELECT * FROM local_accounts'), {'id': 'admin', 'local_note': 'retained'})
                        for db in (main_db, child_db):
                            self.assertEqual(db.one("SELECT name FROM classes WHERE id='class'"), {'name': 'Fixture Class'})
                    finally:
                        await runner.cleanup()
                with patch('builtins.print'):
                    verify_upgrade(path, backup)

    async def test_v2_main_and_registered_child_keep_assignments_and_quota_data(self):
        path = self.root / 'test.db'
        child = self.root / 'test.db.schools' / 'school-child' / 'iceclass.db'
        month = '2026-11'
        usernames = ('unlimited', 'blocked', 'default')
        tables = ('teacher_classes', 'banban_quota_policy', 'banban_quota_overrides', 'banban_quota_usage')

        def rows(db):
            return {table: db.all(f'SELECT * FROM {table} ORDER BY 1,2') for table in tables}

        old_rows = {}
        with patch.object(school_store, 'CORE_SCHEMA_VERSION', 2):
            for filename, code in ((path, service.DEFAULT_SCHOOL), (child, 'child')):
                with closing(service.Store(filename, code)) as db:
                    self.assertEqual(db.db.execute('PRAGMA user_version').fetchone()[0], 2)
                    self.assertIsNone(db.one("SELECT 1 FROM sqlite_master WHERE name IN "
                                             "('idx_teacher_classes_class', 'idx_banban_quota_usage_month')"))
                    self.seed(db.db)
                    if filename == path:
                        db.db.executescript(PLATFORM_SCHEMA)
                        db.db.executemany('INSERT INTO schools VALUES(?,?,1)',
                                          [(code, 'Fixture Main'), ('child', 'Fixture Child')])
                    for username in usernames:
                        db.run('''INSERT INTO users(id,username,display_name,role,password_hash,created_at,updated_at)
                            VALUES(?,?,?,'teacher','!',1,1)''', (username, username, username))
                    db.run("INSERT INTO teacher_classes VALUES('default','class')")
                    db.run('UPDATE banban_quota_policy SET device_limit=3,account_limit=5,revision=9 WHERE id=1')
                    db.run("INSERT INTO banban_quota_overrides VALUES('account','unlimited',NULL),('account','blocked',0)")
                    db.db.executemany("INSERT INTO banban_quota_usage VALUES('account',?,?,2)",
                                      [(username, month) for username in usernames])
                    db.run('UPDATE ideas_digest_state SET next_at=1 WHERE id=1')
                    old_rows[code] = rows(db)

        backup = self.root / 'backup'
        for source in (path, child):
            copy_database(source, backup / source.relative_to(self.root))
        with patch.dict(os.environ, {'ICECLASS_UPGRADE_PROBE': '1'}):
            app = service.create_app(path)
            runner = web.AppRunner(app)
            await runner.setup()
        try:
            main_db = app[service.STORE_KEY]
            child_db = app[service.PLATFORM_KEY].runners['child'].app[service.STORE_KEY]
            for db in (main_db, child_db):
                self.check_schema(db, platform=db is main_db)
                self.assertEqual(rows(db), old_rows[db.school_code])
                quota = BanbanQuota(SimpleNamespace(s=service, db=db))
                with patch.object(quota, 'period', return_value=(month, 0)):
                    for username, limit, remaining, source in (
                        ('unlimited', None, None, 'custom'),
                        ('blocked', 0, 0, 'custom'),
                        ('default', 5, 3, 'default'),
                    ):
                        status = quota.status({'id': username})
                        self.assertEqual((status['used'], status['limit'], status['remaining'], status['source']),
                                         (2, limit, remaining, source))
        finally:
            await runner.cleanup()
        with patch('builtins.print'):
            verify_upgrade(path, backup)

        with patch.object(school_store, 'CORE_SCHEMA_VERSION', 2):
            for filename in (path, child):
                with self.assertRaisesRegex(RuntimeError, '数据库的结构版本为 7'), closing(service.Store(filename)):
                    pass

    def drifted_shouts(self, path, value):
        self.legacy_db(path, 1)
        with closing(sqlite3.connect(path, isolation_level=None)) as db:
            db.executescript('''
                ALTER TABLE shouts DROP COLUMN quiet_override;
                ALTER TABLE shouts ADD COLUMN quiet_override INTEGER DEFAULT 0;
                ALTER TABLE shouts ADD COLUMN "local""note" TEXT NOT NULL DEFAULT 'sample';
                ALTER TABLE shouts ADD COLUMN local_size INTEGER GENERATED ALWAYS AS (length("local""note"));
                ALTER TABLE shouts ADD COLUMN local_sql TEXT
                    DEFAULT ', quiet_override INTEGER NOT NULL DEFAULT 0 CHECK (quiet_override IN (0,1))';
                CREATE INDEX local_note ON shouts("local""note");
                CREATE VIEW local_shouts AS SELECT rowid, id, quiet_override, local_size FROM shouts;
                CREATE TABLE local_shout_refs(id TEXT REFERENCES shouts(id), changed INTEGER);
                CREATE TRIGGER local_shout_update AFTER UPDATE ON shouts BEGIN
                    UPDATE local_shout_refs SET changed=1 WHERE id=NEW.id;
                END;
                INSERT INTO local_shout_refs VALUES('fixture',0);
            ''')
            db.execute('''INSERT INTO shouts(rowid,id,class_id,sender_id,sender_name,text,status,created_at,expires_at,quiet_override)
                VALUES(71,'fixture','class','admin','Fixture','Fixture','sent',1,2,?)''', (value,))

    def test_quiet_override_keeps_values_rowids_and_custom_schema(self):
        path = self.root / 'drifted.db'
        self.drifted_shouts(path, 1)
        with closing(service.Store(path)) as db:
            self.check_schema(db, platform=True)
            self.assertEqual(db.one('SELECT * FROM local_shouts'),
                             {'rowid': 71, 'id': 'fixture', 'quiet_override': 1, 'local_size': 6})
            self.assertIsNotNone(db.one("SELECT 1 FROM sqlite_master WHERE type='index' AND name='local_note'"))
            for bad_value in (None, 2):
                with self.assertRaises(sqlite3.IntegrityError):
                    db.run('UPDATE shouts SET quiet_override=?', (bad_value,))
            db.run('UPDATE shouts SET quiet_override=0')
            self.assertEqual(db.one('SELECT changed FROM local_shout_refs'), {'changed': 1})
            with self.assertRaises(sqlite3.IntegrityError):
                db.run('DELETE FROM shouts')

    def test_invalid_quiet_override_preserves_original_db(self):
        for value in (None, 2):
            with self.subTest(value=value):
                path = self.root / f'drifted-{value}.db'
                self.drifted_shouts(path, value)
                before = self.snapshot(path)
                with self.assertRaisesRegex(sqlite3.IntegrityError, 'quiet_override'), closing(service.Store(path)):
                    pass
                self.assertEqual(self.snapshot(path), before)

    def test_mid_migration_and_integrity_check_failures_roll_back(self):
        migrate = student_accounts.migrate_schema_v2

        def fail_after_module_ddl(db):
            migrate(db)
            raise RuntimeError('fixture module failure')

        def fail_foreign_keys(db):
            migrate(db)
            db.run("INSERT INTO teaching_classes VALUES('missing','class')")

        def fail_integrity_check(db):
            migrate(db)
            db.run('CREATE TABLE fixture_invalid(flag INTEGER CHECK(flag=1))')
            db.run('PRAGMA ignore_check_constraints=ON')
            try:
                db.run('INSERT INTO fixture_invalid VALUES(2)')
            finally:
                db.run('PRAGMA ignore_check_constraints=OFF')

        for version, failure, exception, message in (
            (0, fail_after_module_ddl, RuntimeError, 'fixture module failure'),
            (1, fail_foreign_keys, sqlite3.IntegrityError, '外键检查失败'),
            (1, fail_integrity_check, sqlite3.IntegrityError, '完整性检查失败'),
        ):
            with self.subTest(failure=failure.__name__):
                path = self.root / (failure.__name__ + '.db')
                self.legacy_db(path, version)
                before = self.snapshot(path)
                with patch.object(student_accounts, 'migrate_schema_v2', side_effect=failure):
                    with self.assertRaisesRegex(exception, message), closing(service.Store(path)):
                        pass
                self.assertEqual(self.snapshot(path), before)
                with closing(service.Store(path)) as db:
                    self.check_schema(db, platform=True)

    def test_legacy_banban_extension_stays_intact_if_conversion_cannot_preserve_it(self):
        path = self.root / 'banban-extension.db'
        self.legacy_db(path, 1)
        with closing(sqlite3.connect(path, isolation_level=None)) as db:
            db.executescript('''CREATE TABLE banban_conversations(user_id TEXT PRIMARY KEY REFERENCES users(id),
                access TEXT NOT NULL,messages TEXT NOT NULL,scope TEXT NOT NULL,updated_at INTEGER NOT NULL);
                INSERT INTO banban_conversations VALUES('admin','{}','[]','{}',1);
                CREATE VIEW local_history AS SELECT user_id,messages FROM banban_conversations;''')
        before = self.snapshot(path)
        with self.assertRaisesRegex(RuntimeError, 'banban_conversations.*外部引用'), closing(service.Store(path)):
            pass
        self.assertEqual(self.snapshot(path), before)
