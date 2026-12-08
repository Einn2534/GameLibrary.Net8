"""Tie completed, nonactivating real WPF runs to an immutable distribution."""
import hashlib
import json
import sys
from datetime import datetime, timezone
from pathlib import Path


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def digest(path):
    value = hashlib.sha256()
    with path.open('rb') as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b''):
            value.update(chunk)
    return value.hexdigest().upper()


def evidence(path):
    return {'path': str(path), 'sha256': digest(path)}


if len(sys.argv) not in (8, 10):
    raise SystemExit('Usage: summarize_native_evidence.py candidate guard_run ja_run en_run tools_zip_run partial_zip_run junction_zip_run [ja_workflows en_workflows]')
candidate, guard, japanese, english, ready, partial, junction = [Path(value).resolve() for value in sys.argv[1:8]]
package = read(candidate / 'package.json')
app = Path(package['directory'])
manifest_path = app / 'release-manifest.json'
assert digest(manifest_path) == package['manifestSha256'], 'Manifest changed'
assert digest(Path(package['zip'])) == package['zipSha256'], 'ZIP changed'
manifest = read(manifest_path)
names = ['GameLibrary.Windows.exe', 'GameLibrary.Windows.dll', 'Library.Core.dll']
expected = {name: next(item['sha256'] for item in manifest['files'] if item['path'] == name) for name in names}
for name, value in expected.items():
    assert digest(app / name) == value, 'Packaged binary changed: ' + name


def binaries(records):
    by_name = {Path(item['Path']).name: item for item in records}
    for name, value in expected.items():
        item = by_name[name]
        assert item['Hash'] == value and digest(Path(item['Path'])) == value, 'Host evidence binary mismatch: ' + name


def controls(document):
    results = document['results']
    assert len(results) == 16 and all(item['passed'] is True for item in results), 'Incomplete controls run'
    return [{'scenario': item['scenario'], 'passed': item['passed']} for item in results]


guard_path = guard / 'result.json'
guard_result = read(guard_path)
binaries(guard_result['binaries'])
assert guard_result['passed'] is True and len(guard_result['results']) == 9
assert all(item['passed'] is True and item['exitCode'] == 1 for item in guard_result['results'])
host_reports = []
for language, root in [('ja', japanese), ('en', english)]:
    proof_path, process_path = root / 'binary-hashes.json', root / 'process.json'
    binaries(read(proof_path))
    process = read(process_path)
    assert process['exitCode'] == 0 and process['withoutActivation'] is True
    mode_path = root / 'nonactivating-verification.json'
    mode = read(mode_path)
    assert mode['showActivated'] is False and mode['showInTaskbar'] is False and mode['windowState'] == 'Minimized'
    report_path = root / 'native-draft-verification.json'
    host_reports.append({'language': language, 'reports': [evidence(report_path), evidence(proof_path), evidence(process_path), evidence(mode_path)],
                         'controls': controls(read(report_path)), 'scope': mode['scope']})
locale_path = english / 'native-localization-verification.json'
locale = read(locale_path)
assert locale['passed'] is True and locale['languageLoadedFromDb'] == 'en' and locale['controlledSaveTests'] == 16
assert locale['catalogEntries'] == 453 and locale['diagnosticEntries'] == 362
assert locale['diagnosticArgumentsAndPathsPreserved'] is True and locale['realMissingWorkErrorEnglish'] is True
assert locale['savedLanguages'] == ['ja', 'en'] and len(locale['observations']) == 8

zip_reports = []
for mode, root in [('verified-producer-copy', ready), ('partial-saved-settings', partial), ('junction-saved-settings', junction)]:
    path = root / 'result.json'
    result = read(path)
    assert result['passed'] is True and result['exitCode'] == 0 and result['withoutActivation'] is True
    assert result['packageSha256'] == package['zipSha256'] and result['checkedFiles'] == len(manifest['files'])
    assert result['environment']['PATH'] == '' and result['environment']['DOTNET_MULTILEVEL_LOOKUP'] == '0'
    unpacked = Path(result['appRoot'])
    assert digest(unpacked / 'release-manifest.json') == package['manifestSha256']
    for item in manifest['files']:
        file = unpacked / item['path']
        assert file.stat().st_size == item['bytes'] and digest(file) == item['sha256'], 'Extracted package changed: ' + str(file)
    settings = result['settings']
    assert settings['AutoOrganize'] is False and settings['AutoDeleteOld'] is False
    if mode == 'verified-producer-copy':
        assert result['verifiedProducerToolsCopied'] is True and settings['Ffmpeg'] and settings['Ffprobe']
    else:
        assert result['savedManagedVideoSettingsRechecked'] is True and settings['Ffmpeg'] == '' and settings['Ffprobe'] == ''
        assert result['partialVideoToolsIgnored'] is (mode == 'partial-saved-settings')
        assert result['junctionVideoToolsIgnored'] is (mode == 'junction-saved-settings')
    database_path = root / 'database.json'
    database = read(database_path)
    assert database['integrity_check'] == 'ok' and database['foreign_key_check'] == []
    zip_reports.append({'mode': mode, 'reports': [evidence(path), evidence(database_path)], 'checkedFiles': result['checkedFiles'],
                        'controls': controls(result['controlled']), 'scope': result['scope']})

workflow_reports = []
for language, argument in zip(['ja', 'en'], sys.argv[8:]):
    root = Path(argument).resolve()
    proof_path, process_path = root / 'binary-hashes.json', root / 'process.json'
    binaries(read(proof_path))
    process = read(process_path)
    assert process['exitCode'] == 0 and process['withoutActivation'] is True
    report_path = root / 'native-workflow-verification.json'
    result = read(report_path)
    assert result['passed'] is True and result['inProgress'] is False and result['language'] == language
    assert len(result['results']) == 11 and all(item['passed'] is True for item in result['results'])
    original = next(item['evidence'] for item in result['results'] if item['scenario'] == 'all-original-owned-inputs-unchanged-and-db-integrity')
    for item in original['files']:
        file = Path(original['input']) / item['Path']
        assert file.stat().st_size == item['Bytes'] and digest(file) == item['Sha256'], 'Workflow original input changed'
    workflow_reports.append({'language': language, 'reports': [evidence(report_path), evidence(proof_path), evidence(process_path)],
                             'conditions': 11, 'scope': result['scope']})

summary = {'createdUtc': datetime.now(timezone.utc).isoformat(), 'passed': True, 'candidate': str(candidate),
           'zipSha256': package['zipSha256'], 'manifestSha256': package['manifestSha256'], 'binarySha256': expected,
           'guard': {'report': evidence(guard_path), 'conditions': 9, 'scope': guard_result['scope']},
           'hostReports': host_reports, 'localization': {'report': evidence(locale_path), 'catalogEntries': 453, 'diagnosticEntries': 362, 'screens': 8},
           'zipReports': zip_reports, 'workflowReports': workflow_reports,
           'scope': 'Exact self-contained binaries and ZIP on the development Windows host. Real minimized WPF controls, handlers and SQLite persistence; guard and incomplete-tool rejection. No physical IME/input, foreground focus/layout, performance, fresh producer HTTP acquisition or separate SDK-free Windows proof.'}
output = candidate / 'native-controlled-summary.json'
assert not output.exists(), 'Keep previous summaries intact'
output.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding='utf-8')
print(str(output))
print('Guard 9; ja/en controls 16 each; ZIP modes 3, controls 16 each; localization 453/362/8: PASS')
