# Server Transfer Security Formats v1

Integers are unsigned big-endian. Text is UTF-8 without a byte-order mark. Every variable field is encoded as `u32 length || bytes`. Domain labels include the trailing NUL byte shown below so one signed object cannot be interpreted as another.

## Device identifier

`device_id = lowercase_hex(SHA-256(SPKI DER)[0..16])`. Identity and authority keys are ECDSA P-256 SPKI DER keys.

## Canonical enrollment proof

`"file-transfer/enrollment/v1\0" || field(device_name) || field(identity_spki) || field(nonce)`

The nonce is 32 random bytes. The proof is IEEE P1363 fixed-field ECDSA/SHA-256 (64 bytes).

After verifying the proof, the server generates the six-digit comparison code uniformly with a cryptographic RNG. The code is not derived from the client nonce. Approval remains bound to the selected enrollment id, device id, and complete identity public key; the code is only one part of the human comparison.

## Device certificate

The certificate bytes signed by the authority root are:

`"file-transfer/certificate/v1\0" || u16(1) || u64(serial) || 16-byte device_id || i64(issued_at Unix seconds) || field(identity_spki)`

The root signature is IEEE P1363 fixed-field ECDSA/SHA-256. Certificates do not expire. Revocation is server state.

## Session authentication

`"file-transfer/session/v1\0" || u16(1) || 16-byte device_id || 16-byte session_id || 32-byte challenge || i64(server_time Unix seconds)`

The device signs this exact message with its identity key using IEEE P1363 ECDSA/SHA-256. A challenge is single-use and expires after 60 seconds.

## Transfer handshake and content

Temporary ECDH public-key signatures, HKDF labels, AES-GCM nonces, AAD, manifest encryption, and commit encryption are endpoint formats. The server stores these objects opaquely. Endpoint implementations must use the following labels:

- Handshake signature domain: `file-transfer/ephemeral/v1\0`
- HKDF salt domain: `file-transfer/master/v1\0`
- Manifest info: `manifest`
- Content info: `content`
- Commit info: `commit`

AES-256-GCM nonces are `8-byte random task prefix || u32 global chunk index`. Chunk AAD is protocol version, transfer id, sender id, receiver id, chunk index, plaintext length, and total chunk count in the fixed-width order stated in the implementation plan.

The signed endpoint handshake message is:

`"file-transfer/ephemeral/v1\0" || role_u8 || field(ephemeral_p256_spki) || sender_device_id_16 || receiver_device_id_16 || transfer_id_16 || session_nonce_32 || task_nonce_prefix_8`

`role_u8` is `1` for the sender and `2` for the receiver. The receiver copies the sender's session nonce and task nonce prefix into its signed response. Each opaque JSON handshake carries the role, signer device id, ephemeral public key, nonce values, signer device certificate, root signature, and endpoint signature.

The task salt is SHA-256 over `"file-transfer/master/v1\0" || transfer_id || sender_device_id || receiver_device_id || session_nonce`. HKDF-SHA256 first derives a 32-byte master with info `master`, then independently derives 32-byte manifest, content, and commit keys with the labels above.

Manifest and commit ciphertext are `random_nonce_12 || ciphertext || tag_16`. Their AAD values are respectively `"file-transfer/manifest/v1\0" || transfer_id` and `"file-transfer/commit/v1\0" || transfer_id`.
