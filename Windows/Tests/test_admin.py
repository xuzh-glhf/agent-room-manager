"""Exercise actual loopback, stdio MCP, SQLite, and Windows child processes.
Only the two paid model clients are replaced by a local transport fixture.
"""
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time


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
        self.agent_env = dict(ANTIGRAVITY_CONVERSATION_ID=SECONDARY, ANTIGRAVITY_LS_ADDRESS='test-only')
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
            wake = message['input'][0]['text']
        else:
            self.assertEqual(message[1], 'send-message')
            self.assertEqual(message[-2], SECONDARY)
            wake = message[-1]
        self.assertIn('room_admin_inbox', wake)
        if forbidden:
            self.assertNotIn(forbidden, wake)
        ticket = re.search(TICKET, wake)[0]
        self.assertNotIn(ticket, json.dumps(self.board()))
        inbox = self.mcp_admin(role, 'inbox', ticket=ticket)
        return ticket, inbox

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
        self.eventually(lambda: self.board()['admin']['ag_online'])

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
        self.mcp_admin('codex', 'route', ticket=admin, route='antigravity', reply='同意')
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
        self.board('post', body='@RoomAdmin 只读问题')
        code, data = self.pickup(forbidden='只读问题')
        self.assertIn('只读问题', data['instructions'])
        self.mcp_admin('codex', 'route', True, ticket=code, route='local', reply='x',
                       actions=[dict(op='task.add', title='越权')])
        self.mcp_admin('codex', 'route', ticket=code, route='local', reply='只读答复 @RoomAdmin')
        self.board('post', body='@roomadmin 请记录任务和决策', manage=True)
        code, _ = self.pickup(index=1)
        self.mcp_admin('codex', 'route', True, ticket=code, route='local', reply='失败回滚',
                       actions=[dict(op='task.add', title='回滚'), dict(op='claim', pattern='x')])
        self.assertFalse(self.board()['tasks'])
        self.mcp_admin('codex', 'route', ticket=code, route='local', reply='已处理', actions=[
            dict(op='task.add', title='设计评审'), dict(op='decision.add', title='方案', body='A')])
        board = self.board()
        self.assertEqual(len(board['requests']), 2)
        self.assertEqual(board['tasks'][0]['title'], '设计评审')
        self.assertEqual(board['decisions'][0]['agent'], 'RoomAdmin')
        self.assertEqual(board['messages'][-1]['agent'], 'RoomAdmin')
        self.board('post', body='@RoomAdmin 更新任务', manage=True)
        code, _ = self.pickup(index=2)
        self.board('task.update', id=1, state='doing')
        self.mcp_admin('codex', 'route', True, ticket=code, reply='过期更新', route='local',
                       actions=[dict(op='task.update', id=1, state='done')])
        self.assertEqual(self.board()['tasks'][0]['state'], 'doing')
        self.board('request.cancel', id=3)
        self.mcp_admin('codex', 'route', True, ticket=code, reply='迟到', route='local')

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
        self.mcp_admin('codex', 'route', ticket=code, route='local', reply='允许')
        self.assertEqual(self.delivered('codex', 1)['threadId'], MEMBER)
        self.eventually(lambda: self.board()['requests'][0]['stage'] == 'joined')
        self.assertEqual(self.board()['agents'][0]['name'], 'gpt-6.3-astra-ultra')
        invite.update(mode='new', target='', session=self.board('invite.catalog')['session'])
        self.board('invite.add', 409, **invite)
        invite.update(effort='high')
        self.board('invite.add', **invite)
        code, _ = self.pickup(index=2)
        self.mcp_admin('codex', 'route', ticket=code, route='local', reply='允许')
        fresh = self.delivered('codex', 3)
        self.assertEqual(fresh['effort'], 'high')
        self.assertNotEqual(fresh['threadId'], PRIMARY)
        self.eventually(lambda: len(self.board()['agents']) == 2)
        invite.update(client='antigravity', model='gemini-helium', effort='medium', mode='existing',
                      target=GUEST, session=self.board('invite.catalog')['session'])
        self.board('invite.add', 400, **{**invite, 'target': SECONDARY})
        self.board('invite.add', 400, **{**invite, 'effort': 'high'})
        self.board('invite.add', **invite)
        code, _ = self.pickup(index=4)
        self.mcp_admin('codex', 'route', ticket=code, route='antigravity', reply='同意邀请')
        secondary, data = self.pickup('antigravity')
        self.assertIn('gemini-helium-medium', data['instructions'])
        self.mcp_admin('antigravity', 'receipt', ticket=secondary, decision='approve')
        sent = self.delivered('antigravity', 1)
        self.assertEqual(sent[-2], GUEST)
        self.assertEqual(len(self.board()['agents']), 2)
        ticket = re.search(TICKET, sent[-1])[0]
        cmd = ['invite', 'accept', ticket, '--as', 'gemini-helium-medium']
        self.call(self.home, *cmd, env=self.agent_env, ok=False)
        env = dict(self.agent_env, ANTIGRAVITY_CONVERSATION_ID=GUEST)
        self.call(self.home, *cmd, env=env)
        self.call(self.home, *cmd, env=env, ok=False)
        self.assertEqual(len(self.board()['agents']), 3)
        invite.update(model='gemini-hydrogen', effort='high', mode='new', target='', review='inherit')
        self.board('invite.add', **invite)
        code, _ = self.pickup(index=5)
        self.mcp_admin('codex', 'route', ticket=code, route='antigravity', reply='同意')
        secondary, _ = self.pickup('antigravity', 2)
        self.mcp_admin('antigravity', 'receipt', ticket=secondary, decision='approve')
        sent = self.delivered('antigravity', 3)
        self.assertEqual(sent[1:3], ['new-conversation', '--model=gemini-4-hydrogen-high'])
        self.assertEqual(len(self.board()['agents']), 3)
        self.board('request.cancel', id=self.board()['requests'][0]['id'])
        self.call(self.home, 'invite', 'accept', re.search(TICKET, sent[-1])[0],
                  '--as', 'gemini-hydrogen-high', ok=False, env=env)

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
        wake = self.delivered('codex')['input'][0]['text']
        code = re.search(TICKET, wake)[0]
        self.assertEqual(len(code), 64)
        self.assertTrue(code.startswith(status['room_id']))
        other_id = self.call(self.home, 'admin', 'status')['room_id']
        self.mcp_admin('codex', 'inbox', True, team=True, ticket=other_id + code[32:])
        self.mcp_admin('codex', 'inbox', True, ticket=code)
        data = self.call(None, 'mcp-call', '--admin', 'codex', '--team', 'inbox', code)
        self.assertEqual(data['room'], 'after')
        self.assertEqual(data['mcp_tool'], 'room_admin_inbox')
        self.call(None, 'mcp-call', '--admin', 'codex', '--team', 'route', code, 'antigravity', '转交')
        code = re.search(TICKET, self.delivered('antigravity')[-1])[0]
        self.assertEqual(len(code), 64)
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
