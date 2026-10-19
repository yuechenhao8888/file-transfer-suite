# Server Admin CLI

SSH-facing administration executable. It operates directly on the same SQLite state and data directory as the host. Public HTTP endpoints intentionally do not expose authority initialization, approval, rename, revocation, or reset operations.

The command groups are `authority init/reset`, `enrollment open/close/list/approve`, and `device list/rename/revoke/delete`. Enrollment is closed by default; `enrollment open` opens one fixed ten-minute window. Binary arguments may be raw DER/signature files, files containing unpadded Base64url, or SSH-safe inline values prefixed by `base64:`. List commands emit JSON for the Windows authority console. Production paths default to `/var/lib/file-transfer/state.db` and `/srv/file-transfer/data`; development paths can be supplied with `--state` and `--data`.

`device delete DEVICE_ID` permanently removes a revoked device, related enrollments, authentication challenges, active-session records and transfer data. Active devices must be revoked first. Missing devices can be deleted again to finish cleanup. Unknown devices cannot authenticate with old certificates. This removes application records; it does not erase external backups or system SSH logs.
