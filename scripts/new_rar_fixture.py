"""Create a deterministic RAR5 method-0 test archive, independently read by 7-Zip.

Format reference: https://www.rarlab.com/technote.htm (accessed 2026-10-04).
Only copied/generated benign fixtures are used; this is not a production archiver.
"""
import hashlib
import json
from pathlib import Path
import struct
import zlib

workspace = Path(__file__).resolve().parent.parent
source = workspace / 'artifacts/fixtures/ten-videos'
output = workspace / 'artifacts/fixtures/ten-videos.rar'


def vint(value):
    result = bytearray()
    while value > 127:
        result.append((value & 127) | 128)
        value >>= 7
    result.append(value)
    return bytes(result)


def block(kind, flags, fields, data=b''):
    body = vint(kind) + vint(flags)
    if flags & 2:
        body += vint(len(data))
    body += fields
    header = vint(len(body)) + body
    return struct.pack('<I', zlib.crc32(header)) + header + data


files = sorted(p for p in source.iterdir() if p.is_file())
assert len([p for p in files if p.suffix == '.mp4']) == 10
archive = b'Rar!\x1a\x07\x01\x00' + block(1, 0, vint(0))
members = []
for file in files:
    data = file.read_bytes()
    name = file.name.encode('utf-8')
    fields = vint(4) + vint(len(data)) + vint(0x20) + struct.pack('<I', zlib.crc32(data)) + vint(0) + vint(0) + vint(len(name)) + name
    archive += block(2, 2, fields, data)
    members.append({'path': file.name, 'bytes': len(data), 'sha256': hashlib.sha256(data).hexdigest().upper()})
archive += block(5, 0, vint(0))
if output.exists():
    assert output.read_bytes() == archive, 'Existing fixture differs; retained without overwrite.'
else:
    with output.open('xb') as stream:
        stream.write(archive)
proof = {'source': 'Self-generated ten benign MP4 test patterns and subtitle; see scripts/New-Fixtures.ps1.', 'formatReference': 'https://www.rarlab.com/technote.htm', 'format': 'RAR5 method 0 (stored), with header/data CRC32', 'archive': str(output), 'bytes': len(archive), 'sha256': hashlib.sha256(archive).hexdigest().upper(), 'members': members, 'limitations': 'No RAR compression/encryption creation. App tests use real 7-Zip validation/extraction. Compressed/encrypted RAR require separate fixtures.'}
(output.parent / 'ten-videos-rar.provenance.json').write_text(json.dumps(proof, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps({key: proof[key] for key in ('archive', 'bytes', 'sha256', 'format')}))
