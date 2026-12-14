from datetime import date, timedelta
from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from unittest.mock import patch


HELPER = Path(__file__).resolve().parents[1] / 'server' / 'database_backup.py'
spec = spec_from_file_location('iceclass_backup_helper', HELPER)
backup_helper = module_from_spec(spec)
spec.loader.exec_module(backup_helper)


class DatabaseBackupTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix='iceclass-backup-')
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.database = self.root / 'live' / 'iceclass.db'
        self.backup = self.root / 'backup'
        self.school = self.database.parent / 'iceclass.db.schools' / 'school-maslg' / 'iceclass.db'
        self.init_db(self.database, '原班级')

    @staticmethod
    def init_db(database, name):
        database.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(database)) as connection, connection:
            connection.execute('PRAGMA journal_mode=WAL')
            connection.execute('CREATE TABLE classes (id TEXT PRIMARY KEY, name TEXT NOT NULL, enabled INTEGER)')
            connection.execute('INSERT INTO classes VALUES (?, ?, ?)', ('old-class', name, 0))

    @staticmethod
    def sql(database, query, args=()):
        with closing(sqlite3.connect(database)) as connection, connection:
            return connection.execute(query, args).fetchall()

    def register_school(self):
        self.sql(self.database, 'CREATE TABLE schools (code TEXT PRIMARY KEY, name TEXT, created_at INTEGER)')
        self.sql(self.database, "INSERT INTO schools VALUES ('mas22', '二十二中', 1), ('maslg', '理工学校', 2)")

    def helper(self, command, *options, ok=True):
        result = subprocess.run([sys.executable, str(HELPER), command, str(self.database), str(self.backup), *options],
                                capture_output=True, text=True, timeout=30)
        if ok:
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        else:
            self.assertNotEqual(result.returncode, 0, result.stdout)
        return result

    def test_backup_helper_has_an_lf_shebang(self):
        self.assertEqual(HELPER.read_bytes().split(b'\n', 1)[0], b'#!/usr/bin/env python3')

    def test_legacy_upgrade_may_add_presets_but_must_preserve_old_classes(self):
        self.helper('snapshot')
        self.sql(self.database, 'ALTER TABLE classes ADD COLUMN grade TEXT')
        self.sql(self.database, "INSERT INTO classes VALUES ('preset', '高一（1）班', 1, '高一')")
        self.register_school()
        self.helper('verify')
        self.sql(self.database, "UPDATE classes SET enabled=1 WHERE id='old-class'")
        result = self.helper('verify', ok=False)
        self.assertIn('Existing data changed: iceclass.db (classes)', result.stderr)

    def test_upgrade_checks_all_existing_columns_and_school_business_data(self):
        self.register_school()
        self.init_db(self.school, '汽修一班')
        self.sql(self.school, '''CREATE TABLE homework_records (
            class_id TEXT, day TEXT, value TEXT, PRIMARY KEY(class_id, day))''')
        self.sql(self.school, "INSERT INTO homework_records VALUES ('old-class', '2026-12-02', 'before')")
        self.sql(self.school, 'CREATE TABLE card_quiz_images (id TEXT PRIMARY KEY, data BLOB)')
        self.sql(self.school, "INSERT INTO card_quiz_images VALUES ('image-1', X'AA')")
        self.helper('snapshot')

        self.sql(self.school, "ALTER TABLE homework_records ADD COLUMN revision INTEGER NOT NULL DEFAULT 1")
        self.helper('verify')
        self.sql(self.school, "UPDATE card_quiz_images SET data=X'BB'")
        self.assertIn('(card_quiz_images)', self.helper('verify', ok=False).stderr)
        self.sql(self.school, "UPDATE card_quiz_images SET data=X'AA'")
        self.sql(self.school, 'ALTER TABLE homework_records DROP COLUMN value')
        self.assertIn('Existing schema removed: iceclass.db.schools', self.helper('verify', ok=False).stderr)

    def test_upgrade_preserves_paper_class_number_reservations(self):
        self.register_school()
        self.init_db(self.school, '职普融通2班')
        self.sql(self.school, '''CREATE TABLE student_paper_class_numbers (
            entry_year INTEGER, class_no INTEGER, class_id TEXT, PRIMARY KEY(entry_year,class_no))''')
        self.sql(self.school, "INSERT INTO student_paper_class_numbers VALUES (2026,2,'old-class')")
        self.helper('snapshot')
        self.helper('verify')
        self.sql(self.school, 'UPDATE student_paper_class_numbers SET class_no=3')
        self.assertIn('(student_paper_class_numbers)', self.helper('verify', ok=False).stderr)

    def test_current_number_card_prefix_supports_both_layouts_and_card_lengths(self):
        for login, number, expected in (
            ('26110901', 1, '261109'), ('261109157', 157, '261109'),
            ('022610201', 1, '0226102'), ('0226102157', 157, '0226102'),
            ('022620201', 1, None), ('022610202', 1, None), ('0226102170', 170, None),
        ):
            with self.subTest(login=login, number=number):
                self.assertEqual(backup_helper.current_number_card_prefix(login, number), expected)

    def test_upgrade_preserves_banban_messages_and_quota_policy(self):
        self.register_school()
        self.init_db(self.school, '汽修一班')
        self.sql(self.school, 'CREATE TABLE banban_conversation_messages (id INTEGER PRIMARY KEY, body TEXT)')
        self.sql(self.school, "INSERT INTO banban_conversation_messages VALUES (1, 'existing message')")
        self.sql(self.school, 'CREATE TABLE banban_quota_policy (id INTEGER PRIMARY KEY, device_limit INTEGER)')
        self.sql(self.school, 'INSERT INTO banban_quota_policy VALUES (1, 120)')
        self.helper('snapshot')
        self.helper('verify')
        self.sql(self.school, 'UPDATE banban_quota_policy SET device_limit=NULL')
        self.assertIn('(banban_quota_policy)', self.helper('verify', ok=False).stderr)
        self.sql(self.school, 'UPDATE banban_quota_policy SET device_limit=120')
        self.sql(self.school, 'DELETE FROM banban_conversation_messages')
        self.assertIn('(banban_conversation_messages)', self.helper('verify', ok=False).stderr)

    def test_v4_backfill_accepts_only_references_from_the_archived_sessions(self):
        self.sql(self.database, 'PRAGMA user_version=3')
        self.sql(self.database, "INSERT INTO classes VALUES ('other-class', '另一个班级', 1)")
        self.sql(self.database, 'CREATE TABLE card_quiz_images (id TEXT PRIMARY KEY)')
        self.sql(self.database, "INSERT INTO card_quiz_images VALUES ('lesson-image'),('bank-image')")
        self.sql(self.database, '''CREATE TABLE card_quiz_sessions (
            id TEXT PRIMARY KEY, class_id TEXT, value TEXT)''')
        self.sql(self.database, 'INSERT INTO card_quiz_sessions VALUES (?,?,?),(?,?,?)', (
            'lesson', 'old-class', '{"questions":[{"imageId":"lesson-image"},"bank-image"]}',
            'malformed', 'old-class', 'invalid JSON'))
        self.sql(self.database, '''CREATE TABLE card_quiz_image_refs (
            image_id TEXT NOT NULL REFERENCES card_quiz_images(id), kind TEXT NOT NULL,
            ref_id TEXT NOT NULL, class_id TEXT NOT NULL REFERENCES classes(id),
            PRIMARY KEY(image_id,kind,ref_id))''')
        insert_ref = 'INSERT INTO card_quiz_image_refs VALUES (?,?,?,?)'
        self.sql(self.database, insert_ref, ('bank-image', 'question', 'bank', 'old-class'))
        self.helper('snapshot')

        legitimate = ('lesson-image', 'session', 'lesson', 'old-class')
        self.sql(self.database, insert_ref, legitimate)
        self.assertIn('(card_quiz_image_refs)', self.helper('verify', ok=False).stderr)
        self.sql(self.database, 'PRAGMA user_version=4')
        self.helper('verify')

        remove_session_refs = "DELETE FROM card_quiz_image_refs WHERE ref_id<>'bank'"
        for forged in (
            ('lesson-image', 'session', 'missing-lesson', 'old-class'),
            ('lesson-image', 'session', 'lesson', 'other-class'),
            ('lesson-image', 'session', 'malformed', 'old-class'),
            ('bank-image', 'session', 'lesson', 'old-class'),
            ('lesson-image', 'question', 'lesson', 'old-class'),
        ):
            with self.subTest(forged=forged):
                self.sql(self.database, remove_session_refs)
                self.sql(self.database, insert_ref, forged)
                self.assertIn('(card_quiz_image_refs)', self.helper('verify', ok=False).stderr)
        self.sql(self.database, remove_session_refs)
        self.sql(self.database, insert_ref, legitimate)
        self.sql(self.database, "UPDATE card_quiz_image_refs SET class_id='other-class' WHERE ref_id='bank'")
        self.assertIn('(card_quiz_image_refs)', self.helper('verify', ok=False).stderr)
        self.sql(self.database, "DELETE FROM card_quiz_image_refs WHERE ref_id='bank'")
        self.assertIn('(card_quiz_image_refs)', self.helper('verify', ok=False).stderr)

    def test_upgrade_rejects_missing_trigger_and_a_lower_schema_version(self):
        self.sql(self.database, 'PRAGMA user_version=1')
        self.sql(self.database, 'CREATE TABLE classroom_voice_messages (id TEXT PRIMARY KEY)')
        self.sql(self.database, '''CREATE TRIGGER banban_voice_count AFTER INSERT ON classroom_voice_messages
                                   BEGIN SELECT 1; END''')
        self.helper('snapshot')
        self.sql(self.database, 'PRAGMA user_version=2')
        self.helper('verify')
        self.sql(self.database, 'DROP TRIGGER banban_voice_count')
        self.assertIn('classroom_voice_messages trigger banban_voice_count', self.helper('verify', ok=False).stderr)
        self.sql(self.database, 'PRAGMA user_version=0')
        self.assertIn('Database schema version decreased', self.helper('verify', ok=False).stderr)

    def test_snapshot_can_publish_into_a_legacy_recovery_directory(self):
        self.backup.mkdir()
        configuration = self.backup / 'iceclass.env'
        configuration.write_bytes(b'# synthetic service configuration\n')
        self.register_school()
        self.init_db(self.school, '汽修一班')

        self.helper('snapshot')
        self.helper('verify')
        original = (self.backup / self.database.name).read_bytes()
        self.helper('snapshot', ok=False)

        self.assertEqual((self.backup / self.database.name).read_bytes(), original)
        self.assertEqual(configuration.read_bytes(), b'# synthetic service configuration\n')

    def test_snapshot_and_rollback_keep_both_databases_media_and_settings(self):
        self.register_school()
        self.init_db(self.school, '汽修一班')
        self.sql(self.school, "ALTER TABLE classes ADD COLUMN grade TEXT DEFAULT '2026 级'")
        for root, subfolder in ((self.database.parent, 'audio'), (self.school.parent, 'ideas-media')):
            directory = root / subfolder
            directory.mkdir()
            (directory / 'fixture.bin').write_bytes(root.name.encode())
            (root / 'banban-settings.json').write_text('{"fixture": true}', encoding='utf-8')

        # The committed change is still in the WAL while the backup command runs.
        with closing(sqlite3.connect(self.school)) as connection:
            connection.execute("INSERT INTO classes VALUES ('wal', '数学走班', 1, '2026 级')")
            connection.commit()
            self.helper('snapshot')
        copied_school = self.backup / self.school.relative_to(self.database.parent)
        self.assertEqual(self.sql(copied_school, 'SELECT name FROM classes ORDER BY id'), [('汽修一班',), ('数学走班',)])
        self.assertEqual((self.backup / 'audio' / 'fixture.bin').read_bytes(), b'live')
        self.assertEqual((copied_school.parent / 'ideas-media' / 'fixture.bin').read_bytes(), b'school-maslg')
        for directory in (self.backup, copied_school.parent):
            self.assertEqual((directory / 'banban-settings.json').read_text(encoding='utf-8'), '{"fixture": true}')
        self.helper('verify')

        self.sql(self.database, "UPDATE classes SET name='changed'")
        self.sql(self.school, "UPDATE classes SET grade='changed'")
        (self.school.parent / 'banban-settings.json').write_text('{"new": true}', encoding='utf-8')
        self.helper('restore', '--offline')
        self.helper('verify')
        self.assertEqual(self.sql(self.database, 'SELECT name FROM classes'), [('原班级',)])
        self.assertEqual(self.sql(self.school, 'SELECT DISTINCT grade FROM classes'), [('2026 级',)])
        self.assertEqual((self.school.parent / 'banban-settings.json').read_text(encoding='utf-8'), '{"new": true}')

        audio = self.database.parent / 'audio' / 'fixture.bin'
        audio.write_bytes(b'changed')
        (audio.parent / 'later.bin').write_bytes(b'later file')
        shutil.rmtree(self.school.parent / 'ideas-media')
        self.school.write_bytes(b'broken SQLite file')
        self.school.with_suffix('.db-wal').write_bytes(b'original companion')
        self.helper('restore', '--offline', '--with-media')
        self.helper('verify')
        self.assertEqual(audio.read_bytes(), b'live')
        self.assertEqual((audio.parent / 'later.bin').read_bytes(), b'later file')
        self.assertEqual((self.school.parent / 'ideas-media' / 'fixture.bin').read_bytes(), b'school-maslg')
        self.assertEqual((self.school.parent / 'banban-settings.json').read_text(encoding='utf-8'), '{"fixture": true}')
        saved, = self.database.parent.glob('.restore-sqlite-before-*')
        self.assertEqual((saved / self.school.relative_to(self.database.parent)).read_bytes(), b'broken SQLite file')
        self.helper('restore', '--offline', '--with-media')

    def test_restore_refuses_live_or_invalid_snapshot_before_writing(self):
        self.register_school()
        self.init_db(self.school, '汽修一班')
        self.helper('snapshot')
        self.sql(self.database, "UPDATE classes SET name='current'")
        result = self.helper('restore', ok=False)
        self.assertIn('--offline', result.stderr)
        (self.backup / self.school.relative_to(self.database.parent)).unlink()
        self.helper('restore', '--offline', '--with-media', ok=False)
        self.assertEqual(self.sql(self.database, 'SELECT name FROM classes'), [('current',)])

    def test_daily_skips_publishing_an_incomplete_backup_and_keeps_previous_copy(self):
        self.register_school()
        self.backup.mkdir()
        previous = self.backup / 'iceclass-20260101-032000.db'
        previous.write_bytes(b'earlier backup')
        self.helper('daily', ok=False)
        self.assertEqual(list(self.backup.iterdir()), [previous])

        self.init_db(self.school, '汽修一班')
        self.helper('daily')
        snapshots = list(self.backup.iterdir())
        latest, = set(snapshots) - {previous}
        self.assertTrue((latest / self.school.relative_to(self.database.parent)).is_file())

    def test_cleanup_after_database_copy_retries_with_a_fresh_school_snapshot(self):
        self.register_school()
        self.init_db(self.school, '汽修一班')
        self.sql(self.school, 'CREATE TABLE ideas_media (file_name TEXT NOT NULL)')
        self.sql(self.school, "INSERT INTO ideas_media VALUES ('work.webp')")
        media = self.school.parent / 'ideas-media' / 'work.webp'
        media.parent.mkdir()
        media.write_bytes(b'fixture')
        copy_school_files = backup_helper.copy_school_files
        school_copies = 0

        def cleanup_during_copy(source, target, **options):
            nonlocal school_copies
            if source == self.school.parent:
                school_copies += 1
                if school_copies == 1:
                    self.sql(self.school, 'DELETE FROM ideas_media')
                    media.unlink()
            copy_school_files(source, target, **options)

        with patch.object(backup_helper, 'copy_school_files', side_effect=cleanup_during_copy):
            backup_helper.snapshot(self.database, self.backup)

        self.assertEqual(school_copies, 2)
        copied_school = self.backup / self.school.relative_to(self.database.parent)
        self.assertEqual(self.sql(copied_school, 'SELECT file_name FROM ideas_media'), [])
        self.assertFalse((copied_school.parent / 'ideas-media' / 'work.webp').exists())

    def test_incomplete_media_restore_does_not_replace_live_catalog_or_child(self):
        self.register_school()
        self.init_db(self.school, '原分校')
        self.sql(self.school, 'CREATE TABLE ideas_media (file_name TEXT NOT NULL)')
        self.sql(self.school, "INSERT INTO ideas_media VALUES ('work.webp')")
        media = self.school.parent / 'ideas-media' / 'work.webp'
        media.parent.mkdir()
        media.write_bytes(b'fixture')
        self.helper('snapshot')
        (self.backup / media.relative_to(self.database.parent)).unlink()
        for db in (self.database, self.school):
            self.sql(db, "UPDATE classes SET name='现有记录'")
        with self.assertRaises(backup_helper.MissingSnapshotMedia):
            backup_helper.restore_snapshot(self.database, self.backup, with_media=True)
        for db in (self.database, self.school):
            self.assertEqual(self.sql(db, 'SELECT name FROM classes'), [('现有记录',)])
        self.assertEqual(media.read_bytes(), b'fixture')

    def test_daily_rejects_persistently_missing_media_without_rotating(self):
        self.helper('daily')
        previous, = self.backup.iterdir()
        self.sql(self.database, 'CREATE TABLE classroom_voice_messages (audio_path TEXT)')
        self.sql(self.database, "INSERT INTO classroom_voice_messages VALUES ('classroom/missing.wav')")

        result = self.helper('daily', ok=False)

        self.assertIn('Backup media missing: iceclass.db (classroom_voice_messages)', result.stderr)
        self.assertEqual(list(self.backup.iterdir()), [previous])

    def test_daily_keeps_the_verified_copy_on_foreign_key_failure_and_rotates_on_success(self):
        self.register_school()
        self.init_db(self.school, '汽修一班')
        self.helper('daily')
        first, = self.backup.iterdir()
        previous_contents = (first / self.database.name).read_bytes()
        release = self.backup / 'release-2.5.34'
        release.mkdir()

        self.sql(self.school, 'CREATE TABLE answers (class_id TEXT REFERENCES classes(id))')
        self.sql(self.school, "INSERT INTO answers VALUES ('missing-class')")
        result = self.helper('daily', ok=False)
        self.assertIn('Backup foreign key check failed', result.stderr)
        self.assertEqual(set(self.backup.iterdir()), {first, release})
        self.assertEqual((first / self.database.name).read_bytes(), previous_contents)

        self.sql(self.school, 'DELETE FROM answers')
        self.helper('daily')
        latest, = set(self.backup.iterdir()) - {release}
        self.assertNotEqual(latest, first)
        self.assertEqual(self.sql(latest / self.school.relative_to(self.database.parent), 'PRAGMA foreign_key_check'), [])

    def test_daily_keeps_fourteen_distinct_verified_days_and_leaves_rollback_alone(self):
        self.helper('daily')
        first, = self.backup.iterdir()
        historical = []
        for days_ago in range(1, 17):
            day = date.today() - timedelta(days=days_ago)
            historical.append(self.backup / f'iceclass-{day:%Y%m%d}-032000-000001')
            shutil.copytree(first, historical[-1])
        rollback = self.backup / 'rollback'
        rollback.mkdir()
        (rollback / 'files.json').write_text('{}', encoding='utf-8')

        self.helper('daily')
        self.assertEqual(len(list(self.backup.glob('iceclass-*'))), 14)
        self.assertTrue(all(path.is_dir() for path in historical[:13]))
        self.assertTrue(all(not path.exists() for path in historical[13:]))
        self.assertFalse(first.exists())
        self.assertEqual((rollback / 'files.json').read_text(encoding='utf-8'), '{}')


if __name__ == '__main__':
    unittest.main()
