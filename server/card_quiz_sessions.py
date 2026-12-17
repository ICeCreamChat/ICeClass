"""Transactional device uploads, teacher revisions and independently computed reports."""
from __future__ import annotations

import csv
import io
import json
from contextlib import closing

from aiohttp import web

from card_quiz_events import public_state, replay
from card_quiz_models import (DEVICE_REASON, MAX_SYNC_BODY, answer_complete, array, bank_link, dumps, fail, fingerprint,
                              identifier, integer, obj, revision, validate_events, validate_question,
                              validate_session, validate_transition)
from teacher_capabilities import teacher_action, teacher_manual, teacher_read


def query_integer(value, label, minimum, maximum):
    if isinstance(value, str) and len(value) <= len(str(maximum)) and value.isascii() and value.isdecimal():
        value = int(value)
    return integer(value, label, minimum, maximum)


def counts(multiple=False):
    result = dict.fromkeys(('samples', 'correct', 'wrong', 'unanswered', 'abstained', 'exempt', 'ungraded', 'practice'), 0)
    if multiple:
        result['incomplete'] = 0
    return result


def rate(row):
    row['accuracy'] = row['correct'] / row['samples'] if row['samples'] else None
    return row


def official_round(question):
    return next((r for r in reversed(question['rounds']) if r['status'] == 'closed' and r['purpose'] == 'formal'), None)


def observations(session, *, selected=False):
    """Only sealed rounds produce outcomes; the board's is_correct is never consulted."""
    for q in session['questions']:
        official = official_round(q)
        for r in q['rounds']:
            if r['status'] != 'closed' or selected and r['purpose'] == 'formal' and r is not official:
                continue
            exempt = set(r['exempt'])
            for student in session['roster'][:r.get('participantCount')]:
                sid = student['id']
                a = r['answers'].get(sid)
                if sid in exempt:
                    status = 'exempt'
                elif a is None and r.get('noCardPolicy') == 'abstain':
                    status = 'abstained'
                elif q['type'] == 'multiple' and a is not None and not answer_complete(q, a, r):
                    status = 'incomplete'
                elif q['type'] == 'multiple' and a is None:
                    status = 'unanswered'
                elif r['purpose'] == 'practice':
                    status = 'practice'
                elif a is None:
                    status = 'unanswered'
                elif q['answer'] is None:
                    status = 'ungraded'
                else:
                    status = 'correct' if a['option'] == q['answer'] else 'wrong'
                yield q, r, student, a, status


def add_count(row, status):
    row[status] += 1
    if status in ('correct', 'wrong'):
        row['samples'] += 1


def session_knowledge(questions, students_by_round, *, include_students=False):
    """Group sealed formal outcomes by the current question tags and classroom question numbers."""
    topics = {}
    for number, question in enumerate(questions, 1):
        formal = official_round(question)
        if formal is None:
            continue
        for tag in question['tags']:
            if tag not in topics:
                topics[tag] = {'tag': tag, 'questionCount': 0, 'wrongQuestionNumbers': [], **counts(True)}
                if include_students:
                    topics[tag]['students'] = {}
            topic = topics[tag]
            topic['questionCount'] += 1
            wrong_before = topic['wrong']
            for outcome in students_by_round.get(formal['id'], ()):
                status = outcome['status']
                add_count(topic, status)
                if include_students:
                    sid = outcome['studentId']
                    students = topic['students']
                    if sid not in students:
                        students[sid] = {'studentId': sid, 'studentName': outcome['studentName'],
                                         'wrongQuestionNumbers': [], **counts(True)}
                    student = students[sid]
                    add_count(student, status)
                    if status == 'wrong':
                        student['wrongQuestionNumbers'].append(number)
            if topic['wrong'] > wrong_before:
                topic['wrongQuestionNumbers'].append(number)
    for topic in topics.values():
        if include_students:
            topic['students'] = sorted((rate(s) for s in topic['students'].values()), key=lambda s: -s['wrong'])
        rate(topic)
    return list(topics.values())


