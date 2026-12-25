#!/usr/bin/env python3
"""Room-scoped Codex listener. Linux, Python 3.9+, no external packages."""

import argparse
import asyncio
import base64
import contextlib
import hashlib
import ipaddress
import json
import logging
import os
from pathlib import Path
import re
import shutil
import socket
import sqlite3
import ssl
import struct
import subprocess
import sys
import time
import uuid

VERSION = '1.15.1'
MAX_FRAME = 2 * 1024 * 1024
MAX_LINE = 32 * 1024 * 1024
BASE = Path.home() / '.local' / 'share' / 'agent-room-bridge'
MARKER = re.compile(r'\[\[room:board:[a-f0-9]{12}\]\]')
LOG = logging.getLogger('agent-room-bridge')


class Rejected(Exception):
    """Only fixed error categories are returned to the Windows worker."""


class RpcError(Exception):
    def __init__(self, response):
        self.unsupported = response.get('code') == -32601
        super().__init__('unsupported' if self.unsupported else 'daemon')


def checked(condition, reason='binding'):
    if not condition:
        raise Rejected(reason)


def encode(data):
    return json.dumps(data, ensure_ascii=False, separators=(',', ':')).encode('utf-8')


def fingerprint(value):
    value = value.strip().replace(':', '').lower()
    checked(re.fullmatch('[a-f0-9]{64}', value))
    return value


def session_id(value):
    checked(isinstance(value, str) and str(uuid.UUID(value)) == value and uuid.UUID(value).int)
    return value


