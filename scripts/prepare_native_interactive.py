"""Configure only an empty owned interactive-test DB, using pinned local tools."""
import json
import shutil
import sqlite3
import sys
from pathlib import Path

workspace = Path(__file__).resolve().parent.parent
root = Path(sys.argv[1]).resolve()
artifact_root = (workspace / 'artifacts').resolve()
if artifact_root not in root.parents:
    raise SystemExit('Interactive fixtures require an owned artifacts root.')
vendor = workspace / 'artifacts/vendor/run-20261004-025344-baf9eeeb'
tools = {
    'SevenZip': str(vendor / '7zip-26.03/7z.exe'),
    'Ffprobe': str(vendor / 'ffmpeg-9.0.2/ffprobe.exe'),
    'Ffmpeg': str(vendor / 'ffmpeg-9.0.2/ffmpeg.exe'),
    'Player': r'C:\Program Files\VideoLAN\VLC\vlc.exe',
}
if not all(Path(path).is_file() for path in tools.values()):
    raise SystemExit('Pinned/pre-existing fixture tools are missing.')
with sqlite3.connect(str(root / 'library.sqlite')) as db:
    for table in ('Work', 'MediaItem', 'Job'):
        if db.execute('SELECT COUNT(*) FROM '+table).fetchone()[0] != 0:
            raise SystemExit('Interactive setup refuses an existing library.')
    settings = json.loads(db.execute("SELECT value FROM Setting WHERE key='settings'").fetchone()[0])
    settings.update(tools)
    settings['Language'] = 'en'
    db.execute("UPDATE Setting SET value=? WHERE key='settings'", (json.dumps(settings),))
inputs = root / 'inputs'
inputs.mkdir()
shutil.copyfile(str(workspace / 'artifacts/fixtures/ten-videos.rar'), str(inputs / 'ten-videos.rar'))
(root / 'fixture-settings.json').write_text(json.dumps(settings, indent=2), encoding='utf-8')
print('Configured empty English native fixture with pinned 7-Zip/FFmpeg and existing VLC.')
