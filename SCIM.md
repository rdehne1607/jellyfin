# SCIM users, groups and roles

Jellyfin can sync users, groups and roles from an HTTPS SCIM 2.0 directory, receive provisioning requests from an identity provider, or do both. Both paths are disabled by default. They use the same account rules and separate credentials. Complete Jellyfin setup with a local administrator first.

## Setup in the web UI

After [building the server](STORAGE.md), open Jellyfin’s base URL followed by `/media-settings`. Unlock with the service account’s `admin.key` and find **SCIM 2.0 · Jellyfin**. Keep a local recovery administrator and back up the database before upgrading.

1. Select **Enabled**. For inbound provisioning set a unique random provisioning token of at least 32 characters. Configure the identity provider with the Jellyfin base URL followed by `/scim/v2` and that bearer token.
2. For imports enter the HTTPS directory base URL and a separate directory token or the OAuth scope for the configured service client. Set page size, filter, group sync and subject matching as needed. Keep role and group mappings in `scim.json`.
3. Save and restart Jellyfin. Preview imports as an administrator with `POST /SCIM/Import?dryRun=true` before enabling scheduled imports. Test provisioning with a disposable non-administrator account.

**Enabled** replaces the corresponding server fields, including empty fields. **Disabled** turns off SCIM. **Use server configuration** restores file and environment control on restart. The web settings file contains credentials in plaintext and must remain private. Blank token inputs preserve saved secrets unless cleared explicitly.

## Setup using server configuration

Back up the database before upgrading. The SQLite and PostgreSQL migrations add `ScimIdentities`, `ScimGroups` and `ScimGroupMembers` tables. Existing SCIM identities start with empty roles and memberships. Create `scim.json` beside `system.xml` in Jellyfin's configuration directory. Restart Jellyfin after changing settings.

For both directions with read-only directory access, use this configuration and supply both secrets through the server's environment.

```json
{
  "Scim": {
    "Enabled": true,
    "DirectoryUrl": "https://directory.example.org/scim/v2",
    "PageSize": 100,
    "Filter": ""
  }
}
```

