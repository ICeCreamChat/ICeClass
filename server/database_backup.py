#!/usr/bin/env python3
"""Back up the platform database and each registered school's data."""
from __future__ import annotations

import argparse
from contextlib import closing, contextmanager, nullcontext
from datetime import datetime
from itertools import zip_longest
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import subprocess
import tempfile


MEDIA_DIRECTORIES = ('audio', 'ideas-media')
MEDIA_REFERENCES = (
    ('shouts', 'audio_path', 'audio'),
    ('classroom_voice_messages', 'audio_path', 'audio'),
    ('ideas_media', 'file_name', 'ideas-media'),
)
SETTINGS_FILE = 'banban-settings.json'
DAILY_SNAPSHOT = re.compile(r'iceclass-(\d{8})-\d{6}(?:-\d{6})?')
DAILY_BACKUP_DAYS = 14
INSTALLED_DATA = Path('/var/lib/iceclass')
BACKUP_ROOT = Path('/var/backups/iceclass')
SQLITE_SIDECARS = ('-wal', '-shm', '-journal')
PRESERVED_TABLES = (
    'users', 'classes', 'devices', 'schools', 'teacher_classes', 'teaching_classes', 'user_grades',
    'student_accounts', 'student_account_links', 'student_account_versions', 'student_paper_class_numbers', 'quiet_periods',
    'reading_settings', 'reading_rule_history', 'reading_sessions', 'reading_session_days',
    'reading_buckets', 'reading_events', 'reading_record_resets', 'reading_offline_contexts',
    'homework_profiles', 'homework_records', 'island_profiles', 'island_visibility',
    'shouts', 'classroom_voice_messages', 'classroom_voice_receipts', 'classroom_voice_totals',
    'ideas', 'ideas_media', 'ideas_digest_batches', 'ideas_deleted_requests', 'ideas_digest_state', 'audit_events',
    'self_study_settings', 'self_study_events', 'self_study_usage',
    'card_quiz_cards', 'card_quiz_questions', 'card_quiz_question_versions', 'card_quiz_followups',
    'card_quiz_decks', 'card_quiz_publications', 'card_quiz_sessions', 'card_quiz_events',
    'card_quiz_batches', 'card_quiz_reviews', 'card_quiz_images', 'card_quiz_image_refs',
    'banban_meta', 'banban_connections', 'banban_quota_policy', 'banban_quota_overrides', 'banban_quota_usage',
    'banban_operations', 'banban_history_policy', 'banban_conversations', 'banban_conversation_messages',
    'banban_active_conversations',
)
SEEDABLE_TABLES = {
    'classes', 'schools', 'reading_settings', 'reading_rule_history', 'island_visibility', 'ideas_digest_state',
    'banban_meta', 'banban_quota_policy', 'banban_history_policy',
}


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
    if not checked_path(source).is_file():
        raise FileNotFoundError(source)
    target.parent.mkdir(parents=True, exist_ok=True)
    with read_only(source) as original, closing(sqlite3.connect(target)) as copy:
        original.backup(copy)


def copy_available_file(source, target):
    try:
        shutil.copy2(source, target)
    except FileNotFoundError:
        if Path(source).exists():
            raise
        Path(target).unlink(missing_ok=True)


def copy_school_files(source: Path, target: Path, *, live=False):
    for name in MEDIA_DIRECTORIES:
        directory = checked_path(source / name)
        if directory.exists():
            verify_tree(directory, allow_disappeared=live)
            shutil.copytree(directory, target / name, symlinks=True,
                            copy_function=copy_available_file if live else shutil.copy2)
    settings = checked_path(source / SETTINGS_FILE)
    if settings.exists():
        if not settings.is_file():
            raise ValueError(f'Expected a regular file: {settings}')
        shutil.copyfile(settings, target / SETTINGS_FILE, follow_symlinks=False)


def copy_snapshot(database: Path, backup: Path):
    main = backup / database.name
    copy_database(database, main)
    copy_school_files(database.parent, backup, live=True)
    # Read the copied catalog. A school created after this snapshot belongs to the next backup.
    for relative in school_databases(main):
        source, target = database.parent / relative, backup / relative
        copy_database(source, target)
        copy_school_files(source.parent, target.parent, live=True)


def checked_path(path: Path):
    absolute = Path(os.path.abspath(path))
    if absolute.resolve() != absolute:
        raise ValueError(f'Path must not contain a symbolic link: {path}')
    return absolute


