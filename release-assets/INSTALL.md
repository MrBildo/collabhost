# Collabhost — Install

A self-hosted application platform for services running on your own machine.
This guide walks you from extracted archive to logged-in dashboard.

**Supported platforms:** Linux (x64, arm64), macOS arm64 (Apple Silicon), Windows (x64).
win-arm64 and macOS x64 (Intel) are not supported.

---

## 1. Quick start

If you used the install script (`install.sh` or `install.ps1`), Collabhost is
already extracted to `$HOME/.collabhost/bin` and added to your `PATH`.

If you downloaded and extracted the archive manually, `cd` into
`collabhost-<version>-<rid>/` first.

```sh
# Linux / macOS
./collabhost
```

```powershell
# Windows
.\collabhost.exe
```

On first launch, Collabhost:

1. Creates `data/` and `data/backups/` next to the binary (0700 on POSIX).
2. Creates `collabhost.db` and applies all migrations.
3. Seeds the admin user, **prints the admin key to stdout**, and saves a copy
   to `data/initial-admin-key.txt`.
4. Starts the bundled Caddy reverse proxy on `:80` and `:443` (the default
   `Proxy:ListenAddress` is `:80,:443` — Caddy auto-redirects HTTP to HTTPS).
5. Listens on `http://localhost:58400` for the dashboard.

Open `http://localhost:58400` in your browser. See §2 to capture the admin key
and §3 for what a healthy first load looks like. If you are reaching the
dashboard from a different device on your LAN (laptop, phone, tablet),
see §9.10 for the four-layer diagnostic walkthrough that covers privileged
ports, DNS, the host firewall, and CA trust.

---

## 2. Your admin key

On the **very first launch** against an empty database, Collabhost seeds an
admin user, prints the full authentication key (a ULID) to standard output
exactly once, and saves the same key to `initial-admin-key.txt` in its data
directory:

```
Collabhost admin key: 01JABCDEFGHJKMNPQRSTVWXYZ
```

That line carries the full ULID; it is the value you need. Log lines beside it
confirm that seeding ran (`Admin user seeded. Key: 01JABCDE...`) and name the
key file. They carry only the key's first eight characters, which are part of
the ULID's timestamp, never the key itself.

**Operator-grepable substring:** `Collabhost admin key:` (case-sensitive).
Example:

```sh
# Linux / macOS
collabhost 2>&1 | tee first-boot.log
grep 'Collabhost admin key:' first-boot.log

# Windows (PowerShell)
.\collabhost.exe *>&1 | Tee-Object first-boot.log
Select-String 'Collabhost admin key:' first-boot.log
```

**Where the key shows up.** On standard output and in the key file — never in
a log. If you launched the binary in a terminal, it prints there; if you
redirected standard output to a file, it lands in that file. Collabhost does
not send the key through its logging, so it does not reach the Windows Event
Log, `journald`, or any log exporter. One exception to printing: when
Collabhost runs as a systemd service whose standard output is the journal, it
leaves the key off standard output (the journal would keep it). Read the key
file instead.

**The key file.** `initial-admin-key.txt` sits in the data directory, next to
`collabhost.db` (`data/` beside the binary by default, or
`COLLABHOST_DATA_PATH` when set). On Linux and macOS it is created readable
only by the account Collabhost runs as (mode 0600); on Windows it takes the
data directory's permissions, the same as the database. On a headless service
install it is how you read the key. Once you have stored the key, delete the
file; Collabhost does not need it.

**Capture it immediately.** Copy the value from the `Collabhost admin key:`
line (or the key file) and save it in a password manager or a secrets store.
Paste it into the dashboard's login prompt; it is also the `X-User-Key` header
for API calls.

If you missed it on first boot, see §9 Troubleshooting → "Admin key missing
from scrollback."

**Configured admin keys.** If `COLLABHOST_ADMIN_KEY` (environment) or
`Auth:AdminKey` (appsettings.json) is set before first boot, Collabhost seeds
the admin user with that value silently — no stdout line, no generation. If
you set a configured key on a later boot and it doesn't match any existing
user, Collabhost inserts an additional `Admin (recovery)` user with that key as
a break-glass path; your original admin key still works. On every boot, a
configured key that matches an existing user is a no-op — this is the steady
state for operators who set `COLLABHOST_ADMIN_KEY` in a startup wrapper script.

A configured key can be any value up to 26 characters; a ULID (the shape
Collabhost generates) is the usual choice. A longer key stops startup with an
error naming the limit (exit code 40, §9.9) before anything is written to the
database.

### 2.1 Replacing keys

A key can't be changed in place. To replace one, create a new user with the
same role, move whatever used the old key over to the new one, then deactivate
the old user. A deactivated user's key is refused at once, by the REST API, the
dashboard and the MCP tools. Deactivation can't be undone; if you deactivate the
wrong user, create a new one.

