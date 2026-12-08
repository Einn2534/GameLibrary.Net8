"""Collect message text without changing Core or translating SQL."""
import json
import re
from pathlib import Path

workspace = Path(__file__).resolve().parent.parent
raw = json.loads((workspace / 'artifacts/localization/core-strings.json').read_text(encoding='utf-8-sig'))
native = json.loads((workspace / 'src/Library.Windows/NativeEnglish.json').read_text(encoding='utf-8-sig'))
keys = set()
for entry in raw:
    key = entry['key']
    candidates = re.findall(r"'([^']*)'", key) if key.startswith(('UPDATE ', 'WITH Pairs')) else [key]
    for candidate in candidates:
        if candidate not in native and re.search(r'[\u3040-\u30ff\u3400-\u9fff]', candidate):
            keys.add(candidate)
output = workspace / 'artifacts/localization/core-diagnostics.json'
output.write_text(json.dumps([{'key': key, 'english': ''} for key in sorted(keys)], ensure_ascii=False, indent=2), encoding='utf-8')
print('{} diagnostic messages; Core unchanged.'.format(len(keys)))