def verify_tree(root: Path, *, allow_disappeared=False):
    if not checked_path(root).is_dir():
        raise NotADirectoryError(root)
    for entry in root.rglob('*'):
        try:
            info = entry.lstat()
        except FileNotFoundError:
            if not allow_disappeared:
                raise
            continue
        if (getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
                or not (stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode))):
            raise ValueError(f'Expected an ordinary file or directory: {entry}')


def write_snapshot(database: Path, backup: Path):
    backup = checked_path(backup)
    data_root = checked_path(database.parent)
    if any(backup.is_relative_to(data_root / name) for name in (*MEDIA_DIRECTORIES, database.name + '.schools')):
        raise ValueError('The snapshot must be outside the source media and school directories')
    if backup.exists():
        if not backup.is_dir():
            raise NotADirectoryError(backup)
        # Older deployment helpers create the recovery directory first and
        # store the service config and downloads alongside the snapshot.
        for name in (database.name, database.name + '.schools', *MEDIA_DIRECTORIES, SETTINGS_FILE):
            existing = backup / name
            if existing.exists() or existing.is_symlink():
                raise FileExistsError(existing)
    backup.parent.mkdir(parents=True, exist_ok=True)
    for attempt in range(3):
        with tempfile.TemporaryDirectory(prefix='.backup-', dir=backup.parent) as temporary:
            staged = Path(temporary) / 'snapshot'
            copy_snapshot(database, staged)
            try:
                verify_snapshot(database, staged, verify_media=True)
            except MissingSnapshotMedia:
                # A cleanup may commit and unlink a file after SQLite has
                # copied its reference. Retry with a fresh database snapshot.
                if attempt == 2:
                    raise
                continue
            if backup.is_dir():
                # Publish the main database last in the legacy directory layout.
                for entry in sorted(staged.iterdir(), key=lambda path: path.name == database.name):
                    entry.rename(backup / entry.name)
            else:
                staged.rename(backup)
            return


def snapshot(database: Path, backup: Path):
    with lock_directory(database.parent):
        write_snapshot(database, backup)


def ensure_service_stopped(database: Path):
    if os.name == 'posix' and database.is_relative_to(INSTALLED_DATA):
        state = subprocess.run(['systemctl', 'show', '--property=ActiveState', '--value', 'iceclass.service'],
                               check=True, capture_output=True, text=True).stdout.strip()
        if state not in {'inactive', 'failed'}:
            raise RuntimeError(f'Stop iceclass.service before restore (current state: {state}).')


def restore_databases(database: Path, backup: Path, *, with_media=False):
    database = checked_path(database)
    backup = checked_path(backup)
    database.parent.mkdir(parents=True, exist_ok=True)
    archive_lock = lock_directory(backup.parent) if backup.parent != database.parent else nullcontext()
    with lock_directory(database.parent), archive_lock:
        ensure_service_stopped(database)
        restore_snapshot(database, backup, with_media=with_media)


def restore_snapshot(database: Path, backup: Path, *, with_media):
    verify_snapshot(database, backup, verify_media=with_media)
    data_root = database.parent
    # Restore the catalog last, after the databases and files it references are in place.
    relatives = [*school_databases(backup / database.name), Path(database.name)]
    owner = data_root.stat()

    def set_private_metadata(path, mode):
        if os.name == 'posix' and os.geteuid() == 0:
            os.chown(path, owner.st_uid, owner.st_gid)
        path.chmod(mode)

    def ensure_private_parent(directory):
        if not directory.exists():
            ensure_private_parent(directory.parent)
            directory.mkdir(mode=0o700)
            set_private_metadata(directory, 0o700)

    with tempfile.TemporaryDirectory(prefix='.restore-', dir=data_root) as temporary:
        stage = Path(temporary)
        changes = []
        for relative in relatives:
            source, staged = backup / relative, stage / relative
            copy_database(source, staged)
            if with_media:
                copy_school_files(source.parent, staged.parent)
                for name in (*MEDIA_DIRECTORIES, SETTINGS_FILE):
                    entry = staged.parent / name
                    if entry.is_file():
                        changes.append(entry)
                    elif entry.is_dir():
                        changes.extend(path for path in entry.rglob('*') if path.is_file())
            changes.append(staged)

        if with_media:
            # Validate the copies too, before publishing even the first school.
            verify_snapshot(database, stage, verify_media=True)
        targets = [(path, checked_path(data_root / path.relative_to(stage))) for path in changes]
        live_databases = {data_root / relative for relative in relatives}
        old_sqlite = {}
        for _, target in targets:
            candidates = [target]
            if target in live_databases:
                sidecars = [checked_path(target.with_name(target.name + suffix)) for suffix in SQLITE_SIDECARS]
                candidates.extend(sidecars)
                old_sqlite[target] = [path for path in sidecars if path.exists()]
            for candidate in candidates:
                if candidate.exists() and not candidate.is_file():
                    raise ValueError(f'Expected a regular file: {candidate}')
            for parent in target.parents:
                if parent.exists() and not parent.is_dir():
                    raise NotADirectoryError(parent)

        # Keep any stale SQLite sidecars with their original main file before
        # replacing it. A previous WAL must never be opened with the restored DB.
        if any(old_sqlite.values()):
            saved = Path(tempfile.mkdtemp(prefix='.restore-sqlite-before-', dir=data_root))
            print(f'Previous SQLite files with sidecars: {saved}', flush=True)
            for target, sidecars in old_sqlite.items():
                if sidecars:
                    for original in (target, *sidecars):
                        if original.exists():
                            copy = saved / original.relative_to(data_root)
                            copy.parent.mkdir(parents=True, exist_ok=True)
                            shutil.copyfile(original, copy)

        # All inputs are staged first. An interrupted restore can be retried
        # from the same verified snapshot without publishing the catalog early.
        for staged, target in targets:
            ensure_private_parent(target.parent)
            set_private_metadata(staged, 0o600)
            for sidecar in old_sqlite.get(target, ()):
                sidecar.unlink()
            staged.replace(target)


