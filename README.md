# File Transfer

**English** | [简体中文](README.zh-CN.md)

This repository publishes the complete source code (**source-available**) of the **File Transfer** suite—including the **Windows client**, **Android client**, **Linux relay server**, **Windows offline root authority console (`FT Authority`)**, and automated deployment scripts—for independent security audit. In addition to cross-network **Server Transfer**, the clients also support **Trusted Network** (high-speed direct transfer on the same trusted Wi-Fi) and **Wi-Fi Direct** (peer-to-peer transfer without a router). For Server Transfer, security is enforced across three layers: **first, at the transport layer**, all client–server traffic runs over HTTPS / WSS with a self-signed ECDSA P-256 certificate, and clients pin the server's **SPKI SHA-256** public key fingerprint directly instead of trusting external CAs, preventing man-in-the-middle interception and proxy certificate substitution; **second, at the data layer**, every transfer is end-to-end encrypted (E2EE)—both devices mutually verify each other's device certificate, perform an ephemeral **ECDH P-256** key exchange, derive separate 256-bit keys via **HKDF-SHA256** for the manifest, payload chunks, and commit confirmation, and authenticate-encrypt all filenames, file chunks, and text messages with **AES-256-GCM**, so the relay server only ever handles ciphertext, cannot read or tamper with your data, and removes staged data once a transfer completes or is cleaned up; **third, at the identity and authorization layer**, an offline root architecture locks the administrator's **ECDSA P-256** root private key inside the local user's **Windows CNG** key store as non-exportable, while the server holds only the root public key and cannot issue device certificates on its own—each client device generates its own hardware/OS-backed identity key (Windows CNG / Android Keystore) and must be manually verified via a 6-digit code and public key fingerprint before the local authority signs its certificate.

