"""A paired loopback server, with no real account, credentials or model calls."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import sqlite3
import ssl
import struct
import subprocess
import threading
import unittest
import uuid
from contextlib import closing

from test_admin import PROJECT
from test_collaboration import WRITER, annotate, payload


SENDER = '00000000-0000-4000-8000-000000000070'
TARGET = '00000000-0000-4000-8000-000000000071'


class Loopback:
    def __init__(self, root):
        self.sent = []
        self.pending = {}
        self.delivery_polls = []
        self.observe_lease = None
        self.error = None
        self.tls = None
        self.answer = None
        self.effort = 'ultra'
        self.listener = socket.create_server(('127.0.0.1', 0))
        self.listener.settimeout(0.3)
        self.closed = threading.Event()
        self.worker = threading.Thread(target=self.serve, daemon=True)
        self.root = root

    def pair(self):
        exe = shutil.which('openssl.exe') or Path(os.environ['ProgramFiles']) / 'Git/usr/bin/openssl.exe'
        if not Path(exe).is_file():
            raise unittest.SkipTest('Loopback TLS test requires OpenSSL (included with Git for Windows)')
        folder = self.root / 'connections' / 'codex-servers'
        folder.mkdir(parents=True)

        def make(*args):
            subprocess.run([exe, *args], cwd=self.root, capture_output=True, timeout=15, check=True)

        for name in ('room', 'listener'):
            make('req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=' + name,
                 '-addext', 'subjectAltName=IP:127.0.0.1', '-keyout', name + '.key', '-out', name + '.crt')
        make('pkcs12', '-export', '-in', 'room.crt', '-inkey', 'room.key', '-out', 'fixture.pfx',
             '-passout', 'pass:temporary')
        self.ctx = ssl.create_default_context(cafile=str(self.root / 'room.crt'))
        self.ctx.load_cert_chain(self.root / 'listener.crt', self.root / 'listener.key')
        pin = hashlib.sha256(ssl.PEM_cert_to_DER_cert((self.root / 'listener.crt').read_text())).hexdigest()
        config = dict(version=1, certificate='test-only', server=uuid.uuid4().hex, name='loopback',
                      sha256=pin, address='127.0.0.1', port=self.listener.getsockname()[1])
        protect = """$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security