def current_number_card_prefix(username, number):
    if not isinstance(username, str) or not isinstance(number, int) or not 1 <= number <= 157:
        return None
    suffix = f'{number:02d}'
    prefix = username[:-len(suffix)]
    if username.endswith(suffix) and re.fullmatch(r'[0-9]{2}1[0-9]{3}|[0-9]{4}1[0-9]{2}', prefix):
        return prefix
    return None


def verify_student_accounts(expected, actual, names, changed):
    migrated_prefixes = {}
    current_cards = {}
    pending_classes = set()
    editable = {'username', 'revision', 'updated_at'}
    count = 0
    for count, (old, new) in enumerate(zip_longest(expected, actual), 1):
        if old is None or new is None:
            raise RuntimeError(changed)
        account = dict(zip(names, old))
        number = account.get('holder_card_number')
        cid = account['class_id']
        old_prefix = current_number_card_prefix(account['username'], number)
        if old == new:
            if old_prefix:
                current_cards[cid] = min(current_cards.get(cid, (number, old_prefix)), (number, old_prefix))
            elif number is not None:
                pending_classes.add(cid)
            continue
        candidate = dict(zip(names, new))
        prefix = current_number_card_prefix(candidate['username'], number)
        if (old_prefix or not prefix or candidate['revision'] != account['revision'] + 1
                or not isinstance(candidate['updated_at'], int)
                or any(candidate[name] != account[name] for name in names if name not in editable)
                or migrated_prefixes.setdefault(cid, prefix) != prefix):
            raise RuntimeError(changed)
    if migrated_prefixes.keys() & pending_classes or any(
            cid in current_cards and current_cards[cid][1] != prefix for cid, prefix in migrated_prefixes.items()):
        raise RuntimeError(changed)
    return count, set(migrated_prefixes)


def verify_student_account_versions(expected, actual, names, migrated, changed):
    cid_index, revision_index = names.index('class_id'), names.index('revision')
    versions = {row[cid_index]: row for row in expected}
    first_versions = migrated - versions.keys()
    count = 0
    for count, row in enumerate(actual, 1):
        cid = row[cid_index]
        old = versions.pop(cid, None)
        if old is None:
            if cid not in first_versions or row[revision_index] != 1:
                raise RuntimeError(changed)
            first_versions.remove(cid)
            continue
        values = list(old)
        if cid in migrated:
            values[revision_index] += 1
        if row != tuple(values):
            raise RuntimeError(changed)
    if versions or first_versions:
        raise RuntimeError(changed)
    return count


def verify_legacy_conversations(before, after, changed):
    query = 'SELECT user_id,access,scope,updated_at,messages FROM banban_conversations ORDER BY user_id'
    migrated = '''SELECT c.user_id,c.access,c.scope,c.created_at,c.updated_at,c.message_count,c.id,a.conversation_id
                  FROM banban_conversations c LEFT JOIN banban_active_conversations a
                  ON a.user_id=c.user_id AND a.access=c.access ORDER BY c.user_id'''
    with closing(before.execute(query)) as expected, closing(after.execute(migrated)) as actual:
        count = 0
        for count, (old, new) in enumerate(zip_longest(expected, actual), 1):
            if old is None or new is None:
                raise RuntimeError(changed)
            user_id, access, scope, timestamp, messages = old
            bodies = json.loads(messages)
            new_user, new_access, new_scope, created_at, updated_at, size, thread, active = new
            prior_metadata = (user_id, json.loads(access), scope, timestamp, timestamp, len(bodies))
            current_metadata = (new_user, json.loads(new_access), new_scope, created_at, updated_at, size)
            if not thread or active != thread or current_metadata != prior_metadata:
                raise RuntimeError(changed)
            with closing(after.execute('''SELECT body,created_at FROM banban_conversation_messages
                                          WHERE conversation_id=? ORDER BY id''', (thread,))) as rows:
                prior_messages = ((message, timestamp) for message in bodies)
                for prior, row in zip_longest(prior_messages, rows):
                    if row is None or (json.loads(row[0]), row[1]) != prior:
                        raise RuntimeError(changed)
    return count


