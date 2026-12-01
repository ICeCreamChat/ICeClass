#!/usr/bin/env python3
"""Back up the platform database and each registered school's data."""
from __future__ import annotations

import argparse
from contextlib import closing
from datetime import datetime
import os
from pathlib import Path
import re
import shutil
import sqlite3
import tempfile
import time


MEDIA_DIRECTORIES = ('audio', 'ideas-media')
PRESERVED_COLUMNS = (
    ('users', 'id,username,password_hash,role,enabled'),
    ('classes', 'id,name,enabled'),
    ('devices', 'id,class_id,name,token_hash,enabled'),
    ('reading_settings', 'id,value'),
    ('schools', 'code,name,created_at'),
)


def read_only(database: Path):
    return closing(sqlite3.connect(database.resolve().as_uri() + '?mode=ro', uri=True))


def has_table(connection, table):
    return connection.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?", (table,)).fetchone()


def school_databases(database: Path):
    with read_only(database) as connection:
        if not has_table(connection, 'schools'):
            return
        for code, in connection.execute("SELECT code FROM schools WHERE code<>'mas22' ORDER BY code"):
            if not re.fullmatch(r'[a-z0-9]{1,24}', code):
                raise ValueError(f'Invalid school code in the catalog: {code!r}')
            yield Path(database.name + '.schools') / ('school-' + code) / 'iceclass.db'


def copy_database(source: Path, target: Path):
    target.parent.mkdir(parents=True, exist_ok=True)
    with read_only(source) as original, closing(sqlite3.connect(target)) as copy:
        original.backup(copy)


def copy_media(source: Path, target: Path):
    for name in MEDIA_DIRECTORIES:
        directory = source / name
        if directory.is_dir() and not directory.is_symlink():
            shutil.copytree(directory, target / name, symlinks=True)


def snapshot(database: Path, backup: Path):
    main = backup / database.name
    if main.exists():
        raise FileExistsError(main)
    copy_database(database, main)
    copy_media(database.parent, backup)
    # Read the copied catalog. A school created after this snapshot belongs to the next backup.
    for relative in school_databases(main):
        source, target = database.parent / relative, backup / relative
        copy_database(source, target)
        copy_media(source.parent, target.parent)


def restore_databases(database: Path, backup: Path):
    main = backup / database.name
    # Restore the catalog last, after the databases it references are in place.
    for relative in [*school_databases(main), Path(database.name)]:
        copy_database(backup / relative, database.parent / relative)


def verify_upgrade(database: Path, backup: Path):
    for relative in [Path(database.name), *school_databases(backup / database.name)]:
        with read_only(backup / relative) as before, read_only(database.parent / relative) as after:
            if after.execute('PRAGMA integrity_check').fetchone()[0] != 'ok' or after.execute('PRAGMA foreign_key_check').fetchone():
                raise RuntimeError(f'Database integrity check failed: {relative}')
            for table, columns in PRESERVED_COLUMNS:
                if not has_table(before, table):
                    continue
                if table == 'classes' and any(row[1] == 'grade' for row in before.execute('PRAGMA table_info(classes)')):
                    columns += ',grade'
                query = f'SELECT {columns} FROM {table} ORDER BY 1'
                expected, actual = before.execute(query).fetchall(), after.execute(query).fetchall()
                # The mas22 migration may add missing presets. Every previous class must survive.
                preserved = set(expected).issubset(actual) if table == 'classes' else expected == actual
                if not preserved:
                    raise RuntimeError(f'Existing data changed: {relative} ({table})')
                print(f'{relative} ({table}): {len(expected)} existing records preserved', flush=True)


def daily_backup(database: Path, archive: Path):
    if not database.is_file():
        return
    archive.mkdir(parents=True, exist_ok=True)
    destination = archive / datetime.now().strftime('iceclass-%Y%m%d-%H%M%S')
    with tempfile.TemporaryDirectory(prefix='.backup-', dir=archive) as temporary:
        staged = Path(temporary) / 'snapshot'
        snapshot(database, staged)
        staged.rename(destination)
    cutoff = time.time() - 15 * 86400
    for entry in archive.glob('iceclass-*'):
        if (not re.fullmatch(r'iceclass-\d{8}-\d{6}(?:\.db)?', entry.name)
                or entry.is_symlink() or entry.stat().st_mtime >= cutoff):
            continue
        if entry.is_dir():
            shutil.rmtree(entry)
        elif entry.is_file():
            entry.unlink()


def main():
    os.umask(0o077)
    commands = {'daily': daily_backup, 'snapshot': snapshot, 'restore': restore_databases, 'verify': verify_upgrade}
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('command', choices=commands, nargs='?', default='daily')
    parser.add_argument('database', type=Path, nargs='?', default=Path('/var/lib/iceclass/iceclass.db'))
    parser.add_argument('backup', type=Path, nargs='?', default=Path('/var/backups/iceclass'))
    args = parser.parse_args()
    commands[args.command](args.database, args.backup)


if __name__ == '__main__':
    main()
