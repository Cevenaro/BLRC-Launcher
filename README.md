# BLRC Launcher & Client Update Server v1.40

**Version:** `BLRC Launcher 1.40 v1.1.0 BETA` (the live version is `v1.0.7`)

Self-hostable .NET 9 suite for **Blacklight: Retribution v1.40**, consisting of:
- **`BLRC Launcher.exe`** — standalone Windows WPF player launcher that verifies untouched stock v1.40 `BLR.exe`, validates Ed25519-signed release manifests, downloads only missing/outdated SHA-256 delta blobs, launches the game against your chosen Main Server, and runs the native C# P2P match helper.
- **`BlrClientUpdate.P2P`** — native C# P2P player-hosted server helper (strict W^X headless `BLR.exe` host, mutually authenticated named pipe token handoff, local XXTEA PWAPI shim, and side-by-side SHA-256-verified `libjuice` ICE/STUN/TURN transport).
- **`BlrClientUpdate.Server`** — dual-port ASP.NET Core client patch server with an embedded Admin Web UI (`:5020`) and a read-only Public Player API (`:5120`).
- **`BlrClientUpdate.Cli`** — operator publisher CLI for offline Ed25519 key generation, `Live` tree scanning, deduplicated blob uploads, manifest signing, and instant rollback.
- **`BlrClientUpdate.Protocol`** — shared Ed25519/SHA-256 verification, allowlist rules, and stock `BLR.exe` pinning library.

> **Pre-Configured & Modifiable Defaults:** The launcher ships pre-configured for the community update server (`https://client-updates-r2.blr-au.com`, in the beta launcher `https://client-updates-beta.blr-au.com`, publisher key fingerprint `9ded:5678:4082:b209:7b18:ed58:9733:bcef`) and Main Server `US / AU (au-main.blr-au.com)` alongside `Localhost (127.0.0.1)`. Every setting — Update URL, Publisher Public Key, and Game Servers — can be changed at any time in the launcher under **Settings**, in `launcher.json` (or edited in `LauncherSettingsService.cs` before compiling your own build).

---

## Architecture & Security Model

| Surface | Default Port | Exposure | Description |
|---|---|---|---|
| **Admin UI & Publisher API** | `5020` | Loopback / VPN / IP-restricted | First-run owner bootstrap, dark Web UI, publisher key registry, `blrcu_` bearer tokens, blob uploads, release publish & rollback, audit log. Guarded by raw-socket `BLR_CU_ADMIN_ALLOWED_IPS`. |
| **Public Player API** | `5120` | Read-only (behind Tunnel / TLS proxy) | Strictly `GET /v1/health`, `GET /v1/manifest`, and `GET /v1/blobs/<sha256>` (only blobs referenced by a published release; immutable `ETag` + `304`). Rate-limited with CIDR `BLR_CU_TRUSTED_PROXIES`. |

- **Ed25519 Manifest Signing:** Private signing keys remain on the operator's workstation (or in-browser RAM via WebCrypto); the server only stores registered 32-byte public keys and rejects unsigned or tampered manifests.
- **Content-Addressed SHA-256 Delta Blobs:** Both CLI pushes and player updates skip unchanged files and stream only missing/outdated blobs atomically via `.partial` files after a pre-flight file-lock check.
- **Stock v1.40 `BLR.exe` Pinning:** The launcher verifies `Binaries/Win32/BLR.exe` (`20,518,400` bytes, SHA-256 `4032ed1c45e717757a280e4cfe2408bb0c4e366676b785f0ffd177c3054c13a5`) before saving settings, applying patches, or launching.
- **Strict Client File Allowlist:** Permits `Binaries/Win32/dinput8.dll`, `Binaries/Win32/blr.ini` (`if_missing` by default so player edits are preserved), `FoxGame/DLC/**`, `FoxGame/Localization/INT/FoxGameContent_DLC_*.int`, and `FoxGame/CookedPCConsole/SB_DLC_*.bnk`. Hard-refuses `BLR.exe`, `config.bin`, `*.before-*`, and path traversal.

