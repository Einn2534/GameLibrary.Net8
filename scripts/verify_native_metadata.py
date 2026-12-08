import hashlib, json, pathlib

root = pathlib.Path('artifacts/native-v8-interactive-20261004-025940').resolve()
before = json.loads((root / 'native-v13-metadata-db.json').read_text(encoding='utf-8'))
after = json.loads((root / 'native-v14-metadata-restart-db.json').read_text(encoding='utf-8'))
original = json.loads((root / 'restart-v13-db.json').read_text(encoding='utf-8'))
stable = ['Artifact', 'ArchiveMember', 'MediaItem', 'MediaSource', 'WorkArtifact', 'TagOverride', 'MediaAsset']
for table in stable:
    assert original[table] == before[table] == after[table], table
for table in ['WorkMetadata', 'SourceRecord', 'ExternalIdentity', 'WorkFieldManual']:
    assert before[table] == after[table], table
assert after['integrity_check'] == 'ok' and not after['foreign_key_check']
work = after['Work'][0]
assert work['id'] == original['Work'][0]['id']
assert work['title'] == '\u691c\u8a3c\u7528\u52d5\u753b\u96c6'
assert work['kind'] == 'video' and len(after['MediaItem']) == 10
info = after['WorkMetadata'][0]
source = after['SourceRecord'][0]
assert info['workId'] == source['workId'] == work['id'] and info['sourceId'] == source['id']
assert info['error'] is None and source['error'] is None
assert info['storeUrl'] == 'https://store.steampowered.com/app/620/'
image = root / info['thumbnailPath']
assert hashlib.sha256(image.read_bytes()).hexdigest().upper() == info['thumbnailHash']
document = json.loads(source['raw'])
assert document['Title'] == 'Portal 2' and document['ExternalId'] == '620'
assert json.loads(document['Raw'])['620']['data']['steam_appid'] == 620
assert all(job['state'] == 'complete' for job in after['Job'])
result = dict(passed=True, workId=work['id'], mediaIds=[m['id'] for m in after['MediaItem']],
              sourceId=source['id'], thumbnailHash=info['thumbnailHash'], retainedTables=stable,
              evidence=['native-v13-metadata-saved.png', 'native-v13-metadata-db.json',
                        'native-v14-metadata-restart.png', 'native-v14-metadata-restart-db.json',
                        'restart-v14-binary-hashes.json'],
              scope='Real native UI manual title save, real Steam metadata/image fetch, normal shutdown, '
                    'v14 restart and cached display without acquisition. Synthetic video fixture deliberately '
                    'associated with this source for testing; no game-content identity claim. '
                    'Network-disconnected environment is not tested. v14 precedes nullable-source backup fix.')
(root / 'native-metadata-result.json').write_text(json.dumps(result, indent=2), encoding='utf-8')
print(json.dumps(result))
