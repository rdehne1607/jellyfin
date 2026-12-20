#!/bin/bash
set -eu
for app do
 run() { podman exec -e MEDIA_LARGE_TEST=1 -e MINIO_ROOT_USER -e MINIO_ROOT_PASSWORD "$RUN_ID-$1" "${@:2}"; }
 run seed python3 alpine/bucket.py "$app" seed
 run "$app" sh alpine/probe.sh
 run seed python3 alpine/bucket.py "$app" verify
done
