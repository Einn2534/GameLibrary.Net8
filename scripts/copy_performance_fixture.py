"""Copy only an identified synthetic 10k/100k test corpus to a fresh owned root."""
import hashlib
import json
from pathlib import Path
import sqlite3
import sys

workspace = Path(__file__).resolve().parent.parent
allowed = (workspace / 'artifacts').resolve()
source = Path(sys.argv[1]).resolve()
destination = Path(sys.argv[2]).resolve()
assert allowed in source.parents and allowed in destination.parents
assert source.is_dir() and not destination.exists()
destination.mkdir()
with sqlite3.connect((source / 'library.sqlite').as_uri() + '?mode=ro', uri=True) as original:
    assert original.execute('SELECT COUNT(*) FROM Work').fetchone()[0] == 10000
    assert original.execute('SELECT COUNT(*) FROM MediaItem').fetchone()[0] == 100000
    locations = original.execute('SELECT id,path FROM FileLocation').fetchall()
    assert len(locations) == 10000
    assert all(str((source / 'synthetic-references').resolve()).lower() in path.lower() for _, path in locations)
    assert original.execute('SELECT COUNT(*) FROM Materialization').fetchone()[0] == 0
    with sqlite3.connect(destination / 'library.sqlite') as copied:
        original.backup(copied)
        copied.execute("DELETE FROM Setting WHERE key='settings'")
        for location, path in locations:
            copied.execute('UPDATE FileLocation SET path=? WHERE id=?', (str(destination / 'synthetic-references' / Path(path).name), location))
        copied.commit()
        assert copied.execute('PRAGMA integrity_check').fetchone()[0] == 'ok'
        assert not copied.execute('PRAGMA foreign_key_check').fetchall()
digest=hashlib.sha256()
with (source / 'library.sqlite').open('rb') as stream:
    for chunk in iter(lambda: stream.read(131072), b''):
        digest.update(chunk)
proof = {'source': str(source), 'destination': str(destination), 'method': 'SQLite read-only-source backup, fresh destination; only synthetic missing reference paths/settings rebased in copy', 'workCount': 10000, 'mediaCount': 100000, 'sourceDatabaseSha256': digest.hexdigest().upper()}
(destination.parent / 'fixture-copy.json').write_text(json.dumps(proof, indent=2), encoding='utf-8')
print('Copied coherent synthetic 10000 Work / 100000 Media fixture; original retained.')
