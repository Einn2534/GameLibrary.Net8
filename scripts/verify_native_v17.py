"""Read-only comparison of the v17 UI run, its restart snapshots, and real files."""
import hashlib
import json
from pathlib import Path
import subprocess

workspace = Path(__file__).resolve().parents[1]
root = workspace / 'artifacts/native-download-v16-20261004-051530'
before = json.loads((root / 'before-v17-db.json').read_text(encoding='utf-8-sig'))
saved = json.loads((root / 'after-v17-media-db.json').read_text(encoding='utf-8-sig'))
restarted = json.loads((root / 'restarted-v17-media-db.json').read_text(encoding='utf-8-sig'))
checks = []

def check(name, value):
    checks.append({'name': name, 'passed': bool(value)})
    if not value:
        raise AssertionError(name)

def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest().upper()

for snapshot in (before, saved, restarted):
    check('SQLite integrity and foreign keys', snapshot['integrity_check'] == 'ok' and not snapshot['foreign_key_check'])

transfer_id = '5b07bb72-3337-426c-8ec1-f549aa529ee9'
queued = next(x for x in before['DownloadTransfer'] if x['id'] == transfer_id)
receipt = next(x for x in restarted['DownloadTransfer'] if x['id'] == transfer_id)
check('UI queued ID reused after restart for actual public Drive receive', queued['state'] == 'queued' and receipt['state'] == 'complete')
check('Receipt created time and download Job UUID persisted', queued['createdUtc'] == receipt['createdUtc'] and
      next(x['id'] for x in before['Job'] if x['kind'] == 'download' and x['target'] == transfer_id) ==
      next(x['id'] for x in restarted['Job'] if x['kind'] == 'download' and x['target'] == transfer_id))
output = Path(receipt['outputPath'])
check('Actual five-byte file matches DB bytes, prefix hash and final SHA', output.read_bytes() == b'spam\n' and
      receipt['receivedBytes'] == receipt['totalBytes'] == 5 and digest(output) == receipt['prefixHash'] == receipt['sha256'])
for table in ['DownloadBatch', 'DownloadDiscovery', 'DownloadEntry', 'DownloadLink', 'DownloadPage', 'DownloadStage', 'SourceRecord']:
    check('Prior human pipeline records preserved: ' + table, before[table] == restarted[table])

work_id = '414dc95a-b621-4a65-a6a2-7ad2b1f07421'
media_id = 'c0949224-a333-4fec-a98d-53afc90c1be1'
check('One saved video collection and ten child Media IDs', len(restarted['Work']) == 1 and restarted['Work'][0]['id'] == work_id and
      len(restarted['MediaItem']) == 10 and all(x['workId'] == work_id for x in restarted['MediaItem']))
for table in ['Work', 'MediaItem', 'MediaSource', 'ArchiveMember', 'Artifact', 'WorkArtifact', 'Materialization', 'MediaAsset', 'Tag', 'TagOverride']:
    check('Reimport/restart preserved saved correspondence: ' + table, saved[table] == restarted[table])
check('Japanese manual tag belongs only to 01.mp4', len(restarted['TagOverride']) == 1 and
      restarted['TagOverride'][0]['targetType'] == 'media' and restarted['TagOverride'][0]['targetId'] == media_id and
      restarted['Tag'][0]['name'] == '日本語・動画固有')
jobs = [x for x in restarted['Job'] if x['kind'] == 'media-probe']
check('Ten durable automatic jobs completed and retained UUIDs', len(jobs) == 10 and all(x['state'] == 'complete' for x in jobs) and
      sorted(x['id'] for x in jobs) == sorted(x['id'] for x in saved['Job'] if x['kind'] == 'media-probe'))
check('Actual duration/resolution saved for all ten videos', all(x['duration'] == 15 and x['width'] == 320 and x['height'] == 180 and
      x['probeError'] is None for x in restarted['MediaItem']))
manifest = json.loads(restarted['Materialization'][0]['manifest'])
expanded = Path(restarted['Materialization'][0]['root'])
check('All eleven expanded files including subtitle match saved manifests', len(manifest) == 11 and all(
      (expanded / x['Path']).stat().st_size == x['Bytes'] and digest(expanded / x['Path']) == x['Sha256'] for x in manifest))
assets = restarted['MediaAsset']
check('Ten real cached images match saved SHA and known video source', len(assets) == 10 and all(
      digest(root / x['thumbnailPath']) == x['thumbnailHash'] and x['error'] is None and
      any(s['mediaId'] == x['mediaId'] and any(m['id'] == s['memberId'] and m['sha256'] == x['sourceHash'] for m in restarted['ArchiveMember'])
          for s in restarted['MediaSource']) for x in assets))
artifact = restarted['Artifact'][0]
check('Input archive remains unchanged', digest(workspace / 'artifacts/fixtures/ten-videos.zip') == artifact['sha256'] and
      (workspace / 'artifacts/fixtures/ten-videos.zip').stat().st_size == artifact['bytes'])

settings = json.loads(restarted['Setting'][0]['value'])
tools = {}
for key, arg in [('SevenZip', 'i'), ('Ffprobe', '-version'), ('Ffmpeg', '-version')]:
    executable = Path(settings[key])
    result = subprocess.run([str(executable), arg], capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=15)
    tools[key] = {'path': str(executable), 'sha256': digest(executable), 'exitCode': result.returncode,
                  'versionLines': (result.stdout + result.stderr).splitlines()[:5]}
evidence_files = ['native-v17-vlc.png', 'native-v17-tag-and-thumbnail.png', 'native-v17-restarted-tag-filter.png',
                  'restart-v17-binary-hashes.json', 'vertical-restart-v17-process.json']
report = {'scope': 'Real v17 Windows file picker / registration / automatic analysis / selected tag / reimport / external VLC playback / normal exit and restart. Japanese set_value is not physical IME evidence. Performance on this small DB is not the 10k/100k acceptance.',
          'root': str(root), 'workId': work_id, 'taggedMediaId': media_id, 'downloadReceipt': receipt,
          'checks': checks, 'toolsActuallyUsed': tools,
          'evidence': [{'file': str(root / file), 'sha256': digest(root / file)} for file in evidence_files]}
(root / 'native-v17-result.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps({'passedChecks': len(checks), 'evidence': str(root / 'native-v17-result.json')}, ensure_ascii=False))
