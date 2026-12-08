"""Read gateway HTML only; record routing markup without following or executing it."""
from datetime import datetime, timezone
from html import unescape
from html.parser import HTMLParser
import hashlib
import json
from pathlib import Path
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

source, output = (Path(value).resolve() for value in sys.argv[1:3])
boundary = Path('D:/GameLibraryNext-test-evidence').resolve()
assert boundary in source.parents and boundary in output.parents and not output.exists()
proof = json.loads(source.read_text(encoding='utf-8-sig'))

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None

class RoutingMarkup(HTMLParser):
    def __init__(self):
        super().__init__()
        self.links, self.forms, self.refresh, self.title, self.in_title = [], [], [], '', False
    def handle_starttag(self, tag, attributes):
        attrs = dict(attributes)
        if tag == 'a' and attrs.get('href'):
            target = urllib.parse.urlparse(attrs['href'])
            if attrs.get('id') == 'downloadButton' or target.hostname in ('drive.google.com', 'workupload.com', 'www.workupload.com'):
                self.links.append({key: value for key, value in attrs.items() if key in ('href', 'id', 'class', 'target')})
        if tag == 'form':
            self.forms.append({key: value for key, value in attrs.items() if key in ('action', 'method', 'id')})
        if tag == 'meta' and attrs.get('http-equiv', '').lower() == 'refresh':
            self.refresh.append(attrs.get('content', ''))
        if tag == 'title':
            self.in_title = True
    def handle_endtag(self, tag):
        if tag == 'title':
            self.in_title = False
    def handle_data(self, data):
        if self.in_title:
            self.title += data

opener = urllib.request.build_opener(NoRedirect())
observations = []
output.mkdir(parents=True)
for item in proof['observations']:
    url = item['requestUrl']
    uri = urllib.parse.urlparse(url)
    assert uri.scheme == 'https' and uri.hostname == 'kimochi.info' and uri.path.startswith('/download/')
    observed = {'channel': item['channel'], 'requestUrl': url, 'atUtc': datetime.now(timezone.utc).isoformat(), 'redirectFollowed': False}
    try:
        request = urllib.request.Request(url, headers={'User-Agent': 'GameLibraryNext/0.1', 'Accept-Encoding': 'identity'})
        try:
            response = opener.open(request, timeout=30)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            observed.update(status=response.code, headers=dict(response.headers))
            if response.code != 200 or 'text/html' not in response.headers.get('Content-Type', ''):
                observed['bodyBytesRead'] = 0
            else:
                body = response.read(1024 * 1024 + 1)
                assert len(body) <= 1024 * 1024, 'Gateway HTML size limit'
                text = body.decode('utf-8', errors='strict')
                markup = RoutingMarkup()
                markup.feed(text)
                observed.update(bodyBytesRead=len(body), bodySha256=hashlib.sha256(body).hexdigest().upper(),
                                title=markup.title[:120], routingLinks=markup.links, forms=markup.forms, refresh=markup.refresh,
                                challengeMarkup=bool(re.search(r'cf-chl-|g-recaptcha|h-captcha|cf-turnstile|age.verification', text, re.I)))
                (output / (item['channel'] + '.html')).write_bytes(body)
    except Exception as error:
        observed.update(errorType=type(error).__name__, error=str(error))
    observations.append(observed)
result = {'scope': 'Anonymous public gateway HTML only, bounded to 1 MiB. No script execution, resources/images, forms, redirects or asset bodies. Routing diagnosis only, not acceptance.',
          'sourceHeaderProof': str(source), 'entryId': proof['entryId'], 'observations': observations}
(output / 'result.json').write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding='utf-8')
print(json.dumps([{key: value for key, value in item.items() if key in ('channel', 'status', 'bodyBytesRead', 'title', 'routingLinks', 'forms', 'refresh', 'challengeMarkup', 'errorType')} for item in observations], ensure_ascii=False))
