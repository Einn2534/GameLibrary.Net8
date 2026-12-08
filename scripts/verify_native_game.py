import hashlib
import json
import pathlib
import sqlite3
import sys

root = pathlib.Path(sys.argv[1]).resolve()
before = json.loads((root / 'audio-immediately-before-launch.json').read_text(encoding='utf-8-sig'))
after = json.loads((root / 'audio-after-launch.json').read_text(encoding='utf-8-sig'))
new_sessions = sorted(set(after) - set(before))
assert len(new_sessions) == 1, 'Expected exactly one new fixture audio session'
pid = new_sessions[0]
assert abs(after[pid] - 0.20) < 0.0001, 'Fixture session volume must be 20%'
assert all(abs(after[p] - volume) < 0.0001 for p, volume in before.items() if p in after), 'Unrelated session volume changed'
con = sqlite3.connect((root / 'data' / 'library.sqlite').as_uri() + '?mode=ro', uri=True)
con.row_factory = sqlite3.Row
installation = dict(con.execute('SELECT * FROM Installation').fetchone())
assert pathlib.Path(installation['executable']).resolve() == root / 'input-game' / 'ProbeGame.exe'
profile = dict(con.execute('SELECT * FROM SaveProfile').fetchone())
assert profile['installationId'] == installation['id'] and json.loads(profile['relativePaths']) == ['save'] and profile['compatibilityConfirmed'] == 1
generation = dict(con.execute("SELECT * FROM SaveGeneration WHERE state='complete'").fetchone())
assert generation['profileId'] == profile['id']
manifest = json.loads(generation['manifest'])
assert len(manifest) == 1 and manifest[0]['Path'] == 'save/slot.sav'
save = (root / 'input-game' / 'save' / 'slot.sav').read_bytes()
saved = (pathlib.Path(generation['root']) / manifest[0]['Path']).read_bytes()
assert save == saved == b'1'
assert hashlib.sha256(saved).hexdigest().upper() == manifest[0]['Sha256'] and len(saved) == manifest[0]['Bytes']
assert con.execute('PRAGMA integrity_check').fetchone()[0] == 'ok'
assert not con.execute('PRAGMA foreign_key_check').fetchall()
binary = json.loads((root / 'process-start.json').read_text(encoding='utf-8-sig')) if (root / 'process-start.json').exists() else None
result = dict(passed=True, scope='actual native host: executable file picker, game launch, CoreAudio volume, game interaction/save, explicit save profile, verified generation',
              binary=binary,
              audio_pid=pid, volume=after[pid], unchanged_existing_sessions={p: v for p, v in before.items() if p in after},
              installation=installation, profile=profile, generation=generation, saved_sha256=manifest[0]['Sha256'],
              limitations=['Result applies to recorded host binary and this owned fixture', 'IME composition, restart, destructive UI operations and whole acceptance are separate'])
(root / 'game-audio-save-result.json').write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(dict(passed=True, audio_pid=pid, volume=after[pid], installation=installation['id'], generation=generation['id']), ensure_ascii=False))
