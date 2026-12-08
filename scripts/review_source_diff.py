"""Save a checked diff against a preserved reviewer source snapshot (no Git required)."""
import difflib
import hashlib
import json
import sys
from datetime import datetime, timezone
from pathlib import Path

workspace = Path(__file__).resolve().parent.parent
if len(sys.argv) != 3:
    raise SystemExit('Usage: review_source_diff.py preserved_snapshot new_owned_evidence_folder')
def within(path, root):
    try:
        path.relative_to(root)
        return True
    except ValueError:
        return False

baseline = Path(sys.argv[1]).resolve()
output = Path(sys.argv[2]).resolve()
assert within(output, Path('D:/GameLibraryNext-test-evidence').resolve()), 'Owned evidence folder required'
assert not output.exists(), 'Keep previous reviews intact'
output.mkdir(parents=True)
records = json.loads((baseline / 'source-hashes.json').read_text(encoding='utf-8-sig'))['records']
digest = lambda data: hashlib.sha256(data).hexdigest().upper()
old = {}
for record in records:
    path = Path(record['source'])
    if not within(path, workspace):
        continue
    copy = baseline / record['copy']
    data = copy.read_bytes()
    assert digest(data) == record['sha256'] and len(data) == record['bytes'], 'Baseline changed: ' + str(copy)
    old[path.relative_to(workspace).as_posix()] = data
current = set(old)
current.update(name for name in ['README.md', 'execution-notes.md', 'global.json', 'Directory.Build.props'] if (workspace / name).exists())
for folder in ['src/Library.Core', 'src/Library.Windows', 'tools/Acceptance', 'scripts', 'docs']:
    for path in (workspace / folder).rglob('*'):
        if path.is_file() and path.suffix in {'.cs', '.csproj', '.json', '.py', '.ps1', '.md'} and not {'bin', 'obj'} & set(path.parts):
            current.add(path.relative_to(workspace).as_posix())
changes = []
patch = []
for name in sorted(current):
    path = workspace / name
    before = old.get(name)
    after = path.read_bytes() if path.exists() else None
    if before == after:
        continue
    changes.append({'path': name, 'kind': 'added-or-not-in-baseline' if before is None else 'removed' if after is None else 'changed',
                    'beforeSha256': digest(before) if before is not None else None,
                    'afterSha256': digest(after) if after is not None else None})
    try:
        patch.extend(difflib.unified_diff((before or b'').decode('utf-8-sig').splitlines(keepends=True),
                                       (after or b'').decode('utf-8-sig').splitlines(keepends=True),
                                       fromfile='baseline/' + name, tofile='current/' + name))
    except UnicodeDecodeError:
        patch.append('Binary or non-UTF8 file: ' + name + '\n')
(output / 'changes.patch').write_text(''.join(patch), encoding='utf-8')
(output / 'changes.json').write_text(json.dumps({'createdUtc': datetime.now(timezone.utc).isoformat(),
    'baseline': str(baseline), 'workspace': str(workspace), 'changes': changes,
    'scope': 'Checked preserved source baseline. Added-or-not-in-baseline does not prove a file was newly created; it may have been outside the reviewer snapshot.'}, ensure_ascii=False, indent=2), encoding='utf-8')
print(str(output))
print(str(len(changes)) + ' changed or previously unsnapshotted files')
