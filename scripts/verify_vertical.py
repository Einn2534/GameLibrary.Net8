import json, os, hashlib, sys

before, after, played = [json.load(open(p, encoding='utf-8')) for p in sys.argv[1:4]]
tables = ['Work','Artifact','ArchiveMember','MediaItem','MediaSource','Tag','TagOverride','WorkArtifact']
for table in tables:
    assert before[table] == after[table], 'Reimport changed '+table
assert len(played['Work']) == 1 and len(played['MediaItem']) == 10
assert played['TagOverride'] == before['TagOverride']
for table in ['Work','MediaItem','MediaSource']:
    assert before[table] == played[table], 'Playback changed identity '+table
assert len(played['TagOverride']) == 1 and played['TagOverride'][0]['targetType'] == 'media'
assert played['TagOverride'][0]['targetId'] == played['MediaItem'][0]['id']
proofs = []
for materialization in played['Materialization']:
    assert materialization['state'] == 'complete'
    for proof in json.loads(materialization['manifest']):
        path = os.path.join(materialization['root'], proof['Path'])
        actual = hashlib.sha256(open(path, 'rb').read()).hexdigest().upper()
        assert os.path.getsize(path) == proof['Bytes'] and actual == proof['Sha256'].upper(), path
        proofs.append({'path': path, 'sha256': actual})
assert len(proofs) == 11
assert played['foreign_key_check'] == [] and played['integrity_check'] == 'ok'
for location in played['FileLocation']:
    assert os.path.isfile(location['path']), 'Source lost'
print(json.dumps({'result':'passed','workId':played['Work'][0]['id'],'taggedMediaId':played['MediaItem'][0]['id'],'verifiedFiles':proofs}, ensure_ascii=False, indent=2))
