"""Shared WAV input, file serving and retention for notices and classroom messages."""
from __future__ import annotations

import io
import logging
import os
import re
import sqlite3
import stat
import wave
from collections.abc import Iterable
from pathlib import Path
from typing import TYPE_CHECKING

from aiohttp import web

if TYPE_CHECKING:
    from school_store import Store


MAX_AUDIO_BYTES = 4 * 1024 * 1024
MAX_AUDIO_DURATION_MS = 30_000
MIN_AUDIO_DURATION_MS = 500
AUDIO_FILENAME = re.compile(r"(?:classroom/)?(?:preview-)?[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.wav")


def plain_media_path(path: Path, *, directory: bool = False) -> bool:
    info = path.lstat()
    expected_type = stat.S_ISDIR if directory else stat.S_ISREG
    return expected_type(info.st_mode) and not (getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def unlink_audio_files(db: Store, root: Path, paths: Iterable[str | None]) -> None:
    candidates = {path for path in paths if isinstance(path, str) and AUDIO_FILENAME.fullmatch(path)}
    if not candidates or db.db.in_transaction:
        return
    logger = logging.getLogger("iceclass")
    try:
        if not plain_media_path(root, directory=True):
            return
        rows = db.all("""SELECT audio_path FROM shouts WHERE audio_path IS NOT NULL
                         UNION ALL SELECT audio_path FROM classroom_voice_messages WHERE audio_path IS NOT NULL""")
        referenced = {os.path.normcase(os.path.abspath(root / row["audio_path"])) for row in rows
                      if isinstance(row["audio_path"], str)}
    except FileNotFoundError:
        return
    except (OSError, sqlite3.Error):
        logger.exception("Could not check audio files for cleanup")
        return
    for relative in candidates:
        target = root / relative
        if os.path.normcase(os.path.abspath(target)) in referenced:
            continue
        try:
            if target.parent != root and not plain_media_path(target.parent, directory=True):
                continue
            if plain_media_path(target):
                target.unlink(missing_ok=True)
        except FileNotFoundError:
            continue
        except OSError:
            logger.warning("Could not remove audio file: %s", target.name)


def sweep_audio_files(db: Store, root: Path) -> None:
    # Uploads write and register audio without yielding to this sweep.
    paths = []
    try:
        if not plain_media_path(root, directory=True):
            return
        paths.extend(path.name for path in root.iterdir())
        classroom = root / "classroom"
        if plain_media_path(classroom, directory=True):
            paths.extend("classroom/" + path.name for path in classroom.iterdir())
    except FileNotFoundError:
        pass
    unlink_audio_files(db, root, paths)


def write_audio_file(db: Store, root: Path, relative: str, contents: bytes) -> None:
    root.mkdir(parents=True, exist_ok=True)
    if not plain_media_path(root, directory=True):
        raise OSError("Invalid audio storage directory")
    target = root / relative
    if target.parent != root:
        target.parent.mkdir(exist_ok=True)
        if not plain_media_path(target.parent, directory=True):
            raise OSError("Invalid classroom audio storage directory")
    created = False
    try:
        with target.open("xb") as output:
            created = True
            output.write(contents)
    except OSError:
        if created:
            unlink_audio_files(db, root, (relative,))
        raise


def validate_wav(data: bytes) -> tuple[int, int] | None:
    if len(data) < 44 or len(data) > MAX_AUDIO_BYTES:
        return None
    try:
        with wave.open(io.BytesIO(data), "rb") as wav:
            channels = wav.getnchannels()
            sample_width = wav.getsampwidth()
            sample_rate = wav.getframerate()
            frames = wav.getnframes()
            duration_ms = round(frames * 1000 / sample_rate) if sample_rate else 0
            if channels != 1 or sample_width != 2 or sample_rate not in {8000, 16000, 22050, 44100, 48000}:
                return None
            if not MIN_AUDIO_DURATION_MS <= duration_ms <= MAX_AUDIO_DURATION_MS:
                return None
            return duration_ms, len(data)
    except (wave.Error, EOFError, ValueError):
        return None


async def read_multipart_audio(request: web.Request) -> tuple[dict[str, str], bytes | None]:
    fields: dict[str, str] = {}
    audio: bytes | None = None
    reader = await request.multipart()
    while True:
        part = await reader.next()
        if part is None:
            break
        if part.name == "audio":
            chunks: list[bytes] = []
            total = 0
            while True:
                chunk = await part.read_chunk(size=64 * 1024)
                if not chunk:
                    break
                total += len(chunk)
                if total > MAX_AUDIO_BYTES:
                    raise web.HTTPRequestEntityTooLarge(max_size=MAX_AUDIO_BYTES, actual_size=total)
                chunks.append(chunk)
            audio = b"".join(chunks)
        elif part.name:
            fields[part.name] = (await part.text()).strip()
    return fields, audio


def audio_response(audio_root: Path, relative: str, reply) -> web.StreamResponse:
    target = (audio_root / relative).resolve()
    if audio_root.resolve() not in target.parents or not target.is_file():
        return reply({"error": "语音文件不存在或已经清理。"}, 404)
    return web.FileResponse(target, headers={"Content-Type": "audio/wav", "Cache-Control": "no-store"})
