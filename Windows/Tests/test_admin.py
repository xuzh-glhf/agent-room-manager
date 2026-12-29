"""Exercise actual loopback, stdio MCP, SQLite, and Windows child processes.
Only the two paid model clients are replaced by a local transport fixture.
"""
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import tempfile
import time

from mock_antigravity import LocalAntigravity


PRIMARY = '00000000-0000-4000-8000-000000000001'
MEMBER = '00000000-0000-4000-8000-000000000002'
PROJECT = '00000000-0000-4000-8000-000000000004'
SECONDARY = '00000000-0000-4000-8000-000000000005'
GUEST = '00000000-0000-4000-8000-000000000006'
TICKET = r'\b[0-9a-f]{32}(?:[0-9a-f]{32})?\b'


class AdminTests:
    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        temp = tempfile.TemporaryDirectory(prefix='admin-clients-', dir=cls.room_bin.parent)
        cls.addClassCleanup(temp.cleanup)
        cls.codex = Path(temp.name) / 'codex.exe'
        cls.ag = Path(temp.name) / 'language_server.exe'
        compiler = Path(os.environ['SystemRoot']) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        subprocess.run([compiler, '/nologo', '/codepage:65001', '/r:System.Web.Extensions.dll',
                        '/out:' + str(cls.codex), Path(__file__).with_name('MockClient.cs')], check=True)
        shutil.copyfile(cls.codex, cls.ag)

    def setup_admin(self, bind=True):
        self.home, room = self.create('admin')
        self.port = room['ping']['web_port']
        html = self.http(None).decode()
        self.session = re.search(r'name="room-session" content="([^"]+)"', html)[1]
        self.assertIn('邀请已有智能体', html)
        self.assertIn('新建智能体', html)
        self.native = LocalAntigravity(PROJECT)
        self.addCleanup(self.native.close)
        self.agent_env = dict(ANTIGRAVITY_CONVERSATION_ID=SECONDARY,
                              ANTIGRAVITY_LS_ADDRESS=self.native.address,
                              ANTIGRAVITY_CSRF_TOKEN='local-only')
        self.bind = ['admin', 'bind', '--codex', self.codex, '--project', self.root, '--thread', PRIMARY,
                     '--ag-thread', SECONDARY, '--ag-profile', 'gemini-hydrogen-high', '--ag-project', PROJECT,
                     '--ag-existing', GUEST, '--existing-profile', 'gemini-helium-medium']
        if bind:
            result = self.call(self.home, *self.bind)
            self.assertEqual(result['admin']['profile'], 'gpt-6.3-astra-high')
            self.assertNotIn(PRIMARY, json.dumps(result))
            self.assertNotIn(SECONDARY, json.dumps(result))

    def http(self, payload, expected=200):
        connection = HTTPConnection('127.0.0.1', self.port, timeout=8)
        try:
            if payload is None:
                connection.request('GET', '/')
            else:
                connection.request('POST', '/api', body=json.dumps(payload).encode(), headers={
                    'Origin': f'http://127.0.0.1:{self.port}', 'X-Room-Session': self.session,
                    'Content-Type': 'application/json'})
            response = connection.getresponse()
            body = response.read()
            self.assertEqual(response.status, expected, body[:500])
            return body if payload is None else json.loads(body)
        finally:
            connection.close()

    def board(self, op='board', expected=200, **kwargs):
        return self.http(dict(op=op, **kwargs), expected)

    def mcp_admin(self, role, name, error=False, team=False, **kwargs):
        steps = [{'method': 'initialize', 'params': {'protocolVersion': '2025-06-18'}},
                 {'method': 'tools/list'},
                 {'method': 'tools/call', 'params': {'name': 'room_admin_' + name, 'arguments': kwargs}}]
        stream = ''.join(json.dumps(dict(jsonrpc='2.0', id=i + 1, **msg)) + '\n' for i, msg in enumerate(steps))
        process = subprocess.run([self.room_bin, '--home', self.home, 'mcp', '--admin', role, *(['--team'] if team else [])],
                                 cwd=self.root, env=self.env, text=True, encoding='utf-8', capture_output=True,
                                 timeout=15, input=stream, check=True)
        rows = [json.loads(line) for line in process.stdout.splitlines()]
        self.assertEqual(len(rows), 3)
        self.assertEqual({tool['name'] for tool in rows[1]['result']['tools']},
                         {'room_admin_inbox', 'room_admin_' + ('route' if role == 'codex' else 'receipt')})
        if error:
            self.assertTrue('error' in rows[2] or rows[2]['result']['isError'])
            return
        self.assertFalse(rows[2]['result']['isError'], rows[2])
        return json.loads(rows[2]['result']['content'][0]['text'])

    def eventually(self, condition, seconds=12):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            result = condition()
            if result:
                return result
            time.sleep(0.1)
        self.fail('Timed out waiting for a transport transition: ' + str(self.board().get('requests', [])))

    def delivered(self, client, index=0):
        def read():
            path = self.root / (client + '.jsonl')
            try:
                lines = path.read_text(encoding='utf-8').splitlines()
                if len(lines) > index:
                    return json.loads(lines[index])
            except (OSError, json.JSONDecodeError):
                pass
        return self.eventually(read)

    def pickup(self, role='codex', index=0, forbidden=''):
        message = self.delivered(role, index)
        if role == 'codex':
            self.assertEqual(message['threadId'], PRIMARY)
            prompt = message['input'][0]['text']
            self.assertNotIn('mcp-call', prompt)
            self.assertNotIn('PowerShell', prompt)
            self.assertNotRegex(prompt, TICKET)
            self.assertNotIn('sandbox', message)
            self.assertNotIn('approvalPolicy', message)
            if forbidden:
                self.assertNotIn(forbidden, prompt)
            # The room delivers only the MCP instructions. The app-server
            # correlation id is intentionally useless as an MCP ticket.
            data = json.loads(prompt.split('\n数据区\n', 1)[1])
            return message['clientUserMessageId'], dict(category=data['operation'], request_id=data['id'],
                                                       instructions=prompt, room=data['room'], data=data)
        self.assertEqual(message[1], 'send-message')
        self.assertEqual(message[-2], SECONDARY)
        wake = message[-1]
        self.assertIn('room_admin_inbox', wake)
        if forbidden:
            self.assertNotIn(forbidden, wake)
        ticket = re.search(TICKET, wake)[0]
        self.assertNotIn(ticket, json.dumps(self.board()))
        return ticket, self.mcp_admin(role, 'inbox', ticket=ticket)

    def judge(self, code, route='local', reply='同意', **extra):
        tmp = self.root / ('partial-' + code)
        tmp.write_text(json.dumps(dict(route=route, reply=reply, **extra)), encoding='utf-8')
        tmp.replace(self.root / ('reply-' + code + '.txt'))

    def finished(self, job_id, stage):
        def check():
            return next((row for row in self.board()['requests'] if row['id'] == job_id and row['ended']), None)
        row = self.eventually(check, seconds=20)
        self.assertEqual(row['stage'], stage, row)
        return row

    def listen(self, team=False):
        proc = subprocess.Popen([self.room_bin, '--home', self.home, 'ag', 'listen', '--agentapi', self.ag,
                                 *(['--team'] if team else [])],
                                env={**self.env, **self.agent_env}, cwd=self.root, stdout=subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL)
        def stop():
            if proc.poll() is None:
                proc.terminate()
            proc.wait(timeout=6)
        self.addCleanup(stop)
        self.eventually(lambda: self.board()['admin']['ag_ready'], seconds=18)
        return stop

    def test_two_roomadmins_use_mcp(self):
        self.setup_admin()
        self.listen()
        request = self.call(self.home, 'admin', 'test')['request']
        self.assertEqual(request['stage'], 'queued')
        admin, job = self.pickup()
        self.assertEqual(job['category'], 'test')
        self.mcp_admin('antigravity', 'inbox', True, ticket=admin)
        self.mcp_admin('codex', 'receipt', True, decision='report', ticket=admin)
        self.mcp_admin('codex', 'route', True, ticket=admin, route='local', reply='改道')
        self.assertFalse((self.root / 'antigravity.jsonl').exists())
        self.judge(admin, 'antigravity')
        self.mcp_admin('codex', 'inbox', True, ticket=admin)
        secondary, info = self.pickup('antigravity')
        self.assertNotEqual(secondary, admin)
        self.assertEqual(job['request_id'], info['request_id'])
        self.mcp_admin('antigravity', 'receipt', True, ticket=secondary, decision='approve')
        receipt = self.mcp_admin('antigravity', 'receipt', ticket=secondary, decision='report')
        self.assertEqual(receipt['stage'], 'done')
        self.mcp_admin('antigravity', 'receipt', True, ticket=secondary, decision='report')
        board = self.board()
        self.assertEqual(board['messages'] + board['agents'] + board['tasks'] + board['decisions'], [])
        self.assertEqual([e['tool'] for e in board['requests'][0]['mcp']],
                         ['room_admin_inbox', 'room_admin_route', 'room_admin_inbox', 'room_admin_receipt'])
        self.assertNotIn(secondary, json.dumps(board))
        self.assertNotIn(admin, json.dumps(board))

    def test_admin_scope_and_atomic_actions(self):
        self.setup_admin()
        for op in ['admin.mcp', 'admin.reload', 'admin.test', 'ag.take', 'invite.accept']:
            self.board(op, 403)
        self.call(self.home, 'post', '--as', 'RoomAdmin', '伪造', ok=False)
        self.call(self.home, 'post', '--as', 'gpt-6.2-sol-low', '@RoomAdmin 不得触发')
        self.board('post', body='a@RoomAdmin @RoomAdmin1 @roomadmin.extra')
        self.assertFalse(self.board()['requests'])
        self.board('post', body='@RoomAdmin 只读问题', read_only=True)
        code, data = self.pickup(forbidden='不得触发')
        self.assertIn('只读问题', data['instructions'])
        self.judge(code, actions=[dict(op='task.add', title='越权')])
        self.finished(data['request_id'], 'failed')
        self.assertFalse(self.board()['tasks'])

        self.board('post', body='@roomadmin 请记录任务和决策', manage=True)
        code, data = self.pickup(index=1)
        self.judge(code, actions=[dict(op='task.add', title='回滚'), dict(op='claim', pattern='x')])
        self.finished(data['request_id'], 'failed')
        self.assertFalse(self.board()['tasks'])

        self.board('post', body='@roomadmin 请记录任务和决策', manage=True)
        code, data = self.pickup(index=2)
        self.judge(code, reply='已处理 @RoomAdmin', actions=[
            dict(op='task.add', title='设计评审'), dict(op='decision.add', title='方案', body='A')])
        self.finished(data['request_id'], 'done')
        board = self.board()
        self.assertEqual(len(board['requests']), 3)
        self.assertEqual(board['tasks'][0]['title'], '设计评审')
        self.assertEqual(board['decisions'][0]['agent'], 'RoomAdmin')
        self.assertEqual(board['messages'][-1]['agent'], 'RoomAdmin')
        self.board('post', body='@RoomAdmin 更新任务', manage=True)
        code, data = self.pickup(index=3)
        self.board('task.update', id=1, state='doing')
        self.judge(code, actions=[dict(op='task.update', id=1, state='done')])
        self.finished(data['request_id'], 'failed')
        self.assertEqual(self.board()['tasks'][0]['state'], 'doing')

        self.board('post', body='@RoomAdmin 更新决策 #1')
        code, data = self.pickup(index=4)
        self.board('request.cancel', id=data['request_id'])
        self.judge(code, actions=[dict(op='decision.update', id=1, body='迟到')])
        self.finished(data['request_id'], 'cancelled')
        self.assertEqual(self.board()['decisions'][0]['body'], 'A')

    def test_named_project_and_per_room_revocation(self):
        self.setup_admin()
        policy = self.board()['admin_policy']
        rights = {k: flag for k, flag in policy.items() if k != 'version'}
        self.assertEqual(set(rights), {'tasks', 'decisions', 'dispatch', 'invite', 'remove', 'projects', 'remote', 'settings'})
        self.assertTrue(all(rights.values()))
        # Local-only lookup must never contact any SSH aliases on the test machine.
        body = '@RoomAdmin 把本机项目“其他项目”中的“已保存的对话”拉进群，负责复核报告'
        first = self.board('post', body=body, manage_members=True, admin_version=policy['version'])
        code, review = self.pickup()
        self.assertEqual(review['data']['message'], body)
        rights['projects'] = False
        self.board('admin.policy', version=policy['version'], rights=rights)
        self.board('admin.policy', 409, version=policy['version'], rights=rights)
        self.judge(code, actions=[dict(op='member.invite', mode='existing', scope='local',
                                       project='其他项目', title='已保存的对话', note='复核报告')])
        self.finished(first['request']['id'], 'failed')
        self.board('post', 409, body=body, manage_members=True, admin_version=policy['version'])
        self.assertFalse(self.board()['speakers'])

    def test_invite_modes_and_acknowledgement(self):
        self.setup_admin()
        self.listen()
        catalog = self.board('invite.catalog')
        self.assertEqual([t['id'] for t in catalog['codex_threads']], [MEMBER])
        self.assertEqual(catalog['codex'][0]['efforts'], ['high', 'ultra'])
        invite = dict(client='codex', mode='existing', model='gpt-6.3-astra', effort='ultra',
                      session=catalog['session'], target=MEMBER)
        self.board('invite.add', 400, **{**invite, 'effort': 'low'})
        self.board('invite.add', 400, **{**invite, 'target': PRIMARY})
        self.board('invite.add', **invite)
        self.board('invite.add', 409, **invite)
        self.assertFalse(self.board()['agents'])
        code, _ = self.pickup()
        self.judge(code)
        self.assertEqual(self.delivered('codex', 1)['threadId'], MEMBER)
        self.eventually(lambda: self.board()['requests'][0]['stage'] == 'joined')
        self.assertEqual(self.board()['agents'][0]['name'], 'gpt-6.3-astra-ultra')
        invite.update(mode='new', target='', session=self.board('invite.catalog')['session'])
        self.board('invite.add', 409, **invite)
        invite.update(effort='high')
        self.board('invite.add', **invite)
        code, _ = self.pickup(index=2)
        self.judge(code)
        fresh = self.delivered('codex', 3)
        self.assertEqual(fresh['effort'], 'high')
        self.assertNotEqual(fresh['threadId'], PRIMARY)
        start = self.delivered('start')
        self.assertNotIn('sandbox', start)
        self.assertNotIn('approvalPolicy', start)
        self.assertNotIn('room.exe', fresh['input'][0]['text'])
        self.eventually(lambda: len(self.board()['agents']) == 2)
        invite.update(client='antigravity', model='gemini-helium', effort='medium', mode='existing',
                      target=GUEST, session=self.board('invite.catalog')['session'])
        self.board('invite.add', 400, **{**invite, 'target': SECONDARY})
        self.board('invite.add', 400, **{**invite, 'effort': 'high'})
        self.board('invite.add', **invite)
        code, _ = self.pickup(index=4)
        self.judge(code, 'antigravity')
        secondary, data = self.pickup('antigravity')
        self.assertIn('gemini-helium-medium', data['instructions'])
        self.mcp_admin('antigravity', 'receipt', ticket=secondary, decision='approve')
        self.eventually(lambda: self.native.deliveries)
        sent = self.native.deliveries[0]
        self.assertEqual(sent['cascadeId'], GUEST)
        self.assertEqual(sent['cascadeConfig']['plannerConfig']['planModel'], 'MODEL_HELIUM_MEDIUM')
        self.assertNotIn('invite accept', sent['items'][0]['text'])
        self.assertNotIn('UpdateConversationAnnotations', [method for method, _ in self.native.calls])
        self.eventually(lambda: len(self.board()['agents']) == 3)
        invite.update(model='gemini-hydrogen', effort='high', mode='new', target='', review='inherit')
        # Joining invalidates an earlier catalogue. A new invitation must
        # use the freshly opened form, never reuse the previous recipient.
        self.assertIn('列表已刷新', self.board('invite.add', 409, **invite)['error'])
        invite['session'] = self.board('invite.catalog')['session']
        job = self.board('invite.add', **invite)['request']
        code, _ = self.pickup(index=5)
        self.judge(code, 'antigravity')
        secondary, _ = self.pickup('antigravity', 1)
        self.native.actual_model = 'MODEL_CARBON_MEDIUM'
        self.mcp_admin('antigravity', 'receipt', ticket=secondary, decision='approve')
        self.finished(job['id'], 'failed')
        self.assertEqual(self.native.deliveries[1]['cascadeConfig']['plannerConfig']['planModel'],
                         'MODEL_HYDROGEN_HIGH')
        self.assertEqual(len(self.board()['agents']), 3)
        self.assertEqual(len(self.native.deliveries), 2)

    def test_private_quota_bypasses_models_and_history(self):
        self.setup_admin()
        self.listen()
        def read_usage():
            rows = self.board('usage.read', client='all')['usage']
            return rows if len(rows) == 2 and all(row['at'] for row in rows) else None
        rows = self.eventually(read_usage)
        self.assertIn('75%', rows[0]['text'])
        self.assertIn('5.5', rows[0]['text'])
        self.assertIn('75%', rows[1]['text'])
        self.assertFalse(self.native.deliveries)
        self.assertFalse((self.root / 'codex.jsonl').exists())
        for key in ('messages', 'requests', 'tasks', 'agents'):
            self.assertFalse(self.board()[key])

    def test_chat_invitation_and_native_task_delivery(self):
        self.setup_admin()
        self.listen()
        body = '@RoomAdmin 帮我叫个 Carbon 高，别名称为核对员。我稍后给目标，再讨论分工。'
        self.board('post', body=body, manage_members=True)
        code, data = self.pickup()
        self.assertEqual(data['category'], 'mention')
        self.assertEqual(data['data']['message'], body)
        self.assertNotIn('changes', data['data'])
        self.judge(code, actions=[dict(op='member.invite', mode='new', model='Gemini Carbon',
                                       effort='high', alias='核对员', defer=True)])
        ticket, _ = self.pickup('antigravity', forbidden=body)
        self.mcp_admin('antigravity', 'receipt', ticket=ticket, decision='approve')
        name = 'gemini-4-carbon-high'
        self.eventually(lambda: any(row['name'] == name for row in self.board()['speakers']), seconds=20)
        annotations = [req for method, req in self.native.calls if method == 'UpdateConversationAnnotations']
        self.assertEqual(annotations[0]['annotations']['permissionPreset'], 'AGENT_PERMISSION_PRESET_AUTO')
        self.assertEqual(len(self.native.deliveries), 1)
        invite = self.native.deliveries[0]
        self.assertEqual(invite['cascadeConfig']['plannerConfig']['planModel'], 'MODEL_CARBON_HIGH')
        self.assertNotIn('room.exe', invite['items'][0]['text'])
        self.native.reply = '核对结果'
        first = self.board('post', body='原文' * 100)['item']
        work = self.board('post', body='@' + name + ' 核对这条消息', reply_to=first['id'],
                          speakers=[name], kind='task', discussion='none')
        self.finished(work['request']['id'], 'done')
        self.assertEqual(len(self.native.deliveries), 2)
        task = self.native.deliveries[1]
        self.assertEqual(task['cascadeId'], invite['cascadeId'])
        prompt = task['items'][0]['text']
        self.assertNotIn(body, prompt)
        content = json.loads(prompt.rsplit('\n', 1)[1])
        self.assertEqual(content['user_request']['author'], '用户')
        self.assertEqual(content['user_request']['text'], work['item']['body'])
        self.assertEqual(content['reference']['text'], first['body'])
        board = self.board()
        result = board['messages'][-1]
        self.assertEqual((result['agent'], result['body'], result['reply_to']),
                         (name, '核对结果', work['item']['id']))
        card = board['tasks'][0]
        self.assertEqual((card['state'], card['owner'], card['message_id'], card['result_id']),
                         ('doing', name, work['item']['id'], None))
        self.board('task.update', id=card['id'], state='done')
        self.assertEqual(self.board()['tasks'][0]['state'], 'done')

    def test_greeting_handoff_and_optional_replies(self):
        self.setup_admin()
        self.listen()
        # Pre-existing member with a legacy acknowledgement, no invented greeting.
        catalog = self.board('invite.catalog')
        incumbent = self.board('invite.add', client='codex', mode='existing', model='gpt-6.3-astra',
                               effort='ultra', session=catalog['session'], target=MEMBER)
        self.judge(self.pickup()[0])
        self.finished(incumbent['request']['id'], 'joined')
        self.assertFalse(self.board()['messages'])
        old, new = 'gpt-6.3-astra-ultra', 'gemini-4-carbon-high'
        self.board('post', body='@' + old + ' 不转发这条定向消息')
        self.board('post', body='本周目标是核对来源')
        self.board('task.add', title='核对来源清单')
        self.board('decision.add', title='范围', body='优先一手资料')
        body = '@RoomAdmin 邀请 Carbon High，负责核对资料和来源'
        request = self.board('post', body=body, manage_members=True)['item']
        code, review = self.pickup(index=2)
        self.assertEqual(review['data']['message'], body)
        self.judge(code, actions=[dict(op='member.invite', mode='new', model='Gemini Carbon',
                                       effort='high', note='核对资料和来源')])
        ticket, _ = self.pickup('antigravity')
        self.native.reply = json.dumps(dict(joined=True, greeting='大家好！', context='none',
                                            responsibility='核对来源'))
        self.mcp_admin('antigravity', 'receipt', ticket=ticket, decision='approve')
        code, alignment = self.pickup(index=3, forbidden='不转发这条定向消息')
        self.assertEqual(alignment['category'], 'alignment')
        facts = alignment['data']['brief']
        self.assertEqual(facts['tasks'][0]['title'], '核对来源清单')
        self.assertEqual(facts['decisions'][0]['excerpt'], '优先一手资料')
        self.assertEqual(facts['recent_public'][-1]['excerpt'], '本周目标是核对来源')
        hello = self.board()['messages'][-1]
        self.assertEqual((hello['kind'], hello['agent'], hello['reply_to']), ('greeting', new, request['id']))
        self.assertTrue(hello['body'].startswith('@所有人 大家好！'))
        self.assertIn('Gemini Carbon', hello['body'])
        self.assertIn('High', hello['body'])
        self.assertIn('没有相关项目上下文', hello['body'])
        answer = self.root / 'member-reply.txt'
        answer.write_text(json.dumps(dict(update='清单已经整理好。', responsibility='复核方案')), encoding='utf-8')
        self.native.reply = json.dumps(dict(update='已收到清单。', responsibility='逐项核对原始资料'))
        self.judge(code, reply='请交接资料来源，分别确认下一步。')
        self.eventually(lambda: any(a.get('confirmed_focus') == '逐项核对原始资料'
                                    for a in self.board()['agents']), seconds=25)
        board = self.board()
        kickoff, shared, confirmed = board['messages'][-3:]
        self.assertEqual(kickoff['agent'], 'RoomAdmin')
        self.assertIsNone(kickoff.get('reply_to'))
        self.assertNotIn('reply', kickoff)
        self.assertTrue(kickoff['body'].startswith('@所有智能体 '))
        self.assertEqual([shared['agent'], confirmed['agent']], [old, new])
        self.assertEqual([shared['reply_to'], confirmed['reply_to']], [kickoff['id']] * 2)
        self.assertEqual(set(board['receipt_to'][str(request['id'])]), {'RoomAdmin'})
        self.assertEqual(set(board['receipt_to'][str(kickoff['id'])]), {old, new})
        # Old rooms have a synthetic reply edge. The panel hides the edge,
        # while both the original row and the two genuine replies survive.
        database = sqlite3.connect(self.home / 'room.db')
        try:
            database.execute('UPDATE messages SET reply_to=? WHERE id=?', (hello['id'], kickoff['id']))
            database.commit()
            legacy = self.board()['messages'][-3:]
            self.assertIsNone(legacy[0].get('reply_to'))
            self.assertNotIn('reply', legacy[0])
            self.assertEqual([m['reply']['id'] for m in legacy[1:]], [kickoff['id']] * 2)
            self.assertEqual(database.execute('SELECT reply_to FROM messages WHERE id=?',
                                              (kickoff['id'],)).fetchone()[0], hello['id'])
        finally:
            database.close()
        brief = json.loads(self.native.deliveries[1]['items'][0]['text'].split('\n', 1)[1])
        self.assertEqual(brief['updates'][0]['id'], shared['id'])
        self.assertEqual(brief['room_assignment'], '核对资料和来源')
        self.assertNotIn('不转发这条定向消息', str(brief))
        answer.write_text('[[room:pass]]', encoding='utf-8')
        self.native.reply = '有一项资料需要补充。'
        sent = self.board('post', body='补充一个背景', speakers=[old, new], discussion='allow')
        self.assertTrue(sent['optional_reply'])
        topic = sent['item']['id']
        self.eventually(lambda: all(r['ended'] for r in self.board()['requests']
                                    if r['source'] == topic), seconds=25)
        board = self.board()
        self.assertEqual([m['agent'] for m in board['messages'] if m.get('reply_to') == topic], [new])
        progress = {r['reader']: r for r in board['receipt_progress'][str(topic)]}
        self.assertTrue(progress[old]['skipped'])
        self.assertTrue(progress[old]['read'])
        self.assertFalse(progress[old]['replied'])
        self.assertEqual(progress[old]['state'], 'read')
        self.assertIsNotNone(progress[old]['read_at'])
        self.assertIsNone(progress[old].get('answered_at'))
        self.assertIsNone(progress[old].get('response_id'))
        self.assertEqual(progress[new]['state'], 'read')
        self.assertTrue(progress[new]['read'] and progress[new]['replied'])
        self.assertGreaterEqual(progress[new]['answered_at'], progress[new]['read_at'])
        self.assertEqual(progress[new]['response_id'], board['messages'][-1]['id'])
        self.assertEqual(sum(r['category'] == 'alignment' for r in board['requests']), 1)

    def test_unbound_and_cancel_on_rebind(self):
        self.setup_admin(bind=False)
        cfg = self.call(self.home, 'config', 'admin-antigravity')
        self.assertEqual(json.loads(cfg['config'])['mcpServers']['agent-room-admin']['args'],
                         ['mcp', '--admin', 'antigravity'])
        self.assertIn('["mcp","--admin","codex"]', self.call(self.home, 'config', 'admin-codex')['config'])
        self.assertFalse(self.board()['admin']['bound'])
        manual = self.board('invite.add', session=self.board('invite.catalog')['session'], mode='new',
                            client='codex', model='gpt-6.3-astra', effort='high')['request']
        self.assertTrue(manual['manual'])
        self.assertIn('gpt-6.3-astra-high', manual['prompt'])
        self.board('post', 409, body='@RoomAdmin 未绑定')
        self.assertFalse(self.board()['messages'])
        self.call(self.home, *self.bind)
        self.call(self.home, 'admin', 'test')
        code, _ = self.pickup()
        self.call(self.home, 'admin', 'unbind')
        self.mcp_admin('codex', 'route', True, ticket=code, route='antigravity', reply='过期')
        self.assertEqual(self.board()['requests'][0]['stage'], 'cancelled')
        self.assertFalse(self.board()['admin']['bound'])
        self.call(self.home, *self.bind)
        self.call(self.home, 'admin', 'test')
        self.call(self.home, 'daemon', 'stop')
        self.call(self.home, 'daemon', 'start')
        status = self.call(self.home, 'admin', 'status')
        self.assertEqual(status['requests'][0]['stage'], 'cancelled')
        self.assertTrue(status['admin']['bound'])

    def test_shared_admin_new_rooms_and_ticket_isolation(self):
        self.setup_admin(bind=False)
        before, _ = self.create('before', '--no-start')
        self.call(self.home, *self.bind, '--default')
        self.assertTrue(self.call(None, 'admin', 'defaults')['inherit'])
        self.listen(team=True)
        new, _ = self.create('after', home=self.root / 'custom & 测试')
        status = self.call(new, 'admin', 'status')
        self.assertTrue(status['admin']['shared'])
        self.assertFalse(self.call(before, 'admin', 'status')['admin']['bound'])
        self.call(new, 'admin', 'test')
        correlation, data = self.pickup()
        self.assertEqual(data['room'], 'after')
        self.judge(correlation, 'antigravity')
        code = re.search(TICKET, self.delivered('antigravity')[-1])[0]
        self.assertEqual(len(code), 64)
        self.assertTrue(code.startswith(status['room_id']))
        other_id = self.call(self.home, 'admin', 'status')['room_id']
        self.mcp_admin('antigravity', 'inbox', True, team=True, ticket=other_id + code[32:])
        self.mcp_admin('antigravity', 'inbox', True, ticket=code)
        self.mcp_admin('codex', 'inbox', True, team=True, ticket=code)
        self.assertEqual(self.call(None, 'mcp-call', '--admin', 'antigravity', '--team', 'inbox', code)['room'], 'after')
        self.call(None, 'mcp-call', '--admin', 'antigravity', '--team', 'receipt', code, 'report')
        self.assertEqual(self.call(new, 'admin', 'status')['requests'][0]['stage'], 'done')
        self.assertFalse(self.board()['requests'])
        self.call(None, 'admin', 'defaults', 'off')
        standalone, _ = self.create('standalone', '--no-start')
        self.assertFalse(self.call(standalone, 'admin', 'status')['admin']['bound'])
        self.assertTrue(self.call(new, 'admin', 'status')['admin']['bound'])
        self.call(self.home, 'admin', 'unbind')
        self.assertFalse(self.board()['admin']['bound'])
        self.assertTrue(self.call(new, 'admin', 'status')['admin']['bound'])