To replace **every** key (for example after someone else may have read the
database, which stores keys in plain text; §8.0 says who should after an
upgrade, and §5.6 covers a static site that served Collabhost's own folder).
The database also stores the environment variables you set on hosted apps, in
plain text, and replacing keys doesn't change those; §5.6 lists everything
else to replace. To replace every key:

1. Sign in to the dashboard with your current admin key. Open **Users** and
   choose **+ New User**. Give it a name, choose **Administrator**, and choose
   **Create User**. Copy the key from the dialog, store it somewhere safe, tick
   **I have copied and saved this key**, and choose **Done**.
2. Choose **Sign out**, then sign in with the new admin key. Do the rest of the
   steps signed in as the new admin.
3. For each other active user, create a replacement with the same role
   (**+ New User**, then **Agent** or **Administrator**), and put its key
   wherever the old key was used: an agent's MCP configuration (`authKey`),
   scripts, CI secrets, monitors. The **New User** form doesn't offer the
   read-only role; create read-only replacements with the REST call below.
4. On the **Users** page, choose **Deactivate** on every old user, the old admin
   last. Collabhost keeps at least one active administrator, so the old admin
   can only be deactivated once the new one exists.
5. Restart Collabhost (`sudo systemctl restart collabhost`,
   `Restart-Service Collabhost`, `Restart-Service CollabhostUser`,
   `systemctl --user restart collabhost.service`, or stop and start the binary;
   the service commands need an elevated PowerShell on Windows).
   A log view that was opened with an old key keeps streaming until it
   disconnects; the restart closes it, and it can't reconnect.
6. Tidy up what still holds an old key:
   - If `Auth:AdminKey` in `appsettings.json` or `COLLABHOST_ADMIN_KEY` holds the
     old admin key, remove it or replace it with the new key. Leaving the old
     value there doesn't bring the old key back, but it leaves the old secret in
     a file. Changing that setting is **not** a way to replace the admin key: a
     new value adds an `Admin (recovery)` user and the old admin key keeps
     working until you deactivate its user.
   - Delete `initial-admin-key.txt` from the data directory if it is still
     there.
   - A backup of the database taken before this (the copies in `data/backups/`,
     or your own) still lists the old users as active. If you ever restore one,
     replace the keys again.

To check, call the API with an old key; it answers `401`:

```sh
curl -s -o /dev/null -w '%{http_code}\n' http://localhost:58400/api/v1/auth/me -H "X-User-Key: <old key>"
```

**The same steps through the REST API** (any role, including read-only; role
names are `administrator`, `agent` and `readOnly`). Each create call returns
the new user's key in `authKey`; it is shown once.

Linux and macOS:

```sh
# 1. A new admin, created with the current admin key.
curl -s -X POST http://localhost:58400/api/v1/users \
  -H "X-User-Key: $OLD_ADMIN_KEY" -H 'Content-Type: application/json' \
  -d '{"name":"Admin (2026-10)","role":"administrator"}'

# 2. From here on, use the new admin key: check it, create replacements, list users.
curl -s http://localhost:58400/api/v1/auth/me -H "X-User-Key: $NEW_ADMIN_KEY"
curl -s -X POST http://localhost:58400/api/v1/users \
  -H "X-User-Key: $NEW_ADMIN_KEY" -H 'Content-Type: application/json' \
  -d '{"name":"status page (2026-10)","role":"readOnly"}'
curl -s http://localhost:58400/api/v1/users -H "X-User-Key: $NEW_ADMIN_KEY"

# 3. Deactivate each old user by its id from the list.
curl -s -X PATCH http://localhost:58400/api/v1/users/<id>/deactivate -H "X-User-Key: $NEW_ADMIN_KEY"
```

Windows (PowerShell):

```powershell
# 1. A new admin, created with the current admin key.
$old   = @{ 'X-User-Key' = '<current admin key>' }
$admin = Invoke-RestMethod -Method Post http://localhost:58400/api/v1/users -Headers $old `
           -ContentType 'application/json' -Body '{"name":"Admin (2026-10)","role":"administrator"}'
$admin.authKey     # store this key

# 2. From here on, use the new admin key.
$new = @{ 'X-User-Key' = $admin.authKey }
Invoke-RestMethod http://localhost:58400/api/v1/auth/me -Headers $new
Invoke-RestMethod -Method Post http://localhost:58400/api/v1/users -Headers $new `
  -ContentType 'application/json' -Body '{"name":"ci-agent (2026-10)","role":"agent"}'

# 3. Deactivate every user created before the new admin.
$users = Invoke-RestMethod http://localhost:58400/api/v1/users -Headers $new
foreach ($u in $users) {
    if ($u.isActive -and $u.createdAt -lt $admin.createdAt) {
        Invoke-RestMethod -Method Patch "http://localhost:58400/api/v1/users/$($u.id)/deactivate" -Headers $new
    }
}
```

Step 3 in PowerShell deactivates every user older than the new admin, so create
the new admin first and the other replacements after it, as above. Then restart
Collabhost and tidy up (steps 5 and 6).

---

## 3. Opening the dashboard

Once `collabhost` is running, the dashboard is at:

```
http://localhost:58400
```

A healthy first load:

- The login screen prompts for your admin key (from §2).
- After login, you land on an empty dashboard with the top-bar status strip
  showing `System: running`, `Proxy: running` (green dots).
- The app list is empty — you haven't registered any apps yet.

The proxy state on `/status` tells you whether the bundled Caddy came up:

```sh
curl http://localhost:58400/api/v1/status
```

Returns JSON including a `proxyState` field. Values:

| State | Meaning |
|-------|---------|
| `starting` | Caddy launch is in progress (transient, first few seconds of boot). |
| `running`  | Caddy is up and reachable. Normal healthy state. |
| `degraded` | Caddy is alive but routes are not reaching the public listener. See §9.2. |
| `failed`   | Caddy did not come up within the startup probe deadline. See §9 Troubleshooting. |
| `disabled` | Caddy binary could not be resolved at startup. See §5 (`COLLABHOST_PROXY_BINARY_PATH`). |
| `stopped`  | Caddy was started and has since stopped (e.g., crash post-boot). |

On the dashboard the same state renders as a color-coded cell with a detail
line beneath the state label:

| State | Dashboard color | Dashboard detail text |
|-------|-----------------|-----------------------|
| `starting` | amber  | `Warming up` |
| `running`  | green  | (none) |
| `degraded` | amber  | `Routes not reaching public listener` |
| `failed`   | red    | `Check logs, restart Collabhost` |
| `disabled` | amber  | `Re-run the installer or set COLLABHOST_PROXY_BINARY_PATH` |
| `stopped`  | gray   | `Proxy app stopped` |

The JSON `proxyState` value is the contract; the color and detail text are
the operator-facing rendering of the same value.

When `proxyState` is anything other than `running`, §9.0 maps each value to its
first remediation step in one place — start there before the deeper walkthroughs.

Apps published through Collabhost get subdomains under the proxy's base domain
(`collab.internal` by default). You can change the base domain in
`appsettings.json` or via `COLLABHOST_PROXY_BASE_DOMAIN` (§5).

---

## 4. What's in this archive

```
collabhost[.exe]       The Collabhost API + control plane (this is the one you run)
caddy[.exe]            Pinned Caddy build used as the bundled reverse proxy
appsettings.json       Operator configuration (see §5)
INSTALL.md             This file
LICENSES/
  caddy-LICENSE        Caddy's Apache 2.0 license text
  caddy-NOTICE         Caddy's NOTICE file
wwwroot/               Dashboard static assets (HTML/JS/CSS/fonts for the operator console)
  licenses/            IBM Plex font licenses (SIL Open Font License 1.1)
wwwroot.sha256         Build-time content hash of wwwroot/ (compare with /api/v1/version)
```

`data/` is created on first run next to the binary. It holds `collabhost.db`
(the SQLite database) and `data/backups/` (pre-migration backups — see §7).

---

## 5. Configuration

Collabhost has one configuration file — `appsettings.json` in the install
directory — with environment-variable overrides for operator-relevant
settings. Precedence (highest first):

```
environment variables > appsettings.json > built-in defaults
```

### 5.1 Environment variables (per-invocation overrides)

Environment variables are intended to be set in a **startup-script wrapper**
(`.sh` / `.ps1`) that launches Collabhost, not in `~/.bashrc` or system
properties. The operator picks one of two customization surfaces:

- **Edit `appsettings.json`** in place for persistent per-host configuration
  (preserved across reinstalls — see §8).
- **Set env vars in a wrapper script** for per-invocation overrides layered on
  top of `appsettings.json`.

The two are complementary.

### 5.2 Wrapper script example — Linux / macOS

Create `startup.sh` next to the `collabhost` binary:

```bash
#!/usr/bin/env bash
set -euo pipefail

export COLLABHOST_DATA_PATH=/srv/collabhost/data
export COLLABHOST_PROXY_BASE_DOMAIN=collabhost.lan

# exec replaces this shell so signals (SIGTERM/SIGINT) reach collabhost directly.
exec ./collabhost
```

Then `chmod +x startup.sh && ./startup.sh`.

### 5.3 Wrapper script example — Windows

Create `startup.ps1` next to `collabhost.exe`:

```powershell
$env:COLLABHOST_DATA_PATH        = 'D:\collabhost\data'
$env:COLLABHOST_PROXY_BASE_DOMAIN = 'collabhost.lan'

& .\collabhost.exe
```

Then `.\startup.ps1`.

### 5.4 Environment variables reference

| Variable | Overrides | Shape | Example |
|----------|-----------|-------|---------|
| `COLLABHOST_DATA_PATH`          | Platform data root — holds the SQLite DB, per-app data, bundle-extraction directories, and the default crash-log directory | Absolute directory path | `/srv/collabhost/data` |
| `COLLABHOST_USER_TYPES_PATH`    | `TypeStore:UserTypesDirectory` | Absolute directory path | `/srv/collabhost/user-types` |
| `COLLABHOST_PROXY_BINARY_PATH`  | `Proxy:BinaryPath` — Caddy binary location | Absolute file path | `/usr/local/bin/caddy` |
| `COLLABHOST_HOSTING_LISTEN_ADDRESS` | `Hosting:ListenAddress` — interface Kestrel binds to. Default `localhost` (loopback only). Set `0.0.0.0` to accept connections on every interface; pin to a specific NIC IP to scope by interface. See §5.5.6. | Hostname, IPv4, or IPv6 address | `0.0.0.0` |
| `COLLABHOST_HOSTING_LISTEN_PORT` | `Hosting:ListenPort` | Integer 1-65535 | `58400` |
| `COLLABHOST_PROXY_BASE_DOMAIN`  | `Proxy:BaseDomain` | Domain suffix | `collabhost.lan` |
| `COLLABHOST_PROXY_LISTEN_ADDRESS` | `Proxy:ListenAddress` | Caddy listen spec, comma-separated for multiple ports | `:80,:443` (default) or `:8080,:8443` |
| `COLLABHOST_PROXY_CERT_LIFETIME` | `Proxy:CertLifetime` | Caddy duration string | `720h` |
| `COLLABHOST_PROXY_DNS_PROVIDER`  | `Proxy:DnsProvider` — ACME DNS-01 provider for real Let's Encrypt certs (e.g. `cloudflare`). Unset by default → Caddy uses the internal CA. Enables the DNS-01 issuer when set. See §8.4. | Caddy DNS-provider module name | `cloudflare` |
| `COLLABHOST_PROXY_DNS_API_TOKEN_ENV_VAR` | `Proxy:DnsApiTokenEnvVar` — the **name** of another host environment variable that holds the DNS provider's API token. Not the token value itself: Collabhost emits `{env.<this-name>}` into Caddy's config, and Caddy reads the named variable from its process environment at issue time. Default `CLOUDFLARE_API_TOKEN`. See §8.4. | Env-var name (not the token) | `CLOUDFLARE_API_TOKEN` |
| `COLLABHOST_PROXY_STORAGE_PATH`  | `Proxy:StoragePath` — root directory for Caddy's CA, account keys, and per-host certificates. Unset by default → a Linux user-scope install resolves to Caddy's XDG default `~/.local/share/caddy/` (macOS: `~/Library/Application Support/Caddy/`), and a Windows user-scope install to `caddy\` in the install folder (Collabhost starts the proxy without `%AppData%`, so Caddy falls back to its working directory); the Linux system-scope unit sets `/var/lib/collabhost/caddy/` and the Windows system-scope service `%ProgramData%\Collabhost\caddy\`. Drives the CA-trust artifacts in §9.11.1. | Absolute directory path | `/var/lib/collabhost/caddy` |
| `COLLABHOST_LOGS_PATH`          | `Diagnostics:CrashLogs:Directory` — crash-log output directory. Unset by default → `{data-directory}/logs/` (i.e. `data/logs/` next to the binary, or the per-shape logs path in §9.7). See §9.7. | Absolute directory path | `/var/log/collabhost` |
| `COLLABHOST_CONFIG_PATH`        | Absolute path to the operator-facing `appsettings.json` that Collabhost loads via an explicit `AddJsonFile`. Set by the system-scope installer to `/etc/collabhost/appsettings.json` so the canonical config lives outside the read-only install tree; **unset in user-scope**, where the binary's working-directory `appsettings.json` is used. To relocate the config in a system-scope install, set this in a systemd drop-in. | Absolute file path | `/etc/collabhost/appsettings.json` |
| `COLLABHOST_PORTAL_SUBDOMAIN`   | `Portal:Subdomain` — Portal route subdomain | DNS label | `portal` |
| `COLLABHOST_ADMIN_KEY`          | `Auth:AdminKey`. A secret: under a systemd unit, set it in a mode-0600 `EnvironmentFile=`, never on an `Environment=` line (§5.5.1 explains why). | Up to 26 characters (a ULID is the usual choice; see §2) | `01JABCDEFGHJKMNPQRSTVWXYZ` |
| `COLLABHOST_INSTALL_BASE_URL`   | Install-script only — base URL for archive downloads. Overrides the default GitHub Releases URL. Useful for testing install scripts against local artifact servers. Must be `https://`; a plain `http://` URL is accepted only when it points at this machine (`localhost`, `127.x.y.z`, `[::1]`), or with `COLLABHOST_INSTALL_ALLOW_HTTP=1`. The installer says which applies. With a URL on this machine, whatever program is listening on that port supplies the archive and its checksum; on a machine other people can log in to, make sure it is your own mirror. | URL (no trailing slash) | `http://localhost:9000/releases/vX.Y.Z` |
| `COLLABHOST_INSTALL_SCRIPT_BASE_URL` | Install-script only (Linux / macOS) — base URL for the script/lib mirror, the host the installer self-fetches `install-lib.sh` from when it is not co-located beside the script (the `curl ... \| bash` and standalone-download paths). Overrides the default GitHub Pages URL. Useful for testing install scripts against a local mirror. Same `https://` rule as the row above. | URL (no trailing slash) | `http://localhost:9000/collabhost` |
| `COLLABHOST_INSTALL_ALLOW_HTTP` | Install-script only — set to `1` to accept a plain `http://` value in the two rows above when it points at another host. Every installer downloads over HTTPS otherwise, and refuses to follow a redirect from HTTPS to HTTP. With this set, the archive and the checksum it is verified against both arrive unprotected, so the checksum no longer proves anything; the installer prints a warning. | `1` | `1` |

**Caddy binary resolution — two-tier precedence (highest first):**

1. `COLLABHOST_PROXY_BINARY_PATH` — absolute path to any Caddy binary, set in your startup wrapper. Highest precedence; useful for per-invocation overrides.
2. `Proxy:BinaryPath` in `appsettings.json` — absolute path to a Caddy binary. The installer seeds this on first install with the bundled `caddy[.exe]` next to the Collabhost binary, so a fresh install works out of the box. Operator edits to this value are preserved across reinstalls — the installer only seeds when the key is absent or empty.

If neither resolves to an existing file, Collabhost boots with `proxyState = disabled` (see §3). To recover, re-run the installer (which will seed the key when absent), set `COLLABHOST_PROXY_BINARY_PATH` in a startup wrapper, or write an absolute path into `Proxy:BinaryPath` directly.

Operator-relevant framework-standard variables (not Collabhost-specific):

| Variable | Purpose |
|----------|---------|
| `ASPNETCORE_ENVIRONMENT` | Standard .NET env var. Keep unset or `Production` for production installs. The system-scope installer sets it to `Production`. |
| `DOTNET_ENVIRONMENT` | Standard .NET env var (the pre-ASP.NET-Core-6 environment name; `ASPNETCORE_ENVIRONMENT` takes precedence for ASP.NET hosting). The system-scope installer sets **both** `DOTNET_ENVIRONMENT` and `ASPNETCORE_ENVIRONMENT` to `Production` defensively. If you override the environment via a drop-in, set both. |
| `ASPNETCORE_CONTENTROOT` | Standard ASP.NET Core content-root path. Set by the system-scope installer to `/opt/collabhost` so `wwwroot/` resolves to `/opt/collabhost/wwwroot/` under the canonical split layout (binary in `/opt`, data in `/var/lib`). **Unset in user-scope**, where the content root is the binary's directory. If the portal doesn't load from a custom system-scope install path, this is the variable to check. |
| `Logging__LogLevel__Default` | Standard ASP.NET Core log-level knob. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Standard OpenTelemetry OTLP endpoint. No-op when empty. See §5.4.1 for forwarding telemetry to an external collector. |

Setting a blank / whitespace value for any `COLLABHOST_*` variable is treated
as unset — the effective value falls through to `appsettings.json`, then to
the built-in default. This blank-is-unset behavior is Collabhost-specific and
only applies to the `COLLABHOST_*` variables above.

**Collabhost self-binary bundle extraction (`DOTNET_BUNDLE_EXTRACT_BASE_DIR`).** Collabhost ships as a self-contained single-file binary. On every cold start the .NET host extracts embedded native libraries to a writable directory. The system-scope installer (`install-system.sh`) sets `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to `${DATA_ROOT}/dotnet-bundle` (i.e. `/var/lib/collabhost/dotnet-bundle`) in the systemd unit — under `DATA_ROOT` so the unit's existing `ReadWritePaths` already covers it and a full teardown (`rm -rf /var/lib/collabhost`) reaps it automatically. No operator action is required on a standard system-scope install.

**Hosted single-file dotnet-app bundle extraction (auto-provisioned).** A
self-contained single-file `dotnet publish` app must extract its embedded
native libraries to a writable directory on every cold start. For every hosted
**single-file self-contained dotnet-app**, Collabhost provisions a per-app
extraction directory at `{data-directory}/app-bundles/<app-slug>/` (under the
same data root as `COLLABHOST_DATA_PATH`, so the system-scope unit's existing
writable paths cover it) and points the app's `DOTNET_BUNDLE_EXTRACT_BASE_DIR`
there automatically. Provisioning is **gated**: it fires only when the app type
is `dotnet-app`, the on-disk artifact actually self-extracts (a single-file
publish — a framework-dependent or non-single-file publish does no extraction
and receives no injection), and the operator has not already pinned the
variable. This is created lazily by the running service on first start,
removed when the app is deleted, and requires no operator action on any install
scope. To override it for a specific app — for example, to point a large
single-file app at a faster disk — set `DOTNET_BUNDLE_EXTRACT_BASE_DIR` in that
app's environment variables on the dashboard; an operator-set value always wins
over the auto-provisioned default.

#### 5.4.1 Pointing OpenTelemetry at an external collector

Collabhost ships with OpenTelemetry instrumentation wired in (traces, metrics,
and logs) but **no exporter is active by default** in a published install.
Telemetry is collected in-process and discarded unless an OTLP endpoint is
configured. To forward it somewhere — a managed observability provider
(Honeycomb, Grafana Cloud, Datadog, New Relic, etc.) or a local collector
(Jaeger, the OpenTelemetry Collector, Aspire dashboard) — set the standard
OTel SDK env vars on the running process.

The load-bearing variable is `OTEL_EXPORTER_OTLP_ENDPOINT`. When it's set to
a non-empty value, Collabhost activates the OTLP exporter at startup; when
unset or blank, the exporter is a no-op. The other variables in the table
below are picked up by the OpenTelemetry .NET SDK directly — Collabhost does
not parse or validate them, so any value that the SDK accepts will work.

| Variable | Purpose |
|----------|---------|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP endpoint URL. Activates the exporter when non-empty. Example: `https://api.honeycomb.io:443`. |
| `OTEL_EXPORTER_OTLP_HEADERS` | Comma-separated `key=value` pairs. The standard place to put an API key for managed providers. Example: `x-honeycomb-team=YOUR_KEY`. |
| `OTEL_SERVICE_NAME` | Service name attached to spans/metrics/logs. Defaults to the assembly name; set this if multiple Collabhost instances report to the same backend. Example: `collabhost-prod`. |
| `OTEL_RESOURCE_ATTRIBUTES` | Comma-separated `key=value` resource attributes. Useful for tagging environment, host, region. Example: `deployment.environment=prod,host.name=homelab`. |

The OTel SDK supports many more env vars (timeouts, protocol selection,
compression, certificate paths). The four above are the operator-relevant
floor. Refer to the
[OpenTelemetry SDK environment variable spec](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/configuration/sdk-environment-variables.md)
for the full list.

**Worked example — Honeycomb.** [Honeycomb](https://www.honeycomb.io/)
accepts OTLP/HTTP on its public endpoint with an API key in
`OTEL_EXPORTER_OTLP_HEADERS`:

```text
OTEL_EXPORTER_OTLP_ENDPOINT  = https://api.honeycomb.io:443
OTEL_EXPORTER_OTLP_HEADERS   = x-honeycomb-team=YOUR_API_KEY
OTEL_SERVICE_NAME            = collabhost
OTEL_RESOURCE_ATTRIBUTES     = deployment.environment=prod
```

(For a local collector instead, point `OTEL_EXPORTER_OTLP_ENDPOINT` at your
collector — e.g. `http://localhost:4317` for OTLP/gRPC against a Jaeger
all-in-one container or the OpenTelemetry Collector. The export-side knobs
are the same; only the endpoint changes.)

How to set these depends on which install shape you're running.

`OTEL_EXPORTER_OTLP_HEADERS` carries your API key, so under systemd it goes
in a file only its owner can read, referenced with `EnvironmentFile=`. Never
put it on an `Environment=` line: those values are unit properties that
`systemctl show` prints, and for a system-wide unit any local user can run
that (§5.5.1).

**Linux user-scope (`install.sh` / `collabhost.user.service`).** Either
add the lines to your startup wrapper alongside the other `COLLABHOST_*`
exports (§5.2) or, if you're running under the bundled user-scope systemd
template, put the key in a private file and the rest in a drop-in:

```sh
mkdir -p ~/.config/collabhost ~/.config/systemd/user/collabhost.service.d
touch ~/.config/collabhost/otel.env && chmod 600 ~/.config/collabhost/otel.env
echo 'OTEL_EXPORTER_OTLP_HEADERS=x-honeycomb-team=YOUR_API_KEY' > ~/.config/collabhost/otel.env
cat > ~/.config/systemd/user/collabhost.service.d/otel.conf <<'EOF'
[Service]
EnvironmentFile=%h/.config/collabhost/otel.env
Environment="OTEL_EXPORTER_OTLP_ENDPOINT=https://api.honeycomb.io:443"
Environment="OTEL_SERVICE_NAME=collabhost"
Environment="OTEL_RESOURCE_ATTRIBUTES=deployment.environment=prod"
EOF
systemctl --user daemon-reload
systemctl --user restart collabhost.service
```

**Linux system-scope (`install-system.sh`).** Put the key in a root-only
file (systemd reads it as root before starting the service), then add a
drop-in under `/etc/systemd/system/collabhost.service.d/` (do not edit
`/etc/systemd/system/collabhost.service` directly — see §5.5.2 for why):

```sh
sudo install -m 0600 -o root -g root /dev/null /etc/collabhost/otel.env
echo 'OTEL_EXPORTER_OTLP_HEADERS=x-honeycomb-team=YOUR_API_KEY' | sudo tee /etc/collabhost/otel.env >/dev/null
sudo systemctl edit collabhost.service
# In the editor, add:
#   [Service]
#   EnvironmentFile=/etc/collabhost/otel.env
#   Environment="OTEL_EXPORTER_OTLP_ENDPOINT=https://api.honeycomb.io:443"
#   Environment="OTEL_SERVICE_NAME=collabhost"
#   Environment="OTEL_RESOURCE_ATTRIBUTES=deployment.environment=prod"
sudo systemctl daemon-reload
sudo systemctl restart collabhost.service
```

(`install -m 0600 ... /dev/null <file>` creates an empty file, or empties an
existing one, with the right owner and mode; `tee` then writes into it without
changing either.)

The drop-in and the env file are preserved across upgrades: systemd merges
drop-ins on top of the base unit (§5.5.2), and the installer never touches
either file.

**Windows user-scope (`install.ps1`).** Set the variables in your startup
wrapper (§5.3):

```powershell
$env:OTEL_EXPORTER_OTLP_ENDPOINT = 'https://api.honeycomb.io:443'
$env:OTEL_EXPORTER_OTLP_HEADERS  = 'x-honeycomb-team=YOUR_API_KEY'
$env:OTEL_SERVICE_NAME           = 'collabhost'
$env:OTEL_RESOURCE_ATTRIBUTES    = 'deployment.environment=prod'

& .\collabhost.exe
```

For a permanent user-level setting outside the wrapper, use
`[Environment]::SetEnvironmentVariable(...)` with the `'User'` target — the
variables apply to subsequent PowerShell sessions and to processes launched
from File Explorer:

```powershell
[Environment]::SetEnvironmentVariable('OTEL_EXPORTER_OTLP_ENDPOINT', 'https://api.honeycomb.io:443', 'User')
[Environment]::SetEnvironmentVariable('OTEL_EXPORTER_OTLP_HEADERS',  'x-honeycomb-team=YOUR_API_KEY', 'User')
[Environment]::SetEnvironmentVariable('OTEL_SERVICE_NAME',           'collabhost',                   'User')
[Environment]::SetEnvironmentVariable('OTEL_RESOURCE_ATTRIBUTES',    'deployment.environment=prod',  'User')
```

**Windows system-scope (`install-system.ps1`).** The Windows Service Control
Manager stores per-service environment variables in the registry, in a
`REG_MULTI_SZ` value named `Environment` under the service's registry key.
Edit it from elevated PowerShell:

```powershell
# Elevated PowerShell. Service must be stopped before the edit takes effect
# on the next start.
Stop-Service Collabhost

$key = 'HKLM:\SYSTEM\CurrentControlSet\Services\Collabhost'
$values = @(
    'OTEL_EXPORTER_OTLP_ENDPOINT=https://api.honeycomb.io:443'
    'OTEL_EXPORTER_OTLP_HEADERS=x-honeycomb-team=YOUR_API_KEY'
    'OTEL_SERVICE_NAME=collabhost'
    'OTEL_RESOURCE_ATTRIBUTES=deployment.environment=prod'
)
New-ItemProperty -Path $key -Name 'Environment' -PropertyType MultiString -Value $values -Force | Out-Null

Start-Service Collabhost
```

To inspect the current value: `(Get-ItemProperty $key).Environment`. To
remove the override entirely: `Remove-ItemProperty -Path $key -Name 'Environment'`.

The `Environment` registry value is read by the SCM at service-start time
and pushed into the service process's environment block — restart the service
for changes to take effect. `sc.exe config Collabhost ...` does **not**
expose a flag for environment variables (the `obj=` / `start=` / `binPath=`
knobs are the only fields it manages); the registry edit above is the
canonical mechanism.

This override survives `install-system.ps1 -Version vX.Y.Z` upgrades — the
upgrade re-applies `sc.exe config` (idempotent for the SCM-managed knobs)
but does not touch the `Environment` registry value. Plain `-Uninstall`
removes the service registration and the entire registry key with it; if
you want to keep your OTel configuration across uninstall-then-reinstall,
copy the value out first.

### 5.5 Running as a service

Five service-wrapper shapes ship in v1: two on Linux, two on Windows, and an
operator-driven path on macOS (no shipped template, documented as a worked
recipe). On Linux and Windows, pick based on who owns the host:

| Shape | Platform | Best for | Layout | Privileges |
|-------|----------|----------|--------|------------|
| **Linux user-scope** (`install.sh` + `collabhost.user.service`) | Linux | Single-operator homelab; you own the box and your shell. No admin handoff planned. | Everything in `~/.collabhost/`. Service runs as your login user. | None beyond your shell. `loginctl enable-linger` keeps the unit alive across logout. |
| **Linux system-scope** (`install-system.sh`) | Linux | Servers; multi-operator handoff; a "production" install you'd hand to a new admin without explanation. | Canonical `/opt/`, `/etc/`, `/var/lib/` split. Service runs as a dedicated `collabhost` system user. | Root (sudo) at install time and for upgrades. The running service is unprivileged. |
| **Windows user-scope** (`install.ps1 -RegisterUserService`) | Windows | A single-operator install you own, where you still want boot-survival without an interactive login. The Windows analog of Linux user-scope + lingering. | Everything in `%USERPROFILE%\.collabhost\bin\`. Service runs under a passwordless machine-managed virtual account by default (no password needed — works for Microsoft-account / PIN sign-ins); optionally your own account (`-RunAsCurrentUser`) or a dedicated account (`-ServiceCredential`). See §5.5.5. | Administrator-elevated PowerShell at register/unregister time; the plain install needs none. |
| **Windows system-scope** (`install-system.ps1`) | Windows | Workstations or servers where you want the service running across logout/reboot. The standard Windows shape. | `%ProgramFiles%\Collabhost\` (binaries, read-only to the service) + `%ProgramData%\Collabhost\` (data/config/logs, writable to the service). Service runs under the least-privilege virtual account `NT SERVICE\Collabhost`. | Administrator-elevated PowerShell at install time and for upgrades. |

All shapes ship the same binary and the same config keys. The choice is about
**filesystem layout and who owns the process**, not features.

The two Windows service shapes are **alternatives, not co-residents**: each runs the
bundled Caddy front door on `:80` / `:443` (Windows does not gate low ports by account —
see §5.5.5), so a single host runs the user-scope *or* the system-scope service, not both.

#### 5.5.1 User-scope service (default `install.sh` flow)

For a persistent user-scope install, a systemd unit template ships at:

```
https://github.com/MrBildo/collabhost/blob/main/systemd/collabhost.user.service
```

Download or copy the file into `~/.config/systemd/user/collabhost.service`,
edit the `WorkingDirectory` and `ExecStart` lines if you installed somewhere
other than `$HOME/.collabhost/bin`, and enable:

```sh
loginctl enable-linger "$USER"          # keep the user manager alive after logout
systemctl --user daemon-reload
systemctl --user enable --now collabhost.service
```

Logs flow to `journald`:

```sh
journalctl --user -u collabhost -f
```

The template carries commented-out `Environment=` lines for ordinary
overrides (`COLLABHOST_DATA_PATH`, `COLLABHOST_PROXY_BASE_DOMAIN`). See §5.4
for the full reference.

**Secrets go in an environment file, not on an `Environment=` line.** An
`Environment=` value is a property of the unit: anyone who can query the
service manager reads it with `systemctl show` (for a system-wide unit, that is
every local user, whatever the mode of the file it came from). For the admin
key (`COLLABHOST_ADMIN_KEY`) or a DNS provider's API token
(`CLOUDFLARE_API_TOKEN`), create a file only you can read, one `NAME=value` per
line, and point the unit at it; the template carries the commented-out line:

```sh
mkdir -p ~/.config/collabhost
touch ~/.config/collabhost/secrets.env && chmod 600 ~/.config/collabhost/secrets.env
# add e.g.  CLOUDFLARE_API_TOKEN=...  to the file, then in the unit:
#   EnvironmentFile=%h/.config/collabhost/secrets.env
```

`systemctl show` reports only the file's path. For the system-scope unit the
same shape applies with a root-owned file, mode 0600 (§5.4.1 has a worked
example).

**File permissions.** `install.sh` writes `appsettings.json` and
`appsettings.shipped.json` readable and writable by you only (mode 0600), and
creates the data directory (`data/` beside the binary, or
`$COLLABHOST_DATA_PATH` if it is set when you run the installer) as mode 0700,
whatever your shell's umask. Nothing else it creates is writable by another
user either, whatever your umask: the install directory and any directories
above it that it creates, the files it copies in, and your shell startup file
(`~/.bashrc`, `~/.zshrc` or `~/.profile`) if it creates one. On every run it
also removes group and other write permission from the install directory, its
`LICENSES/` folder and, in the default layout, `~/.collabhost`, so no other
user can replace the binary through any of them. Re-running the installer
repairs those modes if they were loosened, including on an install made by an
earlier release. It does not change a shell startup file an earlier release
created: see §8.0 if you installed from a shell with `umask 000`. Directories
above those are left as they are: your home
directory, and the parents of a custom `--install-path` that already existed.
Make sure no other user can write to them, because write permission on a
directory is enough to rename what is inside it and put something else in its
place.

The user unit template sets `UMask=0077`, so what Collabhost and your apps
create while running is yours only too: that covers a data directory you set
with `COLLABHOST_DATA_PATH` in the unit rather than when running the
installer, and the database inside it. A unit copied from an earlier release
does not have that line; add `UMask=0077` under `[Service]`, then run
`systemctl --user daemon-reload` and restart the service.

#### 5.5.2 System-scope service (`install-system.sh`)

Lays the canonical Linux server layout and installs a system-level systemd
unit running under a dedicated `collabhost` system user:

```sh
curl -fsSL https://mrbildo.github.io/collabhost/install-system.sh | sudo bash
```

Or download first and read before running (recommended for a server-class
install):

```sh
curl -fsSL https://mrbildo.github.io/collabhost/install-system.sh -o install-system.sh
less install-system.sh
sudo bash install-system.sh
```

Pin to a specific release with `--version vX.Y.Z` or `COLLABHOST_VERSION=vX.Y.Z`.

Unlike the user-scope `install.sh` (which takes `--install-path`),
`install-system.sh` lays a **fixed canonical layout** — there is no
`--install-path` flag, and the `/opt` + `/etc` + `/var/lib` split is the
contract. To move an existing install onto it from non-canonical paths, see the
consolidation note at the end of this section.

**What the script creates:**

| Path | Owner | Purpose |
|------|-------|---------|
| `/opt/collabhost/bin/collabhost`, `/opt/collabhost/bin/caddy` | root | Binaries (read-only for the service) |
| `/opt/collabhost/wwwroot/` | root | Portal SPA assets |
| `/opt/collabhost/INSTALL.md`, `/opt/collabhost/LICENSES/` | root | Documentation |
| `/etc/collabhost/appsettings.json` | root:collabhost (0640) | Operator-facing config |
| `/etc/collabhost/appsettings.shipped.json` | root:collabhost (0640) | Smart-merge baseline (do not edit) |
| `/var/lib/collabhost/data/` | collabhost:collabhost (0750) | SQLite DB + pre-migration backups |
| `/var/lib/collabhost/user-types/` | collabhost:collabhost (0750) | Operator-authored AppType JSON |
| `/var/lib/collabhost/caddy/` | collabhost:collabhost (0750) | Caddy CA / account / cert storage |
| `/var/log/collabhost/` | collabhost:collabhost (0750) | Crash logs |
| `/etc/systemd/system/collabhost.service` | root | System-scope systemd unit |

The systemd unit sets `AmbientCapabilities=CAP_NET_BIND_SERVICE` so the
bundled Caddy can bind `:80`/`:443` without root and **without** per-binary
`setcap`. This is the load-bearing line that keeps the system-install free of
the "cap stripped on `cp` upgrade" failure mode.

**The sandbox.** The unit runs Collabhost inside a systemd sandbox, and every
app Collabhost runs is a child of the service, so **your hosted apps run inside
the same sandbox**. It is sized for ordinary web apps (.NET, Node, static
sites, Go or Python services that listen on a port and write to their data
path); those are unaffected. `systemd-analyze security collabhost` scores the
unit. What it blocks, and the drop-in line that relaxes it for an app that
genuinely needs it:

| Blocked for Collabhost and every hosted app | Unit settings | To allow it, add to a drop-in |
|---|---|---|
| Writing anywhere except `/var/lib/collabhost` and `/var/log/collabhost`. `/etc/collabhost` is read-only to the service (only the installer writes it); `/home` is hidden. | `ProtectSystem=strict`, `ReadWritePaths=`, `ProtectHome=true` | `ReadWritePaths=/the/path` (adds to the list) |
| New files readable by other users: files are created `0640`, directories `0750` at most | `UMask=0027` | `UMask=0022` |
| Gaining privileges: setuid and setgid binaries run without their extra privileges, and setting the setuid or setgid bit fails. (A setuid-root helper such as `sudo` could not act as root under earlier releases either: the unit's capability bounding set has only ever allowed binding low ports.) | `NoNewPrivileges=yes`, `RestrictSUIDSGID=yes` | `NoNewPrivileges=no` and `RestrictSUIDSGID=no`. A helper that needs root still will not get it; run it outside Collabhost. |
| Hardware devices: GPUs, serial/USB adapters, `/dev/kvm`. A minimal `/dev` (`null`, `zero`, `random`, `urandom`, `tty`, `pts`, `shm`) remains. | `PrivateDevices=yes` | `PrivateDevices=no`, plus the device's group for the `collabhost` user |
| Creating namespaces: `unshare`, rootless containers, a browser sandbox that needs user namespaces | `RestrictNamespaces=yes` | `RestrictNamespaces=user` (or the types needed) |
| Socket families other than local, IPv4, IPv6 and netlink: raw packet capture, Bluetooth | `RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK` | `RestrictAddressFamilies=AF_PACKET` (adds to the list) |
| 32-bit (non-native) binaries on a 64-bit host | `SystemCallArchitectures=native` | `SystemCallArchitectures=` (empty clears it) |
| Seeing other users' processes in `/proc` | `ProtectProc=invisible` | `ProtectProc=default` |
| Kernel tunables (`/proc/sys`), modules, kernel log, the system clock, the hostname, the cgroup tree, realtime scheduling, personality changes | `ProtectKernelTunables=`, `ProtectKernelModules=`, `ProtectKernelLogs=`, `ProtectClock=`, `ProtectHostname=`, `ProtectControlGroups=`, `RestrictRealtime=`, `LockPersonality=` (all `yes`) | The matching setting `=no` |

Relaxing a setting relaxes it for Collabhost and for every hosted app. If one
app needs much more than this (a container runtime, device access), consider
running it outside Collabhost and fronting it with an `external-route` app
(§5.7).

**Verify the install:**

```sh
systemctl status collabhost
journalctl -u collabhost --since '5 min ago'
curl http://localhost:58400/api/v1/status
```

On a fresh install, read the admin key from the key file. It is written once on
first boot and kept out of the journal (see §2):

```sh
sudo cat /var/lib/collabhost/data/initial-admin-key.txt
```

Delete the file once you have stored the key.

**Customize the unit:** do not edit `/etc/systemd/system/collabhost.service`
directly — `install-system.sh` overwrites it on every upgrade. Instead, drop
overrides under `/etc/systemd/system/collabhost.service.d/`:

```sh
sudo systemctl edit collabhost.service     # opens an override editor
sudo systemctl daemon-reload
sudo systemctl restart collabhost
```

The override file you create is preserved across upgrades because systemd
merges drop-ins on top of the base unit.

**Edit `/etc/collabhost/appsettings.json`** for persistent config changes
(e.g., `Proxy:BaseDomain`, `Proxy:DnsProvider`). Changes survive upgrades —
the smart-merge in §8.2 preserves operator edits.

**Upgrade:**

```sh
curl -fsSL https://mrbildo.github.io/collabhost/install-system.sh -o install-system.sh
sudo bash install-system.sh                # latest
sudo bash install-system.sh --version v1.2.3  # pinned
```

The unit is `restart`ed automatically at the end of the upgrade. Data and
Caddy storage are preserved; binaries, `wwwroot/`, the unit itself, and
`LICENSES/` are refreshed.

Fetch the current `install-system.sh` before upgrading (the first line above).
The unit file is written by the script itself, so a copy of the script saved
from an earlier release installs that release's unit. The one-liner
(`curl ... | sudo bash`) always runs the current script.

Upgrading a v1.9.x (or earlier) install applies the sandbox described above
with no other step. If you added drop-ins under
`/etc/systemd/system/collabhost.service.d/`, they still apply on top; check
any that relied on a hosted app running `sudo`, using a device or a
namespace, or writing to `/etc/collabhost`, and add the matching line from the
sandbox table.

One drop-in now needs a second line: `Delegate=yes`, which hands the service's
cgroup to Collabhost so it can put each app in a cgroup of its own. The unit
now sets `ProtectControlGroups=yes`, which keeps the cgroup tree read-only, so
`Delegate=yes` on its own no longer turns that on. Nothing fails; the only
sign is one line Collabhost logs at startup ("Linux process containment
unavailable: no writable cgroup v2"), after which it stops and kills each app
through its process group instead. To keep per-app cgroups, add
`ProtectControlGroups=no` to the same drop-in:

```ini
[Service]
Delegate=yes
ProtectControlGroups=no
```

**Uninstall:**

```sh
sudo systemctl disable --now collabhost
sudo rm /etc/systemd/system/collabhost.service
sudo systemctl daemon-reload
sudo rm -rf /opt/collabhost /etc/collabhost /var/lib/collabhost /var/log/collabhost
sudo userdel collabhost     # group goes with --user-group convention
```

**If you already have a `/opt/collabhost/` install from before this script
existed,** review the script first (`less install-system.sh`) — `install-system.sh`
will overwrite `/opt/collabhost/bin/collabhost`, `/opt/collabhost/bin/caddy`,
`/opt/collabhost/wwwroot/`, `/opt/collabhost/INSTALL.md`, `/opt/collabhost/LICENSES/`,
and `/etc/systemd/system/collabhost.service`. It will smart-merge any existing
`/etc/collabhost/appsettings.json` (preserving operator edits) and leave
`/var/lib/collabhost/` untouched. If your hand-rolled install used different
paths (e.g., a different config dir or data root), consolidate first (steps
below) or stay on your hand-rolled layout — `install-system.sh` does not
relocate files from non-canonical paths.

**Consolidating a non-canonical install onto the canonical layout.** If your
existing install lives outside the `/opt` + `/etc` + `/var/lib` split, move it
onto the canonical layout with a clean re-install:

1. Stop the existing install (whatever supervises it — a hand-rolled unit, a
   foreground launch, etc.).
2. Set your state aside: copy `data/` (and your Caddy storage directory, if it
   sits elsewhere) to a safe location, and note any `appsettings.json`
   customizations.
3. Remove the non-canonical files so nothing stale shadows the new layout.
4. Run `install-system.sh` — it lays the canonical `/opt` + `/etc` +
   `/var/lib` layout from scratch.
5. Relocate your saved `data/` into `/var/lib/collabhost/data/` (and Caddy
   storage into `/var/lib/collabhost/caddy/`) with `collabhost:collabhost`
   ownership, re-apply your `appsettings.json` edits to
   `/etc/collabhost/appsettings.json`, and restart the service. §8.3 step 6
   covers this cross-layout relocation and the ownership match in full.

#### 5.5.3 Service equivalents (legacy / macOS)

For Windows operators on v1.3 and later, the canonical paths are native and
ship in the box: `install-system.ps1` for a system-scope service (§5.5.4), or
`install.ps1 -RegisterUserService` for a user-scope service that runs under a
passwordless machine-managed account by default (§5.5.5). NSSM is no longer
needed for either. The NSSM-based recipe
was the operator-driven shape on v1.2 and earlier; it still works against the
foreground binary if you have an existing rollout, but new installs should use
one of the native paths.

**Migrating an existing NSSM rollout to the canonical service.** If you run
Collabhost under NSSM from a v1.2-or-earlier rollout, move to the supported
`install-system.ps1` Windows service:

1. Stop and remove the NSSM service (from an elevated PowerShell):

   ```powershell
   nssm stop Collabhost
   nssm remove Collabhost confirm
   ```

2. Note where the NSSM install kept its state. NSSM pointed at a foreground
   binary in a directory you chose, so `data/` and `appsettings.json` sit next
   to that binary, not under `%ProgramData%\Collabhost\`. Copy both aside if
   they are not already in the canonical location.
3. Run the canonical installer from an elevated PowerShell (§5.5.4):

   ```powershell
   iwr -UseBasicParsing https://mrbildo.github.io/collabhost/install-system.ps1 | iex
   ```

4. If you set state aside in step 2, copy it into the canonical layout —
   `data/` to `%ProgramData%\Collabhost\data\`, your `appsettings.json` edits
   into `%ProgramData%\Collabhost\config\appsettings.json` — then restart the
   service (`Restart-Service Collabhost`). First boot against the existing
   database runs the standard upgrade path (§8.1).

For macOS, Collabhost does not ship a bundled service installer — the binary
runs cleanly in the foreground (§1), and operators who want boot-survival
drive `launchd` directly:

**macOS — launchd.** Drop a property-list at
`~/Library/LaunchAgents/dev.collabhost.plist` (per-user; service starts on
login) or `/Library/LaunchDaemons/dev.collabhost.plist` (system-wide; starts
at boot, requires root):

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN"
  "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>             <string>dev.collabhost</string>
  <key>ProgramArguments</key>  <array>
    <string>/Users/you/.collabhost/bin/collabhost</string>
  </array>
  <key>WorkingDirectory</key>  <string>/Users/you/.collabhost/bin</string>
  <key>RunAtLoad</key>         <true/>
  <key>KeepAlive</key>         <true/>
  <key>StandardOutPath</key>   <string>/Users/you/.collabhost/bin/collabhost.log</string>
  <key>StandardErrorPath</key> <string>/Users/you/.collabhost/bin/collabhost.log</string>
</dict>
</plist>
```

Then `launchctl load ~/Library/LaunchAgents/dev.collabhost.plist`. Privileged
ports on macOS are unrestricted for processes launched by `launchd` regardless
of user, so binding `:443` "just works" without a capability dance.

The macOS wrapper is operator-authored — no Collabhost-shipped template, no
post-install verification beyond what the wrapper itself reports. If a
bundled installer for macOS proves valuable, it would land in a later
release; for now, the foreground-launch path (§1) plus a hand-rolled
`launchd` plist is the supported shape.

#### 5.5.4 System-scope service on Windows (`install-system.ps1`)

Lays the canonical Windows server layout and registers Collabhost as a
Windows Service running under the dedicated, least-privilege virtual account
`NT SERVICE\Collabhost`. The `%ProgramFiles%` side stays read-only to the
service; the writable `%ProgramData%` directories are granted to the account
explicitly. This is the Windows analog of the Linux system install's
dedicated `collabhost` service user. Requires an administrator-elevated
PowerShell.

```powershell
# Run from an elevated PowerShell:
iwr -UseBasicParsing https://mrbildo.github.io/collabhost/install-system.ps1 | iex
```

Or download first and read before running (recommended for a server-class
install):

```powershell
# Elevated PowerShell:
iwr -UseBasicParsing https://mrbildo.github.io/collabhost/install-system.ps1 -OutFile install-system.ps1
notepad install-system.ps1
.\install-system.ps1
```

Pin to a specific release with `-Version vX.Y.Z` or
`$env:COLLABHOST_VERSION = 'vX.Y.Z'`.

`install-system.ps1` hard-fails if PowerShell isn't elevated (it does
**not** prompt UAC and re-launch — that path doesn't compose cleanly with
`iwr | iex`). If you see the elevation message, right-click PowerShell and
"Run as administrator" before re-running.

**What the script creates:**

| Path | Service-account access | Purpose |
|------|-----------------------|---------|
| `%ProgramFiles%\Collabhost\bin\collabhost.exe`, `caddy.exe` | read-only | Binaries |
| `%ProgramFiles%\Collabhost\wwwroot\` | read-only | Portal SPA assets |
| `%ProgramFiles%\Collabhost\INSTALL.md`, `LICENSES\` | read-only | Documentation |
| `%ProgramData%\Collabhost\config\appsettings.json` | read-only | Operator-facing config |
| `%ProgramData%\Collabhost\config\appsettings.shipped.json` | read-only | Smart-merge baseline (do not edit) |
| `%ProgramData%\Collabhost\data\` | read/write | SQLite DB + pre-migration backups |
| `%ProgramData%\Collabhost\user-types\` | read/write | Operator-authored AppType JSON |
| `%ProgramData%\Collabhost\caddy\` | read/write | Caddy CA / account / cert storage |
| `%ProgramData%\Collabhost\logs\` | read/write | Crash logs |
| `%ProgramData%\Collabhost\dotnet-bundle\` | read/write | Single-file native-library extract dir |

The service is registered with name `Collabhost`, startup type
`Automatic (Delayed Start)`, dependency on `Tcpip` (so the network stack
is up before the service starts), and the virtual account
`NT SERVICE\Collabhost` as the security principal. A virtual account is a
managed local identity the Windows Service Control Manager provisions
automatically — there is no password and no separate account to create or
delete. The installer grants it Modify on each writable `%ProgramData%`
directory above (the `icacls` grants), and read-only on `config\` (the service
reads `appsettings.json` but never writes config at runtime — matching the
Linux install's read-only `appsettings.json` posture); `%ProgramFiles%\Collabhost\`
is never granted, so the running service cannot modify its own binaries or
Portal assets.

`%ProgramData%\Collabhost\` does **not** inherit the permissions of
`%ProgramData%`, which let every local user read files there and create new
ones. The installer breaks inheritance at `%ProgramData%\Collabhost\` so only
`SYSTEM`, `Administrators` and the service account can reach it. That matters
because `config\` holds the admin key when you set one, `data\` holds the
database, and `caddy\` holds the private key of the local certificate
authority you may have trusted on other devices (§9.11). This is the Windows
equivalent of the Linux install's `0750` data directories. Every run of the
script, including an upgrade, re-applies these permissions: it makes
`Administrators` the owner of everything under `%ProgramData%\Collabhost\`,
resets any permission changes made by hand inside it, and empties
`dotnet-bundle\` (the service re-extracts its native libraries there on the
next start).

Before it stops the service, the script also looks for anything under
`%ProgramData%\Collabhost\` it did not create: an item owned by another
account, an item `Administrators` cannot open, or an item whose permissions
have been switched off from inheriting. It takes each one back (makes
`Administrators` the owner and resets its permissions) and names it in its
output. If it finds a **junction or symbolic link** anywhere in that folder, it
stops and names the link without changing anything and without stopping the
service, because a permission change applied through a link lands on whatever
the link points at. Collabhost never creates links there. Delete the link
itself (`rmdir <path>` for a directory link, `del <path>` for a file link;
neither touches the target) and re-run. To keep data on another drive, set its
location in `appsettings.json` instead of linking the folder.

The service binds the privileged ports `:80` / `:443` (via the bundled
Caddy) directly. Unlike Linux, Windows does not restrict low-numbered ports
to privileged accounts, so the virtual account binds them without a
capability grant — there is no Windows equivalent of Linux's
`setcap` / `AmbientCapabilities` dance. (See §9.10.1 for the privileged-port
topic.)

Crash-recovery is wired via `sc.exe failure`: the service auto-restarts
after the first and second failures (5-second delay each); the third
failure takes no action so the operator can inspect the crash log without
fighting an infinite restart loop. The failure counter resets every 24
hours.

**Verify the install:**

```powershell
sc.exe query Collabhost
curl http://localhost:58400/api/v1/status

# Dashboard reachability check -- exercises the canonical layout split.
# This is the load-bearing assertion: it confirms wwwroot/, appsettings.json,
# and the operator-facing data directories all resolved correctly under SCM
# launch (not just the API listener). See §9.11 for trusting the bundled CA.
curl -k https://collabhost.collab.internal/
```

The dashboard response should be HTTP 200 with a body starting with
`<!DOCTYPE html>`. If you see HTTP 401, the SPA shell middleware didn't pick
up `wwwroot/` — check §9.10 for diagnosis.

On a fresh install, read the admin key from the key file, written once on first
boot (see §2). In an elevated PowerShell:

```powershell
Get-Content "$env:ProgramData\Collabhost\data\initial-admin-key.txt"
```

Delete the file once you have stored the key. The key does not go to the
Application event log; the installer still pre-registers the `Collabhost`
event source so the service's warnings and errors can reach that log under the
virtual account (a limited account cannot create the source itself the way
`LocalSystem` could). If you can't find the key file, use the configured-key
break-glass path: set `Auth:AdminKey` in
`%ProgramData%\Collabhost\config\appsettings.json` to a known value and
restart the service (`Restart-Service Collabhost`). See §2 for the
break-glass behavior.

**Customize the service:** do not edit the registration directly. The
canonical knobs are:

- **`appsettings.json` at `%ProgramData%\Collabhost\config\appsettings.json`**
  — persistent operator config (`Proxy:BaseDomain`, `Proxy:DnsProvider`,
  `Hosting:ListenAddress`, etc.). Changes survive upgrades; the smart-merge
  in §8.2 preserves operator edits.
- **`sc.exe config Collabhost ...`** — service-level knobs (binary path,
  startup type, dependencies, logon account).
- **Registry under `HKLM\SYSTEM\CurrentControlSet\Services\Collabhost\`**
  — the SCM stores configuration here. Edit only if you know exactly what
  you're doing.

The service-config block has no static reference file (the SCM persists it
in the registry, not on disk), so there's no equivalent of systemd's
`/etc/systemd/system/collabhost.service.d/override.conf`.

The default `NT SERVICE\Collabhost` virtual account is already the
least-privilege shape and is what most operators should keep. If you have a
specific reason to run under a different principal — for example a domain
account so the service can reach network resources under that identity —
switch the logon account and grant the new principal the same access the
installer gives the virtual account (the installer's `icacls` grants are scoped
to the virtual account):

```powershell
# Elevated PowerShell. Replace <account>/<password> with your principal.
sc.exe config Collabhost obj= "<account>" password= "<password>"

# Write access on each writable data directory, read-only access on config:
foreach ($d in 'data','user-types','caddy','logs','dotnet-bundle') {
    icacls "$env:ProgramData\Collabhost\$d" /grant "<account>:(OI)(CI)M"
}
icacls "$env:ProgramData\Collabhost\config" /grant "<account>:(OI)(CI)RX"
Restart-Service Collabhost
```

Privileged-port binding needs no extra grant on Windows (see §9.10.1). If
you switch principals and later re-run `install-system.ps1` to upgrade, the
installer re-applies the `NT SERVICE\Collabhost` account and resets the
permissions under `%ProgramData%\Collabhost\` — re-apply your custom principal
and its grants afterward.

**Upgrade:**

```powershell
.\install-system.ps1                        # latest
.\install-system.ps1 -Version v1.2.3        # pinned
```

The script stops the service before overwriting the binary (Windows holds
an exclusive lock on a running EXE — file replacement otherwise fails with
"The process cannot access the file..."), then re-applies the `sc.exe`
configuration (idempotent), re-applies the `%ProgramData%\Collabhost\`
permissions described above, runs the smart-merge against
`appsettings.json`, and restarts the service. Data and Caddy storage are
preserved; binaries, `wwwroot/`, `LICENSES/`, and the service registration
are refreshed. Upgrading an install made by an earlier version of the script,
which left `%ProgramData%\Collabhost\` readable by every local user, applies
the restricted permissions with no further step.

**Before the upgrade, other local users could read that folder:** the database
stores every user key in plain text, and `caddy\` holds the private key of the
local certificate authority. Whether you need to act depends on who else uses
the machine; §8.0 says who should replace keys. If you do:

1. **Replace every key**, the admin key and every user key, Agent and read-only
   keys included, as described in §2.1. Then restart the service
   (`Restart-Service Collabhost`) so that nothing connected with an old key
   stays connected.
2. **If you trusted the local certificate authority on other devices**, replace
   it as described in §9.11.4: stop the service, delete
   `%ProgramData%\Collabhost\caddy\pki\` and
   `%ProgramData%\Collabhost\caddy\certificates\local\`, start the service, then
   on each device import the new root certificate and remove the old one.
3. **Replace any secret you set as a hosted app's environment variable**
   (connection strings, API keys): the database stores those in plain text
   too. Change each one where it was issued, then save the new value in the
   app's settings.
4. **If you use or used Let's Encrypt** (`Proxy:DnsProvider` set), `caddy\`
   also held your site certificates' private keys and the key of the proxy's
   Let's Encrypt account; replace them as described in §9.11.5.

**Uninstall:**

```powershell
.\install-system.ps1 -Uninstall              # preserves %ProgramData%\Collabhost\data\
.\install-system.ps1 -Uninstall -PurgeData   # also clears the operator database
```

Equivalent manual recipe (if the script isn't available):

```powershell
# Elevated PowerShell:
Stop-Service  Collabhost
sc.exe delete Collabhost

# Remove the Application event-log source the installer registered:
[System.Diagnostics.EventLog]::DeleteEventSource('Collabhost')

Remove-Item -Recurse -Force "$env:ProgramFiles\Collabhost"
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\config"
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\logs"
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\caddy"
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\user-types"
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\dotnet-bundle"
# Optional: clear the operator database too.
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\data"
```

The `NT SERVICE\Collabhost` virtual account is auto-managed — deleting the
service registration (`sc.exe delete`) retires it; there is no account to
delete by hand.

The script's `-Uninstall` switch and the recipe above are equivalent in
effect — pick whichever fits your operations workflow.

#### 5.5.5 User-scope service on Windows (`install.ps1 -RegisterUserService`)

If you want a per-user install (everything under `%USERPROFILE%\.collabhost\bin\`,
no `%ProgramFiles%` / `%ProgramData%` layout) but still want it to start at boot
without you logging in, register the user-scope service. This is the Windows
analog of the Linux user-scope shape plus `loginctl enable-linger` (§5.5.1): the
service starts at boot and survives logout and reboot with no interactive login.

Run the normal install with the `-RegisterUserService` switch from an
**administrator-elevated** PowerShell:

```powershell
# Elevated PowerShell. Installs to %USERPROFILE%\.collabhost\bin, then registers
# the boot-start service. No password prompted or required (see "Service account"
# below).
.\install.ps1 -RegisterUserService
```

The plain install writes only under your profile and needs no elevation; the
`-RegisterUserService` switch additionally registers a machine-level Windows
service, so it requires an elevated PowerShell. If you run it without elevation it
stops with a clear message — it does **not** prompt UAC and re-launch (that path
does not compose cleanly with `iwr | iex`).

**Service account — the passwordless default.** By default the service runs under
a **passwordless, machine-managed virtual account**, `NT SERVICE\CollabhostUser` —
the same kind of per-service, SCM-managed account the system-scope install uses
(§5.5.4). Nothing is prompted: it carries no password, the Service Control Manager
grants it the "Log on as a service" right automatically, and the installer grants
it scoped access to your install tree (`%USERPROFILE%\.collabhost\bin`) so it can
read the binary and write its data. This is the right default for most operators,
and it is the **only** shape that works when you sign in with a **Microsoft account
and a PIN** — there is no local password to hand the Service Control Manager (the
MSA password lives with Microsoft, and a Windows Hello PIN is not a service
credential). The trade-off: the service — and any app Collabhost supervises — runs
as the machine-managed account, **not** as you, so it does not carry your user
identity or your ambient file access outside the install tree. For a self-hosted
control plane that is usually exactly what you want. You can select this default
explicitly with `-VirtualAccount` (identical to `-RegisterUserService` with no
account flag).

**Run under your own account — `-RunAsCurrentUser`.** If you want the service to
run as **you** (carrying your identity and your ambient file access — the closest
parallel to Linux `systemctl --user`), add `-RunAsCurrentUser`. You will be
prompted for your account's password (the Service Control Manager needs it to start
the service at boot, before any interactive logon), and the installer grants your
account the "Log on as a service" right. This needs a **usable local password**, so
it is not available for a Microsoft-account / PIN sign-in.

```powershell
# Elevated PowerShell. Prompts for your account password.
.\install.ps1 -RegisterUserService -RunAsCurrentUser
```

**Run under a dedicated account — `-ServiceCredential`.** To run the service under
a **specific account you name** — typically a dedicated, least-privilege service
account (e.g. a local `collabhost-svc` account) — pass its credential:

```powershell
# Elevated PowerShell. Runs the service as the named account.
.\install.ps1 -RegisterUserService -ServiceCredential (Get-Credential)
```

The installer grants the named account the "Log on as a service" right **and**
scoped access to the install tree automatically, so a dedicated account is
**turnkey** — it starts and runs with no manual `icacls` step. (If the account you
name happens to be your own, no filesystem grant is added — you already own the
tree.)

The three account choices are mutually exclusive — pick at most one of
`-VirtualAccount` (the explicit default), `-RunAsCurrentUser`, or
`-ServiceCredential`.

**What the switch does, on top of the normal install:**

- Registers a Windows service named **`CollabhostUser`** (a distinct service
  *name* from the system-scope `Collabhost` service — though the two cannot run on
  one host at once; see the front-door note below), startup type
  `Automatic (Delayed Start)`, with a dependency on `Tcpip`.
- Sets the service account per your choice above (the passwordless virtual account
  by default). For the virtual account the Service Control Manager auto-grants the
  **"Log on as a service"** right; for a real account (`-RunAsCurrentUser` or a
  `-ServiceCredential` account) the installer grants that right explicitly and
  records that it made the grant, so `-UnregisterUserService` can revoke exactly
  what it added (a right the account already held is left alone).
- Grants the service account scoped access to the install tree via `icacls` when
  it does not already own it — the virtual account and a dedicated named account
  both get this grant, so each is turnkey. Your own account already owns the
  tree, so no grant is added there. The grant is **read-only** on the tree and
  **`Modify`** only on the four directories the service writes: `data\` (the
  database, its backups and crash logs), `UserTypes\`, `dotnet-bundle\` and
  `caddy\` (the proxy's storage: the private key of its local certificate
  authority and the certificates it issues; the bundled Caddy keeps it in the
  install directory, and without write access there it can neither create its
  certificate authority nor issue a certificate).
  On the default install directory (`%USERPROFILE%\.collabhost\bin`), the service
  therefore cannot replace `collabhost.exe`, `caddy.exe`, `wwwroot\` or
  `appsettings.json` — this directory is on your `PATH`, and you run `collabhost`
  elevated for `--update-hosts` (§9.10.2). That holds only where nobody else has
  write access to the directory: your profile folder grants none. If you install
  somewhere else with `-InstallPath`, the directory inherits its parent's
  permissions, and some grant every user write access (a folder made directly
  under `C:\` gives Authenticated Users `Modify`). Then any local user, and the
  service account with them, can replace the binaries whatever this grant says.
  The installer warns when it finds such permissions on the install directory or
  on `collabhost.exe`; it does not change permissions on a directory you chose.
  Use the default directory, or remove those permissions yourself.

  If you point any of these somewhere else in `appsettings.json`, grant the
  service account `Modify` on that location yourself: the database, the user
  types directory, crash logs, or the proxy's certificate storage
  (`Proxy:StoragePath` / `COLLABHOST_PROXY_STORAGE_PATH`, where the bundled Caddy
  keeps its certificates and the private key of its local certificate
  authority). The database and user types are checked at startup and fail there
  with a "not writable" error. The certificate storage is not checked at
  startup. Without write access there, the proxy cannot create its certificate
  authority, so its first configuration load fails and it reports `degraded`
  at once. Only where the authority already exists does the failure wait until
  the proxy next issues or renews a certificate.
- Refuses to change permissions if it finds a junction or symbolic link inside
  the install directory, and says which. The check runs before the service is
  stopped, so a refusal leaves the running service as it was. A permission
  change applied through a link lands on whatever the link points at, and the
  installer never creates links there. Delete the link itself (`rmdir <path>` or
  `del <path>`; neither touches the target) and re-run.
- Sets `DOTNET_BUNDLE_EXTRACT_BASE_DIR` for the service to an account-owned
  directory under the install (a service starts with no loaded user profile, so
  the single-file binary's native-library extraction needs a writable location
  told to it explicitly).
- Pre-registers the `Collabhost` Application event-log source, so the service's
  warnings and errors reach the event log under a limited account. (The
  first-boot admin key never goes there; it is saved to a file — see below.)
- Wires crash-recovery (`sc.exe failure`): restart after the first and second
  failures, no action on the third so a crash-loop doesn't fight you.

**The bundled Caddy front door binds `:80` / `:443`.** Like every Collabhost shape,
the user-scope service starts the bundled Caddy reverse proxy on `:80` / `:443` (the
dashboard itself stays on loopback `58400` — see §1); Caddy is the front door, `58400`
is the internal dashboard port, not an alternative to the privileged ports. Windows
does **not** gate low-numbered ports by account, so the service's Caddy binds `:80` /
`:443` under the passwordless virtual account (or whichever account you choose) with no
capability dance — the same reason the system-scope install (§5.5.4) binds them. One
consequence: because **both** Windows service shapes want `:80` / `:443`, they are
**alternatives, not co-residents** — a single host runs the user-scope *or* the
system-scope service, not both (the second to start finds `:80` / `:443` already held,
and its Caddy fails to bind). The two shapes differ in filesystem layout and who owns
the process, not in ports:

| | User-scope (`install.ps1 -RegisterUserService`) | System-scope (`install-system.ps1`) |
|---|---|---|
| Layout | `%USERPROFILE%\.collabhost\bin\` (one tree) | `%ProgramFiles%` (read-only) + `%ProgramData%` (writable) |
| Service account | passwordless virtual account `NT SERVICE\CollabhostUser` by default; optionally your own account (`-RunAsCurrentUser`) or a dedicated account (`-ServiceCredential`) | least-privilege virtual account `NT SERVICE\Collabhost` |
| Password required to register | no (virtual account, default) — yes only for `-RunAsCurrentUser` / `-ServiceCredential` | no (virtual account) |
| Front door on `:80`/`:443` | yes — bundled Caddy binds them (Windows doesn't gate low ports) | yes — bundled Caddy binds them |
| Boot start, no login | yes | yes |
| Multi-operator handoff | account-independent by default; tied to an account with `-RunAsCurrentUser` | yes (account-independent) |
| Elevation | to register/unregister, and to stop, start, or restart the service | install + every upgrade |

**Verify the install:**

```powershell
Get-Service CollabhostUser
curl http://localhost:58400/api/v1/status
```

On a fresh install, read the admin key from the key file, written once on first
boot (see §2):

```powershell
Get-Content "$env:USERPROFILE\.collabhost\bin\data\initial-admin-key.txt"
```

Delete the file once you have stored the key. If you can't find it, use the
configured-key break-glass path: set
`Auth:AdminKey` in `%USERPROFILE%\.collabhost\bin\appsettings.json` to a known
value and restart the service (`Restart-Service CollabhostUser`, from an
elevated PowerShell). See §2.

**Upgrade:** re-run with the same account flag you registered with (add
`-RunAsCurrentUser` or the same `-ServiceCredential` if you used one; the
passwordless default needs no flag). The installer stops the service before
overwriting the binary (Windows locks a running EXE), refreshes the binary /
`wwwroot/` / `LICENSES/`, smart-merges `appsettings.json`, re-applies the service
configuration and the install-tree permissions, and restarts. A service
registered by an earlier version, which gave the service account `Modify` on the
whole install tree, gets the narrower grant on this upgrade with no further step.
A plain re-run without `-RegisterUserService` leaves the service and its
permissions as they were, and warns that it did:

```powershell
.\install.ps1 -RegisterUserService                    # latest, passwordless default
.\install.ps1 -RegisterUserService -RunAsCurrentUser  # latest, runs as your account
.\install.ps1 -RegisterUserService -Version v1.2.3    # pinned
```

Changing the service *account* on an in-place upgrade (e.g. the virtual account ⇄
your own account) is refused with a clear message — run `-UnregisterUserService`
first, then re-register with the account model you want.

**Unregister:** removes the service and, for a real-account install
(`-RunAsCurrentUser` / `-ServiceCredential`), revokes the "Log on as a service"
right the installer granted — leaving your installed files and data in place. (The
passwordless virtual-account default granted no such right — the SCM auto-managed
it — so there is nothing to revoke; the virtual account is retired with the
service, and its `icacls` grants live on the install tree, cleared when you delete
it.)

```powershell
.\install.ps1 -UnregisterUserService
```

(The shared `Collabhost` event-log source is intentionally left in place on
unregister — it is harmless and may be in use by a co-installed system-scope
service. To remove the install itself, delete `%USERPROFILE%\.collabhost\bin`
and remove it from your User PATH.)

#### 5.5.6 Headless deployment — reaching the dashboard from another device

By default, the Collabhost API binds **loopback only** (`Hosting:ListenAddress`
defaults to `localhost`). On a workstation install this is the right posture:
TLS terminates at the bundled Caddy on `:443`, and operators reach the
dashboard at `http://localhost:58400` from the same machine that runs
Collabhost. Nothing else on the network can talk to the API directly.

On a headless server (no monitor, accessed over SSH), `http://localhost:58400`
from a different device on the LAN does not work — the API is not listening
on the LAN-facing interface. Two paths exist; pick based on whether you want
TLS-terminated dashboard access or direct API access.

**Path A — canonical: Caddy on `:443` with the bundled internal CA.** This is
the default routing posture. Caddy listens on `:80` and `:443` (`Proxy:ListenAddress`)
and terminates TLS for `<slug>.collab.internal`. To reach the dashboard from
another device, set up the same four layers §9.10 walks for diagnosis, in the
same order (closest-to-the-host first):

1. **Privileged port `:443`** — the host must let Caddy bind. The system-scope
   install (§5.5.2) handles this by construction; user-scope needs `setcap`.
   See §9.10.1.
2. **DNS for `*.collab.internal`** — non-public TLD, won't resolve over public
   DNS. Add a `hosts` entry per device, or a wildcard record on a LAN DNS
   server. See §9.10.2 for both shapes.
3. **Host firewall** — if `ufw` / `firewalld` is enabled, allow inbound `:443`.
   See §9.10.3.
4. **CA trust for the bundled internal CA** — browsers do not trust Caddy's
   internal-CA root by default. Import the root cert on each device that
   reaches the dashboard. See §9.11 for the per-OS walkthrough (and §9.10.4
   for the diagnostic).

**Path B — escape hatch: bind the API to a non-loopback interface.** If you
own the TLS-termination story already (an upstream reverse proxy, a different
TLS certificate posture, or a tunnel), or you accept plain HTTP on a trusted
LAN, set `Hosting:ListenAddress` to expose the API directly:

```sh
# /etc/collabhost/appsettings.json (system-scope) or your wrapper script
COLLABHOST_HOSTING_LISTEN_ADDRESS=0.0.0.0   # listen on every interface
COLLABHOST_HOSTING_LISTEN_ADDRESS=192.168.1.10   # pin to a specific NIC IP
```

The dashboard is then reachable at `http://<host-ip>:58400` from any device
on the LAN. Two consequences:

- **No TLS.** The API endpoint is plain HTTP. Admin keys traverse the network
  unencrypted. Acceptable on a trusted, isolated LAN; inappropriate over an
  untrusted network without a VPN, SSH tunnel, or upstream TLS terminator.
- **Caddy still runs.** The proxy is the front door for **app routes**
  (`<slug>.collab.internal` -> the apps you register). Setting
  `Hosting:ListenAddress` only changes where the **dashboard / API** binds;
  Caddy continues to serve app traffic on `:80`/`:443` exactly as before.

Path A is the canonical homelab shape; Path B is the operator-knows-best
escape hatch. Most installs that start with Path B end up adding Path A's
Caddy/DNS/CA story later as the LAN grows — there is nothing wrong with
starting at Path B and migrating.

### 5.6 App-directory layout: read-only artifacts vs. writable data

There are two distinct paths in play for any app you host, and conflating
them is the single most common production failure on a hardened system-scope
install. Keep them separate:

1. **The artifact path** you register — the binary, the publish output, the
   static document root. Collabhost only needs to *read* (and, for
   `dotnet-app` / `nodejs-app` / `executable`, *execute*) this. **Under the
   system-scope unit it is read-only at runtime.**
2. **The writable data path** — anywhere the app itself writes (a SQLite
   file, a cache, uploaded files). This must **not** be inside the artifact
   tree on a system-scope install. Collabhost provisions a per-app writable
   path for you; point the app's config at it.

#### The artifact tree is read-only under system-scope hardening

The system-scope systemd unit (§5.5.2) runs with `ProtectSystem=strict`. Only
the paths in the unit's `ReadWritePaths` are writable. The unit grants
`ReadWritePaths=/var/lib/collabhost /var/log/collabhost` —
i.e. the **entire `/var/lib/collabhost` subtree** (which contains the platform
data root `${COLLABHOST_DATA_PATH}` at `/var/lib/collabhost/data`, the Caddy
storage, the dotnet-bundle and per-app bundle dirs, and every per-app writable
path), plus the log directory (`/var/log/collabhost`). **`/etc/collabhost`,
`/srv`, `/opt`, and a home directory are not in it** (and `/home` is not
visible at all). An app you register under `/srv/<slug>/` runs fine,
but any attempt it makes to write *into* that tree (a database file next to
the binary, a `data/` subdirectory beside it) fails at runtime with a
permission error — even though the directory looks writable from a shell,
because the restriction is imposed on the service process, not the filesystem.

This is why **app data must never be configured to land inside the registered
artifact directory** on a system-scope install. The fix is not to relax the
unit; it is to point the app at the writable path the platform already
provides (next).

#### The per-app writable data path

For every registered app, Collabhost provisions a per-app writable directory
derived from the platform data root:

```
${COLLABHOST_DATA_PATH}/app-data/<slug>
```

`<slug>` is the app's slug. On a standard system-scope install this resolves
to `/var/lib/collabhost/data/app-data/<slug>`; on a user-scope install it
resolves under the user data root (default
`~/.collabhost/bin/data/app-data/<slug>`). Because it sits **inside** the unit's
`ReadWritePaths` by construction — the same root Collabhost's own DB and
single-file bundle dirs use — an app told to write there works under
`ProtectSystem=strict` with **zero systemd-unit change**.

You do not have to derive this path by hand, and you do not `mkdir` it.
Collabhost creates the directory lazily when the app first needs it (and
removes it when the app is deleted), and **returns the resolved absolute path
on the API contract** as `writableDataPath`:

| Surface | Field |
|---------|-------|
| `POST /api/v1/apps` (registration response) | `writableDataPath` |
| `GET /api/v1/apps/{slug}` (app detail / `get_app`) | `writableDataPath` |
| MCP `register_app` / `get_app` (tool result) | `writableDataPath` |

The value is always an absolute path and is the same on every surface for a
given app. The platform does not redirect the app's working directory or
rewrite its config — the contract is simply "here is a writable absolute
path; configure your app to write there."

**Worked example — hosting Collaboard (SQLite-backed).** Collaboard keeps its
board in a SQLite file. Register the app, read `writableDataPath` off the
registration (or `get_app`) response, and set the connection string in the
app's environment variables on the dashboard to point at it:

```
ConnectionStrings__Board=Data Source=<writableDataPath>/collaboard.db
```

where `<writableDataPath>` is the value the API returned. On a standard
system-scope install that is `/var/lib/collabhost/data/app-data/collaboard`,
so the literal line becomes:

```
ConnectionStrings__Board=Data Source=/var/lib/collabhost/data/app-data/collaboard/collaboard.db
```

The artifact tree, the platform, and the app now agree on one *writable*
value, and nothing guesses a path into the read-only artifact tree.

#### Where to put the read-only artifact tree

The artifact path itself (read-only at runtime) is unconstrained — pick a
convention that matches the rest of the host:

| Convention | Shape | Best fit |
|------------|-------|----------|
| `/srv/<slug>/` | One directory per app under `/srv`. FHS-canonical for "service data of this host." | Linux servers; system-scope install (§5.5.2). |
| `/opt/<vendor>/<app>/` | Vendored layout under `/opt`. Mirrors the Collabhost system-install's own `/opt/collabhost/`. | Multi-vendor hosts where each upstream owns a directory. |
| `~/apps/<slug>/` | One directory per app under your home. Mirrors `~/.collabhost/`. | Workstation / homelab; user-scope install (§5.5.1). |

Two practical notes:

- **Use the slug as the leaf directory name** when feasible. The slug is the
  durable external handle for the app (it survives renames and shows up in
  every URL, log line, and route). Aligning the on-disk path with the slug
  keeps `ps`, `journalctl`, and the registration form all telling the same
  story — and it matches the `app-data/<slug>` writable path.
- **System-scope installs need the artifact tree readable by the service
  user.** The `collabhost` service user (created by `install-system.sh`, see
  §5.5.2) needs read / execute on whatever artifact path you register.
  `/srv/<slug>/` and `/opt/<vendor>/<app>/` work without further action;
  `~/apps/<slug>/` does not, because home directories on Linux default to
  mode 0700.

**Static sites can't use Collabhost's own folders.** A static site serves every
file in its folder to anyone who can open the site, so Collabhost refuses a
site folder (for a static site, or for any app type whose route serves files,
custom types included) that:

- **is, contains, or sits inside one of Collabhost's own folders**: its data,
  settings and install folders, its crash-log and app-types folders, the
  proxy's storage and configuration folders, and `~/.config/collabhost` on
  Linux and macOS. Links are followed first, so a link to one of these folders
  counts as the folder. The table below has the defaults for each install.
- **isn't a full path**, such as `public`, `.` or `..\site`. The proxy would
  read it relative to its own working folder.
- **has `{` or `}` in it.** The proxy reads braces in a folder as placeholders,
  which can let a visitor choose the folder it serves.
- **is a network path** (Windows): `\\server\share\site` in any spelling,
  forward slashes included, or a mapped drive or a link that opens a share.
  Collabhost can't tell a share on another machine from a share of its own
  disk, and a share of its own disk would serve its folders. Copy the site to
  a local folder. On Linux and macOS a network mount is a local folder to
  Collabhost and is checked like one.
- **depends on the process that opens it**: `/proc` and `/dev/fd` on Linux
  and macOS, anything inside them, and any path that leads through them,
  such as `/proc/self/cwd/site`, a link to `/proc/self`, or `/dev/stdin`.
  Collabhost checks the folder in its own process and the proxy opens it in
  another, so through `/proc/self` the proxy would serve its own view of the
  whole disk, or its own working folder in place of the one Collabhost
  checked.

Registration (the dashboard, `POST /api/v1/apps`, MCP `register_app`) refuses
such a folder and says why. A site registered before this check, by an earlier
version, isn't served: its address answers 503, the log names the site and the
reason when Collabhost starts, and Start refuses with the same reason. Nothing
is written to disk or to the database, so an earlier version would serve it
again.

To move a site to a folder of its own (a local folder with a full path, no
braces, outside the folders below), copy its files there, delete the app,
register it again with the new folder, and start it. A site's folder can't be
changed in its settings, so deleting the app loses the settings you changed on
it (SPA fallback, response headers, runtime-config values, security headers):
note them first. There is no setting that turns the check off.

| Install shape | Settings and data | Proxy storage (certificate authority keys) |
|---|---|---|
| Linux, system (`install-system.sh`) | `/etc/collabhost/`, `/var/lib/collabhost/data/` | `/var/lib/collabhost/caddy/` |
| Linux, user (`install.sh`) | `~/.collabhost/bin/`, and `~/.config/collabhost/` if you keep the service's secret environment files there (§5.5.1) | `~/.local/share/caddy/` |
| macOS, user (`install.sh`) | `~/.collabhost/bin/` | `~/Library/Application Support/Caddy/` |
| Windows, system (`install-system.ps1`) | `config\` and `data\` in `%ProgramData%\Collabhost\` | `%ProgramData%\Collabhost\caddy\` |
| Windows, user (`install.ps1`) | `%USERPROFILE%\.collabhost\bin\` | `caddy\` in the same folder |
| You chose other folders (`--install-path` / `-InstallPath`, `COLLABHOST_DATA_PATH`, `COLLABHOST_PROXY_STORAGE_PATH`) | the install or data folder you chose | the storage folder you chose |

The settings can hold the admin key. The database in the data folder stores
every user key, and the environment variables you set on hosted apps, in plain
text. The proxy's storage holds the private keys of the local certificate
authority, or, when you use Let's Encrypt, of your site certificates and the
proxy's Let's Encrypt account. If an earlier version served a site like this
to anyone you don't trust, treat every file in those folders as read, and
replace each secret they held:

- **Every user key** (§2.1), if the site reached the settings or the data
  folder.
- **Secrets you set as a hosted app's environment variables**, such as
  connection strings and API keys. Change each one where it was issued, then
  save the new value in the app's settings. Treat the apps' own files in
  `data/app-data/` as read too.
- **Your DNS provider's API token and your telemetry API key**, if a file in
  those folders held them: an environment file such as `secrets.env` or
  `otel.env`, or a startup script next to the binary (§5.2, §5.3). Revoke them
  with the provider and create new ones.
- **The local certificate authority** (§9.11.4), if the site reached the
  proxy's storage.
- **The Let's Encrypt keys** (§9.11.5), if you set `Proxy:DnsProvider`, now or
  before, and the site reached the proxy's storage.

**What the check can't see.** Collabhost checks a site's folder when you
register it, when Collabhost starts, each time it sends the proxy its routes,
and when you start the site. It can't see:

- **Links inside a site's folder.** The proxy follows them, so a link inside a
  site that points at the data folder serves the data folder. Keep links out
  of site folders.
- **A site folder replaced by a link** after the last check. The next check
  catches it, but nothing makes a check happen at that moment.
- **Who can write to a site's folder.** On a system install the proxy runs as
  the service account, so anyone who can write into a site's folder can make
  the site serve what the service account can read, such as
  `/var/lib/collabhost` or `%ProgramData%\Collabhost`. Make a site's folder
  writable only by accounts you'd trust with Collabhost's data.
- **Bind mounts** (Linux). A bind mount of one of Collabhost's folders at a
  site's folder isn't a link, so it isn't followed. Setting one up needs root.
- **Old copies.** Collabhost protects the folders it uses now. After you move
  or copy the proxy's storage or the data folder (§8.3), delete the old copy,
  or, if a site ever served it, treat the keys in it as exposed.

A site whose folder can't be read when Collabhost checks it isn't served
until you start it again, even after the folder comes back: a removable drive
that isn't connected yet, or, on Linux and macOS, a network mount that isn't
up yet when Collabhost starts. The check waits for the filesystem to answer,
so a folder on a network mount that doesn't answer also delays every route
update while it waits.

The recommendation, when there is no other constraint, is `/srv/<slug>/` for
the system-scope artifact tree and `~/apps/<slug>/` for user-scope — and the
platform-provided `writableDataPath` for everything the app writes. The
artifact path is cheap to walk away from later because nothing in Collabhost
is keyed on it.

### 5.7 External-route apps (services Collabhost does not run)

The `external-route` app type lets you front a service
Collabhost does NOT manage with a `{slug}.<base-domain>` URL: a Docker
container running on the same host, a LAN machine, a Tailscale-fronted host,
a self-hosted upstream that pre-dates Collabhost. The platform handles the
hostname + TLS termination via Caddy; the upstream itself stays where it is.

There is no install directory, no process to start, no auto-restart — the
lifecycle the operator sees is enable-route / disable-route. Health checks
run from the Collabhost process to the operator-declared host:port.

**Registration (REST):**

```bash
# Example: front a Crawl4AI Docker container running on localhost:11235 with
# a crawl4ai.collab.internal URL on a default install.
curl -X POST https://collabhost.collab.internal/api/v1/apps \
  -H "X-User-Key: $COLLABHOST_AUTH_KEY" \
  -H "Content-Type: application/json" \
  -d '{
    "name": "crawl4ai",
    "displayName": "Crawl4AI",
    "appTypeSlug": "external-route",
    "values": {
      "external-target": {
        "host": "localhost",
        "port": 11235,
        "scheme": "http"
      }
    }
  }'
