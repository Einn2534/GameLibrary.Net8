"""Bounded anonymous HTML observation of the public destinations actually advertised by the article gateway."""
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import sys
import urllib.error
import urllib.parse
import urllib.request

source, output = (Path(value).resolve() for value in sys.argv[1:3])
boundary = Path('D:/GameLibraryNext-test-evidence').resolve()
assert boundary in source.parents and boundary in output.parents and not output.exists()
output.mkdir(parents=True)

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None

opener = urllib.request.build_opener(NoRedirect())
observations = []
for original in json.loads(source.read_text(encoding='utf-8'))['observations']:
    headers = {key.lower(): value for key, value in original['headers'].items()}
    url = headers['x-download-url']
    uri = urllib.parse.urlparse(url)
    assert uri.scheme == 'https' and uri.hostname in ('drive.google.com', 'workupload.com') and not uri.username
    item = {'channel': original['channel'], 'requestUrl': url, 'atUtc': datetime.now(timezone.utc).isoformat(), 'redirectFollowed': False}
    try:
        try:
            response = opener.open(urllib.request.Request(url, headers={'User-Agent': 'GameLibraryNext/0.1', 'Accept-Encoding': 'identity'}), timeout=30)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            item.update(status=response.code, headers=dict(response.headers))
            content_type = response.headers.get('Content-Type', '')
            if 'html' in content_type or content_type.startswith('text/'):
                body = response.read(1024 * 1024 + 1)
                assert len(body) <= 1024 * 1024, 'Public page exceeds bounded observation size'
                (output / (item['channel'] + '.html')).write_bytes(body)
                item.update(bodyBytesRead=len(body), bodySha256=hashlib.sha256(body).hexdigest().upper())
            else:
                item.update(bodyBytesRead=0, bodySkipped=True)
    except Exception as error:
        item.update(errorType=type(error).__name__, error=str(error))
    observations.append(item)
(output / 'result.json').write_text(json.dumps({'scope': 'Advertised public file pages only; anonymous bounded HTML, no asset bytes, script execution, credentials or form submission. Not download acceptance.', 'sourceHeaderProof': str(source), 'observations': observations}, indent=2), encoding='utf-8')
print(json.dumps([{key: item.get(key) for key in ('channel', 'status', 'bodyBytesRead', 'errorType')} for item in observations]))