---

## Quick Start (Update Server)

### Option A — Docker Compose (Recommended)

```bash
docker compose up -d --build
docker logs blr-client-update
```

- Admin Web UI: `http://127.0.0.1:5020` (copy the one-time 8-character first-run setup code from `docker logs blr-client-update`).
- Public Player API: `http://127.0.0.1:5120/v1/health`.
- For internet deployment on a Linux VM with Cloudflare Tunnel or Nginx TLS, copy `.env.oci.example` to `.env`, review `deploy/cloudflared-ingress.example.yml` or `deploy/oci-nginx.example.conf`, and optionally run `docker compose --profile tunnel up -d`.
- **Admin `:5020` Remote Access:** Keep `BLR_CU_ADMIN_BIND=127.0.0.1` (the safe default) and access Admin remotely via SSH port-forwarding (`ssh -N -L 5020:127.0.0.1:5020 ubuntu@<vm-ip>`) or WireGuard (`wg0`) so passwords, session cookies, and `blrcu_` bearer tokens never traverse the public internet in cleartext. Never expose port `5020` through a public tunnel or reverse proxy.

### Option B — Native .NET 9 SDK

Requires **.NET 9.0 SDK**.

```bash
dotnet run --project src/BlrClientUpdate.Server/BlrClientUpdate.Server.csproj
```

---

## Generating Keys & Publishing a Client Release

1. **Generate an operator Ed25519 signing keypair** (saved to `~/.blr-client-update/publisher-key.json`; the private seed is never printed):
   ```bash
   dotnet run --project src/BlrClientUpdate.Cli -- keygen
   ```
2. **Bootstrap Admin & register your public key:**
   - Open `http://127.0.0.1:5020` and complete first-run setup using the setup code logged by the server.
   - Open **Publishers & Tokens**, paste the Base64 `Public key` printed by `keygen` (or import `publisher-key.json` — only `public_key` is read), and register it.
   - Create a `publish`-scoped CLI bearer token (`blrcu_...`).
3. **Save your server profile and push a `Live`-relative patch directory** (prefer setting `BLR_CU_TOKEN` in your shell environment rather than passing `--token` on the command line so the bearer token is not saved in shell history):
   ```bash
   # Bash / zsh:   export BLR_CU_TOKEN="<blrcu_token>"
   # PowerShell:   $env:BLR_CU_TOKEN = "<blrcu_token>"
   dotnet run --project src/BlrClientUpdate.Cli -- add-server local http://127.0.0.1:5020 --default
   dotnet run --project src/BlrClientUpdate.Cli -- push --live ./path/to/patches-live --notes "Initial v1.40 patch"
   ```
   *(Passing `--token <blrcu_token>` directly is also supported for non-interactive automation.)*
4. **Inspect or roll back releases at any time:**
   ```bash
   dotnet run --project src/BlrClientUpdate.Cli -- status
   dotnet run --project src/BlrClientUpdate.Cli -- activate v140-build-v1.0.1
   ```

---

## Publishing a Map Mod

`mod-push` signs a map that the SDK baked for v1.40 and uploads its files to a Cloudflare R2 bucket as `files/<sha256>`.
It refuses packages with script code, weapons, characters or menus. The rules are in `src/BlrClientUpdate.Protocol/MapPackageRules.txt`.
Create an R2 API token with write access to this bucket only, and set it in the shell:

```bash
export BLR_CU_R2_URL="https://<account id>.r2.cloudflarestorage.com/<bucket>"
export BLR_CU_R2_KEY_ID="<access key id>" BLR_CU_R2_SECRET="<secret access key>"
dotnet run --project src/BlrClientUpdate.Cli -- mod-push --folder ./CrossroadsDLC --id crossroads --name Crossroads --version 1.0.0 --author "<player name>" --key <map key file>
```

