# Independent media applications with native S3 and OAuth

Each sibling directory is a separate Git checkout. Build and deploy each modified checkout with its own normal application and frontend build. The upstream release binaries and images do not contain these local changes. No gateway, shared filesystem, sibling source tree or common runtime service is needed by the applications. They contact your identity provider directly. The checks in this directory are development tools only.

OAuth is opt-in. Keep a recovery login and the original API keys during rollout. Use **Storage and OAuth** at `/media-settings` under each application base URL. The [native setup guide](settings/README.md) covers installation, the administrator key, S3 modes and OAuth settings. The environment variables below are optional alternatives to the corresponding UI fields. Restart after changes. Do not commit real secrets. Use HTTPS externally, including when terminating TLS at a trusted proxy. Forward the original scheme and base path correctly and install any private CA in each app's trust store.

## Configure service access

Register a separate confidential **machine-only** client for each process. Disable interactive grants on these registrations. Use different client registrations for browser login. Give each caller only the destination scopes it needs. A receiving app needs the provider's `introspection` scope. Treat each grant as full API-key access, including administrator operations. The scopes separate applications, not individual operations.

The provider must support HTTP Basic client authentication, the client credentials grant, the `resource` parameter for destination tokens, and RFC 7662 introspection authorized with a bearer token acquired using scope `introspection`. This follows the pattern in the Jellyfin fork. Providers requiring a different introspection authentication method need adaptation.

Example environment for Radarr, which receives requests from Ombi and Bazarr and sends requests to three other apps. Use literal values without shell quotes in a Docker env file. In a shell, quote the JSON as a single string.

```dotenv
MEDIA_OAUTH_ISSUER=https://id.example.net
MEDIA_OAUTH_TOKEN_URL=https://id.example.net/oauth/token
MEDIA_OAUTH_INTROSPECTION_URL=https://id.example.net/oauth/introspect
MEDIA_OAUTH_CLIENT_ID=radarr-service
MEDIA_OAUTH_CLIENT_SECRET=replace-with-radarr-machine-secret
MEDIA_OAUTH_RESOURCE=https://radarr.example.net
MEDIA_OAUTH_SCOPE=radarr.api
MEDIA_OAUTH_ALLOWED_CLIENTS=ombi-service,bazarr-service
MEDIA_OAUTH_TARGETS={"https://jellyfin.example.net":"jellyfin.api","https://qbt.example.net":"qbt.api","https://sab.example.net":"sab.api"}
```

* Use the exact issuer and endpoint URLs published by the provider. Resources are HTTPS base URLs with any path prefix and no trailing slash. Use the same canonical host and port in integration settings, the target map and token audience. Use distinct non-overlapping targets. Keep allowlists comma-separated without spaces.
* The receiver requires an active token, matching `iss`, `aud`, `client_id`, a future numeric `exp`, and the exact configured scope in the space-separated `scope` field. It checks `nbf`, `token_type` and `grant_type` when present. If the provider omits grant type, separation depends on the dedicated client registrations and provider policy. Set `MEDIA_OAUTH_ALLOWED_CLIENTS` only on receivers.
* The client uses `MEDIA_OAUTH_TARGETS` on the Arr apps, Ombi and Bazarr. Use the literal lowercase value `oauth` in the integration's API-key field to select the matching target. Leave username and password blank. The marker is replaced with an Authorization bearer header. A missing or ambiguous target fails the request. Keep existing key values for other connections.
* The server checks service tokens on each request. The .NET and Python clients reuse unexpired machine tokens with a refresh margin. qBittorrent obtains the introspection credential per request. An identity-provider outage blocks OAuth operations.

### Example trust relationships

| App | Suggested resource scope | Example allowed calling clients |
| --- | --- | --- |
| Radarr | radarr.api | ombi-service,bazarr-service |
| Sonarr | sonarr.api | ombi-service,bazarr-service |
| Lidarr | lidarr.api | ombi-service |
| Readarr | readarr.api | Only clients that actually call its API |
| Ombi | ombi.api | Only clients that actually call its API |
| Jellyfin | jellyfin.api | ombi-service,radarr-service,sonarr-service,lidarr-service,readarr-service |
| qBittorrent | qbt.api | radarr-service,sonarr-service,lidarr-service,readarr-service |
| SABnzbd | sab.api | radarr-service,sonarr-service,lidarr-service,readarr-service |
| Bazarr | bazarr.api | radarr-service,sonarr-service |

