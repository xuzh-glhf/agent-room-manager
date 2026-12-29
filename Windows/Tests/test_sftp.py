"""One private MCP capability. No paid model, shell transfer or remote host."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import subprocess

from test_admin import MEMBER
from test_collaboration import REVIEWER, annotate, payload


ROUTE = dict(address='192.0.2.1', port=22, login='fixture', fingerprint='SHA256:'+'A'*43,
             sources=['/shared/input'], inbox='中转')
PULL = dict(source=1, file='资料/样例.zip', destination='第一轮/样例.zip', bytes=7,
            sha256=hashlib.sha256(b'fixture').hexdigest())


def invoke(server, cwd, env, *calls):
    steps = [{'method': 'initialize', 'params': {'protocolVersion': '2025-06-18'}}, {'method': 'tools/list'}]
    steps += [dict(method='tools/call', params=dict(name='room_sftp_pull', arguments=item)) for item in calls]
    stream = ''.join(json.dumps(dict(jsonrpc='2.0', id=i+1, **msg))+'\n' for i, msg in enumerate(steps))
    result = subprocess.run([server['command'], *server['args']], cwd=cwd, env={**env, **server['env']},
                            input=stream, check=True, capture_output=True, encoding='utf-8', timeout=24)
    rows = [json.loads(line) for line in result.stdout.splitlines()]
    assert [item['name'] for item in rows[1]['result']['tools']] == ['room_sftp_pull']
    assert len(rows) == len(steps)
    return [row['result'] for row in rows[2:]]


class SftpTests:
    def test_codex_uses_matching_writable_parent_without_permission_changes(self):
        self.root = self.root/'project'
        self.root.mkdir()  # never grant a project containing the room database
        self.bind_codex_inbox()
        root = str(self.root)
        self.board('workspaces.save', id='local', mode='custom', paths=[root], version='0')
        self.board('workspaces.access', **self.project_settings(root))
        (self.root/'native-writable.flag').touch()
        binding = self.project_settings(root)['binding']
        sent = self.board('post', body='@'+REVIEWER+' 按现有权限写入。', speakers=[REVIEWER],
                          work_bindings={REVIEWER: binding})
        self.finished(sent['request']['id'], 'done')
        turn = self.delivered('codex', 2)
        self.assertEqual(turn['threadId'], MEMBER)
        for field in ('permissions', 'sandboxPolicy', 'runtimeWorkspaceRoots'):
            self.assertNotIn(field, turn)
        self.assertFalse((self.root/'project.jsonl').exists())
        self.assertFalse((self.root/'restore.jsonl').exists())

    def prepare_pull(self):
        self.room_bin = self.room_bin.parent / 'test-bridge' / 'room.exe'
        self.env.update(ROOM_MANAGER_CLI=str(self.room_bin))
        primary = self.project_fixture()
        self.board('workspaces.sftp', 409, route=ROUTE, **self.project_settings(primary))
        self.board('workspaces.access', **self.project_settings(primary))
        cfg = self.project_settings(primary)
        for change in (dict(fingerprint='SHA256:'+'B'*43), dict(inbox='../'), dict(sources=['/etc/../home']),
                       dict(address='127.0.0.1 -oProxyCommand=shell'), dict(partner='not-a-member')):
            status = 409 if 'fingerprint' in change or 'partner' in change else 400
            self.board('workspaces.sftp', status, route={**ROUTE, **change}, **cfg)
        self.board('workspaces.sftp', route=ROUTE, **cfg)
        data = self.board()
        self.assertNotIn('sftp_grant', str(data))
        self.assertEqual(data['workspaces']['members'][0]['sftp']['inbox'], ROUTE['inbox'])
        self.assertNotEqual(cfg['binding'], self.project_settings(primary)['binding'])
        self.board('workspaces.sftp', 409, route=ROUTE, **cfg)
        return primary

    def run_pull(self, primary):
        gate = self.root/'project-activity.txt'
        gate.write_text('active')
        settings = self.project_settings(primary, False)
        sent = self.board('post', body='@'+REVIEWER+' 请核对文件。', speakers=[REVIEWER],
                          work_bindings={REVIEWER: settings['binding']})
        self.eventually(lambda: self.board()['receipt_progress'][str(sent['item']['id'])][0].get('read_at'))
        branch = self.delivered('project')
        server = branch['config']['mcp_servers']['agent_room_files']
        self.assertEqual(server['tools'], dict(room_sftp_pull=dict(approval_mode='approve')))
        self.assertNotIn('approvalPolicy', branch)
        prompt = self.delivered('codex', 2)['input'][0]['text']
        self.assertIn('room_sftp_pull', prompt)
        self.assertEqual(payload(prompt)['board']['sftp']['sources'], ROUTE['sources'])
        for secret in (server['env']['AGENT_ROOM_RECEIVE'], ROUTE['address'], ROUTE['fingerprint']):
            self.assertNotIn(secret, prompt)
        self.assertNotIn(server['env']['AGENT_ROOM_RECEIVE'], str(self.board()))
        return server, gate, sent['request']['id'], settings

    def test_private_sftp_receipts_no_shell_or_overwrite(self):
        primary = self.prepare_pull()
        server, gate, job, settings = self.run_pull(primary)
        dest = Path(primary)/ROUTE['inbox']/PULL['destination']
        try:
            bad = [dict(file=p) for p in ('../样例.zip', '"\n!dir', '.git/样例.zip', 'a/*', 'C:/样例.zip')]
            bad += [dict(destination='aux/样例.zip'),dict(destination='../样例.zip'),dict(source=2),
                    dict(bytes=0),dict(bytes=2**30),dict(file='x.exe', destination='x.exe')]
            bad += [dict(sha256='f'*64)]
            responses = invoke(server, self.root, self.env, *[{**PULL, **d} for d in bad])
            self.assertTrue(all(x['isError'] for x in responses))
            self.assertFalse(dest.exists())
            first, again = invoke(server, self.root, self.env, PULL, PULL)
            for item, expected in ((first, 'received'), (again, 'verified_existing')):
                self.assertFalse(item['isError'], item)
                self.assertEqual(json.loads(item['content'][0]['text'])['state'], expected)
            self.assertEqual(dest.read_bytes(), b'fixture')
            dest.write_bytes(b'changed')
            self.assertTrue(invoke(server, self.root, self.env, PULL)[0]['isError'])
            self.assertEqual(dest.read_bytes(), b'changed')
            self.assertFalse(list(self.home.glob('.sftp-*')))
        finally:
            gate.unlink()
        self.finished(job, 'done')
        self.assertTrue(invoke(server, self.root, self.env, PULL)[0]['isError'])
        self.assertTrue(any('SHA-256' in fb['detail'] for m in self.board()['messages'] for fb in m.get('task_feedback', [])))
        self.board('workspaces.access', **settings)
        self.assertNotIn('sftp', self.board()['workspaces']['members'][0])

    def test_revoke_sftp_during_transfer_keeps_project_grant(self):
        primary = self.prepare_pull()
        server, gate, job, settings = self.run_pull(primary)
        pause = Path(primary)/'hold.flag'
        pause.touch()
        try:
            with ThreadPoolExecutor(max_workers=1) as pool:
                action = pool.submit(invoke, server, self.root, self.env, PULL)
                self.eventually(lambda: any(item.get('receiving') for item in self.board()['activity']))
                result = self.board('workspaces.sftp', **settings)
                self.assertTrue(result['user_write'])
                self.assertFalse(result['sftp_enabled'])
                self.assertTrue(action.result(timeout=6)[0]['isError'])
            self.assertFalse((Path(primary)/ROUTE['inbox']).exists())
            self.assertFalse(list(self.home.glob('.sftp-*')))
        finally:
            pause.unlink()
            gate.unlink()
        self.finished(job, 'done')

    def test_sftp_paired_handoff_is_read_only_and_requires_shared_dispatch(self):
        host, _ = self.paired_member(with_receiver='codex')
        actor = next(m for m in self.board()['workspaces']['members'] if m['machine'] != 'local')
        primary = self.root/'inbound'
        primary.mkdir()
        self.board('workspaces.save', id='local', mode='custom', paths=[str(primary)], version='0')
        self.board('workspaces.access', **self.project_settings(str(primary)))
        self.board('workspaces.sftp', route={**ROUTE, 'partner':actor['id']}, **self.project_settings(str(primary)))
        data = self.board()
        members = data['workspaces']['members']
        handles = [s['name'] for s in data['speakers']]
        bindings = {m['name']:m['binding'] for m in members}
        def respond(req):
            if payload(req['prompt'])['board']['collaboration'].get('inbox'):
                return '收到。'
            return annotate(req['prompt'], '已准备交接。', ask=dict(to=REVIEWER, body='请接收样例。'))
        host.answer = respond
        gate = self.root/'project-activity.txt'
        (self.root/'hold-peer.flag').touch()
        gate.write_text('active')
        try:
            self.board('post', body='@所有智能体 交接。', speakers=handles, discussion='allow', work_bindings=bindings)
            peer = self.delivered('project', 1)
            self.assertEqual(peer['permissions'], ':read-only')
            self.assertEqual(self.delivered('project')['permissions'], ':workspace')
            srv = peer['config']['mcp_servers']['agent_room_files']
            self.eventually(lambda: any(i.get('stage')=='talk_read' and i.get('project_branch') for i in self.board()['activity']))
            result, = invoke(srv, self.root, self.env, PULL)
            self.assertFalse(result['isError'], result)
            self.assertTrue((primary/ROUTE['inbox']/PULL['destination']).is_file())
        finally:
            gate.unlink()
        def complete():
            return all(r['ended'] for r in self.board()['requests'] if r['category']=='discussion')
        self.eventually(complete, seconds=35)
        self.board('post',body='@'+actor['name']+' 请单独核对。',speakers=[actor['name']],discussion='allow',
                   work_bindings={actor['name']:bindings[actor['name']]})
        self.eventually(complete, seconds=35)
        self.assertEqual(len((self.root/'project.jsonl').read_text(encoding='utf-8').splitlines()), 2)
        latest = json.loads((self.root/'codex.jsonl').read_text(encoding='utf-8').splitlines()[-1])
        self.assertNotIn('sftp', payload(latest['input'][0]['text'])['board'])
