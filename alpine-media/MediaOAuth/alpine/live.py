"""Download private synthetic torrents from a loopback peer. Never call setLocation."""
import hashlib
import os
import json
import socket
import struct
import threading
import time

import boto3
import requests

api = "http://127.0.0.1:18289/api/v2/"
session = requests.Session()
session.headers.update(Referer="http://127.0.0.1:18289/")
bucket = "probe-qbittorrent"
s3 = boto3.client("s3", endpoint_url="http://127.0.0.1:9000", region_name="us-east-1",
                  aws_access_key_id=os.environ["MINIO_ROOT_USER"],
                  aws_secret_access_key=os.environ["MINIO_ROOT_PASSWORD"])
root = os.environ["OBJECT_ROOT"]
# The old version and delete marker independently prove the reverse move
# traversed S3, even if the object is removed between status polls.
s3.put_bucket_versioning(Bucket=bucket, VersioningConfiguration={"Status": "Enabled"})


def request(method, path, **kwargs):
    r = session.request(method, api + path, timeout=15, **kwargs)
    r.raise_for_status()
    return r


def peer(listener, digest, payload):
    with listener:
        listener.settimeout(90)
        conn, _ = listener.accept()
        with conn:
            conn.settimeout(30)
            stream = conn.makefile("rb")
            hello = stream.read(68)
            assert hello[28:48] == digest
            conn.sendall(hello[:20] + bytes(8) + digest + b"-TC0001-testpeer0001")
            conn.sendall(struct.pack(">IBBIB", 2, 5, 128, 1, 1))  # bitfield and unchoke
            while True:
                raw = stream.read(4)
                if not raw:
                    return
                body = stream.read(int.from_bytes(raw, "big"))
                if body[:1] == b"\x06":
                    piece, start, count = struct.unpack(">III", body[1:])
                    assert not piece and start + count <= len(payload)
                    conn.sendall(struct.pack(">IBII", 9 + count, 7, piece, start) + payload[start:start+count])
                    if start + count == len(payload):
                        time.sleep(1)
                        return


def run(to_s3):
    name = "upload.bin" if to_s3 else "download.bin"
    local = "/tmp/completed" if not to_s3 else "/tmp/incomplete"
    remote = root + "/live"
    source, target = (local, remote) if to_s3 else (remote, local)
    payload = name.encode() * 1200
    info = b"d6:lengthi%de4:name%d:" % (len(payload), len(name))
    info += name.encode() + b"12:piece lengthi16384e6:pieces20:" + hashlib.sha1(payload).digest() + b"7:privatei1ee"
    digest = hashlib.sha1(info).digest()
    torrent = b"d4:info" + info + b"e"
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen()
    addr = "127.0.0.1:%d" % listener.getsockname()[1]
    threading.Thread(target=peer, args=(listener, digest, payload), daemon=True).start()
    response = request("POST", "torrents/add", files={"torrents": (name+".torrent", torrent)},
                       data=dict(savepath=target, downloadPath=source, useDownloadPath="true",
                                 autoTMM="false", stopped="false", contentLayout="NoSubfolder"))
    print(name, response.text[:160], flush=True)
    previous = None
    for i in range(90):
        time.sleep(1)
        rows = request("GET", "torrents/info", params={"hashes": digest.hex()}).json()
        if not rows:
            continue
        row = rows[0]
        state = row["state"], row["progress"], row.get("content_path")
        if previous != state:
            print(name, state, flush=True)
            previous = state
        if row["progress"] == 1 and row["state"] in ("uploading", "stalledUP", "queuedUP", "stoppedUP", "forcedUP"):
            key = "primary/live/" + name
            if to_s3:
                if not s3.list_objects_v2(Bucket=bucket, Prefix=key)["KeyCount"]:
                    continue
                assert s3.get_object(Bucket=bucket, Key=key)["Body"].read() == payload
            elif s3.list_objects_v2(Bucket=bucket, Prefix=key)["KeyCount"]:
                continue
            if not to_s3:
                history = s3.list_object_versions(Bucket=bucket, Prefix=key)
                assert any(m["Key"] == key and m["IsLatest"] for m in history.get("DeleteMarkers", [])), history
                version = next(v for v in history["Versions"] if v["Key"] == key)
                assert s3.get_object(Bucket=bucket, Key=key, VersionId=version["VersionId"])["Body"].read() == payload
                print("MinIO source version and delete marker verified", flush=True)
            print(name, "automatic completion passed", flush=True)
            return
        if i % 5 == 0:
            request("POST", "torrents/addPeers", data={"hashes": digest.hex(), "peers": addr})
    raise RuntimeError("No completed relocation for " + name)


for attempt in range(45):
    try:
        print("Running qBittorrent", request("GET", "app/version").text)
        break
    except requests.ConnectionError:
        time.sleep(1)
else:
    raise RuntimeError("WebUI unavailable")
settings = "http://127.0.0.1:18289/media-settings"
assert "Storage and OAuth" in session.get(settings, timeout=10).text
response = session.post(settings, data={"payload": json.dumps({"action":"load","key":os.environ["QBT_TEST_KEY"]})}, timeout=10)
assert response.json()["path"] == root
assert os.environ["MINIO_ROOT_PASSWORD"] not in response.text
print("qBittorrent live settings load passed", flush=True)
run(True)
run(False)
