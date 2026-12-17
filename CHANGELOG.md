# Changelog

All notable changes to Collabhost are documented here. This project adheres to [Semantic Versioning](https://semver.org/).

## v1.11.1 — 2026-12-16

### Fixed

- **A Linux system install no longer logs five warnings from the static-site folder check each time it starts.** The system service can't look inside `/home` (its unit hides it), and the service user's home folder points there, so the proxy's default data and configuration folders and `~/.config/collabhost` can't be looked at. v1.11.0 logged each of those as a warning. Collabhost now logs them as information instead, saying the folder is out of reach: the proxy runs as the same account, so it can't keep or serve files there either. Nothing about which folders a static site may use has changed: a site that contains one of those folders, or sits inside one, is still refused. On Windows, and on Linux and macOS when a folder can't be checked for any other reason, the warning stays.

## v1.11.0 — 2026-12-16

A security fix. **It is a breaking change for some existing static sites**: read the upgrade note before you update.

### Security

- **A static site can no longer serve Collabhost's own files.** v1.10.1 warned that a static site whose folder contains Collabhost's files serves them, the proxy's private keys and the database of user keys included. Collabhost now refuses a site folder that is, contains or sits inside one of its own folders: the data, settings and install folders, the crash-log and app-types folders, the proxy's storage and configuration folders, and `~/.config/collabhost` on Linux and macOS. Links are followed before comparing. The same check refuses four more kinds of folder:
  - a folder written as a relative path (`public`, `.`), which the proxy would read relative to its own working folder, so `.` could be Collabhost's install folder;
  - a folder with `{` or `}` in it, which the proxy reads as placeholders, so a visitor could choose which folder it serves;
  - on Windows, a network path (`\\server\share`, in any spelling, or a mapped drive or link that opens a share), because Collabhost can't tell a share on another machine from a share of its own disk, which would serve Collabhost's folders under a path that doesn't look like theirs;
  - on Linux and macOS, a folder in `/proc` or `/dev/fd`, or one whose path leads through them (`/proc/self/cwd/…`, a link to `/proc/self`, `/dev/stdin`), whose contents depend on the process that opens it: through `/proc/self` the proxy would serve its own view of the whole disk, or its own working folder in place of the one Collabhost checked.

  The check applies to every app type whose route serves files, custom types included. It runs when you register a site (dashboard, REST and MCP), when Collabhost starts, each time it sends the proxy its routes, and when you start a site, on every install type.
- **The proxy app no longer accepts `--resume`, `--envfile`, a bare `--`, or a flag that takes a value left last with none (such as `--pidfile`) in its arguments**, quoted or not. `--resume` made the proxy load its last saved configuration instead of the one Collabhost gives it, `--envfile` loaded environment variables that can move the proxy's key storage to a folder Collabhost doesn't know about, `--` made the proxy ignore the configuration Collabhost adds after it, and a flag left without its value took that configuration as its value, so the proxy loaded a `Caddyfile` from its working folder instead. If you added any of them to the proxy app's process arguments, Collabhost removes it when it starts the proxy and logs a warning naming it. Collabhost's own setup never adds them. Collabhost now also rewrites the proxy's other arguments in a standard quoted form before starting it; they mean what they meant, and a quote you left open no longer swallows the configuration Collabhost adds.

### Upgrade notes

- **Breaking change: some existing static sites stop being served.** After the update, a static site is not served if its folder is one of these:
  1. a folder that is, contains or sits inside Collabhost's data, settings or install folder, the proxy's storage, or `~/.config/collabhost`. These sites were serving secrets.
  2. a folder inside Collabhost's install folder, such as `<install folder>\sites\docs`, even when it exposes nothing.
  3. a folder written as a relative path, such as `public` or `.`.
  4. a folder with `{` or `}` in its path, including a real folder named that way.
  5. on Windows, a folder on a network share, whether you named it as `\\server\share\…`, through a mapped drive or through a link, and whatever machine the share is on.
  6. on Linux and macOS, a folder in `/proc` or `/dev/fd`, or one whose path leads through them.

  **What you'll see:** the site's address answers 503 (Service Unavailable), the dashboard shows the site stopped, Collabhost's log says `Static site '<slug>' is not being served` with the reason when it starts, and starting the site is refused with the same reason. Nothing is written to the database, so going back to v1.10.1 serves these sites again, with the same exposure for the first group.

  **What to do:** copy the site's files to a local folder of their own, with a full path, no braces, and outside Collabhost's folders (INSTALL.md §5.6 lists them for each install). Then delete the app, register it again with the new folder, and start it. A site's folder can't be changed in its settings, so deleting the app loses the settings you changed on it (SPA fallback, response headers, runtime-config values and security headers): write them down first. There is no setting that turns the check off.

  If a site in the first group, or a fifth-group site on a share of Collabhost's own disk, could be opened by anyone you don't trust, follow v1.10.1's upgrade note to replace the secrets those folders held.
- **A site whose folder can't be read when Collabhost checks it isn't served until you start it again**, even after the folder comes back: for example a removable drive that isn't connected yet, or, on Linux and macOS, a network mount that isn't up yet when Collabhost starts. The check waits for the filesystem to answer, so a folder on a network mount that doesn't answer also delays every route update while it waits.
- **Old copies of the proxy's storage or the data folder aren't protected.** Collabhost protects the folders it uses now. If you moved or copied either one (a host migration, or a change of `Proxy:StoragePath`), delete the old copy, or treat its keys as exposed if a static site ever served it.

## v1.10.1 — 2026-12-16

A security release. It updates the bundled proxy (Caddy 2.11.9, built with Go 1.26.12 and a newer Go networking library), the bundled .NET runtime (10.0.16) and the dashboard's router. One of the proxy fixes closes a hole that anyone who can reach the proxy's port can use, so update every install. One exposure is **not** closed by this release: a static site whose folder contains Collabhost's own files serves them, keys included. Read the upgrade note.

### Security

- **The proxy no longer spends seconds of CPU on one hostile TLS handshake** ([GO-2026-7051](https://pkg.go.dev/vuln/GO-2026-7051), CVE-2026-97044). Anyone who could reach the proxy's port could send a handshake with a very long, non-ASCII server name and make the proxy spend several seconds of CPU on it, before any authentication. v1.10.0 is affected. Fixed by building the proxy with `golang.org/x/net` v0.64.0.
- **A hosted app or upstream can no longer tie up the proxy with one response** ([GO-2026-7052](https://pkg.go.dev/vuln/GO-2026-7052), CVE-2026-97047). A response that announced a very large number of trailer names in its `Trailer` header made the proxy spend many seconds of CPU on it when the client connected over HTTP/2 (browsers do, over TLS). It didn't matter whether the app was one Collabhost runs or an external route, or whether the upstream spoke `http` or `https`. Whoever controls an upstream's response headers could slow the proxy for every route; a client alone could not. v1.10.0 is affected. Fixed by the same `golang.org/x/net` update.
- **Bundled Caddy updated from 2.11.7 to 2.11.9**, built with Go 1.26.12. The fixes that reach a Collabhost install:
  - on a static site with SPA fallback turned on, a request such as `/config.json/./` could get past path rules, so the site's runtime configuration and its path-scoped response headers were skipped, and the `config.json` in the site's own folder was served instead ([GHSA-25cw-38mq-q7m6](https://github.com/caddyserver/caddy/security/advisories/GHSA-25cw-38mq-q7m6));
  - connection-control headers are now removed from a hosted app's interim (1xx) responses too, which completes the fix for [CVE-2026-55458](https://github.com/caddyserver/caddy/security/advisories/GHSA-8qx7-j2v2-x6q5).

  The same releases fix advisories in features Collabhost doesn't configure: site folders built from the request's host name ([GHSA-r766-rf9f-588h](https://github.com/caddyserver/caddy/security/advisories/GHSA-r766-rf9f-588h), High), `rewrite` with the file matcher's remainder ([GHSA-69hv-5jfc-mvmv](https://github.com/caddyserver/caddy/security/advisories/GHSA-69hv-5jfc-mvmv)), FastCGI ([GHSA-f278-mgc7-46j3](https://github.com/caddyserver/caddy/security/advisories/GHSA-f278-mgc7-46j3), and GHSA-q34h-28rj-5hjm and GHSA-9cr8-wmhh-39pm in [Caddy's 2.11.9 notes](https://github.com/caddyserver/caddy/releases/tag/v2.11.9)) and the go-jose v4 library, which only the ACME server uses on untrusted input ([GHSA-mgcc-cww5-fp2q](https://github.com/advisories/GHSA-mgcc-cww5-fp2q), High).
- **A static site whose folder contains Collabhost's own files still serves them.** That includes the proxy's private keys, the database (which stores every user key, and the environment variables you set on hosted apps, in plain text) and `appsettings.json`. It affects every install type and every earlier release, and only if you registered such a site. Caddy 2.11.9's fix for part of this ([GHSA-jf74-f69g-hcj9](https://github.com/caddyserver/caddy/security/advisories/GHSA-jf74-f69g-hcj9)) doesn't protect a Collabhost install: it hides the proxy's storage folder only on a Windows user install, and there a request that changes the case of the folder's name (`/CADDY/` for `/caddy/`) still gets the keys. Collabhost doesn't check for this yet, so see the upgrade note.
- **Go 1.26.11 and 1.26.12** also fix flaws in Go's own HTTP code: [GO-2026-6859](https://pkg.go.dev/vuln/GO-2026-6859) (CVE-2026-97054), [GO-2026-7037](https://pkg.go.dev/vuln/GO-2026-7037) (CVE-2026-97048), [GO-2026-7039](https://pkg.go.dev/vuln/GO-2026-7039) (CVE-2026-97049) and [GO-2026-7049](https://pkg.go.dev/vuln/GO-2026-7049) (CVE-2026-97053). We haven't assessed whether these could be reached through Collabhost.
- **If you scan the proxy binary:** the `golang.org/x/net` update also clears [GO-2026-6860](https://pkg.go.dev/vuln/GO-2026-6860), [GO-2026-6866](https://pkg.go.dev/vuln/GO-2026-6866) and [GO-2026-5932](https://pkg.go.dev/vuln/GO-2026-5932). A scanner will still list eight findings, in the OpenTelemetry, klauspost/compress, chi and go-jose v3 libraries (go-jose v3 has no fixed version). None of them can be reached through the configuration Collabhost generates: the first three are in Caddy features it doesn't turn on, and go-jose v3 runs only when the proxy's internal certificate authority signs the proxy's own requests, which carry nothing a client sends.
- **Bundled .NET runtime updated from 10.0.13 to 10.0.16.** This rolls Microsoft's October, November and December .NET security updates: 43 CVEs. Three are Critical: a flaw in Brotli decompression that is being exploited (CVE-2026-111497), one in SignalR (CVE-2026-114146) and one in Microsoft QUIC on Windows (CVE-2026-135352). By our reading of the code, Collabhost uses none of the three features: it doesn't decompress requests or responses or call the Brotli APIs, has no SignalR, and doesn't serve HTTPS (which QUIC needs) on its own listener. Microsoft's [.NET 10 release notes](https://github.com/dotnet/core/blob/main/release-notes/10.0/README.md) list them all.
- **Also updated:** SQLite (SQLitePCLRaw 2.1.14, SQLite 3.54.0) and Microsoft.OpenApi 2.13.0, with the .NET 10.0.16 package family.
- **Dashboard:** react-router updated to 7.18.7 ([GHSA-2rq8-3rm6-2w8f](https://github.com/advisories/GHSA-2rq8-3rm6-2w8f) and [GHSA-qhgm-jj2j-75wj](https://github.com/advisories/GHSA-qhgm-jj2j-75wj), both High). Neither advisory reaches the dashboard, which renders only in the browser and uses neither the affected server rendering nor framework mode; the update is for scanners.

### Changed

- **Registration refuses `system-service`.** Creating an app of type `system-service` (the proxy's own type) through the REST API or the MCP `register_app` tool is now refused with an error that lists the types you can register. So is a custom app type whose definition file sets `"isInternal": true`; such a type was already left out of the type lists. The proxy app Collabhost seeds for itself is unaffected, and a `system-service` app you registered by hand on an earlier version keeps working and can still be edited and deleted; it cannot be registered again once deleted.
- **The MCP server's text is corrected.** Its instructions and tool descriptions now list the six built-in types you can register, describe static sites and external routes as Collabhost treats them, say what `stop_app` does on Linux and on Windows, and no longer mention how our own agents store their keys. The instructions now also say that a call carrying both an `authKey` and an `X-User-Key` header for different users is refused.
- **Caddy 2.11.9 behaviour you may notice:**
  - a request whose `Host` is only dots, or contains a slash, now gets 400 from the proxy;
  - on a static site with SPA fallback, a trailing-slash URL to a real file (`/file.txt/`) now gets the site's `index.html` instead of a redirect to the file.

### Upgrade notes

- **Check the folders of your static sites.** Don't point a static site at one of the folders below, or at any folder that contains one, such as your home folder on a user install:

  | Install | Folders to keep out of a static site |
  |---|---|
  | Windows, user | the install folder, `%USERPROFILE%\.collabhost\bin` by default (it holds the settings, the data and the proxy's storage in `caddy\`) |
  | Windows, system | `%ProgramData%\Collabhost` and its `config`, `data` and `caddy` folders (`caddy` is the proxy's storage) |
  | Linux, user | `~/.collabhost/bin` and its `data` folder, the proxy's storage in `~/.local/share/caddy`, and `~/.config/collabhost` (where INSTALL.md suggests keeping secrets for the service) |
  | Linux, system | `/var/lib/collabhost` and its `data` and `caddy` folders (`caddy` is the proxy's storage), and `/etc/collabhost` |
  | macOS, user | `~/.collabhost/bin` and its `data` folder, and the proxy's storage in `~/Library/Application Support/Caddy` |

  If you chose another install, data or proxy storage folder (`--install-path` or `-InstallPath`, `COLLABHOST_DATA_PATH`, `COLLABHOST_PROXY_STORAGE_PATH`), the folder you chose counts instead.

  If you have such a site, stop it and move its files to a folder of their own. Updating doesn't do this for you. If anyone you don't trust could open the site, treat every file in those folders as read, and replace each secret they held:

  - **every user key** (INSTALL.md §2.1), if the site reached the data folder or `appsettings.json`;
  - **secrets you set as a hosted app's environment variables**, such as connection strings and API keys. The database stores them in plain text: change each one where it was issued and save the new value in the app's settings. Treat the apps' own files in `data/app-data/` as read too;
  - **your DNS provider's API token and your telemetry API key**, if a file in those folders held them (an environment file such as `secrets.env` or `otel.env`, or a startup script next to the binary): revoke them with the provider and create new ones;
  - **the proxy's certificate authority** (INSTALL.md §9.11.4), if the site reached the proxy's storage, then trust the new root on your devices;
  - **the Let's Encrypt keys**, if you set a DNS provider, now or before, and the site reached the proxy's storage, which then also holds your site certificates' private keys and the key of its Let's Encrypt account. INSTALL.md §9.11.5 says how to revoke those certificates and replace both.

### For contributors

- **Vite 6.4.6** fixes [CVE-2026-140097](https://github.com/vitejs/vite/security/advisories/GHSA-p4f5-76q4-ffq7) (Critical), which is being exploited against Vite dev servers reachable from the network (`--host`). Installed copies of Collabhost don't run Vite. Run `npm ci` before working on the frontend.
- **Aspire 13.6.5** for the dev-time AppHost fixes [GHSA-4g86-54fm-h9h8](https://github.com/advisories/GHSA-4g86-54fm-h9h8) (Critical, in the dashboard the AppHost starts) and [GHSA-f7vh-h5g3-7jrh](https://github.com/advisories/GHSA-f7vh-h5g3-7jrh) (High). On Linux and macOS, update your Aspire CLI to 13.6.5 too: versions 13.2.0 to 13.6.4 have two High advisories of their own ([GHSA-q6jf-24jf-m3cg](https://github.com/advisories/GHSA-q6jf-24jf-m3cg), [GHSA-m63f-xhvm-6mv5](https://github.com/advisories/GHSA-m63f-xhvm-6mv5)); CONTRIBUTING.md has the command. Aspire 13.6 is already out of upstream support; moving to a newer Aspire is separate work.
- **semver 6.3.2** (dev-only, [GHSA-rfgr-cjwv-66j6](https://github.com/advisories/GHSA-rfgr-cjwv-66j6)) and **vitest 4.1.12** (clears the test toolchain's open advisories).
- **Release pipeline:** GitHub's Windows runners dropped `unzip`, so the release build now opens the Windows archive with PowerShell. On every platform it also compares each extracted file with the original, so a damaged archive fails the build before anything is signed.
- **.NET dependency alerts:** a new workflow sends GitHub the backend's resolved package versions on every push to `main`, so Dependabot can match them against advisories.

## v1.10.0 — 2026-10-24

A security release. Every bundled runtime is updated, and the backend, the dashboard, the installers, the Linux and Windows services and the release pipeline are hardened. Update to pick up the fixes, and read the upgrade notes: some of them ask you to act.

### Security

- **Bundled .NET runtime updated from 10.0.10 to 10.0.13.** This rolls Microsoft's August, September and October .NET security updates: 60 CVEs, including two critical ASP.NET Core security feature bypasses (CVE-2026-88092, CVE-2026-70188) and several remote code execution fixes. Microsoft's [.NET 10 release notes](https://github.com/dotnet/core/blob/main/release-notes/10.0/README.md) list them all.
- **Bundled Caddy updated from 2.11.4 to 2.11.7** (skipping 2.11.6, which broke long-lived streams), built with Go 1.26.10, which brings Go's own TLS and HTTP security fixes. The fixes from Caddy 2.11.5 and 2.11.6 that reach a Collabhost install:
  - connection-control headers from a hosted app could leak to clients on WebSocket upgrades ([CVE-2026-55458](https://github.com/caddyserver/caddy/security/advisories/GHSA-8qx7-j2v2-x6q5));
  - on Windows, files in a static site can no longer be reached through 8.3 short names in a folder name (the last part of the path was already covered).

  The same releases fix `forward_auth` ([GHSA-6365-7ppr-5r92](https://github.com/caddyserver/caddy/security/advisories/GHSA-6365-7ppr-5r92)), `path_regexp` (the last case of CVE-2026-52844) and `strip_prefix`/`handle_path`, which Collabhost doesn't configure.
- **The proxy also takes a newer HTTP/2 library** than Caddy 2.11.7 ships, closing five HTTP/2 flaws, including a crash any client could trigger.
- **SQLite updated** (SQLitePCLRaw 2.1.13), fixing CVE-2025-6965.
- **Also updated:** Microsoft.OpenApi 2.12.2 (CVE-2026-49451; Collabhost never parses OpenAPI documents, so this is for scanners).
- **The first-run admin key no longer goes to the logs.** Earlier releases wrote a generated admin key to every log Collabhost writes to: the Windows Application Event Log (readable by anyone who can sign in to the machine), the systemd journal, and any OpenTelemetry collector you had configured. It is now printed once on standard output (but not when standard output is the journal) and saved to `initial-admin-key.txt` in the data directory, mode 0600 on Linux and macOS. Delete the file once you've stored the key; Collabhost doesn't need it. See the upgrade notes.
- **Backend hardening:**
  - an admin key set in configuration is checked in constant time;
  - the `?key=` sign-in for the live log stream is now accepted only by that endpoint, not by any address that merely ends the same way;
  - Collabhost's own dashboard and API responses now forbid framing (`X-Frame-Options: DENY`, `frame-ancestors 'none'`), turn off content sniffing and send no referrer. Responses from your hosted apps are unchanged;
  - a new app's hostname must be a well-formed name that no other app, and not the dashboard, already uses;
  - external routes can't point at a link-local or cloud-metadata address, or at Google's metadata hostname, whatever `AllowPublicHosts` is set to. (With public hosts allowed, a DNS name that resolves to one of those addresses, or an IPv6 spelling of one such as NAT64, is not detected.)
- **Dashboard hardening:**
  - the dashboard's shipped packages have no known advisories (three remain in test-only tooling);
  - app names are encoded in every request the dashboard sends to the API, so a crafted name can't redirect a request to a different endpoint;
  - a hostile log line can no longer freeze the log viewer, and the viewer removes control characters and right-to-left override characters that could disguise log text;
  - fonts are served from Collabhost itself, so the dashboard makes no request to Google Fonts.
- **Windows system installs:** `%ProgramData%\Collabhost` is now readable and writable only by SYSTEM, Administrators and the Collabhost service. Earlier releases let every local user read it, including the configuration, the database (which holds every key) and the proxy's certificate authority key. If the installer finds a junction or symbolic link inside the folder, it stops before changing anything and tells you which one to delete. The system installer also takes back any file another user planted there.
- **Windows user-scope service installs:** the service account can now write only to its data folders and the proxy's certificate storage, so it can't replace the Collabhost programs. If you installed to a custom folder that every user can write to, the installer warns you; it doesn't change permissions on a folder you chose.
- **The Linux system service runs in a systemd sandbox.** It can't gain new privileges or use setuid, can't create namespaces, sees only basic devices (no GPUs, USB or serial adapters, or `/dev/kvm`), can't see other users' processes, can't change kernel settings, can't run 32-bit programs or open raw network sockets, and files it and its apps create are no longer readable by other users. Apart from its own private temporary folder, it can write only to `/var/lib/collabhost` and `/var/log/collabhost`. Hosted apps run inside the same sandbox.
- **Installers download over HTTPS only** (TLS 1.2 or newer). They refuse a plain `http://` base URL unless it points at this machine or `COLLABHOST_INSTALL_ALLOW_HTTP=1` is set. The PowerShell installers also check where a redirect finally landed.
- **Linux: secrets and file permissions.** Configuration examples now put secrets in a mode-0600 `EnvironmentFile=` instead of an inline `Environment=` line, which any local user can read with `systemctl show`. The user-scope installer writes its configuration 0600 and the data directory 0700 under any umask, keeps the default install location `~/.collabhost` unwritable by other users, and a re-run repairs loosened permissions. The user unit template sets `UMask=0077`.
- **Release archives carry signed build provenance.** INSTALL.md explains how to check a download with `gh attestation verify`. The release pipeline uses a write token only in a separate final job that checks out no code and runs no package manager, every GitHub Action it uses is pinned to an exact commit, and CI and release builds install frontend packages with install scripts disabled.

### Changed

- **Where to find the first-run admin key:** see Security above. The installers' closing message tells you where the key file is, and where older releases put the key if there's no file. Upgrading doesn't create the key file; your existing admin key keeps working.
- **App registration now refuses some input it used to accept.**
  - A custom domain pattern may use only letters, digits, dots, hyphens and the `{slug}` and `{baseDomain}` tokens, and must resolve to a valid hostname (otherwise 400). A hostname that another app or the dashboard already uses is refused with 409.
  - `serveMode` can't be set at registration, because Collabhost derives it. The settings API now reports `routing.serveMode` as `derived` instead of `locked`, and the dashboard shows it the same way.
  - External routes to link-local or cloud-metadata addresses are refused.
  - Existing apps keep running and aren't re-checked; a settings save that hits one of these rules is refused with a clear error.
- **Caddy 2.11.7 behaviour you may notice:**
  - requests whose headers total more than about 16 KiB are refused (431 on HTTP/1.1, a reset on HTTP/2), and Collabhost has no setting to raise it;
  - request header names containing `.` are no longer passed to hosted apps;
  - an upload or response that makes no progress for 60 seconds is cut. Pauses between writes, such as on a quiet event stream, don't count.
- **Agent keys:** the documentation and the New User screen now say plainly that an Agent key can run programs on the host (register any command as an app and start it) and browse its folders. Treat it like shell access to the machine.
- **Linux and macOS user scope:** an install location you don't own now stops the default install with a message; it used to go ahead.

### Upgrade notes

- **Replace your keys if they may have been read.** If Collabhost generated your admin key and anyone else could read the logs above, or if other people have accounts on the machine, replace every key: the admin key and every user key, including Agent and read-only keys, as described in INSTALL.md §2.1. Changing `Auth:AdminKey` alone does not revoke the old admin key. On Linux and macOS user-scope installs from earlier releases, the database may also have been readable by other local users who can enter your home folder. If you trusted Collabhost's local certificate authority on other devices and others could read it (for example, Windows system installs before this release), replace it and re-trust the new root on those devices, as described in INSTALL.md §9.11.4.
- **Check your external routes.** Routes registered earlier aren't re-checked. Look in Routes (or `GET /api/v1/routes`) for any upstream in `169.254.x.x` or `fe80::`, or a cloud-metadata address or `metadata.google.internal`, and remove it.
- **Move inline secrets.** If you put a secret (admin key, DNS provider token, telemetry API key) on an `Environment=` line in a unit or drop-in, any local user can read it with `systemctl show`. Move it to a file only you can read and use `EnvironmentFile=` (INSTALL.md shows the shape). If you run Collabhost from a copy of the user unit template, add `UMask=0077` to it.
- **Linux system installs:** fetch the current `install-system.sh` and run it, or use the one-line installer. A copy saved from an earlier release installs that release's unit, without the sandbox. Your own drop-ins still apply. If a hosted app needs something the sandbox blocks, INSTALL.md lists the one-line drop-in that relaxes each directive. A `Delegate=yes` drop-in now also needs `ProtectControlGroups=no`.
- **Linux and macOS user-scope installs:** if you installed an earlier release from a shell with `umask 000`, run `chmod go-w ~/.bashrc` (or `~/.zshrc` / `~/.profile`, whichever has Collabhost's PATH line), then re-run the installer.
- **Windows installs:** re-run `install-system.ps1`, or `install.ps1 -RegisterUserService` for a user-scope service, to correct folder permissions. A plain `install.ps1` run leaves the service's permissions as they were and says so. If the installer reports a junction or symbolic link, delete the link itself and re-run. If you moved the database, crash logs or the proxy's certificate storage outside Collabhost's own folders, give the service account Modify on the new location (INSTALL.md shows how). A database folder it can't write stops startup with "data directory not writable"; the certificate storage isn't checked at startup, so a missing grant shows up as the proxy reporting `degraded` on its first configuration load (or, if its certificate authority already exists, when it next issues or renews a certificate).

### Internal

- The workflow lint check now runs upstream `actionlint` pinned by checksum and fails on any finding. The wrapper it replaced reported findings without ever failing the check.
- The install tests check the first-run admin key file on every platform.
- When Collabhost runs from source in development mode, other websites can no longer call its API.

## v1.9.0 — 2026-08-10

Windows install hardening and parity, a read-only control-plane key tier, and stricter startup validation.

### Added

- **Windows system service now runs under a dedicated, least-privilege virtual account** instead of `LocalSystem`, tightening the system-scope security posture on par with the Linux service story.
- **`-RegisterUserService` install option** for Windows user-scope, service-managed installs — a native PowerShell service-registration path, no third-party tooling required.
- **Read-only / scoped control-plane key tier** — a key that observes the platform (system status, the app list, and app detail) without start/stop/kill, registration, or settings authority, and without the secret-bearing reads (logs, settings, activity events). Minted through the REST API and MCP.

### Changed

- **Registering an app now rejects unknown capability sections.** A registration request that names a capability section the app type does not support is refused with a clear error naming the section, instead of being silently accepted and stored. This is a deliberate clean break — requests that previously succeeded by quietly persisting an unsupported section will now fail and must be corrected. Settings updates are unaffected.
- **The configured admin key's shape is now validated at startup** — a misconfigured admin key fails loudly and early instead of being silently accepted.
- **Breaking:** the environment variable that overrides the reverse-proxy binary location is renamed from `COLLABHOST_CADDY_PATH` to `COLLABHOST_PROXY_BINARY_PATH`, aligning it with the other `COLLABHOST_PROXY_*` variables. The old name is no longer read — operators who set it must switch to the new name. The `Proxy:BinaryPath` setting in `appsettings.json` is unchanged.

### Fixed

- Alternate-ports deployments no longer have the automatic HTTPS `:80` redirect forced on them, so custom-port setups behave correctly.

### Internal

- A source-comment hygiene CI lint now blocks unresolvable internal references from entering published source, alongside shared-helper extraction and dead-config cleanup. No operator-facing behavior change.

## v1.8.0 — 2026-06-24

A hardening release: a broad pass of reliability, correctness, and security fixes, plus internal-quality and toolchain work. It also rolls a bundled-Caddy security update.

### Security

- **Bundled Caddy updated to 2.11.4**, rolling upstream security fixes — most notably a HIGH-severity Windows `file_server` path-authorization bypass (CVE-2026-52844 / GHSA-qrp7-cvwr-j2c6) that affects static-site serving on Windows, plus FastCGI and admin-API authorization-bypass fixes. Because Collabhost ships Caddy in its release archive, operators get the patched binary by updating Collabhost. Advisories rolled: GHSA-qrp7-cvwr-j2c6, GHSA-f59h-q822-g45g, GHSA-m675-2p33-xv9g, GHSA-x5w9-xh9r-mvfc, GHSA-gx7w-56w6-g48x, GHSA-vcc4-2c75-vc9v.
- Destructive control-plane operations (start, stop, kill, delete, register, settings) now require an Administrator role; read-only callers can observe but not mutate.
- Tightened auth-skip path matching so look-alike paths can no longer slip past the auth wall.
- Remediated all known frontend dependency vulnerabilities.

### Added

- A boot-time warning when a runtime-config overlay route is active but its file is missing.

### Changed

- Route-target labels are now consistent and vendor-neutral across the dashboard and the MCP tools: static-site routes read "Static Files" everywhere, and the reverse-proxy vendor name no longer appears in any operator-facing status or error string. Note: the MCP `get_app` / `list_routes` `target` field for static-site routes now reads `Static Files` instead of `file-server`.

### Fixed

- **Reliability and correctness:** pre-migration backup now captures commits still in the SQLite write-ahead log, preventing data loss on upgrade; the activity-events feed no longer errors past the first page; system uptime is now trustworthy; app detail no longer reports inconsistent state (for example "running" with a null PID); app lifecycle operations are serialized and process state is locked; deleting an app fully reclaims its cached resources and activity history is bounded; the reverse proxy recovers correctly after a failure, with a bounded admin-API timeout and a corrected bootstrap path; the live log stream sends a real keepalive so idle-but-live streams are not dropped; health probes run independently so one slow endpoint no longer delays the others; on Windows, stopping an app is now an honest immediate stop with no misleading delay.
- **Operator experience:** authentication failures are surfaced clearly instead of silently returning to the login screen; data feeds stay resilient on transient errors instead of freezing; form fixes for clearing a field, renaming a key without destroying a sibling row, and surfacing failed actions; the log viewer is hardened; the app list shows the correct URL scheme; the Routes table shows proxy health; deleting an app no longer logs a 404; and there are accessibility and per-row action-feedback improvements.

### Internal

- Major internal restructuring for long-term maintainability — endpoint, operation, and process-supervisor decomposition, with architecture tests enforcing the structure. No operator-facing behavior change.
- Toolchain modernization: a pinned .NET SDK, Central Package Management, Aspire 13.4 (stable), and migration to xUnit v3 / Microsoft Testing Platform.

### Docs

- Operator documentation reconciled against reality (the built-in app-type count, the data-path description, internal-service notes), credits updated, and internal references scrubbed from published docs. A pre-release documentation sweep is now a standing step in the release process.
