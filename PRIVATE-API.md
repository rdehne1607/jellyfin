# Private administration listener

This fork can serve ordinary clients and administration on separate sockets in
one Jellyfin process. Both use the same database, storage and sessions.
No client patch or URL prefix is required.

## Enable the split

Set `JELLYFIN_AdminPort=8097` on the **server** and restart Jellyfin. You
can also set `AdminPort` in the server startup configuration. Choose a free
TCP port distinct from the HTTP and HTTPS ports. Leaving this setting absent
retains Jellyfin's original single API. An invalid setting fails startup.

The extra port speaks HTTP on the same interfaces as the client listener.
**Restrict access before enabling it.** Keep it off the WAN and terminate
HTTPS on a private reverse proxy. The server checks the accepted socket's
local port. Changing Host or forwarded headers cannot select the private API.

| Audience | Example HTTPS frontend | Jellyfin upstream |
| --- | --- | --- |
| Regular clients | `media.example.net` | HTTP 8096 |
| LAN and VPN administrators | `jellyfin-admin.example.net` | HTTP 8097 |

Use the same Jellyfin Web build on both frontends. Configure separate upstreams
for all API calls, including login, playback and WebSocket upgrades. When
running with `--nowebclient`, serve `/web/` from the web container and route
other paths to the corresponding server port. Preserve the WebSocket upgrade,
original scheme and host. Configure trusted proxies explicitly.

For Kubernetes, use two ClusterIP Services selecting the same server pod and
two separately labelled web deployments. Restrict ingress to 8096 from the
client web pod and 8097 from the admin web pod. Keep the private Traefik
entry point on a LAN address with split DNS and an admin-only VPN policy.
Keep any provisioning connection to `/scim/v2` private as well. Do not
publish the admin port on a public Service, host port or public proxy.

## Access rules

- The private listener retains Jellyfin's full API and normal authorization
  requirements. Complete initial setup here. The startup log view, setup,
  SCIM, OpenAPI, metrics, account administration, server settings, tasks,
  plugins, API keys and library management stay off client listeners.
- The existing HTTP port, configured HTTPS port and Unix socket serve
  client operations. Before setup, health, public system information and
  ping are available once the main server is running.
- Use a non-administrator account for playback. Password and OAuth logins
  cannot issue an administrator session on client listeners. Quick Connect
  also checks the account when redeeming a code. Administrator tokens and
  API keys are rejected on client operations and WebSocket connections.
  Use the private origin for administrator sessions and integrations
  requiring API keys.
- Ordinary users retain browsing, streaming, playback reporting, preferences,
  personal playlists, SyncPlay and client WebSockets. Some clients may still
  display controls for operations only offered on the private listener.
  Use the private origin for media editing and management.
- New controller actions, including plugin actions, are private by default.
  Apply `[ClientApi]` only to reviewed methods that ordinary clients need.
  Jellyfin's existing authentication and permission policies still apply.
  Static web assets can be shared. The API enforces the boundary.

## Verify before publishing

After startup, check that the public hostname returns 200 on
`/System/Info/Public` and 404 on `/Auth/Keys`, `/Startup/User` and
`/System/Configuration`. An administrator session should succeed on the
private `/Auth/Keys` and receive 403 on public `/Users/Me`. Check an ordinary
client can sign in, browse, start a stream, seek, resume and connect to
`/socket`. Confirm an unauthenticated client cannot use the private API
to perform administrative actions after setup.

Run the listener integration test from the repository root with
`dotnet test tests/Jellyfin.Server.Integration.Tests --filter FullyQualifiedName~PrivateListenerTests`.

## Combined native storage build

The combined image serves the rebuilt client on both listeners. Use the private listener for `/media-settings`, `/media-settings.js` and SCIM. The settings key lives in `/config/media-native/jellyfin/admin.key` in this image. Keep the configuration volume private. For an installed application, set `JELLYFIN_AdminPort` explicitly to enable the split.
