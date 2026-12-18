"""Voice messages from a bound classroom to its authorized staff."""
from __future__ import annotations

import json
import sqlite3
import uuid
from typing import Any

from aiohttp import web
from permissions import director_scope_sql, scope_sql
from teacher_capabilities import teacher_action, teacher_manual, teacher_read
from voice_media import audio_response, read_multipart_audio, unlink_audio_files, validate_wav, write_audio_file


CLASSROOM_VOICE_TTL_MS = 30 * 60_000
CLASSROOM_VOICE_RATE_WINDOW_MS = 60_000
CLASSROOM_VOICE_RATE_LIMIT = 3


def cleanup_classroom_voice(db, timestamp):
    db.run(
        f"""UPDATE classroom_voice_messages AS m SET audio_path=NULL
           WHERE m.audio_path IS NOT NULL AND (
               m.expires_at<=? OR NOT EXISTS (
                   SELECT 1 FROM users u
                   WHERE u.enabled=1 AND u.deleted_at IS NULL AND (u.role IN ('principal','superadmin')
                     OR (u.role='director' AND {director_scope_sql('m.class_id')})
                     OR (u.role='grade_leader' AND EXISTS (SELECT 1 FROM classes c JOIN user_grades ug ON ug.grade=managed_class_grade(c.name,c.grade) WHERE c.id=m.class_id AND ug.user_id=u.id))
                     OR (u.role='teacher' AND EXISTS (
                       SELECT 1 FROM teacher_classes tc WHERE tc.user_id=u.id AND tc.class_id=m.class_id)))
                     AND NOT EXISTS (
                         SELECT 1 FROM classroom_voice_receipts r
                         WHERE r.message_id=m.id AND r.user_id=u.id
                     )
               )
           )""",
        (timestamp,),
    )
    db.run("DELETE FROM classroom_voice_messages WHERE expires_at<=? AND audio_path IS NULL", (timestamp,))


