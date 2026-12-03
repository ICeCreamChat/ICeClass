"""School migration tests use isolated SQLite files and the production app factory."""
import os
import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

from aiohttp import web

import app as service
import student_accounts
from database_backup import copy_database, verify_upgrade
from schools import SCHEMA as PLATFORM_SCHEMA


MODULE_TABLES = {
    'reading_settings', 'reading_rule_history', 'school_enrollment', 'island_visibility',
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
        self.assertEqual(db.db.execute('PRAGMA user_version').fetchone()[0], 2)
        self.assertEqual(db.db.execute('PRAGMA foreign_keys').fetchone()[0], 1)
        self.assertEqual(db.all('PRAGMA foreign_key_check'), [])
        self.assertEqual(db.db.execute('PRAGMA integrity_check(1)').fetchone()[0], 'ok')
        tables = {row['name'] for row in db.all("SELECT name FROM sqlite_master WHERE type='table'")}
        self.assertFalse(MODULE_TABLES - tables)
        self.assertEqual('schools' in tables, platform)

    def legacy_db(self, path, version):
        path.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(path, isolation_level=None)) as db:
            if version == 0:
                db.executescript(service.SCHEMA_PATH.read_text(encoding='utf-8'))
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
            db.run("INSERT INTO schools VALUES('child','Fixture Child',1)")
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
