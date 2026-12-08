"""Read-only DB/file correspondence for the physically operated restored v30 host."""
import hashlib
import json
from pathlib import Path

workspace = Path(__file__).resolve().parents[1]
evidence = workspace / 'artifacts/native-v30-restored-20261004-0920'
restored = workspace / 'artifacts/native-v24-interactive-20261003-223941-7210956b-recovered'
game = Path('D:/GameLibraryNext-test-evidence/native-game-v30-20261004-0926')
checks = []

def read(path):
    return json.loads(Path(path).read_text(encoding='utf-8-sig'))

def sha(path):
    with Path(path).open('rb') as stream:
        digest = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            digest.update(block)
    return digest.hexdigest().upper()

def check(name, value):
    checks.append(dict(name=name, passed=bool(value)))

before = read(evidence / 'before-restored-start.json')
expanded = read(evidence / 'after-reextract.json')
closed = read(evidence / 'after-normal-exit.json')
for name, db in [('before', before), ('expanded', expanded), ('closed', closed)]:
    check(name + ' SQLite integrity/FK', db['integrity_check'] == 'ok' and not db['foreign_key_check'])
for table in ['Work', 'Artifact', 'ArchiveMember', 'MediaItem', 'MediaSource', 'WorkArtifact', 'Tag', 'TagOverride']:
    check('Recovery re-expansion preserves ' + table, before[table] == expanded[table] == closed[table])
check('One parent and ten fixed children', len(closed['Work']) == 1 and len(closed['MediaItem']) == 10 and closed['Work'][0]['id'] == '009cca07-2a17-4b88-9ead-3a8dce93a698' and len({row['id'] for row in closed['MediaItem']}) == 10)
check('Single manual tag remains on same video', len(closed['TagOverride']) == 1 and closed['Tag'][0]['name'] == '日本語,動画固有' and closed['TagOverride'][0]['targetId'] == '4a15f7e8-8772-4cd6-b050-58b244b0878f')
materialization = closed['Materialization'][0]
manifest = json.loads(materialization['manifest'])
check('All eleven re-expanded files match manifest', len(manifest) == 11 and materialization['state'] == 'complete' and all((Path(materialization['root']) / item['Path']).stat().st_size == item['Bytes'] and sha(Path(materialization['root']) / item['Path']) == item['Sha256'] for item in manifest))
check('Re-expansion uses restored dedicated root', Path(materialization['root']).resolve().parent == (restored / 'expanded').resolve())
check('Ten recovered thumbnail hashes remain valid', len(closed['MediaAsset']) == 10 and all(sha(restored / item['thumbnailPath']) == item['thumbnailHash'] for item in closed['MediaAsset']))
player = read(evidence / 'player-process.json')
video_path = str(Path(materialization['root']) / '01.mp4')
check('Actual player command targets restored 01.mp4', player['ExecutablePath'] == 'C:\\Program Files\\VideoLAN\\VLC\\vlc.exe' and video_path in player['CommandLine'])
check('Playback image/15-second capture retained', (evidence / 'restored-player-0.png').stat().st_size > 10000 and '00:15' in (evidence / 'restored-player-tree.txt').read_text(encoding='utf-8'))
check('RAR fixture/source copy remain unchanged', sha(workspace / 'artifacts/fixtures/ten-videos.rar') == sha(workspace / 'artifacts/native-v24-interactive-20261003-223941-7210956b/inputs/ten-videos.rar') == closed['Artifact'][0]['sha256'])
game_db = read(game / 'after-normal-exit-db.json')
source_game = workspace / 'artifacts/fixtures/probe-game'
members = game_db['ArchiveMember']
check('All 401 copied immutable game inputs and fixture originals match', len(members) == 401 and all(sha(source_game / row['path']) == sha(game / 'input-game' / row['path']) == row['sha256'] for row in members))
game_result = read(game / 'game-audio-save-result.json')
check('Real game volume/save verification passed', game_result['passed'] and game_result['volume'] == 0.20 and game_result['binary']['coreSha256'] == read(evidence / 'process-start.json')['coreSha256'])
exits = read(game / 'normal-exit-observation.json')
check('Both hosts, fixture game and VLC normally exited', not any(exits[field] for field in ['hostStillRunning', 'restoredHostStillRunning', 'gameStillRunning', 'vlcStillRunning']))
result = dict(passed=all(item['passed'] for item in checks), checks=checks, binary=read(evidence / 'process-start.json'), scope='Actual v30 physical WPF actions, restored re-expansion/playback and copied fixture game/audio/save. Later tool-autodetection changes require their own verification.', limitations=['Game path and save text were set via UIA; this is not physical IME composition proof', 'Candidate app installer was patched after its manifest; ZIP remains an earlier development candidate', 'Separate SDK-free Windows, real service pipeline and whole acceptance remain outstanding'])
(evidence / 'result.json').write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(dict(passed=result['passed'], passed_checks=sum(item['passed'] for item in checks), total_checks=len(checks), failures=[item['name'] for item in checks if not item['passed']]), ensure_ascii=False))
raise SystemExit(0 if result['passed'] else 1)