class Codex:
    """WebSocket RPC on the original user's private app-server control socket."""

    def __init__(self):
        home = Path(os.environ.get('CODEX_HOME', Path.home() / '.codex'))
        self.path = home / 'app-server-control' / 'app-server-control.sock'
        self.stage = 'socket'
        self.sequence = 0
        self.writer = self.pump = self.pending = None

    async def close(self):
        if self.pump:
            self.pump.cancel()
            with contextlib.suppress(asyncio.CancelledError, Exception):
                await self.pump
            self.pump = None
        if self.writer:
            self.writer.close()
            self.writer = None

    async def connect(self):
        if self.pump and not self.pump.done():
            return
        await self.close()
        self.stage = 'socket'
        # Codex commonly symlinks the control socket into a per-uid directory
        # under /tmp. Verify the actual process on the connected Linux socket.
        reader, self.writer = await asyncio.open_unix_connection(str(self.path))
        sock = self.writer.get_extra_info('socket')
        _, uid, _ = struct.unpack('3i', sock.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
        if uid != os.geteuid():
            raise PermissionError('unexpected daemon owner')
        self.stage = 'upgrade'
        key = base64.b64encode(os.urandom(16)).decode('ascii')
        self.writer.write((
            'GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\n'
            'Connection: Upgrade\r\nSec-WebSocket-Version: 13\r\n'
            f'Sec-WebSocket-Key: {key}\r\n\r\n').encode('ascii'))
        await self.writer.drain()
        raw = await reader.readuntil(b'\r\n\r\n')
        status, *lines = raw.decode('iso-8859-1').strip().split('\r\n')
        headers = {}
        for line in lines:
            name, _, value = line.partition(':')
            headers[name.lower()] = value.strip()
        # RFC 6455 section 4.2.2. This value confirms the HTTP upgrade.
        expected = base64.b64encode(hashlib.sha1(
            (key + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode('ascii')).digest()).decode('ascii')
        if (status.split()[1:2] != ['101'] or headers.get('sec-websocket-accept') != expected or
                headers.get('upgrade', '').lower() != 'websocket' or
                'upgrade' not in {s.strip().lower() for s in headers.get('connection', '').split(',')} or
                headers.get('sec-websocket-extensions') or headers.get('sec-websocket-protocol')):
            raise ConnectionError('invalid socket upgrade')
        self.pump = asyncio.create_task(self.receive(reader))
        await self.call('initialize', clientInfo={'name': 'agent_room_bridge', 'title': 'Agent Room Bridge',
                                                   'version': VERSION},
                        capabilities={'experimentalApi': True, 'requestAttestation': False})
        await self.frame(1, encode({'method': 'initialized', 'params': {}}))

    async def frame(self, opcode, data):
        size = len(data)
        if size <= 125:
            length = bytes([128 | size])
        elif size < 65536:
            length = struct.pack('!BH', 254, size)
        else:
            length = struct.pack('!BQ', 255, size)
        mask = os.urandom(4)
        body = bytes(value ^ mask[i % 4] for i, value in enumerate(data))
        self.writer.write(bytes([128 | opcode]) + length + mask + body)
        await self.writer.drain()

    async def receive(self, reader):
        # Drain notifications even while idle. Respond to WebSocket control
        # frames only. Never answer a tool or approval request on a user's behalf.
        payload = None
        try:
            while True:
                flags, size = await reader.readexactly(2)
                opcode, final = flags & 15, flags & 128
                if flags & 112 or size & 128 or opcode not in (0, 1, 8, 9, 10):
                    raise ConnectionError('invalid frame')
                if opcode >= 8:
                    if not final or size > 125:
                        raise ConnectionError('invalid control frame')
                    body = await reader.readexactly(size)
                    if opcode == 8:
                        await self.frame(8, body)
                        return
                    if opcode == 9:
                        await self.frame(10, body)
                    continue
                if size == 126:
                    size, = struct.unpack('!H', await reader.readexactly(2))
                elif size == 127:
                    size, = struct.unpack('!Q', await reader.readexactly(8))
                if (opcode == 1) != (payload is None):
                    raise ConnectionError('bad continuation')
                if payload is None:
                    payload = bytearray()
                if size + len(payload) > MAX_LINE:
                    raise ConnectionError('frame too large')
                payload.extend(await reader.readexactly(size))
                if not final:
                    continue
                msg = json.loads(payload)
                payload = None
                if ('method' not in msg and msg.get('id') == self.sequence and
                        self.pending and not self.pending.done()):
                    self.pending.set_result(msg)
        except (OSError, EOFError, TypeError, ValueError, AttributeError) as exc:
            LOG.info('Codex connection closed (%s)', type(exc).__name__)
        finally:
            if self.pending and not self.pending.done():
                self.pending.set_exception(ConnectionError('daemon'))

    async def call(self, method, **params):
        self.stage = method
        if not self.pump or self.pump.done():
            raise ConnectionError('daemon')
        self.sequence += 1
        self.pending = asyncio.get_running_loop().create_future()
        try:
            await self.frame(1, encode({'method': method, 'params': params, 'id': self.sequence}))
            msg = await self.pending
        finally:
            self.pending = None
        if msg.get('error'):
            raise RpcError(msg['error'])
        return msg['result']


def check_thread(thread, target, title=''):
    def matches(equal, field):
        if not equal:
            LOG.warning('Pinned thread does not match: %s', field)
            raise Rejected('binding')
    matches(thread.get('id') == target['id'] and not thread.get('archived') and
            not thread.get('ephemeral'), 'identity')
    matches(thread.get('model') == target['model'], 'model')
    matches(thread.get('reasoningEffort') == target['effort'], 'reasoning effort')
    cwd = thread.get('cwd', '')
    matches(os.path.isabs(cwd) and os.path.realpath(cwd) == target['cwd'], 'directory')
    # Some daemon versions omit the Desktop-only project assignment. Both
    # ends still pin the exact UUID, project and canonical working directory.
    matches(thread.get('projectId') in (None, target['project']), 'project')
    if title:
        matches((thread.get('name') or '').strip() == title, 'title')


class Delivery:
    """An idempotency ledger, scoped to this room. No prompts, history or replies on disk."""

    def __init__(self, directory, config):
        self.config = config
        self.lock = asyncio.Lock()
        self.rpc = Codex()
        self.db = sqlite3.connect(directory / 'requests.sqlite3', isolation_level=None, timeout=3)
        self.db.row_factory = sqlite3.Row
        self.db.execute('''CREATE TABLE IF NOT EXISTS requests(
            id TEXT PRIMARY KEY, thread TEXT NOT NULL, digest TEXT NOT NULL,
            marker TEXT NOT NULL, queued TEXT, turn TEXT, started INTEGER DEFAULT 0,
            missing REAL, created REAL NOT NULL, ended TEXT)''')

    def row(self, key):
        return self.db.execute('SELECT * FROM requests WHERE id=?', (key,)).fetchone()

    async def queue_head(self, thread):
        page = await self.rpc.call('thread/queue/list', threadId=thread, limit=1)
        return next(iter(page['data']), None)

    @staticmethod
    def owned(item, row):
        return (item and item.get('clientUserMessageId') == row['id'] and
                item.get('id') and (not row['queued'] or item['id'] == row['queued']))

    async def enqueue(self, request, key, target):
        prompt = request.get('prompt')
        marker = request.get('progress') or ''
        checked(isinstance(prompt, str) and prompt.strip() and (not marker or MARKER.fullmatch(marker)))
        digest = hashlib.sha256(prompt.encode()).hexdigest()
        previous = self.row(key)
        if previous:
            checked(previous['digest'] == digest and previous['thread'] == target['id'])
            return await self.poll(previous, target)
        # The intent is durable before queue/add. Even a process or network
        # failure between these two writes can never cause a second queue/add.
        self.db.execute('INSERT INTO requests(id,thread,digest,marker,created) VALUES(?,?,?,?,?)',
                        (key, target['id'], digest, marker, time.time()))
        result = await self.rpc.call('thread/queue/add', threadId=target['id'], clientUserMessageId=key,
                                     input=[{'type': 'text', 'text': prompt, 'text_elements': []}])
        item = result.get('queuedSubmission', {})
        if not self.owned(item, self.row(key)):
            return {'state': 'pending'}
        self.db.execute('UPDATE requests SET queued=? WHERE id=?', (item['id'], key))
        return {'state': 'queued'}

    async def start_head(self, row, target, status):
        if status == 'notLoaded':
            resumed = await self.rpc.call('thread/resume', threadId=target['id'], excludeTurns=True)
            check_thread(resumed['thread'], target)
            checked(resumed.get('model') == target['model'] and
                    resumed.get('reasoningEffort') == target['effort'])
            status = resumed['thread']['status']['type']
        if status != 'idle':
            return
        head = await self.queue_head(target['id'])
        if not self.owned(head, row):
            return
        try:
            # Atomically consume just the confirmed item. The original desktop
            # may already have taken it, in which case only poll the user ID.
            result = await self.rpc.call('thread/queue/start', threadId=target['id'],
                                         queuedSubmissionId=head['id'])
        except RpcError as exc:
            if exc.unsupported:
                raise
            return
        turn = result.get('turn', {}).get('id')
        self.db.execute('UPDATE requests SET started=1, turn=? WHERE id=?', (turn, row['id']))

    async def user_turn(self, row):
        cursor = None
        for _ in range(4):
            page = await self.rpc.call('thread/turns/list', threadId=row['thread'], limit=5,
                                       cursor=cursor, itemsView='full', sortDirection='desc', deferImages=True)
            for turn in page['data']:
                users = [i.get('clientId') for i in turn['items'] if i['type'] == 'userMessage']
                if row['id'] not in users:
                    continue
                checked(len(users) == 1 and (not row['turn'] or row['turn'] == turn['id']), 'mixed')
                return turn
            cursor = page.get('nextCursor')
            if not cursor or not row['turn']:
                break
        return None

    async def poll(self, row, target, thread=None):
        if row['ended'] and row['ended'] != 'complete':
            raise Rejected(row['ended'])
        if thread is None:
            thread = await self.rpc.call('thread/read', threadId=target['id'], includeTurns=False)
            thread = thread['thread']
            check_thread(thread, target)
        status = thread.get('status') or {}
        key = row['id']
        head = None
        if not row['turn'] and not row['started']:
            head = await self.queue_head(target['id'])
            if self.owned(head, row):
                self.db.execute('UPDATE requests SET queued=?, missing=NULL WHERE id=?', (head['id'], key))
                await self.start_head(row, target, status.get('type'))
                return {'state': 'queued'}
        turn = await self.user_turn(row)
        if turn is None:
            if head and not row['turn']:
                # An older user or another room may be ahead. Never start it.
                return {'state': 'queued' if row['queued'] else 'pending'}
            if row['missing'] is None:
                self.db.execute('UPDATE requests SET missing=? WHERE id=?', (time.time(), key))
            elif time.time() - row['missing'] > 45:
                raise Rejected('unknown')
            return {'state': 'pending'}

        if not row['turn'] or row['missing'] is not None:
            self.db.execute('UPDATE requests SET turn=?,missing=NULL WHERE id=?', (turn['id'], key))
        flags = status.get('activeFlags') or []
        activity = 'approval' if 'waitingOnApproval' in flags else (
            'input' if 'waitingOnUserInput' in flags else 'thinking')
        response = {'state': 'read', 'activity': activity}
        milestones = []
        answer = ''
        for item in turn['items']:
            if item['type'] != 'agentMessage':
                continue
            text = (item.get('text') or '').strip()
            if item.get('phase') in (None, '', 'final_answer'):
                answer = text
            elif (row['marker'] and item.get('phase') == 'commentary' and
                  len(text) <= 1400 and '\n' not in text and text.startswith(row['marker'])):
                milestones.append({'text': text})
        if milestones:
            response['milestones'] = milestones[:16]
        if turn['status'] == 'completed':
            checked(answer, 'interrupted')
            checked(len(answer.encode()) < MAX_FRAME - 128 * 1024, 'oversize')
            self.db.execute("UPDATE requests SET ended='complete' WHERE id=?", (key,))
            response.update(state='complete', activity='idle', answer=answer)
        elif turn['status'] != 'inProgress':
            # A separate writer may still be populating an unfinished rollout.
            if turn.get('completedAt') or turn.get('error') or turn['status'] != 'interrupted':
                raise Rejected('interrupted')
        return response

    async def withdraw(self, row):
        if row['queued'] and not row['turn'] and not row['started'] and not row['ended']:
            # Only an exact submission belonging to this original request.
            page = await self.rpc.call('thread/queue/list', threadId=row['thread'], limit=100)
            if any(self.owned(item, row) for item in page['data']):
                await self.rpc.call('thread/queue/delete', threadId=row['thread'],
                                    queuedSubmissionId=row['queued'])
                self.db.execute("UPDATE requests SET ended='expired' WHERE id=?", (row['id'],))
        return {'state': 'withdrawn'}

    async def register(self):
        # Advertise readiness only after the real daemon has confirmed the
        # pinned metadata. Registration never resumes or starts a turn.
        await self.rpc.connect()
        for target in self.config['threads'].values():
            thread = (await self.rpc.call('thread/read', threadId=target['id'], includeTurns=False))['thread']
            check_thread(thread, target)

    async def execute(self, req):
        key, thread_id = session_id(req['request']), session_id(req['thread'])
        target = self.config['threads'].get(thread_id)
        checked(target and all(req.get(k) == target[k] for k in ('project', 'effort', 'model')))
        op = req['op']
        checked(op in ('send', 'poll', 'withdraw'))
        row = self.row(key)
        if op != 'send':
            checked(row and row['thread'] == thread_id, 'unknown')
        await self.rpc.connect()
        if op == 'withdraw':
            return await self.withdraw(row)
        thread = (await self.rpc.call('thread/read', threadId=thread_id, includeTurns=False))['thread']
        check_thread(thread, target, req.get('title') if op == 'send' else '')
        if op == 'send':
            return await self.enqueue(req, key, target)
        return await self.poll(row, target, thread)

    async def handle(self, req):
        envelope = {'nonce': req.get('nonce')}
        if req.get('op') == 'ping':
            if not self.rpc.pump or self.rpc.pump.done():
                # Reconnect and repeat metadata registration after the native
                # daemon restarts. A heartbeat must never create a model turn.
                await asyncio.wait_for(self.register(), timeout=20)
            return dict(envelope, state='ready')
        envelope.update(request=req.get('request'), thread=req.get('thread'))
        try:
            result = await asyncio.wait_for(self.execute(req), timeout=26)
            return dict(envelope, **result)
        except Rejected as exc:
            return dict(envelope, state='failed', reason=str(exc))
        except (OSError, EOFError, asyncio.TimeoutError, RpcError, ValueError, KeyError, TypeError) as exc:
            LOG.warning('Daemon request failed at %s (%s)', self.rpc.stage, type(exc).__name__)
            await self.rpc.close()
            if isinstance(exc, RpcError) and exc.unsupported:
                return dict(envelope, state='failed', reason='unsupported')
            # Only retry lookups for a request already journalled. No second add.
            key = req.get('request')
            existing = self.row(key) if isinstance(key, str) else None
            if existing and time.time() - existing['created'] < 120:
                return dict(envelope, state='pending')
            return dict(envelope, state='failed', reason='daemon')


async def read_frame(reader):
    header = await reader.readexactly(4)
    size, = struct.unpack('!I', header)
    checked(0 < size <= MAX_FRAME)
    data = json.loads(await reader.readexactly(size))
    checked(isinstance(data, dict) and re.fullmatch('[a-f0-9]{32}', data.get('nonce', '')))
    return data


async def write_frame(writer, data):
    body = encode(data)
    if len(body) > MAX_FRAME:
        body = encode(dict(data, state='failed', reason='oversize', answer='', milestones=[]))
    writer.write(struct.pack('!I', len(body)) + body)
    await writer.drain()


async def communicate(sock, ctx, config, service):
    reader, writer = await asyncio.wait_for(asyncio.open_connection(
        sock=sock, ssl=ctx, server_hostname='agent-room.bridge',
        ssl_handshake_timeout=10), timeout=16)
    try:
        cert = writer.get_extra_info('ssl_object').getpeercert(binary_form=True)
        checked(hashlib.sha256(cert).hexdigest() == config['pin'])
        hello = await asyncio.wait_for(read_frame(reader), 12)
        checked(hello['op'] == 'hello' and hello['room'] == config['room'] and hello['version'] == 1)
        checked(not service.lock.locked())
        async with service.lock:
            try:
                try:
                    await asyncio.wait_for(service.register(), timeout=20)
                except (Rejected, RpcError, OSError, EOFError, asyncio.TimeoutError, ValueError, KeyError) as exc:
                    reason = 'binding' if isinstance(exc, Rejected) else 'daemon'
                    LOG.warning('Registration failed: %s at %s (%s)', reason, service.rpc.stage, type(exc).__name__)
                    await write_frame(writer, {'nonce': hello['nonce'], 'state': reason, 'stage': service.rpc.stage})
                    return
                await write_frame(writer, {
                    'nonce': hello['nonce'], 'state': 'ready', 'room': config['room'],
                    'version': 1, 'worker': VERSION,
                    'threads': {k: v['project'] for k, v in config['threads'].items()}
                })
                LOG.info('Authenticated room connection established')
                while True:
                    req = await asyncio.wait_for(read_frame(reader), 45)
                    await write_frame(writer, await service.handle(req))
            finally:
                await service.rpc.close()
                LOG.info('Room connection closed')
    finally:
        writer.close()
        with contextlib.suppress(Exception):
            await asyncio.wait_for(writer.wait_closed(), 2)


async def listen(directory):
    config = json.loads((directory / 'config.json').read_text(encoding='utf-8'))
    service = Delivery(directory, config)
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    # Trust only the paired leaf, verified by its full SHA-256 fingerprint
    # before the first application frame. No system-wide changes to trust.
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    ctx.load_cert_chain(directory / 'client.crt', directory / 'client.key')
    # The worker accepts a private TCP connection and starts TLS as the
    # client on this socket. This keeps its key on Linux, and Windows never
    # needs a publicly trusted certificate or an inbound firewall exception.
    active = set()

    async def serve_one(sock):
        try:
            await communicate(sock, ctx, config, service)
        except (OSError, EOFError, RpcError, asyncio.TimeoutError, ValueError,
                KeyError, Rejected, TypeError) as exc:
            LOG.info('Disconnected (%s)', type(exc).__name__)
        finally:
            sock.close()

    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as server:
        server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        server.bind((private_address(config['listen']), port(config['port'])))
        server.listen(8)
        server.setblocking(False)
        LOG.info('Listening for paired Windows client')
        loop = asyncio.get_running_loop()
        while True:
            sock, _ = await loop.sock_accept(server)
            if len(active) >= 5:
                sock.close()
                continue
            task = asyncio.create_task(serve_one(sock))
            active.add(task)
            task.add_done_callback(active.discard)


def private_address(address):
    ip = ipaddress.IPv4Address(address)
    checked(any(ip in ipaddress.IPv4Network(net) for net in
                ('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '100.64.0.0/10', '127.0.0.0/8')))
    return str(ip)


def port(value):
    checked(1024 <= int(value) <= 65535)
    return int(value)


def identity(directory):
    key, cert = directory / 'client.key', directory / 'client.crt'
    checked(not key.is_symlink() and not cert.is_symlink())
    if not key.exists() and not cert.exists():
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:3072', '-nodes', '-days', '730',
                        '-subj', '/CN=agent-room-worker', '-keyout', str(key), '-out', str(cert)],
                       check=True, stderr=subprocess.DEVNULL)
    checked(key.is_file() and cert.is_file())
    key.chmod(0o600)
    der = ssl.PEM_cert_to_DER_cert(cert.read_text(encoding='ascii'))
    return hashlib.sha256(der).hexdigest()


def atomic_write(path, body, mode=0o600):
    temp = path.with_name('.' + uuid.uuid4().hex)
    try:
        with temp.open('xb') as out:
            out.write(body)
        temp.chmod(mode)
        os.replace(temp, path)
    finally:
        temp.unlink(missing_ok=True)


def systemd_quote(arg):
    checked(not any(c in str(arg) for c in '\n\r\x00'))
    return '"' + str(arg).replace('\\', '\\\\').replace('"', '\\"').replace('%', '%%') + '"'


def install(args, directory):
    # Exact request scope and endpoints come from a human-run installation,
    # never from an incoming TCP frame. Operate only in this user's home.
    checked(os.geteuid() != 0, 'install as the Codex user, without sudo')
    cli = shutil.which(args.codex)
    checked(cli and os.path.isabs(cli), 'codex executable not found')
    checked(args.cwd.is_absolute() and args.cwd.is_dir(), 'invalid project directory')
    tid = session_id(args.thread)
    checked(re.fullmatch(r'[a-zA-Z0-9._:-]{1,160}', args.project))
    checked(re.fullmatch(r'[a-zA-Z0-9._-]{1,128}', args.model))
    checked(re.fullmatch(r'[a-zA-Z0-9_-]{1,32}', args.effort))
    client_pin = identity(directory)
    if args.worker_pin:
        checked(fingerprint(args.worker_pin) == client_pin, 'wrong worker certificate')
    config_path = directory / 'config.json'
    config = dict(room=args.room, listen=private_address(args.listen), port=port(args.port),
                  pin=fingerprint(args.pin), codex=cli, threads={})
    if config_path.is_file():
        old = json.loads(config_path.read_text(encoding='utf-8'))
        checked(old['room'] == args.room and (old['pin'] == config['pin'] or args.rotate),
                'room or server certificate changed; explicitly approve rotation')
        config['threads'] = old['threads']
    config['threads'][tid] = dict(id=tid, project=args.project, cwd=str(args.cwd.resolve()),
                                  model=args.model, effort=args.effort)
    script = directory / 'codex_bridge.py'
    unit = 'agent-room-bridge-' + args.room + '.service'
    unit_path = Path.home() / '.config' / 'systemd' / 'user' / unit
    unit_path.parent.mkdir(parents=True, exist_ok=True)
    home = Path(os.environ.get('CODEX_HOME', Path.home() / '.codex')).absolute()
    search_path = os.pathsep.join(dict.fromkeys([str(Path(cli).parent), str(Path.home() / '.local/bin'),
                                                '/usr/local/bin', '/usr/bin', '/bin']))
    command = ' '.join(systemd_quote(part) for part in
                       [sys.executable, '-I', script, 'listen', '--room', args.room])
    service = f'''[Unit]
Description=Agent Room Codex listener ({args.room})
After=network-online.target
StartLimitIntervalSec=0

[Service]
Type=simple
WorkingDirectory=%h/.local/share/agent-room-bridge/{args.room}
Environment={systemd_quote('CODEX_HOME=' + str(home))}
Environment={systemd_quote('PATH=' + search_path)}
ExecStart={command}
Restart=always
RestartSec=8
UMask=0077
NoNewPrivileges=yes

[Install]
WantedBy=default.target
'''
    atomic_write(script, Path(__file__).read_bytes(), 0o700)
    atomic_write(config_path, encode(config) + b'\n')
    atomic_write(unit_path, service.encode('utf-8'))
    print('Worker certificate SHA-256:', client_pin)
    for action in (['daemon-reload'], ['enable', unit], ['restart', unit]):
        subprocess.run(['systemctl', '--user', *action], check=True)
    print('User service:', unit)
    print('Listening address:', config['listen'], config['port'])


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='action', required=True)
    for name in ('identity', 'install', 'upgrade', 'listen'):
        part = sub.add_parser(name)
        part.add_argument('--room', required=True)
        if name == 'install':
            for flag in ('--listen', '--pin', '--thread', '--project', '--model', '--effort'):
                part.add_argument(flag, required=True)
            part.add_argument('--port', type=int, default=39752)
            part.add_argument('--cwd', type=Path, required=True)
            part.add_argument('--worker-pin')
            part.add_argument('--rotate', action='store_true')
            part.add_argument('--codex', default='codex')
    args = parser.parse_args()
    checked(sys.platform == 'linux' and sys.version_info >= (3, 9), 'requires Linux and Python 3.9+')
    checked(os.geteuid() != 0, 'use your Codex account, not root')
    checked(re.fullmatch('[0-9a-f]{32}', args.room), 'invalid room ID')
    directory = BASE / args.room
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    checked(not directory.is_symlink() and directory.stat().st_uid == os.geteuid())
    directory.chmod(0o700)
    if args.action == 'identity':
        print(identity(directory))
    elif args.action == 'install':
        install(args, directory)
    elif args.action == 'upgrade':
        checked((directory / 'config.json').is_file() and (directory / 'client.key').is_file(),
                'install and pair this room before upgrading')
        unit = 'agent-room-bridge-' + args.room + '.service'
        script = directory / 'codex_bridge.py'
        checked(script.is_file() and not script.is_symlink(), 'unexpected service path')
        atomic_write(directory / 'previous.py', script.read_bytes(), 0o700)
        atomic_write(script, Path(__file__).read_bytes(), 0o700)
        subprocess.run(['systemctl', '--user', 'restart', unit], check=True)
        print('Updated listener', VERSION, unit)
    else:
        asyncio.run(listen(directory))


if __name__ == '__main__':
    logging.basicConfig(level=logging.INFO, format='%(levelname)s %(message)s')
    try:
        main()
    except Rejected as error:
        sys.exit(f'Configuration rejected: {error}')
