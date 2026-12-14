# Local Drop

**Local Drop** is a native Windows (.NET 10 + WPF Fluent UI) desktop application for high-speed, multithreaded file and folder transfers over a local network (LAN) — supporting both **App-to-App P2P** and **Browser / QR Web Share**.

## Key Features

- **Adaptive Multithreaded Transfer Engine** — Splits large files into parallel chunks (`1–16` worker streams, `ArrayPool<byte>`, `RandomAccess` I/O) while pipelining small files concurrently over persistent HTTP/2 Keep-Alive connections.
- **Hybrid Connectivity (P2P + Web/QR)** — Automatic LAN peer discovery via UDP Multicast/Broadcast alongside an embedded Kestrel HTTPS Web Share UI with QR code generation and streaming `.zip` folder downloads.
- **End-to-End Integrity & Security** — Always-on HTTPS (ECDSA P-256 self-signed certs with TOFU peer verification), per-chunk and full-file `SHA-256` verification, optional PIN protection, and trusted-device auto-accept.
- **Session Pause / Resume & Clean Abort** — Pause and resume active transfers without re-sending completed chunks; incomplete `.bls.part` files are automatically cleaned up on cancel or shutdown.
- **Native Windows Fluent UI** — Dark/Light Mica theme, drag-and-drop for files and nested folders, live speed sparkline, real-time per-thread activity grid (`#1..#N`), System Tray background receiver, and optional Windows Explorer context menu (*"Wyślij przez Local Drop"*).

## Tech Stack

- **.NET 10** (`net10.0` / `net10.0-windows`)
- **WPF** + **WPF-UI** (Fluent Design / Mica / System Tray) + **CommunityToolkit.Mvvm** + **QRCoder**
- **ASP.NET Core Kestrel** (embedded HTTPS P2P API & Web Share UI)
- **xUnit** (`BetterLocalSend.Core.Tests` — 40 unit & integration tests)

## Build & Run

```powershell
# Run tests
dotnet test tests/BetterLocalSend.Core.Tests/BetterLocalSend.Core.Tests.csproj -c Release

# Run the app
dotnet run --project src/BetterLocalSend.App/BetterLocalSend.App.csproj -c Release

# Publish self-contained single-file LocalDrop.exe
dotnet publish src/BetterLocalSend.App/BetterLocalSend.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./publish/win-x64
```
