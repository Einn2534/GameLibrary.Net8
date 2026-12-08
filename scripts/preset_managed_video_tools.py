"""Set prior auto-detected paths only in an identified fresh distribution test DB."""
import json
from pathlib import Path
import sqlite3
import sys

data, app = (Path(value).resolve() for value in sys.argv[1:3])
boundary = Path('D:/GameLibraryNext-test-evidence/distribution-tests').resolve()
assert boundary in data.parents and boundary in app.parents
assert data.name == 'fresh-empty-library' and app.name == 'app'
assert app.parent == data.parent.parent
with sqlite3.connect(data / 'library.sqlite') as db:
    assert db.execute('SELECT COUNT(*) FROM Work').fetchone()[0] == 0
    assert db.execute('SELECT COUNT(*) FROM MediaItem').fetchone()[0] == 0
    row = db.execute("SELECT value FROM Setting WHERE key='settings'").fetchone()
    settings = json.loads(row[0])
    settings.update(SevenZip='', Ffmpeg=str(app / 'tools/ffmpeg/ffmpeg.exe'),
                    Ffprobe=str(app / 'tools/ffmpeg/ffprobe.exe'))
    db.execute("UPDATE Setting SET value=? WHERE key='settings'", (json.dumps(settings),))
    db.commit()
    assert db.execute('PRAGMA integrity_check').fetchone()[0] == 'ok'
(app.parent / 'preset-managed-video-settings.json').write_text(
    json.dumps({'scope': 'Prior auto-detected managed paths in an empty owned DB; test setup only',
                'settings': settings}, indent=2), encoding='utf-8')
