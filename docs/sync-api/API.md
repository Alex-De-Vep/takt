# Takt sync API

This guide describes protocol version 1. See [OpenAPI](openapi.json) for the
request and response schemas. The base origin is `PUBLIC_BASE_URL`. Use
lowercase UUIDs, UTF-8 JSON with `Content-Type: application/json`, and
`application/octet-stream` for file bytes.

Authenticated endpoints require `Authorization: Bearer ACCESS_TOKEN`. The
session identifies the owner. Clients do not send local paths or EventKit IDs.

## Accounts and sessions

1. `POST /v1/auth/register` takes `{email,password}` and returns
   `{challengeId,message}`. Passwords must contain 12–128 Unicode characters.
2. `POST /v1/auth/verify-email` takes `{challengeId,code,password}`. The email
   contains a one-time, eight-digit code. The server sets the password only when
   the caller confirms control of the mailbox.
3. `POST /v1/auth/login` takes `{email,password,deviceId,deviceName}` and returns
   `{accessToken,refreshToken,expiresIn,sessionId,user}`. Use a persistent device
   UUID and a name of 1–100 characters.
4. `POST /v1/auth/refresh` takes `{refreshToken}`. When
   `limits.refreshOperationVersion: 1` is advertised, store a random
   `operationId` UUID alongside the token before sending both fields. Reuse
   that pair after a lost response or restart. While the session remains active
   and the replacement token remains unused, a retry receives the same
   replacement token and a valid access token. A late retry after that token
   was used returns HTTP 401. Reusing a consumed token with a different
   operation ID or without it revokes the session. Older clients can perform a
   one-time refresh without an operation ID.
5. `POST /v1/auth/logout` revokes the current session. Use `GET /v1/devices`
   and `DELETE /v1/devices/{sessionId}` to manage devices.

Use `POST /v1/auth/resend-verification` with `{email}` to resend a code.
Password reset uses `POST /v1/auth/password-reset/request` with `{email}` and
`POST /v1/auth/password-reset/confirm` with `{challengeId,code,newPassword}`.
Codes expire after 10 minutes and allow five attempts. Requests to send email
to the same address are limited to one per minute. Reset revokes earlier
sessions and requires a new sign-in.

`DELETE /v1/account` takes `{password}` with an active session. Access is
revoked immediately and the worker removes the account data.

## Initial import

`GET /v1/me` returns `libraryId`. `GET /v1/library` reports `initialized` and
the server `revision`. Ordinary mutations require an initialized library.

- `POST /v1/library/imports` with `{importId}` starts an import for the current
  session. Reusing the ID is safe.
- `POST /v1/library/imports/{id}/mutations` accepts `{mutations:[...]}` with
  `create` operations only, up to 100 operations and 4 MiB per request. Staged
  data is invisible to the live snapshot.
- `POST /v1/library/imports/{id}/commit` applies the import atomically. It
  creates folders before tasks, and tasks before checklist items and attachments.
  An empty import initializes an empty library. Repeating the commit is safe.
- An import cannot replace an initialized library. After confirming with the
  user, fetch the existing snapshot.

## Mutations

`POST /v1/sync/mutations` takes a batch of operations:

```json
{
  "mutations": [{
    "operationId": "11111111-1111-4111-8111-111111111111",
    "libraryId": "22222222-2222-4222-8222-222222222222",
    "deviceId": "33333333-3333-4333-8333-333333333333",
    "entityId": "44444444-4444-4444-8444-444444444444",
    "entityType": "task",
    "kind": "create",
    "changes": {
      "title": {"value":"Sample task", "version":{"physicalMillis":1793880000000,"logicalCounter":0,"deviceId":"33333333-3333-4333-8333-333333333333","operationId":"11111111-1111-4111-8111-111111111111"}},
      "createdAt": {"value":"2026-11-05T12:00:00.000Z", "version":{"physicalMillis":1793880000000,"logicalCounter":0,"deviceId":"33333333-3333-4333-8333-333333333333","operationId":"11111111-1111-4111-8111-111111111111"}},
      "placement": {"value":{"kind":"inbox"}, "version":{"physicalMillis":1793880000000,"logicalCounter":0,"deviceId":"33333333-3333-4333-8333-333333333333","operationId":"11111111-1111-4111-8111-111111111111"}}
    }
  }]
}
```

