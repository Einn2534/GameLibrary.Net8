"""Correlate real article routing/receipt/expansion with the immutable package and separately observed index."""
import hashlib
import json
from pathlib import Path
import sqlite3
import sys


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def digest(path):
    value = hashlib.sha256()
    with path.open('rb') as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b''):
            value.update(chunk)
    return value.hexdigest().upper()


candidate, index_run, article_run = (Path(value).resolve() for value in sys.argv[1:4])
package = read(candidate / 'package.json')
app = Path(package['directory'])
manifest = read(app / 'release-manifest.json')
expected = next(item['sha256'] for item in manifest['files'] if item['path'] == 'Library.Core.dll')
assert digest(app / 'Library.Core.dll') == expected
assert digest(Path(package['zip'])) == package['zipSha256']
assert digest(app / 'release-manifest.json') == package['manifestSha256']
for run in (index_run, article_run):
    proof = read(run / 'binary-proof.json')
    assert proof['packagedCoreSha256'] == proof['runnerCoreSha256'] == expected
    assert digest(run / 'runner/Library.Core.dll') == expected

reports = list((article_run / 'artifacts/article-gateway').glob('run-*/results.json'))
assert len(reports) == 1
report = reports[0]
document = read(report)
assert document['final'] is True and document['completeDownload'] is True
assert document['articleDownloadSucceeded'] is True and document['coreSha256'] == expected
assert document['integrity'] == 'ok' and document['foreignKeys'] == []
stages = {item['Stage']: item for item in document['stages']}
assert stages[2]['State'] == stages[3]['State'] == stages[5]['State'] == stages[6]['State'] == stages[7]['State'] == 'complete'
assert stages[4]['State'] == 'failed' and '404' in stages[4]['Error']
entry = document['entryRow']
assert entry['PrimaryManual'] is True and entry['MirrorManual'] is True
completed = next(item for item in document['transfers'] if item['Id'] == entry['MirrorTransfer'])
assert completed['State'] == 'complete' and completed['Phase'] == 'committed'
received = Path(completed['OutputPath'])
assert received.stat().st_size == completed['ReceivedBytes'] == completed['TotalBytes']
assert digest(received) == completed['Sha256'] == completed['PrefixHash']

registration = next(item for item in document['observations'] if 'registered' in item)
first, again = registration['registered'], registration['restarted']
assert first['State'] == again['State'] == 'complete'
assert (first['WorkId'], first['ArtifactId']) == (again['WorkId'], again['ArtifactId'])
assert registration['assetExecuted'] is False
checked_files, expanded_bytes = 0, 0
for materialization in registration['materializations']:
    base = Path(materialization['root']).resolve()
    for proof in materialization['proofs']:
        file = (base / proof['Path']).resolve()
        assert base in file.parents, 'Unsafe manifest path'
        assert file.stat().st_size == proof['Bytes'] and digest(file) == proof['Sha256']
        checked_files += 1
        expanded_bytes += proof['Bytes']
assert checked_files == 10832 and expanded_bytes == 3387305015

database = report.parent / 'db/library.sqlite'
with sqlite3.connect(database.as_uri() + '?mode=ro&immutable=1', uri=True) as db:
    assert db.execute('PRAGMA integrity_check').fetchone()[0] == 'ok'
    assert db.execute('PRAGMA foreign_key_check').fetchall() == []
    assert db.execute('SELECT sha256,bytes FROM Artifact WHERE id=?', (first['ArtifactId'],)).fetchone() == (completed['Sha256'], completed['ReceivedBytes'])
    assert db.execute('SELECT COUNT(*) FROM WorkArtifact WHERE workId=? AND artifactId=?', (first['WorkId'], first['ArtifactId'])).fetchone()[0] == 1
    assert db.execute('SELECT state,workId,artifactId FROM DownloadReservation WHERE transferId=?', (completed['Id'],)).fetchone() == ('complete', first['WorkId'], first['ArtifactId'])

indexes = list((index_run / 'artifacts/pipeline').glob('run-*/actual-index-cursor-stop-and-period-selection/db/library.sqlite'))
assert len(indexes) == 1
with sqlite3.connect(indexes[0].as_uri() + '?mode=ro&immutable=1', uri=True) as db:
    matches = db.execute('SELECT id,batchId,articleUrl,articleDate FROM DownloadEntry WHERE articleUrl=?', (document['article'],)).fetchall()
    assert len(matches) == 1 and matches[0][3] == '2026-10-03'

summary = {'passed': True, 'candidate': str(candidate), 'coreSha256': expected, 'zipSha256': package['zipSha256'],
           'article': document['article'], 'report': {'path': str(report), 'sha256': digest(report)},
           'articleDatabase': {'path': str(database), 'sha256': digest(database)},
           'separateIndexDatabase': {'path': str(indexes[0]), 'sha256': digest(indexes[0]), 'match': matches[0]},
           'articleEntryId': entry['Id'], 'primaryResult': 'Actual 404 failure retained; this is not article-primary download success.',
           'mirrorReceipt': completed, 'registration': first, 'restart': again, 'checkedExpandedFiles': checked_files,
           'checkedExpandedBytes': expanded_bytes,
           'scope': 'Real source-labelled PC article stages 2-7 with natural primary failure and mirror receipt/register/password expansion/retry. All received and expanded files rehashed against current DB/report. Index 0/1 observed the same article URL/date in a separate actual batch; not a single-batch 0-7 proof. Reservation was created after receipt. No physical host, asset execution, SDK-free separate Windows or performance proof.'}
target = candidate / 'article-service-summary.json'
assert not target.exists(), 'Keep prior evidence intact'
target.write_text(json.dumps(summary, indent=2), encoding='utf-8')
print(str(target))
print('Actual article fallback receipt; 10832 expanded file proofs; same Work/Artifact retry: PASS')
