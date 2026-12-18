"""Per-school notification receipts, per-screen playback deadlines and retention."""
from __future__ import annotations

import asyncio
import logging
import sqlite3
from collections.abc import Callable
from contextlib import contextmanager
from pathlib import Path
from typing import TYPE_CHECKING, Any

from voice_media import unlink_audio_files

if TYPE_CHECKING:
    from school_store import Store


AUDIO_TTL_MS = 30 * 60_000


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


def cleanup_shouts(db: Store, timestamp: int, history_days: int) -> None:
    db.run("DELETE FROM shout_operations WHERE created_at<=?", (timestamp - 86_400_000,))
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
    if history_days >= 30:
        db.run("DELETE FROM shouts WHERE created_at<?", (timestamp - history_days * 86_400_000,))


class ShoutDelivery:
    def __init__(self, store: Store, audio_root: Path, clock: Callable[[], int]):
        self.store = store
        self.audio_root = audio_root
        self.clock = clock
        self.voice_deadlines: dict[str, asyncio.TimerHandle] = {}
        self._broadcasts: dict[tuple[str, str], set[str]] = {}

    def restore_deadlines(self):
        for row in self.store.all("""SELECT id,class_id,expires_at FROM shouts
                WHERE content_type='audio' AND audio_path IS NOT NULL AND status!='offline'"""):
            self.schedule_voice_deadline(row['id'], row['class_id'], row['expires_at'])

    def close(self):
        for deadline in self.voice_deadlines.values():
            deadline.cancel()
        self.voice_deadlines.clear()

    def cancel_voice_deadline(self, message_id):
        deadline = self.voice_deadlines.pop(message_id, None)
        if deadline:
            deadline.cancel()

    def prune_voice_deadlines(self):
        # A bulk cleanup or class deletion can retire a message before its timer fires.
        ids = list(self.voice_deadlines)
        for offset in range(0, len(ids), 500):
            batch = ids[offset:offset + 500]
            placeholders = ','.join('?' for _ in batch)
            retained = self.store.all(
                f"SELECT id FROM shouts WHERE id IN ({placeholders}) AND audio_path IS NOT NULL", tuple(batch))
            for mid in set(batch).difference(row['id'] for row in retained):
                self.cancel_voice_deadline(mid)

    def schedule_voice_deadline(self, message_id, class_id, expires_at):
        # The hourly retention sweep is too late for the teacher's live delivery panel.
        def expire():
            self.voice_deadlines.pop(message_id, None)
            try:
                self.clear_audio(message_id, class_id, expired=True)
            except sqlite3.Error:
                logging.getLogger("iceclass").exception("Could not settle voice delivery; periodic cleanup will retry")

        self.cancel_voice_deadline(message_id)
        delay = max(0, expires_at - self.clock()) / 1000
        self.voice_deadlines[message_id] = asyncio.get_running_loop().call_later(delay, expire)

    def clear_audio(self, message_id: str, class_id: str, *, expired=False) -> None:
        db = self.store
        row = db.one("SELECT class_id,audio_path,status,expires_at FROM shouts WHERE id=? AND content_type='audio'",
                     (message_id,))
        if row and row['class_id'] != class_id:
            return
        if row and row['status'] != 'offline':
            if not summarize_voice(db, message_id, expired=expired or row['expires_at'] <= self.clock()):
                return
        self.cancel_voice_deadline(message_id)
        if row is None or not row["audio_path"]:
            return
        relative = row["audio_path"]
        if db.run("UPDATE shouts SET audio_path=NULL WHERE id=? AND class_id=? AND audio_path=?",
                  (message_id, class_id, relative)).rowcount:
            unlink_audio_files(db, self.audio_root, (relative,))

    @contextmanager
    def track_broadcast(self, message_id: str, class_id: str, unreached: set[str]):
        # A receipt may arrive while send_str is still waiting for the socket to drain.
        key = (class_id, message_id)
        self._broadcasts[key] = unreached
        try:
            yield
        finally:
            self._broadcasts.pop(key, None)

    def finish_broadcast(self, message_id: str, class_id: str, delivered: int, unreached: set[str] | None) -> None:
        # Only voice notices have per-device targets. A transport failure is not a receipt.
        if delivered < 1:
            self.store.run("UPDATE shouts SET status='offline', status_detail='教室连接已断开' WHERE id=?", (message_id,))
            if unreached is not None:
                self.store.run("UPDATE shout_targets SET terminal='failed' WHERE message_id=? AND terminal IS NULL", (message_id,))
                self.clear_audio(message_id, class_id)
        elif unreached:
            # Preserve early feedback and settle the fan-out once.
            with self.store.transaction():
                for device_id in unreached:
                    self.store.run("""UPDATE shout_targets SET terminal='failed'
                                      WHERE message_id=? AND device_id=? AND terminal IS NULL""", (message_id, device_id))
            self.clear_audio(message_id, class_id)

    def record_ack(self, class_id: str, message: dict[str, Any], device_id=None) -> None:
        message_id = message.get("message_id")
        status = message.get("status")
        if not isinstance(message_id, str) or status not in {"received", "displayed", "acknowledged", "failed"}:
            return
        pending = self._broadcasts.get((class_id, message_id))
        if pending is not None:
            pending.discard(device_id)
        timestamp = self.clock()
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
            return
        if status == "acknowledged":
            self.store.run(
                """UPDATE shouts SET status='displayed', acknowledged_at=COALESCE(acknowledged_at, ?),
                   displayed_at=COALESCE(displayed_at, ?), received_at=COALESCE(received_at, ?),
                   status_detail='教室已点击“已知晓”' WHERE id=? AND class_id=?""",
                (timestamp, timestamp, timestamp, message_id, class_id),
            )
        elif status == "displayed":
            self.store.run(
                """UPDATE shouts SET status='displayed', displayed_at=COALESCE(displayed_at, ?), received_at=COALESCE(received_at, ?),
                   status_detail=CASE WHEN acknowledged_at IS NULL THEN ? ELSE status_detail END WHERE id=? AND class_id=?""",
                (timestamp, timestamp, detail, message_id, class_id),
            )
        else:
            self.store.run(
                "UPDATE shouts SET status='failed', status_detail=? WHERE id=? AND class_id=? AND status!='displayed'",
                (detail or "教室端处理失败", message_id, class_id),
            )
        self.clear_audio(message_id, class_id)
