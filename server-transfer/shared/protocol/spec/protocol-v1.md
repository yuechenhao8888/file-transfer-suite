# Server Transfer Protocol v1

All REST paths are rooted at `/api/v1`. JSON property names use `camelCase`, identifiers are lowercase hexadecimal, timestamps are UTC ISO 8601, and opaque binary values are unpadded Base64url.

## Limits

- One active transfer server-wide.
- Two distinct authenticated device seats.
- 20 GiB maximum declared plaintext per transfer.
- 8 MiB plaintext chunks; an encrypted chunk may be at most 8 MiB + 16 bytes.
- A transfer expires exactly 24 hours after creation.
- Enrollment requests expire after 10 minutes.
- Enrollment is closed by default, can be opened by SSH administration for ten minutes, and permits at most 10 simultaneous pending requests.
- Heartbeats are sent every 5 seconds. A seat is released after 15 seconds without a heartbeat.

## Authentication

Enrollment creation accepts `deviceName`, `identityPublicKey`, `nonce`, and `proof`. The proof is an ECDSA P-256/SHA-256 signature over the canonical enrollment message described in the security specification. The server generates the six-digit comparison code with a cryptographic RNG; client-controlled fields do not determine it. The response contains the enrollment id, a secret polling credential, expiry, and comparison code. Polling uses `Authorization: Enrollment <credential>`. An approved polling response also contains the device certificate, its root signature, and the authority root public key so the endpoint can validate peer certificates. Expired pending requests are deleted immediately.

Session authentication is a two-step challenge. A successful session response returns a random bearer token. Every protected REST and WebSocket request uses `Authorization: Bearer <token>`; credentials in URL query parameters are never accepted.

All endpoints, including health and enrollment, require HTTPS. The host rejects plaintext HTTP with `HTTPS_REQUIRED`; deployment additionally exposes only the HTTPS Kestrel listener. Native clients pin the server certificate SPKI.

## Transfer lifecycle

Clients automatically keep the receive role while idle and switch to the send role only while starting a transfer. `POST /transfers` is allowed only to the sender and names the current receiver. Creation synchronously removes any previous transfer before the new transfer is committed. Interrupted transfers cannot be resumed.

The sender supplies its signed ephemeral handshake when creating a transfer. The receiver reads it with `GET /transfers/{id}` and returns its signed ephemeral handshake once through `PUT /transfers/{id}/handshake`; a retry is accepted only when the bytes are identical. Both handshake objects remain opaque to the server. Manifest, chunks, and commit are opaque authenticated ciphertext. The server never parses them. Chunk AES-GCM authentication plus authenticated manifest structure, exact byte count, chunk order, and the final commit replace additional full-file content hashes. Commit version 2 contains only the total byte and chunk counts. `POST /transfers/{id}/ack` permanently deletes the transfer after the receiver has verified it. Explicit deletion is allowed to either participant. Once both seats have been occupied, any transition from two occupied seats to one or zero immediately deletes the active transfer and its ciphertext.

## Events

`GET /events` upgrades to a WebSocket. UTF-8 JSON messages have `type`, `occurredAt`, and `data`. Clients send `{ "type": "heartbeat" }`. Server event types are:

`seat.acquired`, `seat.peer_joined`, `seat.peer_left`, `seat.role_conflict`, `server.full`, `transfer.created`, `transfer.handshake`, `chunk.available`, `transfer.committed`, `transfer.replaced`, `transfer.expired`, `transfer.deleted`, and `error`.

## Error envelope

Non-success responses use `{ "code": "INTERNAL_CODE" }`. Clients map internal codes to the short product messages defined in `IMPLEMENTATION_PLAN.md`; server exception text is never returned.

Temporary SQLite lock exhaustion returns HTTP 503 with `STATE_STORE_BUSY`. A task directory that remains undeletable after bounded retries returns `DELETE_FAILED`; no replacement task is created in that case.