```

**Registration (MCP):**

```jsonc
// tools/call register_app
{
  "name": "Crawl4AI",
  "appTypeSlug": "external-route",
  "installDirectory": null,            // optional for external-route -- no install dir
  "settings": "{\"external-target\":{\"host\":\"localhost\",\"port\":11235,\"scheme\":\"http\"}}",
  "authKey": "..."                     // your Collabhost user key
}
```

The route auto-enables at registration (there is no "build artifact" step to
gate it on, unlike `static-site`). Operators who want to take an external-route
offline use `stop_app` to disable the route; `start_app` re-enables it.

**Host restrictions and the `ExternalTarget:AllowPublicHosts` opt-in:**

By default, the platform restricts the `host` field on `external-target` to
loopback / RFC1918 IPv4 / `*.local` / `*.lan` / IPv6 loopback.
This is the "homelab + container + Tailscale" audience; the first operator
who tries to register `api.openai.com` as an upstream discovers the platform
has an opinion.

To front a public hostname (a SaaS upstream you want behind a
`{slug}.collab.<domain>` route), opt in:

```jsonc
// appsettings.json
{
  "ExternalTarget": {
    "AllowPublicHosts": true
  }
}
```

Or via env var: `COLLABHOST_EXTERNAL_TARGET_ALLOW_PUBLIC_HOSTS=true`. With
the flag on, the strict-anchor host pattern is bypassed; a permissive
hostname-shape check still rejects whitespace / blanks / illegal characters.

**Never allowed, under any setting:** link-local addresses (`169.254.0.0/16`,
`fe80::/10`) and cloud instance-metadata endpoints (`169.254.169.254`,
`fd00:ec2::254`, `100.100.100.200`, `metadata.google.internal`). On a cloud
machine, a route to one of these would let anyone who can reach the route's
hostname read the machine's cloud credentials. The check covers these literal
addresses and that hostname; with `AllowPublicHosts` on, a public DNS name that
resolves to a link-local address is not caught, so turn the flag on only where
you trust everyone who can register an app. External routes registered before
this check existed keep routing; review `GET /api/v1/routes` for any upstream
in those ranges.

**`scheme` field:**

- `http` (default) — Caddy reaches the upstream over plain HTTP. The right
  pick for LAN / container / Tailscale upstreams; Caddy handles the
  public-cert side.
- `https` — Caddy speaks TLS to the upstream. Required only when the upstream
  itself terminates TLS (a self-signed endpoint behind Tailscale, a SaaS
  hostname). Caddy uses the system trust store to verify the upstream cert.

**Health-check semantic caveat:**

The probe runs from inside the Collabhost process to the external host:port;
Caddy then also reaches the same host:port at request time. In a default
install, these paths are identical. The narrow case where they could diverge
is a Docker-with-host-networking setup where Collabhost-host and the
supervised Caddy share a network namespace with subtle differences. If you
see a healthy probe but failing user-facing requests (or vice versa), this
is where to look first.

#### 5.7.1 Internal-service apps (supervised processes with no route)

The `internal-service` app type is the inverse of `external-route`: Collabhost
runs and supervises the process, but no proxy route is generated. It's the
right type for a non-HTTP process you want managed alongside everything else —
a database, a key-value store, a message broker, any custom-protocol upstream
that another app talks to directly.

Lifecycle is the normal start / stop / restart / kill you get for any managed
process, and the read-only-artifact / writable-data discipline in §5.6 applies
exactly as it does for other process types. The one thing to know up front:
because no Caddy route is emitted, an internal-service app has **no**
`{slug}.<base-domain>` URL. Don't expect a subdomain, and don't walk the §9.10
remote-dashboard diagnostic looking for a route that was never created — that's
by design, not a misconfiguration.

### 5.8 MCP client setup

Collabhost exposes a Model Context Protocol (MCP) server at
`https://collabhost.<base-domain>/mcp` for MCP clients (Claude Code,
compatible IDE plugins, and other agent tooling). Every MCP tool accepts a
per-call `authKey` argument — your Collabhost user key (the same ULID printed
at first boot, or any user key you have created via the dashboard) — which the
server uses to authenticate the call and stamp activity-log entries with the
calling user's identity.

