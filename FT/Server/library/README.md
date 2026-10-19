# Server Library

Reusable server-only protocol, cryptographic verification, SQLite persistence, seat coordination, event delivery, opaque blob storage, and expiry cleanup.

Inputs are authenticated API commands and opaque encrypted payloads. Outputs are state transitions and protocol events. The library never decrypts endpoint metadata or file content. Limits are 20 GiB declared plaintext, 25 GiB stored ciphertext, two device seats, one task, and 24 hours absolute task lifetime.

Reliability rules: every SQLite connection uses the same five-second busy timeout; seat-state database operations are asynchronous and never run while the in-memory seat lock is held. Download streams permit delete sharing so replacement and expiry can remove a task while a response is finishing, including during Windows development. Directory deletion is retried briefly and then returns the controlled `DELETE_FAILED` code.

Security boundaries: plaintext HTTP is rejected, bearer credentials are accepted only in the `Authorization` header, and enrollment is closed by default. SSH administration opens a fixed ten-minute enrollment window; creation is additionally limited per source IP and to ten simultaneous pending records. The server generates comparison codes independently of client input and expiry cleanup is scheduled at the exact next pending deadline.
