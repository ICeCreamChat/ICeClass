"""Class and school enrollment, recovery and administrative device binding."""
from __future__ import annotations

import json
import re
import secrets
import sqlite3
import uuid
from collections import Counter
from contextlib import suppress

from aiohttp import web
from management import check_enrollment_limit, check_school_code, device_summary, record_computer_info
from permissions import MANAGER_ROLES, scope_sql
from schools import DEFAULT_SCHOOL, PLATFORM_KEY, token_school
from teacher_capabilities import teacher_action, teacher_read


def rotate_binding(db, device_id, timestamp):
    db.run('UPDATE devices SET binding_version=binding_version+1 WHERE id=?', (device_id,))
    db.run('UPDATE reading_offline_contexts SET closed_at=? WHERE device_id=? AND closed_at IS NULL',
           (timestamp, device_id))
    for table in ('reading_launches', 'reading_browser_sessions', 'reading_sync_state', 'island_delivery',
                  'enrollment_receipts'):
        db.run(f'DELETE FROM {table} WHERE device_id=?', (device_id,))


def install_device_bindings(app, service):
    db = app[service.STORE_KEY]
    room = app[service.ROOMS_KEY]
    reply = service.json_response
    sha256 = service.sha256

    @teacher_action('enrollment.class.create', '生成班级绑定码', target='class',
                    roles=tuple(sorted(MANAGER_ROLES)), workflow='private-result',
                    impact='将生成有效期为 15 分钟的班级绑定码；绑定码仅在本人界面显示。')
    async def enrollment_code(request: web.Request) -> web.Response:
        user = service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        class_id = request.match_info["class_id"]
        if not service.can_access_class(db, user, class_id):
            return reply({'error': '没有此班级的管理权限。'}, 403)
        target = db.one("SELECT name FROM classes WHERE id=? AND enabled=1", (class_id,))
        if not target:
            return reply({"error": "班级不存在或已停用。"}, 404)
        alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
        platform = request.app[PLATFORM_KEY]
        while True:
            code = "".join(secrets.choice(alphabet) for _ in range(8))
            if platform.available_bind_code(code, single_use=True):
                break
        shown = f"{code[:4]}-{code[4:]}"
        timestamp = service.now_ms()
        db.run(
            "INSERT INTO enrollment_codes(code_hash, class_id, expires_at, created_by, created_at) VALUES (?, ?, ?, ?, ?)",
            (sha256(code), class_id, timestamp + 900_000, user["id"], timestamp),
        )
        return reply({"code": shown, "className": target["name"], "expiresAt": timestamp + 900_000})

    def enrollment_token(proof, device_id):
        # Derive a repeatable credential without persisting either secret in plaintext.
        value = sha256(f'ICeClass/enrollment/{db.school_code}/{device_id}/{proof}')
        return value if db.school_code == DEFAULT_SCHOOL else f'{db.school_code}.{value}'

    async def enroll_device(request: web.Request) -> web.Response:
        body = await service.read_json(request) or {}
        code = service.normalize_code(body.get("code"))
        proof = body.get('enrollmentProof')
        if proof is not None and (not isinstance(proof, str) or not re.fullmatch('[0-9a-f]{64}', proof)):
            return reply({'error': '请使用本机保存的绑定核对信息。'}, 400)
        if proof:
            intent = sha256(json.dumps([code, body.get('classId'), body.get('replaceDeviceId'),
                                        request.headers.get('Authorization', '')]))
            receipt = db.one("""SELECT r.*,d.token_hash,d.enabled,d.deleted_at,d.class_id,d.binding_version,
                                c.name class_name,c.enabled class_enabled FROM enrollment_receipts r
                                JOIN devices d ON d.id=r.device_id JOIN classes c ON c.id=d.class_id
                                WHERE r.proof_hash=?""", (sha256(proof),))
            if receipt:
                token = enrollment_token(proof, receipt['device_id'])
                if (receipt['expires_at'] <= service.now_ms() or not receipt['enabled'] or receipt['deleted_at'] is not None
                        or not receipt['class_enabled'] or receipt['token_hash'] != sha256(token)
                        or (body.get('recoverOnly') is not True and receipt['intent_hash'] != intent)):
                    return reply({'error': '绑定结果已变化，请联系管理员核对设备。'}, 409)
                return reply({'deviceId': receipt['device_id'], 'deviceToken': token,
                              'bindingVersion': receipt['binding_version'], 'classId': receipt['class_id'],
                              'className': receipt['class_name']})
        if body.get('recoverOnly') is True:
            return reply({'error': '未找到有效绑定结果，请核对设备后再使用绑定码。'}, 404)
        device_name = str(body.get("deviceName", "")).strip()[:80] or "教室电脑"
        if not code:
            return reply({"error": "请输入绑定码。"}, 400)
        school_class_id = body.get("classId")
        denied = (check_school_code(request, service, code) if school_class_id is not None
                  else check_enrollment_limit(request, service))
        if denied is not None:
            return denied
        timestamp = service.now_ms()
        code_hash = sha256(code)
        token = db.issue_token()
        device_id = str(uuid.uuid4())
        previous = None
        try:
            db.run("BEGIN IMMEDIATE")
            replacement = body.get('replaceDeviceId')
            if replacement is not None:
                authorization = request.headers.get('Authorization', '')
                previous_token = authorization[7:] if authorization.startswith('Bearer ') else ''
                if previous_token and token_school(previous_token) != db.school_code:
                    db.run('ROLLBACK')
                    return reply({'error': '原设备与绑定码属于不同学校，请核对学校。',
                                  'schoolCode': db.school_code}, 403)
                previous = db.one('SELECT id,class_id,enabled FROM devices WHERE id=? AND token_hash=? AND deleted_at IS NULL',
                                  (str(replacement), sha256(previous_token) if previous_token else ''))
                if not previous or not previous['enabled']:
                    db.run('ROLLBACK')
                    return reply({'error': '原设备身份无效或已被管理员停用。'}, 403)
                device_id = previous['id']
            row = (db.one("SELECT id class_id, name class_name FROM classes WHERE id=? AND enabled=1", (str(school_class_id),))
                   if school_class_id is not None else db.one(
                       """SELECT e.class_id, c.name class_name FROM enrollment_codes e JOIN classes c ON c.id=e.class_id
                          WHERE e.code_hash=? AND e.expires_at>? AND c.enabled=1""", (code_hash, timestamp)))
            if not row:
                db.run("ROLLBACK")
                if school_class_id is None:
                    check_enrollment_limit(request, service, failed=True)
                return reply({"error": "绑定码无效或已过期。"}, 404)
            deleted = (db.run("DELETE FROM enrollment_codes WHERE code_hash=? AND expires_at>?", (code_hash, timestamp))
                       if school_class_id is None else None)
            if deleted is not None and deleted.rowcount != 1:
                db.run("ROLLBACK")
                return reply({"error": "绑定码已被使用，请重新生成。"}, 409)
            if proof:
                token = enrollment_token(proof, device_id)
            if previous:
                db.run('UPDATE devices SET class_id=?,name=?,token_hash=?,verified_at=NULL,updated_at=? WHERE id=?',
                       (row['class_id'], device_name, sha256(token), timestamp, device_id))
                rotate_binding(db, device_id, service.now_ms())
            else:
                db.run(
                    "INSERT INTO devices(id, class_id, name, token_hash, enabled, created_at, updated_at) VALUES (?, ?, ?, ?, 1, ?, ?)",
                    (device_id, row["class_id"], device_name, sha256(token), timestamp, timestamp),
                )
            if proof:
                db.run('INSERT INTO enrollment_receipts VALUES(?,?,?,?)',
                       (sha256(proof), intent, device_id, timestamp + 86_400_000))
            version = db.one('SELECT binding_version FROM devices WHERE id=?', (device_id,))['binding_version']
            record_computer_info(db, device_id, body.get('computer'), timestamp)
            db.run("COMMIT")
        except Exception:
            with suppress(sqlite3.Error):
                db.run("ROLLBACK")
            raise
        if previous:
            await room.disconnect_device(previous['class_id'], device_id)
        return reply({"deviceId": device_id, "deviceToken": token, "bindingVersion": version, "classId": row["class_id"], "className": row["class_name"]})

    @teacher_read('device.bindings', '查看设备绑定', roles=tuple(sorted(MANAGER_ROLES)))
    async def list_devices(request: web.Request) -> web.Response:
        user = service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        clause, args = scope_sql(user)
        rows = db.all(
            f"""SELECT d.id, d.class_id, c.name class_name, d.name, d.enabled, d.last_seen_at, d.created_at,
                d.computer_name,d.os_version,d.local_addresses,d.identity_seen_at,d.binding_note,d.verified_at
                FROM devices d JOIN classes c ON c.id=d.class_id
                WHERE d.deleted_at IS NULL AND {clause} ORDER BY c.name, d.created_at DESC""", args,
        )
        rows.sort(key=lambda row: (*service.class_sort_key(row['class_name']), -int(row['created_at'] or 0)))
        counts = Counter(row['class_id'] for row in rows if row['enabled'])
        for row in rows:
            device_summary(row, room, counts)
        return reply({"devices": rows})

    @teacher_action('device.update', '修改设备绑定', fields='name classId enabled note verified', target='device',
                    roles=tuple(sorted(MANAGER_ROLES)), impact='改绑或停用会影响这台教室电脑的连接。')
    async def update_device(request: web.Request) -> web.Response:
        user = service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        body = await service.read_json(request) or {}
        if not any(key in body for key in ('enabled', 'classId', 'name', 'note', 'verified')):
            return reply({"error": "请选择需要修改的设备信息。"}, 400)
        for key in ('enabled', 'verified'):
            if key in body and not isinstance(body[key], bool):
                return reply({"error": "设备状态不正确。"}, 400)
        device_id = request.match_info["device_id"]
        device = db.one("SELECT id,class_id,name,enabled,binding_note,verified_at FROM devices WHERE id=? AND deleted_at IS NULL", (device_id,))
        if not device:
            return reply({"error": "设备不存在。"}, 404)
        if not service.can_access_class(db, user, device['class_id'], include_disabled=True):
            return reply({'error': '没有此设备的管理权限。'}, 403)
        cid = body.get('classId', device['class_id'])
        if not isinstance(cid, str) or (cid != device['class_id'] and not db.one('SELECT id FROM classes WHERE id=? AND enabled=1', (cid,))):
            return reply({'error': '请选择启用的目标班级。'}, 400)
        if not service.can_access_class(db, user, cid, include_disabled=True):
            return reply({'error': '没有目标班级的管理权限。'}, 403)
        name, note = body.get('name', device['name']), body.get('note', device['binding_note'])
        if not isinstance(name, str) or not 1 <= len(name.strip()) <= 80 or not isinstance(note, str) or len(note.strip()) > 120:
            return reply({'error': '设备名称应为 1 至 80 个字符，位置备注最多 120 个字符。'}, 400)
        verified = device['verified_at'] if cid == device['class_id'] else None
        if 'verified' in body:
            verified = service.now_ms() if body['verified'] else None
        enabled = int(body.get('enabled', bool(device['enabled'])))
        with db.transaction():
            db.run('UPDATE devices SET class_id=?,name=?,binding_note=?,verified_at=?,enabled=?,updated_at=? WHERE id=?',
                   (cid, name.strip(), note.strip(), verified, enabled, service.now_ms(), device_id))
            if cid != device['class_id']:
                rotate_binding(db, device_id, service.now_ms())
            service.audit(db, user['id'], 'device.update', 'device', device_id,
                  json.dumps({'previousClassId': device['class_id'], 'classId': cid, 'name': name.strip(), 'enabled': bool(enabled), 'verified': bool(verified)}, ensure_ascii=False))
        if not enabled or cid != device['class_id']:
            await room.disconnect_device(device["class_id"], device_id)
        elif name.strip() != device['name']:
            class_name = db.one('SELECT name FROM classes WHERE id=?', (cid,))['name']
            for ws, did in list(room.sockets.get(cid, {}).items()):
                if did == device_id and not ws.closed:
                    await ws.send_json({'type': 'binding_updated', 'classId': cid, 'className': class_name, 'deviceName': name.strip()})
        return reply({"ok": True})

    app.router.add_post("/api/device/enroll", enroll_device)
    app.router.add_post("/api/classes/{class_id}/enrollment-code", enrollment_code)
    app.router.add_get("/api/devices", list_devices)
    app.router.add_patch("/api/devices/{device_id}", update_device)