These are examples, not preconfigured grants. Use the sender's exact OAuth client ID. The sender's own service scope is separate from the scopes in its targets.

### Wire the integrations

1. In each Arr app, select HTTPS and use `oauth` in the API-key fields for qBittorrent Web API v2 and SABnzbd. In Radarr, Sonarr and Lidarr the same marker works in the Emby/Jellyfin connection. Use the Jellyfin server root and correct base path.
2. In Ombi, use the marker for the existing Radarr, Sonarr, Lidarr and Jellyfin clients. In Bazarr, set the Sonarr and Radarr keys to the marker and enable SSL. Bazarr's modern SignalR clients also use bearer headers. The historical Sonarr v2 SignalR transport still expects an API key.
3. For Radarr or Sonarr webhooks to Bazarr, use the corresponding `/api/webhooks/radarr` or `/api/webhooks/sonarr` endpoint with an `X-Api-Key` header set to `oauth`. Lidarr webhooks support the same header. Readarr exposes an OAuth client credentials checkbox in its webhook settings. For a Jellyfin library scan, a Readarr POST webhook can target `/Library/Refresh`. Testing that webhook initiates a scan.
4. Use each app's connection test. Verify a request with a token intended for another app is denied. A successful public health or version request alone does not verify authentication.

OAuth changes how existing integrations authenticate. It does not create a new media-request workflow for every possible pair of apps. In particular, Ombi has no built-in Readarr request workflow in this checkout.

## Browser login

For Lidarr, Readarr, Ombi, qBittorrent and SABnzbd, register the exact callback `<MEDIA_OAUTH_RESOURCE>/oauth/callback`. Navigate to `<MEDIA_OAUTH_RESOURCE>/oauth/login` or use the login page link. Set these values per app, even for browser-only installations.

```dotenv
MEDIA_OAUTH_RESOURCE=https://books.example.net
MEDIA_OAUTH_ISSUER=https://id.example.net
MEDIA_OAUTH_LOGIN_ID=readarr-browser
MEDIA_OAUTH_LOGIN_SECRET=replace-with-browser-secret
MEDIA_OAUTH_SUBJECT=exact-case-sensitive-provider-sub
```

* **Lidarr and Readarr** use OpenID Connect discovery, authorization code and PKCE. Select Forms authentication and require authentication in the app so the resulting Forms cookie is used. The approved subject receives the same single-user access as a local login.
* **Ombi** also needs `MEDIA_OAUTH_USER_ID` set to the ID of an existing local account. The approved subject receives that user's roles after disabled and lockout checks. No account is provisioned. The short-lived sign-in cookie is exchanged for the normal Ombi token and placed in the SPA's existing storage. These three new OIDC integrations accept one bound subject per instance.
* **qBittorrent and SABnzbd** additionally need `MEDIA_OAUTH_AUTHORIZE_URL`, `MEDIA_OAUTH_TOKEN_URL` and `MEDIA_OAUTH_USERINFO_URL`. Use HTTPS provider endpoints without query strings. Register a confidential authorization-code client using Basic authentication, PKCE S256 and scope `openid`. The server exchanges the code and checks the HTTPS UserInfo subject before issuing a native session. Keep normal access controls enabled and disable unauthenticated local access where appropriate. Use the built-in WebUI for the login link.
* **Sonarr and Radarr** already provide OpenID Connect in Settings → General → Security. Configure the authority, client ID, secret, user identifier and scopes including `openid`. Register the public base URL followed by `/signin-oidc`. Start at `/login/sso`.
* **Bazarr** already has OIDC. Select OIDC under authentication, set the issuer, client ID, allowed subjects and callback ending in `/auth/oidc/callback`. Set `BAZARR_OIDC_CLIENT_SECRET` or configure its secret file. Start at `/auth/oidc/login`.
* **Jellyfin** retains the fork's native `OAuth` configuration section for user grants and platform client registrations. It advertises protected-resource metadata and accepts `POST /Users/AuthenticateWithOAuth` from compatible clients. The settings page also accepts server and platform registrations and user bindings. Service authentication uses the separate fields above. No separate Jellyfin web client was modified.

Logout ends the local session. Identity-provider sessions and token revocation are controlled separately.

