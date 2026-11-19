# Authentication and Authorization Contract

The device service reads its users' identity from Cognito access tokens issued by the lab's user pool to the
`management-dashboard` app client. The dashboard signs users in. The service only checks the token it is sent and
decides what the caller may do.

Everything that only reads is open: it needs no token. Everything that changes the device or its data needs a
signed-in user in a group that allows it. Everything on the wire is JSON with camelCase property names.

## Which Calls Need a Sign-In

| Surface | Needs |
|---|---|
| Every `GET` (`/health`, `/device/**`, `/livefeeds/**`, `/sessions/**`, reaches, intertrial results, `/animals/**`, `/animal/**`) | nothing |
| The hub connection at `/messages`, and every message the server pushes | nothing |
| Hub `StartLiveFeed`, `AddLiveFeedIceCandidate`, `StopLiveFeed` | nothing |
| Hub `RequestCommand` with `GetConfiguration`, `GetStatus` or `GetAnimals` | nothing |
| `POST /device/systemnotes`, `POST /animals/{id}/behaviornotes` | the **write notes** permission |
| `PATCH` or `DELETE` on a single system or behavior note | **write notes** *and* being the note's author, or **manage any note** |
| Hub `RequestCommand` with `EmergencyStop` or `EmergencyResume` | the **emergency commands** permission |
| Hub `RequestCommand` with any other command kind | the **device control** permission |

"Any other command kind" includes `None`, `UserDefined`, the retired acquisition commands, and any kind added
after this document was written. A command kind is closed until it is deliberately classified as a read.

## Sending the Token

Send the Cognito **access token**. An ID token is rejected, even though it comes from the same sign-in.

- **REST:** send `Authorization: Bearer <access token>`.
- **Hub:** give the SignalR client an `accessTokenFactory`. It sends the token in the `Authorization` header on
  negotiate. On the WebSocket and Server-Sent Events transports, which cannot carry headers, it sends the token as
  the `access_token` query parameter instead. The service reads that parameter only on `/messages`.

```typescript
const connection = new HubConnectionBuilder()
    .withUrl(`${deviceUrl}/messages`, { accessTokenFactory: () => auth.getAccessToken() })
    .withAutomaticReconnect()
    .build();
```

Sending a token with a read is harmless. On an open route, a missing, expired or invalid token is ignored and the
request is served as anonymous.

## Groups and Permissions

The service reads two claims: `sub`, the caller's stable id within the pool, and `cognito:groups`. It also checks
that `token_use` is `access`, that `client_id` is the dashboard's app client, and the token's signature, issuer
and expiry.

| Group | Write notes | Emergency commands | Device control | Manage any note |
|---|---|---|---|---|
| Viewer | | | | |
| Technician | ✓ | ✓ | | |
| Researcher | ✓ | ✓ | ✓ | |
| Admin | ✓ | ✓ | ✓ | ✓ |

A user in several groups gets every permission any of those groups grants. Group names are case-sensitive.
A `Viewer` can do nothing an anonymous caller cannot, today.

## Errors

### REST

| Status | Meaning |
|---|---|
| `401 Unauthorized` | No token on a route that needs one, or the token was rejected: expired, an ID token, issued to another app client, signed by the wrong key, or the device has no Cognito configuration. The response carries `WWW-Authenticate: Bearer`. |
| `403 Forbidden` | The token is valid, but the caller's groups do not grant the route's permission, or the caller is not the note's author and may not manage any note. The body is empty. |

### Hub

`RequestCommand` fails with an error whose message ends in one of two fixed codes:

| Message ends with | Meaning |
|---|---|
| `HubException: unauthenticated` | The connection has no signed-in user. |
| `HubException: forbidden` | The connection's user lacks the command's permission. |

```text
An unexpected error occurred invoking 'RequestCommand' on the server. HubException: forbidden
```

A rejected command is never sent to the device and is not echoed to other clients as `CommandRequested`.

## Hub Connections and Identity

- **Identity is fixed when the connection is made.** After signing in or out, stop the connection and start it
  again so it carries the new identity.
- **The server closes a connection when its token expires.** `withAutomaticReconnect()` then reconnects, and the
  reconnect asks `accessTokenFactory` for a fresh token. Anonymous connections never expire.
- **An `unauthenticated` error on a connection you believe is signed in** means the token was rejected when the
  connection was made, typically because it had already expired. Reconnect with a fresh token.

## Notes: Authorship and Admin Actions

Every note payload carries two ids, in the paged logs, in write responses, and inside the live `Animal`
(`behaviorNote`) and `SystemConfiguration` (`systemNote`) models:

```json
{
  "id": 42,
  "body": "Refilled the pellet hopper.",
  "authorId": "8b1f6c5e-2a3d-4e7f-9c10-5d6e7f8a9b0c",
  "adminActionId": null,
  "writtenAt": "2026-11-18T19:02:11.512Z",
  "editedAt": "2026-11-18T19:02:11.512Z"
}
```

- **`authorId`** is the `sub` of the user who created the note. It never changes. It is `null` for notes written
  before sign-in existed.
- **`adminActionId`** is the `sub` of a user who last edited, or deleted, someone else's note using the
  **manage any note** permission. It is `null` when no such action has happened, and is cleared again the next
  time the author edits or deletes the note. An admin editing their own note is just the author, so it stays
  `null`. An edit that leaves the body unchanged neither sets nor clears it.
- **Editing and deleting:** the author may edit and delete their own notes. A caller with **manage any note** may
  edit and delete anyone's. Anyone else gets `403`.
- **Notes with no author** (`authorId: null`) can be edited or deleted only by a caller with **manage any note**.
- **Both fields are ids, not names.** Resolve them to a display name or email centrally, through the dashboard's
  own user lookup.

`NoteChanged` is unchanged: it still carries only the note's identity and the kind of change.

## Devices Without Cognito Configured

A device with no user pool or app client configured still serves every read. It cannot validate any token, so it
treats every caller as anonymous and rejects every write and every protected command with `401` or
`unauthenticated`. It logs a warning at startup.

## Troubleshooting

To see why the device rejects a token, raise the authentication log level in the `api` service's environment:

```yaml
Logging__LogLevel__Microsoft.AspNetCore.Authentication: "Information"
```

The default `Microsoft.AspNetCore: Warning` level hides the handler's reasons. Token contents are never written
to the log.
