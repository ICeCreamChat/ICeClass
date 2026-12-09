"""Short-lived TURN credentials for the two paper-card preview peers."""
import asyncio
import logging
import secrets
from urllib.parse import urlsplit

from aiohttp import ClientError, ClientSession, ClientTimeout, DummyCookieJar
from videobooth_connect import TurnCredentials


CACHE_SECONDS = 3600
RETRY_SECONDS = 30


class PreviewTurn:
    def __init__(self, endpoint):
        endpoint = endpoint.rstrip('/')
        uri = urlsplit(endpoint)
        self.endpoint = endpoint if uri.scheme == 'https' and uri.hostname and not (
            uri.username or uri.password or uri.query or uri.fragment) else ''
        self.turn = TurnCredentials()
        self.local = {}
        self.tasks = {}
        self.expiry = {}
        self.issuing = set()
        self.deleting = set()
        self.client = None
        self.closed = False

    def servers(self, pair_id, role, *, prepare=False):
        """None means preparing. Polling and durable answer receipts never wait for TURN."""
        if self.closed:
            return []
        if self.turn.ready:
            servers = self.local.get(pair_id)
            if servers is None:
                if not prepare:
                    return []
                servers = self.local[pair_id] = {name: self.turn.issue() for name in ('board', 'phone')}
                self.expiry[pair_id] = asyncio.get_running_loop().call_later(CACHE_SECONDS, self.discard, pair_id)
            return servers.get(role, [])
        task = self.tasks.get(pair_id)
        if task is None:
            if not prepare or not self.endpoint:
                return []
            task = self.tasks[pair_id] = asyncio.create_task(self.issue())
            self.issuing.add(task)
            task.add_done_callback(lambda done: self.schedule_expiry(pair_id, done))
        if not task.done():
            return None
        if task.cancelled() or task.exception() is not None:
            return []
        return task.result().get(role, [])

    def schedule_expiry(self, pair_id, task):
        self.issuing.discard(task)
        error = None if task.cancelled() else task.exception()
        if self.tasks.get(pair_id) is not task:
            return
        if task.cancelled():
            self.discard(pair_id)
            return
        if error is not None:
            logging.getLogger(__name__).warning('VideoBooth preview relay is temporarily unavailable.')
        # VideoBooth issues two-hour credentials. Renew well before that on the next connection.
        lifetime = CACHE_SECONDS if error is None and task.result() else RETRY_SECONDS
        self.expiry[pair_id] = asyncio.get_running_loop().call_later(lifetime, self.discard, pair_id)

    def discard(self, pair_id):
        self.local.pop(pair_id, None)
        self.tasks.pop(pair_id, None)
        handle = self.expiry.pop(pair_id, None)
        if handle is not None:
            handle.cancel()

    async def close(self, _):
        self.closed = True
        for pair_id in self.tasks.keys() | self.local.keys():
            self.discard(pair_id)
        # Even discarded registrations can have created a temporary room.
        await asyncio.gather(*self.issuing, return_exceptions=True)
        await asyncio.gather(*self.deleting, return_exceptions=True)
        if self.client is not None:
            await self.client.close()
            self.client = None

    async def issue(self):
        # The temporary room has no classroom identifiers and never carries signalling or media.
        room = {'id': secrets.token_urlsafe(18), 'viewerKey': secrets.token_urlsafe(32),
                'joinKey': secrets.token_urlsafe(32)}
        if self.client is None:
            self.client = ClientSession(timeout=ClientTimeout(total=3), raise_for_status=True,
                                        cookie_jar=DummyCookieJar())
        client = self.client
        try:
            async with client.post(self.endpoint + '/api/rooms', json=room, allow_redirects=False) as response:
                board = (await response.json())['iceServers']
            async with client.get(self.endpoint + '/api/phone', params={'room': room['id'], 'join': room['joinKey']},
                                  allow_redirects=False) as response:
                phone = (await response.json())['iceServers']
            if all(isinstance(items, list) and items for items in (board, phone)):
                return {'board': board, 'phone': phone}
        except (ClientError, asyncio.TimeoutError, ValueError, KeyError, TypeError):
            logging.getLogger(__name__).warning('VideoBooth preview relay is temporarily unavailable.')
        finally:
            # Independently time-limited TURN credentials survive room removal.
            deletion = asyncio.create_task(self.delete_room(client, room))
            self.deleting.add(deletion)
            deletion.add_done_callback(self.deleting.discard)
        return {}

    async def delete_room(self, client, room):
        try:
            async with client.delete(self.endpoint + '/api/rooms/' + room['id'],
                                     headers={'Authorization': 'Bearer ' + room['viewerKey']}, allow_redirects=False):
                pass
        except (ClientError, asyncio.TimeoutError):
            pass  # The booth also expires idle registrations.
