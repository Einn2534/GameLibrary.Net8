"""Inspect headers of the public download buttons; never follow redirects or read asset data."""
from datetime import datetime, timezone
from html.parser import HTMLParser
import json
from pathlib import Path
import sys
import urllib.error
import urllib.parse
import urllib.request

pages, output = (Path(value).resolve() for value in sys.argv[1:3])
boundary = Path('D:/GameLibraryNext-test-evidence').resolve()
assert boundary in pages.parents and boundary in output.parents and not output.exists()

class Buttons(HTMLParser):
    def __init__(self):
        super().__init__()
        self.targets = []
    def handle_starttag(self, tag, attributes):
        attrs = dict(attributes)
        if tag == 'a' and attrs.get('id') in ('downloadBtn', 'downloadButton') and attrs.get('href'):
            self.targets.append(attrs['href'])

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None

opener = urllib.request.build_opener(NoRedirect())
observations = []
for channel in ('primary', 'mirror'):
    parser = Buttons()
    parser.feed((pages / (channel + '.html')).read_text(encoding='utf-8'))
    assert len(parser.targets) == 1
    target = parser.targets[0]
    uri = urllib.parse.urlparse(target)
    assert uri.scheme == 'https' and uri.hostname == 'kimochi.info' and uri.path == '/download/file/'
    observed = {'channel': channel, 'atUtc': datetime.now(timezone.utc).isoformat(), 'requestUrl': target,
                'bodyBytesRead': 0, 'redirectFollowed': False}
    try:
        request = urllib.request.Request(target, headers={'User-Agent': 'GameLibraryNext/0.1', 'Accept-Encoding': 'identity'})
        try:
            response = opener.open(request, timeout=30)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            observed.update(status=response.code, headers=dict(response.headers), location=response.headers.get('Location'))
    except Exception as error:
        observed.update(errorType=type(error).__name__, error=str(error))
    observations.append(observed)
output.write_text(json.dumps({'scope': 'Public routing anchor from recorded gateway HTML, anonymous GET headers only. No JS, forms, redirects or asset body. Not full pipeline acceptance.',
                              'pageEvidence': str(pages), 'observations': observations}, indent=2), encoding='utf-8')
print(json.dumps([{'channel': item['channel'], 'status': item.get('status'), 'locationPresent': bool(item.get('location')), 'errorType': item.get('errorType')} for item in observations]))
