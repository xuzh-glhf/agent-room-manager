"""End-to-end tests for the compiled Windows CLI, daemon, board, and MCP server."""

from concurrent.futures import ThreadPoolExecutor
from html.parser import HTMLParser
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import unittest

try:
    import tomllib
except ImportError:  # Python 3.10 can still run the other protocol tests.
    tomllib = None


ROOT = Path(__file__).resolve().parents[2]
BIN = Path(sys.argv.pop(1) if len(sys.argv) > 1 and not sys.argv[1].startswith('-')
           else ROOT / '.build' / 'tests' / 'room.exe').resolve()


class BoardMarkup(HTMLParser):
    def __init__(self):
        super().__init__()
        self.ids = []
        self.views = []
        self.session = ''

    def handle_starttag(self, tag, attrs):
        attr = dict(attrs)
        if 'id' in attr:
            self.ids.append(attr['id'])
        if 'data-view' in attr:
            self.views.append(attr['data-view'])
        if tag == 'meta' and attr.get('name') == 'room-session':
            self.session = attr['content']


class RoomTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix='测试 room ', dir=BIN.parent)
        self.root = Path(tmp.name)
        self.addCleanup(tmp.cleanup)
        self.main = self.root / 'main'
        self.rooms = self.root / 'rooms'
        self.registry = self.root / 'manager' / 'registry.json'
        self.env = {k: v for k, v in os.environ.items() if not k.upper().startswith('ROOM_')}
        self.env.update(
            ROOM_MANAGER_DEFAULT_HOME=str(self.main),
            ROOM_MANAGER_ROOMS_ROOT=str(self.rooms),
            ROOM_MANAGER_REGISTRY=str(self.registry),
            ROOM_MANAGER_CLI=str(BIN),
        )
        self.homes = set()
        self.addCleanup(self.stop_rooms)

    def stop_rooms(self):
        for home in self.homes:
            if (home / 'roomd.pid').exists():
                self.call(home, 'daemon', 'stop')

    def call(self, home, *args, ok=True, env=None):
        if home is not None:
            self.homes.add(home)
        process = subprocess.run(
            [BIN, *map(str, args), '--json'], cwd=self.root, capture_output=True,
            encoding='utf-8', timeout=25,
            env={**self.env, **({'ROOM_HOME': str(home)} if home else {}), **(env or {})},
        )
        self.assertTrue(process.stdout, f'{args} {process.returncode} {process.stderr}')
        result = json.loads(process.stdout)
        if ok is not None:
            self.assertEqual(process.returncode, 0 if ok else 1, f'{args} {result}')
            self.assertIs(result['ok'], ok, result)
        return result

    def create(self, name, *args, home=None):
        path = home or self.rooms / name
        self.homes.add(path)
        result = self.call(None, 'create', name, *args, *(['--dir', home] if home else []))
        self.assertEqual(Path(result['home']), path)
        return path, result

    def test_validation_and_no_writes_on_probe(self):
        self.assertFalse(self.call(self.main, 'probe')['running'])
        self.call(self.main, 'daemon', 'stop')
        self.assertFalse(self.main.exists())
        for name in ['', '.hidden', 'A' * 41, 'a b', 'x/y', '中文', 'NUL', 'con.cfg', 'COM1', 'abc.', 'main']:
            self.call(None, 'create', name, '--no-start', ok=False)
        for port in ['x', -1, 80, 65536]:
            self.call(None, 'create', 'invalid', '--port', port, ok=False)
        self.call(None, 'create', 'invalid', '--chat-src', self.root / 'missing.md', ok=False)
        self.assertFalse(self.rooms.exists())
        for path in [self.main, self.main / 'child', self.rooms, self.root, self.registry.parent]:
            self.call(None, 'create', 'unsafe', '--dir', path, '--no-start', ok=False)
        folder = self.root / 'old data'
        folder.mkdir()
        file = folder / 'room.db'
        file.write_bytes(b'foreign database')
        self.call(None, 'create', 'unsafe', '--dir', folder, '--no-start', ok=False)
        self.call(folder, 'daemon', 'start', ok=False)
        self.assertEqual(list(folder.iterdir()), [file])
        self.assertEqual(file.read_bytes(), b'foreign database')
        home, _ = self.create('a.b_c-1', '--no-start')
        self.call(None, 'create', 'A.B_C-1', '--no-start', ok=False)
        self.assertFalse((home / 'room.db').exists())
        self.assertFalse((home / 'roomd.pid').exists())

    def test_config_only_without_creating_main_or_mutating_rooms(self):
        codex = self.call(self.main, 'config', 'codex')
        self.assertIn('[mcp_servers.room-main]', codex['config'])
        self.assertIn('"--as", "codex"', codex['config'])
        google = self.call(self.main, 'config', 'antigravity')
        server = json.loads(google['config'])['mcpServers']['room-main']
        self.assertEqual(server['args'], ['mcp', '--as', 'gemini'])
        self.assertEqual(server['env']['ROOM_HOME'], str(self.main))
        self.assertEqual(server['command'], str(BIN))
        self.assertEqual(server['timeoutSeconds'], 620)
        self.call(self.main, 'config', 'unknown', ok=False)
        self.call(self.main, 'config', 'codex', '--as', 'WEB', ok=False)
        self.assertFalse(self.main.exists())
        home, _ = self.create('config-demo', '--no-start')
        result = self.call(home, 'config', 'mcp', '--as', 'reviewer')
        other = json.loads(result['config'])['mcpServers']['room-config-demo']
        self.assertEqual(other['args'][-1], 'reviewer')
        self.assertEqual(other['env']['ROOM_HOME'], str(home))
        self.assertNotIn('timeoutSeconds', other)
        self.assertFalse((home / 'room.db').exists())
        self.assertFalse(self.call(home, 'probe')['running'])

    def test_main_and_custom_room_documentation(self):
        status = self.call(self.main, 'status')
        self.assertEqual(status['ping']['name'], 'main')
        self.assertEqual(status['stats']['messages'], 0)
        custom = self.root / '自定义 & 项目数据'
        custom.mkdir()
        home, result = self.create('custom', '--no-start', home=custom)
        self.assertFalse(self.call(home, 'probe')['running'])
        self.assertEqual(json.loads(self.registry.read_text(encoding='utf-8')), [{'name': 'custom', 'path': str(home)}])
        rooms = self.call(None, 'rooms')['rooms']
        self.assertEqual([row['name'] for row in rooms], ['main', 'custom'])
        guide = home / 'README.md'
        text = guide.read_text(encoding='utf-8')
        self.assertIn(str(home), text)
        self.assertIn(str(result['port']), text)
        mcp = json.loads(text.split('```json\n')[1].split('```')[0])
        server = mcp['mcpServers']['room-custom']
        self.assertEqual(server['command'], str(BIN))
        self.assertEqual(server['env']['ROOM_HOME'], str(home))
        guide.write_text('自定义说明', encoding='utf-8')
        launcher = subprocess.run(
            [os.environ['COMSPEC'], '/d', '/c', 'room.cmd status --json'],
            cwd=home, env={**self.env, 'ROOM_HOME': str(self.main), 'ROOM_PORT': '9876'},
            encoding='utf-8', capture_output=True, timeout=20, check=True,
        )
        ping = json.loads(launcher.stdout)['ping']
        self.assertEqual(ping['home'], str(home))
        self.assertNotEqual(ping['web_port'], 9876)
        self.assertEqual(guide.read_text(encoding='utf-8'), '自定义说明')
        self.assertEqual(self.call(self.main, 'status')['ping']['pid'], status['ping']['pid'])

    def test_collision_lifecycle_and_isolation(self):
        a, alpha = self.create('alpha')
        port = alpha['ping']['web_port']
        b, beta = self.create('beta', '--port', port)
        shifted = beta['ping']['web_port']
        self.assertTrue(port < shifted <= port + 30)
        self.assertEqual(int((b / 'roomd.port').read_text()), shifted)
        self.assertEqual(json.loads((b / 'room-manager.json').read_text(encoding='utf-8'))['port'], port)
        self.assertEqual(self.call(a, 'daemon', 'start')['ping']['pid'], alpha['ping']['pid'])
        self.call(a, 'post', '--as', 'codex', '独立记录')
        self.call(b, 'post', '--as', 'codex', '另一间')
        self.assertNotEqual((a / 'agents/codex.token').read_bytes(), (b / 'agents/codex.token').read_bytes())
        self.assertEqual(self.call(a, 'read', '--as', 'codex')['cursor'], 1)
        self.assertEqual(self.call(b, 'tail')['messages'][0]['body'], '另一间')
        self.call(b, 'daemon', 'stop')
        self.call(b, 'daemon', 'stop')
        self.assertFalse((b / 'roomd.pid').exists())
        self.assertEqual(self.call(a, 'probe')['ping']['pid'], alpha['ping']['pid'])
        self.call(a, 'daemon', 'stop')
        self.assertFalse(self.call(a, 'probe')['running'])
        self.assertEqual(self.call(a, 'status')['stats']['messages'], 1)
        self.assertEqual(self.call(a, 'read', '--as', 'codex')['messages'], [])
        self.assertEqual(self.call(a, 'tail')['messages'][0]['body'], '独立记录')
        self.assertEqual(self.call(b, 'status')['stats']['agents'], 1)

    def test_parallel_start_posts_and_claims(self):
        home, _ = self.create('race', '--no-start')
        with ThreadPoolExecutor(max_workers=6) as pool:
            starts = list(pool.map(lambda _: self.call(home, 'daemon', 'start'), range(6)))
            self.assertEqual(len({s['ping']['pid'] for s in starts}), 1)
            posted = list(pool.map(lambda i: self.call(home, 'post', '--as', f'a{i % 3}', '消息' + str(i)), range(18)))
            self.assertEqual(sorted(p['item']['id'] for p in posted), list(range(1, 19)))
            self.call(home, 'task', 'add', '唯一负责人', '--as', 'writer')
            claims = list(pool.map(lambda i: self.call(home, 'task', 'claim', 1, '--as', f'a{i}', ok=None), range(5)))
            self.assertEqual(sum(c['ok'] for c in claims), 1)
        self.assertEqual(self.call(home, 'status')['stats']['messages'], 18)

    def test_messages_cursors_and_wait(self):
        room, _ = self.create('talk')
        self.call(room, 'post', '--as', 'writer', '你好 🌱 "quoted"\n第二行', '--kind', 'proposal')
        self.call(room, 'post', '--as', 'writer', '同步给 @codex2')
        self.assertEqual(self.call(room, 'wait', '--as', 'codex', '--timeout', 0, '--mentions')['messages'], [])
        self.assertEqual(len(self.call(room, 'read', '--as', 'codex', '--peek')['messages']), 2)
        self.assertEqual(self.call(room, 'read', '--as', 'codex', '--limit', 1)['cursor'], 1)
        self.assertEqual(self.call(room, 'tail', '--as', 'codex', 1)['messages'][0]['id'], 2)
        self.assertEqual(self.call(room, 'read', '--as', 'CODEX')['cursor'], 2)
        self.assertEqual(self.call(room, 'read', '--as', 'codex')['messages'], [])
        self.assertEqual(len(self.call(room, 'read', '--as', 'reader')['messages']), 2)
        self.assertEqual(self.call(room, 'search', '🌱')['messages'][0]['body'], '你好 🌱 "quoted"\n第二行')
        self.assertEqual(self.call(room, 'search', "' OR 1=1 --")['messages'], [])
        with ThreadPoolExecutor(max_workers=1) as pool:
            waiter = pool.submit(self.call, room, 'wait', '--as', 'codex', '--timeout', 5, '--mentions')
            self.call(room, 'post', '--as', 'writer', '不匹配 hello@codex @codex-team')
            time.sleep(0.6)
            self.assertFalse(waiter.done())
            self.call(room, 'post', '--as', 'writer', '请 @Codex 查收')
            self.assertEqual([r['id'] for r in waiter.result()['messages']], [4])
        self.assertTrue(self.call(room, 'wait', '--as', 'codex', '--timeout', 0)['timed_out'])
        self.call(room, 'read', '--as', 'codex', '--since', 0, '--peek')
        self.assertEqual(self.call(room, 'read', '--as', 'codex')['cursor'], 4)
        for invalid in ['..', 'a/b', 'web', 'aux', 'a' * 41]:
            self.call(room, 'post', '--as', invalid, 'no', ok=False)
        self.call(room, 'post', '--as', 'writer', 'no', '--kind', 'unknown', ok=False)
        (room / 'agents/writer.token').write_text('changed', encoding='utf-8')
        self.call(room, 'post', '--as', 'writer', 'bad token', ok=False)
        self.assertEqual(self.call(room, 'status')['stats']['messages'], 4)

    def test_tasks_decisions_and_file_claims(self):
        room, _ = self.create('work')
        self.call(room, 'task', 'add', '检查接口', '--desc', '中文说明', '--as', 'writer')
        self.call(room, 'task', 'claim', 1, '--as', 'reviewer')
        self.call(room, 'task', 'claim', 1, '--as', 'other', ok=False)
        self.call(room, 'task', 'update', 1, '--state', 'blocked', '--as', 'reviewer')
        self.assertEqual(self.call(room, 'task', 'list')['tasks'][0]['state'], 'blocked')
        self.call(room, 'task', 'update', 1, '--state', 'done', '--as', 'reviewer')
        self.assertEqual(self.call(room, 'status')['stats']['active_tasks'], 0)
        self.call(room, 'decision', 'add', '记录', '采用 A', '--as', 'writer')
        self.call(room, 'post', '--as', 'writer', '采用 B', '--kind', 'decision')
        self.assertEqual([d['body'] for d in self.call(room, 'decision', 'list')['decisions']], ['采用 B', '采用 A'])
        self.call(room, 'claim', 'src/*.cs', '--as', 'reviewer')
        self.call(room, 'claim', 'SRC/main.cs', '--as', 'other', ok=False)
        self.call(room, 'claim', 'src/*.cs', '--as', 'other', ok=False)
        self.call(room, 'claim', 'release', 1, '--as', 'other', ok=False)
        self.assertEqual(len(self.call(room, 'claim', 'list')['claims']), 1)
        self.call(room, 'claim', 'release', 1, '--as', 'reviewer')
        self.call(room, 'claim', 'src/main.cs', '--as', 'other')
        self.assertEqual(self.call(room, 'claim', 'list')['claims'][0]['agent'], 'other')
        self.assertNotIn('token', str(self.call(room, 'agent', 'list')))

    def test_source_archive_and_recovery(self):
        source = self.root / '旧版 chat.md'
        source.write_text('第一版', encoding='utf-8')
        room, _ = self.create('archive', '--chat-src', source)
        archive = room / 'archive'
        self.assertEqual(len(list(archive.glob('*.md'))), 1)
        source.write_text('第二个版本', encoding='utf-8')
        end = time.monotonic() + 6
        while len(list(archive.glob('*.md'))) < 2 and time.monotonic() < end:
            time.sleep(0.1)
        self.assertEqual([p.read_text(encoding='utf-8') for p in sorted(archive.glob('*.md'))], ['第一版', '第二个版本'])
        self.call(room, 'daemon', 'stop')
        self.call(room, 'daemon', 'start')
        self.assertEqual(len(list(archive.glob('*.md'))), 2)
        self.assertEqual(source.read_text(encoding='utf-8'), '第二个版本')

    def test_reserved_port_and_board_disabled(self):
        # Occupying port 65535 leaves no valid fallback, but IPC must keep working.
        with socket.socket() as listener:
            try:
                listener.bind(('127.0.0.1', 65535))
                listener.listen()
            except OSError:
                pass  # Already occupied or excluded by Windows.
            room, status = self.create('pipe-only', '--port', 65535)
            self.assertEqual(status['ping']['web_port'], 0)
            self.call(room, 'post', '--as', 'writer', 'no port needed')
            self.assertEqual(len(self.call(room, 'tail')['messages']), 1)

    def test_http_board_and_control_boundary(self):
        room, status = self.create('board')
        port = status['ping']['web_port']
        origin = f'http://127.0.0.1:{port}'

        def request(path, payload=None, **headers):
            connection = HTTPConnection('127.0.0.1', port, timeout=5)
            try:
                if payload is None:
                    connection.request('GET', path, headers=headers)
                else:
                    connection.request('POST', path, body=json.dumps(payload).encode(),
                                       headers={'Content-Type': 'application/json', 'Origin': origin, **headers})
                response = connection.getresponse()
                return response.status, response.read(), dict(response.getheaders())
            finally:
                connection.close()

        code, html, headers = request('/')
        self.assertEqual(code, 200)
        self.assertIn("frame-ancestors 'none'", headers['Content-Security-Policy'])
        markup = BoardMarkup()
        markup.feed(html.decode('utf-8'))
        self.assertEqual(len(markup.ids), len(set(markup.ids)))
        self.assertEqual(len(markup.views), 5)
        self.assertTrue(set(markup.views).issubset(markup.ids))
        self.assertTrue(markup.session)
        for path in ['/board.css', '/board.js', '/icon.png', '/api/readme']:
            self.assertEqual(request(path)[0], 200)
        self.assertIn('.\\room.cmd', json.loads(request('/api/readme')[1])['readme'])
        self.assertEqual(request('/room.db')[0], 404)
        self.assertEqual(request('/', Host='example.invalid')[0], 403)
        self.assertEqual(request('/api', {'op': 'post', 'body': 'no token'})[0], 403)
        auth = {'X-Room-Session': markup.session}
        self.assertEqual(request('/api', {'op': 'stop'}, **auth)[0], 403)
        self.assertEqual(request('/api', {'op': 'board'}, Origin='https://example.invalid', **auth)[0], 403)
        self.assertEqual(request('/api', {'op': 'board'}, **{'X-Room-Session': 'old'})[0], 403)
        body = '测试 <b>消息</b> & emoji 🙂'
        result = json.loads(request('/api', {'op': 'post', 'body': body, 'agent': 'spoof'}, **auth)[1])
        self.assertEqual(result['item']['agent'], 'web')
        self.assertEqual(self.call(room, 'tail')['messages'][0]['body'], body)
        self.call(room, 'post', '--as', 'codex', 'CLI to board')
        state = json.loads(request('/api', {'op': 'board'}, **auth)[1])
        self.assertEqual(state['messages'][-1]['body'], 'CLI to board')
        self.assertNotIn('token', str(state))
        revision = state['revision']
        unchanged = json.loads(request('/api', {'op': 'board', 'revision': revision}, **auth)[1])
        self.assertNotIn('messages', unchanged)
        self.assertTrue(self.call(room, 'probe')['ok'])

    def test_mcp_protocol_and_room_identity(self):
        room, _ = self.create('mcp-room', '--no-start')
        messages = [
            {'id': 1, 'method': 'initialize', 'params': {
                'protocolVersion': '2025-11-25', 'capabilities': {}, 'clientInfo': {'name': 'test', 'version': '1'},
            }},
            {'method': 'notifications/initialized'},
            {'id': 2, 'method': 'tools/list'},
            {'id': 3, 'method': 'tools/call', 'params': {'name': 'room_post', 'arguments': {'body': 'MCP ☀'}}},
            {'id': 4, 'method': 'tools/call', 'params': {'name': 'room_read', 'arguments': {}}},
            {'id': 5, 'method': 'tools/call', 'params': {'name': 'room_task_add', 'arguments': {'title': '检查'}}},
            {'id': 6, 'method': 'tools/call', 'params': {'name': 'room_post', 'arguments': {'body': 'x', 'agent': 'other'}}},
            {'id': 7, 'method': 'tools/call', 'params': {'name': 'room_stop', 'arguments': {}}},
            {'id': 8, 'method': 'ping'},
        ]
        stream = ''.join(json.dumps({'jsonrpc': '2.0', **m}, ensure_ascii=False) + '\n' for m in messages)
        process = subprocess.run([BIN, '--home', str(room), 'mcp', '--as', 'assistant'], env=self.env, cwd=self.root,
                                 text=True, capture_output=True, encoding='utf-8', timeout=20, input=stream, check=True)
        replies = [json.loads(line) for line in process.stdout.splitlines()]
        self.assertEqual([r['id'] for r in replies], list(range(1, 9)))
        self.assertEqual(replies[0]['result']['protocolVersion'], '2025-11-25')
        self.assertIn('room_post', [t['name'] for t in replies[1]['result']['tools']])
        for index in [2, 3, 4]:
            self.assertFalse(replies[index]['result']['isError'], replies[index])
        read = json.loads(replies[3]['result']['content'][0]['text'])
        self.assertEqual(read['messages'][0]['body'], 'MCP ☀')
        self.assertEqual(read['messages'][0]['agent'], 'assistant')
        for index in [5, 6]:
            self.assertEqual(replies[index]['error']['code'], -32602)
        self.assertEqual(self.call(room, 'task', 'list')['tasks'][0]['title'], '检查')

    @unittest.skipUnless(tomllib, 'TOML parser needs Python 3.11+')
    def test_codex_antigravity_room_handoff(self):
        room, _ = self.create('review.v2', '--no-start', home=self.root / "双端 & Alice's demo")
        guide = (room / 'README.md').read_text(encoding='utf-8')
        codex = tomllib.loads(guide.split('```toml\n')[1].split('```')[0])['mcp_servers']
        google = json.loads(guide.split('```json\n')[1].split('```')[0])['mcpServers']
        self.assertEqual(list(codex), list(google))
        self.assertEqual(len(codex), 1)
        name = next(iter(codex))
        self.assertRegex(name, r'^room-review_v2-[a-z0-9]{6}$')
        first, second = codex[name], google[name]
        self.assertEqual(first['command'], str(BIN))
        self.assertEqual(second['command'], str(BIN))
        self.assertEqual(first['args'], ['mcp', '--as', 'codex'])
        self.assertEqual(second['args'], ['mcp', '--as', 'gemini'])
        self.assertEqual(first['env'], second['env'])
        self.assertEqual(first['env']['ROOM_HOME'], str(room))
        self.assertEqual(first['tool_timeout_sec'], 620)
        self.assertEqual(second['timeoutSeconds'], 620)

        def run(config, *ops):
            requests = [{'id': 0, 'method': 'initialize', 'params': {'protocolVersion': '2025-06-18'}},
                        {'method': 'notifications/initialized'}]
            for i, (tool, args) in enumerate(ops):
                requests.append({'id': i + 1, 'method': 'tools/call',
                                 'params': {'name': 'room_' + tool, 'arguments': args}})
            stream = ''.join(json.dumps({'jsonrpc': '2.0', **r}) + '\n' for r in requests)
            child = subprocess.run([config['command'], *config['args']], env={**self.env, **config['env']},
                                   cwd=self.root, input=stream, encoding='utf-8', capture_output=True,
                                   check=True, timeout=20)
            answers = [json.loads(line)['result'] for line in child.stdout.splitlines()]
            self.assertIn('@' + config['args'][-1], answers[0]['instructions'])
            self.assertEqual(len(answers), 1 + len(ops))
            for answer in answers[1:]:
                self.assertFalse(answer['isError'], answer)
            return [json.loads(answer['content'][0]['text']) for answer in answers[1:]]

        posted, task = run(first, ('post', {'body': '@gemini 请检查接口'}), ('task_add', {'title': '接口复核'}))
        read, claim, reply = run(second, ('read', {'mentions': True}),
                                 ('task_claim', {'id': task['item']['id']}), ('post', {'body': '@codex 收到'}))
        self.assertEqual(read['messages'], [posted['item']])
        self.assertEqual(claim['item']['owner'], 'gemini')
        self.assertEqual(reply['item']['agent'], 'gemini')
        inbox, tasks = run(first, ('read', {'mentions': True}), ('task_list', {}))
        self.assertEqual(inbox['messages'], [reply['item']])
        self.assertEqual(tasks['tasks'][0]['state'], 'doing')
        self.assertEqual(run(first, ('read', {}))[0]['messages'], [])
        self.assertEqual(run(second, ('read', {}))[0]['messages'], [reply['item']])
        self.assertFalse(self.main.exists())

    def test_protect_unknown_database_and_stale_status(self):
        room, _ = self.create('existing', '--no-start')
        db = room / 'room.db'
        connection = sqlite3.connect(db)
        try:
            connection.execute('CREATE TABLE original(value TEXT)')
            connection.commit()
        finally:
            connection.close()
        original = db.read_bytes()
        self.call(room, 'daemon', 'start', ok=False)
        self.assertEqual(db.read_bytes(), original)
        self.assertFalse(self.call(room, 'probe')['running'])
        other, _ = self.create('stale', '--no-start')
        (other / 'roomd.pid').write_text(str(os.getpid()))
        self.assertFalse(self.call(other, 'probe')['running'])
        self.call(other, 'daemon', 'stop')
        self.assertNotEqual(self.call(other, 'status')['ping']['pid'], os.getpid())


if __name__ == '__main__':
    unittest.main(verbosity=2)
