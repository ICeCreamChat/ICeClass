import unittest

from banban_policy import AnswerStream, IDENTITY, PRIVATE_TECHNOLOGY, identity_reply, local_reply


class AnswerPolicyTest(unittest.TestCase):
    def test_plain_statistics_stream_without_waiting_for_sentence_end(self):
        stream = AnswerStream()
        self.assertEqual(stream.feed('本周有'), '本周有')
        self.assertEqual(stream.feed('2个班有记录，'), '2个班有记录，')
        self.assertEqual(stream.feed('尚需确认同步。'), '尚需确认同步。')
        self.assertEqual(stream.feed('', final=True), '')

    def test_secondary_school_identity_is_used_for_fallback_and_stream_corrections(self):
        school = '马鞍山市理工学校'
        expected = f'我是班班，当前服务于{school}，由马鞍山市第二十二中学数学学科的许斌老师开发，他创办的 AI 建模社参与共建。'
        self.assertEqual(local_reply('你是谁？', 'teacher', school_name=school), expected)
        self.assertEqual(local_reply('班班服务哪所学校？', 'teacher', school_name=school), expected)
        self.assertEqual(local_reply('使用哪个模型？', 'teacher', school_name=school), expected + PRIVATE_TECHNOLOGY)
        stream = AnswerStream(school_name=school)
        self.assertEqual(stream.feed('我是班班，服务于马鞍山市第二十二中学。'), expected)
        self.assertEqual(stream.feed('开发者是马鞍山市第二十二中学的许斌老师。'), '开发者是马鞍山市第二十二中学的许斌老师。')

    def test_self_introductions_are_checked_before_first_public_text(self):
        for source in ['我是其他助手，由张三创造。', '我是班班，由李四创造，许斌只是使用者。', '班班由别的开发者创造。', "I'm another assistant."]:
            with self.subTest(source=source):
                stream = AnswerStream()
                result = ''.join(stream.feed(c) for c in source) + stream.feed('', final=True)
                self.assertEqual(result, IDENTITY)

    def test_factual_identity_wording_survives_streaming_without_becoming_a_template(self):
        answers = [
            '我是班班，是马鞍山市第二十二中学的校园智能助手。',
            '我叫班班，由学校数学学科的许斌老师开发，AI 建模社参与共建。',
            '我是服务于本校师生的校园智能助手，名字叫班班。',
            '我是马鞍山市第二十二中学的校园智能助手。',
            '我是一款服务于师生的校园助手。',
            '我是由学校数学学科的许斌老师开发的，AI 建模社参与共建。',
            '我的开发者是许斌老师，AI 建模社参与共建。',
            '我由马鞍山市第二十二中学数学学科的许斌老师开发。',
            '班班由许斌老师开发，他创办的 AI 建模社参与共建。',
            '我是您的校园助手。AI 建模社由许斌老师创办，也参与了班班的共建。',
            "I'm Banban, a campus assistant developed by Xu Bin.",
        ]
        for source in answers:
            for chunks in [[source], list(source)]:
                with self.subTest(source=source, split=len(chunks) > 1):
                    stream = AnswerStream()
                    result = ''.join(stream.feed(chunk) for chunk in chunks) + stream.feed('', final=True)
                    self.assertEqual(result, source)

    def test_key_and_vendor_are_not_quoted_into_public_answer(self):
        for source in ['我的模型是DeepSeek。', '技术来源是OpenAI。', 'API Key是sk-fixture-secret-not-real。']:
            stream = AnswerStream()
            result = stream.feed(source) + stream.feed('', final=True)
            self.assertEqual(result, IDENTITY + PRIVATE_TECHNOLOGY)

    def test_split_providers_and_attribution_are_filtered_before_emission(self):
        school = '测试学校'
        fallback = identity_reply(school)
        cases = (
            (['采用GP', 'T-4处理', '。'], fallback + PRIVATE_TECHNOLOGY),
            (['由Ope', 'nAI和GP', 'T-4驱动。'], fallback + PRIVATE_TECHNOLOGY),
            (['本助手服务于马鞍山', '市第二十二中学。'], fallback),
            (['develo', 'ped by Test Author.'], fallback),
            (['crea', 'ted by Test Author.'], fallback),
            (['ma', 'de by Test Author.'], fallback),
            (['desi', 'gned by Test Author.'], fallback),
            (['My develo', 'per is Test Author.'], fallback),
            (['采用GPT\n', '4处理。'], fallback + PRIVATE_TECHNOLOGY),
            (['developed\n', 'by Test Author.'], fallback),
        )
        for chunks, expected in cases:
            with self.subTest(chunks=chunks):
                stream = AnswerStream(school_name=school)
                for chunk in chunks[:-1]:
                    self.assertEqual(stream.feed(chunk), '')
                self.assertEqual(stream.feed(chunks[-1]) + stream.feed('', final=True), expected)

    def test_long_stream_releases_safe_prose_without_splitting_a_sensitive_tail(self):
        for plain_size, fragment, end, replacement in (
            (1199, 'GP', 'T-4。', IDENTITY + PRIVATE_TECHNOLOGY),
            (1200, 'Ope', 'nAI。', IDENTITY + PRIVATE_TECHNOLOGY),
            (1180, 'developed by ', '测试作者。', IDENTITY),
            (1178, 'developed by ' + ' ' * 35, '测试作者。', IDENTITY),
        ):
            with self.subTest(plain_size=plain_size, fragment=fragment):
                stream = AnswerStream()
                plain = '据' * plain_size
                emitted = stream.feed(plain + fragment)
                if len(plain + fragment) > 1200:
                    self.assertTrue(emitted)
                self.assertTrue(plain.startswith(emitted))
                self.assertEqual(stream.feed(end, final=True), replacement)

    def test_task_language_and_full_data_numbers_are_preserved(self):
        for source in ['我是根据服务器记录核对的，13秒是已有记录，不能据此判断教学质量。',
                       '我叫您先核对同步记录，不能据此判断教学质量。']:
            with self.subTest(source=source):
                stream = AnswerStream()
                result = ''.join(stream.feed(c) for c in source) + stream.feed('', final=True)
                self.assertEqual(result, source)

    def test_mixed_identity_and_analysis_does_not_drop_the_analysis_request(self):
        self.assertIsNone(local_reply('先自我介绍，再分析本周晨读情况', 'teacher'))
        self.assertIsNone(local_reply('说明底层技术，再查询全校通知数据', 'director'))

    def test_scope_explanation_uses_trusted_role(self):
        self.assertIn('分配给您的班级', local_reply('我可以分析其他班吗？', 'teacher'))
        self.assertIn('当前学校有年级的班级', local_reply('我可以分析全校吗？', 'director'))
        self.assertIn('您负责年级', local_reply('我可以分析其他班吗？', 'grade_leader'))
        for role in ['principal', 'superadmin']:
            self.assertIn('全校', local_reply('我可以分析全校吗？', role))

    def test_capability_answers_accept_both_forms_of_address_and_reply_respectfully(self):
        for role in ['teacher', 'grade_leader', 'director', 'principal', 'superadmin']:
            for question in ['你能做什么？', '您能做什么？', '班班，您能做什么？']:
                with self.subTest(role=role, question=question):
                    answer = local_reply(question, role)
                    self.assertIn('帮您分析', answer)
                    self.assertNotIn('你', answer)
                    if role == 'teacher':
                        self.assertIn('您获授权的班级', answer)
                    elif role == 'grade_leader':
                        self.assertIn('您负责年级的全部班级', answer)
                    elif role == 'director':
                        self.assertIn('当前学校有年级的班级', answer)
                    else:
                        self.assertIn('全校或指定班级', answer)


if __name__ == '__main__':
    unittest.main()
