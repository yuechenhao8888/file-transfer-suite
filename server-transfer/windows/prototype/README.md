# Windows transfer prototype

This WPF phase-four prototype uses the shared Windows library for enrollment, automatic pinned-TLS server sessions, signed ephemeral ECDH, AES-256-GCM file transfer, automatic receive, live transfer speed, pre-transfer file lists, fixed inbox handling, cancellation, and result opening. Interrupted transfers are deleted instead of resumed. It has no auto-start or tray process and exits with its window.

The default server pin is the SPKI SHA-256 of the deployment certificate created for `file.987168.xyz`. Changing the server certificate requires explicitly updating this value in settings.
