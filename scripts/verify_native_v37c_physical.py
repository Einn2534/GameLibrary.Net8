"""Read-only checks for the recorded v37c physical host session; never edits its DB."""
import hashlib
import json
from pathlib import Path
import sys

root = Path(sys.argv[1]).resolve()
workspace = Path(__file__).resolve().parents[1]
assert workspace / 'artifacts' in root.parents
read = lambda name: json.loads((root / name).read_text(encoding='utf-8-sig'))
def sha(path):
    digest = hashlib.sha256()
    with Path(path).open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            digest.update(block)
    return digest.hexdigest().upper()

checks = []
def check(name, condition):
    checks.append(dict(name=name, passed=bool(condition)))

names = ['db-empty.json', 'db-registered.json', 'db-tagged.json', 'db-reimported.json',
         'db-played.json', 'db-backed-up.json', 'db-restored-before-start.json', 'db-restored-played.json',
         'db-restored-closed.json', 'db-original-closed.json', 'db-original-restarted.json',
         'db-game-save-generation.json', 'db-final-closed.json']
dbs = {name: read(name) for name in names}
for name, db in dbs.items():
    check(name + ' integrity/FK', db['integrity_check'] == 'ok' and not db['foreign_key_check'])
initial = dbs['db-empty.json']
registered = dbs['db-registered.json']
tagged = dbs['db-tagged.json']
final = dbs['db-final-closed.json']
check('Prepared empty DB has zero works, videos and jobs', all(not initial[t] for t in ('Work', 'MediaItem', 'Job')))
check('RAR registered as one parent and ten videos', len(registered['Work']) == 1 and len(registered['MediaItem']) == 10)
identity_columns = {'MediaItem': ('id', 'workId', 'title', 'ordinal'),
                    'MediaSource': ('mediaId', 'memberId', 'artifactId'),
                    'ArchiveMember': ('id', 'artifactId', 'path', 'kind', 'bytes')}
for table, columns in identity_columns.items():
    original = {tuple(r[k] for k in columns) for r in registered[table]}
    original_artifacts = {r['artifactId'] for r in registered['ArchiveMember']}
    for name, db in dbs.items():
        if name == 'db-empty.json':
            continue
        rows = db[table] if table != 'ArchiveMember' else [r for r in db[table] if r['artifactId'] in original_artifacts]
        current = {tuple(r[k] for k in columns) for r in rows}
        check(table + ' exact original identities and count at ' + name,
              current == original and len(rows) == len(registered[table]))
work_id = registered['Work'][0]['id']
for name, db in dbs.items():
    if name != 'db-empty.json':
        expected_works = 2 if name in ('db-game-save-generation.json', 'db-final-closed.json') else 1
        check('Original parent relations and work count at ' + name,
              all(r['workId'] == work_id for r in db['MediaItem']) and
              sum(r['id'] == work_id for r in db['Work']) == 1 and len(db['Work']) == expected_works)
        check('Original archive identity and parent edge at ' + name,
              [r for r in db['Artifact'] if r['id'] in original_artifacts] == registered['Artifact'] and
              [r for r in db['WorkArtifact'] if r['artifactId'] in original_artifacts] == registered['WorkArtifact'])
media01 = next(r['id'] for r in registered['MediaItem'] if r['title'] == '01.mp4')
check('One manually added tag targets only 01.mp4', len(tagged['Tag']) == len(tagged['TagOverride']) == 1 and tagged['Tag'][0]['name'] == '\u65e5\u672c\u8a9e' and tagged['TagOverride'][0]['targetId'] == media01 and tagged['TagOverride'][0]['targetType'] == 'media' and tagged['TagOverride'][0]['action'] == 'add')
for name in names[3:]:
    check('Exact manual tag retained at ' + name, dbs[name]['Tag'] == tagged['Tag'] and dbs[name]['TagOverride'] == tagged['TagOverride'])
for name, expected_root, player_name in [('db-played.json', root, 'player-process.json'), ('db-restored-closed.json', Path(str(root) + '-recovered'), 'restored-player-process.json')]:
    db = dbs[name]
    materialization = db['Materialization'][0]
    manifest = json.loads(materialization['manifest'])
    target = Path(materialization['root'])
    check(name + ' all eleven extracted files match', materialization['state'] == 'complete' and len(manifest) == 11 and all((target / f['Path']).stat().st_size == f['Bytes'] and sha(target / f['Path']) == f['Sha256'] for f in manifest))
    check(name + ' expansion belongs to correct root', target.parent.resolve() == (expected_root / 'expanded').resolve())
    check(name + ' ten thumbnail hashes', len(db['MediaAsset']) == 10 and all(sha(expected_root / a['thumbnailPath']) == a['thumbnailHash'] for a in db['MediaAsset']))
    player = read(player_name)
    check(name + ' actual VLC command targets same 01.mp4', str(target / '01.mp4').lower() in player['CommandLine'].lower())
