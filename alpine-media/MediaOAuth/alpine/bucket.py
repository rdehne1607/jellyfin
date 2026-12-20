import os, sys, boto3
app, action = sys.argv[1:]
bucket = 'probe-' + app.lower()
client = boto3.client('s3',endpoint_url='http://127.0.0.1:9000',region_name='us-east-1',
                      aws_access_key_id=os.environ["MINIO_ROOT_USER"],
                      aws_secret_access_key=os.environ["MINIO_ROOT_PASSWORD"])
if action == 'seed':
    if bucket not in [b['Name'] for b in client.list_buckets()['Buckets']]:
        client.create_bucket(Bucket=bucket)
for mode in ('primary-ro','primary'):
    key = mode+'/artist/track.flac'
    data = b'ab'+bytes(1<<20)+b'tail'
    if action=='seed':
        client.put_object(Bucket=bucket,Key=key,Body=data)
    else:
        assert client.get_object(Bucket=bucket,Key=key)['Body'].read()==data
        names=[o['Key'] for o in client.list_objects_v2(Bucket=bucket,Prefix=mode+'/').get('Contents',[])]
        assert key in names and not any('/.media-pending/' in n for n in names), names
        assert mode!='primary-ro' or names==[key], names
        assert not client.list_multipart_uploads(Bucket=bucket).get('Uploads')
        print(app,mode,'MinIO post-check passed',names)
if action == "verify" and os.environ.get("MEDIA_LARGE_TEST") == "1":
    import hashlib
    key = "primary/transfer.bin"
    obj = client.get_object(Bucket=bucket, Key=key)
    assert obj["ContentLength"] == (1 << 30) + 123
    expected, actual = hashlib.sha256(), hashlib.sha256()
    for i in range(1025):
        expected.update(bytes([i % 251]) * (123 if i == 1024 else 1 << 20))
    with obj["Body"] as data:
        for chunk in iter(lambda: data.read(1 << 20), b""):
            actual.update(chunk)
    assert actual.digest() == expected.digest()
    print(app, obj["ContentLength"], "MinIO SHA-256", actual.hexdigest(), "ETag", obj["ETag"])
    client.delete_object(Bucket=bucket, Key=key)
