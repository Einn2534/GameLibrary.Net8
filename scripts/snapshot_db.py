import sqlite3, json, sys, os

root, destination = sys.argv[1:3]
c = sqlite3.connect('file:' + os.path.abspath(os.path.join(root, 'library.sqlite')).replace('\\', '/') + '?mode=ro', uri=True)
c.row_factory = sqlite3.Row
c.execute('BEGIN')
names = [r[0] for r in c.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE '%Search%' AND name NOT LIKE 'sqlite_%' ORDER BY name")]
data = {name: [dict(row) for row in c.execute('SELECT * FROM "' + name + '" ORDER BY rowid')] for name in names}
data['foreign_key_check'] = [list(row) for row in c.execute('PRAGMA foreign_key_check')]
data['integrity_check'] = c.execute('PRAGMA integrity_check').fetchone()[0]
c.rollback()
c.close()
with open(destination, 'w', encoding='utf-8') as f:
    json.dump(data, f, ensure_ascii=False, indent=2)
print(json.dumps({name: len(data[name]) for name in names}, ensure_ascii=False))