Then run `tools/admin.py mod-add crossroads.signed.json <login of the author>` on the main server. The main server, the
nodes and the launcher accept a mod only with a signature of a pinned map key, and check the SHA-256 of every file. The map key is not the
publisher key of the game updates. Make one with `keygen --out <map key file>`, then put its public key into
`DefaultMapPublicKeys` (`LauncherSettingsService.cs`), `[mods] publisher_keys` of the main server and the nodes' config.

- `--zip <file>` takes the .zip file of one map instead of a folder. Files that do not belong to a map are left out.
- `--check` only checks the map. It needs no key and uploads nothing.
- Exit code 1: the map or its details are refused, and the error says why. Exit code 2: anything else, such as the key or R2.

For a server without .NET, build one file:
`dotnet publish src/BlrClientUpdate.Cli -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o out`

---

## Building `BLRC Launcher.exe` (Windows x64)

Requires **.NET 9.0 SDK on Windows** (WPF target `net9.0-windows`), and Python and git for the server behind [Localhost](#localhost).

1. *(Optional — bake your own defaults)* Before building a binary for your community, edit `src/BlrClientUpdate.Launcher/LauncherSettingsService.cs`:
   - `LiveUpdateUrl` and `BetaUpdateUrl` — your public HTTPS update endpoints (e.g. `https://updates.example.com`)
   - `LauncherReleasesUrl` in `BlrClientUpdate.Launcher.csproj` — the GitHub releases the launcher updates itself from. Put your own repository here.
   - `DefaultPublisherPublicKey` & `DefaultPublisherKeyFingerprint` — from `dotnet run --project src/BlrClientUpdate.Cli -- pubkey`
   - `DefaultSelectedServerName` & `GetDefaultServers()` — your Main Server host(s)
   *(Players can also configure all of these at runtime under **Settings**, saved beside the exe in `launcher.json`.)*
2. Build the uncompressed single-file executable:
   ```powershell
   .\build-launcher.ps1
   ```
   Output: `dist\BLRC Launcher.exe` (one standalone file, uncompressed overlay, strict W^X, `launcher.json` stored beside the `.exe`).

---

## Community Login and Mods

The launcher works without a login. The **Mods** tab has the mods of the community site and the login:

- **Log in with browser** opens the site and waits on `http://127.0.0.1:<free port>/callback` for a one-time code (PKCE). The launcher holds no password and no built-in secret. It keeps the login in `%LOCALAPPDATA%\BLRC\community.dat`, which only that Windows user can decrypt.
- **Mods** lists what `GET /api/mods` returns. Each mod opens its page on the site. The launcher does not install mods.
- **Straight into the game:** for a member with a linked game account, PLAY gives `dinput8.dll` a renewable login for `au-main.blr-au.com` (`%LOCALAPPDATA%\BLRC\logins.dat`, encrypted the same way) and starts the game with `-autologin`. The site gets only the hash of that login. When anything fails, the game starts with its own login screen. Logging out in the launcher also ends that login on the game server.

The addresses are in `CommunityService.cs`.

---

## Community Node

The **Community Node** tab installs the [BLRC Community Node](https://github.com/Cevenaro/BLRC-Community-Node) as a Windows service, so that a player can host dedicated game servers. The launcher helps with the first setup, shows whether the node runs, and opens the node's own browser app. Everything else, such as maps, game servers and bans, is done there.

- **Download:** the newest release of that repository that has `blrc-community-node-windows.zip`. The launcher compares it with the SHA-256 that GitHub lists. `NodeReleasesUrl` in `BlrClientUpdate.Launcher.csproj` is the address.
- **Install:** the launcher starts itself once more with administrator rights (`--node-setup`). That part unpacks the node to `C:\Program Files\BLRC\Community Node`, and the node then copies the server files of the game and registers the service `BLRCCommunityNode` with its own low-privilege account. The launcher itself keeps running without administrator rights, and may start and stop the service.
- **First setup:** the owner login of the node, its name, region, public host and number of game servers, and onboarding with the Main Server under **Play on**. The public host is filled in by asking `stun.cloudflare.com`.
- **Ports:** by default the host forwards UDP 7777 to 7790 and UDP 8999 in the router. The browser app is only reachable on the PC itself.
- **NAT traversal:** the host can choose it instead, in the first setup or later with the node's owner login. Players then connect through their own launcher, like in a match hosted by a player, so they need it open. It needs node v1.11 and a Main Server that supports it. Some strict routers and mobile networks can't connect, because there is no relay.
- **Ping with NAT traversal:** the player's launcher measures the real way to each such node after the login in the game, and again after 5 minutes, and answers the in-game server list with it. The list shows 2000 until the ping is known, or when there is no direct way to the node. Matches that players host still show the ping to the nearest relay.
- **Custom maps:** the node finds map packs by itself. While the launcher is open, it copies the maps of the player's game to the node, without textures and sounds: the downloads of the Mods tab, also a new version of one, and map folders in the game's DLC folder that the node does not have. Uninstalling a map in the Mods tab leaves the node's copy, because a server may use it.
- **Uninstall** removes the service, the program, the server files, the login and the settings. A checkbox keeps the login, settings and approval.
- **Start over:** **Reset login** makes a new owner login and keeps the rest. **Clear settings** goes back to the first setup, with a new key that Main Server has to approve.

---

## Localhost

With **Localhost** under **Play on**, a player tries maps and loadouts without an account and without a Main Server. The launcher starts a small one itself: [BLRC-Main-Server-v1.40](https://github.com/Cevenaro/BLRC-Main-Server-v1.40) with its own Python, which `local-main/package.py` packs into the launcher. `local-main/local_main.py` holds what is different on Localhost.

- **Login:** any name and password. The password is not checked or saved. Every item is unlocked, and profile and loadouts are kept in `%LOCALAPPDATA%\BLRC\LocalMain\data`.
- **Only this PC:** the game uses `127.0.1.1`, ports 9000 to 9003, and a node uses `127.0.0.1:9010`. Nothing listens on the network.
- **Servers in the browser:** the ones of a Community Node on this PC whose Main Server is `127.0.0.1`, also with maps that are not approved (needs a node newer than v1.11). A node that was set up for another Main Server is switched in its browser app, under Settings.
- **Your own Main Server:** when one already runs on this PC, the launcher uses that one and starts nothing.
- **Start and stop:** PLAY starts the server by itself. **Start Services** and **Stop Services** under the server list do it by hand. Closing the launcher stops it too, and asks first while the game runs on it.

---

## Publishing a Launcher Release

Pushing a `v*` tag runs `.github/workflows/release.yml`. The workflow runs the tests, builds the launcher with `build-launcher.ps1`, and publishes a GitHub release with `BLRC-Launcher.exe` (or `BLRC-Launcher-BETA.exe`), `SHA256SUMS.txt`, the install steps and the checksum.

1. Make the change on a branch from `beta` and open a pull request into `beta`. In the same pull request, raise the version in `Directory.Build.props`, the only place that holds it: `1.1.0-beta.1` becomes `1.1.0-beta.2`. Merge it when both checks are green.
2. Tag the merged commit with the same version and push the tag. The tag message becomes the highlights. Without one, the highlights are the list of merged pull requests.
   ```bash
   git checkout beta && git pull
   git tag -a v1.1.0-beta.2 -m "Fixes the server list"
   git push origin v1.1.0-beta.2
   ```
3. Check the [Releases](https://github.com/Cevenaro/BLRC-Launcher/releases) page after the workflow has finished. The workflow publishes nothing when a test fails or the tag does not match the version.

Don't use GitHub's **Draft a new release** button. The workflow creates the release, and fails when there already is one.

Launchers that are already installed offer the new version at their next start, see [Updating the Launcher Itself](#updating-the-launcher-itself).

A version with `-beta.N` is published as a pre-release. GitHub never shows a pre-release as the latest release, so the download links of players stay on the live version.

Pull requests into `beta`, and pushes to it, build the launcher and run all tests on Windows without publishing anything. The program is attached to the workflow run.

---

## The Beta Launcher

The version decides what is built. `1.1.0-beta.1` builds the beta launcher, `1.1.0` the live one:

| | Live launcher | Beta launcher |
|---|---|---|
| Title | `v1.1.0` | `v1.1.0 BETA`, and an orange BETA bar |
| Settings file | `launcher.json` | `launcher-beta.json` |
| Update address | `client-updates-r2.blr-au.com` | `client-updates-beta.blr-au.com` |
| Client releases | `v140-build-v1.1.22` | `v140-build-v1.1.0b`, with a trailing `b` |
| Updates itself to | live releases | beta and live releases |

- On its first start the beta copies the install folder, options and servers from `launcher.json` in the same folder. It never changes that file.
- Each launcher refuses the client releases of the other one. Launcher v1.0.7 refuses a version with a `b` too.
- Both use the same game folder. **Back to live files** in the beta downloads the files that differ from the live release and removes the files that only a beta release added. `blrc-beta-files.json` in the `Live` folder keeps track of them.
- To end the beta, release `1.1.0`. The launchers of testers then update to the live version, which also removes leftover beta files.

---

## Updating the Launcher Itself

At every start, and with **Check**, the launcher looks for a newer version of itself in the GitHub releases of this repository. The player clicks **Update launcher**. The launcher downloads the program, compares it with the SHA-256 that GitHub lists for the file, replaces itself and starts the new version. The old program is kept until the new one has opened its window, and is put back if that does not happen.

Pushing a `v*` tag is all it takes to offer a version. Launchers only install a newer version, so replace a bad release by publishing a higher version.

Whoever can publish a release here can replace the launcher of every player. Turn on immutable releases in the repository settings, so that nobody can swap a published file. The same goes for the repository of the Community Node, which the launcher installs from.

---

## Running Tests

```bash
dotnet test BlrClientUpdate.sln
```

To also run the optional read-only stock `BLR.exe` verification checks against a local v1.40 `Live` directory, set `BLR_TEST_STOCK_LIVE` to your `Live` folder path before running `dotnet test`.

---

## Repository Layout

```text
.
├── src/
│   ├── BlrClientUpdate.Protocol/  # Ed25519 signing/verification, allowlist rules, stock BLR.exe pin
│   ├── BlrClientUpdate.P2P/       # Native C# P2P match helper (strict W^X headless host, ICE/TURN via juice.dll)
│   ├── BlrClientUpdate.Server/    # Dual-port ASP.NET Core server (:5020 Admin + wwwroot SPA, :5120 Public)
│   ├── BlrClientUpdate.Cli/       # Operator CLI (keygen, pubkey, add-server, scan, build-envelope, push, status, activate)
│   └── BlrClientUpdate.Launcher/  # Windows WPF player launcher (BLRC Launcher.exe)
├── local-main/                    # The server behind Localhost, packed into the launcher
├── tests/
│   └── BlrClientUpdate.Tests/     # xUnit protocol, P2P, launcher, IP allowlist/proxy, and end-to-end suite
├── deploy/                        # Example Cloudflare Tunnel and Nginx TLS reverse-proxy configs
├── build-launcher.ps1             # Publishes uncompressed single-file dist/BLRC Launcher.exe
├── Dockerfile                     # Multi-stage Alpine .NET 9 container build for BlrClientUpdate.Server
├── docker-compose.yml             # Local/VM Compose stack with optional cloudflared tunnel profile
├── .env.oci.example               # Annotated environment template for hardened VM deployment
└── BlrClientUpdate.sln            # Visual Studio / dotnet solution
```
