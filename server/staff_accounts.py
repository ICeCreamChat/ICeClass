"""School staff directory, role assignments and account maintenance."""
from __future__ import annotations

import asyncio
import json
import re
import sqlite3
import uuid
from collections import defaultdict

from aiohttp import web
from permissions import (MANAGER_ROLES, SCHOOL_ROLES, STAFF_ROLES, can_manage_grade, can_manage_user,
                         capabilities, class_ids, managed_roles, normalize_grade as normalize_class_grade)
from teacher_capabilities import teacher_action, teacher_read


USERNAME_RE = re.compile(r"^[A-Za-z0-9_.@-]{3,64}$")


def staff_directory(db, actor, sort_key):
    teachers = db.all("""SELECT u.id,u.username,u.display_name,u.role,u.enabled,u.created_at,g.grade
                         FROM users u LEFT JOIN user_grades g ON g.user_id=u.id
                         WHERE u.role!='superadmin' AND u.deleted_at IS NULL ORDER BY u.username""")
    classes = db.all("""SELECT id,name,enabled,grade,managed_class_grade(name,grade) AS managedGrade
                        FROM classes ORDER BY name""")
    classes.sort(key=lambda row: sort_key(row['name']))
    by_id = {row['id']: row for row in classes}
    brief = {cid: {key: row[key] for key in ('id', 'name', 'enabled')} for cid, row in by_id.items()}

    def assignments(table):
        result = defaultdict(set)
        for row in db.all(f'SELECT user_id,class_id FROM {table}'):
            if row['class_id'] in by_id:
                result[row['user_id']].add(row['class_id'])
        return result

    heads = assignments('teacher_classes')
    teaching = assignments('teaching_classes')
    # Keep this snapshot local to the request. Mutations always read live permissions.
    scopes = {}
    management_scopes = {}
    for teacher in teachers:
        tid, role = teacher['id'], teacher['role']
        if role == 'teacher':
            scopes[tid] = heads[tid] | teaching[tid]
        elif role == 'subject_teacher':
            scopes[tid] = teaching[tid]
        else:
            key = (role, teacher['grade'])
            if key not in management_scopes:
                management_scopes[key] = class_ids(db, teacher)
            scopes[tid] = management_scopes[key]

    order = {cid: index for index, cid in enumerate(by_id)}
    visible = []
    for teacher in teachers:
        tid = teacher['id']
        editable = can_manage_user(db, actor, teacher, scopes=scopes)
        if not editable and tid != actor['id']:
            continue
        teacher['classes'] = [by_id[cid] for cid in sorted(scopes[tid], key=order.__getitem__)]
        teacher['headClasses'] = [brief[cid] for cid in sorted(heads[tid], key=order.__getitem__)]
        teacher['teachingClasses'] = [brief[cid] for cid in sorted(teaching[tid], key=order.__getitem__)]
        teacher['canManage'] = editable
        visible.append(teacher)
    return visible


def staff_assignment(db, actor, role, body, existing=None):
    if role not in managed_roles(actor):
        raise PermissionError('不能创建或授予此身份。')
    if role == 'grade_leader':
        grade = body.get('grade')
        if grade is None and existing and existing['role'] == role:
            grade = (db.one('SELECT grade FROM user_grades WHERE user_id=?', (existing['id'],)) or {}).get('grade')
        grade = normalize_class_grade(grade)
        if not grade:
            raise ValueError('请为年级部选择负责年级。')
        if not can_manage_grade(db, actor, grade):
            raise PermissionError('不能授权其他年级。')
        return [], [], grade
    if role not in {'teacher', 'subject_teacher'}:
        return [], [], None

    def assignments(key, table, legacy=False, preserve=True):
        requested = body.get(key, body.get('classIds') if legacy else None)
        if requested is None:
            requested = [r['class_id'] for r in db.all(f'SELECT class_id FROM {table} WHERE user_id=?', (existing['id'],))] if existing and preserve else []
        if not isinstance(requested, list) or len(requested) > 200 or any(not isinstance(cid, str) for cid in requested):
            raise ValueError('班级授权格式不正确。')
        if key in body and legacy and 'classIds' in body and body['classIds'] != requested:
            raise ValueError('班级授权字段不一致，请刷新后重试。')
        return list(dict.fromkeys(requested))

    heads = assignments('headClassIds', 'teacher_classes', legacy=role == 'teacher', preserve=role == 'teacher')
    teaching = assignments('teachingClassIds', 'teaching_classes', legacy=role == 'subject_teacher')
    if role == 'subject_teacher' and heads:
        raise ValueError('任课老师不能分配带班班级。')
    assigned = set(heads) | set(teaching)
    if any(not db.one('SELECT id FROM classes WHERE id=?', (cid,)) for cid in assigned):
        raise ValueError('有班级已不存在，请刷新后重试。')
    if actor['role'] not in SCHOOL_ROLES and (not assigned or not assigned.issubset(class_ids(db, actor))):
        raise PermissionError('只能授权本人管理范围内的班级。')
    return heads, teaching, None


