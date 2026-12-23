#!/usr/bin/env bash
# Run a throwaway server and a loopback-only S3 fixture with no host ports or volumes.
set -euo pipefail
image=${1:?Pass the server image}
fixture=$(cat <<'PY'
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
from urllib.parse import urlsplit,parse_qs
from html import escape
class S3(BaseHTTPRequestHandler):
    def do_GET(self):
        url=urlsplit(self.path)
        q=parse_qs(url.query)
        if q.get("list-type")!=["2"]:
            self.send_error(404)
            return
        prefix=q.get("prefix",[""])[0]
        extra=""
        if prefix=="refs/tv/" and q.get("delimiter")==["/"]:
            extra="<CommonPrefixes><Prefix>refs/tv/library/</Prefix></CommonPrefixes>"
        body=('<ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Name>'+escape(url.path.strip("/"))+
              '</Name><Prefix>'+escape(prefix)+'</Prefix><IsTruncated>false</IsTruncated>'+extra+'</ListBucketResult>').encode()
        self.send_response(200)
        self.send_header('Content-Type','application/xml')
        self.send_header('Content-Length',str(len(body)))
        self.end_headers()
        self.wfile.write(body)
ThreadingHTTPServer(("127.0.0.1",9876),S3).serve_forever()
PY
)
mock=$(docker run -d --network none --pull never python:3.13-alpine python -u -c "$fixture")
cleanup() {
    if [[ -n ${server:-} ]]; then docker rm -f "$server" >/dev/null; fi
    docker rm -f "$mock" >/dev/null
}
trap cleanup EXIT
server=$(docker run -d --pull never --network container:"$mock" --tmpfs /config:uid=1000,gid=1000 --tmpfs /cache:uid=1000,gid=1000 \
    -e JELLYFIN_AdminPort=8097 -e MEDIA_LIBRARIES=/config/map.json -e MEDIA_SETTINGS_DIR=/config/native -e MEDIA_PRIMARY_REQUIRED=1 \
    --entrypoint sh "$image" -ec 'while [ ! -f /config/start ]; do sleep 1; done; exec dotnet /jellyfin/jellyfin.dll --nowebclient')
python3 - <<'PY' | docker exec -i "$server" sh -ec 'mkdir -p /config/native/jellyfin; read -r settings; read -r mapping; echo "$settings" >/config/native/jellyfin/settings.json; echo "$mapping" >/config/map.json; touch /config/start'
import json
libraries={k:dict(Bucket='test-'+k,Region='us-east-1',Access='fixture',Secret='fixture',Prefix='refs',Endpoint='http://127.0.0.1:9876',Mode='primary-ro',PathStyle='yes') for k in ('movies','tv')}
print(json.dumps(libraries['movies']))
print(json.dumps(libraries))
PY
trap 'docker logs "$server" 2>&1 | tail -20; docker logs "$mock" 2>&1 | tail -6' ERR
docker exec -i "$mock" python -u - <<'PY'
import json,secrets,time
from urllib.request import Request,urlopen
from urllib.error import HTTPError,URLError
headers={'Content-Type':'application/json','Authorization':'MediaBrowser Client="Test", Device="Test", DeviceId="smoke", Version="1"'}
def call(path, data=None, status=200, method=None, port=8097):
    req=Request(f'http://127.0.0.1:{port}'+path,headers=headers,data=json.dumps(data).encode() if data is not None else None,method=method)
    try:
        with urlopen(req,timeout=15) as r:
            assert r.status==status,(path,r.status,status)
            b=r.read()
            if b: return json.loads(b)
    except HTTPError as e:
        if e.code!=status: raise AssertionError((path,e.code,status)) from e
for i in range(60):
    try:
        call('/Startup/User')
        break
    except (URLError,AssertionError):
        time.sleep(1)
else: raise AssertionError('No startup API')
password=secrets.token_urlsafe(18)
call('/Startup/User',dict(Name='test',Password=password),204)
call('/Startup/Complete',{},204)
token=call('/Users/AuthenticateByName',dict(Username='test',Pw=password))['AccessToken']
headers['Authorization']+=', Token="'+token+'"'
roots=['/libraries/movies/library','/libraries/tv/library']
drives=call('/Environment/Drives')
assert [d['Path'] for d in drives if d['Path'].startswith('/libraries/')]==roots
for root in roots:
    parent=root.rsplit('/',1)[0]
    listing=call('/Environment/DirectoryContents?includeDirectories=true&path='+parent)
    assert [x['Path'] for x in listing]==[root],listing
    call('/Environment/ParentPath?path='+root,status=204)
    call('/Environment/ValidatePath',dict(Path=root),204)
    call('/Environment/ValidatePath',dict(Path=root,IsFile=False),204)
    call('/Environment/ValidatePath',dict(Path=root,IsFile=True),404)
    call('/Environment/ValidatePath',dict(Path=root,ValidateWritable=True),404)
for path in ['/libraries/unknown/library','/libraries/movies/../tv/library','/libraries/movies/library/missing']:
    call('/Environment/ValidatePath',dict(Path=path),404)
call('/Environment/ValidatePath',dict(Path='/config'),204)
call('/Environment/Drives',port=8096,status=404)
path='/Library/VirtualFolders?name=TestMovies&refreshLibrary=false'
call(path+'&collectionType=movies',dict(LibraryOptions=dict(PathInfos=[dict(Path=roots[0])])),204)
entry,=call('/Library/VirtualFolders')
assert entry['Locations']==roots[:1] and not entry['LibraryOptions']['EnableRealtimeMonitor']
call(path,method='DELETE',status=204)
assert not call('/Library/VirtualFolders')
print('Private S3 picker, empty and populated prefixes, path validation, creation and removal passed')
PY
if docker logs "$mock" 2>&1 | grep -E '"(PUT|POST|DELETE|PATCH) '; then exit 1; fi
