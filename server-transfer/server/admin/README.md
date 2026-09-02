# Server Admin CLI

SSH-facing administration executable. It operates directly on the same SQLite state and data directory as the host. Public HTTP endpoints intentionally do not expose authority initialization, approval, rename, revocation, or reset operations.

The command groups are `authority init/reset`, `enrollment open/close/list/approve`, and `device list/rename/revoke`. Enrollment is closed by default; `enrollment open` opens one fixed ten-minute window. Binary arguments may be raw DER/signature files, files containing unpadded Base64url, or SSH-safe inline values prefixed by `base64:`. List commands emit JSON for the Windows authority console. Production paths default to `/var/lib/file-transfer/state.db` and `/srv/file-transfer/data`; development paths can be supplied with `--state` and `--data`.