| Setting | Purpose |
| --- | --- |
| `JELLYFIN_Scim__DirectoryToken` | Read-only upstream bearer token used only with `DirectoryUrl`. |
| `JELLYFIN_Scim__ProvisioningToken` | Separate, random inbound credential. Generate one with `openssl rand -hex 32` and configure the identity provider to send it as a Bearer token. Minimum length is 32 characters. |
| `DirectoryScope` | Alternative to `DirectoryToken`. Set a scope such as `scim.read` to obtain a separate client-credentials token from the configured [OAuth issuer](OAUTH.md). Grant the server client read access to the directory. |
| `Filter` | Optional [SCIM filter](https://www.rfc-editor.org/rfc/rfc7644.html#section-3.4.2.2) sent to the upstream directory. Leave empty to import all users, including disabled ones. |
| `PageSize` | Requested result count from 1 to 1000. The default is 100. |
| `OAuthIssuer` | Optional exact issuer identifier for automatic login bindings. See the identity rules below. |
| `SubjectAttribute` | Field containing the login subject for upstream imports. Defaults to `id`, or use `externalId`. Inbound provisioning always uses `externalId` when automatic binding is enabled. |

For **pull only**, omit the provisioning token. For **push only**, omit `DirectoryUrl`, `DirectoryToken` and `DirectoryScope`. The two tokens may also be supplied as `DirectoryToken` and `ProvisioningToken` inside the `Scim` object. Protect the file and its backups. Do not reuse the server's OAuth client secret or give a provisioning system a Jellyfin administrator token.

## Import from a directory

Use **Dashboard → Scheduled Tasks → Import SCIM users** to run an import or set a schedule. The task has no automatic trigger by default. Running the task applies changes. Preview through the API before the first run.

Set `JELLYFIN_URL` to the server's public URL including its base path, without a trailing slash. Use a Jellyfin administrator credential in `JELLYFIN_ADMIN_TOKEN`.

```bash
# Preview without writing accounts
curl --fail-with-body -X POST "$JELLYFIN_URL/SCIM/Import?dryRun=true" \
  -H "Authorization: MediaBrowser Token=\"$JELLYFIN_ADMIN_TOKEN\""

# Apply changes
curl --fail-with-body -X POST "$JELLYFIN_URL/SCIM/Import?dryRun=false" \
  -H "Authorization: MediaBrowser Token=\"$JELLYFIN_ADMIN_TOKEN\""
```

Omitting `dryRun` previews. The report gives counts and a result for each directory ID, including its new or existing Jellyfin user ID. Check skipped records for conflicting names, invalid names, protected administrators or duplicate identities. A result of `DisabledWithConflict` means the directory suspended a known user while supplying a conflicting attribute. Jellyfin preserves the account name and applies the suspension.

Jellyfin reads `GET {DirectoryUrl}/Users` using one-based pagination. It requests `id`, `userName`, `active`, `externalId` and `roles`. Redirects are rejected. A listing failure, duplicate directory ID or inconsistent page stops the run before it writes users. The limits are 100,000 records per resource type and 8 MiB per response. Each successful account change commits separately. If cancelled during application, rerun to finish. Accounts absent from the results are left alone. To deactivate users, include them with `active` set to false.

## Receive provisioning from an identity provider

Set the provider's SCIM base URL to `https://media.example.org/jellyfin/scim/v2`, adjusting the domain and base path. Select bearer authentication with the provisioning token. HTTPS is required. For TLS termination, configure the reverse proxy as a known proxy in Jellyfin and have it set `X-Forwarded-Proto: https`. Prevent untrusted clients from injecting forwarded headers.

To test the endpoint from a provisioning client, set `SCIM_PROVISIONING_TOKEN` to the same secret you configured in `JELLYFIN_Scim__ProvisioningToken`. The following request creates a real account. Replace the example values with an intended test identity.

```bash
curl --fail-with-body "$JELLYFIN_URL/scim/v2/Users" \
  -H "Authorization: Bearer $SCIM_PROVISIONING_TOKEN" \
  -H 'Content-Type: application/scim+json' \
  --data '{"schemas":["urn:ietf:params:scim:schemas:core:2.0:User"],"userName":"alex","externalId":"directory-user-42","active":true}'
```

| Endpoint under `/scim/v2` | Behaviour |
| --- | --- |
| `GET /ServiceProviderConfig`, `/ResourceTypes`, `/Schemas` | Discover the User and Group resources and supported operations. |
| `GET /Users` | List inbound accounts. Supports `startIndex`, `count` (maximum 200), and quoted equality on `userName`, `id` or `externalId`, for example `userName eq "alex"`. |
| `POST /Users` | Create a non-administrator and return HTTP 201 with its resource location. |
| `GET /Users/{id}` | Read the managed account using its Jellyfin GUID. |
| `PUT /Users/{id}` | Set the username, direct roles and optional activity status. The external ID is immutable. |
| `PATCH /Users/{id}` | Update `userName`, `active` and direct `roles`. All operations are validated before saving. |
| `DELETE /Users/{id}` | Disable the user, revoke sessions, restore managed permissions and remove memberships and the provisioning link. The local user and watch history remain. |
| `GET /Groups` | List inbound groups with pagination and quoted equality filters on `displayName`, `id` or `externalId`. |
| `POST /Groups` | Create a group with required `displayName`, optional immutable `externalId` and optional `members`. |
| `GET /Groups/{id}` | Read one group and its direct members. |
| `PUT`, `PATCH /Groups/{id}` | Replace or update the group name and member list. A rejected operation leaves the group unchanged. |
| `DELETE /Groups/{id}` | Remove the group and its role assignments. Member accounts remain. |

For temporary suspension, save the `id` from the create response as `SCIM_USER_ID` and send a [SCIM PATCH request](https://www.rfc-editor.org/rfc/rfc7644.html#section-3.5.2).

```bash
curl --fail-with-body -X PATCH "$JELLYFIN_URL/scim/v2/Users/$SCIM_USER_ID" \
  -H "Authorization: Bearer $SCIM_PROVISIONING_TOKEN" \
  -H 'Content-Type: application/scim+json' \
  --data '{"schemas":["urn:ietf:params:scim:api:messages:2.0:PatchOp"],"Operations":[{"op":"replace","path":"active","value":false}]}'
```

Use `true` to reactivate a suspended identity. After `DELETE`, the retained username is reserved. Passwords, bulk operations and arbitrary SCIM filter expressions are outside the supported subset.

## Group sync and role provisioning

Enable `SyncGroups` for a directory that supports listing [SCIM Groups](https://www.rfc-editor.org/rfc/rfc7643.html#section-4.2) with **complete member lists**. The default is `false` so user-only imports still work. Inbound Groups are available whenever the provisioning token is configured. Both directions accept direct [User roles](https://www.rfc-editor.org/rfc/rfc7643.html#section-4.1.2).

### Map roles to Jellyfin permissions

This example enables collection management through a directory group, an inbound group, or a direct role from either source. Only members of the configured inbound group also receive subtitle management. Supply the two credentials separately as in Setup.

```json
{
  "Scim": {
    "Enabled": true,
    "DirectoryUrl": "https://directory.example.org/scim/v2",
    "SyncGroups": true,
    "RoleMappings": [
      {
        "Role": "curator",
        "DirectSources": ["directory", "inbound"],
        "Permissions": { "EnableCollectionManagement": true }
      },
      {
        "Role": "subtitler",
        "Permissions": { "EnableSubtitleManagement": true }
      }
    ],
    "GroupMappings": [
      { "Source": "directory", "GroupId": "group-42", "Roles": ["curator"] },
      { "Source": "inbound", "GroupId": "media-team", "Roles": ["curator", "subtitler"] }
    ]
  }
}
```

- `GroupId` matches the upstream Group's `id` for `directory` and the immutable Group `externalId` for `inbound`. IDs and role values are case-sensitive. Renaming a group preserves its mapping. An inbound group created without an external ID can hold members but cannot grant roles.
- `DirectSources` lists sources allowed to assign a role through `User.roles`. Omit it to make the role group-only. Unknown role values are retained without granting permissions. Only configure trusted assignment sources.
- Use exact `Enable*` names from [PermissionKind](src/Jellyfin.Database/Jellyfin.Database.Implementations/Enums/PermissionKind.cs) and JSON booleans. Jellyfin rejects unrecognized permissions, administrative or account state flags, duplicate role definitions and undefined group roles at startup. Roles never change administrator status.
- Direct roles and mapped groups combine. If two roles control the same permission, `false` wins. Jellyfin saves the original value when SCIM first takes control and restores it after the last assignment ends. Unmapped permissions keep their local values. Edit a managed permission through the mappings. Local edits to it can be overwritten during reconciliation.
- Restarting Jellyfin reapplies the mappings to saved roles and groups for each enabled source. To withdraw managed permissions before disconnecting a source, clear its mappings and restart while the source is still enabled. Disabling SCIM alone leaves the accounts and their current permissions in place.

### Import groups

When `SyncGroups` is enabled, Jellyfin also pages through `GET {DirectoryUrl}/Groups` requesting `id`, `displayName` and `members`. The configured `Filter` applies to Users only. Jellyfin validates both listings before starting the import. An incomplete page, duplicate ID, malformed role or unsupported nested group stops the run. Group membership uses the directory User `id`. Only successfully matched users from this run are eligible.

**The group listing is authoritative for that directory.** Missing groups are deleted, and missing members lose their membership. This includes references to filtered or conflicting users. An omitted `members` attribute means an empty group. Confirm the directory returns all members in the list response before enabling sync. For each returned user, an omitted `roles` attribute clears direct roles. Neither change deletes local accounts.

Use the import preview to check `GroupsCreated`, `GroupsUpdated`, `GroupsUnchanged`, `GroupsDeleted`, `MembershipsAdded`, `MembershipsRemoved` and `MembershipsSkipped`. The last count covers member references outside the successful user import. Group changes and their permission updates commit together after the per-user updates. If interrupted, rerun the import.

### Provision groups and roles over HTTPS

Provision users first. Use each returned User `id` as the member `value`. For example, set `SCIM_USER_ID` to the ID from an inbound User response and create the mapped group.

```bash
curl --fail-with-body "$JELLYFIN_URL/scim/v2/Groups" \
  -H "Authorization: Bearer $SCIM_PROVISIONING_TOKEN" \
  -H 'Content-Type: application/scim+json' \
  --data "{\"schemas\":[\"urn:ietf:params:scim:schemas:core:2.0:Group\"],\"displayName\":\"Media team\",\"externalId\":\"media-team\",\"members\":[{\"value\":\"$SCIM_USER_ID\",\"type\":\"User\"}]}"
```

To assign a direct role, include `"roles": [{"value": "curator"}]` in a User resource, or send this body to `PATCH /scim/v2/Users/{id}`.

```json
{
  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
  "Operations": [
    { "op": "add", "path": "roles", "value": [{ "value": "curator" }] }
  ]
}
```

Both `members` and `roles` accept [PATCH](https://www.rfc-editor.org/rfc/rfc7644.html#section-3.5.2) operations. Use `add` with an array to append, `replace` with the complete array to overwrite, or `remove` with a path such as `members[value eq "USER-GUID"]` or `roles[value eq "curator"]`. A plain `remove` with no value clears the attribute. PUT replaces the array and clears it when omitted. User responses report direct roles and read-only `groups`. Manage membership through Groups. Nested groups and cross-source memberships are unsupported.

## Identity and access rules

- Directory imports match the exact directory URL and stable [SCIM user ID](https://www.rfc-editor.org/rfc/rfc7643.html#section-3.1). Inbound provisioning uses the returned Jellyfin ID and accepts a unique, immutable `externalId`. Use one provisioning domain per inbound endpoint. The two directions never claim each other's accounts. Assign each person to one source.
- A matching username never links a pre-existing account. A later rename from the same identity preserves the local ID, password, unmanaged permissions and history. Administrators are protected. New accounts receive normal Jellyfin user defaults and a randomly generated password hash. Passwords and administrative roles from the directory are ignored.
- Set a local password through Jellyfin or use an explicit [OAuth subject mapping](OAUTH.md). Automatic binding is off by default. To opt in, set `Scim.OAuthIssuer` to exactly `OAuth.Issuer` **before creating accounts**. Only enable it if the directory ID or chosen attribute is the immutable, case-sensitive OAuth `sub` for that issuer. For inbound provisioning, map that subject to `externalId`. Neither name nor email is used. Existing manual bindings take precedence. Changing the issuer or disabling the source prevents automatic lookup. For previously imported users, use explicit bindings.
- Deactivation revokes existing Jellyfin device tokens. A later active record only clears a suspension applied by SCIM. Local account restrictions and Jellyfin's sign-in checks still apply. Disabling SCIM stops imports and provisioning. It leaves accounts and existing sessions intact.
