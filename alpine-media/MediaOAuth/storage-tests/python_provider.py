import os
#!/usr/bin/env python3
"""Read/write test for the actual Python storage modules, without starting the web UI."""
import importlib
from pathlib import Path
import sys
import tempfile
import types

root, mode, name = sys.argv[1:]
folder = Path({"sabnzbd": "sabnzbd/sabnzbd", "Bazarr": "Bazarr/bazarr/app"}[name])
package = types.ModuleType("host")
package.__path__ = [str(folder.resolve())]
sys.modules["host"] = package
sdk = importlib.import_module("host.media_store")
assert sdk._root == root and sdk.isdir(root)
song = root + "/artist/track.flac"
assert sdk.isfile(song)
with sdk.open(song, "rb") as stream:
    assert stream.read(2) == b"ab"

if mode == "primary":
    path = root + "/completed/track.srt"
    if name == "sabnzbd":
        with tempfile.TemporaryDirectory() as tmp:
            job = Path(tmp) / "completed"
            job.mkdir()
            src = job / "track.srt"
            src.write_text("abc")
            assert sdk.publish(tmp, job, [src]) == root + "/completed"
            assert not src.exists()
    else:
        sdk.makedirs(root + "/completed")
        with sdk.open(path, "w", encoding="utf8") as stream:
            stream.write("abc")
    with sdk.open(path) as stream:
        assert stream.read() == "abc"
    sdk.remove(path)
    with sdk.open(path, "wb") as stream:
        stream.write(b"a")
        stream.seek((16 << 20) + 17)
        stream.write(b"z")
    with sdk.open(path, "rb") as stream:
        assert stream.read(1) == b"a"
        stream.seek(-2, 2)
        assert stream.read() == b"\0z"
    sdk.remove(path)
print(name, "Python integration passed")

if mode == "primary" and os.environ.get("MEDIA_LARGE_TEST") == "1":
    path = root + "/transfer.bin"
    with sdk.open(path, "wb") as stream:
        for i in range(1025):
            data = bytes([i % 251]) * (123 if i == 1024 else 1 << 20)
            assert stream.write(data) == len(data)
    with sdk.open(path, "rb") as stream:
        for i in range(1025):
            data = bytes([i % 251]) * (123 if i == 1024 else 1 << 20)
            assert stream.read(len(data)) == data
        assert not stream.read(1)
    print(name, "streamed 1 GiB + 123 bytes each way")