def verify_card_quiz_image_refs(before, expected, actual, names, changed):
    original = set(expected)
    count = len(original)
    columns = [names.index(name) for name in ('image_id', 'kind', 'ref_id', 'class_id')]
    # Check against the backup so upgraded rows cannot authorize their own additions.
    archived_reference = '''SELECT 1 FROM card_quiz_sessions s
        JOIN json_each(CASE WHEN json_valid(s.value) THEN s.value ELSE '{}' END,'$.questions') q
        JOIN card_quiz_images i ON i.id=json_extract(CASE WHEN q.type='object' THEN q.value ELSE '{}' END,'$.imageId')
        WHERE s.id=? AND s.class_id=? AND i.id=? LIMIT 1'''
    for row in actual:
        if row in original:
            original.remove(row)
            continue
        image, kind, session, class_id = (row[index] for index in columns)
        if kind != 'session' or not before.execute(archived_reference, (session, class_id, image)).fetchone():
            raise RuntimeError(changed)
    if original:
        raise RuntimeError(changed)
    return count


def verify_upgrade_structure(before, after, relative):
    previous_version = before.execute('PRAGMA user_version').fetchone()[0]
    current_version = after.execute('PRAGMA user_version').fetchone()[0]
    if current_version < previous_version:
        raise RuntimeError(f'Database schema version decreased: {relative}')
    query = "SELECT type,name,tbl_name FROM sqlite_master WHERE type IN ('index','trigger') AND sql IS NOT NULL"
    existing = {entry for entry in before.execute(query) if entry[2] in PRESERVED_TABLES}
    missing = existing.difference(after.execute(query))
    if missing:
        kind, name, table = min(missing)
        raise RuntimeError(f'Existing schema removed: {relative} ({table} {kind} {name})')
    return previous_version, current_version


def verify_upgrade(database: Path, backup: Path):
    for relative in [Path(database.name), *school_databases(backup / database.name)]:
        with read_only(backup / relative) as before, read_only(database.parent / relative) as after:
            if after.execute('PRAGMA integrity_check').fetchone()[0] != 'ok' or after.execute('PRAGMA foreign_key_check').fetchone():
                raise RuntimeError(f'Database integrity check failed: {relative}')
            previous_version, current_version = verify_upgrade_structure(before, after, relative)
            migrated_classes = set()
            for table in PRESERVED_TABLES:
                columns = before.execute('SELECT name,pk FROM pragma_table_info(?)', (table,)).fetchall()
                exists = bool(columns)
                account_versions = table == 'student_account_versions' and bool(migrated_classes)
                if not exists and account_versions:
                    columns = [('class_id', 1), ('revision', 0)]
                elif not exists:
                    continue
                names = [name for name, _ in columns]
                changed = f'Existing data changed: {relative} ({table})'
                if table == 'banban_conversations' and 'id' not in names:
                    count = verify_legacy_conversations(before, after, changed)
                    print(f'{relative} ({table}): {count} legacy conversations preserved', flush=True)
                    continue
                available = {name for name, in after.execute('SELECT name FROM pragma_table_info(?)', (table,))}
                if not available.issuperset(names):
                    raise RuntimeError(f'Existing schema removed: {relative} ({table})')
                selected = ','.join('"' + name.replace('"', '""') + '"' for name in names)
                key = [str(index) for index, (_, pk) in enumerate(columns, 1) if pk]
                order = ','.join(key or map(str, range(1, len(columns) + 1)))
                query = f'SELECT {selected} FROM {table} ORDER BY {order}'
                previous = closing(before.execute(query)) if exists else nullcontext(())
                with previous as expected, closing(after.execute(query)) as actual:
                    count = 0
                    if table == 'student_accounts':
                        count, migrated_classes = verify_student_accounts(expected, actual, names, changed)
                    elif account_versions:
                        count = verify_student_account_versions(expected, actual, names, migrated_classes, changed)
                    elif table == 'card_quiz_image_refs' and previous_version < 4 <= current_version:
                        count = verify_card_quiz_image_refs(before, expected, actual, names, changed)
                    elif table in SEEDABLE_TABLES:
                        # Startup can insert presets and defaults into these tables.
                        old = set(expected)
                        count = len(old)
                        if not old.issubset(actual):
                            raise RuntimeError(changed)
                    else:
                        for count, (old, new) in enumerate(zip_longest(expected, actual), 1):
                            if old != new:
                                raise RuntimeError(changed)
                print(f'{relative} ({table}): {count} existing records preserved', flush=True)