def save_staff_assignment(db, teacher_id, heads, teaching, grade):
    for table, assigned in (('teacher_classes', heads), ('teaching_classes', teaching)):
        db.run(f'DELETE FROM {table} WHERE user_id=?', (teacher_id,))
        for cid in assigned:
            db.run(f'INSERT INTO {table}(user_id,class_id) VALUES(?,?)', (teacher_id, cid))
    db.run('DELETE FROM user_grades WHERE user_id=?', (teacher_id,))
    if grade:
        db.run('INSERT INTO user_grades(user_id,grade) VALUES(?,?)', (teacher_id, grade))


class StaffAccounts:
    def __init__(self, app, service):
        self.service = service
        self.db = app[service.STORE_KEY]
        self.reply = service.json_response

    @teacher_read('users', '查看账号与授权', roles=tuple(sorted(MANAGER_ROLES)))
    async def list_teachers(self, request: web.Request) -> web.Response:
        user = self.service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        return self.reply({'teachers': staff_directory(self.db, user, self.service.class_sort_key),
                           'assignableRoles': capabilities(user)['assignableRoles']})

    @teacher_action('user.create', '创建账号',
                    fields='username displayName role classIds headClassIds teachingClassIds grade',
                    roles=tuple(sorted(MANAGER_ROLES)), impact='请在确认时填写初始密码；密码不会交给班班。')
    async def create_teacher(self, request: web.Request) -> web.Response:
        user = self.service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        body = await self.service.read_json(request) or {}
        username = str(body.get("username", "")).strip()
        display_name = str(body.get("displayName", "")).strip()
        role = body.get("role", "teacher")
        if not isinstance(role, str) or role not in STAFF_ROLES:
            return self.reply({"error": "请选择校长、主任、年级部、班主任或任课老师。"}, 400)
        if not USERNAME_RE.match(username):
            return self.reply({"error": "用户名需为 3 至 64 位字母、数字或 ._@-。"}, 400)
        if not 1 <= len(display_name) <= 40:
            return self.reply({"error": "姓名应为 1 至 40 个字符。"}, 400)
        error = self.service.validate_password(body.get("password"))
        if error:
            return self.reply({"error": error}, 400)
        encoded = await asyncio.to_thread(self.service.hash_password, body["password"])
        user = self.service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        teacher_id = str(uuid.uuid4())
        timestamp = self.service.now_ms()
        db = self.db
        try:
            heads, teaching, grade = staff_assignment(db, user, role, body)
        except (ValueError, PermissionError) as error:
            return self.reply({'error': str(error)}, 403 if isinstance(error, PermissionError) else 400)
        try:
            with db.transaction():
                db.run(
                    "INSERT INTO users(id, username, display_name, role, password_hash, enabled, created_at, updated_at) VALUES (?, ?, ?, ?, ?, 1, ?, ?)",
                    (teacher_id, username, display_name, role, encoded, timestamp, timestamp),
                )
                save_staff_assignment(db, teacher_id, heads, teaching, grade)
                self.service.audit(db, user["id"], "teacher.create", "user", teacher_id, username)
        except sqlite3.IntegrityError:
            return self.reply({"error": "用户名已经存在。"}, 409)
        return self.reply({"id": teacher_id, "username": username, "displayName": display_name, "role": role}, 201)

    @teacher_action('user.update', '修改账号与授权',
                    fields='displayName role enabled classIds headClassIds teachingClassIds grade', target='user',
                    roles=tuple(sorted(MANAGER_ROLES)), impact='停用或调整权限后，该账号需要重新登录。')
    async def update_teacher(self, request: web.Request) -> web.Response:
        user = self.service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        teacher_id = request.match_info["teacher_id"]
        db = self.db
        existing = db.one("SELECT id, display_name, role, enabled FROM users WHERE id=? AND role!='superadmin' AND deleted_at IS NULL", (teacher_id,))
        if not existing:
            return self.reply({"error": "账号不存在。"}, 404)
        if not can_manage_user(db, user, existing):
            return self.reply({'error': '不能修改本人、上级或其他范围的账号。'}, 403)
        body = await self.service.read_json(request) or {}
        display_name = str(body.get("displayName", existing["display_name"])).strip()
        role = body.get("role", existing["role"])
        if not isinstance(role, str) or role not in STAFF_ROLES:
            return self.reply({"error": "请选择校长、主任、年级部、班主任或任课老师。"}, 400)
        if not 1 <= len(display_name) <= 40:
            return self.reply({"error": "姓名应为 1 至 40 个字符。"}, 400)
        enabled = existing["enabled"] if "enabled" not in body else int(bool(body["enabled"]))
        try:
            heads, teaching, grade = staff_assignment(db, user, role, body, existing)
        except (ValueError, PermissionError) as error:
            return self.reply({'error': str(error)}, 403 if isinstance(error, PermissionError) else 400)
        with db.transaction():
            db.run("UPDATE users SET display_name=?, role=?, enabled=?, updated_at=? WHERE id=?", (display_name, role, enabled, self.service.now_ms(), teacher_id))
            assignment_changed = any(key in body for key in ('classIds', 'headClassIds', 'teachingClassIds', 'grade', 'role'))
            if assignment_changed:
                save_staff_assignment(db, teacher_id, heads, teaching, grade)
            if not enabled or assignment_changed:
                db.run("DELETE FROM sessions WHERE user_id=?", (teacher_id,))
            self.service.audit(db, user["id"], "teacher.update", "user", teacher_id, json.dumps({"displayName": display_name, "role": role, "enabled": bool(enabled)}, ensure_ascii=False))
        return self.reply({"ok": True})

    @teacher_action('user.password', '重置账号密码', target='user', roles=tuple(sorted(MANAGER_ROLES)),
                    impact='请在确认时填写新密码；原有登录会失效，密码不会交给班班。')
    async def reset_teacher_password(self, request: web.Request) -> web.Response:
        user = self.service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        body = await self.service.read_json(request) or {}
        error = self.service.validate_password(body.get("password"))
        if error:
            return self.reply({"error": error}, 400)
        teacher_id = request.match_info["teacher_id"]
        db = self.db
        target = db.one('SELECT id,role FROM users WHERE id=? AND deleted_at IS NULL', (teacher_id,))
        if not target or not can_manage_user(db, user, target):
            return self.reply({'error': '没有此账号的管理权限。'}, 403)
        encoded = await asyncio.to_thread(self.service.hash_password, body["password"])
        user = self.service.require_manager(request)
        if isinstance(user, web.Response):
            return user
        with db.transaction():
            target = db.one('SELECT id,role FROM users WHERE id=? AND deleted_at IS NULL', (teacher_id,))
            if not target or not can_manage_user(db, user, target):
                return self.reply({'error': '没有此账号的管理权限。'}, 403)
            cursor = db.run(
                "UPDATE users SET password_hash=?, updated_at=? WHERE id=? AND role!='superadmin' AND deleted_at IS NULL",
                (encoded, self.service.now_ms(), teacher_id),
            )
            if cursor.rowcount != 1:
                return self.reply({"error": "账号不存在。"}, 404)
            db.run("DELETE FROM sessions WHERE user_id=?", (teacher_id,))
            self.service.audit(db, user["id"], "teacher.password_reset", "user", teacher_id, None)
        return self.reply({"ok": True})

    @teacher_action('user.classes', '修改账号班级授权', fields='classIds headClassIds teachingClassIds grade',
                    target='user', roles=tuple(sorted(MANAGER_ROLES)), impact='调整授权后，该账号需要重新登录。')
    async def set_teacher_classes(self, request: web.Request) -> web.Response:
        return await self.update_teacher(request)


def install_staff_accounts(app, service):
    staff = StaffAccounts(app, service)
    app.router.add_get("/api/teachers", staff.list_teachers)
    app.router.add_post("/api/teachers", staff.create_teacher)
    app.router.add_patch("/api/teachers/{teacher_id}", staff.update_teacher)
    app.router.add_put("/api/teachers/{teacher_id}/password", staff.reset_teacher_password)
    app.router.add_put("/api/teachers/{teacher_id}/classes", staff.set_teacher_classes)
