"""Complete setup only on the new disposable loopback server created by combined.sh."""
import json
import os
import secrets
import requests

private = "http://127.0.0.1:8097"
public = "http://127.0.0.1:8096"
session = requests.Session()
session.headers["Authorization"] = 'MediaBrowser Client="AlpineTest", DeviceId="disposable", Device="Test", Version="1.0"'

def api(method, path, **kwargs):
    r = session.request(method, private + path, timeout=45, **kwargs)
    r.raise_for_status()
    return r

settings = api("POST", "/media-settings", data={"payload": json.dumps(
    dict(action="load", key=os.environ["SETTINGS_KEY"]))}).json()
assert settings["direct"] and settings["config"]["Bucket"] == "probe-jellyfin"
assert not api("GET", "/System/Info/Public").json()["StartupWizardCompleted"]
api("GET", "/Startup/User")
password = secrets.token_hex(20)
api("POST", "/Startup/User", json={"Name":"testadmin", "Password":password})
api("POST", "/Startup/Complete")
auth = api("POST", "/Users/AuthenticateByName", json={"Username":"testadmin", "Pw":password}).json()
session.headers["Authorization"] += ', Token="' + auth["AccessToken"] + '"'
api("GET", "/System/Configuration")
entries = api("GET", "/Environment/DirectoryContents",
              params={"path":settings["path"]+"/artist", "includeFiles":"true"}).json()
assert any(e["Name"] == "track.flac" for e in entries)
print("Jellyfin private setup, login and live MinIO directory listing passed", flush=True)
import io, wave, boto3, time
data=io.BytesIO()
with wave.open(data,'wb') as w:
    w.setparams((1,2,16000,0,'NONE','NONE'))
    w.writeframes(bytes(range(256))*1250)
body=data.getvalue()
s3=boto3.client('s3',endpoint_url='http://127.0.0.1:9000',region_name='us-east-1',
    aws_access_key_id=os.environ['MINIO_ROOT_USER'],aws_secret_access_key=os.environ['MINIO_ROOT_PASSWORD'])
s3.put_object(Bucket='probe-jellyfin',Key='primary/sounds/tone.wav',Body=body)
api('POST','/Library/VirtualFolders',params={'name':'Test audio','collectionType':'music',
    'paths':settings['path']+'/sounds','refreshLibrary':'true'},json={'LibraryOptions':{'EnableRealtimeMonitor':False,'EnableInternetProviders':False}})
for i in range(45):
    r=api('GET','/Items',params={'Recursive':'true','IncludeItemTypes':'Audio','Fields':'Path'}).json()
    hits=[x for x in r['Items'] if x.get('Path','').endswith('/tone.wav')]
    if hits:break
    time.sleep(2)
assert hits, 'No scanned test audio'
print('Jellyfin library scan from MinIO passed',flush=True)
url='/Audio/'+hits[0]['Id']+'/stream?static=true'
r=api('GET',url,headers={'Range':'bytes=1000-9999'})
assert r.status_code==206 and r.content==body[1000:10000],(r.status_code,len(r.content))
r=api('GET',url)
assert r.content==body
print('Jellyfin HTTP 206 range and full WAV streaming matched MinIO bytes',flush=True)
s3.delete_object(Bucket='probe-jellyfin',Key='primary/sounds/tone.wav')
r = session.get(public+"/System/Info/Public", timeout=15)
assert r.status_code == 403, r.status_code
api("POST", "/Users/New", json={"Name":"viewer","Password":password})
session.headers["Authorization"] = session.headers["Authorization"].split(", Token=")[0]
r = session.post(public+"/Users/AuthenticateByName",json={"Username":"viewer","Pw":password},timeout=30)
r.raise_for_status()
assert r.json()["AccessToken"]
print("Jellyfin public viewer login and admin token rejection passed")
