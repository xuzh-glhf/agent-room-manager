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
from test_admin import AdminTests
from test_collaboration import CollaborationTests
from test_workbenches import WorkbenchTests
from test_sftp import SftpTests

try:
    import tomllib
except ImportError:  # Python 3.10 can still run the other protocol tests.
    tomllib = None


FIRST = 'gpt-6.3-astra-ultra'
SECOND = 'gemini-hydrogen-high'
WRITER = 'model-1.0-medium'
REVIEWER = 'model-1.0-high'
OTHER = 'model-1.0-low'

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


class RoomTests(SftpTests, WorkbenchTests, CollaborationTests, AdminTests, unittest.TestCase):
    room_bin = BIN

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
            [self.room_bin, *map(str, args), '--json'], cwd=self.root, capture_output=True,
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
        for name in ['', '.hidden', 'A' * 41, 'a b', 'x/y', '中文', 'NUL', 'con.cfg', 'COM1', 'abc.']:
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

    def test_main_can_be_recreated_only_in_its_default_directory(self):
        self.call(None, 'create', 'main', '--dir', self.root / 'wrong-main', '--no-start', ok=False)
        self.assertFalse(self.main.exists())
        main, result = self.create('main', '--no-start', home=self.main)
        self.assertEqual(result['name'], 'main')
        self.assertFalse((main / 'roomd.pid').exists())
        self.call(None, 'create', 'main', '--no-start', ok=False)
        self.assertFalse((main / 'room.db').exists())

    def test_config_only_without_creating_main_or_mutating_rooms(self):
        codex = self.call(self.main, 'config', 'codex')
        self.assertIn('[mcp_servers.room-main]', codex['config'])
        self.assertIn(f'"--as", "{FIRST}"', codex['config'])
        google = self.call(self.main, 'config', 'antigravity')
        server = json.loads(google['config'])['mcpServers']['room-main']
        self.assertEqual(server['args'], ['mcp', '--as', SECOND])
        self.assertEqual(server['env']['ROOM_HOME'], str(self.main))
        self.assertEqual(server['command'], str(BIN))
        self.assertEqual(server['timeoutSeconds'], 620)
        self.call(self.main, 'config', 'unknown', ok=False)
        self.call(self.main, 'config', 'codex', '--as', 'WEB', ok=False)
        self.assertFalse(self.main.exists())
        home, _ = self.create('config-demo', '--no-start')
        result = self.call(home, 'config', 'mcp', '--as', REVIEWER)
        other = json.loads(result['config'])['mcpServers']['room-config-demo']
        self.assertEqual(other['args'][-1], REVIEWER)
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
        self.call(a, 'post', '--as', FIRST, '独立记录')
        self.call(b, 'post', '--as', FIRST, '另一间')
        self.assertNotEqual((a / f'agents/{FIRST}.token').read_bytes(), (b / f'agents/{FIRST}.token').read_bytes())
        self.assertEqual(self.call(a, 'read', '--as', FIRST)['cursor'], 1)
        self.assertEqual(self.call(b, 'tail')['messages'][0]['body'], '另一间')
        self.call(b, 'daemon', 'stop')
        self.call(b, 'daemon', 'stop')
        self.assertFalse((b / 'roomd.pid').exists())
        self.assertEqual(self.call(a, 'probe')['ping']['pid'], alpha['ping']['pid'])
        self.call(a, 'daemon', 'stop')
        self.assertFalse(self.call(a, 'probe')['running'])
        self.assertEqual(self.call(a, 'status')['stats']['messages'], 1)
        self.assertEqual(self.call(a, 'read', '--as', FIRST)['messages'], [])
        self.assertEqual(self.call(a, 'tail')['messages'][0]['body'], '独立记录')
        self.assertEqual(self.call(b, 'status')['stats']['agents'], 1)

    def test_parallel_start_posts_and_claims(self):
        home, _ = self.create('race', '--no-start')
        with ThreadPoolExecutor(max_workers=6) as pool:
            starts = list(pool.map(lambda _: self.call(home, 'daemon', 'start'), range(6)))
            self.assertEqual(len({s['ping']['pid'] for s in starts}), 1)
            posted = list(pool.map(lambda i: self.call(home, 'post', '--as', f'model-{i % 3 + 1}-high', '消息' + str(i)), range(18)))
            self.assertEqual(sorted(p['item']['id'] for p in posted), list(range(1, 19)))
            self.call(home, 'task', 'add', '唯一负责人', '--as', WRITER)
            claims = list(pool.map(lambda i: self.call(home, 'task', 'claim', 1, '--version', 1, '--as', f'model-{i + 1}-high', ok=None), range(5)))
            self.assertEqual(sum(c['ok'] for c in claims), 1)
        self.assertEqual(self.call(home, 'status')['stats']['messages'], 18)

    def test_messages_cursors_and_wait(self):
        room, _ = self.create('talk')
        self.call(room, 'post', '--as', WRITER, '你好 🌱 "quoted"\n第二行', '--kind', 'proposal')
        self.call(room, 'post', '--as', WRITER, '同步给 @gpt-6.3-astra-high')
        self.assertEqual(self.call(room, 'wait', '--as', FIRST, '--timeout', 0, '--mentions')['messages'], [])
        self.assertEqual(len(self.call(room, 'read', '--as', FIRST, '--peek')['messages']), 2)
        self.assertEqual(self.call(room, 'read', '--as', FIRST, '--limit', 1)['cursor'], 1)
        self.assertEqual(self.call(room, 'tail', '--as', FIRST, 1)['messages'][0]['id'], 2)
        self.assertEqual(self.call(room, 'read', '--as', FIRST.upper())['cursor'], 2)
        self.assertEqual(self.call(room, 'read', '--as', FIRST)['messages'], [])
        self.assertEqual(len(self.call(room, 'read', '--as', SECOND)['messages']), 2)
        self.assertEqual(self.call(room, 'search', '🌱')['messages'][0]['body'], '你好 🌱 "quoted"\n第二行')
        self.assertEqual(self.call(room, 'search', "' OR 1=1 --")['messages'], [])
        with ThreadPoolExecutor(max_workers=1) as pool:
            waiter = pool.submit(self.call, room, 'wait', '--as', FIRST, '--timeout', 5, '--mentions')
            self.call(room, 'post', '--as', WRITER, f'不匹配 hello@{FIRST} @{FIRST}-team @{FIRST}.part')
            time.sleep(0.6)
            self.assertFalse(waiter.done())
            self.call(room, 'post', '--as', WRITER, f'请 @{FIRST.upper()} 查收')
            self.assertEqual([r['id'] for r in waiter.result()['messages']], [4])
        self.assertTrue(self.call(room, 'wait', '--as', FIRST, '--timeout', 0)['timed_out'])
        self.call(room, 'read', '--as', FIRST, '--since', 0, '--peek')
        self.assertEqual(self.call(room, 'read', '--as', FIRST)['cursor'], 4)
        for invalid in ['..', 'a/b', 'web', 'aux', 'codex', 'gemini', 'foo-ultra-00', 'gpt-6.3-high-001', 'gpt-6.3-01', 'a' * 81]:
            self.call(room, 'post', '--as', invalid, 'no', ok=False)
        self.call(room, 'post', '--as', WRITER, 'no', '--kind', 'unknown', ok=False)
        (room / f'agents/{WRITER}.token').write_text('changed', encoding='utf-8')
        self.call(room, 'post', '--as', WRITER, 'bad token', ok=False)
        self.assertEqual(self.call(room, 'status')['stats']['messages'], 4)

    def test_member_ids_keep_stable_logins_and_old_mentions(self):
        home, _ = self.create('mapped', '--no-start')
        mapping = home / 'member-names.json'
        mapping.write_text(json.dumps({'codex': FIRST, 'gemini': SECOND}), encoding='utf-8')
        posted = self.call(home, 'post', '--as', FIRST, '@gemini 请查收。邮箱 a@gemini.com 不变')['item']
        self.assertEqual(posted['agent'], FIRST)
        self.assertEqual(posted['body'], f'@{SECOND} 请查收。邮箱 a@gemini.com 不变')
        self.assertTrue((home / 'agents/codex.token').exists())
        self.assertEqual(self.call(home, 'read', '--as', SECOND, '--mentions')['cursor'], 1)
        self.call(home, 'post', '--as', FIRST, f'@{SECOND}.')
        self.assertEqual(self.call(home, 'read', '--as', SECOND, '--mentions')['cursor'], 2)
        self.assertEqual(len(self.call(home, 'search', FIRST)['messages']), 2)
        for query in ('GPT-6.3 Astra', 'gpt-6.3 astra', '@Gemini Hydrogen', SECOND):
            self.assertEqual([m['id'] for m in self.call(home, 'search', query)['messages']], [1, 2], query)
        self.assertFalse(self.call(home, 'search', 'GPT-6.3 Astra (01)')['messages'])
        self.call(home, 'task', 'add', 'test', '--as', FIRST)
        self.call(home, 'task', 'claim', 1, '--version', 1, '--as', SECOND)
        self.call(home, 'decision', 'add', 'test', 'description', '--as', FIRST)
        self.call(home, 'claim', 'index.html', '--as', SECOND)
        self.call(home, 'daemon', 'stop')
        with sqlite3.connect(home / 'room.db') as db:
            self.assertEqual(db.execute('SELECT agent, body FROM messages WHERE id=1').fetchone(),
                             ('codex', '@gemini 请查收。邮箱 a@gemini.com 不变'))
        db.close()
        members = self.call(home, 'agent', 'list')['agents']
        self.assertEqual({a['name']: a['cursor'] for a in members}, {FIRST: 0, SECOND: 2})
        self.assertEqual(len(self.call(home, 'search', 'GPT-6.3 Astra')['messages']), 2)
        task = self.call(home, 'task', 'list')['tasks'][0]
        self.assertEqual((task['creator'], task['owner']), (FIRST, SECOND))
        self.assertEqual(self.call(home, 'decision', 'list')['decisions'][0]['agent'], FIRST)
        self.assertEqual(self.call(home, 'claim', 'list')['claims'][0]['agent'], SECOND)
        self.assertEqual(self.call(home, 'read', '--as', SECOND)['messages'], [])
        self.call(home, 'daemon', 'stop')
        mapping.write_text(json.dumps({'codex': FIRST, 'gemini': FIRST}), encoding='utf-8')
        self.call(home, 'daemon', 'start', ok=False)

    def test_tasks_decisions_and_file_claims(self):
        room, _ = self.create('work')
        self.call(room, 'task', 'add', '检查接口', '--desc', '中文说明', '--as', WRITER)
        self.call(room, 'task', 'claim', 1, '--version', 1, '--as', REVIEWER)
        self.call(room, 'task', 'claim', 1, '--version', 1, '--as', OTHER, ok=False)
        self.call(room, 'task', 'update', 1, '--version', 2, '--state', 'blocked', '--as', REVIEWER)
        self.assertEqual(self.call(room, 'task', 'list')['tasks'][0]['state'], 'blocked')
        self.call(room, 'task', 'update', 1, '--version', 3, '--state', 'done', '--as', REVIEWER)
        self.assertEqual(self.call(room, 'status')['stats']['active_tasks'], 0)
        self.call(room, 'decision', 'add', '记录', '采用 A', '--as', WRITER)
        self.call(room, 'post', '--as', WRITER, '采用 B', '--kind', 'decision')
        self.assertEqual([d['body'] for d in self.call(room, 'decision', 'list')['decisions']], ['采用 B', '采用 A'])
        self.call(room, 'claim', 'src/*.cs', '--as', REVIEWER)
        self.call(room, 'claim', 'SRC/main.cs', '--as', OTHER, ok=False)
        self.call(room, 'claim', 'src/*.cs', '--as', OTHER, ok=False)
        self.call(room, 'claim', 'release', 1, '--as', OTHER, ok=False)
        self.assertEqual(len(self.call(room, 'claim', 'list')['claims']), 1)
        self.call(room, 'claim', 'release', 1, '--as', REVIEWER)
        self.call(room, 'claim', 'src/main.cs', '--as', OTHER)
        self.assertEqual(self.call(room, 'claim', 'list')['claims'][0]['agent'], OTHER)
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
            self.call(room, 'post', '--as', WRITER, 'no port needed')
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
        self.assertTrue({'mention-popup', 'mention-button', 'mention-list', 'body'}.issubset(markup.ids))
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
        self.call(room, 'post', '--as', FIRST, 'CLI to board')
        state = json.loads(request('/api', {'op': 'board'}, **auth)[1])
        self.assertEqual(state['messages'][-1]['body'], 'CLI to board')
        self.assertEqual({a['name'] for a in state['agents']}, {'web', FIRST})
        self.assertEqual(len(self.call(room, 'search', '用户')['messages']), 1)
        self.assertEqual(len(self.call(room, 'search', 'GPT-6.3 Astra')['messages']), 1)
        self.assertNotIn('token', str(state))
        revision = state['revision']
        unchanged = json.loads(request('/api', {'op': 'board', 'revision': revision}, **auth)[1])
        self.assertNotIn('messages', unchanged)
        self.call(room, 'read', '--as', 'gpt-6.3-astra-high')
        posted = json.loads(request('/api', {'op': 'post', 'body': f'请 @{FIRST} 看一下'}, **auth)[1])
        self.assertEqual([m['id'] for m in self.call(room, 'read', '--as', FIRST, '--mentions')['messages']],
                         [posted['item']['id']])
        self.assertEqual(self.call(room, 'read', '--as', 'gpt-6.3-astra-high', '--mentions')['messages'], [])
        self.assertTrue(self.call(room, 'probe')['ok'])

    def test_web_mentions_persist_individually_without_member_receipts(self):
        def connect(room):
            self.port = self.call(room, 'status')['ping']['web_port']
            page = BoardMarkup()
            page.feed(self.http(None).decode())
            self.session = page.session

        room, _ = self.create('reminders')
        connect(room)
        for body in ('@用户 第一项', '@所有人 第二项'):
            self.call(room, 'post', '--as', WRITER, body)
        self.board('message', id=1)
        self.board('search', query='第二项')
        before = self.board(visible=[1, 2])
        self.assertEqual(before['seen_mentions'], [])
        self.board('mention.read', 400, ids=[1, '2'])
        self.board('mention.read', 400, ids=list(range(1, 82)))
        self.assertEqual(self.board()['seen_mentions'], [])
        self.board('mention.read', ids=[2, 2, 99])
        changed = self.board(after=2, revision=before['revision'])
        self.assertEqual(changed['seen_mentions'], [2])
        self.assertEqual(changed['messages'], [])
        self.board('mention.read', ids=[2])
        self.assertNotIn('ping', self.board(revision=changed['revision']))
        self.call(room, 'daemon', 'stop')
        connect(room)
        self.call(room, 'post', '--as', WRITER, '@全员 新消息')
        board = self.board()
        self.assertEqual(board['seen_mentions'], [2])
        self.assertEqual(board['read_by']['2'], [])
        self.assertEqual([a['name'] for a in board['agents']], [WRITER])
        self.board('post', reply_to=3, body='看过了')
        self.assertEqual(set(self.board()['seen_mentions']), {2, 3})
        other, _ = self.create('other-reminders')
        connect(other)
        self.call(other, 'post', '--as', WRITER, '@用户 另一间房')
        self.call(other, 'post', '--as', WRITER, '@所有人 也有第二条')
        self.assertEqual(self.board()['seen_mentions'], [])

    def test_member_context_reads_returned_originals_only_without_moving_cursor(self):
        room, status = self.create('context')
        self.port = status['ping']['web_port']
        page = BoardMarkup()
        page.feed(self.http(None).decode())
        self.session = page.session
        for text in ['未选中的历史', '按号取件', '搜索词', '搜索词', '最近一条']:
            self.call(room, 'post', '--as', WRITER, text)
        self.call(room, 'tail', 5)
        self.call(room, 'message', 1)
        self.call(room, 'search', '搜索词', '--as', FIRST, '--peek')
        self.call(room, 'message', 1, '--as', FIRST, '--peek')
        self.assertFalse(any(self.board()['read_by'].values()))
        self.call(room, 'message', 2, '--as', FIRST)
        self.call(room, 'search', '搜索词', '--as', FIRST, '--limit', 1)
        self.call(room, 'tail', 1, '--as', FIRST)
        board = self.board()
        self.assertEqual({mid for mid, readers in board['read_by'].items() if FIRST in readers}, {'2', '4', '5'})
        self.assertFalse(board['seen_mentions'])
        for mid in ('2', '4', '5'):
            row, = board['receipt_progress'][mid]
            self.assertEqual(row['state'], 'read')
            self.assertTrue(row['read_at'])
            self.assertFalse(row.get('response_id'))
        self.assertEqual(self.call(room, 'read', '--as', FIRST, '--peek')['cursor'], 0)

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
            {'id': 6, 'method': 'tools/call', 'params': {'name': 'room_post', 'arguments': {'body': 'x', 'agent': OTHER}}},
            {'id': 7, 'method': 'tools/call', 'params': {'name': 'room_stop', 'arguments': {}}},
            {'id': 8, 'method': 'ping'},
        ]
        stream = ''.join(json.dumps({'jsonrpc': '2.0', **m}, ensure_ascii=False) + '\n' for m in messages)
        process = subprocess.run([BIN, '--home', str(room), 'mcp', '--as', SECOND], env=self.env, cwd=self.root,
                                 text=True, capture_output=True, encoding='utf-8', timeout=20, input=stream, check=True)
        replies = [json.loads(line) for line in process.stdout.splitlines()]
        self.assertEqual([r['id'] for r in replies], list(range(1, 9)))
        self.assertEqual(replies[0]['result']['protocolVersion'], '2025-11-25')
        self.assertIn('room_post', [t['name'] for t in replies[1]['result']['tools']])
        for index in [2, 3, 4]:
            self.assertFalse(replies[index]['result']['isError'], replies[index])
        read = json.loads(replies[3]['result']['content'][0]['text'])
        self.assertEqual(read['messages'][0]['body'], 'MCP ☀')
        self.assertEqual(read['messages'][0]['agent'], SECOND)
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
        self.assertIn(f'ServerName="{name}"', guide)
        self.assertNotIn('{{server}}', guide)
        first, second = codex[name], google[name]
        self.assertEqual(first['command'], str(BIN))
        self.assertEqual(second['command'], str(BIN))
        self.assertEqual(first['args'], ['mcp', '--as', FIRST])
        self.assertEqual(second['args'], ['mcp', '--as', SECOND])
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

        posted, task = run(first, ('post', {'body': f'@{SECOND} 请检查接口，校验号 1638'}), ('task_add', {'title': '接口复核'}))
        read, claim, reply = run(second, ('read', {'mentions': True}),
                                 ('task_claim', {'id': task['item']['id'], 'version': task['item']['version']}), ('post', {'body': f'@{FIRST} 校验号 1638，检查完成'}))
        self.assertEqual(read['messages'], [posted['item']])
        self.assertEqual(claim['item']['owner'], SECOND)
        self.assertEqual(claim['item']['state'], 'doing')
        self.assertEqual(reply['item']['agent'], SECOND)
        run(second, ('task_update', {'id': task['item']['id'], 'version': task['item']['version'] + 1, 'state': 'done'}))
        inbox, tasks = run(first, ('read', {'mentions': True}), ('task_list', {}))
        self.assertEqual(inbox['messages'], [reply['item']])
        self.assertIn('1638', inbox['messages'][0]['body'])
        self.assertEqual(tasks['tasks'][0]['state'], 'done')
        self.assertEqual(tasks['tasks'][0]['owner'], SECOND)
        self.assertEqual(run(first, ('read', {}))[0]['messages'], [])
        self.assertEqual(run(second, ('read', {}))[0]['messages'], [reply['item']])
        ack = run(first, ('post', {'body': f'@{SECOND} 已验收任务'}))[0]
        self.assertEqual(run(second, ('read', {'mentions': True}))[0]['messages'], [ack['item']])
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
