"""School responsibilities and their live class scopes."""
import unicodedata

from reading import class_grade

GRADES = ('高一', '高二', '高三')
STAFF_ROLES = {'teacher', 'subject_teacher', 'grade_leader', 'director', 'principal'}
SCHOOL_ROLES = {'superadmin', 'principal'}
MANAGER_ROLES = SCHOOL_ROLES | {'director', 'grade_leader'}
ROLE_LABELS = {'superadmin': '超级管理员', 'principal': '校长', 'director': '主任',
               'grade_leader': '年级部', 'teacher': '班主任', 'subject_teacher': '任课老师'}


def normalize_grade(value):
    if value is None:
        return None
    if not isinstance(value, str):
        raise ValueError('年级应为最多 20 个字符的文字。')
    grade = ' '.join(value.split())
    if not grade:
        return None
    if len(grade) > 20 or any(unicodedata.category(char) in {'Cc', 'Cf', 'Cs'} for char in value):
        raise ValueError('年级最多可填 20 个字符，不能包含控制字符。')
    return grade


def managed_class_grade(name, grade):
    """Resolve explicit grades and legacy high school names without the report's ungraded bucket."""
    if grade is None:
        legacy_grade = class_grade(name)
        return legacy_grade if legacy_grade in GRADES else None
    try:
        return normalize_grade(grade)
    except ValueError:
        return None


def migrate_user_grades(db):
    # The caller holds the core schema transaction. Keep the CHECK usable by external SQLite tools.
    db.execute('''CREATE TABLE user_grades_new (
        user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
        grade TEXT NOT NULL CHECK (
            typeof(grade)='text' AND length(grade) BETWEEN 1 AND 20
            AND instr(grade,char(0))=0
            AND grade NOT GLOB ('*[' || char(1) || '-' || char(31) || char(127) || '-' || char(159) || ']*')
            AND grade=trim(grade,char(32,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288))
        )
    )''')
    db.execute('INSERT INTO user_grades_new(user_id,grade) SELECT user_id,grade FROM user_grades')
    db.execute('DROP TABLE user_grades')
    db.execute('ALTER TABLE user_grades_new RENAME TO user_grades')


def director_scope_sql(class_id):
    return (f'EXISTS (SELECT 1 FROM classes scope_class WHERE scope_class.id={class_id} '
            'AND managed_class_grade(scope_class.name,scope_class.grade) IS NOT NULL)')


def scope_sql(user, class_id='c.id', *, include_teaching=True):
    """Return a SQL predicate and bound arguments; class_id is a code-owned expression."""
    if user.get('classroom'):
        return f'{class_id}=?', (user['classroom']['classId'],)
    role = user['role']
    if role in SCHOOL_ROLES:
        return '1', ()
    if role == 'director':
        return director_scope_sql(class_id), ()
    if role == 'grade_leader':
        return f'EXISTS (SELECT 1 FROM classes scope_class JOIN user_grades ug ON ug.grade=managed_class_grade(scope_class.name,scope_class.grade) WHERE scope_class.id={class_id} AND ug.user_id=?)', (user['id'],)
    if role == 'teacher':
        head = f'EXISTS (SELECT 1 FROM teacher_classes scope_tc WHERE scope_tc.class_id={class_id} AND scope_tc.user_id=?)'
        if not include_teaching:
            return head, (user['id'],)
        teaching = f'EXISTS (SELECT 1 FROM teaching_classes scope_teaching WHERE scope_teaching.class_id={class_id} AND scope_teaching.user_id=?)'
        return f'({head} OR {teaching})', (user['id'], user['id'])
    if role == 'subject_teacher' and include_teaching:
        return f'EXISTS (SELECT 1 FROM teaching_classes scope_teaching WHERE scope_teaching.class_id={class_id} AND scope_teaching.user_id=?)', (user['id'],)
    return '0', ()


def class_ids(db, user):
    clause, args = scope_sql(user)
    return {c['id'] for c in db.all(f'SELECT c.id FROM classes c WHERE {clause}', args)}


def can_manage_grade(db, user, grade):
    if user['role'] in SCHOOL_ROLES:
        return True
    if not grade:
        return False
    if user['role'] == 'director':
        return True
    return user['role'] == 'grade_leader' and bool(db.one(
        'SELECT 1 FROM user_grades WHERE user_id=? AND grade=?', (user['id'], grade)))


def managed_roles(user):
    return {'superadmin': STAFF_ROLES, 'principal': STAFF_ROLES,
            'director': {'grade_leader', 'teacher', 'subject_teacher'},
            'grade_leader': {'teacher', 'subject_teacher'}}.get(user['role'], set())


def can_manage_user(db, actor, target, *, scopes=None):
    if target['id'] == actor['id'] or target['role'] not in managed_roles(actor):
        return False
    if actor['role'] in SCHOOL_ROLES:
        return True
    if target['role'] == 'grade_leader':
        grade = target if scopes is not None else db.one('SELECT grade FROM user_grades WHERE user_id=?', (target['id'],))
        return actor['role'] == 'director' and bool(grade and managed_class_grade('', grade['grade']))
    assigned = scopes[target['id']] if scopes is not None else class_ids(db, target)
    managed = scopes[actor['id']] if scopes is not None else class_ids(db, actor)
    return bool(assigned) and assigned.issubset(managed)


def capabilities(user):
    return {'schoolAdmin': user['role'] in SCHOOL_ROLES,
            'manageUsers': user['role'] in MANAGER_ROLES,
            'manageClasses': user['role'] in MANAGER_ROLES,
            'controlClassrooms': True,
            'receiveClassroomVoice': user['role'] in MANAGER_ROLES | {'teacher'},
            'assignableRoles': [r for r in ('principal', 'director', 'grade_leader', 'teacher', 'subject_teacher') if r in managed_roles(user)]}