def session_report(session):
    multiple = any(q['type'] == 'multiple' for q in session['questions'])
    totals = counts(multiple)
    students = {s['id']: {'studentId': s['id'], 'studentName': s['name'], **counts(multiple)} for s in session['roster']}
    questions = []
    lookup = {}
    official = {}
    for q in session['questions']:
        rounds = []
        official[q['id']] = official_round(q)
        for r in q['rounds']:
            summary = {'id': r['id'], 'purpose': r['purpose'], 'status': r['status'],
                       'startedAt': r['startedAt'], 'endedAt': r['endedAt'], 'students': [],
                       'distribution': {o: 0 for o in 'ABCD'[:len(q['options'])]}, **counts(q['type'] == 'multiple')}
            if q['type'] == 'multiple':
                summary['combinationDistribution'] = {}
            lookup[r['id']] = summary
            rounds.append(summary)
        questions.append({'id': q['id'], 'text': q['text'], 'answer': q['answer'], 'tags': q['tags'], 'rounds': rounds})
    for q, r, student, answer, status in observations(session):
        row = lookup[r['id']]
        row['students'].append({'studentId': student['id'], 'studentName': student['name'],
                                'option': answer['option'] if answer else None, 'status': status})
        if q['type'] == 'multiple' and answer:
            row['students'][-1]['choices'] = dict(answer['choices'])
        if answer_complete(q, answer, r) and status != 'exempt':
            if q['type'] == 'multiple':
                groups = row['combinationDistribution']
                groups[answer['option']] = groups.get(answer['option'], 0) + 1
            # Existing reporting clients read individual option frequencies from this field.
            for option in answer['option']:
                row['distribution'][option] += 1
        add_count(row, status)
        if r['purpose'] == 'practice' or r is official[q['id']]:
            for counter in (totals, students[student['id']]):
                add_count(counter, 'practice' if r['purpose'] == 'practice' else status)
    students_by_round = {rid: summary['students'] for rid, summary in lookup.items()}
    return {'totals': rate(totals), 'questions': questions, 'students': [rate(s) for s in students.values()],
            'knowledge': session_knowledge(session['questions'], students_by_round, include_students=True)}


