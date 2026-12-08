"""Correlate completed acceptance runs with one immutable distribution candidate."""
import hashlib
import json
import sys
from datetime import datetime, timezone
from pathlib import Path


def digest(path):
    value = hashlib.sha256()
    with path.open('rb') as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b''):
            value.update(chunk)
    return value.hexdigest().upper()


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


if len(sys.argv) < 3:
    raise SystemExit('Usage: summarize_packaged_evidence.py candidate_folder completed_run_folder [...]')
candidate = Path(sys.argv[1]).resolve()
package = read(candidate / 'package.json')
app = Path(package['directory'])
manifest_path = app / 'release-manifest.json'
manifest = read(manifest_path)
assert digest(manifest_path) == package['manifestSha256'], 'Manifest changed'
assert digest(Path(package['zip'])) == package['zipSha256'], 'ZIP changed'
expected = next(item['sha256'] for item in manifest['files'] if item['path'] == 'Library.Core.dll')
assert digest(app / 'Library.Core.dll') == expected, 'Packaged Core changed'
suites = []
seen = set()
expected_counts = {'organization': 10, 'safety': 10, 'archives': 16, 'recovery': 20,
                   'saves': 18, 'storage': 27, 'completion': 17, 'downloads': 14,
                   'pipeline': 6, 'browse': 10, 'releases': 14, 'metadata': 13,
                   'media': 12, 'environment': 2, 'routing': 20}
for argument in sys.argv[2:]:
    run = Path(argument).resolve()
    proof = read(run / 'binary-proof.json')
    assert proof.get('packagedCoreSha256', proof.get('coreSha256')) == expected, 'Evidence uses different Core'
    assert proof.get('runnerCoreSha256', expected) == expected, 'Recorded runner uses different Core'
    runner_hash = digest(run / 'runner' / 'Library.Core.dll')
    assert runner_hash == expected, 'Evidence runner changed'
    reports = sorted((run / 'artifacts').glob('*/*/results.json'))
    assert reports, 'Completed results missing: ' + str(run)
    for report in reports:
        suite = report.parent.parent.name
        assert suite not in seen, 'Multiple runs of one suite need explicit selection: ' + suite
        seen.add(suite)
        document = read(report)
        cases = document if isinstance(document, list) else document['results']
        assert len(cases) == expected_counts[suite], 'Incomplete suite or expected-count update required: ' + suite
        assert cases and all(isinstance(case.get('passed'), bool) for case in cases), 'Missing outcome'
        suites.append({
            'suite': suite,
            'report': str(report),
            'binaryProof': str(run / 'binary-proof.json'),
            'runnerCurrentSha256': runner_hash,
            'scope': document.get('scope') if isinstance(document, dict) else proof['scope'],
            'total': len(cases),
            'passed': sum(case['passed'] for case in cases),
            'failed': sum(not case['passed'] for case in cases),
            'cases': [{'id': case.get('name', case.get('id')), 'passed': case['passed']} for case in cases],
        })
summary = {
    'createdUtc': datetime.now(timezone.utc).isoformat(),
    'candidate': str(candidate),
    'coreSha256': expected,
    'zipSha256': package['zipSha256'],
    'manifestSha256': package['manifestSha256'],
    'total': sum(suite['total'] for suite in suites),
    'passed': sum(suite['passed'] for suite in suites),
    'failed': sum(suite['failed'] for suite in suites),
    'suites': suites,
    'scope': 'Exact packaged Core on the development Windows host. Real tools, files, SQLite and declared services; synthetic parser/cached receipt cases retain their limited scope.',
    'completion': 'Incomplete: physical IME/current host operations, current package performance/installer regression, actual article primary/mirror completion, separate Windows without SDK and final independent review remain required.',
}
target = candidate / 'core-acceptance-summary.json'
target.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding='utf-8')
print(str(target))
print(f"{summary['passed']}/{summary['total']} PASS; {summary['failed']} FAIL")
if summary['failed']:
    raise SystemExit(1)
