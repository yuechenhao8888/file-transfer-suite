# Windows Authority Library

This library owns the phase-two administration behavior without UI code. It creates a named, non-exportable ECDSA P-256 key in Windows CNG CurrentUser, emits fixed-format device certificates, invokes the built-in `ssh.exe`, and persists only the CNG key name plus connection settings under LocalAppData.

It never reads, copies, or stores an SSH private key. Reset authorization comes from the SSH administration connection and does not require possession of the previous root key. A staged CNG key is retained after an interrupted initialization/reset so retrying uses the same key.