$purpose=[Text.Encoding]::UTF8.GetBytes('AgentRoom.CodexServer.v1')
$data=[Text.Encoding]::UTF8.GetBytes([Console]::In.ReadToEnd())
[Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect($data,$purpose,'CurrentUser'))"""
        paired = subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', protect],
                                cwd=self.root, input=json.dumps(config), capture_output=True, text=True,
                                check=True, timeout=15)
        (folder / (pin + '.dat')).write_text(paired.stdout.strip(), encoding='ascii')
        self.worker.start()

    def close(self):
        self.closed.set()
        self.listener.close()
        if self.tls:
            self.tls.close()
        if self.worker.ident:
            self.worker.join(3)

    def serve(self):
        while not self.closed.is_set():
            try:
                raw, _ = self.listener.accept()
            except TimeoutError:
                continue
            except OSError:
                break
            try:
                # Windows dials the socket but authenticates as TLS server.
                with raw, self.ctx.wrap_socket(raw, server_hostname='127.0.0.1') as stream:
                    self.tls = stream
                    with stream.makefile('rb') as wire:
                        while not self.closed.is_set():
                            size = wire.read(4)
                            if not size:
                                break
                            length, = struct.unpack('!I', size)
                            if not 0 < length <= 2097152:
                                raise ValueError('bad TLS frame')
                            req = json.loads(wire.read(length))
                            data = json.dumps(dict(nonce=req['nonce'], **self.exchange(req))).encode()
                            stream.sendall(struct.pack('!I', len(data)) + data)
            except Exception as exc:
                if not self.closed.is_set():
                    self.error = exc
                return

    def exchange(self, req):
        op = req['op']
        if op == 'hello':
            return dict(state='ready', version=1, server=req['server'], room=req['room'], enroll=1,
                        host='loopback', worker='1.16.0')
        if op == 'ping':
            return dict(state='ready')
        if op == 'projects':
            return dict(state='catalog', rows=[dict(id=PROJECT, name='同一项目')])
        if op == 'threads':
            return dict(state='catalog', rows=[
                dict(id=tid, project=PROJECT, model='gpt-6.3-astra', effort=self.effort, title=title,
                     stamp=hashlib.sha256(tid.encode()).hexdigest())
                for tid, title in ((SENDER, '发信台'), (TARGET, '收信工作台'))])
        if op == 'withdraw':
            return dict(state='cancelled')
        if op == 'poll':
            result = self.pending[req['request']]
            self.delivery_polls.append(req['request'])
            if self.delivery_polls.count(req['request']) == 1:
                self.observe_lease()
                return dict(request=req['request'], thread=TARGET, state='read')
            self.pending.pop(req['request'])
            self.observe_lease()
            return result
        self.sent.append(req)
        prompt = req['prompt']
        if op == 'invite':
            enrolled = dict(joined=True, greeting='大家好', context='none', responsibility='比对边界')
            if req['thread'] == TARGET:
                enrolled['route'] = re.search(r'wb-[0-9a-f]{16}', prompt)[0]
            answer = json.dumps(enrolled)
        elif '通信核对 AR-' in prompt:
            code = re.search(r'AR-[a-f0-9]{10}', prompt)[0]
            answer = (code + ' 已收到' if req['thread'] == TARGET else
                      json.dumps(dict(workbench=dict(to=re.search(r'wb-[0-9a-f]{16}', prompt)[0],
                                                     body='通信核对 ' + code)), ensure_ascii=False))
        elif '已通过 Codex 监听器收到工作台回信' in prompt:
            answer = re.search(r'AR-[a-f0-9]{10}', prompt)[0] + ' 已核实'
        elif self.answer:
            answer = self.answer(req)
        else:
            answer = '就绪'
        done = dict(request=req['request'], thread=req['thread'], state='complete', answer=answer)
        if self.answer and req['thread'] == TARGET:
            self.pending[req['request']] = done
            self.observe_lease()
            return dict(request=req['request'], thread=TARGET, state='queued')
        if self.answer and req['thread'] == SENDER and 'workbench' in answer:
            # A real client may emit the same action in commentary and final.
            done['milestones'] = [dict(text=answer.strip())] * 2
        return done


class WorkbenchTests:
    def paired_member(self, with_receiver=False):
        self.room_bin = self.room_bin.parent / 'test-bridge' / 'room.exe'
        self.env.update(ROOM_MANAGER_CLI=str(self.room_bin), CODEX_HOME=str(self.root / 'codex-home'))
        host = Loopback(self.registry.parent)
        self.addCleanup(host.close)
        host.pair()
        if with_receiver == 'codex':
            host.effort = 'low'
            self.bind_codex_inbox()
        elif with_receiver:
            self.bind_team()
        else:
            self.setup_admin()

        def directory():
            listing = self.board('invite.catalog', external=True, refresh=True)
            if host.error:
                raise host.error
            rows = {t['id']: t for t in listing['other_threads'] if t.get('bridge')}
            self.assertEqual(set(rows), {SENDER, TARGET}, listing.get('errors'))
            return listing['session'], rows

        session, threads = directory()
        source = threads[SENDER]
        invite = self.board('invite.add', mode='existing', client='codex', model=source['model'],
                            effort=source['effort'], session=session, workspace=source['workspace'], target=SENDER)
        self.judge(self.pickup(index=2 if with_receiver == 'codex' else (1 if with_receiver else 0))[0])
        self.finished(invite['request']['id'], 'joined')
        return host, directory

    def test_transfer_between_members_needs_no_admin_or_accept(self):
        host, _ = self.paired_member(with_receiver=True)
        # Leave onboarding unanswered. An occupied admin must not block
        # conversations between the two confirmed members.
        _, onboarding = self.pickup(index=2)
        self.assertEqual(onboarding['category'], 'alignment')
        digest = hashlib.sha256(b'fixture').hexdigest()
        peer_data = []
        forwards = []

        def sender(req):
            forwards.append(req['prompt'])
            if len(forwards) > 1:
                return '已收到校验结果。'
            return annotate(req['prompt'], '文件已就绪。',
                            transfer=dict(op='offer', to=WRITER, file='out/report.txt', destination='in/report.txt',
                                          method='sftp', direction='pull', sha256=digest),
                            ask=dict(to=WRITER, body='请按约定核对摘要。'))

        def receiver(prompt):
            data = payload(prompt)
            if 'peer_request' not in data:
                return '已看到交接约定。'
            peer_data.append(data)
            records = data['board'].get('transfers', [])
            if not records:
                return '未找到双方的记录。'
            # This is a report of the native tool result. The room never
            # runs a file command or requires a prior accept message.
            return annotate(prompt, '已按约定从可信来源拉取，摘要一致。',
                            transfer=dict(op='verify', id=records[0]['id'], sha256=digest))

        host.answer = sender
        self.native.reply = receiver
        recipients = [row['name'] for row in self.board()['speakers']]
        before = (self.root / 'codex.jsonl').read_bytes()
        self.board('post', body='@所有智能体 按约定交接报告。', speakers=recipients, discussion='allow')
        self.eventually(lambda: len(forwards) >= 2, seconds=40)
        self.eventually(lambda: all(row['ended'] for row in self.board()['requests'] if row['category'] == 'discussion'))
        self.assertEqual((self.root / 'codex.jsonl').read_bytes(), before)
        self.assertEqual(len(peer_data), 1)
        self.assertEqual(peer_data[0]['board']['transfers'][0]['sha256'], digest)
        self.assertIn('无需 RoomAdmin', forwards[0])
        self.assertNotIn('只有看到 accepted', forwards[0])
        self.assertEqual(payload(forwards[1])['board']['transfers'][0]['state'], 'verified')
        with closing(sqlite3.connect(self.home / 'room.db')) as db:
            self.assertEqual(list(db.execute('SELECT state FROM room_file_steps ORDER BY message')),
                             [('offered',), ('verified',)])
        self.assertNotIn('[[room:board:', str(self.board()['messages']))

    def test_listener_workbench_delivery(self):
        host, directory = self.paired_member()
        member, = self.board()['workspaces']['members']
        self.assertTrue(member['can_contact'])
        session, threads = directory()
        contact = threads[TARGET]
        self.assertTrue(threads[SENDER]['in_room'])
        self.assertFalse(contact['in_room'])
        self.assertEqual(contact['work_scope'], member['machine'])
        options = dict(id=member['id'], binding=member['binding'], session=session,
                       workspace=contact['workspace'], target=TARGET, title=contact['title'], profile=contact['profile'])
        self.board('workbench.link', 409, **options)
        linked = self.board('workbench.link', confirm=True, **options)
        self.finished(linked['request']['id'], 'done')
        board = self.board()
        self.assertEqual(len(board['speakers']), 1)
        route, = board['workspaces']['members'][0]['workbenches']
        self.assertTrue(route['verified'] and route['online'])
        key = route['route']
        sent = len(host.sent)
        calls = []
        renewed = []

        def observe_lease():
            # Age just this disposable row, avoiding a real 15-minute wait.
            with closing(sqlite3.connect(self.home / 'room.db')) as db, db:
                job, created, touched = db.execute("""SELECT id,created_at,updated_at FROM room_jobs
                    WHERE category='workbench' AND mode='message' AND ended=0""").fetchone()
                if renewed:
                    self.assertGreaterEqual(touched, created)
                renewed.append(job)
                if len(renewed) < 3:
                    db.execute('UPDATE room_jobs SET updated_at=created_at-70000 WHERE id=?', (job,))
        host.observe_lease = observe_lease

        def respond(req):
            prompt = req['prompt']
            calls.append(req['thread'])
            if req['thread'] == TARGET:
                return '回信仅给发信人'
            if len(calls) == 1:
                return annotate(prompt, workbench=dict(to=key, body='请给出结论'))
            return '已核对答复。'

        host.answer = respond

        def dispatch(mode='allow'):
            job = self.board('post', body='只交给本成员的原始任务', speakers=[member['name']], discussion=mode)
            self.finished(job['request']['id'], 'done')
            if host.error:
                raise host.error

        dispatch()
        self.assertEqual(calls, [SENDER, TARGET, SENDER])
        first, to_target, final = host.sent[sent:]
        for delivery in (first, to_target, final):
            self.assertIn('subagent', delivery['prompt'])
        for delivery in (first, final):
            self.assertIn('SFTP', delivery['prompt'])
            self.assertIn('无需 RoomAdmin', delivery['prompt'])
            self.assertNotIn('只有看到 accepted', delivery['prompt'])
        self.assertEqual(payload(first['prompt'])['board']['collaboration']['workbenches'],
                         [dict(route=key, title=contact['title'])])
        self.assertEqual(payload(to_target['prompt'])['body'], '请给出结论')
        self.assertNotIn('只交给本成员的原始任务', to_target['prompt'])
        self.assertEqual(to_target['op'], 'send')
        self.assertEqual(host.delivery_polls, [to_target['request']] * 2)
        self.assertEqual(renewed, [renewed[0]] * 3)
        self.assertNotIn(TARGET, json.dumps(self.board()))
        self.assertEqual(to_target['enrollment'], next(r['request'] for r in host.sent
                                                        if r['thread'] == TARGET and r['op'] == 'invite'))
        inbox, = payload(final['prompt'])['board']['collaboration']['inbox']
        self.assertEqual((inbox['workbench'], inbox['reply']), (key, '回信仅给发信人'))
        self.assertNotIn('回信仅给发信人', json.dumps(self.board(), ensure_ascii=False))
        # A connection is scoped to one room and survives its service restart.
        self.call(self.home, 'daemon', 'stop')
        self.reopen_inbox()
        def connected():
            linked = self.board()['workspaces']['members'][0]['workbenches']
            return linked and linked[0]['verified'] and linked[0]['online'] and linked[0]['route'] == key
        self.eventually(connected)
        calls.clear()
        dispatch('none')
        self.assertNotIn(TARGET, calls)
        self.assertNotIn(key, host.sent[-len(calls)]['prompt'])
        self.board('workbench.unlink', id=member['id'], route=key, confirm=True)
        self.assertEqual(self.board()['workspaces']['members'][0]['workbenches'], [])
        calls.clear()
        dispatch()
        self.assertNotIn(TARGET, calls)
        self.assertNotIn(key, host.sent[-len(calls)]['prompt'])
        self.assertEqual(sum(row['op'] == 'invite' for row in host.sent), 2)
