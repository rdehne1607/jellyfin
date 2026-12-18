# OAuth and OpenID Connect sign-in

This feature is opt-in. Password sign-in and Quick Connect remain available. The server trusts one issuer. An administrator can link case-sensitive provider subjects to existing Jellyfin user IDs or enable [SCIM account provisioning](SCIM.md) with trusted subject bindings. A successful sign-in creates a standard Jellyfin device session, with the same device and session limits as a local login.

## Register the applications

Use a canonical HTTPS URL for Jellyfin, including any base path and omitting the trailing slash. The examples use `https://media.example.org/jellyfin`. Configure the authorization server to issue access tokens whose audience contains that exact resource identifier. The clients send a [resource indicator](https://www.rfc-editor.org/rfc/rfc8707.html) when requesting authorization and tokens.

Create a confidential client for the server and separate public clients for the platforms you want to support. Allow only the indicated grants. Keep the confidential client's credentials on the server. Public clients use no secret.

| Platform key | Grant | Registered redirect URI |
| --- | --- | --- |
| `web` | Authorization code with S256 PKCE | `https://media.example.org/jellyfin/web/oauth-callback.html` |
| `desktop` | Authorization code with S256 PKCE | `http://127.0.0.1:{port}/oauth/callback` |
| `ios` | Authorization code with S256 PKCE | `org.jellyfin.expo:/oauth/callback` |
| `android` | Authorization code with S256 PKCE | `org.jellyfin.mobile://oauth/callback` |
| `androidtv` | Device authorization | None |
| `desktoptv` | Device authorization | None |
| Server | Client credentials with `client_secret_basic` | None |

The Web callback lives beside the deployed Web index. If hosting Web separately, register its actual HTTPS origin and path. Enable query-mode authorization responses. Desktop binds to an ephemeral IPv4 loopback port for each attempt. Configure [native loopback redirects](https://www.rfc-editor.org/rfc/rfc8252.html#section-7.3) with variable port matching for that path. Do not register a literal `{port}` or a wildcard host.

## Configure the provider

* Publish OpenID configuration at the issuer URL followed by `/.well-known/openid-configuration`, or return HTTP 404 there and publish [OAuth authorization server metadata](https://www.rfc-editor.org/rfc/rfc8414.html). Use the exact configured issuer string, including a trailing slash if the provider uses one.
* Advertise HTTPS `authorization_endpoint`, `token_endpoint`, `introspection_endpoint`, and for TVs, `device_authorization_endpoint`. The TV applications use the [device code grant](https://www.rfc-editor.org/rfc/rfc8628.html). Discovery, token, introspection and key requests must work without redirects.
* Allow the deployed Jellyfin Web origin to read discovery responses and POST to the token and device endpoints through CORS. Web, Desktop, DesktopTV, Android and iOS run this code in a browser or WebView. Permit these connections in any reverse proxy Content Security Policy. The authorization page opens in the browser.
* Authorize the **server's** client-credentials access token to call [token introspection](https://www.rfc-editor.org/rfc/rfc7662.html#section-2.1) using Bearer authentication. Set `ServerScope` to the provider's introspection scope, or an empty string to omit it. A provider requiring HTTP Basic exclusively at the introspection endpoint needs a different configuration.
* Grant the public clients the configured user scopes. Introspection must return `active: true`, an unexpired integer `exp`, a matching `aud` string or array, `client_id`, `sub` and a space-separated `scope` covering every configured scope. The server checks `iss`, `nbf` and `token_type` when supplied. Issue Bearer tokens for end users. Reserve the server client for machine access.
* For OIDC, include `openid` in `Scope`, publish `jwks_uri`, and issue RS256 or ES256 ID tokens with the public client's ID as the single audience. The server verifies the signature, issuer, audience, timestamps, subject and the authorization-code nonce. It checks `azp` and `at_hash` when present. The subject must match introspection. For OAuth-only sign-in, omit `openid` and configure a resource-specific scope such as `jellyfin`. In that mode identity comes from introspection alone.

## Configure Jellyfin

Create `oauth.json` beside `system.xml` in Jellyfin's configuration directory. Replace the example values and remove any unused platform keys. Use the Jellyfin account GUID from the administrative users API or dashboard user editor. If the issuer supplies pairwise subjects, add one binding for each subject. Names and email addresses never grant access.

```json
{
  "OAuth": {
    "Enabled": true,
    "Resource": "https://media.example.org/jellyfin",
    "Issuer": "https://id.example.org/realms/home",
    "ClientId": "jellyfin-server",
    "ServerScope": "introspection",
    "Scope": "openid jellyfin",
    "Clients": {
      "web": "jellyfin-web",
      "desktop": "jellyfin-desktop",
      "ios": "jellyfin-ios",
      "android": "jellyfin-android",
      "androidtv": "jellyfin-androidtv",
      "desktoptv": "jellyfin-desktoptv"
    },
    "Users": [
      {
        "Subject": "provider-subject-123",
        "UserId": "01234567-89ab-cdef-0123-456789abcdef"
      }
    ]
  }
}
```

Supply `JELLYFIN_OAuth__ClientSecret` through the server process's secret environment. Alternatively, store `ClientSecret` in the `OAuth` object and restrict the file and backups to the service account. Restart Jellyfin after changes. The server rejects invalid enabled configurations at startup. Setting `Enabled` to `false` disables new federated logins.

## Deploy and verify

1. Deploy this server together with the updated Jellyfin Web build, including `oauth-callback.html` and `oauth-callback.js`. Rebuild the native clients for the new callbacks and TV flows. Keep a local administrator login available while testing.
2. Forward the well-known URL to Jellyfin, including when the reverse proxy otherwise forwards only the base path. For the example above, run `curl --fail https://media.example.org/.well-known/oauth-protected-resource/jellyfin`. For a root deployment use `/.well-known/oauth-protected-resource`. The [RFC 9728](https://www.rfc-editor.org/rfc/rfc9728.html) document advertises the resource, issuer, required scopes, header-based bearer authentication and a `jellyfin_client_ids` extension containing only public registrations.
3. Connect using the configured HTTPS resource URL. An HTTP LAN address, an alias or an unregistered platform will not offer single sign-on. The selected URL must match the published resource. Use the canonical address in LAN discovery or enter it manually.
4. Choose single sign-on and approve the browser prompt, or visit the displayed HTTPS verification URL and enter the TV code. Keep the initiating client open. The verifier, state and nonce live only for the current attempt. If the app restarts, start a new attempt.
5. The client sends the provider access token as a Bearer header to `POST /Users/AuthenticateWithOAuth`. The JSON body carries `App`, `AppVersion`, `DeviceName`, `DeviceId`, `Platform`, and for OIDC the `IdToken` and code-flow `Nonce`. Jellyfin checks the account, remote access and parental schedule before creating a session. Keep authorization headers, callback queries and request bodies out of proxy logs.

Jellyfin uses the returned **Jellyfin session token** for subsequent API and playback requests. Provider tokens are checked at sign-in. Provider logout, expiry or removal of a mapping does not terminate existing Jellyfin sessions. Revoke the device session in Jellyfin when withdrawing access. OAuth sign-in does not create accounts, store refresh tokens or perform provider-wide logout. Account provisioning is available separately through [SCIM](SCIM.md).
