"""Check the running app's HTML and local script and stylesheet responses."""
import sys
from html.parser import HTMLParser
from urllib.parse import urljoin, urlsplit
import requests

class Page(HTMLParser):
    def __init__(self):
        super().__init__()
        self.paths = []
        self.base = ""

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "base":
            self.base = attrs.get("href", "")
        if tag == "script" and attrs.get("src"):
            self.paths.append(attrs["src"])
        if tag == "link" and attrs.get("rel") == "stylesheet":
            self.paths.append(attrs["href"])

def check(app, port):
    session = requests.Session()
    origin = "http://127.0.0.1:" + str(port)
    url = origin + ("/web/index.html" if app == "jellyfin" else "/")
    response = session.get(url, timeout=60)
    response.raise_for_status()
    page = Page()
    page.feed(response.text)
    base = urljoin(response.url, page.base)
    count = 0
    for path in page.paths:
        link = urljoin(base, path)
        if urlsplit(link).netloc != urlsplit(origin).netloc:
            continue
        resource = session.get(link, timeout=60)
        if not resource.ok or not resource.content or "text/html" in resource.headers.get("Content-Type",""):
            raise RuntimeError(f"{app} {link} returned {resource.status_code} {resource.headers.get('Content-Type')}")
        count += 1
    if not count:
        raise RuntimeError(f"{app} no local scripts or styles on {response.url}")
    print(app, port, "HTML and", count, "linked assets passed", flush=True)

def split():
    for endpoint in ("/System/Info/Public", "/health"):
        r = requests.get("http://127.0.0.1:8096" + endpoint, timeout=20)
        assert r.status_code == 200, (endpoint,r.status_code)
    for path in ("/Startup/Configuration", "/media-settings", "/media-settings.js", "/scim/v2/Users"):
        r = requests.get("http://127.0.0.1:8096" + path, timeout=20, allow_redirects=False)
        assert r.status_code == 404, (path,r.status_code)
    r = requests.get("http://127.0.0.1:8097/Startup/Configuration", timeout=20)
    assert r.status_code == 200, r.status_code
    print("Jellyfin split listener checks passed")

if __name__ == "__main__":
    check(sys.argv[1], sys.argv[2])
    if sys.argv[1] == "jellyfin":
        check("jellyfin",8096)
        split()