class SessionHandlers:
    def session_row(self, sid, *, include_deleted=False):
        row = self.db.one('SELECT * FROM card_quiz_sessions WHERE id=?', (identifier(sid),))
        if not row or (row['deleted_at'] is not None and not include_deleted):
            fail('课堂不存在。', 404)
        return row

    def device_session(self, sid, device, *, active=False):
        # Removing a report must not interrupt the original whiteboard's live lesson or pending receipts.
        row = self.session_row(sid, include_deleted=True)
        if row['class_id'] != device['class_id'] or row['device_id'] != device['id']:
            fail('只能访问本设备、本班保存的课堂。', 403)
        if active and row['ended_at'] is not None:
            fail('课堂已经结束。', 409)
        return row

    def published_bank_keys(self, cid):
        # Withdrawn publications still authorize the copy in a classroom already cached offline.
        return {(row['id'], row['revision']) for row in self.db.all('''SELECT DISTINCT
            json_extract(q.value,'$.bankId') AS id,json_extract(q.value,'$.bankVersion') AS revision
            FROM card_quiz_publications p JOIN json_each(p.value,'$.questions') q WHERE p.class_id=?''', (cid,))}

    def authorized_bank(self, bid, version, cid, user=None, *, published=None):
        if bid is None:
            return
        row = self.db.one('''SELECT v.value,q.owner_id FROM card_quiz_question_versions v
            JOIN card_quiz_questions q ON q.id=v.question_id WHERE v.question_id=? AND v.revision=?''', (bid, version))
        if not row:
            fail('关联的题库版本不存在。')
        if user and row['owner_id'] == user['id']:
            return json.loads(row['value'])
        if (bid, version) in (self.published_bank_keys(cid) if published is None else published):
            return json.loads(row['value'])
        fail('题库版本未授权给这个班级。', 403)

    def validate_snapshot_refs(self, session, old=None):
        cid = session['classId']
        # In a scanned class every anonymous roster entry was reconstructed from a valid
        # answer event by replay(), including its session-scoped ID and printed number.
        if old is None and session.get('attendanceMode') != 'scanned':
            _, roster = self.roster(cid)
            _, cards = self.cards(cid)
            known = {s['id'] for s in roster} | set(cards['bindings'])
            if not {s['id'] for s in session['roster']}.issubset(known):
                fail('课堂名单含未授权的学生编号。')
        previous = {q['id']: q for q in old['questions']} if old else {}
        previous_images = {q['imageId'] for q in previous.values()}
        published, banks = None, {}
        bank_fields = ('bankId', 'bankVersion', 'type', 'options', 'subjectId')
        new_images = set()
        for q in session['questions']:
            prior = previous.get(q['id'])
            if q['bankId'] is not None and (prior is None or any(q[k] != prior[k] for k in bank_fields)):
                key = q['bankId'], q['bankVersion']
                if key not in banks:
                    if published is None:
                        published = self.published_bank_keys(cid)
                    banks[key] = self.authorized_bank(*key, cid, published=published)
                bank = banks[key]
                if any(q[k] != bank[k] for k in ('type', 'options', 'subjectId')):
                    fail('课堂题型、选项与关联的题库版本不一致。')
            image = q['imageId']
            if image is not None and image not in previous_images:
                new_images.add(image)
        if new_images:
            placeholders = ','.join('?' for _ in new_images)
            allowed = {r['image_id'] for r in self.db.all(f'''SELECT DISTINCT image_id FROM card_quiz_image_refs
                WHERE class_id=? AND image_id IN ({placeholders})''', (cid, *new_images))}
            if allowed != new_images:
                fail('图片未授权给这个班级。', 403)
        return new_images

    def verify_sync_events(self, sid, events, stored_seq):
        overlap = min(len(events), max(0, stored_seq - events[0]['seq'] + 1)) if events else 0
        if overlap:
            with closing(self.db.run('''SELECT seq,value FROM card_quiz_events
                WHERE session_id=? AND seq BETWEEN ? AND ? ORDER BY seq''',
                                     (sid, events[0]['seq'], events[overlap - 1]['seq']))) as existing:
                for event in events[:overlap]:
                    previous = existing.fetchone()
                    if previous is None or previous['seq'] != event['seq'] or previous['value'] != dumps(event):
                        fail('重传事件内容不一致。', 409)
        fresh = events[overlap:]
        for offset in range(0, len(fresh), 500):
            ids = [event['id'] for event in fresh[offset:offset + 500]]
            placeholders = ','.join('?' for _ in ids)
            if self.db.one(f'SELECT 1 FROM card_quiz_events WHERE session_id=? AND id IN ({placeholders}) LIMIT 1',
                           (sid, *ids)):
                fail('相同请求编号不能用于其他事件。', 409)
        return fresh

    @teacher_manual(DEVICE_REASON)
    async def sync(self, request):
        device = self.device(request)
        body = await self.body(request, MAX_SYNC_BODY)
        session = validate_session(body.get('session'))
        if session['classId'] != device['class_id'] or session['deviceId'] != device['id']:
            fail('同步只能保存当前设备绑定的班级。', 403)
        events = validate_events(body.get('events'), body.get('fromSeq'), session['seq'])
        receipts = self.sync_receipts(body.get('receipts', []))
        if any(e['at'] < session['startedAt'] or session['endedAt'] is not None and e['at'] > session['endedAt'] for e in events):
            fail('事件时间不在课堂范围内。')
        incoming_fingerprint = fingerprint(body['session'])
        publication = body.get('publicationId')
        if publication is not None:
            publication = identifier(publication)
        invalidated = set()
        with self.db.transaction():
            self.device(request, device)
            row = self.db.one('''SELECT id,class_id,device_id,seq,revision,publication_id,raw_value
                FROM card_quiz_sessions WHERE id=?''', (session['id'],))
            if row and (row['class_id'] != device['class_id'] or row['device_id'] != device['id']):
                fail('这个课堂属于其他设备或班级。', 403)
            if publication is not None:
                if row and row['publication_id'] and row['publication_id'] != publication:
                    fail('课堂的原题单不能替换。', 409)
                if not self.db.one("""SELECT 1 FROM card_quiz_publications WHERE id=? AND class_id=?
                        AND json_extract(value,'$.questions[0].subjectId')=?""",
                                   (publication, session['classId'], session['subjectId'])):
                    fail('题单不属于本班或本学科。', 403)
            known_batch = self.db.one('SELECT fingerprint FROM card_quiz_batches WHERE session_id=? AND seq=?',
                                     (session['id'], session['seq']))
            if known_batch and known_batch['fingerprint'] != incoming_fingerprint:
                fail('相同序号的课堂内容不一致。', 409)
            stored_seq = row['seq'] if row else 0
            if body['fromSeq'] > stored_seq + 1:
                fail('同步事件缺序，请从已确认序号的下一项重传。')
            fresh = self.verify_sync_events(session['id'], events, stored_seq)
            if known_batch:
                if publication and row['publication_id'] is None:
                    self.db.run('UPDATE card_quiz_sessions SET publication_id=? WHERE id=?', (publication, session['id']))
                receipt_ids = self.restore_receipts(row, receipts)
                return self.reply({'syncedSeq': stored_seq, 'receiptIds': receipt_ids})
            if row and session['seq'] <= stored_seq:
                fail('旧批次内容未经确认，不能回退课堂。', 409)
            old = json.loads(row['raw_value']) if row else None
            validate_transition(old, session, events)
            if row and fresh:
                last = self.db.one("""SELECT json_extract(value,'$.at') AS at FROM card_quiz_events
                    WHERE session_id=? AND seq=?""", (session['id'], stored_seq))
                if last and fresh[0]['at'] < last['at']:
                    fail('跨批次事件时间顺序无效。')
            replay(session, fresh, old=old, check_phone=lambda pid: self.historical_pair(pid, session))
            new_images = self.validate_snapshot_refs(session, old)
            encoded = dumps(session)
            summary = dumps(public_state(session, ''))
            self.db.run('''INSERT INTO card_quiz_sessions
                (id,class_id,device_id,subject_id,started_at,ended_at,seq,revision,raw_value,value,updated_at,publication_id,
                 attendance_mode,question_count,student_count,public_state)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET
                ended_at=excluded.ended_at,seq=excluded.seq,revision=excluded.revision,
                raw_value=excluded.raw_value,value=excluded.value,updated_at=excluded.updated_at,
                publication_id=COALESCE(card_quiz_sessions.publication_id,excluded.publication_id),
                question_count=excluded.question_count,student_count=excluded.student_count,public_state=excluded.public_state''',
                        (session['id'], device['class_id'], device['id'], session['subjectId'], session['startedAt'],
                         session['endedAt'], session['seq'], row['revision'] + 1 if row else 1, encoded, encoded,
                         self.service.now_ms(), publication, session.get('attendanceMode', 'roster'),
                         len(session['questions']), len(session['roster']), summary))
            self.db.db.executemany('INSERT INTO card_quiz_events(session_id,seq,id,value) VALUES(?,?,?,?)',
                                   ((session['id'], e['seq'], e['id'], dumps(e)) for e in fresh))
            self.db.run('INSERT INTO card_quiz_batches(session_id,seq,fingerprint) VALUES(?,?,?)',
                        (session['id'], session['seq'], incoming_fingerprint))
            self.db.db.executemany("""INSERT OR IGNORE INTO card_quiz_image_refs(image_id,kind,ref_id,class_id)
                VALUES(?,'session',?,?)""", ((image, session['id'], device['class_id']) for image in new_images))
            saved = {'id': session['id'], 'class_id': device['class_id'], 'device_id': device['id'], 'public_state': summary}
            effective, _ = self.effective_state(saved, session=session)
            self.pending_commands(effective, self.service.now_ms(), invalidated=invalidated)
            receipt_ids = self.restore_receipts(saved, receipts, session=session)
        self.drop_relay_pairs(invalidated)
        return self.reply({'syncedSeq': session['seq'], 'receiptIds': receipt_ids})

    def can_manage_sessions(self, user, cid):
        return self.service.can_access_class(self.db, user, cid, include_teaching=False)

    def session_filter(self, request, *, deleted=False):
        user = self.staff(request)
        cid = identifier(request.query.get('classId'))
        self.access(user, cid)
        manage = self.can_manage_sessions(user, cid)
        if deleted and not manage:
            fail('仅本班班主任和有管理权限的管理员可查看已删除课堂。', 403)
        where = 'class_id=? AND deleted_at IS NOT NULL' if deleted else 'class_id=? AND deleted_at IS NULL'
        subject = request.query.get('subjectId')
        if subject is None:
            return where, (cid,), manage
        return where + ' AND subject_id=?', (cid, identifier(subject)), manage

    def session_page(self, query, where, args, manage):
        limit = query_integer(query.get('limit', '50'), '每页课堂数', 1, 100)
        started, sid = query.get('beforeStartedAt'), query.get('beforeId')
        if (started is None) != (sid is None):
            fail('翻页位置需要课堂开始时间和编号。')
        boundary, position = '', ()
        if started is not None:
            boundary = ' AND (started_at,id)<(?,?)'
            position = (query_integer(started, '课堂开始时间', 0, 9_007_199_254_740_991), identifier(sid))
        rows = self.db.all(f'''SELECT id,class_id AS classId,device_id AS deviceId,subject_id AS subjectId,
            started_at AS startedAt,ended_at AS endedAt,seq,revision,teacher_id AS teacherId,seq AS syncedSeq,
            question_count AS questionCount,student_count AS studentCount
            FROM card_quiz_sessions WHERE {where}{boundary} ORDER BY started_at DESC,id DESC LIMIT ?''',
                           (*args, *position, limit + 1))
        next_cursor = None
        if len(rows) > limit:
            rows.pop()
            next_cursor = {'beforeStartedAt': rows[-1]['startedAt'], 'beforeId': rows[-1]['id']}
        # Legacy clients reverse this array. Select the newest page, then keep its original chronological order.
        rows.reverse()
        total = self.db.one(f'SELECT COUNT(*) AS n FROM card_quiz_sessions WHERE {where}', args)['n']
        return {'sessions': rows, 'nextCursor': next_cursor, 'total': total, 'canManageSessions': manage}

    def report_rows(self, where, args):
        return self.db.run(f'SELECT id,class_id,value FROM card_quiz_sessions WHERE {where} ORDER BY started_at,id', args)

    @teacher_read('card-quiz.sessions', '查看纸卡课堂列表（deleted=1 查看已删除课堂）',
                  fields='classId subjectId limit beforeStartedAt beforeId deleted')
    async def list_sessions(self, request):
        deleted = query_integer(request.query.get('deleted', '0'), '已删除筛选', 0, 1)
        return self.reply(self.session_page(request.query, *self.session_filter(request, deleted=deleted)))

    @teacher_action('card-quiz.session.delete', '删除一节纸卡课堂记录', fields='id revision', target='class',
                    head_only=True, impact='从师生报告、统计和导出中移除，可恢复。不会结束白板课堂。')
    async def delete_session(self, request):
        return await self.set_session_deleted(request, True)

    @teacher_action('card-quiz.session.restore', '恢复一节纸卡课堂记录', fields='id revision', target='class',
                    head_only=True, impact='恢复课堂记录，重新纳入报告、统计和导出。')
    async def restore_session(self, request):
        return await self.set_session_deleted(request, False)

    async def set_session_deleted(self, request, deleted):
        self.staff(request)
        body = await self.body(request, 4096)
        sid = self.resource_id(request, body)
        cid = identifier(request.match_info.get('class_id', body.get('classId')))
        expected = revision(body.get('revision'))
        with self.db.transaction():
            user = self.staff(request)
            if not self.can_manage_sessions(user, cid):
                fail('仅本班班主任和有管理权限的管理员可删除或恢复课堂。', 403)
            row = self.db.one('SELECT revision,deleted_at FROM card_quiz_sessions WHERE id=? AND class_id=?', (sid, cid))
            if not row:
                fail('本班没有这节课堂。', 404)
            if row['revision'] != expected or (row['deleted_at'] is not None) == deleted:
                fail('课堂记录已变化，请重新载入后核对。', 409)
            # Keep the event log and seq intact. Sync updates the snapshot, never the deletion marker.
            now = self.service.now_ms()
            self.db.run('UPDATE card_quiz_sessions SET deleted_at=?,revision=revision+1,updated_at=? WHERE id=?',
                        (now if deleted else None, now, sid))
            action = 'card-quiz.session.delete' if deleted else 'card-quiz.session.restore'
            self.audit(user, action, 'class', cid, ('删除' if deleted else '恢复') + '纸卡课堂 ' + sid)
        return self.reply({'id': sid, 'revision': expected + 1, 'deleted': deleted})

    def session_payload(self, row):
        value = json.loads(row['value'])
        if row['teacher_id'] is not None:
            value['teacherId'] = row['teacher_id']
        return {'session': value, 'revision': row['revision'], 'report': session_report(value)}

    @teacher_read('card-quiz.session', '查看纸卡课堂逐题与个人明细', fields='id', target='record')
    async def get_session(self, request):
        user = self.staff(request)
        row = self.session_row(self.resource_id(request))
        self.access(user, row['class_id'])
        return self.reply(self.session_payload(row))

    @teacher_action('card-quiz.session.review', '修订已结束纸卡课堂', fields='id revision questions teacherId',
                    impact='修改题干、标准答案、标签或认领；按新答案重新计算统计，原始设备记录保留。')
    async def put_session(self, request):
        user = self.staff(request)
        body = await self.body(request)
        expected = revision(body.get('revision'))
        changes = array(body.get('questions'), 100, '课后题目修订')
        if 'teacherId' in body and body['teacherId'] != user['id']:
            fail('只能以当前真实登录账号认领课堂。', 403)
        with self.db.transaction():
            row = self.session_row(self.resource_id(request, body))
            self.access(user, row['class_id'])
            if row['revision'] != expected:
                fail('课堂已被修改，请刷新后核对。', 409)
            if row['ended_at'] is None:
                fail('仅完整同步的已结束课堂可以课后修订。', 409)
            value = json.loads(row['value'])
            questions = {q['id']: q for q in value['questions']}
            seen = set()
            for change in changes:
                obj(change, '题目修订')
                if set(change) - {'id', 'text', 'answer', 'tags', 'bankId', 'bankVersion'}:
                    fail('课后只能修改题干、标准答案、标签和题库关联。')
                qid = identifier(change.get('id'))
                if qid in seen or qid not in questions:
                    fail('修订题目不存在或重复。')
                seen.add(qid)
                q = questions[qid]
                proposed = {**q, **change}
                clean = validate_question(proposed)
                bid, version = bank_link(proposed)
                bank = self.authorized_bank(bid, version, row['class_id'], user)
                if bank and any(q[k] != bank[k] for k in ('type', 'options', 'subjectId')):
                    fail('关联的题库版本与原题型和选项不一致。')
                q.update(clean, bankId=bid, bankVersion=version)
            teacher = user['id'] if 'teacherId' in body else row['teacher_id']
            encoded = dumps(value)
            self.db.run('UPDATE card_quiz_sessions SET value=?,revision=?,teacher_id=?,updated_at=? WHERE id=?',
                        (encoded, expected + 1, teacher, self.service.now_ms(), row['id']))
            self.db.run('INSERT INTO card_quiz_reviews(session_id,revision,user_id,value,created_at) VALUES(?,?,?,?,?)',
                        (row['id'], expected + 1, user['id'], dumps({'session': value, 'teacherId': teacher}), self.service.now_ms()))
            self.audit(user, 'card-quiz.session.review', 'class', row['class_id'], '修订纸卡课堂 ' + row['id'])
        return self.reply(self.session_payload(self.session_row(row['id'])))

    def report_data(self, rows, *, include_number_cards=False):
        students, latest, knowledge, question_ids = {}, {}, {}, {}
        named_students = set()
        for row in rows:
            value = row['value']
            session = json.loads(value) if isinstance(value, str) else value
            multiple = any(q['type'] == 'multiple' for q in session['questions'])
            for s in session['roster']:
                key = row['class_id'], s['id']
                if include_number_cards or session.get('attendanceMode') != 'scanned':
                    named_students.add(key)
                if key not in students:
                    students[key] = {'classId': row['class_id'], 'studentId': s['id'], 'studentName': s['name'], **counts(multiple)}
                if multiple:
                    students[key].setdefault('incomplete', 0)
            for q, r, s, a, status in observations(session, selected=True):
                student = students[(row['class_id'], s['id'])]
                if r['purpose'] == 'practice':
                    status = 'practice'
                if status not in ('correct', 'wrong', 'ungraded'):
                    add_count(student, status)
                    continue
                identity = (q['bankId'], q['bankVersion']) if q['bankId'] is not None else (session['id'], q['id'])
                key = (row['class_id'], s['id'], session['subjectId'], identity)
                order = (session['startedAt'], a['confirmedAt'], r['endedAt'], session['id'], r['id'])
                if key not in latest or order > latest[key][0]:
                    latest[key] = (order, q['tags'], q['type'], status)
        for (cid, sid, subject, identity), (_, tags, kind, status) in latest.items():
            add_count(students[(cid, sid)], status)
            for tag in tags:
                key = (subject, tag)
                row = knowledge.setdefault(key, {'subjectId': subject, 'tag': tag, 'questionCount': 0,
                                                 'answers': 0, **counts(kind == 'multiple')})
                if kind == 'multiple':
                    row.setdefault('incomplete', 0)
                question_ids.setdefault(key, set()).add(identity)
                row['questionCount'] = len(question_ids[key])
                row['answers'] += 1
                add_count(row, status)
        return {'students': [rate(row) for key, row in students.items() if key in named_students],
                'knowledge': [rate(row) for row in knowledge.values()]}

    @teacher_read('card-quiz.report', '查看纸卡答题学生与知识点统计', fields='classId subjectId limit beforeStartedAt beforeId')
    async def report(self, request):
        where, args, manage = self.session_filter(request)
        page = self.session_page(request.query, where, args, manage)
        key = (where, args)
        revisions = tuple((r['id'], r['revision']) for r in self.db.run(
            f'SELECT id,revision FROM card_quiz_sessions WHERE {where} ORDER BY started_at,id', args))
        cached = self._report_cache.get(key)
        if cached is None or cached[0] != revisions:
            cached = (revisions, self.report_data(self.report_rows(where, args)))
            self._report_cache[key] = cached
        self._report_cache.move_to_end(key)
        if len(self._report_cache) > 8:
            self._report_cache.popitem(last=False)
        return self.reply({**page, **cached[1]})

    @teacher_action('card-quiz.export', '导出纸卡答题 CSV', confirm=False, workflow='download', fields='classId subjectId')
    async def export(self, request):
        where, args, _ = self.session_filter(request)
        rows = self.report_rows(where, args)
        output = io.StringIO(newline='')
        writer = csv.writer(output)
        writer.writerow(['班级编号', '课堂编号', '学科', '题目', '题干', '轮次', '用途', '学生编号', '学生', '作答', '标准答案', '状态', '标签'])
        exported = 0
        for row in rows:
            session = json.loads(row['value'])
            for q, r, student, answer, status in observations(session):
                exported += 1
                if exported > 100000:
                    fail('导出超过 100000 行，请缩小班级或学科范围。')
                answer_text = answer['option'] if answer else '弃权' if status == 'abstained' else ''
                if q['type'] == 'multiple' and answer:
                    if answer_complete(q, answer, r):
                        answer_text = answer['option'] or '全不选'
                    else:
                        answer_text = ' / '.join(o + ':' + ('选' if answer['choices'][o] else '不选')
                                                 if o in answer['choices'] else o + ':未答'
                                                 for o in 'ABCD'[:len(q['options'])])
                values = [row['class_id'], row['id'], session['subjectId'], q['id'], q['text'], r['id'], r['purpose'],
                          student['id'], student['name'], answer_text, q['answer'] or '', status, '、'.join(q['tags'])]
                writer.writerow(["'" + v if isinstance(v, str) and v.lstrip().startswith(('=', '+', '-', '@')) else v for v in values])
        return web.Response(body=('\ufeff' + output.getvalue()).encode('utf-8'), content_type='text/csv', charset='utf-8',
                            headers={'Content-Disposition': 'attachment; filename="card-quiz.csv"'})
