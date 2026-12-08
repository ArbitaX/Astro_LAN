# Astro LAN

Make your virtual LAN: play LAN games with friends over the internet, on Windows, Linux and Android together.

What changed in each version: [CHANGELOG.md](CHANGELOG.md) (also shown on each [release](https://github.com/ArbitaX/Astro_LAN/releases)).

## Features

- **Invite codes, no server needed:** one player creates an invite code, the friend pastes it and sends back a reply code. Rooms with a login and password work through the signaling server.
- **Encrypted peer-to-peer:** every peer has its own identity key; traffic and chat go directly between players, encrypted with ChaCha20-Poly1305.
- **Virtual network (TUN):** each player gets a stable `10.77.x.x` address, and broadcasts on the game discovery ports you list reach the other players. On Android it is a VPN that carries only `10.77.0.0/16`.
- **Through NATs:** candidates are raced in parallel (local addresses, STUN), and a friend whose NAT gives every destination its own port (mobile networks) is reached at the address its packets really come from. Two such NATs on both sides still need a relay, which Astro LAN does not have yet.
- **Room chat and profiles:** nicknames and avatars are shared over the encrypted session.
- **Lobby size and ping** beside the connection ring: the average round trip to the connected players, measured every few seconds.
- **Updates:** *Check updates* installs them on Windows; on Android it downloads the APK and opens the system installer; Linux opens the download page.
- **Appearance:** Ukrainian and English, dark and light themes; on Linux and Android also your own wallpaper and accent, background and card colours.

## Install

- **Windows 10/11:** download `AstroLAN-Setup-<version>-win-x64.exe` from [Releases](https://github.com/ArbitaX/Astro_LAN/releases/latest). Later updates install from the app's *Check updates* button.
- **Debian / Ubuntu / Linux Mint (x64):** download `astrolan_<version>_amd64.deb` from [Releases](https://github.com/ArbitaX/Astro_LAN/releases/latest), then:

  ```bash
  sudo apt install ./astrolan_<version>_amd64.deb
  astrolan
  ```

  The package grants the network component `CAP_NET_ADMIN`, so the virtual network (TUN) works without running the app as root. Windows and Linux users can play together.
- **Bazzite / Fedora Atomic / SteamOS / any x64 Linux:** download `astrolan_<version>_linux-x64.tar.gz`, then:

  ```bash
  tar -xzf astrolan_<version>_linux-x64.tar.gz
  cd astrolan_<version>_linux-x64
  ./install.sh
  ```

  It installs for your user only (`~/.local/share/astrolan`): no `rpm-ostree`, no reboot. A menu entry appears in GNOME/KDE, and it asks once for your password to allow the virtual network. Remove it with `./uninstall.sh`.
- **Android 8+ (arm64 or x86_64):** download `AstroLAN-<version>-android.apk` from [Releases](https://github.com/ArbitaX/Astro_LAN/releases/latest), open it and allow installing from that app. Android asks once to allow Astro LAN as a VPN when you turn on the virtual network. Later updates install from the app's *Check updates* button. Releases are signed with one permanent key; a test build signed with another key must be uninstalled once first.

## Project layout

- `src/` — shared core (crypto, UDP transport, daemon, TUN: Wintun on Windows, `/dev/net/tun` on Linux) and the Windows WPF app.
- `src/AstroLan.App` — the Avalonia interface shared by the Linux and Android apps (main view, settings, dialogs, themes). Platform differences go through `IAppPlatform`.
- `linux/AstroLan.Linux.UI` — the Linux desktop app: a window around `AstroLan.App`, the daemon as a separate process, `pkexec` for `CAP_NET_ADMIN`. It shares settings and translations with the Windows app.
- `android/AstroLan.Android` — the Android app: the daemon runs inside the app, the virtual network is a `VpnService` interface, updates go through the system installer.
- `linux/packaging` — `.deb` build script, desktop entry and post-install script.
- `Directory.Build.props` — every project lists its own project references (see *Linux development* below).
- `CHANGELOG.md` — changes per version; the release workflow takes each release's notes from it.
- `tests/linux` — end-to-end Linux tests run by GitHub Actions (two daemons in network namespaces connect with invite codes and ping each other over TUN).

## Current runnable pieces

- `Arsto LAN.exe` is the original C++ stub and exits immediately.
- `AstroLan.SignalingServer` is the WebSocket rendezvous server.
- `AstroLan.Daemon` binds UDP sockets, publishes local candidates, optionally discovers server-reflexive candidates with STUN, and races the available trusted UDP candidates in parallel, keeping the first authenticated session.
- `AstroLan.UI` is a Windows WPF desktop shell for creating or joining password-protected rooms, configuring the daemon, and starting/stopping it. Room passwords are cleared from the UI after successful authentication; daemon output streams into the activity panel.
- The signaling server exposes rate-limited `/rooms/create` and `/rooms/join` endpoints. Room passwords are stored as salted PBKDF2 hashes in `%LOCALAPPDATA%\AstroLan\rooms.json` (override with `ASTROLAN_ROOM_STORE_PATH`). It issues a room-scoped ticket to the daemon; remote room login must use HTTPS/WSS.
- `PeerTrustStore` persists manually approved peer-ID/fingerprint pairs in `%LOCALAPPDATA%\AstroLan\trusted-peers.json`. Pass `--trust-peer <peer-id>=<fingerprint>` after verifying the remote fingerprint; `--trust-store <file>` selects another store. The daemon attempts direct sessions only for pinned identities.
- Connected peers measure the round-trip time with small encrypted probes every 3 seconds; the daemon prints `Peer ping: <peer-id>|<ms>` for the UI. Versions before 0.1.4 ignore the probes, so they still connect and only show no ping.
- `AstroLan.Transport` provides the signed ECDH handshake, ChaCha20-Poly1305 sessions, encrypted 15-second UDP keepalives, `UdpPeerHub` (one receive loop per UDP socket with endpoint dispatch), and `PeerMesh` routing.
- On Windows, `--tun-ip <ipv4/prefix>` activates Wintun and routes IPv4 packets through `PeerMesh`. Supply one `--peer-ip <peer-id>=<ipv4>` for each remote peer. Run elevated; the address and connected route are temporary and are removed at shutdown. Use `--discovery-port <udp-port>` for each game's UDP discovery port that should receive virtual subnet broadcasts. Without this option, broadcasts are dropped. No default gateway is installed.
- The current TUN path is IPv4 only. There is no relay fallback yet, and direct connections can fail behind symmetric NAT or restrictive firewalls. Each peer needs a matching virtual subnet and unique IP configuration. Use an isolated subnet that does not overlap with the computers' physical LANs.
- `WindowsTunAddressLease` can temporarily assign an IPv4 address/prefix to a Wintun interface using `netsh` with no default gateway, and removes that address on disposal. Run the daemon elevated when this is used.

The project includes the official signed Wintun 0.14.1 AMD64 DLL at `src/AstroLan.Tun/runtimes/win-x64/native/wintun.dll`. Its release archive SHA-256 was verified against the value published by [wintun.net](https://www.wintun.net/); the DLL's SHA-256 is `e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce`. The prebuilt-binary license is in `src/AstroLan.Tun/WINTUN-LICENSE.txt`.

## Desktop UI

Build and launch the desktop UI from Rider by selecting `AstroLan.UI`, or run it with:

```powershell
dotnet run --project src\AstroLan.UI
```

To create a room, enter a 3-32 character login and a password of at least 12 characters, then choose **Create room**. Give the other participant the same login and password; on their UI they choose **Join room**. The assigned Network ID is generated by the server and filled in automatically. Each participant still needs to pin the other peer's fingerprint before a direct secure peer connection is allowed. For remote servers use a `wss://` address; credentials are not sent over remote plain HTTP.

For TUN mode, start Rider or the UI as Administrator. Enter one peer virtual IP per line when Wintun is enabled. The UI build copies the daemon and Wintun runtime files into its output directory.

## Linux development

Open `Astro LAN.slnx` in Rider and run the `AstroLan.Linux.UI` configuration. The build copies the daemon into `bin/<configuration>/net10.0/daemon`.

- **Virtual network:** the daemon needs `CAP_NET_ADMIN` for `/dev/net/tun`. `install.sh` and the `.deb` grant it; a build run from the IDE is replaced on every build and has none. When TUN start fails for that reason, the app offers to grant it through `pkexec` (it asks for your password) and restarts the network.
- **Dock icon:** GNOME and KDE take it from a `.desktop` file that matches the window class `astrolan`. A copy that is not installed registers a hidden `~/.local/share/applications/astrolan-local.desktop` for itself and removes it once the app is installed.
- **Bazzite, Fedora Atomic and other systems where `/home` is a link to `/var/home`:** Rider opens the solution under `/home`, while a terminal resolves `/var/home`. Mixing the two in one working copy breaks Rider's build (`MSB3202 ../../../../../../var/home/...csproj was not found`, or `CS0006 ref/*.dll could not be found`). Build in Rider, or publish from a terminal into a separate output directory. `Directory.Build.props` disables transitive project references, so the broken paths Rider may write into `obj/project.assets.json` are not used.
- The Windows app (`AstroLan.UI`, WPF) also builds on Linux (`EnableWindowsTargeting`), but runs only on Windows.

## Android development

Needs JDK 17, the Android SDK (platform 36, build-tools) and the .NET workload: `dotnet workload install android`. Build a
test APK (signed with the local debug key) with:

```bash
dotnet publish android/AstroLan.Android/AstroLan.Android.csproj -c Release -f net10.0-android \
  -p:AndroidSdkDirectory=$HOME/Android/Sdk -p:JavaSdkDirectory=<jdk-17>
```

A Release build embeds the app's code in the APK; a Debug build expects the IDE to deploy it, so its APK cannot be
installed by hand. On Xiaomi phones, `adb install` also needs *Install via USB* in the developer options. An Android
emulator on Linux may need `-gpu host` to start. The release workflow signs the APK with the permanent key from the
`ANDROID_KEYSTORE_BASE64` / `ANDROID_KEYSTORE_PASSWORD` repository secrets.

## Local signaling check

Start the server in one PowerShell terminal:

```powershell
$env:ASTROLAN_SIGNALING_TOKEN = 'local-development-token-32bytes-minimum'
$env:ASPNETCORE_URLS = 'http://localhost:5080'
dotnet run --project server\AstroLan.SignalingServer
```

In two more terminals, set the same token and start two peers with different IDs:

```powershell
$env:ASTROLAN_SIGNALING_TOKEN = 'local-development-token-32bytes-minimum'
dotnet run --project src\AstroLan.Daemon -- --signal ws://localhost:5080/signal --network test --peer-id 101
```

```powershell
$env:ASTROLAN_SIGNALING_TOKEN = 'local-development-token-32bytes-minimum'
dotnet run --project src\AstroLan.Daemon -- --signal ws://localhost:5080/signal --network test --peer-id 102
```

Each daemon should report the other peer and publish its local UDP candidates. STUN accepts numeric endpoints and DNS names; the UI defaults to `stun.l.google.com:19302`. The daemon resolves the host, sends RFC 8489 Binding requests over the already-bound UDP socket, and publishes any mapped address as a server-reflexive candidate. If DNS or STUN is unavailable, startup continues with host candidates. STUN reveals a mapped endpoint but does not guarantee direct connectivity through symmetric NAT.

The first run creates a stable local identity. Later runs reuse it and print the same fingerprint. Do not delete the identity file if you need to keep this peer identity. Peer public keys are relayed by the signaling server, so compare fingerprints through a trusted separate channel; receiving a key over signaling alone does not prove who owns it.

To pin another peer after comparing its fingerprint with that peer's owner, pass the following option on daemon startup (replace the ID and fingerprint with the values shown by that peer):

```powershell
--trust-peer 102=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef
```

The pin is saved locally and checked whenever signaling reports that peer ID. A peer ID presenting a different key remains `UNTRUSTED` until the stored pin is deliberately updated. For two peers to authenticate, each side must pin the other side's peer ID and fingerprint. Once pinned candidates are exchanged, the daemon sends signed handshake offers over UDP with retries and reports whether a direct candidate succeeded.

To activate the virtual IPv4 LAN, run each daemon elevated and choose unique addresses in the same unused subnet. Example for peer 101:

```powershell
dotnet run --project src\AstroLan.Daemon -- --signal ws://localhost:5080/signal --network test --peer-id 101 --trust-peer 102=PASTE_PEER_102_FINGERPRINT --tun-ip 10.77.0.101/24 --peer-ip 102=10.77.0.102
```

On peer 102, use `--peer-id 102`, pin peer 101's fingerprint, set `--tun-ip 10.77.0.102/24`, and map `--peer-ip 101=10.77.0.101`. Replace `PASTE_PEER_102_FINGERPRINT` with the 64-character value printed by peer 102. Replace the sample subnet with one that does not overlap either machine's physical LAN. Add `--discovery-port 12345` for each UDP port the game actually uses for LAN discovery. For remote machines, use a reachable WSS signaling URL and add `--stun stun.l.google.com:19302` (or another STUN endpoint). STUN does not guarantee traversal through symmetric NAT.

The server accepts non-TLS WebSockets only from loopback addresses. For remote use, host it behind HTTPS/WSS and use a strong shared join token. The join token is a development network credential, not a substitute for peer identity key verification.