Replace the example IDs with real IDs. Create version stamps when saving
locally. A stamp can be at most five minutes ahead of server time. On
`clock_skew`, correct the clock estimate and retain the outgoing queue.

Supported entities and fields:

| Entity | Fields |
|---|---|
| `task` | `title`, `description`, `createdAt`, `completedAt`, `focusDay`, `placement`, `deadline`, `planning` |
| `folder` | `name`, `sortOrder` |
| `checklistItem` | `taskId`, `title`, `isCompleted`, `sortOrder` |
| `attachment` | `taskId`, `filename`, `mimeType`, `size`, `sha256` |

Tasks require `title`, `createdAt`, and `placement` at creation. Folders,
checklist items, and attachments require all fields in their row. `createdAt`
and `taskId` are immutable. Create a new attachment to change file contents.

`placement` is `{kind:"inbox"|"week"|"month"}` or `{kind:"folder",folderId:UUID}`.
`deadline` is `null`, `{includesTime:false,date:"YYYY-MM-DD",timeZoneId:"IANA"}`,
or `{includesTime:true,instant:"UTC timestamp",timeZoneId:"IANA"}`. `planning`
is `null` or `{kind:"week"|"month",anchor:"UTC timestamp"}`. `focusDay` is a date
or `null`, and `completedAt` is a UTC timestamp or `null`. Title length is
limited to 16 KiB of UTF-8, description to 1 MiB, and folder name to 80
characters. Values beyond the limits are rejected.

Operations are `create`, `update`, and `delete`. Deletes take `deleteVersion`
in place of `changes`. Compare stamps by
`(physicalMillis,logicalCounter,deviceId,operationId)` using numeric or ASCII
order. Fields merge independently. Send `placement` and `deadline` as complete
values. Repeating an `operationId` returns its previous result. A different
body with the same ID returns `operation_reused`.

The batch returns `{results:[...]}` with `applied`, `deleted`, or `rejected`
for each operation. Success includes the current `entity`. Rejections include
a stable error code. On HTTP 503, retry using the same operation IDs.
Idempotency results are retained for 90 days.

Deletion takes precedence over edits and recreation with the same UUID.
Deleting a task deletes its children. Deleting a folder moves its tasks to
Inbox. A late reference to a deleted folder resolves to Inbox as well. The
normalization preserves the placement stamp so a concurrent move to another
folder converges. For equal field versions, use the value with the higher
server revision. Preserve a newer pending local version until the server
resolves it.

## Snapshots and changes

`GET /v1/sync/snapshot` returns
`{protocolVersion,libraryId,cursor,initialized,entities}` from a consistent
transaction. Entities have `{id,type,fields,versions,deleted,revision}`.
Attachments also include `fileReady` in snapshots.

`GET /v1/sync/changes?cursor=...` returns
`{libraryId,changes:[{revision,entity}],nextCursor,hasMore}`. Cursors and
revisions are decimal strings. Each page holds up to 100 entries. Save changes
and the new cursor in one local transaction and repeat while `hasMore=true`.

Changes are ordered by library commit. On `cursor_expired` (HTTP 410), fetch
a new snapshot, retain the pending queue, and replay its local effects.
Deletion markers outlive the change log.

## Files

1. Create a task and an attachment via sync mutations. Supply the SHA-256 as
   64 lowercase hexadecimal digits. An attachment without bytes has
   `fileReady=false`. The creation response can omit this field.
2. `POST /v1/attachments/{id}/uploads` with `{uploadId}` returns
   `{uploadId,ready,partBytes}`. The server may immediately return `ready=true`
   if the account already has those bytes.
3. `GET /v1/uploads/{id}` returns received parts and the expiry time.
4. `PUT /v1/uploads/{id}/parts/{index}` takes raw bytes. Use zero-based indexes
   and 8 MiB per part except for the final remainder. Repeating identical bytes
   is safe. Different bytes return `part_mismatch`.
5. `POST /v1/uploads/{id}/complete` verifies the file. For empty files, call
   complete without sending any parts. Completion is idempotent.