**Why per-call.** MCP server configurations are typically shared at the user
or project level — one configuration, one connection, many calling agents.
A static header at connection time yields one shared identity for every
caller, which collapses per-agent attribution in the activity log. Passing
`authKey` per call is the channel through which per-agent identity reaches a
shared MCP server.

**Recommended pattern.** Each agent stores its own key in its own secret
store (an `.env` file, a secrets manager, the agent's configuration) and
supplies it as `authKey` on every Collabhost MCP tool call. The shared MCP
configuration itself carries no key; the connection is anonymous and each
call provides its own identity.

Example `~/.claude.json` (or project-scope `.mcp.json`) entry:

```json
{
  "mcpServers": {
    "collabhost": {
      "type": "http",
      "url": "https://collabhost.<your-base-domain>/mcp"
    }
  }
}
```

No `headers` block is required. The calling agent supplies `authKey` per
tool call. Replace `<your-base-domain>` with the value of `Proxy:BaseDomain`
(see §5.4).

The MCP client configuration intentionally carries no key — each calling
agent is responsible for reading its own `authKey` from its own secret store
and injecting it as the `authKey` argument on each tool call.

**Treat the key as a secret.** The Collabhost user key authorizes the full
REST control plane (process start/kill, registration, settings, delete).
When it travels as a tool-call argument, it lands in conversation transcripts
and harness logs alongside other tool I/O. Rotate via the dashboard if you
have reason to believe a transcript has leaked.

**Backward compatibility.** If an older client pins `X-User-Key` in its MCP
connection configuration's `headers` block, the server falls back to that
header when `authKey` is omitted from a tool call. Per-call `authKey` is the
preferred path. When both are present, the per-call `authKey` is used, unless
the two keys belong to different users: then the call is refused ("Conflicting
credentials"), rather than guessing which identity to record. The header
fallback is a backward-compatibility path, not the recommended shape — new
configurations should leave `headers` empty and let each agent supply
`authKey` per call.

**Roles and what each key can do.** There are three roles, checked per call:

- **Administrator** — full access, including `delete_app` and the runtime
  config-file import.
- **Agent** — everything except the administrator-only operations above. An
  agent can start, stop, restart, kill, register, and reconfigure apps, and
  can read logs, settings, and the activity event log. **An Agent key can run
  programs on this host:** it can register an app with any command and start
  it, and it can browse the host's folders. The program runs as the account
  Collabhost runs under, inside the same limits (on a Linux system-scope
  install, the sandbox in §5.5.2). Give an Agent key only to something you
  would trust with a shell on this machine.
- **Read-only** — observability only. A read-only key can read system status,
  the app list, app detail, the route list, and the app types, but is
  **refused** every mutating operation
  (start/stop/restart/kill/register/delete/settings changes) **and** the reads
  that can carry secrets or operational history (logs, log stream, settings,
  activity events). Use it for status pages, external monitors, and watcher
  automation that should never hold start/kill authority — for example, an
  automation flow that checks "are all my apps running" without being able to
  touch them. Create one by assigning the read-only role when you create the
  user through the REST API (`POST /api/v1/users`, with an administrator key);
  the dashboard's **New User** form offers only Agent and Administrator.

The role check happens per call on both the REST API and the MCP tools; a
caller attempting an operation above its role receives an authorization error
from the server. An agent attempting `delete_app`, or a read-only key
attempting `start_app`, is refused.

---

## 6. macOS: first-run quarantine

macOS attaches a quarantine attribute to binaries downloaded from the
internet. Without removing it, you will see "`collabhost` cannot be opened
because the developer cannot be verified" the first time you run it.

Because Collabhost's binaries are not notarized in v1, you need to clear the
attribute manually. From the directory where you extracted the archive:

```sh
xattr -d com.apple.quarantine collabhost
xattr -d com.apple.quarantine caddy
```

Why: Apple requires an Apple Developer Program enrollment (and a per-release
notarization step) before binaries launch cleanly. Collabhost is skipping that
for v1 to avoid the $99/year enrollment friction. If macOS usage grows enough
to warrant it, a later release will notarize.

**The `install.sh` script runs these `xattr` commands for you automatically**
and prints a confirmation line:

```
Cleared macOS quarantine attribute on collabhost and caddy.
```

This section is for operators who download and extract the archive manually.

---

## 7. Verifying the install

Three positive signals confirm a working install:

### 7.1 Version check

```sh
collabhost --version
```

Should print `Collabhost <version>` matching the release you installed —
for example:

```
Collabhost X.Y.Z
```

### 7.2 Status endpoint

```sh
curl http://localhost:58400/api/v1/status
```

Returns JSON including `"status": "ok"` and `"proxyState": "running"`.
See §3 for the full `proxyState` value table.

### 7.3 Dashboard loads

Open `http://localhost:58400` in your browser. The login screen accepts your
admin key (§2). After login, the dashboard renders with a green system /
proxy status strip.

---

## 8. Updating

### 8.0 Before you upgrade

**Stop the running Collabhost process before re-running the install script.**
On Linux, the kernel refuses `cp`-style truncation of a binary that is mapped
into a running process — the script aborts with `cp: cannot create regular
file '...collabhost': Text file busy` and the install does not complete.
macOS and Windows are more forgiving, but the discipline is the same on every
platform: stop the service, run the installer, start the service.

For the install shapes documented in §5.5:

```sh
# User-scope (systemd user-unit, §5.5.1)
systemctl --user stop collabhost

# System-scope (systemd system-unit, §5.5.2)
sudo systemctl stop collabhost
```

```powershell
# Windows system-scope service (canonical, v1.3+, §5.5.4)
Stop-Service Collabhost

# Windows user-scope service (install.ps1 -RegisterUserService, §5.5.5; elevated PowerShell)
Stop-Service CollabhostUser

# Windows / NSSM (legacy, v1.2 and earlier, §5.5.3)
nssm stop Collabhost
```

```sh
# macOS / launchd (§5.5.3, user-agent shape)
launchctl unload ~/Library/LaunchAgents/dev.collabhost.plist
```

For a foreground launch (no service wrapper), `Ctrl-C` on the running process
is sufficient — Collabhost's shutdown path drains its supervised children
before exiting.

**Changes in v1.11.0 to check when you upgrade.** Coming from a release before
v1.10.1, read the lists below too.

- **Some existing static sites stop being served.** v1.11.0 refuses a static
  site whose folder is, contains or sits inside one of Collabhost's own
  folders, is a relative path, has `{` or `}` in it, is on a Windows network
  share, or (on Linux and macOS) leads through `/proc` or `/dev/fd`. Such a
  site answers `503` after the upgrade. §5.6 lists the folders for each install
  and says how to move a site; the v1.11.0 entry in `CHANGELOG.md` lists every
  group it affects.
- **The proxy app drops some arguments.** If you added `--resume`, `--envfile`,
  a bare `--`, or a flag left without its value to the proxy app's arguments,
  Collabhost removes it when it starts the proxy and logs a warning.

**Changes in v1.10.1 to check when you upgrade.** Coming from a release before
v1.10.0, read the v1.10.0 list below too.

- **Check the folders of your static sites.** A static site whose folder is one
  of Collabhost's own folders, or contains one, serves Collabhost's keys to
  anyone who can open the site. That was true before v1.10.1 as well, and
  upgrading does not change it. §5.6 lists the folders and says what to do if
  you have such a site.
- **The bundled proxy (Caddy 2.11.9)** answers `400` to a request whose `Host`
  is only dots or contains a slash. On a static site with SPA fallback, a
  trailing-slash URL to a real file (`/file.txt/`) now gets the site's
  `index.html` instead of a redirect to the file. There is no Collabhost setting
  for either.
- **The `system-service` app type can't be registered.** The REST API and the
  MCP `register_app` tool refuse it, along with any custom type whose file sets
  `"isInternal": true`. Apps of those types that you already have keep working
  and can be edited and deleted, but not registered again once deleted.

**Changes in v1.10.0 to check when you upgrade.** Most need no step on a
default install; each says who is affected.

- **The bundled proxy (Caddy 2.11.7) is stricter with requests to your apps.**
  There is no Collabhost setting for any of these three:
  - Request headers totalling more than about 16 KiB are refused (`431 Request
    Header Fields Too Large` over HTTP/1.1, a reset connection over HTTP/2).
    The limit used to be 1 MB. Apps that rely on very large cookies or tokens
    are the ones that notice.
  - Request header names containing a dot (`X.Example`) are no longer passed
    to apps. Names containing an underscore already were not.
  - An upload or a response that makes no progress for 60 seconds is cut.
    Pauses between messages on a stream (server-sent events, the MCP endpoint)
    do not count; a stalled upload or a response that stops mid-body does.
- **The dashboard can no longer be shown inside a frame on another page.**
  Every response from Collabhost itself (the dashboard and its API, not your
  hosted apps) now forbids framing (`X-Frame-Options: DENY` and
  `Content-Security-Policy: frame-ancestors 'none'`), so a start page that
  embeds the dashboard in a frame shows an empty or refused frame. Open the
  dashboard in its own tab. This stops a page on one of your hosted apps from
  framing a signed-in dashboard; there is no setting to turn it off.
- **A custom domain pattern is checked when you register an app.** It must
  produce a valid hostname that neither the dashboard nor another app already
  uses; otherwise registration is refused. Apps registered before v1.10.0 are
  not re-checked. `serveMode` can no longer be set at registration; the app
  type decides it.
- **External routes to link-local or cloud-metadata addresses are refused**
  (`169.254.x.x`, `fe80::`, `metadata.google.internal`), at registration and
  when settings are saved, whatever `AllowPublicHosts` is set to (§5.7).
  Routes registered earlier keep routing and aren't re-checked: look in
  **Routes** (or `GET /api/v1/routes`) for such an upstream, and remove the app
  or point it somewhere else. An upstream like that can't be saved again.
- **Linux system scope:** re-run the current `install-system.sh` (fetch it
  again, or use the one-line installer; a copy saved from an earlier release
  installs that release's unit, without the sandbox). It puts the service in a
  systemd sandbox, and your hosted apps run inside it (§5.5.2). Check the
  sandbox table there if an app uses a device, `sudo`, its own namespaces, or
  writes outside `/var/lib/collabhost`. A drop-in with `Delegate=yes` now
  needs `ProtectControlGroups=no` as well (§5.5.2).
- **Windows:** re-running `install-system.ps1`, or `install.ps1
  -RegisterUserService` for the user-scope service, narrows the folder
  permissions with no other step (§5.5.4, §5.5.5). If it reports a junction or
  symbolic link in the folder, delete the link and re-run. For the user-scope
  service, a database, user-types folder, crash-log folder or certificate
  storage you moved out of the default folders needs a `Modify` grant (§5.5.5).
  Whether to replace keys afterwards is the last item in this list.
- **Linux and macOS user scope, if you installed an earlier release from a
  shell with `umask 000`:** that installer could create your shell startup
  file writable by every user, and this installer does not change it. Remove
  that permission from the file that holds the
  `# Added by collabhost installer` line, then re-run the installer over the
  top, which repairs the install directory (§5.5.1):

  ```sh
  chmod go-w ~/.bashrc     # or ~/.zshrc / ~/.profile, whichever has the line
  ```

  If you are not sure how your shell was set up, running it does no harm.
- **Secrets in a systemd unit:** if a drop-in sets the admin key, a DNS API
  token or a telemetry API key on an `Environment=` line, move it to a file
  referenced with `EnvironmentFile=` (§5.5.1); any local user can read
  `Environment=` values.
- **Installer downloads are HTTPS only.** A `COLLABHOST_INSTALL_BASE_URL` or
  `COLLABHOST_INSTALL_SCRIPT_BASE_URL` that starts with `http://` is refused
  unless it points at this machine or `COLLABHOST_INSTALL_ALLOW_HTTP=1` is set
  (§5.4).
- **First-run admin key:** a fresh install prints the key once and saves it to
  `initial-admin-key.txt` (§2); it no longer goes to any log. Earlier releases
  wrote a generated key to every log Collabhost wrote to: the Windows
  Application Event Log (which anyone who can sign in can read, on any Windows
  install: console run, user-scope or system-scope service), the systemd
  journal, and any OpenTelemetry collector. Upgrading doesn't remove those
  entries. An existing install keeps the key it has; the next item says whether
  to replace it.
- **Who should replace keys.** If Collabhost generated your admin key and
  anyone else could read those logs, or if other people have accounts on the
  machine, replace your keys (§2.1). Other accounts matter because of where
  earlier releases kept the keys: on a Windows system-scope install, other
  local users could read the database, which stores every key in plain text
  (§5.5.4 covers that install, the local certificate authority included); on a
  Linux or macOS user-scope install, the database may have been readable by
  other local users who can enter your home folder. The database also stores
  the environment variables you set on hosted apps in plain text, so replace
  any secret among them too.

**Breaking in v1.9.0 — the proxy-binary env override was renamed.** If you point
Collabhost at a specific Caddy binary with the `COLLABHOST_CADDY_PATH` environment
variable (typically in a startup wrapper), rename it to `COLLABHOST_PROXY_BINARY_PATH`
before upgrading. The old name is **no longer read** — an install that still sets only
`COLLABHOST_CADDY_PATH` silently loses the override and falls back to `Proxy:BinaryPath`
in `appsettings.json` (or, if that key is unset, boots with `proxyState = disabled`). The
`Proxy:BinaryPath` appsettings key is unchanged; only the environment-variable name moved,
to align with the rest of the `COLLABHOST_PROXY_*` family. See §5.4 for the full
resolution chain.

**Linux user-scope only — re-apply `cap_net_bind_service` after upgrade.** If
your user-scope install relies on `setcap cap_net_bind_service=+ep` to let
the bundled Caddy bind `:80` / `:443` without root, that capability is an
extended attribute on the binary inode and the install script's `cp` does
not preserve it. After the upgrade completes:

```sh
sudo setcap 'cap_net_bind_service=+ep' ~/.collabhost/bin/caddy
sudo getcap ~/.collabhost/bin/caddy   # should print: ...caddy cap_net_bind_service=ep
systemctl --user restart collabhost
```

This step does not apply to the system-scope install (§5.5.2) — the systemd
unit's `AmbientCapabilities=CAP_NET_BIND_SERVICE` grants the privilege to
the running process tree on every start, with no per-binary attribute to
preserve.

**Verify the smart-merge picked up new shipped keys.** After the upgrade,
inspect `appsettings.json` and confirm that any new keys advertised in the
release notes are present. If they are not, the smart-merge silently bailed
out (see §8.2 for what runs and when); reconcile by hand against
`appsettings.shipped.json` in the install directory.

**Re-apply runtime-config values for static sites after the upgrade.** For
every static-site app that has runtime-config-file values configured, re-apply
those values so the config-file overlay is (re)materialized, then confirm the
config path serves. Using the dashboard settings page (or the `get_settings` /
`update_settings` MCP tools) for each affected app:

1. Read the app's runtime-config-file `values` map (`get_settings <slug>`).
2. Write that same `values` map back unchanged (`update_settings <slug>`). No
   restart is required — the overlay file is materialized on the settings write.
3. Verify `https://<slug>.<base-domain>/<config-path>` returns `200` with the
   expected JSON, and that the single-page app loads.

This is **required on the first upgrade onto v1.6.3+** for any site whose values
were set on an earlier version — those values were never written to disk, so the
now-active overlay route returns `404` (shadowing the on-disk config) until the
values are re-applied. The step is cheap and worth running on every upgrade
thereafter.

**Confirm your remote-dashboard reachability posture.** If you reached the
dashboard from another device (not `localhost`) on your previous version, that
access depends on either a non-loopback `Hosting:ListenAddress` (§5.5.6 Path B)
or the Caddy / DNS / CA story (§5.5.6 Path A). The smart-merge preserves an
operator-set `Hosting:ListenAddress`, but the shipped default is `localhost`
(loopback only) — after the upgrade, confirm the value still matches your
intended posture. If you set the address through a wrapper-script env override
(`COLLABHOST_HOSTING_LISTEN_ADDRESS`), that override rides the wrapper, not the
smart-merge, so check it survived too.

To upgrade Collabhost, re-run the install script. The installer is
**merge-safe by construction:**

**Preserved on re-run:**

- `data/` — your SQLite database and any data the binary writes.
- `data/backups/` — pre-migration backups taken before upgrades (see §8.1).
- `appsettings.json` — your persistent configuration file. Smart-merged with
  the new shipped file on each upgrade so operator edits survive while new
  shipped defaults are picked up automatically (see §8.2).
- Caddy storage directory (`Proxy:StoragePath` — see the §5.4 row for the
  per-scope default; Linux user-scope resolves to `~/.local/share/caddy/`,
  Windows user-scope to `caddy\` in the install folder, Linux system-scope to
  `/var/lib/collabhost/caddy/`) — your CA root, account
  keys, and per-host certificates carry across the upgrade so operator-trusted
  trust-store imports (see §9.11) keep working.

**Overwritten on re-run:**

- `collabhost[.exe]` binary.
- `caddy[.exe]` binary.
- `INSTALL.md`.
- `LICENSES/` directory contents.
- `wwwroot/` directory (dashboard static assets — overwritten on every reinstall).
- `appsettings.shipped.json` — sidecar baseline managed by the installer to
  drive the smart-merge in §8.2. Do not edit by hand.

### 8.1 First-boot after upgrade

On the first launch of a new binary against an existing database:

1. The startup preflight verifies the data directory is writable.
2. If the new binary has pending EF Core migrations, Collabhost takes a
   **pre-migration backup** at:

   ```
   data/backups/collabhost.db.bak-{yyyyMMddTHHmmssZ}-pre-v{fromSemver}-to-v{toSemver}
   ```

   Example: `collabhost.db.bak-20260420T143022Z-pre-v{fromSemver}-to-v{toSemver}`
   — the `{fromSemver}` / `{toSemver}` segments carry your actual from- and
   to- versions.
3. Migrations apply. On success, Collabhost records the new version as the
   last-booted version and proceeds with boot.
4. On failure, Collabhost halts with a structured stderr block pointing at
   the backup just taken (see §9 Recovery).

Only the **five most recent** pre-migration backups are kept; the sixth
rotates out the oldest. Operators who want longer retention can symlink
`data/backups/` to any location they prefer.

**Upgrading across several versions at once.** You can upgrade directly from
any older Collabhost version to the latest — there is no need to step through
intermediate releases in sequence. EF Core migrations are cumulative: on first
boot the new binary applies every pending migration between your last-booted
version and the current one, in order, behind a single pre-migration backup
(named for the full `pre-v{fromSemver}-to-v{toSemver}` span). The §8.2
smart-merge reconciles `appsettings.json` in one pass on the same boot. The one
wrinkle for a very old starting point: the first upgrade *into* a smart-merge-aware
release (operators coming from v0.1.x, which predate the baseline sidecar) runs
in §8.2's conservative mode — every existing key is preserved and only brand-new
keys are added — and seeds the baseline so later upgrades have the full
three-way merge. After that one boot, a multi-version jump is no different from
a single-step upgrade.

### 8.2 New configuration keys in newer versions

The installer performs a three-way smart-merge of `appsettings.json` on every
upgrade: operator edits are preserved, defaults the operator never touched are
refreshed to the new shipped value, and brand-new keys in the shipped file are
added.

The merge runs the new release's `collabhost --merge-appsettings` subcommand
against three files: the operator's on-disk `appsettings.json`, the shipped
`appsettings.json` from the new archive, and a sidecar baseline kept at
`appsettings.shipped.json` that records what was last shipped to this install.
The baseline is what lets the merger distinguish operator-edited keys
(preserve) from untouched defaults (refresh).

The first upgrade *into* a smart-merge-aware release (operators coming from
v0.1.x) runs in conservative mode because no baseline exists yet — every
existing key in `appsettings.json` is preserved, only brand-new keys are
added. The baseline is seeded during that upgrade so the next upgrade has the
full three-way information available.

The merge writes atomically (write to a temp file, then rename), so a failed
or interrupted merge cannot truncate `appsettings.json`. On any error the
installer leaves the on-disk file untouched and prints a warning pointing at
the shipped file in the install dir for manual reconciliation.

The `appsettings.shipped.json` sidecar is managed by the installer — do not
edit it. Treating it like a normal config file would cause the next merge to
think operator-edited keys were untouched defaults and refresh them.

### 8.3 Migrating between hosts

To move a working Collabhost install to a new machine, copy the data
directory across — Collabhost's persistent state is contained there, and the
binary on the new host re-applies any pending schema migrations on first
boot.

The migration shape:

1. **Stop Collabhost cleanly on the source host.** A clean stop is what
   guarantees the SQLite WAL is checkpointed back into `collabhost.db`.
   After a clean shutdown, only `collabhost.db` exists in `data/` — no
   `collabhost.db-wal` or `collabhost.db-shm` sidecars. If those sidecars
   are present, the database was not fully checkpointed; restart Collabhost
   and stop it cleanly to flush.

   ```sh
   systemctl --user stop collabhost                # user-scope (§5.5.1)
   sudo systemctl stop collabhost                  # system-scope (§5.5.2)
   ls ~/.collabhost/bin/data/collabhost.db*        # only collabhost.db should be present
   ```

2. **Hash the database for cross-host integrity verification.**

   ```sh
   sha256sum ~/.collabhost/bin/data/collabhost.db   # or appropriate path
   ```

   Save the hash; you will compare it on the new host before starting
   Collabhost.

3. **Copy the data directory wholesale.** Use any transport you trust to
   preserve byte-exact contents (`rsync -av`, `scp -p`, `tar | ssh`,
   physical disk):

   ```sh
   rsync -av ~/.collabhost/bin/data/ newhost:~/.collabhost/bin/data/
   ```

   Copy the entire directory, not just `collabhost.db` — the `backups/`
   subdirectory holds your pre-migration backups (see §8.1).

4. **Transfer the Caddy storage directory separately.** The proxy's CA
   root, account keys, and per-host certificates do **not** live inside
   `data/` on a default user-scope install — they sit at whatever
   `Proxy:StoragePath` resolves to. Per the §5.4 row, Linux user-scope resolves to
   Caddy's XDG default `~/.local/share/caddy/` (a path *outside* the
   `data/` tree, so the step-3 `rsync` does not pick it up); system-scope
   resolves to `/var/lib/collabhost/caddy/`. Copy this directory across in
   its own transfer:

   ```sh
   # User-scope source → user-scope target (default Proxy:StoragePath):
   rsync -av ~/.local/share/caddy/ newhost:~/.local/share/caddy/

   # System-scope source → system-scope target:
   sudo rsync -av /var/lib/collabhost/caddy/ newhost:/var/lib/collabhost/caddy/
   ```

   If you set `Proxy:StoragePath` to a custom location, copy that path
   instead. Skip this step and your operator-trusted CA changes on the new
   host — every device on the LAN that imported the old root (see §9.11)
   has to re-import a freshly generated one.

   Once the new host is running, delete the old copy of the storage and of
   the data directory, or, if a static site on the old host ever served
   them, treat the keys in them as exposed. The same goes for a storage
   directory you move on one host by changing `Proxy:StoragePath`.

5. **Verify the hash on the new host.**

   ```sh
   sha256sum ~/.collabhost/bin/data/collabhost.db   # must match step 2
   ```

6. **Install Collabhost on the new host at the matching scope.** A
   user-scope source migrates cleanly to a user-scope target via `install.sh`;
   a system-scope source migrates to a system-scope target via
   `install-system.sh`. Cross-scope migrations (user → system or vice versa)
   require relocating the data directory into the new layout's expected path
   (`/var/lib/collabhost/data/` for system-scope) and matching the file
   ownership (`collabhost:collabhost` for the system service user). The Caddy
   storage directory relocates the same way — into the target scope's
   `Proxy:StoragePath` (see §5.4) with matching ownership.

7. **Start Collabhost on the new host.** First boot against an existing
   database runs the standard upgrade path (§8.1) — pre-migration backup if
   the new binary has pending schema migrations, then migrate, then proceed.
   A version-matched migration (same Collabhost version on both hosts) skips
   the migration step and boots directly.

8. **Verify the install (§7).** Version, status endpoint, dashboard load.
   Your existing admin key continues to work — the user table moves with
   the database, and the admin row's key is what authenticates you.

**What does not move with `data/`:** `appsettings.json` (operator-facing
config, including `Proxy:BaseDomain` and any other host-specific overrides).
Copy `appsettings.json` separately if your customizations should follow the
data, or re-derive them on the new host from the release defaults plus your
operator notes. The smart-merge in §8.2 will reconcile shipped defaults on
first upgrade after the move; persistent operator edits are yours to carry.

If your `Proxy:BaseDomain` references the source host (as in
`*.collab.internal` resolved by a router-side dnsmasq override pointing at
the source IP), the new host needs the LAN-side DNS updated in lockstep —
see §8.4 for the BaseDomain-change discipline that also applies here.

### 8.4 Changing your base domain

`Proxy:BaseDomain` controls the suffix Caddy uses to build app routes —
`<slug>.<base-domain>`. Changing it is a one-line edit, but the downstream
effects fan out further than the config-key shape suggests. Plan for the
change as a small migration, not a setting flip.

**What changes when `Proxy:BaseDomain` changes:**

- **Caddy regenerates every route** on the next proxy sync. The old
  `<slug>.<old-domain>` hostnames stop existing in the proxy config; new
  `<slug>.<new-domain>` hostnames take their place. Any external integration
  pointing at the old hostname starts failing immediately.
- **MCP servers and external integrations** registered against
  `https://<slug>.<old-domain>/mcp` (or any other path) need their
  configuration updated in lockstep. For Claude Code specifically, that
  means the `~/.claude.json` user scope or the project-scope `.mcp.json`,
  followed by a Claude Code restart to pick up the new URLs.
- **Browser bookmarks, dashboard URL, deep links into individual app routes**
  all change. The Collabhost dashboard's own subdomain
  (`collabhost.<base-domain>` by default — see `Portal:Subdomain` in §5.4)
  follows the same rule.
- **ACME issuer interaction.** Switching from `*.collab.internal` (Caddy
  internal CA) to a real public domain (e.g. `*.example.com`) flips the
  issuer that Caddy uses. With `Proxy:DnsProvider` set, Caddy issues real
  Let's Encrypt certs via DNS-01; without it, Caddy attempts HTTP-01 against
  the new hostnames, which only works if the new domain resolves publicly
  to your host on `:80`. Going the other direction (real domain →
  `*.collab.internal`) flips back to the internal CA, and every device on
  the LAN that previously trusted Let's Encrypt now needs the bundled
  internal-CA root imported (see §9.11).
- **LAN-side DNS.** `*.collab.internal` is not a public TLD; resolution
  requires either per-host `hosts` entries or a router / local DNS server
  mapping `*.collab.internal` to the Collabhost host's IP. Changing the
  base domain to a different non-public suffix moves the dnsmasq / DNS
  override along with it — `address=/old-domain/<host-ip>` becomes
  `address=/new-domain/<host-ip>`.

**The recommended sequence:**

1. **Pick the new domain and decide the issuer.** Public domain with DNS
   API access → Let's Encrypt via `Proxy:DnsProvider`. Internal-only
   domain → Caddy internal CA (the default).
2. **Update DNS first.** Public domain: confirm the wildcard A record
   resolves to your host's IP from a public resolver. Internal domain:
   update the router-side dnsmasq override (or per-host `hosts` entries)
   to map `*.<new-domain>` to the host IP.
3. **Update `appsettings.json`.** Set `Proxy:BaseDomain` to the new value;
   if switching to LE, set `Proxy:DnsProvider` and `Proxy:DnsApiTokenEnvVar`
   (see the §5.4 rows), then arrange for the provider's API token in the
   process environment. `Proxy:DnsApiTokenEnvVar` is the *name* of a host
   environment variable Caddy reads at issue time — set that named variable
   to the actual token in your startup wrapper (§5.2 / §5.3) or your
   service unit's environment. Under systemd, put the token in a mode-0600
   file referenced with `EnvironmentFile=`, never on an `Environment=` line
   (§5.5.1 explains why; §5.4.1 shows the system-scope shape). The user-scope
   template carries the commented-out `EnvironmentFile=` line; if you do not
   have a local copy, it is at
   `https://github.com/MrBildo/collabhost/blob/main/systemd/collabhost.user.service`.
4. **Restart Collabhost.** Caddy regenerates routes on next sync;
   certificates are issued (or re-loaded from cache) on the first request
   to each new hostname.
5. **Update every external integration** that references the old hostnames.
   For Claude Code MCP configs:

   ```sh
   # Find references to update.
   grep -r '<old-domain>' ~/.claude.json ~/projects/*/.mcp.json 2>/dev/null
   ```

   Replace and restart Claude Code so the new URLs are picked up.

6. **Trust the new CA on every device** if you switched to (or stayed on)
   the internal CA. See §9.11 for the per-OS walkthrough.

The old certificates remain in Caddy's storage directory after the change
(under `Proxy:StoragePath`); they are inert as long as no route asks for
them. Pruning is a manual sweep if you want the bytes back.

---

## 9. Troubleshooting

### 9.0 proxyState at a glance

`/api/v1/status` reports a `proxyState` (the values are defined in §3). When it
is anything other than `running`, start here — each value maps to its first
remediation:

| `proxyState` | What it means | First step |
|--------------|---------------|------------|
| `starting` | Caddy is still launching (transient). | Wait a few seconds and re-check. If it never reaches `running`, treat it as `failed` below. |
| `running`  | Healthy. | No action. |
| `degraded` | Caddy is alive but routes aren't reaching the public listener — almost always a privileged-port bind. | §9.2 (port `:80` / `:443` in use or unbindable), then §9.10.1 (privileged-port diagnostic). |
| `failed`   | Caddy didn't pass its startup probe. | §9.1. |
| `disabled` | No Caddy binary resolved at startup. | §5.4 (Caddy binary resolution) — set `COLLABHOST_PROXY_BINARY_PATH` / `Proxy:BinaryPath`, or re-run the installer. |
| `stopped`  | Caddy started and later stopped (e.g. a post-boot crash). | Restart Collabhost; check the crash log (§9.7). |

The deeper walkthroughs (§9.1, §9.2, §9.10, §9.11) carry the full diagnosis;
this table is the first hop from a non-`running` value.

### 9.1 "Caddy did not start" (`proxyState = "failed"`)

Check `/api/v1/status` — if `proxyState` is `"failed"`, Caddy launched but did
not pass the startup probe within the deadline.

Options:

- Set `COLLABHOST_PROXY_BINARY_PATH` (env var) or `Proxy:BinaryPath` (appsettings.json) to the
  absolute path of a known-working Caddy binary on the host
  (e.g., `/usr/local/bin/caddy`). The env var takes precedence; see §5.4 for the
  full two-tier resolution chain.
- Verify the bundled `caddy` binary is executable (`chmod +x caddy`).
- Check structured logs for the Caddy process's stderr.

### 9.2 Port 443 (or 80) already in use

Another proxy or service on the host owns `:80` or `:443` (or both — the default
`Proxy:ListenAddress` is `:80,:443`). Edit `Proxy:ListenAddress` in
`appsettings.json` to free ports (e.g., `:8080,:8443`) or set
`COLLABHOST_PROXY_LISTEN_ADDRESS`. The value is a comma-separated list of Caddy
listen specs — remember to include the colon and to omit any spaces if shell
quoting strips them.

If `proxyState` on `/api/v1/status` reports `degraded`, the proxy process is
alive but routes are not reaching the public listener. The `proxyDetail` block
on the same response carries the specific error from Caddy (e.g., `bind:
permission denied` when a privileged port can't be claimed). On Linux,
`cap_net_bind_service` on the Caddy binary is the standard fix for `:80` /
`:443`; alternatively switch to `:8080,:8443` and front Collabhost behind another
proxy or a router NAT rule. See §9.10.1 for the full layer-1 diagnostic.

### 9.3 Port 58400 already in use

Another service on the host owns the Collabhost API port. Edit
`Hosting:ListenPort` in `appsettings.json` (or set
`COLLABHOST_HOSTING_LISTEN_PORT`) to a free port, and update any bookmarks /
scripts that hit the dashboard at `http://localhost:58400`.

### 9.4 Collabhost won't launch on macOS

See §6. The quarantine attribute needs clearing. If you used `install.sh`
and still see the message, re-run `xattr -d com.apple.quarantine collabhost`
manually.

### 9.5 SQLite file permission errors on Linux

Check ownership of `$HOME/.collabhost/bin/data/`. The Collabhost process
must own the directory and the SQLite database inside. Collabhost creates
`data/` 0700 on first run; if you moved the binary or changed users,
re-create the directory with the correct owner.

### 9.6 Admin key missing from scrollback

The admin key prints once, to stdout, on first launch against an empty
database, and is saved to `initial-admin-key.txt` in the data directory. If
your terminal scrollback has lost it:

- **Read the key file first.** It sits in the data directory, next to
  `collabhost.db`:

  ```sh
  cat ~/.collabhost/bin/data/initial-admin-key.txt          # user-scope install
  sudo cat /var/lib/collabhost/data/initial-admin-key.txt   # system-scope install
  ```

  Collabhost keeps the key out of its logs, so `journalctl`, the Windows Event
  Log and log exports will not have it. (An install whose first boot ran an
  older Collabhost logged the key at the `crit` level instead; search that
  log for `Collabhost admin key:`, and if you redirected stdout to a file,
  search the file the same way.)

- **Break-glass on a running install (Scenario 3).** Set `COLLABHOST_ADMIN_KEY`
  to a new key (up to 26 characters; a fresh ULID is a good choice) and
  relaunch. If the configured key doesn't match any existing
  user, Collabhost inserts an additional `Admin (recovery)` user with that key.
  Use it to log in and then edit or disable other users from the dashboard.

- **Delete the user from the DB and restart (Scenario 1).** Stop Collabhost,
  delete the admin user row from `collabhost.db`, and relaunch. Collabhost
  will treat the empty database as a first-run and regenerate a fresh admin key.
  Use this only if you have no other data to preserve.

- **Set a configured key up front (Scenario 2).** On a fresh install, set
  `COLLABHOST_ADMIN_KEY` (or `Auth:AdminKey` in `appsettings.json`) **before**
  first boot. Collabhost seeds the admin user with that value silently.

- **Redirect stdout on the next fresh install.** Before the first launch
  against a fresh `data/`, run:

  ```sh
  ./collabhost 2>&1 | tee collabhost-firstboot.log
  grep 'Collabhost admin key:' collabhost-firstboot.log
  ```

  The `Collabhost admin key:` line containing the full ULID is what you want.

### 9.7 Binary crashes before I see anything

Collabhost writes a crash log to disk on startup failure or unhandled exception.
Look in:

```
~/.collabhost/bin/data/logs/             (Linux / macOS, install.sh)
/var/log/collabhost/                     (Linux, install-system.sh)
%USERPROFILE%\.collabhost\bin\data\logs\ (Windows, install.ps1)
%ProgramData%\Collabhost\logs\           (Windows, install-system.ps1)
```

Each crash produces a `collabhost-crash-<utc-timestamp>.log` file containing the
same summary, details, and recovery steps printed to stderr, plus the exception
stack trace where applicable. The directory keeps the last 10 crash logs and
prunes older ones automatically.

The crash log directory is configurable:

- Directory override: `COLLABHOST_LOGS_PATH` (env) or
  `Diagnostics:CrashLogs:Directory` (appsetting) — see the §5.4 row for the
  shape and the unset-default behavior (the per-shape paths listed above are
  what the unset default resolves to).
- Retention count: `"Diagnostics": { "CrashLogs": { "Retention": 25 } }`
  (default 10).

If you need stdout + stderr captured as well (e.g., for an issue report),
redirect the process output:

```sh
./collabhost > collabhost.log 2>&1
```

```powershell
.\collabhost.exe *> collabhost.log
```

### 9.8 Recovery after a failed upgrade (migration failure)

If a migration fails during upgrade, Collabhost halts with a stderr block
like:

```
Collabhost startup failed: migration failed

Details:
  - Backup created at: /home/user/.collabhost/bin/data/backups/collabhost.db.bak-20260420T143022Z-pre-v{fromSemver}-to-v{toSemver}
  - Migration attempted: AddActivityEvents
  - Exception: System.Data.SqliteException: SQLITE_ERROR: no such column: Foo

Recovery:
  1. See INSTALL.md -> Troubleshooting -> "If an upgrade fails."
  2. Restore the backup listed above.
  3. Re-install the previous version.

Exit code: 20
```

Steps:

1. `cd $HOME/.collabhost/bin/data/`.
2. `ls backups/` to see your pre-migration backups.
3. Copy the most recent backup over the live DB (use the actual filename from
   the `ls backups/` listing in step 2 — the `{...}` segments below stand in
   for your timestamp and from/to versions):

   ```sh
   cp backups/collabhost.db.bak-{yyyyMMddTHHmmssZ}-pre-v{fromSemver}-to-v{toSemver} collabhost.db
   ```

   ```powershell
   Copy-Item backups\collabhost.db.bak-{yyyyMMddTHHmmssZ}-pre-v{fromSemver}-to-v{toSemver} collabhost.db -Force
   ```
4. Re-install the previous version (rerun `install.sh` / `install.ps1` with
   `--version v{fromSemver}` / `-Version v{fromSemver}`).
5. Boot against the restored DB to confirm service is healthy.
6. File an issue with the stderr block and the migration name.

If the exit block says `pre-migration backup failed`, skip the restore step —
your existing database is intact (the migration never ran). Verify disk space
and data-directory permissions, then retry the upgrade.

Collabhost does not attempt to auto-rollback because SQLite migrations are
not always transactional across multiple statements — the pre-migration
backup is the rollback mechanism.

### 9.9 Exit codes

For operators running Collabhost under a supervisor (systemd, NSSM, etc.),
the exit-code taxonomy on startup failure:

| Code | Meaning | Actionable by |
|------|---------|---------------|
| 0  | Normal shutdown | — |
| 1  | Generic unhandled exception | Report an issue |
| 10 | Data directory not writable | Operator (filesystem perms) |
| 11 | Database locked or backup filename collision | Operator (stop any other Collabhost instance; wait and retry) |
| 20 | Migration failed or pre-migration backup failed | Operator (restore backup — see §9.8) |
| 30 | Built-in type validation failure | Collabhost team (packaging bug) |
| 31 | User-type validation failure | Operator (fix / remove the bad JSON) |
| 40 | Seeding failed: a configured admin key longer than 26 characters (the stderr block says so), or the proxy or admin seeder threw unexpectedly | Operator (shorten the key, §2; otherwise file an issue) |

Any code outside this table is unexpected — please file an issue with the
stderr block.

**Stability note:** specific codes are informational in v1.x and may be
refined across minor versions until the first operator writes automation
that depends on them. If you are building such automation, open an issue so
the contract can be frozen.

### 9.10 First remote dashboard visit — diagnostic walkthrough

The first time you open the Collabhost dashboard from a different device on
your LAN (laptop, phone, tablet), four layers of friction can stack on top
of each other and produce a single opaque "spins forever" symptom. The
combination is hard to debug from the receiving end because the browser does
not distinguish "no DNS" from "DNS resolved but no route" from "route exists
but cert untrusted." Walk the layers in order.

The four layers, from closest-to-the-host to closest-to-the-browser:

| # | Layer | Symptom | Resolution path |
|---|-------|---------|-----------------|
| 1 | Privileged-port bind | `proxyState: "degraded"` on `/api/v1/status` (proxy alive, public listener not bound) | §5.5.2 system-scope (resolves by construction) or `setcap` workaround (user-scope) |
| 2 | DNS | Browser shows "server not found" / `ERR_NAME_NOT_RESOLVED` | LAN DNS override or per-device `hosts` entry |
| 3 | Host firewall | Browser hangs (`ERR_CONNECTION_TIMED_OUT`) | `ufw` / `firewalld` rule for `:443` |
| 4 | CA trust | Browser shows "Your connection is not private" | Per-device CA import — see §9.11 |

#### 9.10.1 Layer 1 — Privileged-port bind

The bundled Caddy binds `:443` (and `:80` for HTTP→HTTPS redirect). On
Linux, binding ports below 1024 requires `CAP_NET_BIND_SERVICE` or root.

**Diagnose from the Collabhost host:**

```sh
curl http://localhost:58400/api/v1/status | grep -E '"proxyState"|"proxyDetail"'
```

A healthy response shows `"proxyState": "running"` with no `proxyDetail`
block. A degraded response shows `"proxyState": "degraded"` with a
`proxyDetail` block carrying Caddy's specific bind error
(`bind: permission denied` is the privileged-port symptom). Cross-reference
the dashboard System page for the same information rendered.

**Resolve:**

- **System-scope install (§5.5.2):** by construction, the systemd unit's
  `AmbientCapabilities=CAP_NET_BIND_SERVICE` grants the privilege. If you
  see `permission denied` here, the unit was modified or replaced — check
  `systemctl cat collabhost.service` for the directive.
- **User-scope install (§5.5.1) or workstation foreground launch:** apply
  `setcap` to the bundled Caddy binary:

  ```sh
  sudo setcap 'cap_net_bind_service=+ep' ~/.collabhost/bin/caddy
  systemctl --user restart collabhost   # or restart the foreground process
  ```

  Re-apply this after every upgrade (see §8.0). To avoid the recurring
  step, switch to the system-scope install or change `Proxy:ListenAddress`
  to non-privileged ports (`:8080,:8443`) and front Collabhost behind an
  upstream proxy or router NAT rule that owns `:443`.

- **Windows (all install shapes):** Windows does **not** restrict
  low-numbered ports to privileged accounts the way Linux does — any account
  can bind `:80` / `:443` via a normal socket, which is how the bundled Caddy
  binds them. So `permission denied` on a privileged port is almost never an
  account-privilege problem on Windows; it is usually a **port conflict** —
  another listener already owns the port. Find it with:

  ```powershell
  Get-NetTCPConnection -LocalPort 443 -State Listen |
    Select-Object LocalAddress, OwningProcess
  Get-Process -Id (Get-NetTCPConnection -LocalPort 443 -State Listen).OwningProcess
  ```

  Common culprits are IIS / the W3SVC service, or another HTTP.sys consumer
  holding a namespace reservation. Stop the conflicting service, or move
  Collabhost's listener (`Proxy:ListenAddress`) to non-privileged ports.

**Service status check (Windows system-scope):**

```powershell
sc.exe query Collabhost
Get-Service Collabhost
Get-WinEvent -LogName Application -MaxEvents 50 |
  Where-Object { $_.ProviderName -like 'collabhost*' }
```

Crash logs persist to `%ProgramData%\Collabhost\logs\` — see §9.7.

#### 9.10.2 Layer 2 — DNS

By default, Collabhost routes traffic through `<slug>.collab.internal`.
`.internal` is a non-public TLD, so a fresh browser cannot resolve it
without local help.

**Diagnose from the device opening the dashboard:**

```sh
# Linux / macOS
dig collabhost.collab.internal +short
nslookup collabhost.collab.internal

# Windows (PowerShell)
Resolve-DnsName collabhost.collab.internal
```

If the resolver returns nothing, DNS is the layer. If it returns the
Collabhost host's IP, move to layer 3.

**Resolve — pick one:**

- **`collabhost --update-hosts`** (managed, host-local). Run on the
  Collabhost host to write a `# BEGIN COLLABHOST` ... `# END COLLABHOST`
  block to `/etc/hosts` (Linux / macOS) or
  `%SystemRoot%\System32\drivers\etc\hosts` (Windows) covering the Portal
  hostname plus every registered app slug. Re-run after registering or
  deleting apps. Requires elevation; the command tells you the exact
  re-run line if invoked unelevated.

  ```bash
  sudo collabhost --update-hosts                  # Linux / macOS
  ```

  ```powershell
  Start-Process collabhost -ArgumentList '--update-hosts' -Verb RunAs
  ```

  Add `--dry-run` to preview the block without writing.
  Add `--hosts-path <path>` to override the file location (useful for
  testing or non-standard installs).

  This only covers the Collabhost host itself — other LAN devices that
  need to reach the dashboard use one of the options below.

- **Per-device `hosts` entry** (cheapest, smallest blast radius). One line
  per app subdomain in `/etc/hosts` (Linux / macOS) or
  `C:\Windows\System32\drivers\etc\hosts` (Windows):

  ```
  192.168.50.135   collabhost.collab.internal
  192.168.50.135   <slug>.collab.internal
  ```

  Repeat the `hosts` edit on every device that needs to reach the
  dashboard.

- **LAN-side DNS wildcard** (covers every device on the LAN at once). On a
  router running dnsmasq (e.g., Asuswrt-Merlin, OpenWrt), append to
  `dnsmasq.conf`:

  ```
  address=/collab.internal/192.168.50.135
  ```

  Restart dnsmasq (`service restart_dnsmasq` on Asuswrt-Merlin). On a
  pi-hole / dedicated DNS server, the equivalent local-records mechanism
  applies. After this, every device that uses the router for DNS resolves
  `*.collab.internal` automatically.

- **Switch to a real domain.** If the dashboard will be reached from
  devices outside your LAN, set `Proxy:BaseDomain` to a domain you own,
  point a wildcard A record at the Collabhost host, and (for browsers
  that won't trust an internal CA) configure the DNS-01 ACME issuer for
  Let's Encrypt certs (see §8.4 for the full BaseDomain-change shape).

#### 9.10.3 Layer 3 — Host firewall

A clean Ubuntu / Fedora server with `ufw` or `firewalld` enabled denies
inbound `:443` by default. `nmap` from the device toward the host
distinguishes this from a DNS or routing issue.

**Diagnose from the device opening the dashboard:**

```sh
# Replace 192.168.50.135 with the Collabhost host's IP.
nmap -p 443 192.168.50.135                    # nmap on the device

# Or test connect directly (no curl request, just TCP):
nc -zv 192.168.50.135 443                     # POSIX
Test-NetConnection 192.168.50.135 -Port 443   # Windows PowerShell
```

`filtered` from `nmap`, or a hang from `nc` / `Test-NetConnection`,
points at the host firewall. `closed` would point at Caddy not bound
(layer 1).

**Resolve on the Collabhost host:**

```sh
# ufw (Ubuntu / Debian default)
sudo ufw allow from 192.168.50.0/24 to any port 443 proto tcp
sudo ufw status                                # confirm rule landed

# firewalld (Fedora / RHEL default)
sudo firewall-cmd --add-service=https --permanent
sudo firewall-cmd --reload
```

Scope the rule to your LAN's CIDR rather than `any` if Collabhost is
intentionally LAN-only — exposing `:443` to the public internet without a
public-cert posture (LE) and an explicit Caddy listen-address change is a
separate decision, not the default.

#### 9.10.4 Layer 4 — CA trust

If layers 1-3 pass and the browser reaches Caddy, the last hurdle is the
TLS handshake. With the default `*.collab.internal` setup, Caddy presents
a certificate signed by its internal CA — which no browser trusts out of
the box. Browsers show "Your connection is not private" / `NET::ERR_CERT_AUTHORITY_INVALID`.

This is its own walkthrough — see §9.11.

#### 9.10.5 End-to-end success signature

When all four layers pass, opening `https://collabhost.collab.internal`
from a LAN device shows the Collabhost login screen, the URL bar shows
the lock icon (no warning), and `curl -v https://collabhost.collab.internal/api/v1/status`
from a terminal on the same device returns JSON with `"status": "ok"`
and no certificate error in the verbose output.

### 9.11 Trusting the bundled Caddy internal CA

When `Proxy:BaseDomain` is `collab.internal` (the default), the bundled
Caddy issues per-host certificates from its own internal CA. Operators
running their own real domain with Let's Encrypt via DNS-01 ACME (see
§8.4) can skip this section — LE's root is in every browser and OS trust
store by default — except §9.11.5, which replaces their keys if someone else
may have read them.

For operators on the default internal-CA path, the discipline is: import
Caddy's internal-CA root certificate into each device's trust store. Do
this once per device that will reach the dashboard.

#### 9.11.1 Where the root cert lives

Caddy stores its CA material under whatever `Proxy:StoragePath` resolves to
(see the §5.4 row for the canonical per-scope default and the unset-default
behavior). The root certificate sits at:

```
<Proxy:StoragePath>/pki/authorities/local/root.crt
```

The table below maps the resolved `Proxy:StoragePath` onto the root-cert
path for each default install shape (including the macOS and Windows
user-scope defaults, which the §5.4 row spells out):

| Install shape | `Proxy:StoragePath` | Root cert path |
|---------------|---------------------|----------------|
| User-scope (Linux, `install.sh`) | unset → Caddy default | `~/.local/share/caddy/pki/authorities/local/root.crt` |
| User-scope (macOS, `install.sh`) | unset → Caddy default | `~/Library/Application Support/Caddy/pki/authorities/local/root.crt` |
| System-scope (Linux, `install-system.sh`) | `/var/lib/collabhost/caddy` (set in the systemd unit) | `/var/lib/collabhost/caddy/pki/authorities/local/root.crt` |
| System-scope (Windows, `install-system.ps1`) | `%ProgramData%\Collabhost\caddy` (set on the service) | `%ProgramData%\Collabhost\caddy\pki\authorities\local\root.crt` |
| User-scope (Windows, `install.ps1`: console or user-scope service) | unset → `caddy\` in the install folder | `%USERPROFILE%\.collabhost\bin\caddy\pki\authorities\local\root.crt` (default install folder) |

On Windows, Collabhost starts the proxy without `%AppData%` in its
environment, so Caddy keeps its storage in the install folder rather than
`%AppData%\Caddy\`. A Windows user-scope install made before v1.4.1 may still
have an `%AppData%\Caddy\` folder. Current versions don't use it, but it holds
an older certificate authority's private key; §9.11.4 says to delete it.

If unsure, search:

```sh
sudo find / -name root.crt -path '*pki/authorities/local/*' 2>/dev/null
```

Copy the file off the Collabhost host to each device that needs to
trust it. The cert is public information (it has to be, to be useful) —
treat the corresponding `root.key` as a secret and never copy it.

#### 9.11.2 Per-OS import

**Windows (administrator PowerShell):**

```powershell
# Imports into the Local Machine trust store; trusts for every user on the device.
Import-Certificate -FilePath .\root.crt -CertStoreLocation Cert:\LocalMachine\Root
```

For per-user trust without admin, swap `Cert:\LocalMachine\Root` for
`Cert:\CurrentUser\Root`. Brave, Edge, and other Chromium-family browsers
read from the OS trust store; Firefox uses its own store and requires a
separate import via `about:preferences#privacy → Certificates → View
Certificates → Authorities → Import`.

> **Note:** Windows shows a confirmation dialog when adding a CA root to the
> trust store (PowerShell 7+ targeting `Cert:\CurrentUser\Root`). Click
> **Yes** when prompted; the dialog displays the cert's subject (e.g.
> `CN=Collabhost Local Authority - 2026 ECC Root`) and thumbprint, which
> match the values shown by:
>
> ```powershell
> Get-ChildItem Cert:\CurrentUser\Root |
>   Where-Object { $_.Subject -like '*Collabhost Local Authority*' }
> ```
>
> The thumbprint cross-reference also lets you verify you're trusting the
> correct cert (vs. any `Collabhost`-named cert, in case multiple installs
> left residue).

**Linux (Debian / Ubuntu):**

```sh
sudo cp root.crt /usr/local/share/ca-certificates/collabhost-caddy.crt
sudo update-ca-certificates
# Verify with: openssl s_client -connect collabhost.collab.internal:443 -showcerts
```

**Linux (Fedora / RHEL):**

```sh
sudo cp root.crt /etc/pki/ca-trust/source/anchors/collabhost-caddy.crt
sudo update-ca-trust
```

Or via the per-user p11-kit shim (no root):

```sh
trust anchor --store root.crt
```

Firefox on Linux maintains its own trust store, same as Windows — import
under `about:preferences#privacy`.

**macOS:**

```sh
# System-wide trust (requires admin).
sudo security add-trusted-cert -d -r trustRoot \
  -k /Library/Keychains/System.keychain root.crt

# Or per-user (no admin).
security add-trusted-cert -d -r trustRoot \
  -k ~/Library/Keychains/login.keychain-db root.crt
```

Safari and Chromium browsers read the system / login keychain. Firefox on
macOS uses its own store.

**iOS:**

Email or AirDrop the `root.crt` to the device, tap to install the
profile, then enable full trust in **Settings → General → About →
Certificate Trust Settings → enable for "Collabhost Local Authority"**. The
two-step install / explicit-trust dance is iOS's standard root-cert
posture; without the second step the cert is installed but not trusted.

**Android:**

Settings location varies by manufacturer; the canonical path is
**Settings → Security → Encryption & credentials → Install a
certificate → CA certificate**, then select the file. Recent Android
versions show a strong warning before installing a CA — accepting it is
the right move for a personal-LAN root cert; not for arbitrary downloads
from the internet.

#### 9.11.3 Per-device discipline

Every device that opens the dashboard or hits an app's HTTPS route
needs the root cert imported once. New laptops, new phones, replacement
tablets, fresh OS installs all repeat the step. There is no
per-organization push mechanism in the default Collabhost shape — that
is the trade-off that comes with running your own CA on a non-public
domain. Operators who outgrow the per-device ceremony move to a public
domain plus Let's Encrypt (§8.4); LE's root is already in every device's
trust store, so the import step disappears.

The root certificate only changes if you replace the certificate authority
(§9.11.4). Day-to-day per-host certificates are short-lived and
auto-renewed by Caddy without operator action; once the root is trusted,
the per-host renewals carry the trust automatically.

#### 9.11.4 Replacing the local certificate authority

Replace the certificate authority if someone else may have read its private
key (`root.key`), for example on a shared machine, or through a static site
whose folder contained the proxy's storage (§5.6). Afterwards every device that
trusted the old root has to trust the new one instead; until it does, browsers
on that device warn about the dashboard and your apps. If you use Let's Encrypt
(`Proxy:DnsProvider` set), its keys are in the same folder and these steps
don't replace them; §9.11.5 does.

1. **Find the proxy's storage folder** for your install:

   | Install shape | Storage folder |
   |---|---|
   | Linux, system (`install-system.sh`) | `/var/lib/collabhost/caddy/` |
   | Linux, user (`install.sh`) | `~/.local/share/caddy/` |
   | macOS, user (`install.sh`) | `~/Library/Application Support/Caddy/` |
   | Windows, system (`install-system.ps1`) | `%ProgramData%\Collabhost\caddy\` |
   | Windows, user (`install.ps1`, console or user service) | `caddy\` in the install folder: `%USERPROFILE%\.collabhost\bin\caddy\` by default |
   | `Proxy:StoragePath` / `COLLABHOST_PROXY_STORAGE_PATH` set | that folder |

   On a Windows user install made before v1.4.1 there may also be an
   `%AppData%\Caddy\` folder. Current versions don't use it, but it holds an
   older certificate authority's private key: delete it.

2. **Note the old root's fingerprint** (you'll need it to remove the old root
   from devices):

   ```sh
   openssl x509 -in <storage folder>/pki/authorities/local/root.crt -noout -fingerprint -sha256
   ```
   ```powershell
   (Get-PfxCertificate <storage folder>\pki\authorities\local\root.crt).Thumbprint
   ```

   Removing it from a macOS device takes the SHA-1 fingerprint written without
   colons, so if you trust the root on a Mac, also note this one (`openssl`
   prints the fingerprint with colons; `cut` and `tr` strip the label and the
   colons):

   ```sh
   openssl x509 -in <storage folder>/pki/authorities/local/root.crt -noout -fingerprint -sha1 | cut -d= -f2 | tr -d :
   ```

3. **Stop Collabhost.** The proxy stops with it.

4. **Delete two folders** inside the storage folder: `pki/` (the certificate
   authority) and `certificates/local/` (the site certificates it signed).
   Delete both: if you keep `certificates/local/`, the proxy goes on serving the
   old site certificates, which the new root doesn't vouch for, until each one
   comes up for renewal.

5. **Start Collabhost.** The proxy creates a new certificate authority and
   issues new site certificates as it starts. Start any app that doesn't start
   on its own.

The commands for steps 3 to 5:

```sh
# Linux, system install
sudo systemctl stop collabhost
sudo rm -rf /var/lib/collabhost/caddy/pki /var/lib/collabhost/caddy/certificates/local
sudo systemctl start collabhost

# Linux / macOS, user install (stop it the way you run it: Ctrl+C, or the user service)
systemctl --user stop collabhost.service                       # if you use the user service
rm -rf ~/.local/share/caddy/pki ~/.local/share/caddy/certificates/local                  # Linux
rm -rf ~/Library/Application\ Support/Caddy/pki ~/Library/Application\ Support/Caddy/certificates/local   # macOS
systemctl --user start collabhost.service                      # or start collabhost again
```

```powershell
# Windows, system install (elevated PowerShell)
Stop-Service Collabhost
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\caddy\pki", "$env:ProgramData\Collabhost\caddy\certificates\local"
Start-Service Collabhost

# Windows, user install (elevated PowerShell if you use the user service; Ctrl+C in the console window otherwise)
Stop-Service CollabhostUser                                    # if you use the user service
Remove-Item -Recurse -Force "$HOME\.collabhost\bin\caddy\pki", "$HOME\.collabhost\bin\caddy\certificates\local"
Start-Service CollabhostUser                                   # or start collabhost.exe again
```

6. **Check.** The `root.crt` in `pki/authorities/local/` now has a different
   fingerprint (step 2's command). Until the host itself trusts the new root,
   opening the dashboard there warns about the certificate; that is expected.

7. **On each device, trust the new root and remove the old one.** Copy the new
   `root.crt` off the host and import it as in §9.11.2. The old and the new root
   have the **same name** ("Collabhost Local Authority - 2026 ECC Root"), so
   remove the old one by its fingerprint, not its name:

   - **Windows:** import the new root, then remove every other Collabhost root
     (use the same store you imported into; `Cert:\CurrentUser\Root` for
     per-user trust):

     ```powershell
     Import-Certificate -FilePath .\root.crt -CertStoreLocation Cert:\LocalMachine\Root
     $keep = (Get-PfxCertificate .\root.crt).Thumbprint
     Get-ChildItem Cert:\LocalMachine\Root |
       Where-Object { $_.Subject -like '*Collabhost Local Authority*' -and $_.Thumbprint -ne $keep } |
       Remove-Item
     ```

     If you trust roots from more than one Collabhost host on this device,
     remove only the old root's thumbprint (step 2) instead.
   - **Debian / Ubuntu:** copy the new root over the file you added before, then
     update; the old root is dropped from the trust store:

     ```sh
     sudo cp root.crt /usr/local/share/ca-certificates/collabhost-caddy.crt
     sudo update-ca-certificates
     ```
   - **Fedora / RHEL:** the same, with
     `/etc/pki/ca-trust/source/anchors/collabhost-caddy.crt` and
     `sudo update-ca-trust`.
   - **macOS:** remove the old root by its SHA-1 fingerprint (from step 2,
     without colons), then add the new one as in §9.11.2:

     ```sh
     sudo security delete-certificate -Z <old SHA-1 fingerprint, no colons> /Library/Keychains/System.keychain
     ```
   - **Firefox, iOS, Android:** delete the old "Collabhost Local Authority"
     certificate in the settings where you added it, then import the new one.

#### 9.11.5 Replacing Let's Encrypt keys

When `Proxy:DnsProvider` is set (§8.4), the proxy gets its site certificates
from Let's Encrypt. It keeps their private keys, and the key of the Let's
Encrypt account it registered, in its storage folder (the table in §9.11.4,
step 1):

```
<storage folder>/certificates/acme-v02.api.letsencrypt.org-directory/<host>/<host>.key    one folder per host name, with <host>.crt beside the key
<storage folder>/acme/acme-v02.api.letsencrypt.org-directory/users/default/default.key    the account key
```

They stay there after you unset `Proxy:DnsProvider`, so look for those two
folders rather than at the setting. Replace them if someone else may have
read them, for example through a static site whose folder contained the
proxy's storage (§5.6). Nothing changes on your devices afterwards: they
already trust Let's Encrypt.

1. **Replace the DNS provider's API token first** if it may have been read
   too: revoke it at the provider, create a new one, and put it where the old
   one was (§8.4, step 3). The proxy needs a working token to get the new
   certificates.

2. **Revoke each exposed certificate** while you still have its key.
   Collabhost and its proxy have no command for this; Certbot, the client
   Let's Encrypt recommends, does it with the certificate file and its key. It
   signs the request with that key, so it needs no Let's Encrypt account and
   can run on any machine that has the two files. Certbot no longer supports
   Windows: on a Windows install, copy the two files into WSL or to a Linux
   machine (from an elevated PowerShell on a system install), install Certbot
   there as https://certbot.eff.org/instructions says, and give it the
   copies' paths. Once per host folder:

   ```sh
   sudo certbot revoke --non-interactive --no-delete-after-revoke --reason keyCompromise \
     --cert-path "<storage folder>/certificates/acme-v02.api.letsencrypt.org-directory/<host>/<host>.crt" \
     --key-path "<storage folder>/certificates/acme-v02.api.letsencrypt.org-directory/<host>/<host>.key"
   ```

   Certbot answers "Congratulations! You have successfully revoked the
   certificate". Let's Encrypt explains revoking at
   https://letsencrypt.org/docs/revoking/. A folder named
   `acme-staging-v02.api.letsencrypt.org-directory` holds test certificates
   that no browser trusts; they need no revoking.

3. **Stop Collabhost.** The proxy stops with it.

4. **Delete two folders** inside the storage folder: `certificates/` and
   `acme/`. The proxy gets everything in them again.

5. **Start Collabhost.** The proxy registers a new Let's Encrypt account and
   gets a new certificate, with a new key, for each host. Start any app that
   doesn't start on its own. If you no longer use Let's Encrypt, it does
   neither; skip step 6.

The commands for steps 3 to 5:

```sh
# Linux, system install
sudo systemctl stop collabhost
sudo rm -rf /var/lib/collabhost/caddy/certificates /var/lib/collabhost/caddy/acme
sudo systemctl start collabhost

# Linux / macOS, user install (stop it the way you run it: Ctrl+C, or the user service)
systemctl --user stop collabhost.service                       # if you use the user service
rm -rf ~/.local/share/caddy/certificates ~/.local/share/caddy/acme                                  # Linux
rm -rf ~/Library/Application\ Support/Caddy/certificates ~/Library/Application\ Support/Caddy/acme  # macOS
systemctl --user start collabhost.service                      # or start collabhost again
```

```powershell
# Windows, system install (elevated PowerShell)
Stop-Service Collabhost
Remove-Item -Recurse -Force "$env:ProgramData\Collabhost\caddy\certificates", "$env:ProgramData\Collabhost\caddy\acme"
Start-Service Collabhost

# Windows, user install (elevated PowerShell if you use the user service; Ctrl+C in the console window otherwise)
Stop-Service CollabhostUser                                    # if you use the user service
Remove-Item -Recurse -Force "$HOME\.collabhost\bin\caddy\certificates", "$HOME\.collabhost\bin\caddy\acme"
Start-Service CollabhostUser                                   # or start collabhost.exe again
```

6. **Check.** Each host folder under `certificates/` has a `.key` file dated
   after step 5, and the certificate a browser shows for each host was issued
   today.

7. **Watch for certificates you didn't ask for.** Let's Encrypt lets an
   account reuse a proof that it controls a host name for up to 30 days, so
   whoever has the old account key may be able to get certificates for your
   host names until then, without your DNS token, and to revoke the ones your
   proxy has. Search for your domain in a certificate transparency log such
   as https://crt.sh during that time. If a certificate appears that your
   proxy didn't get, revoke it as Let's Encrypt's guide describes under
   "Using a different authorized account" (with Certbot, run where step 2 ran
   it).

### 9.12 User-type changes are not picked up (Linux)

Collabhost watches the user-types directory (the path resolved from
`COLLABHOST_USER_TYPES_PATH` or `TypeStore:UserTypesDirectory`, see §5.4)
with a `FileSystemWatcher` and reloads the type catalog when files change.
The watcher works on local filesystems but has known gaps:

- **Network filesystems** (NFS, SMB / CIFS) — change notifications either
  do not propagate or arrive on a long delay, depending on mount options
  and the server implementation.
- **Container overlay mounts** (Docker, Podman) — bind-mounts from the
  host into a container can mask the inotify events the watcher relies on.

When you add, edit, or remove a JSON file in the user-types directory and the
change does not show up in the dashboard within a few seconds, send Collabhost
a `SIGHUP` to force a reload:

```sh
# Find the running PID. systemd user-unit or system-unit:
pgrep -f collabhost
# Or, if you launched from a wrapper script:
ps -ef | grep collabhost

# Force an immediate user-type reload:
kill -HUP <pid>
```

Collabhost logs the reload trigger and the resulting type counts at
`info` level:

```
TypeStore reload triggered by SIGHUP
TypeStore reloaded: 7 built-in + 2 user types, 53 bindings
```

If the new type still does not appear after the SIGHUP, validation failed
on one of the JSON files. Validation errors land in the same log stream
at `warning` level, naming the offending file and field path; fix the
JSON and SIGHUP again.

`SIGHUP` is Linux-only. Windows operators with a similarly stuck watcher
should restart the service (`Restart-Service Collabhost` for the
system-scope service shape, §5.5.4); user types are re-read on every
process start.

---

## 10. Uninstall

There is no uninstall script. The user-scope teardown shape differs slightly
between Linux / macOS and Windows; a per-platform recipe follows. For the
system-scope Linux install (`install-system.sh`), see the **Uninstall** block
in §5.5.2.

### 10.1 Linux / macOS (user-scope)

```sh
rm -rf $HOME/.collabhost
```

If you set `COLLABHOST_DATA_PATH` or `COLLABHOST_USER_TYPES_PATH` to a path
outside `$HOME/.collabhost`, delete those locations as well.

Remove the installer's two-line PATH block (`# Added by collabhost installer`
+ the `export PATH=...` line below it) from your shell RC file:

```sh
sed -i '/# Added by collabhost installer/,+1d' ~/.bashrc    # or ~/.zshrc / ~/.profile
```

(GNU `sed`. On macOS use `sed -i ''` with the same expression.)

### 10.2 Windows (user-scope)

Run from a regular (non-admin) PowerShell unless noted otherwise. Several
steps trigger interactive system dialogs — the per-step note calls those out.

```powershell
# 1. Stop running processes (no-op if nothing is running).
Get-Process collabhost,caddy -ErrorAction SilentlyContinue | Stop-Process -Force

# 2. Remove the install directory.
Remove-Item -Recurse -Force "$HOME\.collabhost"

# 3. Remove %USERPROFILE%\.collabhost\bin from your User PATH.
[Environment]::SetEnvironmentVariable(
  'PATH',
  (([Environment]::GetEnvironmentVariable('PATH','User') -split ';') |
    Where-Object { $_ -and -not $_.EndsWith('.collabhost\bin') }) -join ';',
  'User')
```

Or for step 3, use the GUI: **Settings → System → About → Advanced system
settings → Environment Variables** (or run `SystemPropertiesAdvanced`) and
remove the `%USERPROFILE%\.collabhost\bin` entry from your **User PATH**.
The installer does not write to System PATH.

If you set `COLLABHOST_DATA_PATH` or `COLLABHOST_USER_TYPES_PATH` to a path
outside `$HOME\.collabhost`, delete those locations as well.

**Hosts file entries (if you added any per §9.10.2).** Manually edit
`C:\Windows\System32\drivers\etc\hosts` (admin-elevated editor required) and
remove the lines pointing app subdomains at the Collabhost host.

**CA cert in the user trust store (optional — see §10.3 for whether you
want to do this).** Removing the cert triggers the same confirmation dialog
as the import (per §9.11.2's note); click **Yes** when prompted:

```powershell
# Find the thumbprint first.
Get-ChildItem Cert:\CurrentUser\Root |
  Where-Object { $_.Subject -like '*Collabhost Local Authority*' }

# Then remove by thumbprint.
Remove-Item -Path "Cert:\CurrentUser\Root\<thumbprint>"
```

If you imported into `Cert:\LocalMachine\Root` instead (admin install per
§9.11.2), use that path and run from an administrator PowerShell. The
LocalMachine remove typically does not prompt — Windows treats admin-context
machine-store edits as already-authorized.

### 10.3 Bundled-Caddy CA storage (deliberately persistent)

> **Note.** On Linux and macOS, your bundled-Caddy CA storage is **not**
> removed by the user-scope teardown steps above. This is deliberate —
> preserving the CA across reinstalls means devices that imported your CA root
> cert (per §9.11) keep working through reinstall. To wipe the CA too (every
> LAN device will need to re-trust the freshly generated root on next install),
> also remove:
>
> | Platform | Path |
> |----------|------|
> | Linux (user-scope, `Proxy:StoragePath` unset) | `~/.local/share/caddy/` |
> | macOS (user-scope) | `~/Library/Application Support/Caddy/` |
> | Linux system-scope | `/var/lib/collabhost/caddy/` (already covered by the §5.5.2 uninstall block) |
>
> On Windows user scope the CA lives in `caddy\` inside the install folder, so
> removing the install folder (§10.2, step 2) removes it too, and devices that
> trusted it need the new root after a reinstall. An `%AppData%\Caddy\`
> folder left by an install made before v1.4.1 is unused; delete it (it holds
> an older CA's private key).
>
> If you set `Proxy:StoragePath` to a custom location, remove that path
> instead. See §9.11.1 for the full path table and how the storage layout
> maps onto the trust artifacts (`pki/authorities/local/root.crt` and the
> private `root.key`).

---

## 11. Verifying checksums (manual downloads)

If you downloaded an archive directly from the Releases page, you can verify
the checksum against the release's `checksums.txt`.

```sh
# Linux
sha256sum -c collabhost-X.Y.Z-linux-x64.tar.gz.sha256
```

```sh
# macOS
shasum -a 256 -c collabhost-X.Y.Z-osx-arm64.tar.gz.sha256
```

```powershell
# Windows
$expected = (Get-Content checksums.txt | Select-String 'collabhost-X.Y.Z-win-x64.zip$').Line -split '\s+' | Select-Object -First 1
if (-not $expected) { throw 'Checksum line not found for this archive.' }
$actual   = (Get-FileHash -Algorithm SHA256 collabhost-X.Y.Z-win-x64.zip).Hash.ToLower()
if ($expected -ne $actual) { throw 'Checksum mismatch.' } else { 'OK' }
```

The install scripts do this automatically — failure to match aborts the
install before extraction.

### Verifying build provenance

A checksum shows the download arrived intact, but `checksums.txt` sits on the
same release page as the archive, so anyone able to replace one could replace
both. Each archive therefore also carries a signed build-provenance
attestation: a record, signed through GitHub, of the repository, workflow and
release tag that built it. It cannot be forged by editing the release.

To check it, install the [GitHub CLI](https://cli.github.com/), sign in with
`gh auth login` (the CLI needs a sign-in to look the attestation up), and run,
in the directory holding the archive (use the archive and version you
downloaded):

```sh
gh attestation verify collabhost-X.Y.Z-linux-x64.tar.gz \
  --repo MrBildo/collabhost \
  --signer-workflow MrBildo/collabhost/.github/workflows/publish.yml \
  --source-ref refs/tags/vX.Y.Z
```

On Windows, put the command on one line, or end each line with a backtick
instead of `\`. The command succeeds (exit status 0) only when the archive was
built by the release workflow from that tag. If it fails, including with "no
attestations found", the archive is not the one the release built: do not
install it. Keep the two flags after `--repo`: without them, an archive built
by this repository's test workflows would also pass. Releases before v1.10.0
have no attestation.