## Metadata servers

Open Settings → Metadata, select the preset, edit its address to match the instance and save. A saved URL takes precedence over the environment variable. With both blank Lidarr uses `http://lmd:5001` and Readarr uses its upstream default. Replace any previously saved hosted URL to switch an existing installation. Restart after environment changes. Use an HTTP or HTTPS base reachable from the application, including any reverse proxy path. Omit credentials, query strings and fragments. Metadata providers receive search terms and identifiers. No service OAuth credentials are sent to these endpoints.

| Application | Server | Example base | Environment fallback |
| --- | --- | --- | --- |
| Lidarr | [Self-hosted hearring-aid](https://github.com/blampe/hearring-aid/blob/main/docs/self-hosted-mirror-setup.md) | `http://lmd:5001` with empty `ROOT_PATH` | `LIDARR_METADATA_URL` |
| Readarr | [Self-hosted rreading-glasses](https://github.com/blampe/rreading-glasses/blob/main/docker-compose-gr.yml) | `http://rreading-glasses:8788` | `READARR_METADATA_URL` |

The example service names require shared DNS or a common container network. For installed services substitute a resolvable hostname. Use HTTPS across untrusted networks. Test a search and a refresh of an existing item before a library-wide refresh.

Seven Lidarr and seven Readarr request-builder tests passed. Neither self-hosted instance was supplied for live testing.

## Primary S3 storage

The six C# applications use AWSSDK.S3. Bazarr and SABnzbd use boto3. qBittorrent uses MinIO C++ through CMake. There is no separate musl linking step. See the [setup and migration guide](settings/README.md), [application changes](APPLICATIONS.md) and [Jellyfin SCIM](../jellyfin/SCIM.md).

For automatic qBittorrent relocation, enable writable primary storage and restart. In Downloads use the displayed object root as the default save path and a local directory for incomplete torrents. Reverse the paths to download into S3 and move completed files to local storage. Existing torrents can use Set location.

## Local verification

The six .NET backends and qBittorrent's headless WebUI build compiled. The .NET builds used the installed .NET 10 SDK from outside the pinned SDK directories with analyzers disabled. The Lidarr and Readarr Webpack builds and the Ombi Angular development build passed. Python syntax checks passed. SABnzbd’s login template rendered correctly with OAuth enabled and disabled. Browser and service checks use an ephemeral provider with no real credentials. They do not exercise complete running deployments.

From the parent directory containing all checkouts, use Python 3 with requests, OpenSSL and the .NET 10 SDK. For the optional Qt checks, compile the small runner first with Qt 6 development headers.

```sh
dotnet restore MediaOAuth/checks
g++ -std=c++20 -IqBittorrent/src/webui MediaOAuth/checks/qtcheck.cpp qBittorrent/src/webui/mediaoauth.cpp $(pkg-config --cflags --libs Qt6Network) -o /tmp/media-qtcheck
QT_OAUTH_CHECK=/tmp/media-qtcheck python3 MediaOAuth/checks/check.py
```

Omit the second command and the environment assignment to run without Qt. The tests check the common .NET helper, Jellyfin's validator, the Lidarr browser handler, the Qt and Python helpers, invalid grants, destination matching and key preservation. The Readarr browser handler is identical to Lidarr's. The tests use loopback and do not require a running application.

### Provider integration checks

From the directory containing the checkouts run `MediaOAuth/storage-tests/check.sh` after building the hosts in Debug mode. Pass individual checkout names to limit the run. The checks use Python with boto3 and moto[server], .NET 10 and, for the piece test, a configured qBittorrent CMake tree (set QBT_BUILD if outside qBittorrent/build). They create disposable test prefixes on loopback. The .NET tests use the compiled storage providers. The Python tests load the application modules. The C++ test writes a piece across two files, moves them in both directions, tests a collision and verifies multipart data. The tests use an emulator and do not establish production performance or musl runtime compatibility.

### Alpine and MinIO

See the [per-application results](alpine/RESULTS.md), [test output](alpine/results.txt) and [rootless Podman test instructions](alpine/README.md).

### Combined Jellyfin image

See [image setup and rebuilding](alpine/JELLYFIN.md). The image runs the split server and bundled client in one Alpine container. Use the private listener on port 8097 for setup, privileged integrations and storage settings.
