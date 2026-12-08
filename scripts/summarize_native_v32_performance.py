"""Attach current manifest/binary correspondence to completed v32 performance evidence."""
import hashlib
import json
from pathlib import Path
import sys

workspace = Path(__file__).resolve().parents[1]
package_root = Path(sys.argv[1] if len(sys.argv) > 1 else 'D:/GameLibraryNext-test-evidence/distribution/candidate-20261004-004037-6d0cb637').resolve()
package = json.loads((package_root / 'package.json').read_text(encoding='utf-8-sig'))
app = Path(package['directory'])
manifest = json.loads((app / 'release-manifest.json').read_text(encoding='utf-8-sig'))
manifest_files = {entry['path'].replace('\\', '/'): entry for entry in manifest['files']}
binary_names = ('GameLibrary.Windows.exe', 'GameLibrary.Windows.dll', 'Library.Core.dll')
actual = {name: hashlib.sha256((app / name).read_bytes()).hexdigest().upper() for name in binary_names}
assert all(actual[name] == manifest_files[name]['sha256'] for name in binary_names)
runs = ('native-performance-20261004-004058-263a57f9',
        'native-performance-20261004-004308-33358dfd',
        'native-performance-20261004-004426-e8774fbb')
results = []
for name in runs:
    root = workspace / 'artifacts' / name
    result = json.loads((root / 'result.json').read_text(encoding='utf-8-sig'))
    hashes = json.loads((root / 'binary-hashes.json').read_text(encoding='utf-8-sig'))
    assert result['passed']
    assert all(Path(item['Path']).parent == app and item['Hash'] == actual[Path(item['Path']).name] for item in hashes)
    environment = json.loads((root / 'environment.json').read_text(encoding='utf-8-sig'))
    startup = [item['startup']['startupMilliseconds'] for item in result['results']]
    maximum = max(query['p95'] for item in result['results'] for query in item['queries'])
    active = [sum(query['backgroundActiveRuns'] for query in item['queries']) for item in result['results']]
    if environment['background']:
        assert active == [150, 150, 150]
        assert all(json.loads((root / f'run-{sample}-background.json').read_text(encoding='utf-8-sig'))['cancellationCompleted'] for sample in (1, 2, 3))
    correspondence = {'packageZipSha256': package['zipSha256'], 'manifestSha256': package['manifestSha256'],
                      'binarySha256': actual,
                      'scope': 'Manifest was built before this run. EXE/Core hashes were captured by the runner; Native DLL is matched to that manifest and the actual app after the series. No claim of an extra pre-launch DLL hash capture.'}
    (root / 'manifest-binary-correspondence.json').write_text(json.dumps(correspondence, indent=2), encoding='utf-8')
    results.append({'evidence': str(root / 'result.json'), 'language': result['language'],
                    'background': environment['background'], 'startupMilliseconds': startup,
                    'maximumQueryP95Milliseconds': maximum, 'backgroundActiveRuns': active})
output = package_root / 'native-performance-summary.json'
output.write_text(json.dumps({'passed': True, 'runs': results, 'correspondence': correspondence,
                              'conditions': 'DB on C: local SSD, 10000 Work / 100000 Media, actual WPF, normal user processes, synthetic absent reference files, warm OS/cache permitted; not SDK-free separate Windows.'}, indent=2), encoding='utf-8')
print(json.dumps(results, ensure_ascii=False))
