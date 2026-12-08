"""Read-only checks of the physically operated v25 RAR/backup/restart evidence."""
import hashlib
import json
from pathlib import Path

workspace = Path(__file__).resolve().parents[1]
root = workspace / 'artifacts/native-v24-interactive-20261003-223941-7210956b'
checks = []

def read(name):
    return json.loads((root / name).read_text(encoding='utf-8-sig'))

def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest().upper()

def check(name, passed):
    checks.append({'name': name, 'passed': bool(passed)})

tagged = read('native-v25-tag-db.json')
expanded = read('native-v25-expanded-db.json')
reimported = read('native-v25-reimport-db.json')
before_restart = read('native-v25-before-restart-db.json')
restarted = read('native-v25-restarted-db.json')
restored = read('native-v25-restored-db.json')
for name, db in [('tagged', tagged), ('expanded', expanded), ('reimported', reimported), ('before_restart', before_restart), ('restarted', restarted), ('restored', restored)]:
    check(name+' SQLite integrity and foreign keys', db['integrity_check']=='ok' and not db['foreign_key_check'])
work_id = '009cca07-2a17-4b88-9ead-3a8dce93a698'
media_id = '4a15f7e8-8772-4cd6-b050-58b244b0878f'
check('One parent and ten unique child IDs', len(restarted['Work'])==1 and restarted['Work'][0]['id']==work_id and len(restarted['MediaItem'])==10 and len({m['id'] for m in restarted['MediaItem']})==10 and all(m['workId']==work_id for m in restarted['MediaItem']))
for table in ['Work', 'Artifact', 'ArchiveMember', 'MediaItem', 'MediaSource', 'WorkArtifact']:
    check('Tag-before-expansion IDs preserved: '+table, [x.get('id', x) for x in tagged[table]]==[x.get('id', x) for x in restarted[table]])
for table in ['Work', 'Artifact', 'ArchiveMember', 'MediaItem', 'MediaSource', 'WorkArtifact', 'Tag', 'TagOverride', 'Materialization', 'MediaAsset']:
    check('Exact reimport correspondence: '+table, expanded[table]==reimported[table])
    check('Exact restart correspondence: '+table, before_restart[table]==restarted[table])
check('Comma-containing Japanese tag belongs only to 01.mp4', len(restarted['Tag'])==len(restarted['TagOverride'])==1 and restarted['Tag'][0]['name']=='日本語,動画固有' and restarted['TagOverride'][0]['targetType']=='media' and restarted['TagOverride'][0]['targetId']==media_id and restarted['TagOverride'][0]['action']=='add')
check('All ten real probes completed', len([j for j in restarted['Job'] if j['kind']=='media-probe'])==10 and all(j['state']=='complete' for j in restarted['Job']) and all(m['duration']==15 and m['width']==320 and m['height']==180 and m['probeError'] is None for m in restarted['MediaItem']))
materialization = restarted['Materialization'][0]
manifest = json.loads(materialization['manifest'])
check('Eleven actual expanded files match manifest bytes and SHA', len(manifest)==11 and all((Path(materialization['root'])/x['Path']).stat().st_size==x['Bytes'] and sha(Path(materialization['root'])/x['Path'])==x['Sha256'] for x in manifest))
check('Ten real thumbnail files match saved SHA', len(restarted['MediaAsset'])==10 and all(sha(root/x['thumbnailPath'])==x['thumbnailHash'] and x['error'] is None for x in restarted['MediaAsset']))
artifact = restarted['Artifact'][0]
check('Copied and fixture RAR originals unchanged', artifact['sha256']=='15B66570D050D2EF35EF0D86B04925745AB7561E6A510B7A98D4D1F423CAB21C' and sha(root/'inputs/ten-videos.rar')==sha(workspace/'artifacts/fixtures/ten-videos.rar')==artifact['sha256'] and (root/'inputs/ten-videos.rar').stat().st_size==artifact['bytes']==459781)
settings = json.loads(restarted['Setting'][0]['value'])
check('Language persisted from physical settings and automatic actions disabled', settings['Language']=='ja' and not settings['AutoOrganize'] and not settings['AutoDeleteOld'])
for table in ['Work', 'Artifact', 'ArchiveMember', 'MediaItem', 'MediaSource', 'WorkArtifact', 'Tag', 'TagOverride']:
    check('Restored IDs, tags and relationships: '+table, restored[table]==reimported[table])
recovery_root = Path(str(root)+'-recovered')
recovery_settings = json.loads(restored['Setting'][0]['value'])
check('Recovery isolates expansions and resets tool locations', recovery_settings['DataRoot']==str(recovery_root) and recovery_settings['ExpandedRoot']==str(recovery_root/'expanded') and recovery_settings['SevenZip']==recovery_settings['Ffprobe']==recovery_settings['Ffmpeg']=='' and restored['Materialization'][0]['state']=='missing' and Path(restored['Materialization'][0]['root'])==recovery_root/'expanded'/artifact['id'] and not Path(restored['Materialization'][0]['root']).exists())
check('Restored cache bytes match DB', all(sha(recovery_root/x['thumbnailPath'])==x['thumbnailHash'] for x in restored['MediaAsset']))
player = read('native-v25-player-process.json')
check('Physical playback passed exact verified 01.mp4 path to existing VLC', player['ExecutablePath']==settings['Player'] and str(Path(materialization['root'])/'01.mp4') in player['CommandLine'])
start = read('process-start-v25.json')
restart = read('process-restart-v25.json')
check('Same self-contained binary used before and after restart', start['Sha256']==restart['Sha256']==sha(start['Executable']))
for name in ['native-v25-normal-exit.json', 'native-v25-restart-normal-exit.json']:
    check('Observed normal close: '+name, read(name)['Exited'] is True)
tree = (root/'native-v25-restarted-tag-filter-tree.txt').read_text(encoding='utf-8')
check('Physical restarted filter contains exactly tagged Media ID', tree.count('MediaBrowseRow {')==1 and media_id in tree and '日本語,動画固有 ×' in tree)
evidence = sorted(p for p in root.glob('native-v25-*') if p.suffix in ('.png', '.txt', '.json') and p.name!='native-v25-result.json')
report = {'passed': all(c['passed'] for c in checks), 'scope': 'Physical v25 Windows file picker / normal RAR register / individual Japanese comma tag via set_value (not IME) / real extraction and automatic FFmpeg analysis / reimport / actual VLC image / normal exit / persisted ja language restart / chip filter. Physical backup and separate-root restore were operated, but the restored app was not launched or re-expanded in this interval. This is not SDK-free separate-Windows evidence or all-host acceptance.', 'root':str(root), 'workId':work_id, 'taggedMediaId':media_id, 'checks':checks, 'evidence':[{'file':str(p),'sha256':sha(p)} for p in evidence]}
(root/'native-v25-result.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
print(json.dumps({'passed':report['passed'],'checks':len(checks),'failed':[c['name'] for c in checks if not c['passed']],'evidence':str(root/'native-v25-result.json')},ensure_ascii=False))
raise SystemExit(0 if report['passed'] else 1)
