"""Isolated 2.x scenarios. Exercise the real dispatch, board and receipt paths."""

import json
import re
import sqlite3

from test_admin import GUEST, MEMBER


WRITER = 'gemini-helium-medium'
REVIEWER = 'gpt-6.3-astra-ultra'


def payload(prompt):
    return json.loads(prompt.rsplit('\n', 1)[1])


def annotate(prompt, body='', **actions):
    marker = re.search(r'\[\[room:board:[0-9a-f]{12}\]\]', prompt)[0]
    return body + '\n' + marker + json.dumps(actions, ensure_ascii=False)


class CollaborationTests:
    def bind_team(self, reviewer=False):
        self.setup_admin()
        self.listen()
        if reviewer:
            catalog = self.board('invite.catalog')
            job = self.board('invite.add', mode='existing', client='codex', model='gpt-6.3-astra',
                             effort='ultra', target=MEMBER, session=catalog['session'])
            self.judge(self.pickup()[0])
            self.finished(job['request']['id'], 'joined')
        catalog = self.board('invite.catalog')
        job = self.board('invite.add', mode='existing', client='antigravity', model='gemini-helium',
                         effort='medium', target=GUEST, session=catalog['session'])
        self.judge(self.pickup(index=2 if reviewer else 0)[0], 'antigravity')
        ticket, _ = self.pickup('antigravity')
        self.mcp_admin('antigravity', 'receipt', ticket=ticket, decision='approve')
        self.finished(job['request']['id'], 'joined')
        self.assertIn('Agent Room 2.0', self.native.deliveries[0]['items'][0]['text'])

    def test_peer_review_fetch_and_resume(self):
        self.bind_team(reviewer=True)
        self.assertFalse(any(actor['can_write_task'] for actor in self.board()['workspaces']['members']))
        (self.root / 'member-reply.txt').write_text('注意边界值等于上限。', encoding='utf-8')
        original = self.board('post', body='只交接原文，不读它的上级。')['item']
        selected = self.board('post', body='验收口径：允许等于十。', reply_to=original['id'])['item']
        missing = self.board('post', body='二次补读的信息。')['item']
        hidden = self.board('decision.add', title='不公开', body='个人验证笔记', visibility='personal')['item']
        calls = []

        def reply(prompt):
            calls.append(payload(prompt))
            if len(calls) == 1:
                return annotate(prompt, '已完成初稿。', progress=dict(state='doing', note='核对边界'),
                                ask=dict(to=REVIEWER, body='请核对阈值。', review=True, refs=[selected['id']]))
            if len(calls) == 2:
                return annotate(prompt, fetch=[missing['id']])
            if len(calls) == 3:
                return annotate(prompt, lookup=[dict(type='decision', id=hidden['id'])])
            return annotate(prompt, '已按复核结果交付。', progress=dict(state='submitted', note='交付计算结果'),
                            decisions=[dict(title='包含边界', body='十通过验收。', group_name='校验')])

        self.native.reply = reply
        work = self.board('post', body='@' + WRITER + ' 设计判定规则。', speakers=[WRITER], kind='task')
        # Four sequential native deliveries and a peer turn run on separate
        # polling cycles. Bound each transition rather than timing the whole
        # chain as if it were a single client reply.
        for step in range(1, 5):
            self.eventually(lambda expected=step: len(calls) >= expected, seconds=20)
        self.finished(work['request']['id'], 'done')
        self.assertEqual(len(calls), 4)
        peer = self.delivered('codex', 3)['input'][0]['text']
        self.assertIn('复核请求', peer)
        review = payload(peer)['board']
        self.assertEqual(review['collaboration']['references'][0]['body'], selected['body'])
        self.assertEqual(review['related_task']['id'], calls[0]['task_id'])
        self.assertNotIn(original['body'], peer)
        self.assertNotIn(missing['body'], peer)
        inboxes = [step['board']['collaboration']['inbox'] for step in calls[1:]]
        self.assertEqual(inboxes[0][0]['original']['body'], '注意边界值等于上限。')
        self.assertEqual(inboxes[1][0]['original']['body'], missing['body'])
        self.assertEqual(inboxes[2][0]['state'], 'unavailable')
        self.assertNotIn('个人验证笔记', str(calls) + peer)
        board = self.board()
        self.assertEqual(len(board['tasks']), 1)
        card = board['tasks'][0]
        self.assertEqual((card['owner'], card['state'], card['result_id']),
                         (WRITER, 'doing', board['messages'][-1]['id']))
        decision = next(row for row in board['decisions'] if row['title'] == '包含边界')
        self.assertEqual((decision['task_id'], decision['group_name'], decision['status']),
                         (card['id'], '校验', 'proposed'))
        self.assertFalse(any('[[room:board:' in m['body'] for m in board['messages']))

    def test_busy_peer_is_unread_until_pickup(self):
        self.bind_team(reviewer=True)
        gate = self.root / 'member-thinking.flag'
        gate.touch()
        (self.root / 'member-reply.txt').write_text('已处理。', encoding='utf-8')
        active = self.board('post', body='@' + REVIEWER + ' 请先完成手头工作。', speakers=[REVIEWER])
        first = str(active['item']['id'])
        self.eventually(lambda: self.board()['receipt_progress'][first][0].get('read_at'))

        def reply(prompt):
            if len(self.native.deliveries) == 2:
                return annotate(prompt, '准备交接。', ask=dict(to=REVIEWER, body='请帮我复核这一步。', review=True))
            return '复核完毕。'

        self.native.reply = reply
        try:
            work = self.board('post', body='@' + WRITER + ' 计算并请同事复核。', kind='task', speakers=[WRITER])
            ask = self.eventually(lambda: next((m for m in self.board()['messages']
                                                if m['agent'] == WRITER and '请帮我复核' in m['body']), None))
            board = self.board()
            rows = board['receipt_progress'][str(ask['id'])]
            self.assertEqual([r['reader'] for r in rows], [REVIEWER])
            receipt = rows[0]
            self.assertEqual(receipt['state'], 'sent')
            self.assertEqual(receipt['sent_at'], ask['created_at'])
            self.assertEqual(receipt['stage'], 'talk_queued')
            self.assertFalse(receipt.get('read_at'))
            self.assertFalse(receipt.get('delivered_at'))
            self.assertNotIn(REVIEWER, board['read_by'][str(ask['id'])])
            self.assertIn(board['receipt_progress'][first][0]['state'], ('thinking', 'read'))
            # Move the queued question past the normal 15-minute delivery
            # window. Its recipient is still acknowledged on the first turn.
            db = sqlite3.connect(self.home / 'room.db')
            try:
                with db:
                    changed = db.execute("""UPDATE room_jobs SET created_at=created_at-960000,
                        updated_at=updated_at-960000 WHERE stage='talk_queued' AND source=?""", (ask['id'],))
                    self.assertEqual(changed.rowcount, 1)
                waiting = self.board()['receipt_progress'][str(ask['id'])][0]
                self.assertEqual((waiting['state'], waiting['stage']), ('sent', 'talk_queued'))
            finally:
                db.close()
        finally:
            gate.unlink()
        self.finished(active['request']['id'], 'done')
        self.finished(work['request']['id'], 'done')
        final = self.board()['receipt_progress'][str(ask['id'])][0]
        self.assertEqual(final['state'], 'read')
        self.assertGreaterEqual(final['read_at'], receipt['sent_at'])
        self.assertTrue(final['response_id'])

    def test_busy_native_turn_waits_before_single_delivery(self):
        self.bind_team()
        self.assertTrue(self.board()['admin']['ag_turn_outcome'])
        self.native.running.add(GUEST)
        busy = self.board('post', body='@' + WRITER + ' 请复核。', speakers=[WRITER])
        mid = str(busy['item']['id'])
        job = busy['request']['id']

        def waiting(key):
            row = self.board()['receipt_progress'][key][0]
            return row if row['stage'] == 'talk_busy' else None

        row = self.eventually(lambda: waiting(mid))
        self.assertEqual(row['state'], 'sent')
        self.assertFalse(row.get('read_at') or row.get('delivered_at'))
        self.assertEqual(len(self.native.deliveries), 1)  # invitation only
        with self.native.lock:
            self.native.running.remove(GUEST)
            self.native.reply = '已复核。'
        self.finished(job, 'done')
        self.assertEqual(len(self.native.deliveries), 2)
        self.assertEqual(self.board()['receipt_progress'][mid][0]['state'], 'read')
        self.native.running.add(GUEST)
        second = self.board('post', body='@' + WRITER + ' 可取消。', speakers=[WRITER])
        self.eventually(lambda: waiting(str(second['item']['id'])))
        self.board('request.cancel', id=second['request']['id'])
        self.finished(second['request']['id'], 'cancelled')
        self.assertEqual(len(self.native.deliveries), 2)

    def test_recoverable_step_error_keeps_observing_same_turn(self):
        self.bind_team()
        model = dict(generatorModel=self.native.models[WRITER])

        def start(prompt):
            self.native.running.add(GUEST)
            return [dict(status='CORTEX_STEP_STATUS_DONE', plannerResponse=dict(response='过期的草稿'), metadata=model),
                    dict(status='CORTEX_STEP_STATUS_ERROR', error=dict(message='工具临时失败'))]

        self.native.reply = start
        post = self.board('post', body='@' + WRITER + ' 写一份报告。', speakers=[WRITER])
        mid = str(post['item']['id'])
        self.eventually(lambda: self.board()['receipt_progress'][mid][0].get('read_at'))
        with self.native.lock:
            self.native.steps[GUEST].extend([
                dict(status='CORTEX_STEP_STATUS_DONE', generic={}),
                dict(status='CORTEX_STEP_STATUS_GENERATING', plannerResponse=dict(response='未输出完'), metadata=model)])
        # The listener must poll again after the failure. The final response
        # completes in place without changing the number of native steps.
        index = len(self.native.steps[GUEST]) - 1
        self.eventually(lambda: any(op == 'GetCascadeTrajectorySteps' and req['stepOffset'] == index
                                    for op, req in self.native.calls))
        with self.native.lock:
            self.native.steps[GUEST][-1] = dict(status='CORTEX_STEP_STATUS_DONE',
                                                  plannerResponse=dict(response='已交付报告。'), metadata=model)
            self.native.running.remove(GUEST)
        self.finished(post['request']['id'], 'done')
        board = self.board()
        self.assertEqual([m['body'] for m in board['messages'] if m.get('reply_to') == int(mid)], ['已交付报告。'])
        self.assertEqual(board['receipt_progress'][mid][0]['state'], 'read')
        self.assertEqual(len(self.native.deliveries), 2)

    def test_terminal_tool_failure_cannot_publish_stale_or_partial_answer(self):
        self.bind_team()
        model = dict(generatorModel=self.native.models[WRITER])
        self.native.reply = [
            dict(status='CORTEX_STEP_STATUS_DONE', plannerResponse=dict(response='临时草稿'), metadata=model),
            dict(status='CORTEX_STEP_STATUS_ERROR', error=dict(message='private native error')),
            dict(status='CORTEX_STEP_STATUS_INTERRUPTED', plannerResponse=dict(response='未完整回答'), metadata=model)]
        post = self.board('post', body='@' + WRITER + ' 请处理。', speakers=[WRITER])
        self.eventually(lambda: self.board()['receipt_progress'][str(post['item']['id'])][0].get('read_at'))
        failed = self.finished(post['request']['id'], 'failed')
        self.assertIn('执行失败', failed['detail'])
        board = self.board()
        for text in ('临时草稿', 'private native error', '未完整回答'):
            self.assertNotIn(text, str(board))
        self.assertEqual(len(self.native.deliveries), 2)

    def test_wait_without_pending_question_preserves_work_and_bounds_correction(self):
        self.bind_team()
        self.native.reply = lambda prompt: annotate(prompt, '独立实验已完成。', wait=True,
                                                     todos=[dict(title='合并独立实验记录')])
        work = self.board('post', body='@' + WRITER + ' 请交付。', speakers=[WRITER])
        self.finished(work['request']['id'], 'done')
        board = self.board()
        self.assertEqual(board['messages'][-1]['body'], '独立实验已完成。')
        self.assertEqual(board['messages'][-1]['reply_to'], work['item']['id'])
        self.assertEqual([row['title'] for row in board['tasks']], ['合并独立实验记录'])
        self.assertEqual(len(self.native.deliveries), 2)
        self.native.reply = lambda prompt: annotate(prompt, wait=True)
        empty = self.board('post', body='@' + WRITER + ' 只发一次复核。', speakers=[WRITER])
        failure = self.finished(empty['request']['id'], 'failed')
        self.assertEqual(len(self.native.deliveries), 4)
        self.assertIn('已停止等待', failure['detail'])
        retry = payload(self.native.deliveries[-1]['items'][0]['text'])
        self.assertEqual(retry['board']['collaboration']['inbox'][0]['state'], 'rejected')
        self.assertEqual(retry['user_request']['id'], empty['item']['id'])
        self.assertNotIn('[[room:board:', str(self.board()['messages']))

    def test_scoped_codex_task_write(self):
        self.setup_admin()
        extra = self.root / 'data'
        extra.mkdir()
        paths = [str(self.root), str(extra)]
        self.board('workspaces.save', id='local', mode='custom', paths=paths, version='0')
        job = self.board('invite.add', mode='new', client='codex', model='gpt-6.3-astra', effort='high',
                         target='', session=self.board('invite.catalog')['session'])
        self.judge(self.pickup()[0])
        self.finished(job['request']['id'], 'joined')
        self.assertNotIn('permissions', self.delivered('start'))
        self.assertNotIn('permissions', self.delivered('codex', 1))
        snapshot = self.board()
        member = snapshot['workspaces']['members'][0]
        self.assertTrue(member['can_write_task'])
        args = dict(title='写入测试', assignee=member['name'], contact=snapshot['task_sync'][0]['contact'],
                    workspace_write=True, work_binding='stale')
        self.board('task.add', 409, **args)
        self.assertFalse(self.board()['tasks'])
        args['work_binding'] = member['binding']
        (self.root / 'fresh-reply.txt').write_text('完成。', encoding='utf-8')
        item = self.board('task.add', **args)
        self.finished(item['request']['id'], 'done')
        turn = self.delivered('codex', 2)
        self.assertEqual(turn['permissions'], ':workspace')
        self.assertEqual(turn['runtimeWorkspaceRoots'], paths[:1])
        self.assertNotIn('approvalPolicy', turn)
        self.assertNotIn('sandboxPolicy', turn)
        restored = self.delivered('restore')
        self.assertEqual(restored['threadId'], turn['threadId'])
        self.assertEqual(restored['permissions'], ':read-only')
        self.assertEqual(restored['environments'], [dict(environmentId='local', cwd=paths[0],
                                                         runtimeWorkspaceRoots=paths)])
        (self.root / 'readonly.flag').touch()
        blocked = self.board('task.add', **{**args, 'title': '显式只读配置不能覆盖'})
        self.finished(blocked['request']['id'], 'failed')
        row = self.board()['receipt_progress'][str(blocked['message_id'])][0]
        self.assertEqual((row['state'], row['stage']), ('sent', 'failed'))
        self.assertFalse(row.get('read_at'))
        ordinary = self.board('post', body='@' + member['name'] + ' 请阅读。', speakers=[member['name']],
                              workspace_write=True)
        self.finished(ordinary['request']['id'], 'done')
        self.assertNotIn('permissions', self.delivered('codex', 3))

    def test_full_refresh_pages_privacy_and_review(self):
        self.bind_team()
        self.board('post', body='不应随同步发送的聊天正文')
        evidence = self.board('post', body='第一张任务等待外部数据')['item']
        options = dict(audit=True, refs=[evidence['id']])
        first = self.board('board.preview', **options)
        self.assertEqual(first['members'][0]['parts'], 1)
        for i in range(16):
            self.board('task.add', title=f'里程碑 {i + 1}', group_name='升级')
        self.board('decision.add', title='一致性', body='所有记录按编号对齐。')
        self.board('decision.add', title='私有决策', body='只有用户可见', visibility='personal')
        self.board('board.sync', 409, recipients=first['members'], **options)
        self.assertEqual(len(self.native.deliveries), 1)
        preview = self.board('board.preview', **options)
        member = preview['members'][0]
        self.assertEqual((member['tasks'], member['decisions'], member['parts']), (16, 1, 2))
        suggestion = dict(card='task', id=1, state='blocked', note='原文指出上游未交付')
        self.native.reply = lambda text: json.dumps(dict(received=True, changes=[suggestion])) \
            if payload(text)['part'] == 1 else '[[room:ack]]'
        sync = self.board('board.sync', recipients=[member], **options)
        self.eventually(lambda: self.board()['board_history']['jobs'][0]['ended'], seconds=30)
        board = self.board()
        log = board['board_history']
        self.assertEqual((log['jobs'][0]['received'], log['jobs'][0]['stage']), (2, 'done'))
        self.assertEqual(log['last']['reason'], 'sync')
        self.assertTrue((self.home / 'archives' / sync['archive']['folder'] / 'room.db').is_file())
        pages = [item['items'][0]['text'] for item in self.native.deliveries[1:]]
        self.assertEqual(len(pages), 2)
        self.assertIn(preview['notice'], pages[0])
        self.assertNotIn(preview['notice'], pages[1])
        self.assertEqual(payload(pages[0])['references'][0]['body'], evidence['body'])
        self.assertNotIn('references', payload(pages[1]))
        self.assertNotIn('不应随同步发送的聊天正文', str(pages))
        self.assertNotIn('只有用户可见', str(pages))
        self.assertEqual(len(board['messages']), 3)
        proposal = self.board('board.preview')['suggestions'][0]
        self.assertEqual(proposal['before']['state'], 'todo')
        self.board('board.review', id=proposal['id'], action='accept')
        self.assertEqual(next(t for t in self.board()['tasks'] if t['id'] == 1)['state'], 'blocked')
        self.board('board.review', 409, id=proposal['id'], action='accept')
