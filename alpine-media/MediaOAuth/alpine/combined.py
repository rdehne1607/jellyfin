"""Exercise private configuration on an isolated, disposable image instance."""
import json
import os
import sys
import requests

url = "http://127.0.0.1:8097/media-settings"
assert "Storage and OAuth" in requests.get(url, timeout=20).text
assert requests.get(url+".js", timeout=20).ok
config = dict(Mode="primary", Endpoint="http://127.0.0.1:9000", Prefix="primary",
              Region="us-east-1", Access=os.environ["MINIO_ROOT_USER"],
              Secret=os.environ["MINIO_ROOT_PASSWORD"], Bucket="probe-jellyfin", PathStyle="yes")

def call(action, **params):
    payload = dict(key=os.environ["SETTINGS_KEY"], action=action, **params)
    response = requests.post(url, data={"payload":json.dumps(payload)}, timeout=45)
    response.raise_for_status()
    assert config["Secret"] not in response.text
    result = response.json()
    assert "error" not in result, result.get("error")
    return result

current = call("load")
if sys.argv[1] == "save":
    assert not current["direct"]
    assert call("test", revision=current["revision"], config=config)["status"] == "Bucket listing succeeded."
    assert call("save", revision=current["revision"], config=config)["restart"]
    print("Jellyfin private MinIO test and configuration save passed")
else:
    assert current["direct"] and current["path"].endswith("/objects")
    assert current["config"]["Bucket"] == config["Bucket"]
    assert current["config"]["Secret"] == "saved"
    print("Jellyfin active primary root and masked credentials after restart passed")
