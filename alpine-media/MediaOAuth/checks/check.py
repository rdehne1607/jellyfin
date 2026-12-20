"""Run with Python 3, requests, OpenSSL and the .NET 10 SDK. Uses loopback only."""
import importlib.util
import json
import os
import ssl
import subprocess
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

import requests

here = Path(__file__).resolve().parent
root = here.parents[1]
cases = {
    "valid": {}, "inactive": {"active": False}, "expired": {"exp": 1}, "future": {"nbf": 9999999999},
    "wrong-client": {"client_id": "other"}, "wrong-issuer": {"iss": "other"},
    "wrong-scope": {"scope": "api.write.more"}, "wrong-resource": {"aud": "https://other.example"},
    "user": {"grant_type": "authorization_code"}, "missing": {"aud": None}, "malformed": {"exp": "bad"},
}


class Provider(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, data):
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(data).encode())

    def do_GET(self):
        assert self.path == "/userinfo" and self.headers["Authorization"] == "Bearer login-token"
        self.reply({"sub": "person"})

    def do_POST(self):
        form = parse_qs(self.rfile.read(int(self.headers["Content-Length"])).decode())
        if self.path == "/token":
            assert self.headers["Authorization"] == "Basic Y2xpZW50OnNlY3JldA=="
            if form["grant_type"] == ["authorization_code"]:
                assert form["code"] == ["login-code"] and form["code_verifier"]
                token = "login-token"
            else:
                assert form["grant_type"] == ["client_credentials"]
                if form["scope"] == ["introspection"]:
                    token = "inspector"
                else:
                    assert form["resource"] == ["https://media.example"] and form["scope"] == ["api.write"]
                    token = "target-token"
            self.reply(dict(access_token=token, token_type="Bearer", expires_in=120))
        else:
            assert self.path == "/introspect" and self.headers["Authorization"] == "Bearer inspector"
            data = dict(active=True, exp=int(time.time()) + 90, iss=issuer, aud=["https://media.example"],
                        client_id="caller", scope="api.read api.write", grant_type="client_credentials")
            self.reply(data | cases[form["token"][0]])


def module(path):
    spec = importlib.util.spec_from_file_location("media_oauth", root / path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


with tempfile.TemporaryDirectory() as temp:
    cert, key = temp + "/cert.pem", temp + "/key.pem"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1",
                    "-keyout", key, "-out", cert], check=True, stderr=subprocess.DEVNULL)
    server = ThreadingHTTPServer(("127.0.0.1", 0), Provider)
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(cert, key)
    server.socket = ctx.wrap_socket(server.socket, server_side=True)
    issuer = "https://127.0.0.1:" + str(server.server_port)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    os.environ.update(SSL_CERT_FILE=cert, REQUESTS_CA_BUNDLE=cert, NO_PROXY="127.0.0.1,localhost")
    settings = dict(ISSUER=issuer, RESOURCE="https://media.example", SCOPE="api.write",
                    ALLOWED_CLIENTS="caller", CLIENT_ID="client", CLIENT_SECRET="secret",
                    TOKEN_URL=issuer + "/token", INTROSPECTION_URL=issuer + "/introspect",
                    TARGETS='{"https://media.example":"api.write"}', LOGIN_ID="client", LOGIN_SECRET="secret",
                    AUTHORIZE_URL=issuer + "/authorize", USERINFO_URL=issuer + "/userinfo", SUBJECT="person")
    os.environ.update({"MEDIA_OAUTH_" + k: v for k, v in settings.items()})
    subprocess.run(["dotnet", "run", "--project", str(here), "--no-restore"], check=True)
    sab = module("sabnzbd/sabnzbd/media_oauth.py")
    baz = module("Bazarr/bazarr/app/media_oauth.py")
    for app in (sab, baz):
        for case in cases:
            assert app.authorized("Bearer " + case) == (case == "valid"), case
        assert not app.authorized("Basic valid")
    assert sab.login_allowed("login-code", "v" * 48)
    os.environ["MEDIA_OAUTH_SUBJECT"] = "unbound"
    assert not sab.login_allowed("login-code", "v" * 48)
    os.environ["MEDIA_OAUTH_SUBJECT"] = "person"
    assert parse_qs(urlsplit(sab.login_url("state", "v" * 48)).query)["code_challenge_method"] == ["S256"]
    url, options = baz.arr_request(lambda url, **kw: (url, kw), "https://media.example/api?x=1&apikey=oauth")
    assert url == "https://media.example/api?x=1" and options["verify"] and not options["allow_redirects"]
    assert options["headers"]["Authorization"] == "Bearer target-token"
    try:
        baz.target_token("https://media.example.evil/")
        raise AssertionError("Unexpected target")
    except requests.RequestException:
        pass
    print("SABnzbd and Bazarr token checks, user binding, PKCE and request routing passed")
    if os.getenv("QT_OAUTH_CHECK"):
        subprocess.run([os.environ["QT_OAUTH_CHECK"], *cases], check=True)
    server.shutdown()
