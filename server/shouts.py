"""Teacher notices, classroom playback and the shared history and export scope."""
from __future__ import annotations

import csv
import hashlib
import io
import json
import re
import sqlite3
import uuid
from datetime import datetime
from typing import Any

from aiohttp import web
from permissions import scope_sql
from reading import SHANGHAI
from teacher_capabilities import teacher_action, teacher_manual, teacher_read
from voice_media import audio_response, read_multipart_audio, unlink_audio_files, validate_wav, write_audio_file


def clamp(value: Any, minimum: float, maximum: float, fallback: float) -> float:
    try:
        number = float(value)
        return max(minimum, min(maximum, number))
    except (TypeError, ValueError):
        return fallback


def iso_time(value: Any) -> str:
    if not isinstance(value, int):
        return ""
    return datetime.fromtimestamp(value / 1000, SHANGHAI).isoformat(timespec="seconds")


def alert_level_label(value: Any) -> str:
    return {"info": "普通", "warning": "重要", "urgent": "紧急"}.get(str(value), "重要")


def install_shouts(app, service):
    db = app[service.STORE_KEY]
    room = app[service.ROOMS_KEY]
    audio_root = app[service.AUDIO_ROOT_KEY]
    reply = service.json_response

    @teacher_action('notice.send', '发送班级通知', fields='text alertLevel ttsVolume ttsSpeed displayDurationSec',
                    target='class', confirm=False)
    async def send_shout(request: web.Request) -> web.Response:
        user = service.require_user(request)
        if isinstance(user, web.Response):
            return user
        if request.headers.get("Content-Type", "").lower().startswith("multipart/form-data"):
            body, audio_bytes = await read_multipart_audio(request)
        else:
            body = await service.read_json(request) or {}
            audio_bytes = None
        class_id = str(body.get("classId", ""))
        if not service.can_access_class(db, user, class_id):
            return reply({"error": "没有执行此操作的权限。"}, 403)
        is_audio = audio_bytes is not None
        alert_level = body.get("alertLevel") if body.get("alertLevel") in {"info", "warning", "urgent"} else "warning"
        text = str(body.get("text", "")).strip()
        audio_size: int | None = None
        audio_duration_ms: int | None = None
        if is_audio:
            if alert_level == "info":
                return reply({"error": "语音喊话会播放教师原声，请选择“重要”或“紧急”。"}, 400)
            validation = validate_wav(audio_bytes)
            if validation is None:
                return reply({"error": "语音格式不正确，请使用 0.5 至 30 秒的单声道 WAV 录音。"}, 400)
            audio_duration_ms, audio_size = validation
            text = "语音喊话"
        elif not 1 <= len(text) <= 500:
            return reply({"error": "喊话内容应为 1 至 500 个字符。"}, 400)
        operation = body.get("operationId")
        if operation is not None:
            if not isinstance(operation, str) or not re.fullmatch(r'[a-zA-Z0-9_-]{16,80}', operation):
                return reply({"error": "发送请求编号无效，请重新确认。"}, 400)
            key = (user['id'], class_id, operation)
            digest = service.sha256(json.dumps([
                text, alert_level, body.get('ttsVolume'), body.get('ttsSpeed'),
                body.get('displayDurationSec'), hashlib.sha256(audio_bytes or b'').hexdigest(),
            ]))
            prior = db.one("""SELECT o.digest,o.message_id,s.status,s.status_detail FROM shout_operations o
                            LEFT JOIN shouts s ON s.id=o.message_id
                            WHERE o.sender_id=? AND o.class_id=? AND o.operation_id=?""", key)
            if prior:
                if prior['digest'] != digest or not prior['status']:
                    return reply({'error': '本次发送已处理或内容已变更，请核对通知记录。'}, 409)
                return reply({'id': prior['message_id'], 'status': prior['status'],
                              'detail': prior['status_detail'], 'replayed': True}, 202)
        timestamp = service.now_ms()
        quiet_period = service.active_quiet_period(db, timestamp)
        quiet_acknowledged = body.get("quietAcknowledged") is True or str(body.get("quietAcknowledged", "")).lower() == "true"
        if quiet_period is not None and not quiet_acknowledged:
            return reply({
                "error": "当前是禁言上课时间，请确认后再发送。",
                "code": "quiet_confirmation_required",
                "quietPeriod": quiet_period,
            }, 409)
        quiet_override = int(quiet_period is not None)
        volume = 0 if alert_level == "info" else clamp(body.get("ttsVolume", 1), 0, 1, 1)
        speed = round(clamp(body.get("ttsSpeed", 0), -10, 10, 0))
        duration = round(clamp(body.get("displayDurationSec", 10), 5, 60, 10))
        message_id = str(uuid.uuid4())
        expires_at = timestamp + 30_000
        # Freeze the recipients before broadcasting. A screen can reply during the next send.
        unreached = room.online_device_ids(class_id)
        target_count = len(unreached)
        online = bool(target_count)
        status = "sent" if online else "offline"
        content_type = "audio" if is_audio else "text"
        audio_path: str | None = None
        if is_audio:
            audio_path = f"{message_id}.wav"
            try:
                write_audio_file(db, audio_root, audio_path, audio_bytes)
            except OSError:
                return reply({"error": "语音暂存失败，请稍后重试。"}, 503)
        try:
            with db.transaction():
                db.run(
                    """INSERT INTO shouts(id, class_id, sender_id, sender_name, text, alert_level, tts_volume, tts_speed,
                       display_duration_sec, status, status_detail, created_at, expires_at, content_type, audio_path, audio_size,
                       audio_duration_ms, quiet_override) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                    (message_id, class_id, user["id"], user["displayName"], text, alert_level, volume, speed, duration, status,
                     "已发送到教室实时通道" if online else "教室电脑当前离线", timestamp, expires_at, content_type, audio_path,
                     audio_size, audio_duration_ms, quiet_override),
                )
                if operation:
                    db.run('INSERT INTO shout_operations VALUES(?,?,?,?,?,?)', (*key, digest, message_id, timestamp))
                if is_audio and unreached:
                    for did in unreached:
                        db.run('INSERT INTO shout_targets(message_id,device_id) VALUES(?,?)', (message_id, did))
        except sqlite3.Error:
            unlink_audio_files(db, audio_root, (audio_path,))
            raise
        if not online:
            if is_audio:
                # Offline voice messages are never replayed; remove the temporary file immediately.
                room.delivery.clear_audio(message_id, class_id)
            return reply({"id": message_id, "status": "offline", "detail": "教室电脑当前离线，消息不会在恢复网络后补播。"}, 202)
        payload = {
            "type": "shout", "version": "1.0", "message_id": message_id, "timestamp": timestamp,
            "expires_at": expires_at, "action": "shout", "data": {
                "sender_name": user["displayName"], "text": text, "tts_volume": volume, "tts_speed": speed,
                "display_duration_sec": duration, "alert_level": alert_level, "content_type": content_type,
                "audio_url": f"/api/shouts/{message_id}/audio" if is_audio else None,
                "audio_duration_ms": audio_duration_ms,
            },
        }
        if is_audio:
            room.delivery.schedule_voice_deadline(message_id, class_id, expires_at)
        with room.delivery.track_broadcast(message_id, class_id, unreached):
            await room.broadcast(class_id, payload, unreached=unreached)
        delivered = target_count - len(unreached)
        room.delivery.finish_broadcast(message_id, class_id, delivered, unreached if is_audio else None)
        if delivered < 1:
            return reply({"id": message_id, "status": "offline", "detail": "教室连接刚刚断开。"}, 202)
        return reply({"id": message_id, "status": "sent"}, 202)

    @teacher_manual('通知原声需要教室设备凭证并返回原始音频流，由已绑定的教室播放器播放。')
    async def shout_audio(request: web.Request) -> web.StreamResponse:
        device = service.authenticate_device(request)
        if not device:
            return reply({"error": "教室身份验证失败。"}, 401)
        message_id = request.match_info["message_id"]
        row = db.one(
            """SELECT audio_path, content_type FROM shouts WHERE id=? AND class_id=? AND expires_at>?
               AND EXISTS (SELECT 1 FROM shout_targets t WHERE t.message_id=shouts.id AND t.device_id=?)""",
            (message_id, device["class_id"], service.now_ms(), device["id"]),
        )
        if not row or row["content_type"] != "audio" or not row["audio_path"]:
            return reply({"error": "语音不存在或已经清理。"}, 404)
        return audio_response(audio_root, str(row["audio_path"]), reply)

    def history_query(request: web.Request) -> tuple[str, tuple[Any, ...]] | web.Response:
        user = service.require_user(request)
        if isinstance(user, web.Response):
            return user
        class_id = request.query.get("classId", "")
        if class_id and not service.can_access_class(db, user, class_id, include_disabled=True):
            return reply({"error": "没有执行此操作的权限。"}, 403)
        clause, args = scope_sql(user, 's.class_id')
        if class_id:
            return f"WHERE s.class_id=? AND {clause}", (class_id, *args)
        return f"WHERE {clause}", args

    @teacher_read('history', '查看通知记录', fields='classId limit offset')
    async def list_history(request: web.Request) -> web.Response:
        query = history_query(request)
        if isinstance(query, web.Response):
            return query
        suffix, params = query
        limit = round(clamp(request.query.get("limit", 50), 1, 200, 50))
        offset = round(clamp(request.query.get("offset", 0), 0, 100_000, 0))
        rows = db.all(
            f"""SELECT s.id, s.class_id, c.name class_name, s.sender_name, s.text, s.alert_level, s.status,
                s.status_detail, s.created_at, s.received_at, s.displayed_at, s.acknowledged_at, s.content_type,
                s.audio_duration_ms, s.quiet_override,
                EXISTS(SELECT 1 FROM shout_targets t WHERE t.message_id=s.id AND t.terminal IS NULL) AS delivery_pending
                FROM shouts s JOIN classes c ON c.id=s.class_id {suffix}
                ORDER BY s.created_at DESC LIMIT ? OFFSET ?""",
            (*params, limit + 1, offset),
        )
        return reply({"history": rows[:limit], "hasMore": len(rows) > limit, "offset": offset})

    @teacher_action('history.export', '导出通知记录', fields='classId', confirm=False, workflow='download')
    async def export_history(request: web.Request) -> web.Response:
        query = history_query(request)
        if isinstance(query, web.Response):
            return query
        suffix, params = query
        rows = db.all(
            f"""SELECT c.name class_name, s.sender_name, s.text, s.alert_level, s.status, s.status_detail, s.created_at,
                s.received_at, s.displayed_at, s.acknowledged_at, s.content_type, s.audio_duration_ms, s.quiet_override
                FROM shouts s JOIN classes c ON c.id=s.class_id {suffix}
                ORDER BY s.created_at DESC LIMIT 10000""",
            params,
        )
        output = io.StringIO()
        writer = csv.writer(output)
        writer.writerow(["班级", "发送教师", "通知级别", "禁言时段确认发送", "内容类型", "时长（秒）", "喊话内容", "状态", "状态说明", "发送时间", "收到时间", "展示时间", "人工知晓时间"])
        for row in rows:
            writer.writerow([
                row["class_name"], row["sender_name"], alert_level_label(row["alert_level"]),
                "是" if row["quiet_override"] else "否",
                "语音" if row["content_type"] == "audio" else "文字",
                round((row["audio_duration_ms"] or 0) / 1000, 1) if row["content_type"] == "audio" else "",
                row["text"], row["status"], row["status_detail"],
                iso_time(row["created_at"]), iso_time(row["received_at"]), iso_time(row["displayed_at"]),
                iso_time(row["acknowledged_at"]),
            ])
        return web.Response(
            body=("\ufeff" + output.getvalue()).encode("utf-8"),
            headers={"Content-Type": "text/csv; charset=utf-8", "Content-Disposition": f'attachment; filename="shout-history-{service.now_ms()}.csv"'},
        )

    @teacher_action('history.delete', '删除通知记录', target='history', impact='将删除指定通知记录。')
    async def delete_history(request: web.Request) -> web.Response:
        user = service.require_user(request)
        if isinstance(user, web.Response):
            return user
        message_id = request.match_info["message_id"]
        with db.transaction():
            row = db.one("SELECT class_id, audio_path FROM shouts WHERE id=?", (message_id,))
            if not row:
                return reply({"error": "喊话记录不存在或已经删除。"}, 404)
            if not service.can_access_class(db, user, row["class_id"], include_disabled=True):
                return reply({"error": "没有执行此操作的权限。"}, 403)
            db.run("DELETE FROM shouts WHERE id=?", (message_id,))
            service.audit(db, user["id"], "history.delete", "shout", message_id, json.dumps({"classId": row["class_id"]}))
        room.delivery.cancel_voice_deadline(message_id)
        unlink_audio_files(db, audio_root, (row["audio_path"],))
        return reply({"deleted": True, "id": message_id})

    app.router.add_post("/api/shouts", send_shout)
    app.router.add_get("/api/shouts/{message_id}/audio", shout_audio)
    app.router.add_get("/api/history", list_history)
    app.router.add_get("/api/history/export", export_history)
    app.router.add_delete("/api/history/{message_id}", delete_history)
