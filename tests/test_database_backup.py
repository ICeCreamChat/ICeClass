import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
import unittest
from contextlib import closing


HELPER = Path(__file__).resolve().parents[1] / 'server' / 'database_backup.py'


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

    def helper(self, command, *, ok=True):
        result = subprocess.run([sys.executable, str(HELPER), command, str(self.database), str(self.backup)],
                                capture_output=True, text=True, timeout=30)
        if ok:
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        else:
            self.assertNotEqual(result.returncode, 0, result.stdout)
        return result

    def test_legacy_upgrade_may_add_presets_but_must_preserve_old_classes(self):
        self.helper('snapshot')
        self.sql(self.database, 'ALTER TABLE classes ADD COLUMN grade TEXT')
        self.sql(self.database, "INSERT INTO classes VALUES ('preset', '高一（1）班', 1, '高一')")
        self.register_school()
        self.helper('verify')
        self.sql(self.database, "UPDATE classes SET enabled=1 WHERE id='old-class'")
        result = self.helper('verify', ok=False)
        self.assertIn('Existing data changed: iceclass.db (classes)', result.stderr)

    def test_snapshot_and_rollback_keep_both_databases_and_media(self):
        self.register_school()
        self.init_db(self.school, '汽修一班')
        self.sql(self.school, "ALTER TABLE classes ADD COLUMN grade TEXT DEFAULT '2026 级'")
        for root, subfolder in ((self.database.parent, 'audio'), (self.school.parent, 'ideas-media')):
            directory = root / subfolder
            directory.mkdir()
            (directory / 'fixture.bin').write_bytes(root.name.encode())

        # The committed change is still in the WAL while the backup command runs.
        with closing(sqlite3.connect(self.school)) as connection:
            connection.execute("INSERT INTO classes VALUES ('wal', '数学走班', 1, '2026 级')")
            connection.commit()
            self.helper('snapshot')
        copied_school = self.backup / self.school.relative_to(self.database.parent)
        self.assertEqual(self.sql(copied_school, 'SELECT name FROM classes ORDER BY id'), [('汽修一班',), ('数学走班',)])
        self.assertEqual((self.backup / 'audio' / 'fixture.bin').read_bytes(), b'live')
        self.assertEqual((copied_school.parent / 'ideas-media' / 'fixture.bin').read_bytes(), b'school-maslg')
        self.helper('verify')

        self.sql(self.database, "UPDATE classes SET name='changed'")
        self.sql(self.school, "UPDATE classes SET grade='changed'")
        self.helper('restore')
        self.helper('verify')
        self.assertEqual(self.sql(self.database, 'SELECT name FROM classes'), [('原班级',)])
        self.assertEqual(self.sql(self.school, 'SELECT DISTINCT grade FROM classes'), [('2026 级',)])

    def test_daily_skips_publishing_an_incomplete_backup_and_keeps_previous_copy(self):
        self.register_school()
        self.backup.mkdir()
        previous = self.backup / 'iceclass-20260101-032000.db'
        previous.write_bytes(b'earlier backup')
        old = time.time() - 20 * 86400
        os.utime(previous, (old, old))
        self.helper('daily', ok=False)
        self.assertEqual(list(self.backup.iterdir()), [previous])

        self.init_db(self.school, '汽修一班')
        self.helper('daily')
        snapshots = list(self.backup.iterdir())
        self.assertEqual(len(snapshots), 1)
        self.assertTrue((snapshots[0] / self.school.relative_to(self.database.parent)).is_file())


if __name__ == '__main__':
    unittest.main()