class MissingSnapshotMedia(RuntimeError):
    pass


def verify_media_references(connection, backup: Path, relative: Path):
    for table, column, directory in MEDIA_REFERENCES:
        if connection.execute('SELECT 1 FROM pragma_table_info(?) WHERE name=?', (table, column)).fetchone() is None:
            continue
        root = backup / relative.parent / directory
        for value, in connection.execute(f'SELECT DISTINCT {column} FROM {table} WHERE {column} IS NOT NULL'):
            path = Path(value) if isinstance(value, str) and '\\' not in value else Path()
            if not path.parts or path.anchor or '..' in path.parts:
                raise ValueError(f'Invalid media reference: {relative} ({table})')
            if not (root / path).is_file():
                raise MissingSnapshotMedia(f'Backup media missing: {relative} ({table})')


def verify_snapshot(database: Path, backup: Path, *, verify_media=False):
    verify_tree(backup)
    main = backup / database.name
    for relative in [Path(database.name), *school_databases(main)]:
        with read_only(backup / relative) as connection:
            if connection.execute('PRAGMA integrity_check').fetchall() != [('ok',)]:
                raise RuntimeError(f'Backup integrity check failed: {relative}')
            if connection.execute('PRAGMA foreign_key_check').fetchone():
                raise RuntimeError(f'Backup foreign key check failed: {relative}')
            if verify_media:
                verify_media_references(connection, backup, relative)


@contextmanager
def lock_directory(directory: Path):
    directory = checked_path(directory)
    if os.name == 'posix':
        import fcntl

        descriptor = os.open(directory, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        try:
            fcntl.flock(descriptor, fcntl.LOCK_EX)
            yield
        finally:
            os.close(descriptor)
    else:
        yield


def daily_backup(database: Path, archive: Path):
    if not database.is_file():
        raise FileNotFoundError(database)
    archive = checked_path(archive)
    archive.mkdir(parents=True, exist_ok=True)
    data_root = checked_path(database.parent)
    archive_lock = lock_directory(archive) if archive != data_root else nullcontext()
    with lock_directory(data_root), archive_lock:
        destination = archive / datetime.now().strftime('iceclass-%Y%m%d-%H%M%S-%f')
        write_snapshot(database, destination)
        print(f'Verified backup: {destination}', flush=True)
        days = {DAILY_SNAPSHOT.fullmatch(destination.name)[1]}
        for entry in sorted(archive.iterdir(), reverse=True):
            match = DAILY_SNAPSHOT.fullmatch(entry.name)
            if (entry == destination or not match or not entry.is_dir() or entry.is_symlink() or entry.is_mount()
                    or not (entry / database.name).is_file()):
                continue
            day = match[1]
            if day not in days and len(days) < DAILY_BACKUP_DAYS:
                days.add(day)
            else:
                shutil.rmtree(entry)


def main():
    os.umask(0o077)
    commands = {'daily': daily_backup, 'snapshot': snapshot, 'verify': verify_upgrade}
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('command', choices=(*commands, 'restore'), nargs='?', default='daily')
    parser.add_argument('database', type=Path, nargs='?', default=INSTALLED_DATA / 'iceclass.db')
    parser.add_argument('backup', type=Path, nargs='?')
    parser.add_argument('--offline', action='store_true', help='confirm the destination service and all writers are stopped')
    parser.add_argument('--with-media', action='store_true', help='also restore archived audio, idea attachments and Banban settings')
    args = parser.parse_intermixed_args()
    if args.command == 'restore':
        if args.backup is None or not args.offline:
            parser.error('restore requires an explicit snapshot and --offline')
        restore_databases(args.database, args.backup, with_media=args.with_media)
    else:
        if args.offline or args.with_media:
            parser.error('--offline and --with-media apply only to restore')
        backup = args.backup
        if backup is None:
            if args.command != 'daily':
                parser.error(f'{args.command} requires an explicit snapshot directory')
            backup = BACKUP_ROOT / 'latest' / 'daily'
        commands[args.command](args.database, backup)


if __name__ == '__main__':
    main()
