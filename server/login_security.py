"""Shared password-check capacity and persistent login limits."""
import asyncio
from ipaddress import ip_address


LOGIN_FAILURE_LIMIT = 10
LOGIN_FAILURE_WINDOW_MS = 300_000
LOGIN_BLOCK_MS = 300_000
ACCOUNT_FAILURE_LIMIT = 20
SOURCE_FAILURE_LIMIT = 120

# No account uses this value. It keeps a failed lookup on the PBKDF2 path.
DUMMY_PASSWORD_HASH = 'pbkdf2-sha256$100000$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA'


def peer_address(value):
    try:
        address = ip_address(value)
        return getattr(address, 'ipv4_mapped', None) or address
    except ValueError:
        return None


def login_source(request):
    peer = peer_address(request.remote)
    if peer and peer.is_loopback:
        # The bundled loopback reverse proxy overwrites this header.
        peer = peer_address(request.headers.get('X-Real-IP')) or peer
    return str(peer) if peer else 'unknown'


def request_scheme(request):
    peer = peer_address(request.remote)
    if peer and peer.is_loopback:
        forwarded = request.headers.get('X-Forwarded-Proto', '').partition(',')[0].strip().lower()
        if forwarded == 'https':
            return 'https'
    return request.scheme


class PasswordWorkersBusy(Exception):
    pass


class PasswordWorkers:
    def __init__(self):
        self.slots = asyncio.Semaphore(24)

    async def run(self, verify, *args):
        if self.slots.locked():
            raise PasswordWorkersBusy
        await self.slots.acquire()
        job = asyncio.create_task(asyncio.to_thread(verify, *args))
        job.add_done_callback(self.finished)
        return await asyncio.shield(job)

    def finished(self, job):
        self.slots.release()
        if not job.cancelled():
            job.exception()


class LoginThrottle:
    def __init__(self, store, request, username, hash_key, *, student=False):
        self.store = store
        source = login_source(request).lower()
        name = username.lower()
        prefix = 'student:' if student else ''
        self.pair = hash_key(f'{prefix}{source}\n{name}')
        self.account = hash_key(f'{prefix}account\n{name}')
        self.source = hash_key(f'source\n{source}')
        self.limits = (
            ('login_failures', self.pair, LOGIN_FAILURE_LIMIT),
            ('login_scope_failures', self.account, ACCOUNT_FAILURE_LIMIT),
            ('login_scope_failures', self.source, SOURCE_FAILURE_LIMIT),
        )

    def failures(self):
        return [(table, key, limit, self.store.one(
            f'SELECT failures, window_started_at, blocked_until FROM {table} WHERE key=?', (key,)))
                for table, key, limit in self.limits]

    @staticmethod
    def active_block(failures, timestamp):
        return max((row['blocked_until'] for _, _, limit, row in failures
                    if row and row['failures'] >= limit and (row['blocked_until'] or 0) > timestamp), default=None)

    def blocked_until(self, timestamp):
        return self.active_block(self.failures(), timestamp)

    def reject(self, timestamp):
        with self.store.transaction():
            rows = self.failures()
            blocked = self.active_block(rows, timestamp)
            if blocked is not None:
                return rows[0][3]['failures'] if rows[0][3] else 0, blocked
            counts, blocks = [], []
            for table, key, limit, row in rows:
                in_window = row and timestamp - row['window_started_at'] < LOGIN_FAILURE_WINDOW_MS
                start = row['window_started_at'] if in_window else timestamp
                count = row['failures'] + 1 if in_window else 1
                until = timestamp + LOGIN_BLOCK_MS if count >= limit else None
                self.store.run(f'''INSERT INTO {table}(key,failures,window_started_at,blocked_until) VALUES(?,?,?,?)
                    ON CONFLICT(key) DO UPDATE SET failures=excluded.failures,
                    window_started_at=excluded.window_started_at,blocked_until=excluded.blocked_until''',
                               (key, count, start, until))
                counts.append(count)
                if until:
                    blocks.append(until)
        return counts[0], max(blocks, default=None)

    def clear(self):
        self.store.run('DELETE FROM login_failures WHERE key=?', (self.pair,))
        self.store.run('DELETE FROM login_scope_failures WHERE key=?', (self.account,))
