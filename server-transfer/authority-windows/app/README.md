# Windows Device Authority

This is the standalone phase-two WPF application. It is manually launched, has no tray process, performs no auto-start registration, and exits when its window closes.

The UI provides root initialization/reset, a fixed ten-minute enrollment window, full enrollment/device/public-key comparison and approval, authorized/online device listing, rename, and revocation. A full reset requires only a working SSH administration connection, so it also works on a replacement PC that does not hold the previous root key. It invokes Windows `ssh.exe` using the user's existing SSH configuration and never opens or copies an SSH private-key file.

Root creation and reset are crash-recoverable: a staged non-exportable key is recorded before SSH changes server state, and retry reuses the same key. The server's initialization command is idempotent for that same public key.

Run after the server is deployed:

```powershell
dotnet run --project D:\Code_Project\file_transfer\server-transfer\authority-windows\app\server-transfer-authority.csproj
```
