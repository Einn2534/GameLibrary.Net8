"""Observe two saved article gateway responses; never read bodies or follow redirects."""
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import sqlite3
import sys
import urllib.error
import urllib.parse
import urllib.request

workspace = Path(__file__).resolve().parents[1]
database, entry_id, output = Path(sys.argv[1]).resolve(), sys.argv[2], Path(sys.argv[3]).resolve()
assert workspace / 'artifacts' in database.parents
assert Path('D:/GameLibraryNext-test-evidence') in output.parents and not output.exists()

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None

with sqlite3.connect(database.as_uri() + '?mode=ro', uri=True) as db:
    entry = db.execute('SELECT articleUrl FROM DownloadEntry WHERE id=?', (entry_id,)).fetchone()
    assert entry is not None
    links = []
    for channel in ('primary', 'mirror'):
        row = db.execute('SELECT url,platform FROM DownloadLink WHERE entryId=? AND channel=? AND current=1 ORDER BY id LIMIT 1',
                         (entry_id, channel)).fetchone()
        assert row is not None
        uri = urllib.parse.urlparse(row[0])
        assert uri.scheme == 'https' and uri.hostname == 'kimochi.info' and uri.path.startswith('/download/')
        links.append((channel, row[1], row[0]))

observations = []
opener = urllib.request.build_opener(NoRedirect())
for channel, platform, url in links:
    started = datetime.now(timezone.utc).isoformat()
    request = urllib.request.Request(url, headers={'User-Agent': 'GameLibraryNext/0.1', 'Accept-Encoding': 'identity'})
    try:
        try:
            response = opener.open(request, timeout=30)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            observations.append({'channel': channel, 'platform': platform, 'requestUrl': url, 'atUtc': started,
                                 'status': response.code, 'headers': dict(response.headers), 'bodyBytesRead': 0,
                                 'redirectFollowed': False})
    except Exception as error:
        observations.append({'channel': channel, 'platform': platform, 'requestUrl': url, 'atUtc': started,
                             'errorType': type(error).__name__, 'error': str(error), 'bodyBytesRead': 0,
                             'redirectFollowed': False})
proof = {'scope': 'Saved original article gateway URLs, anonymous GET response headers only. No article refresh, asset body, redirect, login or bypass; not end-to-end acceptance.',
         'database': str(database), 'databaseSha256': hashlib.sha256(database.read_bytes()).hexdigest().upper(),
         'entryId': entry_id, 'articleUrl': entry[0], 'observations': observations}
output.parent.mkdir(parents=True, exist_ok=True)
output.write_text(json.dumps(proof, indent=2, ensure_ascii=False), encoding='utf-8')
print(json.dumps([{'channel': item['channel'], 'status': item.get('status'), 'locationPresent': bool(item.get('headers', {}).get('Location')),
                   'errorType': item.get('errorType')} for item in observations]))
