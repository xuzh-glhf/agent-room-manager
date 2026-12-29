"""Isolated 2.x scenarios. Exercise the real dispatch, board and receipt paths."""

import json
import re
import sqlite3
from contextlib import closing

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
        stop_listener = self.listen()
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
        return stop_listener

    def test_native_delegation_and_direct_transfer_keep_old_reports_inert(self):
        self.bind_team()
        invitation = self.native.deliveries[0]['items'][0]['text']
        calls = []
        stale = '[[room:board:000000000000]]'

        def reply(prompt):
            calls.append(prompt)
            if len(calls) == 1:
                return '已生成结果。\n' + stale + json.dumps(dict(
                    transfer=dict(op='offer'), todos=[dict(title='不能执行的待办')]))
            if len(calls) == 2:
                return '示例\n' + chr(96) * 3 + 'text\n' + stale + '{}\n' + chr(96) * 3
            return annotate(prompt, '已自行下载，并核对摘要。', todos=[dict(title='检查文件摘要')])

        self.native.reply = reply
        for i in range(3):
            post = self.board('post', body='@' + WRITER + ' 继续核对交付。', speakers=[WRITER])
            self.finished(post['request']['id'], 'done')
            board = self.board()
            message = board['messages'][-1]
            if i == 0:
                self.assertEqual(message['body'], '已生成结果。')
                receipt = message['task_feedback'][0]
                self.assertEqual((receipt['action'], receipt['outcome']), ('transfer', 'rejected'))
                self.assertIn('无需房间编号', receipt['detail'])
                self.assertFalse(board['tasks'])
            elif i == 1:
                self.assertIn(stale, message['body'])
                self.assertNotIn('task_feedback', message)
            else:
                self.assertEqual([card['title'] for card in board['tasks']], ['检查文件摘要'])
        for prompt in [invitation] + calls:
            self.assertIn('subagent', prompt)
            self.assertIn('SFTP', prompt)
            self.assertIn('无需 RoomAdmin', prompt)
            self.assertNotIn('只有看到 accepted', prompt)
        for prompt in calls:
            self.assertEqual(payload(prompt)['board']['reply_marker'],
                             re.search(r'\[\[room:board:[0-9a-f]{12}\]\]', prompt)[0])
        # Archived bad annotations are clarified on the board without
        # changing history, registering a transfer, or executing any action.
        original = '旧说明\n' + stale + '{"transfer":{"op":"offer"}}'
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute('UPDATE messages SET body=? WHERE id=?', (original, message['id']))
            db.execute('DELETE FROM room_task_feedback WHERE message_id=?', (message['id'],))
        shown = self.board()['messages'][-1]
        self.assertEqual(shown['body'], '旧说明')
        self.assertEqual(shown['task_feedback'][0]['outcome'], 'rejected')
        with closing(sqlite3.connect(self.home / 'room.db')) as db:
            self.assertEqual(db.execute('SELECT body FROM messages WHERE id=?', (message['id'],)).fetchone()[0], original)
            self.assertEqual(db.execute('SELECT count(*) FROM room_file_steps').fetchone()[0], 0)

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
        self.assertIn('subagent', peer)
        self.assertIn('SFTP', peer)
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
        self.assertIn(REVIEWER, board['read_by'][str(selected['id'])])
        self.assertIn(WRITER, board['read_by'][str(missing['id'])])
        self.assertNotIn(REVIEWER, board['read_by'][str(original['id'])])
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
            # A peer waiting on another turn can outlive even a day.
            db = sqlite3.connect(self.home / 'room.db')
            try:
                with db:
                    changed = db.execute("""UPDATE room_jobs SET created_at=created_at-90000000,
                        updated_at=updated_at-90000000 WHERE stage='talk_queued' AND source=?""", (ask['id'],))
                    self.assertEqual(changed.rowcount, 1)
                    changed = db.execute("""UPDATE room_jobs SET created_at=created_at-90000000,
                        updated_at=updated_at-90000000 WHERE stage='peer_wait' AND id=?""", (work['request']['id'],))
                    self.assertEqual(changed.rowcount, 1)
                waiting = self.board()['receipt_progress'][str(ask['id'])][0]
                self.assertEqual((waiting['state'], waiting['stage']), ('sent', 'talk_queued'))
            finally:
                db.close()
            # Neither elapsed time nor the room's global message counter
            # should create context references for this conversation.
            for i in range(4):
                self.board('post', body=f'仅写入房间的日志 {i}')
            for i in range(2):
                follow = self.board('post', body=f'@{WRITER} 中途输入 {i}', speakers=[WRITER])
                self.finished(follow['request']['id'], 'done')
        finally:
            gate.unlink()
        self.finished(active['request']['id'], 'done')
        self.finished(work['request']['id'], 'done')
        final = self.board()['receipt_progress'][str(ask['id'])][0]
        self.assertEqual(final['state'], 'read')
        self.assertGreaterEqual(final['read_at'], receipt['sent_at'])
        self.assertTrue(final['response_id'])
        resumed = payload(self.native.deliveries[-1]['items'][0]['text'])
        self.assertEqual(resumed['user_request']['id'], work['item']['id'])
        self.assertNotIn('resume_refs', resumed['board']['collaboration'])

    def test_peer_wait_yields_to_new_user_messages_and_resumes_by_id(self):
        self.bind_team(reviewer=True)
        gate = self.root / 'member-thinking.flag'
        gate.touch()
        (self.root / 'member-reply.txt').write_text('同伴核对完成。', encoding='utf-8')
        calls = []

        def reply(prompt):
            data = payload(prompt)
            calls.append(data)
            if len(calls) == 1:
                return annotate(prompt, ask=dict(to=REVIEWER, body='请单独复核。'))
            if data['user_request']['id'] == calls[0]['user_request']['id']:
                return '依据同伴意见完成原请求。'
            return '独立答复。'

        self.native.reply = reply
        quote = self.board('post', body='只属于原请求的参考。')['item']
        try:
            root = self.board('post', body='@' + WRITER + ' 请先向同伴核对。',
                              speakers=[WRITER], reply_to=quote['id'])
            original = root['item']['id']
            ask = self.eventually(lambda: next((m for m in self.board()['messages']
                                                if m['agent'] == WRITER and '请单独复核' in m['body']), None))
            self.eventually(lambda: self.board()['receipt_progress'][str(ask['id'])][0]['read'])
            # A live annotation can reach the reviewer before the writer's
            # native turn has finished. Only peer_wait releases its slot.
            self.eventually(lambda: self.board()['receipt_progress'][str(original)][0]['stage'] == 'peer_wait',
                            seconds=20)
            busy = {m['name']: m['busy'] for m in self.board('board.preview')['members']}
            self.assertEqual(busy, {WRITER: False, REVIEWER: True})
            messages = [self.board('post', body=f'@{WRITER} 独立用户输入 {i}', speakers=[WRITER],
                                   discussion='none') for i in range(3)]
            for message in messages:
                self.finished(message['request']['id'], 'done')
            state = self.board()
            parked, = state['receipt_progress'][str(original)]
            self.assertEqual((parked['stage'], parked['read'], parked['replied']), ('peer_wait', True, False))
            self.assertEqual([c['user_request']['id'] for c in calls[1:]], [m['item']['id'] for m in messages])
            for data, message in zip(calls[1:], messages):
                self.assertNotIn('reference', data)
                self.assertNotIn('inbox', data['board']['collaboration'])
                self.assertFalse(data['board']['collaboration']['enabled'])
                row, = state['receipt_progress'][str(message['item']['id'])]
                self.assertTrue(row['read'] and row['replied'])
                answer = next(m for m in state['messages'] if m['id'] == row['response_id'])
                self.assertEqual(answer['reply_to'], message['item']['id'])
        finally:
            gate.unlink()
        self.finished(root['request']['id'], 'done')
        self.assertEqual(len(calls), 5)
        resumed = calls[-1]
        self.assertEqual(resumed['user_request']['id'], original)
        self.assertNotIn('独立用户输入', str(resumed))
        collab = resumed['board']['collaboration']
        self.assertEqual(collab['inbox'][0]['original']['body'], '同伴核对完成。')
        self.assertEqual(collab['resume_refs'], [original, quote['id'], ask['id'], collab['inbox'][0]['answer']])
        state = self.board()
        self.assertEqual(state['messages'][-1]['reply_to'], original)
        self.assertTrue(state['receipt_progress'][str(original)][0]['replied'])

    def test_group_arrives_while_two_members_wait_for_busy_third(self):
        self.bind_team(reviewer=True)
        log = self.root / 'codex.jsonl'
        offset = len(log.read_text(encoding='utf-8').splitlines())
        job = self.board('invite.add', mode='new', client='codex', model='gpt-6.3-astra', effort='high',
                         target='', session=self.board('invite.catalog')['session'])
        self.judge(self.pickup(index=offset)[0])
        self.finished(job['request']['id'], 'joined')
        fresh = 'gpt-6.3-astra-high'
        roster = [m['name'] for m in self.board()['speakers']]
        self.assertCountEqual(roster, [REVIEWER, WRITER, fresh])
        gate = self.root / 'member-thinking.flag'
        hold = self.root / 'fresh-thinking.flag'
        gate.touch()
        hold.touch()
        (self.root / 'member-reply.txt').write_text('已核实。', encoding='utf-8')
        (self.root / 'fresh-reply.txt').write_text('已处理当前输入。', encoding='utf-8')

        def rows(mid):
            return {r['reader']: r for r in self.board()['receipt_progress'][str(mid)]}

        def reply(prompt):
            data = payload(prompt)
            if '先咨询' in data['user_request']['text'] and not data['board']['collaboration'].get('inbox'):
                return annotate(prompt, ask=dict(to=REVIEWER, body='请核实第一组。'))
            return '已处理当前输入。'

        self.native.reply = reply
        try:
            base = self.board('post', body='@' + REVIEWER + ' 请继续。', speakers=[REVIEWER])['item']['id']
            self.eventually(lambda: rows(base)[REVIEWER]['read'])
            index = len(log.read_text(encoding='utf-8').splitlines())
            original = self.board('post', body=f'@{WRITER} @{fresh} 先咨询同伴。',
                                  speakers=[m for m in roster if m != REVIEWER])['item']['id']
            turn = self.delivered('codex', index)
            text = turn['input'][0]['text']
            self.assertEqual(payload(text)['recipient'], fresh)
            path = self.root / ('reply-' + turn['clientUserMessageId'] + '.txt')
            path.write_text(annotate(text, ask=dict(to=REVIEWER, body='请核实第二组。')), encoding='utf-8')
            hold.unlink()
            self.eventually(lambda: all(r['stage'] == 'peer_wait' for r in rows(original).values()), seconds=22)
            incoming = [self.board('post', body=f'@所有智能体 新输入 {i}', speakers=roster)['item']['id']
                        for i in range(3)]
            for mid in incoming:
                self.eventually(lambda: all(rows(mid)[name]['replied'] for name in (WRITER, fresh)), seconds=22)
                pending = rows(mid)[REVIEWER]
                self.assertEqual((pending['stage'], pending['read']), ('talk_queued', False))
            self.assertTrue(all(r['stage'] == 'peer_wait' for r in rows(original).values()))
        finally:
            hold.unlink(missing_ok=True)
            gate.unlink()
        self.eventually(lambda: all(r['replied'] for r in rows(original).values()), seconds=36)
        self.eventually(lambda: rows(incoming[-1])[REVIEWER]['replied'], seconds=36)
        for mid in incoming:
            self.assertTrue(all(r['replied'] for r in rows(mid).values()))
        turns = [payload(t['input'][0]['text']) for t in
                 map(json.loads, log.read_text(encoding='utf-8').splitlines()[index:])
                 if '"user_request":' in t['input'][0]['text']]
        for name, expected in [(fresh, [original, *incoming, original]), (REVIEWER, incoming)]:
            self.assertEqual([d['user_request']['id'] for d in turns if d['recipient'] == name], expected)
        resumed = [d for d in turns if d['recipient'] == fresh][-1]['board']['collaboration']
        self.assertEqual(resumed['resume_refs'][0], original)
        self.assertFalse(set(incoming).intersection(resumed['resume_refs']))

    def test_busy_native_turn_waits_before_single_delivery(self):
        self.bind_team(reviewer=True)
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
        others = [self.board('post', body='@' + WRITER + f' 后续 {i}', speakers=[WRITER]) for i in range(3)]
        self.board('request.cancel', id=others[1]['request']['id'])
        self.finished(others[1]['request']['id'], 'cancelled')
        with sqlite3.connect(self.home / 'room.db') as db:
            db.execute("""UPDATE room_jobs SET created_at=created_at-90000000,
                          updated_at=updated_at-90000000 WHERE id=? AND stage='talk_busy'""", (job,))
        db.close()
        independent = self.board('post', body='@' + REVIEWER + ' 独立接收。', speakers=[REVIEWER])
        self.finished(independent['request']['id'], 'done')
        self.eventually(lambda: waiting(mid))
        snapshot = self.board()
        for index in (0, 2):
            pending, = snapshot['receipt_progress'][str(others[index]['item']['id'])]
            self.assertEqual(pending['stage'], 'talk_queued')
            self.assertFalse(pending['read'] or pending['replied'])
        self.assertEqual(len(self.native.deliveries), 1)
        with self.native.lock:
            self.native.running.remove(GUEST)
            self.native.reply = '已复核。'
        self.finished(job, 'done')
        for index in (0, 2):
            self.finished(others[index]['request']['id'], 'done')
        receipts = [payload(d['items'][0]['text'])['user_request']['id'] for d in self.native.deliveries[1:]]
        self.assertEqual(receipts, [int(mid), others[0]['item']['id'], others[2]['item']['id']])
        self.assertEqual(self.board()['receipt_progress'][mid][0]['state'], 'read')
        self.native.running.add(GUEST)
        second = self.board('post', body='@' + WRITER + ' 可取消。', speakers=[WRITER])
        self.eventually(lambda: waiting(str(second['item']['id'])))
        self.board('request.cancel', id=second['request']['id'])
        self.finished(second['request']['id'], 'cancelled')
        self.assertEqual(len(self.native.deliveries), 4)

    def bind_codex_inbox(self):
        self.setup_admin()
        job = self.board('invite.add', mode='existing', client='codex', model='gpt-6.3-astra',
                         effort='ultra', target=MEMBER, session=self.board('invite.catalog')['session'])
        self.judge(self.pickup()[0])
        self.finished(job['request']['id'], 'joined')
        (self.root / 'member-reply.txt').write_text('已处理。', encoding='utf-8')

    def reopen_inbox(self):
        self.port = self.call(self.home, 'daemon', 'start')['ping']['web_port']
        self.session = re.search(r'name="room-session" content="([^"]+)"', self.http(None).decode())[1]

    def test_busy_peer_survives_restart_ahead_of_direct_input(self):
        stop_listener = self.bind_team(reviewer=True)
        self.env.pop('ANTIGRAVITY_CONVERSATION_ID', None)
        self.env['CODEX_THREAD_ID'] = MEMBER  # the mock reviewer's native address
        self.native.running.add(GUEST)
        origin = self.board('post', body='仅交接这一条材料。')['item']
        question = self.call(self.home, 'ask', WRITER, '请按引用独立复核。', '--review',
                             '--as', REVIEWER, '--refs', str(origin['id']))['item']

        def busy():
            row, = self.board()['receipt_progress'][str(question['id'])]
            return row['stage'] == 'talk_busy' and not row['read'] and not row['replied']

        def checks():
            return sum(1 for method, req in list(self.native.calls)
                       if method == 'GetConversation' and req.get('conversationId') == GUEST)

        self.eventually(busy, seconds=16)
        later = self.board('post', body='@' + WRITER + ' 独立的新任务。', speakers=[WRITER])
        self.assertEqual(later['queued_count'], 1)
        count = checks()
        self.eventually(lambda: checks() > count and busy(), seconds=21)
        self.assertEqual(len(self.native.deliveries), 1)
        stop_listener()
        self.call(self.home, 'daemon', 'stop')
        with self.native.lock:
            self.native.running.remove(GUEST)
            self.native.reply = '确认本次对照条件。'
        self.reopen_inbox()
        self.listen()
        self.finished(later['request']['id'], 'done')
        self.assertEqual(len(self.native.deliveries), 3)
        first, second = [payload(row['items'][0]['text']) for row in self.native.deliveries[1:]]
        self.assertEqual(first['peer_request']['id'], question['id'])
        self.assertIn(origin['body'], str(first))
        self.assertEqual(second['user_request']['id'], later['item']['id'])
        self.assertNotIn(origin['body'], str(second))
        answers = self.call(self.home, 'answers', str(question['id']), '--as', REVIEWER)
        self.assertFalse(answers['pending'])
        self.assertEqual(answers['answers'][0]['original']['body'], '确认本次对照条件。')

    def test_dual_handoff_separates_read_and_answer(self):
        self.bind_team(reviewer=True)
        old = self.call(self.home, 'post', '--as', REVIEWER, '@' + WRITER + ' 请复核旧材料')['item']
        selected = [self.board('post', body=word)['item'] for word in ('筛查条件，仅供复核', '对照组定义')]
        hidden = self.board('post', body='这一条没有指定，不应泄露')['item']
        snapshot = self.board()
        self.native.running.add(GUEST)
        self.native.reply = '[[room:pass]]'
        (self.root / 'member-reply.txt').write_text('第一人明确答复。', encoding='utf-8')
        start = self.board('post', body=f'@{REVIEWER} @{WRITER} 继续上次协作。', kind='msg', discussion='allow',
                           speakers=[REVIEWER, WRITER], reply_to=old['id'], refs=[s['id'] for s in selected],
                           work_bindings={m['name']: m['binding'] for m in snapshot['workspaces']['members']})
        mid = str(start['item']['id'])

        def receipts():
            return {r['reader']: r for r in self.board()['receipt_progress'][mid]}

        self.eventually(lambda: receipts()[WRITER]['stage'] == 'talk_busy' and receipts()[REVIEWER]['replied'],
                        seconds=18)
        self.assertFalse(receipts()[WRITER]['read'])
        with self.native.lock:
            self.native.running.remove(GUEST)
        self.eventually(lambda: receipts()[WRITER]['stage'] == 'done', seconds=20)
        after = receipts()
        self.assertTrue(after[WRITER]['read'] and not after[WRITER]['replied'])
        self.assertTrue(after[REVIEWER]['read'] and after[REVIEWER]['replied'])
        parent = self.board()['receipt_progress'][str(old['id'])]
        self.assertTrue(next(r for r in parent if r['reader'] == WRITER)['read'])
        self.assertEqual(len(self.native.deliveries), 2)
        calls = (self.root / 'codex.jsonl').read_text(encoding='utf-8').splitlines()
        turns = [t['input'][0]['text'] for t in map(json.loads, calls)
                 if t['threadId'] == MEMBER and '"user_request":' in t['input'][0]['text']]
        self.assertEqual(len(turns), 1)
        for prompt in (self.native.deliveries[-1]['items'][0]['text'], turns[0]):
            data = payload(prompt)
            self.assertEqual(data['reference']['text'], old['body'])
            self.assertEqual([s['id'] for s in data['board']['collaboration']['references']], [s['id'] for s in selected])
            self.assertNotIn(hidden['body'], prompt)

    def test_restore_only_unsent_inputs_on_restart(self):
        self.bind_codex_inbox()
        gate = self.root / 'member-thinking.flag'
        gate.touch()
        original = self.board('post', body='已交付的原文，不重复启动。', speakers=[REVIEWER])
        first = original['item']['id']
        self.eventually(lambda: self.board()['receipt_progress'][str(first)][0]['read'])
        evidence = self.board('post', body='保留这条原文。')['item']
        second = self.board('post', body='第二条', speakers=[REVIEWER], reply_to=first, refs=[evidence['id']])
        third = self.board('post', body='第三条', speakers=[REVIEWER], kind='task', discussion='none')
        invalid = self.board('post', body='失效的目标', speakers=[REVIEWER])
        archive = self.board('board.archive')['archive']
        with sqlite3.connect(self.home / 'archives' / archive['folder'] / 'room.db') as backup:
            self.assertEqual(backup.execute("SELECT count(inbox) FROM room_jobs").fetchone(), (0,))
            self.assertEqual(backup.execute("SELECT count(*) FROM room_jobs WHERE ended=0").fetchone(), (4,))
        backup.close()
        self.call(self.home, 'daemon', 'stop')
        with sqlite3.connect(self.home / 'room.db') as db:
            rows = db.execute("SELECT id,inbox FROM room_jobs WHERE ended=0 ORDER BY id").fetchall()
            self.assertEqual([bool(r[1]) for r in rows], [False, True, True, True])
            changed = json.loads(rows[-1][1])
            changed['contact'] = 'a different conversation'
            db.execute('UPDATE room_jobs SET inbox=? WHERE id=?', (json.dumps(changed), rows[-1][0]))
        db.close()
        gate.unlink()
        self.reopen_inbox()
        self.finished(original['request']['id'], 'cancelled')
        self.finished(invalid['request']['id'], 'cancelled')
        self.finished(second['request']['id'], 'done')
        self.finished(third['request']['id'], 'done')
        calls = (self.root / 'codex.jsonl').read_text(encoding='utf-8').splitlines()[2:]
        requests = [payload(json.loads(c)['input'][0]['text']) for c in calls]
        self.assertEqual([r['user_request']['id'] for r in requests], [first, second['item']['id'], third['item']['id']])
        self.assertEqual(requests[1]['reference']['text'], original['item']['body'])
        self.assertIn(evidence['body'], str(requests[1]))
        self.assertNotIn(evidence['body'], str(requests[2]))
        history = self.board()['receipt_progress']
        self.assertTrue(history[str(first)][0]['read'])
        self.assertFalse(history[str(first)][0]['replied'])
        self.assertFalse(history[str(invalid['item']['id'])][0]['read'])

    def test_native_queue_renews_without_resubmitting_or_reading(self):
        self.bind_codex_inbox()
        gate = self.root / 'member-queued.flag'
        gate.touch()
        request = self.board('post', body='请排队。', speakers=[REVIEWER])
        mid, job = str(request['item']['id']), request['request']['id']
        self.eventually(lambda: self.board()['receipt_progress'][mid][0].get('delivered_at'))
        with sqlite3.connect(self.home / 'room.db') as db:
            db.execute('UPDATE room_jobs SET created_at=created_at-90000000,updated_at=updated_at-100000 WHERE id=?', (job,))
            stamp, = db.execute('SELECT updated_at FROM room_jobs WHERE id=?', (job,)).fetchone()
        try:
            self.eventually(lambda: db.execute('SELECT updated_at FROM room_jobs WHERE id=?', (job,)).fetchone()[0] > stamp,
                            seconds=16)
            row, = self.board()['receipt_progress'][mid]
            self.assertEqual((row['state'], row['read'], row['replied']), ('sent', False, False))
            self.assertTrue(row['native_queued'])
            self.assertFalse(any(a['state'] == 'delayed' and a.get('source') == int(mid) for a in self.board()['activity']))
        finally:
            db.close()
            gate.unlink()
        self.finished(job, 'done')
        self.assertTrue(self.board()['receipt_progress'][mid][0]['replied'])
        self.assertEqual(len((self.root / 'codex.jsonl').read_text(encoding='utf-8').splitlines()), 3)
        (self.root / 'mixed-input.flag').touch()
        mixed = self.board('post', body='这一条与另一条外部输入在同一回合。', speakers=[REVIEWER])
        self.finished(mixed['request']['id'], 'failed')
        final = self.board()
        receipt, = final['receipt_progress'][str(mixed['item']['id'])]
        self.assertEqual((receipt['state'], receipt['read'], receipt['replied']), ('read', True, False))
        self.assertNotIn('unrelated-private-output', str(final))

    def test_retry_peer_preserves_original_question_and_only_one_target(self):
        self.bind_team(reviewer=True)
        reference = self.board('post', body='只附这一条依据。')['item']
        gate = self.root / 'mixed-input.flag'
        gate.touch()
        calls = []

        def reply(prompt):
            calls.append(payload(prompt))
            if len(calls) == 1:
                return annotate(prompt, discuss=dict(to=[REVIEWER], body='请补充一条理由。', refs=[reference['id']]))
            return '先保留此项分歧。'

        self.native.reply = reply
        user = self.board('post', body='@' + WRITER + ' 这里是仅限发起人的背景。', speakers=[WRITER])
        old = self.eventually(lambda: next((j for j in self.board()['requests']
                                          if j['mode'] == 'discuss' and j['stage'] == 'failed'), None), seconds=24)
        self.finished(user['request']['id'], 'done')
        gate.unlink()
        self.assertTrue(old['can_retry'])
        jid, mid = old['id'], old['source']
        # Simulate an older failed delivery retained across an upgrade. Its
        # original parent has ended, and the warning is older than 15 minutes.
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute('DELETE FROM room_delivery_routes WHERE job_id=?', (jid,))
            db.execute('UPDATE room_jobs SET updated_at=updated_at-3600000 WHERE id=?', (jid,))
        before = self.board()
        self.assertEqual(before['receipt_progress'][str(mid)][0]['retry_job'], jid)
        preview = self.board('request.retry.preview', id=jid)
        self.assertEqual((preview['profile'], preview['source'], preview['message']['author']), (REVIEWER, mid, WRITER))
        self.assertEqual((preview['reply_to'], preview['refs']), (0, [reference['id']]))
        self.assertNotIn('仅限发起人', str(preview))
        self.assertNotIn(MEMBER, str(preview))
        self.board('request.retry', 409, id=jid, key=preview['key'])
        self.board('request.retry', 409, id=jid, confirm=True, key='stale')
        self.assertEqual(len(self.board()['requests']), len(before['requests']))
        (self.root / 'member-reply.txt').write_text('这里是补充理由。', encoding='utf-8')
        retry = dict(id=jid, key=preview['key'], confirm=True)
        new = self.board('request.retry', **retry)['request']
        self.board('request.retry', 409, **retry)
        self.assertEqual((new['source'], new['mode'], new['profile']), (mid, 'discuss', REVIEWER))
        self.finished(new['id'], 'done')
        after = self.board()
        self.assertEqual(len(calls), 2)
        self.assertEqual([m['id'] for m in after['messages'] if m['kind'] == 'proposal'], [mid])
        response, = [m for m in after['messages'] if m.get('reply_to') == mid and m['agent'] == REVIEWER]
        row, = after['receipt_progress'][str(mid)]
        self.assertEqual((row['stage'], row['response_id'], row['retry_of']), ('done', response['id'], jid))
        self.assertNotIn('stopped_at', row)
        self.assertNotIn('retry_job', row)
        original = next(j for j in after['requests'] if j['id'] == jid)
        self.assertEqual((original['retry_id'], original['can_retry']), (new['id'], False))
        prompt = self.delivered('codex', 4)['input'][0]['text']
        self.assertIn('手动重试', prompt)
        data = payload(prompt)
        self.assertEqual(data['peer_request']['id'], mid)
        self.assertNotIn('user_request', data)
        self.assertNotIn('仅限发起人', prompt)
        self.assertEqual(data['board']['collaboration']['references'][0]['body'], reference['body'])
        self.assertFalse(data['board']['collaboration']['enabled'])
        self.assertNotIn('unrelated-private-output', str(after))
        self.assertEqual(len((self.root / 'codex.jsonl').read_text(encoding='utf-8').splitlines()), 5)

    def test_retry_broadcast_queues_one_recipient_and_survives_restart(self):
        stop = self.bind_team(reviewer=True)
        gate = self.root / 'mixed-input.flag'
        gate.touch()
        self.native.reply = '我已经回答。'
        sent = self.board('post', body='一起讨论这个问题。', speakers=[REVIEWER, WRITER])
        mid = sent['item']['id']
        jobs = [j for j in self.board()['requests'] if j['source'] == mid and j['mode'] == 'direct']
        failed, = [j['id'] for j in jobs if j['profile'] == REVIEWER]
        done, = [j['id'] for j in jobs if j['profile'] == WRITER]
        self.finished(failed, 'failed')
        gate.unlink()
        self.finished(done, 'done')
        self.board('request.retry.preview', 409, id=done)
        preview = self.board('request.retry.preview', id=failed)
        held = self.root / 'member-thinking.flag'
        held.touch()
        busy = self.board('post', body='@' + REVIEWER + ' 手头的另一项工作。', speakers=[REVIEWER])
        self.eventually(lambda: self.board()['receipt_progress'][str(busy['item']['id'])][0]['read'])
        retry = self.board('request.retry', confirm=True, id=failed, key=preview['key'])['request']
        self.assertEqual(retry['stage'], 'talk_queued')
        self.assertEqual(len(self.native.deliveries), 2)
        stop()
        self.call(self.home, 'daemon', 'stop')
        held.unlink()
        (self.root / 'member-reply.txt').write_text('我也回答。', encoding='utf-8')
        self.reopen_inbox()
        self.finished(retry['id'], 'done')
        result = self.board()
        progress = result['receipt_progress'][str(mid)]
        self.assertEqual({j['reader'] for j in progress if j['replied']}, {REVIEWER, WRITER})
        self.assertEqual(len(self.native.deliveries), 2)
        self.assertNotIn('手头的另一项工作', self.delivered('codex', 5)['input'][0]['text'])
        self.assertEqual(len([m for m in result['messages'] if m['body'] == '一起讨论这个问题。']), 1)

    def test_retry_rejects_replacement_and_will_not_repeat_a_pass(self):
        self.bind_codex_inbox()
        gate = self.root / 'mixed-input.flag'
        gate.touch()
        first = self.board('post', body='看看是否有补充。', speakers=[REVIEWER])
        jid = first['request']['id']
        self.finished(jid, 'failed')
        preview = self.board('request.retry.preview', id=jid)
        # An invitation replacement can display exactly the same model name.
        with closing(sqlite3.connect(self.home / 'room.db')) as db:
            with db:
                old, = db.execute('SELECT job_id FROM room_introductions WHERE reader=?', (REVIEWER,)).fetchone()
                db.execute('UPDATE room_introductions SET job_id=? WHERE reader=?', (jid + 1, REVIEWER))
            self.board('request.retry', 409, id=jid, confirm=True, key=preview['key'])
            self.board('request.retry.preview', 409, id=jid)
            with db:
                db.execute('UPDATE room_introductions SET job_id=? WHERE reader=?', (old, REVIEWER))
        gate.unlink()
        (self.root / 'member-reply.txt').write_text('[[room:pass]]', encoding='utf-8')
        new = self.board('request.retry', id=jid, key=preview['key'], confirm=True)['request']
        self.finished(new['id'], 'done')
        self.board('request.retry.preview', 409, id=new['id'])
        row, = self.board()['receipt_progress'][str(first['item']['id'])]
        self.assertTrue(row['skipped'] and row['read'] and not row['replied'])
        self.assertNotIn('retry_job', row)

    def test_retry_task_checks_version_and_never_duplicates_card(self):
        self.bind_codex_inbox()
        gate = self.root / 'mixed-input.flag'
        gate.touch()
        failed = self.board('post', body='@' + REVIEWER + ' 只做一项工作。', speakers=[REVIEWER], kind='task')
        jid, mid = failed['request']['id'], failed['item']['id']
        self.finished(jid, 'failed')
        gate.unlink()
        preview = self.board('request.retry.preview', id=jid)
        task, = self.board()['tasks']
        self.assertEqual((preview['task_id'], task['state']), (task['id'], 'blocked'))
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute('UPDATE tasks SET updated_at=updated_at+1 WHERE id=?', (task['id'],))
        self.board('request.retry', 409, id=jid, key=preview['key'], confirm=True)
        valid = self.board('request.retry.preview', id=jid)
        self.assertNotEqual(valid['key'], preview['key'])
        new = self.board('request.retry', id=jid, key=valid['key'], confirm=True)['request']
        self.finished(new['id'], 'done')
        card, = self.board()['tasks']
        self.assertEqual((card['id'], card['dispatch_id'], card['message_id']), (task['id'], new['id'], mid))
        self.assertEqual(payload(self.delivered('codex', 3)['input'][0]['text'])['task_id'], task['id'])
        self.board('request.retry.preview', 409, id=jid)

    def test_busy_inbox_preserves_large_bursts(self):
        self.bind_codex_inbox()
        (self.root / 'member-thinking.flag').touch()
        head = self.board('post', body='先完成这一项。', speakers=[REVIEWER])
        self.eventually(lambda: self.board()['receipt_progress'][str(head['item']['id'])][0]['read'])
        ids = [self.board('post', body=f'逐条保存第 {i} 条', speakers=[REVIEWER])['item']['id'] for i in range(52)]
        snapshot = self.board()
        self.assertEqual([m['id'] for m in snapshot['messages'] if m['id'] in ids], ids)
        for mid in ids:
            row, = snapshot['receipt_progress'][str(mid)]
            self.assertEqual((row['stage'], row['read'], row['replied']), ('talk_queued', False, False))
        with sqlite3.connect(self.home / 'room.db') as db:
            cached = db.execute("SELECT source FROM room_jobs WHERE ended=0 AND inbox IS NOT NULL ORDER BY id")
            self.assertEqual([r[0] for r in cached], ids)
        db.close()
        self.assertEqual(len((self.root / 'codex.jsonl').read_text(encoding='utf-8').splitlines()), 3)

    def test_context_recovers_failed_pickup_without_replaying_it(self):
        self.bind_team()
        earlier = self.board('post', body='不要隐式补读上一级。')['item']
        reference = self.board('post', body='显式附上这条证据。')['item']
        # A different project is a definite refusal, never a busy retry.
        project = self.native.project
        self.native.project = '00000000-0000-4000-8000-000000000333'
        failed = self.board('post', body='@' + WRITER + ' 第一次请复核。', speakers=[WRITER],
                            reply_to=earlier['id'])
        mid = failed['item']['id']
        self.finished(failed['request']['id'], 'failed')
        before = self.board()['receipt_progress'][str(mid)][0]
        self.assertEqual(before['stage'], 'failed')
        self.assertFalse(before.get('read_at'))
        self.board('post', 400, body='@' + WRITER + ' 重复引用', speakers=[WRITER],
                   reply_to=mid, refs=[mid])
        with self.native.lock:
            self.native.project = project
            self.native.reply = '此次仅答复新的续接要求。'
        post = self.board('post', body='@' + WRITER + ' 请继续上次的工作。', speakers=[WRITER],
                          reply_to=mid, refs=[reference['id']])
        self.eventually(lambda: self.board()['receipt_progress'][str(mid)][0].get('read_at'))
        now = self.board()
        row, = now['receipt_progress'][str(mid)]
        self.assertEqual((row['state'], row['stage']), ('read', 'failed'))
        self.assertEqual(row['context_at'], row['read_at'])
        self.assertTrue(row['read'])
        self.assertFalse(row['replied'])
        self.assertGreater(row['read_at'], row['stopped_at'])
        self.assertFalse(row.get('response_id'))
        self.assertIn(WRITER, now['read_by'][str(reference['id'])])
        self.assertNotIn(WRITER, now['read_by'][str(earlier['id'])])
        self.finished(post['request']['id'], 'done')
        self.assertEqual(len(self.native.deliveries), 2)  # invitation + continuation
        data = payload(self.native.deliveries[-1]['items'][0]['text'])
        self.assertEqual(data['reference']['text'], failed['item']['body'])
        self.assertEqual(data['board']['collaboration']['references'][0]['body'], reference['body'])
        self.assertNotIn(earlier['body'], str(data))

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

    def project_fixture(self):
        self.bind_codex_inbox()
        primary, extra = self.root / '另一个项目', self.root / 'readable'
        primary.mkdir()
        extra.mkdir()
        self.board('workspaces.save', id='local', mode='custom', paths=[str(primary), str(extra)], version='0')
        return str(primary)

    def project_settings(self, primary, enabled=True):
        work = self.board()['workspaces']
        member = next(a for a in work['members'] if a['name'] == REVIEWER)
        machine = next(m for m in work['machines'] if m['id'] == 'local')
        self.assertTrue(member['can_write_user'])
        self.assertNotIn('user_write_seal', member)
        return dict(id=member['id'], version=member['version'], binding=member['binding'],
                    primary=primary, machine_version=machine['version'], enabled=enabled)

    def test_member_project_access_is_scoped_and_revocable(self):
        primary = self.project_fixture()
        off = self.project_settings(primary)
        self.board('workspaces.access', 409, **{**off, 'primary': str(self.root)})
        self.board('workspaces.access', 409, **{**off, 'enabled': 'true'})
        self.board('workspaces.access', 409, **{**off, 'id': 'local'})
        self.assertTrue(self.board('workspaces.access', **off)['user_write'])
        self.board('workspaces.access', 409, **off)
        enabled = self.project_settings(primary, False)
        self.assertNotEqual(off['binding'], enabled['binding'])
        post = dict(body='请核对并更新本地交付。', speakers=[REVIEWER], discussion='allow')
        self.board('post', 409, **post, work_bindings={REVIEWER: off['binding']})
        self.board('post', 409, **post)
        start = self.board('post', **post, work_bindings={REVIEWER: enabled['binding']})
        self.finished(start['request']['id'], 'done')
        self.assertTrue(self.board()['receipt_progress'][str(start['item']['id'])][0]['replied'])
        branch = self.delivered('project')
        self.assertTrue(branch['ephemeral'] and branch['excludeTurns'])
        self.assertEqual(branch['threadId'], MEMBER)
        self.assertEqual(branch['permissions'], ':workspace')
        self.assertEqual(branch['cwd'], primary)
        self.assertEqual(branch['runtimeWorkspaceRoots'], [primary])
        self.assertNotIn('approvalPolicy', branch)
        self.assertNotIn('sandboxPolicy', branch)
        turn = self.delivered('codex', 2)
        self.assertNotEqual(turn['threadId'], MEMBER)
        self.assertNotIn('permissions', turn)
        workspace = payload(turn['input'][0]['text'])['board']['workspace']
        self.assertEqual(workspace['primary'], primary)
        self.assertIn('授权', workspace['edit'])
        self.assertFalse((self.root / 'restore.jsonl').exists())
        card = self.board('task.add', title='整理当前交付', assignee=REVIEWER,
                          contact=self.board()['task_sync'][0]['contact'], work_binding=enabled['binding'])
        self.finished(card['request']['id'], 'done')
        self.assertEqual(self.delivered('project', 1)['cwd'], primary)
        after = self.board('post', **{**post, 'body': '继续。'}, work_bindings={REVIEWER: enabled['binding']})
        self.finished(after['request']['id'], 'done')
        continuation = payload(self.delivered('codex', 4)['input'][0]['text'])
        self.assertEqual(continuation['previous_exchange']['request_id'], card['message_id'])
        self.assertGreater(continuation['previous_exchange']['reply_id'], card['message_id'])
        self.assertEqual(len(continuation['previous_exchange']), 2)
        self.assertNotIn(post['body'], json.dumps(continuation, ensure_ascii=False))
        self.assertFalse(self.board('workspaces.access', **enabled)['user_write'])
        self.board('post', 409, **post, work_bindings={REVIEWER: enabled['binding']})
        ordinary = self.board('post', **post)
        self.finished(ordinary['request']['id'], 'done')
        self.assertEqual(self.delivered('codex', 5)['threadId'], MEMBER)

    def test_project_branch_retains_selected_originals_within_read_limit(self):
        primary = self.project_fixture()
        # Both originals fit the user input limit. Together they exceed
        # the carry-over budget, so the older one gets an ID only.
        hidden, large, small, latest = [self.board('post', body=text)['item'] for text in
                                        ('无关消息不应被带入。', '原' * 8000, '已约定的来源和摘要。', '接收方的确认。')]
        self.board('workspaces.access', **self.project_settings(primary))
        settings = self.project_settings(primary, False)
        (self.root / 'project-fetch.txt').write_text('\n'.join(json.dumps(dict(fetch=ids)) for ids in
            ([large['id'], small['id']], [latest['id']], [large['id']])), encoding='utf-8')
        post = self.board('post', body='@' + REVIEWER + ' 请接着核对。', speakers=[REVIEWER],
                          work_bindings={REVIEWER: settings['binding']})
        self.finished(post['request']['id'], 'done')
        prompts = [self.delivered('codex', index)['input'][0]['text'] for index in range(2, 6)]
        for prompt in prompts:
            self.assertNotIn(hidden['body'], prompt)
            self.assertIn('subagent', prompt)
            self.assertIn('SFTP', prompt)
        _, first, second, final = [payload(p)['board']['collaboration'] for p in prompts]
        self.assertEqual([row['original']['body'] for row in first['inbox']], [large['body'], small['body']])
        self.assertEqual([row['body'] for row in second['previous_reads']], [small['body']])
        self.assertEqual(second['omitted_reads'], [large['id']])
        self.assertEqual(second['inbox'][0]['original']['body'], latest['body'])
        self.assertEqual(final['inbox'][0]['original']['body'], large['body'])
        self.assertEqual(final['reads_left'], 2)
        self.assertEqual({row['id'] for row in final['previous_reads']}, {small['id'], latest['id']})

    def test_project_transfer_callback_is_local_one_time_and_revocable(self):
        self.room_bin = self.room_bin.parent / 'test-review' / 'room.exe'
        self.env.update(ROOM_MANAGER_CLI=str(self.room_bin))
        primary = self.project_fixture()
        self.board('workspaces.access', **self.project_settings(primary))
        settings = self.project_settings(primary, False)
        folder = self.root / '另一个项目'
        dialog, choice = folder / 'dialog-open.flag', folder / 'test-decision.txt'

        def submit(mode):
            (self.root / 'project-command.txt').write_text(mode, encoding='utf-8')
            post = self.board('post', body='@' + REVIEWER + ' 接收已约定的文件。', speakers=[REVIEWER],
                              work_bindings={REVIEWER: settings['binding']})
            return post['request']['id'], post['item']['id']

        for index, mode in enumerate(('wrong-turn', 'unknown', 'other', 'outside')):
            job, _ = submit(mode)
            reply = self.delivered('review', index)
            self.assertTrue('error' in reply or reply['result']['decision'] == 'decline')
            self.finished(job, 'done')
            self.assertFalse(dialog.exists())

        for index, mode in enumerate(('no', 'yes', 'cancel', 'revoke'), 4):
            dialog.unlink(missing_ok=True)
            choice.unlink(missing_ok=True)
            job, source = submit('correct')
            event = self.eventually(lambda: next((a for a in self.board()['activity'] if
                                    a.get('job') == job and a.get('review_key')), None))
            self.assertEqual(event['state'], 'approval')
            self.assertNotIn('sftp.exe', str(self.board()))
            self.assertEqual(self.board()['receipt_progress'][str(source)][0]['state'], 'read')
            key = event['review_key']
            self.board('command.review', 409, id=job, key='stale')
            self.board('command.review', 409, id=job, key=key, decision='accept')
            self.assertFalse(dialog.exists())
            self.board('command.review', id=job, key=key)
            self.eventually(dialog.exists)
            self.board('command.review', 409, id=job, key=key)
            if mode == 'revoke':
                self.board('workspaces.access', **settings)
            elif mode == 'cancel':
                self.board('request.cancel', id=job)
            choice.write_text('no' if mode == 'no' else 'yes', encoding='utf-8')
            result = self.delivered('review', index)
            self.assertEqual(result['result']['decision'], 'accept' if mode == 'yes' else 'decline')
            self.eventually(lambda: not any(a.get('job') == job for a in self.board()['activity']))
            self.board('command.review', 409, id=job, key=key)

    def test_project_branch_reports_actual_client_activity(self):
        primary = self.project_fixture()
        self.board('workspaces.access', **self.project_settings(primary))
        settings = self.project_settings(primary, False)
        gate = self.root / 'project-activity.txt'
        gate.write_text('active', encoding='utf-8')
        try:
            post = self.board('post', body='@' + REVIEWER + ' 核对本次交付。', speakers=[REVIEWER],
                              work_bindings={REVIEWER: settings['binding']})
            job, source = post['request']['id'], post['item']['id']

            def observed():
                data = self.board()
                event = next((a for a in data['activity'] if a.get('job') == job and
                              a.get('stage') == 'talk_read' and a['state'] == expected), None)
                if event:
                    return event, data['receipt_progress'][str(source)][0]

            for flag, expected in [('active', 'thinking'), ('waitingOnApproval', 'approval'),
                                   ('waitingOnUserInput', 'input'), ('idle', 'waiting'),
                                   ('active', 'thinking'), ('notLoaded', 'waiting')]:
                temp = gate.with_suffix('.next')
                temp.write_text(flag, encoding='utf-8')
                temp.replace(gate)
                event, receipt = self.eventually(observed)
                self.assertEqual(receipt['state'], 'thinking' if expected == 'thinking' else 'read')
                self.assertFalse(receipt['replied'])
                self.assertTrue(event.get('project_branch'))
                self.assertNotIn(primary, json.dumps(event, ensure_ascii=False))
        finally:
            gate.unlink(missing_ok=True)
        self.finished(job, 'done')
        data = self.board()
        self.assertFalse(any(a.get('job') == job for a in data['activity']))
        self.assertTrue(data['receipt_progress'][str(source)][0]['replied'])

    def test_member_project_access_checks_pending_and_refuses_expansion(self):
        primary = self.project_fixture()
        self.board('workspaces.access', **self.project_settings(primary))
        settings = self.project_settings(primary, False)
        gate = self.root / 'workspace-busy.flag'
        gate.touch()
        post = dict(body='@' + REVIEWER + ' 请继续。', speakers=[REVIEWER],
                    work_bindings={REVIEWER: settings['binding']})
        item = self.board('post', **post)
        self.eventually(lambda: self.board()['receipt_progress'][str(item['item']['id'])][0]['stage'] == 'talk_busy')
        self.board('workspaces.access', **settings)
        self.board('workspaces.access', **self.project_settings(primary))
        gate.unlink()
        self.finished(item['request']['id'], 'failed')
        self.assertFalse((self.root / 'project.jsonl').exists())
        access = self.project_settings(primary, False)
        post['work_bindings'] = {REVIEWER: access['binding']}
        for name in ('readonly.flag', 'wrong-roots.flag', 'mixed-input.flag'):
            flag = self.root / name
            flag.touch()
            item = self.board('post', **post)
            self.finished(item['request']['id'], 'failed')
            flag.unlink()
            if name != 'mixed-input.flag':
                self.assertEqual(len((self.root / 'codex.jsonl').read_text(encoding='utf-8').splitlines()), 2)
        self.assertFalse(any(row['body'] == '项目工作已完成。' for row in self.board()['messages']))
        for first in (str(self.root), primary):
            current = self.project_settings(primary)
            self.board('workspaces.save', id='local', version=current['machine_version'], mode='custom',
                       paths=[first, str(self.root / 'readable')])
            self.assertFalse(self.board()['workspaces']['members'][0]['user_write'])
        self.board('workspaces.access', 409, **access)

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
        gate = self.root / 'workspace-busy.flag'
        gate.touch()
        item = self.board('task.add', **args)
        self.eventually(lambda: self.board()['receipt_progress'][str(item['message_id'])][0]['stage'] == 'talk_busy')
        self.assertFalse((self.root / 'restore.jsonl').exists())
        gate.unlink()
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

    def test_client_version_migrates_only_known_room_archives(self):
        self.setup_admin()
        status = self.board()['board_history']['client_sync']
        current = status['current_client_version']
        self.assertEqual(status['oldest_client_version'], current)
        self.assertFalse(status['needs_full_sync'])
        folders = [self.board('board.archive')['archive']['folder'] for _ in range(4)]
        self.call(self.home, 'daemon', 'stop')
        for folder, version in zip(folders, ('1.9.10', '1.9.9', '1.0.0', None)):
            path = self.home / 'archives' / folder / 'snapshot.json'
            obj = json.loads(path.read_text(encoding='utf-8-sig'))
            obj['version'] = version
            if version == '1.0.0':
                obj['room'] = 'another-room'
            path.write_text(json.dumps(obj if version else None), encoding='utf-8')
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute('DROP TABLE room_client_version')
        self.reopen_inbox()
        migrated = self.board('board.preview')['history']['client_sync']
        self.assertEqual(migrated['oldest_client_version'], '1.9.9')
        self.assertTrue(migrated['needs_full_sync'])
        self.board('board.archive')
        self.call(self.home, 'daemon', 'stop')
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute("UPDATE room_client_version SET observed_version='2.0.1'")
        self.reopen_inbox()
        self.assertEqual(self.board()['board_history']['client_sync'], migrated)
        self.call(self.home, 'daemon', 'stop')
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute('DELETE FROM room_client_version')
            db.execute('DELETE FROM room_board_archives')
        self.reopen_inbox()
        unknown = self.board()['board_history']['client_sync']
        self.assertIsNone(unknown['oldest_client_version'])
        self.assertTrue(unknown['needs_full_sync'])

    def test_client_version_waits_for_all_pages_and_recipients(self):
        stop = self.bind_team(reviewer=True)
        old = self.board('board.archive')['archive']
        manifest = self.home / 'archives' / old['folder'] / 'snapshot.json'
        old['version'] = '1.9.0'
        manifest.write_text(json.dumps(old), encoding='utf-8')
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute("UPDATE room_client_version SET oldest_client_version='2.0.0'")
        for i in range(17):
            self.board('task.add', title=f'同步范围 {i}')

        def status():
            return self.board()['board_history']['client_sync']

        def sync_to(target):
            preview = self.board('board.preview')
            row = next(m for m in preview['members'] if m['name'] == target)
            self.assertEqual(row['parts'], 2)
            sync = self.board('board.sync', recipients=[row])
            self.eventually(lambda: any(j['source'] == sync['message_id'] and j['ended']
                                        for j in self.board()['board_history']['jobs']), seconds=30)
            return self.board()['board_history']['jobs'][0]

        self.assertCountEqual(status()['remaining'], [WRITER, REVIEWER])
        self.native.reply = lambda text: '[[room:ack]]' if payload(text)['part'] == 1 else '没有收到'
        failed = sync_to(WRITER)
        self.assertEqual((failed['received'], failed['stage']), (1, 'failed'))
        self.assertCountEqual(status()['remaining'], [WRITER, REVIEWER])
        self.native.reply = '[[room:ack]]'
        self.assertEqual(sync_to(WRITER)['stage'], 'done')
        partial = status()
        self.assertEqual(partial['remaining'], [REVIEWER])
        self.assertTrue(partial['needs_full_sync'])
        self.assertIsNone(partial['last_full_sync_at'])
        stop()
        self.call(self.home, 'daemon', 'stop')
        self.reopen_inbox()
        self.assertEqual(status(), partial)
        (self.root / 'member-reply.txt').write_text('[[room:ack]]', encoding='utf-8')
        self.assertEqual(sync_to(REVIEWER)['stage'], 'done')
        final = status()
        self.assertFalse(final['needs_full_sync'])
        self.assertTrue(final['last_full_sync_at'])
        self.assertEqual(final['oldest_client_version'], final['current_client_version'])
        self.assertEqual(final['remaining'], [])
        self.call(self.home, 'daemon', 'stop')
        self.reopen_inbox()
        self.assertEqual(status(), final)
        # A legacy room can have one successful manual snapshot per member.
        # Never combine partial coverage from different client versions.
        self.call(self.home, 'daemon', 'stop')
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute('DROP TABLE room_client_version')
        self.reopen_inbox()
        self.assertEqual(status()['oldest_client_version'], final['current_client_version'])
        self.assertTrue(status()['last_full_sync_at'])
        self.call(self.home, 'daemon', 'stop')
        with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
            db.execute('DROP TABLE room_client_version')
            folder = db.execute("SELECT folder FROM room_board_archives WHERE reason='sync' "
                                "ORDER BY rowid DESC LIMIT 1").fetchone()[0]
        manifest = self.home / 'archives' / folder / 'snapshot.json'
        other = json.loads(manifest.read_text(encoding='utf-8-sig'))
        other['version'] = '2.0.2'
        manifest.write_text(json.dumps(other), encoding='utf-8')
        self.reopen_inbox()
        self.assertEqual(status()['oldest_client_version'], '1.9.0')
        self.assertTrue(status()['needs_full_sync'])
        self.assertIsNone(status()['last_full_sync_at'])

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
        self.assertIn('subagent', pages[0])
        self.assertIn('SFTP', pages[0])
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
