"""Run optional layout checks with Python, a built room.exe and local Chrome or Edge."""

from contextlib import closing
from http.client import HTTPConnection
import html
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import unittest

import test_rooms as fixtures


def browser():
    for variable in ('ProgramFiles', 'ProgramFiles(x86)', 'LOCALAPPDATA'):
        if not os.environ.get(variable):
            continue
        for name in ('Google/Chrome/Application/chrome.exe', 'Microsoft/Edge/Application/msedge.exe'):
            path = Path(os.environ[variable]) / name
            if path.is_file():
                return path
    raise RuntimeError('Install Chrome or Edge to run the optional layout check.')


class LayoutCheck(fixtures.RoomTests):
    def prepare_page(self):
        room, state = self.create('layout-check')
        self.port = state['ping']['web_port']
        page = self.http(None).decode()
        parser = fixtures.BoardMarkup()
        parser.feed(page)
        self.session = parser.session
        self.call(room, 'post', '--as', fixtures.WRITER, '示例消息')
        with closing(sqlite3.connect(room / 'room.db')) as db, db:
            db.execute("UPDATE room_client_version SET oldest_client_version='1.9.9'")

        # Use real read-only API shapes. Only the disposable HTML fixture
        # contains synthetic history. Do not copy room credentials.
        board = self.board()
        board['messages'] = [dict(board['messages'][0], id=i, body=f'举例说明第 {i} 条消息的进度。')
                             for i in range(1, 24)]
        board['stats']['messages'] = len(board['messages'])
        source = 'window.boardSnapshot = ' + json.dumps(board) + ';\n'
        source += 'window.previewSnapshot = ' + json.dumps(self.board('board.preview')) + ';\n'
        for name in ('icon.png', 'board.js', 'board.css', 'highlight.js', 'markdown-libs.js'):
            with closing(HTTPConnection('127.0.0.1', self.port, timeout=8)) as connection:
                connection.request('GET', '/' + name)
                response = connection.getresponse()
                self.assertEqual(response.status, 200)
                (self.root / name).write_bytes(response.read())
        self.call(room, 'daemon', 'stop')
        return page, source

    def test_layout(self):
        chrome = browser()
        page, snapshots = self.prepare_page()
        page = re.sub(r'(name="room-session" content=")[^"]+', r'\1test-only', page)
        page = page.replace('src="/', 'src="').replace('href="/', 'href="')
        page = page.replace('</body>', '<script src="snapshots.js"></script><script src="layout.js"></script></body>')
        (self.root / 'index.html').write_text(page, encoding='utf-8')
        (self.root / 'snapshots.js').write_text(snapshots, encoding='utf-8')
        shutil.copyfile(Path(__file__).with_name('layout.js'), self.root / 'layout.js')

        # Explicit iframe sizes keep mobile layouts below Chromium's minimum window width.
        for width, height in ((1440, 960), (768, 720), (390, 844)):
            with self.subTest(width=width, height=height):
                wrapper = self.root / 'viewport.html'
                wrapper.write_text('<!doctype html><meta charset="utf-8"><output hidden></output>'
                                   '<script>onmessage=e=>document.querySelector("output").textContent=e.data</script>'
                                   f'<iframe width="{width}" height="{height}" src="index.html#messages"></iframe>',
                                   encoding='utf-8')
                flags = ['--headless=new', '--no-first-run', '--no-default-browser-check',
                         '--disable-background-networking', '--disable-sync', '--disable-extensions',
                         '--disable-component-update', '--user-data-dir=' + str(self.root / f'profile-{width}'),
                         '--virtual-time-budget=3500', '--window-size=1500,1000', '--dump-dom', wrapper.as_uri()]
                result = subprocess.run([chrome, *flags], encoding='utf-8', errors='replace', capture_output=True,
                                        timeout=30, creationflags=subprocess.CREATE_NO_WINDOW, check=True)
                data = re.search('<output[^>]*>([^<]*)', result.stdout)
                self.assertIsNotNone(data)
                self.assertEqual(html.unescape(data[1]), f'ok {width}x{height}')


if __name__ == '__main__':
    unittest.main(argv=['check_layout', 'LayoutCheck.test_layout'], verbosity=2)
