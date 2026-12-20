"""Exercise a built host against a disposable S3 endpoint and private settings."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

import boto3
from moto.server import ThreadedMotoServer

name, probe = sys.argv[1:]
server = ThreadedMotoServer(ip_address="127.0.0.1", port=0)
server.start()
try:
    endpoint = "http://%s:%s" % server.get_host_and_port()
    bucket = "test-media"
    client = boto3.client("s3", region_name="us-east-1", endpoint_url=endpoint,
                          aws_access_key_id="testing", aws_secret_access_key="test-secret")
    client.create_bucket(Bucket=bucket)
    for mode in ("primary-ro", "primary"):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp) / name
            folder.mkdir(mode=0o700)
            config = dict(Mode=mode, Endpoint=endpoint, Region="us-east-1", Bucket=bucket, Prefix=mode,
                          PathStyle="yes", Access="testing", Secret="test-secret")
            (folder / "settings.json").write_text(json.dumps(config))
            identity = hashlib.sha256(f"{endpoint}\n{bucket}\n{mode}".encode()).hexdigest()[:24]
            root = folder / ("store-" + identity) / "objects"
            client.put_object(Bucket=bucket, Key=mode + "/artist/track.flac", Body=b"ab" + bytes(1 << 20) + b"tail")
            subprocess.run([probe, str(root), mode, name], check=True, timeout=120,
                           env=dict(os.environ, MEDIA_SETTINGS_DIR=tmp, MEDIA_PRIMARY_REQUIRED="1"))
            assert not root.exists()
            assert not client.list_objects_v2(Bucket=bucket, Prefix=mode + "/.media-pending/")["KeyCount"]
            if mode == "primary-ro":
                assert client.list_objects_v2(Bucket=bucket, Prefix=mode + "/")["KeyCount"] == 1
            print(name, mode, "passed")
finally:
    server.stop()
