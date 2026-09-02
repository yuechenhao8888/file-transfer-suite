# Server Host

Standalone ASP.NET Core .NET 10 host exposing the phase-one REST and WebSocket API. Configuration is read from the `FileTransfer` section. Development defaults keep state below the project directory; production paths are supplied by systemd in deployment phase 3.