def install_classroom_voice(app, service):
    db = app[service.STORE_KEY]
    audio_root = app[service.AUDIO_ROOT_KEY]
    reply = service.json_response

    @teacher_manual('教室来音需要设备凭证和现场录制的 WAV 音频，由教室端录音界面上传。')
    async def upload_classroom_voice(request: web.Request) -> web.Response:
        device = service.bound_device(request)
        if not device:
            return reply({"error": "班级绑定已变更或失效，请更新教室端、重连并核对班级后重新录音。"}, 401)
        if not request.headers.get("Content-Type", "").lower().startswith("multipart/form-data"):
            return reply({"error": "请上传录音文件。"}, 400)
        try:
            _, audio_bytes = await read_multipart_audio(request)
        except web.HTTPRequestEntityTooLarge:
            return reply({"error": "录音文件不能超过 4 MB。"}, 413)
        if audio_bytes is None:
            return reply({"error": "没有收到录音文件。"}, 400)
        validation = validate_wav(audio_bytes)
        if validation is None:
            return reply({"error": "录音格式不正确，请使用 0.5 至 30 秒的单声道 WAV 录音。"}, 400)
        if service.authenticate_device(request) != device:
            return reply({"error": "教室身份验证失败。"}, 401)
        timestamp = service.now_ms()
        recent = db.one(
            "SELECT COUNT(*) count FROM classroom_voice_messages WHERE device_id=? AND created_at>?",
            (device["id"], timestamp - CLASSROOM_VOICE_RATE_WINDOW_MS),
        )
        if int(recent["count"] if recent else 0) >= CLASSROOM_VOICE_RATE_LIMIT:
            return reply({"error": "发送太频繁，请稍后再试。"}, 429)
        duration_ms, audio_size = validation
        message_id = str(uuid.uuid4())
        relative_path = f"classroom/{message_id}.wav"
        try:
            write_audio_file(db, audio_root, relative_path, audio_bytes)
        except OSError:
            return reply({"error": "录音暂存失败，请稍后重试。"}, 503)
        try:
            db.run(
                """INSERT INTO classroom_voice_messages(id, class_id, device_id, audio_path, audio_size,
                   audio_duration_ms, created_at, expires_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)""",
                (message_id, device["class_id"], device["id"], relative_path, audio_size, duration_ms, timestamp, timestamp + CLASSROOM_VOICE_TTL_MS),
            )
        except sqlite3.Error:
            unlink_audio_files(db, audio_root, (relative_path,))
            raise
        return reply({"id": message_id, "status": "sent", "durationMs": duration_ms}, 202)

    @teacher_read('voice', '查看教室来音记录', fields='classId', head_only=True)
    async def list_classroom_voice(request: web.Request) -> web.Response:
        user = service.require_user(request)
        if isinstance(user, web.Response):
            return user
        class_id = request.query.get("classId", "")
        if class_id and not service.can_access_class(db, user, class_id, include_disabled=True, include_teaching=False):
            return reply({"error": "没有执行此操作的权限。"}, 403)
        conditions = ["m.expires_at>?", "m.audio_path IS NOT NULL"]
        params: list[Any] = [service.now_ms()]
        if class_id:
            conditions.append("m.class_id=?")
            params.append(class_id)
        clause, args = scope_sql(user, 'm.class_id', include_teaching=False)
        conditions.append(clause)
        params.extend(args)
        where = " AND ".join(conditions)
        rows = db.all(
            f"""SELECT m.id, m.class_id, c.name class_name, m.audio_duration_ms, m.created_at,
                   EXISTS (SELECT 1 FROM classroom_voice_receipts r WHERE r.message_id=m.id AND r.user_id=?) played_by_me
                   FROM classroom_voice_messages m JOIN classes c ON c.id=m.class_id
                   WHERE {where} ORDER BY m.created_at DESC LIMIT 100""",
            (user["id"], *params),
        )
        for row in rows:
            row["played_by_me"] = bool(row["played_by_me"])
            row["audio_url"] = f"/api/classroom-voice/{row['id']}/audio"
        return reply({"messages": rows})

    @teacher_manual('来音包含原始音频，需要有本班管理权限的本人在来音界面收听。')
    async def classroom_voice_audio(request: web.Request) -> web.StreamResponse:
        user = service.require_user(request)
        if isinstance(user, web.Response):
            return user
        message_id = request.match_info["message_id"]
        row = db.one(
            "SELECT id, class_id, audio_path FROM classroom_voice_messages WHERE id=? AND expires_at>?",
            (message_id, service.now_ms()),
        )
        if not row or not row["audio_path"] or not service.can_access_class(db, user, row["class_id"], include_disabled=True, include_teaching=False):
            return reply({"error": "语音不存在、已清理或无权播放。"}, 404)
        return audio_response(audio_root, str(row["audio_path"]), reply)

    @teacher_manual('来音播放或转写成功后由收听端本人确认，不代为标记已听。')
    async def classroom_voice_played(request):
        user = service.require_user(request)
        if isinstance(user, web.Response):
            return user
        message_id = request.match_info["message_id"]
        row = db.one("SELECT class_id FROM classroom_voice_messages WHERE id=? AND expires_at>?",
                     (message_id, service.now_ms()))
        if not row or not service.can_access_class(db, user, row['class_id'], include_disabled=True, include_teaching=False):
            return reply({"error": "来音已过期或无权确认。"}, 404)
        db.run("INSERT OR IGNORE INTO classroom_voice_receipts(message_id, user_id, played_at) VALUES (?, ?, ?)",
               (message_id, user["id"], service.now_ms()))
        return reply({"ok": True})

    @teacher_action('voice.delete', '删除来音', target='voice', head_only=True,
                    impact='将删除指定来音和音频文件。')
    async def delete_classroom_voice(request: web.Request) -> web.Response:
        user = service.require_user(request)
        if isinstance(user, web.Response):
            return user
        message_id = request.match_info["message_id"]
        with db.transaction():
            row = db.one("SELECT class_id, audio_path FROM classroom_voice_messages WHERE id=?", (message_id,))
            if not row:
                return reply({"error": "语音留言不存在或已经删除。"}, 404)
            if not service.can_access_class(db, user, row["class_id"], include_disabled=True, include_teaching=False):
                return reply({"error": "没有执行此操作的权限。"}, 403)
            db.run("DELETE FROM classroom_voice_messages WHERE id=?", (message_id,))
            service.audit(db, user["id"], "classroom_voice.delete", "classroom_voice", message_id, json.dumps({"classId": row["class_id"]}))
        unlink_audio_files(db, audio_root, (row["audio_path"],))
        return reply({"deleted": True, "id": message_id})

    app.router.add_post("/api/classroom-voice", upload_classroom_voice)
    app.router.add_get("/api/classroom-voice", list_classroom_voice)
    app.router.add_get("/api/classroom-voice/{message_id}/audio", classroom_voice_audio)
    app.router.add_post("/api/classroom-voice/{message_id}/played", classroom_voice_played)
    app.router.add_delete("/api/classroom-voice/{message_id}", delete_classroom_voice)