6. `GET /v1/attachments/{id}/content` returns bytes with `Content-Disposition`
   and `X-Content-SHA256`. Verify the hash before placing the file in the cache.

Upload sessions expire after 24 hours. The default file limit is 100 MiB and
the default account quota is 1 GiB. Deduplication is scoped to the account.
`GET /v1/storage` reports active bytes, reservations, and retained deleted
objects. Uploads can resume by part. Downloads restart from the beginning.

## Readiness and errors

`/health/live` checks the process. `/health/ready` checks the database, file
storage, and maintenance mode. `/v1/config` reports limits and server time.

Error responses have `{error:{code,message,requestId}}`. Branch on `code`.
HTTP 429 responses include `Retry-After` and `error.retryAfterSeconds` based
on the longest remaining active limit. A `busy` error indicates that hash
workers are temporarily occupied.

Authenticated limits are scoped to the account and refresh limits to the
session. Public limits use the client IP from the explicitly trusted proxy
chain. Email and sign-in limits by address also apply. IP addresses are not
identity credentials.

OpenAPI defines schemas per entity and field. The type of
`Mutation.changes.value` depends on the entity and field. Invalid individual
operations return errors in `results`. A deletion marker for an unknown UUID
can have empty `fields`.

## Folder labels

When `GET /v1/config` advertises `limits.folderLabelsVersion: 1`, the authenticated
`GET /v1/folder-labels` endpoint returns `{revision,state}` for the current library.
The initial revision is `null`. The state has `labels` entries with
`{id,folderId,name,rgb}` and `assignments` entries with `{kind,targetId,labelIds}`.
Assignment kinds are `task` and `note`. RGB is a 24-bit integer.

`PUT /v1/folder-labels` accepts `{baseRevision,state}` and returns the saved snapshot.
A repeated write of identical content returns the same revision. A stale revision
returns HTTP 409 with `folder_labels_conflict`. Read the current snapshot, merge
local changes against the last acknowledged snapshot, and retry. Assignments
refer to card IDs and are independent of current placement. Deleting a label
removes all its assignments as part of the same write.

## Live sync changes

When `GET /v1/config` returns `limits.noteEventsVersion: 1`, authenticated clients
can open `GET /v1/notes/events` with the same bearer token as the notes API.
The `text/event-stream` response sends `ready` when the subscription is active
and `notes.changed` after a changed note commits in the same library from
another session. When `limits.taskEventsVersion: 1` is also advertised, the
same stream sends `tasks.changed` after a committed change to a task, folder,
checklist item or attachment. A committed label update sends
`folder-labels.changed` when `limits.folderLabelsVersion: 1` is advertised.
The payload of each event is an empty JSON object.
Keep-alive comments carry no changes. Configure reverse proxies to flush
streamed chunks and allow idle periods longer than 10 seconds.

Clients should catch up on each `ready`. Use the note index after
`notes.changed` and `GET /v1/sync/changes` with the current task cursor after
`tasks.changed`, and read the label snapshot after `folder-labels.changed`.
Events are not replayed. On disconnect, resume periodic
checks and reconnect with backoff. A stream closes on token expiry or
session revocation. Only one connection per session is kept open.

## Support requests

`POST /v1/support/requests` requires a bearer token. Send a UUID `submissionId`,
`message` (1–4000 characters), `platform` (`android`, `macos`, or `windows`),
`appVersion`, `appBuild`, `osVersion`, and an ISO 8601 `deviceTime` with offset.
Clients can include `subject` (1–120 characters) and `replyEmail` (one email
address). The subject follows the request code in the email subject, and
`replyEmail` sets its `Reply-To` header. The account email is the contact address
when `replyEmail` is omitted.
The response includes the shared `code` (for example, `TAKT-000184`) and
`receivedAt` in UTC. This confirms that the server accepted the request and
queued the email.

Retry a lost response with the same UUID and fields. The server returns the
same receipt for that account. Reusing the UUID with different fields returns
409. New requests are limited to five per account per hour. Support mail is
delivered to the mailbox configured in `MAIL_FROM`, which also sends verification
emails. If `MAIL_FROM` does not identify a single mailbox, new requests return
503 with `support_unavailable`.