check('RAR fixture copy unchanged', sha(root / 'inputs/ten-videos.rar') == '15B66570D050D2EF35EF0D86B04925745AB7561E6A510B7A98D4D1F423CAB21C')
game_copy = read('game-fixture-copy.json')
check('All 401 immutable game inputs unchanged', len(game_copy['files']) == 401 and all((root / 'input-game' / f['path']).stat().st_size == f['size'] and sha(root / 'input-game' / f['path']) == f['sha256'] for f in game_copy['files']))
before = read('audio-immediately-before-game.json')
after = read('audio-after-game-launch.json')
game = read('game-process.json')
pid = str(game['ProcessId'])
check('Actual fixture game volume is twenty percent', pid in after and abs(after[pid] - .2) < .0001)
check('Other surviving audio sessions unchanged', all(abs(after[k] - v) < .0001 for k, v in before.items() if k in after))
check('No fixture game session after normal exit', pid not in read('audio-after-game-exit.json'))
installation = final['Installation'][0]
profile = final['SaveProfile'][0]
check('Selected actual executable stored', Path(installation['executable']).resolve() == root / 'input-game/ProbeGame.exe')
check('Save scope explicitly confirmed for same installation', profile['installationId'] == installation['id'] and json.loads(profile['relativePaths']) == ['save'] and profile['compatibilityConfirmed'] == 1)
generation = final['SaveGeneration'][0]
manifest = json.loads(generation['manifest'])
check('Verified actual save generation matches score one', generation['state'] == 'complete' and generation['profileId'] == profile['id'] and len(manifest) == 1 and manifest[0]['Path'] == 'save/slot.sav' and (Path(generation['root']) / manifest[0]['Path']).read_bytes() == (root / 'input-game/save/slot.sav').read_bytes() == b'1' and sha(Path(generation['root']) / manifest[0]['Path']) == manifest[0]['Sha256'])
check('Automatic organization and old deletion disabled', not json.loads(final['Setting'][0]['value'])['AutoOrganize'] and not json.loads(final['Setting'][0]['value'])['AutoDeleteOld'])
binary = read('binary-hashes.json')
expected = {'GameLibrary.Windows.exe': '8E6B5CD22906D9941BAB3969CE2CB2B916DC6A84D3A64C77226550574E8A99BF', 'GameLibrary.Windows.dll': '76DAB9316984B43E6BB75CFD3C9499E3D4E0FDAAA3D61268E527C5EE7F3E6D5C', 'Library.Core.dll': 'B9CB48C6CFD4645CEA8ED416BCCFB278BA76AF54AF926D0C01599E16BF151A69'}
check('Exact v37c host binaries still match captured SHA',
      len(binary) == len(expected) and {Path(entry['Path']).name for entry in binary} == set(expected) and
      all(entry['Algorithm'] == 'SHA256' and entry['Hash'] == expected[Path(entry['Path']).name] == sha(entry['Path']) for entry in binary))
result = dict(passed=all(c['passed'] for c in checks), checks=checks, workId=work_id, taggedMediaId=media01, gamePid=pid, binary=binary, scope='Recorded physical WPF session: file picker, ten-video RAR, physical IME composition/conversion/commit, one-child tag, reimport, actual VLC, backup/restore/new-host/re-expansion, original normal exit/restart, fixture game/audio/save generation. Read-only DB/file correspondence.', limitations=['No whole V/T/I/R acceptance or transfer-in-progress/crash boundary claim', 'No separate SDK-free Windows proof', 'Prepared tool settings precede initial UI; Unicode paths used literal type_text, tag used individual physical press_key IME', 'Automatic media probing changes duration/image metadata while identity remains stable; compare IDs and parent edges, not every mutable MediaItem column'])
(root / 'result.json').write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(dict(passed=result['passed'], checks=len(checks), failures=[c['name'] for c in checks if not c['passed']], evidence=str(root / 'result.json'))))
if not result['passed']:
    raise SystemExit(1)