If you only need local transfers (Trusted Network or Wi-Fi Direct), simply download the official prebuilt **Windows** and **Android** clients from **[apps.tttlab.com](https://apps.tttlab.com)**—no server is required. To enable cross-network **Server Transfer**, prepare components from **two places**: download the server and authority release bundle from this repository's GitHub Releases to deploy the Linux relay server on your own host and set up the local Windows authority console, and download the official prebuilt **Windows** and **Android** clients from **[apps.tttlab.com](https://apps.tttlab.com)** (prebuilt clients are published exclusively on the official website; GitHub Releases only distributes the server and authority bundle). The guide below walks through deploying your own server and setting up Server Transfer from scratch.

---

## Before You Deploy (Traffic, Cost, and Disk Space)

**Make sure your server is suitable for relaying files.** The relay server receives, temporarily stores, and forwards end-to-end encrypted chunks. Successfully transferring a 10 GiB file uses roughly 10 GiB of inbound traffic and 10 GiB of outbound traffic on your server, plus protocol overhead and retries. Check whether your hosting plan bills outbound-only or combined traffic, your monthly allowance, overage pricing, bandwidth limits, and free disk space. **Do not enable Server Transfer if pricing is unclear, traffic is limited, or disk space is tight.** Overages can cause unexpected bills, throttling, or suspension, and running out of disk space will break transfers and may affect other services on the same host.

For example, transferring 10 GiB once a day uses about 300 GiB inbound and 300 GiB outbound over 30 days—budget ~300 GiB plus headroom on outbound-only plans, or ~600 GiB plus headroom on combined-traffic plans. Set up traffic, billing, and disk alerts in your cloud console beforehand. The setup assistant cannot inspect your billing plan or cap your costs.

| Check before deploying | What to verify |
| --- | --- |
| Free disk space | Single transfers are capped at 20 GiB and staged relay storage at 25 GiB. On Linux, the server checks the root filesystem `/` and refuses writes if projected free space would drop below 20 GiB. Leave at least 45 GiB free after installation, plus space for logs and backups. If `/srv` is on a separate volume, make sure that volume can also hold staged data. |
| Bandwidth | Check both inbound and outbound limits, especially outbound throttling. Real-world speed is also bounded by the sender's upload and receiver's download speeds. |
| Usage model | Both devices must open **Server Transfer** at the same time. The server holds at most two online transfer slots simultaneously and deletes staged relay data after completion or cleanup—keep needed files on the receiving device. |

**First-time setup order**: Download the server & authority bundle and the clients separately → prepare your Linux server and SSH access in the cloud console → double-click `FT-Setup.cmd` and choose `1` → initialize the root key in `FT Authority` → copy the Server URL and Fingerprint from `FT Authority` into each client, approve each device, and run a test transfer. You can press Enter to accept default ports, and a plain public IPv4 address works without a domain. To re-check an existing server's address and fingerprint, choose `2`.

## 1. Download the Server Bundle and Clients Separately

While the full source code of the entire suite is published in this repository for audit, **prebuilt releases are distributed in two places**: the **server & authority deployment bundle** is published on GitHub Releases, and the official prebuilt **Windows and Android clients** are published on **[apps.tttlab.com](https://apps.tttlab.com)**. Download them separately and do not overwrite one folder with another. **You do not need to compile from source or install the .NET SDK on Linux.**

### 1.1 Server & Authority Release Bundle (GitHub Releases)

On a Windows 11 x64 administrator PC, download the server & authority release bundle matching your clients' major version from GitHub Releases, verify the source, and extract it to a normal folder such as `C:\FT\server-release`. Do not run programs directly from inside a ZIP archive, and do not move the launcher scripts on their own. All paths below are relative to the extracted bundle root.

| Location | Files to keep | Purpose |
| --- | --- | --- |
| Root folder | `FT-Setup.cmd`, `FT-Setup.ps1`, `README.md`, `README.zh-CN.md`, `LICENSE` | Double-click `FT-Setup.cmd` to start the setup assistant, which invokes `FT-Setup.ps1` |
| `server-linux-x64\` | All 5 files listed below | For `x86_64` Linux servers |
| `server-linux-arm64\` | All 5 files listed below | For `aarch64` Linux servers |
| `authority\` | `server-transfer-authority.exe` | Run on the administrator's Windows PC to approve and revoke devices |

**The 5 files inside each server architecture folder** are listed below. Keep both architecture folders intact; the assistant detects your server's CPU architecture and uploads only the matching set. Neither the authority console nor your SSH private key is ever uploaded.

| File | Purpose |
| --- | --- |
| `server-transfer-server` | Always-on encrypted relay daemon |
| `server-transfer-admin` | Admin CLI invoked by `FT Authority` over SSH |
| `install-server.sh` | First-time install, dependency setup, startup, backup, and upgrade |
| `configure-server.sh` | Service account, TLS certificate, systemd units, and rate-limiting rules |
| `SHA256SUMS.txt` | Verified by the assistant on both Windows and Linux |

If any assistant or server file is missing, re-download the complete bundle. Checksums detect corruption, but always confirm the download source itself is trustworthy.

### 1.2 Transfer Clients (Download Official Builds from apps.tttlab.com)

Prebuilt Windows and Android clients are not included in GitHub Releases. Download the official prebuilt client for each device from **[apps.tttlab.com](https://apps.tttlab.com)** (recommended; exact package filenames depend on the release):

- **Windows PC**: Download the official Windows client (typically `File Transfer.exe` or the current release package). Your administrator PC can also serve as one of the transfer devices.
- **Android phone**: Download and install the officially signed APK on Android 10 or later. If you do not have an Android device handy, you can test end-to-end with two Windows PCs.

## 2. Prepare Your Cloud Server and SSH Credentials

### 2.1 Choose Your SSH Login Method

Use one long-lived Windows user account to run both the setup assistant and `FT Authority`. Both rely on Windows OpenSSH. **If you already have an SSH key that logs into your server non-interactively, skip to Section 2.2.** If your cloud provider already gave you an OpenSSH private key (such as a `.pem` file), store it safely and note its full path—no need to generate another one.

**If you do not have an SSH key yet**, double-click `FT-Setup.cmd`, enter `3`, and press Enter. Enter the same passphrase twice when prompted (nothing echoes on screen). Note the two generated files:

| Location on Windows | How to use it |
| --- | --- |
| `%USERPROFILE%\.ssh\ft_admin` | SSH private key. Keep it on this PC with an encrypted backup; never upload it, share it, or put it in a release folder |
| `%USERPROFILE%\.ssh\ft_admin.pub` | SSH public key. The assistant prints a full line starting with `ssh-ed25519`. Paste it into your cloud provider's SSH Public Key field when creating the server |

If either file already exists, the assistant stops rather than overwriting it. You can reopen `ft_admin.pub` in Notepad anytime to copy the public key again. If your server is already created, prefer adding the public key via your cloud console; if the console does not support that, see Section 6.1.

**Start the Windows SSH Agent (Required Step)**: Whenever you use **`ft_admin` generated by option `3`**, or any passphrase-protected or non-default private key, you must start the Windows [OpenSSH Authentication Agent](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_keymanagement) (`FT Authority` cannot pop up a passphrase prompt). Press `Win+R`, run `services.msc`, open **OpenSSH Authentication Agent**, set **Startup type** to **Automatic**, click **Apply**, and click **Start**. After granting administrator consent if prompted, continue running the assistant under your regular Windows user account.

### 2.2 Prepare the Instance in Your Cloud Console

1. Create or select a systemd-based Linux server—Ubuntu Server 24.04 LTS is recommended (the assistant also supports Ubuntu 22.04 and Debian 12). Choose `x86_64` or `ARM64`, attach a public IPv4 address, and keep console or rescue access available.
2. Make sure you can log in as a regular `sudo`-capable user such as `ubuntu` with your SSH public key bound to it. If your provider only gives you `root` (common on some cloud providers), follow Section 6.1 first to create a regular admin user and install your public key.
3. Record the public IPv4 address, Linux admin username, and SSH port. Ensure the server can reach OS package mirrors and sync its clock. If you have a domain, create an `A` record pointing directly to this IPv4 address and disable any proxy that replaces TLS certificates (for example, set Cloudflare to grey-cloud **DNS only**). Skip this if using a plain IP.
4. Open the instance's **Security Group** / **Inbound Rules** and add the TCP rules below. Save and verify they are attached to the right instance. Keep existing SSH/rescue access intact.
5. Note the server's SSH host key fingerprints from your trusted cloud console for first-connection verification. If the console does not list them, run this command in the provider's web console and keep the output:

```bash
for key in /etc/ssh/ssh_host_*_key.pub; do ssh-keygen -lf "$key"; done
```

| Target port | Allowed source | Purpose |
| --- | --- | --- |
| Your SSH port (usually `22`) | Your admin PC's current public IPv4 with `/32` (search "what is my IP" in a browser or click "My IP" in the cloud security group, e.g. `1.2.3.4/32`) | Uploading files and managing the server. Update if your network/public IP changes |
| FT port (default `8443`) | Networks used by your admin PC and transfer devices | Public verification and transfers. To allow phones on arbitrary mobile networks, you can open this port to `0.0.0.0/0`, which makes the HTTPS endpoint reachable from the entire IPv4 Internet |

Do not open any database port. Both the cloud security group and the Linux host firewall filter traffic independently. The assistant adds an allow rule for the FT port if UFW is active; restrict allowed source IPs in your cloud security group.

## 3. Run the Setup Assistant for First-Time Installation

### 3.1 Enter Connection Details

On your administrator PC, double-click `FT-Setup.cmd` in the extracted bundle root, enter `1`, and press Enter. Only use option `1` on a server that does not already have FT installed. Replace all examples below with your real values.

| Prompt | Example | How to fill it |
| --- | --- | --- |
| Public IPv4 address | `203.0.113.10` | Your instance's real public IPv4 (example documentation IPs are rejected). No private IP, scheme, or port |
| Linux admin username | `ubuntu` | Press Enter if the default matches. This user gets access to manage devices and read the server TLS certificate |
| SSH port | `22` | Press Enter if unchanged |
| FT port | `8443` | Press Enter for default, or choose an unused port in `1024–65535` that differs from SSH and is open in the security group |
| FT domain | *(blank)* | Press Enter for IP-only setup. If your DNS `A` record is already live, enter e.g. `ft.example.com` (no scheme, port, or path) |

### 3.2 Verify Host Identity and Confirm Installation

1. On first connection, OpenSSH may ask `Are you sure you want to continue connecting`. Compare the key algorithm and `SHA256:…` fingerprint character-by-character against Section 2.2. Type `yes` only on an exact match. Stop immediately on any mismatch or host-key-changed warning.
2. If key login already succeeds, the assistant immediately shows the detected architecture. If public-key authentication fails and the assistant asks to load a private key, double-check the address/username, then press Enter to use `ft_admin` (or enter the full path to your provider key) and enter its passphrase. The assistant loads the key into your user's `ssh-agent` and verifies login again.
3. Review the target user, host, and architecture. Type uppercase `YES` to begin uploading and installing. Enter your Linux admin `sudo` password if prompted (cloud images with passwordless `sudo` will not ask). Keep the window open until finished.
4. Wait until the assistant prints the authority SSH address/port, remote admin tool path, client HTTPS URL, and SPKI fingerprint. **Only a green verification pass message means the end-to-end check succeeded.** Once you configure `FT Authority`, you can also view and copy the client URL and SPKI fingerprint inside `FT Authority` anytime—or run `FT-Setup.cmd` option `2` later.

### 3.3 What the Assistant Does

- Detects the CPU architecture and verifies SHA-256 checksums before and after upload. Aborts first-time install if existing FT paths, systemd units, or accounts are detected so nothing is accidentally overwritten.
- Checks free space on `/`, port availability, and host firewall policy, installs OS dependencies, and places both binaries under `/opt/file-transfer/`.
- Creates the low-privilege `file-transfer` user and runtime directories, adds your SSH user to the `file-transfer` group, generates `/etc/file-transfer/server.key` and `server.crt` on the server, configures shared group permissions on `/var/lib/file-transfer/state.db`, and prepares `/srv/file-transfer/data/` for staged ciphertext.
- Enables connection rate limiting and the FT systemd service on boot, checks the local health endpoint, reads the SPKI fingerprint and device list over a fresh SSH session, and runs `enrollment close` once on initial install to verify write permissions.
- Connects from your Windows PC to the public HTTPS `/health/live` endpoint and validates the server public key using [curl `--pinnedpubkey`](https://curl.se/libcurl/c/CURLOPT_PINNEDPUBLICKEY.html). If the public check fails, see Section 6 and rerun option `2`—do not reinstall.

**Next you still need to initialize the root key.** The SSH host fingerprint verifies the Linux host, the SPKI fingerprint verifies the HTTPS server, and the device public key fingerprint verifies enrollment requests—never mix them up. The release bundle never contains your server address, SSH private key, TLS private key, root key, or device records.

## 4. Initialize the Sole Root Key on Windows

**Choose the long-term Windows PC and user account before proceeding.** The root private key signs device certificates and stays inside that Windows user's CNG key store. Reinstalling Windows, deleting the user profile, or losing the PC means losing the ability to issue new certificates—copying the `.exe`, `settings.json`, or server database alone cannot restore the root private key.

1. Under the same Windows user tested in Section 3, launch `authority\server-transfer-authority.exe` from the server release bundle and open **Connection & Root Key**.
2. Fill in the fields below and click **Save Connection Settings**. Switch to **Pending Requests** and click **Refresh** to confirm SSH works with no errors.
3. Return to **Connection & Root Key**. Only when it shows **Local root key is not initialized** and you are sure this is a fresh server, click **Initialize Root** and confirm.
4. `FT Authority` generates a non-exportable ECDSA P-256 root private key locally and writes its public key into `state.db` over SSH. Wait for **Root key initialized** and **Local root key is ready**; at the same time, **Client Connection Details** (Server URL and Certificate Fingerprint with one-click **Copy** buttons) will appear at the top of **Pending Requests** and at the bottom of **Connection & Root Key**. If initialization was interrupted, keep the same Windows user and server, fix the connection, and retry.

| `FT Authority` field | Example | Rules |
| --- | --- | --- |
| SSH address | `ubuntu@203.0.113.10` | Must match the SSH target printed by the assistant; no `https://` or port |
| SSH port | `22` | The SSH port printed by the assistant |
| Remote admin tool path | `/opt/file-transfer/server-transfer-admin` | Keep this exact absolute path |

**Never use Full Reset (SSH) to troubleshoot connection issues.** It replaces the root key, revokes every existing device, and deletes active transfers. Protect any SSH account with admin access carefully.

Connection settings and the key name are stored in `%LOCALAPPDATA%\ServerTransferAuthority\settings.json`. Do not delete it or point an already-initialized console at another empty database; changing the SSH address alone does not push the existing root public key to a new database.

## 5. Authorize Two Devices and Run Your First Transfer

### 5.1 Configure Server Details on Each Client

Open the **Windows** and **Android** clients you downloaded separately in Section 1.2. `FT Authority` and the Windows client are two separate apps—even if the admin PC is also a transfer device, it must still request device authorization.

1. Open **Settings** on the client and set an easily recognizable **Device name** (e.g. `Office PC`, `My Phone`).
2. Choose a writable **Inbox folder** (on Android, grant folder access when prompted).
3. Under **Server**, fill in the two fields below—you can click **Copy** directly from **Client Connection Details** at the top of **Pending Requests** in `FT Authority`. Click **Save All Settings** on Windows or **Save** on Android (an already-authorized Android client requires tapping **Edit** first).
4. Stay on the Settings page until you open enrollment in `FT Authority`.

| Client field | Value to enter |
| --- | --- |
| Server address (HTTPS) | The **Server URL** shown in `FT Authority` (e.g. `https://203.0.113.10:8443` for IP-only, or `https://ft.example.com:8443` for a direct-DNS domain). Do not append `/health/live`, `/api`, or an SSH username |
| Server public key fingerprint / Server certificate fingerprint | The exact **SPKI SHA-256 Base64** string shown in `FT Authority`. Every device connecting to the same server uses this exact value. Never paste a PEM certificate, SSH fingerprint, or release checksum |

### 5.2 Approve One Device at a Time

1. **`FT Authority`**: Open **Pending Requests**, click **Open for 10 min**, and confirm enrollment is open.
2. **First client**: Click **Request Authorization** and keep the page open. The client prepares its identity key and displays a 6-digit verification code and request ID.
3. **`FT Authority`**: Click **Refresh** and locate the request. Verify the device name, 6-digit code (including leading zeros; it may appear as two 3-digit groups), and full request ID directly against the physical device screen.
4. **Verify device identity**: `FT Authority` shows the full public key fingerprint, while clients display the first 16 hex characters—compare the matching prefix ignoring colons, hyphens, and letter case. On Windows, also verify the full Device ID (Android's enrollment view does not display the full Device ID separately). Never approve if anything mismatches or the request is unexpected.
5. **`FT Authority`**: Click **Approve** and confirm the dialog. The client polls automatically until it shows **Device authorized**. Click **Refresh** under **Authorized Devices** to confirm (showing `Offline` before entering the transfer screen is normal).
6. **Second client**: Repeat the same request and approval steps. Reopen enrollment if the 10-minute window closed, or submit a new request if an individual request expired.
7. **`FT Authority`**: Once both devices are authorized, click **Close Enrollment**. Open it temporarily whenever you add another device later. Authorized devices continue using the server even after `FT Authority` is closed.

### 5.3 Verify End-to-End Transfer

1. Put your PC on broadband and switch your phone off Wi-Fi onto mobile data so traffic genuinely traverses the public Internet.
2. On both devices, select **Server Transfer** and click/tap **Connect**. The first device waits for the peer; once the second enters, both should show connected. The server supports up to two online transfer devices at once.
3. On Windows, pick a small file and click **Send Files**. Open the received file in your phone's inbox folder to verify its contents, then send a short text message back from the phone to the PC.
4. If both directions succeed, deployment is complete. Keep secure backups of your server address, port, SPKI fingerprint, Linux admin username, SSH private key, and the Windows user holding the root key. Leave enrollment closed during normal use.

## 6. Manual Steps (Only If Prerequisites Are Missing or Something Fails)

### 6.1 Creating a Regular Admin User and Adding Your Public Key

**If your cloud provider only gives you `root`**, log into your trusted cloud web console as `root` and create a regular admin user (below uses `ftadmin`, only if it does not already exist; automatically installs `sudo` on minimal Debian 12 images where it is absent). Set a Linux password when prompted and press Enter through optional profile fields:

```bash
(command -v sudo >/dev/null || (apt-get update && apt-get install -y sudo)) && adduser ftadmin && usermod -aG sudo ftadmin && sudo -iu ftadmin
```

**Important**: After creating and switching into `ftadmin`, any SSH public key configured in your cloud console is still attached only to `root`. **Immediately run the "Add public key manually" snippet below inside the `ftadmin` session** before returning to Windows (and enter `ftadmin` as the Linux admin username in the assistant).

**To add an SSH public key manually**, make sure `whoami` matches the regular admin user you will log in as (if you are still `root`, run `sudo -iu ubuntu` or `sudo -iu ftadmin` first). Paste the block below, then paste the full `ssh-ed25519 ...` line from assistant option `3` when prompted. Existing keys are preserved:

```bash
(
  set -e
  read -r -p 'SSH public key: ' pub </dev/tty
  [[ $pub == ssh-ed25519\ * ]] || { echo 'Expected an ssh-ed25519 public key'; exit 1; }
  printf '%s\n' "$pub" | ssh-keygen -lf -
  mkdir -p ~/.ssh
  chmod 700 ~/.ssh
  touch ~/.ssh/authorized_keys
  chmod 600 ~/.ssh/authorized_keys
  grep -Fqx -- "$pub" ~/.ssh/authorized_keys || printf '\n%s\n' "$pub" >> ~/.ssh/authorized_keys
)
```

Return to Windows and rerun the assistant while keeping the cloud console open until login is confirmed. See the [Ubuntu OpenSSH Server guide](https://ubuntu.com/server/docs/how-to/security/openssh-server/) for details.

### 6.2 Troubleshooting

| Symptom | Resolution |
| --- | --- |
| Script fails to load when double-clicked | Make sure both `FT-Setup` files were extracted into the same folder. After verifying the source, check the ZIP file's **Properties** for an **Unblock** checkbox and re-extract. On managed corporate PCs, check PowerShell execution policy with IT |
| `ssh.exe`, `scp.exe`, `ssh-add.exe`, or `ssh-keygen.exe` not found | Open Windows **Settings → Optional features**, install [OpenSSH Client](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_install_firstuse), and relaunch the assistant |
| SSH timed out or refused | Check the IP, SSH port, your PC's current public IP, and the security group. In the cloud console, inspect `sudo systemctl status ssh` and `sudo ss -lntp` |
| Private key fails to load or non-interactive login fails | Check `ssh-agent` (Section 2.1), private key path, passphrase, Linux username, and `authorized_keys`. Do not select the `.pub` file. Use the same Windows user for both the assistant and `FT Authority` |
| `Host key verification failed` | Verify host fingerprints via Section 2.2. If a key changed unexpectedly, check with your cloud provider first—never disable host key verification |
| Missing file or SHA-256 mismatch | Verify the assistant directory and all 5 files inside the architecture folder; re-extract from the same trusted release bundle without editing `SHA256SUMS.txt` |
| Custom default-deny host firewall | The assistant only auto-configures active UFW or default-ACCEPT `INPUT` policies. Other default-deny firewalls halt installation safely; configure according to your existing firewall architecture without flushing rules |
| First install interrupted; retry reports existing paths | Run option `2` first and inspect logs below to preserve any existing database/cert. If it stopped before creating the service, review leftover files manually—the assistant never overwrites existing paths |
| Local health check passes, public HTTPS times out | Check cloud security groups, routing, port, and host firewall. If using a domain, run `Resolve-DnsName ft.example.com -Type A` on Windows to confirm IPv4; the service listens on IPv4, so avoid broken `AAAA` records |
| SPKI fingerprint mismatch | Refresh `FT Authority` or run option `2` to re-read the fingerprint. Check if you hit the wrong host, regenerated the key, enabled a TLS proxy (such as Cloudflare orange cloud), or dropped the trailing `=` |
| `curl` does not support `--pinnedpubkey` | Update Windows built-in `curl` or install a `curl` build with pinned public key support, then rerun option `2`. Never bypass fingerprint verification |
| `AUTHORITY_NOT_INITIALIZED` | Confirm `FT Authority` and clients point to the same server. For a fresh server run Section 4; for a migrated server verify the old database was restored |
| `AUTHORITY_ALREADY_INITIALIZED` | Another root key already owns this server. Locate the original `FT Authority` Windows user and verify you did not connect to the wrong host—do not blindly reset |
| Requests missing or enrollment closed | Click **Open for 10 min** again, resubmit from the client, click **Refresh**, and verify clocks and request expiry |
| Server online but transfers fail | Confirm both devices are authorized and inside **Server Transfer**, close any other device occupying a slot, and check inbox permissions and free space on `/` and `/srv` |

**Linux · Inspect logs only if startup fails** (via cloud console or SSH). Seeing `active (exited)` on `file-transfer-firewall.service` is normal. If logs report missing `connlimit` or `hashlimit`, confirm your kernel/virtualization supports both iptables modules:

```bash
sudo systemctl status file-transfer-firewall.service file-transfer.service --no-pager
sudo journalctl -u file-transfer-firewall.service -u file-transfer.service -n 80 --no-pager
df -h / /srv/file-transfer/data /var/lib/file-transfer
```

## 7. Backup, Upgrade, and Server Migration

### 7.1 Backup and Upgrade

Use only while the existing service is healthy. **Finish active transfers, close enrollment, and close `FT Authority` first (do not run admin commands while the service is stopped).** Backups contain the TLS private key and state database, consume disk space, and briefly stop the service. Keep the assistant window open until complete.

- **Backup only**: Double-click `FT-Setup.cmd` and choose `4`. After verifying the target and typing `YES`, the assistant archives the binaries, certificates, state database, staged data, and unit files under `/var/backups/ft/`, tests archive readability, prints the SHA-256 and path, and restarts the service. Optionally run option `2` afterward.
- **Upgrade binaries**: Read release notes first to confirm no manual config or database migration is required. Extract the new server release bundle, double-click the **new** `FT-Setup.cmd`, and choose `5` with your existing address and port. It backs up first, replaces both Linux binaries, restarts the service, and re-runs verification without touching your TLS certificate or root key.
- **Store backups safely**: Record the filename and SHA-256 and copy the archive off-server via an encrypted backup channel. This archive does **not** include your Windows root private key or SSH private key. Never copy a live `state.db` directly without stopping the service, as uncheckpointed SQLite WAL data may be missed.

If an upgraded server fails to start, check Section 6 logs. The assistant does not auto-rollback the database. If the schema is unchanged, restore the previous binaries by substituting your real archive path below:

```bash
(
  set -e
  backup='/var/backups/ft/REPLACE_WITH_ACTUAL_BACKUP.tar.gz'
  sudo tar -tzf "$backup" >/dev/null
  sudo systemctl stop file-transfer.service
  sudo tar -xzf "$backup" -C / opt/file-transfer/server-transfer-server opt/file-transfer/server-transfer-admin
  sudo systemctl start file-transfer.service
)
```

If the database schema changed, preserve the current state and follow that release's recovery notes. Overwriting a newer database with an older backup loses subsequent changes and may re-enable revoked devices.

### 7.2 Changing IP, Rotating the Certificate, or Migrating Servers

**Keeping the same domain while changing IP**: Update your DNS `A` record, security group, and `FT Authority` SSH address, and re-verify the SSH host fingerprint. If clients connect via a domain already in the certificate and the server keeps its existing key, the SPKI fingerprint stays unchanged.

**Rotating the TLS certificate**: Run option `4` to back up first. Replace `IP` (and optional `DOMAIN`) below with your real values and run on Linux. This replaces the HTTPS private key and restarts the service—every client must update its SPKI fingerprint (refresh & copy from `FT Authority` or option `2`). The root key is unaffected. Skip this during normal upgrades:

```bash
(
  set -e
  IP='203.0.113.10'
  DOMAIN=''
  [[ -n $IP && $IP != 203.0.113.10 ]] || { echo 'Please replace with your real IP'; exit 1; }
  san="IP:$IP"
  if [[ -n $DOMAIN ]]; then san="DNS:$DOMAIN,$san"; fi
  tmp=$(mktemp -d)
  trap 'rm -f -- "$tmp/server.key" "$tmp/server.crt"; rmdir "$tmp"' EXIT
  openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$tmp/server.key"
  openssl req -new -x509 -sha256 -days 3650 -key "$tmp/server.key" -out "$tmp/server.crt" \
    -subj "/CN=${DOMAIN:-$IP}" -addext "subjectAltName=$san" \
    -addext "basicConstraints=critical,CA:FALSE" -addext "keyUsage=critical,digitalSignature" \
    -addext "extendedKeyUsage=serverAuth"
  sudo install -o root -g file-transfer -m 0640 "$tmp/server.key" /etc/file-transfer/server.key
  sudo install -o root -g root -m 0644 "$tmp/server.crt" /etc/file-transfer/server.crt
  sudo systemctl restart file-transfer.service
)
```

**Migrating to a new server** (only for moving an existing database onto a brand-new empty host under the same administrator):

1. On the old server, finish transfers, close enrollment, run assistant option `4` to back up, then stop the old service (`sudo systemctl stop file-transfer.service`) so state does not diverge. Keep the old host around until verification completes.
2. Perform a fresh install on the new host via Sections 2 and 3. After verification passes, **do not initialize a root key or enroll any devices yet**. The new host keeps its own architecture binaries and freshly generated TLS certificate.
3. Copy the backup archive to a root-only directory on the new host over an encrypted channel and verify its checksum with `sudo sha256sum <archive-path>`. Once verified, substitute the real path below and run it on the new host (it stops the new service, moves the empty database/data directories aside as `.fresh`, and restores your backup):

```bash
(
  set -e
  backup='/var/backups/ft/REPLACE_WITH_ACTUAL_BACKUP.tar.gz'
  sudo tar -tzf "$backup" | grep -Fx 'var/lib/file-transfer/state.db'
  sudo test ! -e /var/lib/file-transfer.fresh
  sudo test ! -e /srv/file-transfer/data.fresh
  sudo systemctl stop file-transfer.service
  sudo mv /var/lib/file-transfer /var/lib/file-transfer.fresh
  sudo mv /srv/file-transfer/data /srv/file-transfer/data.fresh
  sudo tar -xzf "$backup" -C / var/lib/file-transfer srv/file-transfer/data
  sudo test -s /var/lib/file-transfer/state.db
  sudo chown -R file-transfer:file-transfer /var/lib/file-transfer /srv/file-transfer/data
  sudo chmod 2770 /var/lib/file-transfer
  sudo find /var/lib/file-transfer -maxdepth 1 -type f -name 'state.db*' -exec chmod 0660 {} +
  sudo systemctl start file-transfer.service
)
```

Verify the new host with assistant option `2`. Update the SSH address in your original `FT Authority`, click **Refresh** to confirm your existing devices appear (**do not initialize or reset the root key**), then update the server URL and new SPKI fingerprint on each client and run Section 5.3.

### 7.3 What If You Lose the Root Key?

First check whether you signed into a different Windows user profile, can still access the original PC/account, or still have the original `settings.json`. The server holds only the root public key and cannot reconstruct the private key. As long as the existing database and certificate remain valid, already-authorized devices continue working normally.

If the old root key is permanently gone and you accept revoking all existing devices to issue new ones: back up first, finish transfers, verify SSH admin access with option `2`, then open **Connection & Root Key** in `FT Authority`, verify the target, and run **Full Reset (SSH)**. Afterward, re-authorize each device per Section 5. **If the current Windows user already holds another active root key for a different server, do not use it to reset another server—a successful reset deletes the previous local root key.**

## License

Source-available — Copyright © 2026 TTT Lab. All rights reserved. Any individual or organization may audit the source code and download/deploy the software for personal or internal use, but resale, commercial hosting, rebranding, and redistribution are strictly prohibited. See [LICENSE](LICENSE) for full terms.
