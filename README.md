<img src="nubis.png" width="96" align="right"/>

**English** | [한국어](README.ko.md) · 🌐 [Website](https://www.nubis.site/en/) · 📖 [User Guide](docs/guide.md) · ⬇️ [Download](https://github.com/windevase/nubis/releases/latest) · 🛡️ [VirusTotal scan (in release notes)](https://github.com/windevase/nubis/releases/latest)

# Nubis

### Handy Remote Client for All Engineers

SSH, RDP and SFTP in one window, your cloud servers already in the list, and Claude sitting right next to the terminal — a Windows remote client that keeps everyday server work comfortable, safe and in one place.

<img src="docs/media/ai-terminal.gif" alt="Ask Claude to connect and run commands on the SSH terminal; approve, and it summarizes the result" width="100%">

> Name: Latin *nubis* = "of the cloud" + Korean *nubida* ("to roam through") — roaming the servers of many clouds.

## Why Nubis

I built Nubis for myself, adding the features I needed one at a time, so that I could work with my servers **comfortably and safely**.

Day to day I was switching between an SSH client, the Remote Desktop app, an SFTP tool, four cloud consoles to look up server IPs, and a separate AI chat I kept pasting error messages into. And it always bothered me that server accounts sat in plain-text config files, and that I could not really see what an AI was about to run on a production server.

So I brought the convenient parts into one place and made sure the risky parts always go through me. Accounts and server lists are stored encrypted, every change Claude makes to a server goes through an approval prompt and an audit log, and a changed host key always triggers a warning. Today it is the tool I use every day.

If your work looks like that too — a mix of Linux and Windows servers, spread across a few clouds — Nubis may save you the same trouble and the same worries.

## What it does

**🖥️ One window for every connection**
SSH terminals, RDP desktops and local PowerShell open side by side as tabs. Type `user@host` in the search box and you are connected — or press `Ctrl+K` and type part of a name, an IP, an open tab or an action, pick with the arrow keys and hit Enter. Favorites and recent hosts sit at the top, and each card, tab and palette entry shows the server's OS logo (Ubuntu, Debian, Red Hat, CentOS, Rocky, Alma, Fedora, Amazon Linux, SUSE, Arch, Alpine, Windows) — taken from the cloud image or import, or read from `/etc/os-release` the first time you connect. Tabs can be reordered, renamed, reconnected and closed in bulk, and `Ctrl+Shift+R` reopens the one you just closed. Want two at once — logs from two servers, or two shells on one? Right-click a tab → **View side by side on the right** and pick another tab; drag the divider to resize, and click either side to type there. Copy and paste the way you're used to — Windows Terminal style `Ctrl+C`/`Ctrl+V`, or PuTTY / mRemoteNG style (select to copy, right-click to paste). `Ctrl`+click an `http(s)` address on the screen to open it in your default browser — even a long one wrapped over several lines, like the login URL `aws sso login` prints — and `Ctrl+Shift`+click copies it; hovering shows the domain and how to use it in a tooltip. OSC 8 hyperlinks sent by the server open with `Ctrl`+click too, but since the visible text can differ from the real address, those ask for confirmation first. In an SSH tab, `Ctrl`+click an absolute path on the screen (`/var/log/nginx/error.log`, or `/src/app.c:42` from a compiler error) and the SFTP panel jumps to that folder and selects the file (a folder is simply opened). It behaves like OpenSSH where it matters — ssh-agent and `~/.ssh` default keys, `known_hosts`, OTP / push MFA prompts (with remembered answers), jump hosts (ProxyJump) — and RDP follows your mstsc defaults (an RD Gateway is set per host, not taken from `Default.rdp`). Entra ID (Azure AD) joined PCs work too: sign in as `AzureAD\user@domain` and turn NLA off for that host. Save port forwards (`ssh -L`) on an SSH host and the database or admin page behind it opens on `127.0.0.1` of your PC whenever the tab connects — over the tab's own SSH connection, so no second sign-in or OTP — and closes with the tab; the ⇄ button on the tab shows what is open, copies the address, opens web ports in the browser and adds a temporary forward for that tab. The chart button beside it turns on a live server monitor for that tab — CPU, memory and network in/out with short sparklines above the terminal, read every 2 seconds over the same connection while the tab is visible (OpenSSH and Dropbear servers only; nothing is recorded). After 3 failed reads in a row it stops and shows a Retry button.

<img src="docs/media/palette-connect.gif" alt="Ctrl+K to find a host, connect over SSH, SFTP panel opens on the same connection" width="100%">

**☁️ Your cloud servers, already in the list**
Import servers from AWS, Tencent Cloud, Google Cloud, Azure and Oracle Cloud (OCI), profile by profile, using the credential profiles already saved on your PC (AWS profiles · Tencent credentials · GCP ADC · Azure CLI · OCI `~/.oci/config` profiles, signed in through the browser with `oci session authenticate` or with an API key). They stay in sync (on demand, at startup or every few minutes) — names and IPs update, your own changes stay. Right-click a group to switch all of its servers to public or private IPs (command execution, SFTP and connection tests try the public IP first when a host has it on, otherwise private then public), or to assign one Vault account to every server in it — or `Ctrl`/`Shift`+click any cards and bulk-edit their account, username, port, group, IP choice, favorite or tags at once. Give any host your own `key=value` tags (say `purpose=web` or `env=prod`): they show on the card, are searchable, and cloud sync never touches them.

<img src="docs/media/cloud.gif" alt="Cloud servers grouped by profile in the host list, and the Cloud page with AWS, Tencent, GCP, Azure and OCI" width="100%">

**⎈ Kubernetes clusters, each with its own credentials**
The Kubernetes page keeps every cluster's kubeconfig separately — cut down to that one cluster and encrypted with DPAPI, so one cluster's token never mixes with another's. Import contexts from `~/.kube/config` (or every file in `KUBECONFIG`, merged the way kubectl does), a file or pasted YAML (the original file is not changed; entries whose credential files point to a UNC path, the app data folder, `~/.ssh` or cloud credentials are not imported, `tokenFile` is read only from the kubeconfig's folder, `~/.kube` and `~/.minikube`, other referenced files (client key, certificates) are refused if they sit in a sensitive location and otherwise shown with the target server for your confirmation (refused too if there are more references than the confirmation window can show), an `exec` plugin whose environment value is a UNC or device path is refused, YAML that redefines the same anchor name is rejected, and an `exec` auth command is shown for your confirmation first), or pick which of your cloud profiles to search for EKS, GKE, AKS, OKE and TKE clusters (every region is checked automatically, no region to set); the picked profiles then update their clusters with every sync. Opening a cluster shows pods, deployments, services and nodes on the left (namespace filter, search, 5-second auto refresh) and a PowerShell on the right where `kubectl`, `k9s` and `helm` point at that cluster. Double-click a pod for a shell; right-click it for logs, previous-container logs, describe, YAML or delete, and restart a deployment with `rollout restart`. Right-click a pod, deployment or service to **port forward** it: pick one of its ports, and the local port is suggested (same number, or a free one); the forward listens on 127.0.0.1 only and is listed above the terminal (`127.0.0.1:8080 → svc/web:80`) with copy, open-in-browser, stop and restart, and it stops when the tab closes. The decrypted kubeconfig exists only as a temporary file readable by your Windows account while a tab or `kubectl` is running. Needs `kubectl` on your PC (plus the cloud's CLI or auth plugin for cloud clusters).

**🏢 On-prem servers in one go**
`IMPORT` reads the server lists you already have — paste rows from Excel or CSV (Korean or English headers are recognized), `~/.ssh/config` (with `Include` and `ProxyJump`; UNC and device-path includes are skipped), mRemoteNG `confCons.xml` (folders become groups), Ansible inventories (INI or YAML), Active Directory, including Microsoft Entra Domain Services (LDAPS, your current Windows sign-in or an account you enter), and Remote Desktop `.rdp` files — pick several or drag them onto the host list; address, port, username (`AzureAD\user@domain` too), RD Gateway and NLA settings carry over. If any file uses an RD Gateway or has NLA off, you are asked once before they are added, and the entered account is not saved for RDP connections with NLA off. Preview everything, pick what to add, choose a Vault account for SSH and for RDP, and existing hosts are detected so nothing is added twice. Passwords are never imported.

<img src="docs/media/import.gif" alt="Paste a table from Excel, preview it and add the servers" width="100%">

**✦ Claude, right next to the terminal**
The built-in Claude panel sees the tab you are looking at. Ask "what is this error?", "check disk usage on the Production group" or "add this server and link the ops account". Anything that changes a server waits for your approval and is written to an audit log, and Claude cannot read your saved passwords or keys. Claude can also do what you do by hand: hosts, groups, tabs, SFTP files, cloud profiles, Vault accounts, port forwards, Kubernetes clusters and settings. Anything that touches a server, an account or your data still waits for your approval (view-only tweaks like favorites are just logged), and passwords stay with you. On servers that ask for OTP or push approval, Claude runs commands over the tab you already signed in to — no second prompt. On an RDP tab Claude can work the remote desktop itself — it reads the screen, then clicks and types (say, open PowerShell and check a service) — handy when only 3389 is open; you approve once per connection for 10 minutes, typed text every time, can stop it from the tab menu at any moment, and your mouse cursor doesn't move (while Claude is typing, focus visits the RDP control and your own key presses are held back). Ask "bring in all our servers" and Claude looks at what this PC has (cloud CLI profiles, `~/.ssh/config`, mRemoteNG, the domain), adds cloud profiles, starts a cloud sign-in when one is needed, and imports on-prem lists — showing a preview first and asking once before anything is added.

<img src="docs/media/ai-hosts.gif" alt="Ask Claude to add a host and mark another as a favorite" width="49%"> <img src="docs/media/ai-settings.gif" alt="Ask Claude to make the terminal font bigger" width="49%">

**📁 SFTP that follows you**
The file panel opens with every SSH session on the same connection (no second sign-in, even with OTP) and follows the terminal's current folder — and its user too: `sudo su -` in the terminal and the panel browses as root. If you `ssh` onward to another server from that terminal, the panel stays on the original server and says so. Drag files in and out of Explorer. Open a file in VS Code, and every save goes straight back to the server. Overwriting an existing file uploads to a temporary file first and then swaps it in, keeping the original permissions (including setuid/setgid/sticky) and owner (if the owner can't be matched, the original is overwritten directly). SELinux labels, ACLs and extended attributes can't be read or set over SFTP — check them with `ls -Z` / `getfacl` after editing files that depend on them.

**🔑 Accounts in one Vault**
Save shared usernames, passwords and SSH keys once. Set a default account for SSH and for RDP and every host without its own account uses it, assign one to a whole group with a right-click, or pick one per host. Change a password in one place and every host uses it.

**🔒 Safe by default**
All data is encrypted with Windows DPAPI on your PC, so it will not open on another PC or under another Windows account. No telemetry. An optional sign-in screen (GitHub · Google · Microsoft) keeps each account's data separate.

**🪶 Light and native**
A Windows 11 Fluent look with Mica (a plain dark window on Windows 10), short toast notifications for results, and keyboard use throughout — the host list, the command palette and the dialogs, with visible focus and screen-reader names. Kept light on purpose: nothing animates while you're idle, and closing a tab releases everything it held.

**🌐 Korean and English**
Choose the language on first launch and switch it any time in Settings. Claude answers in the same language.

## How Claude is kept in check

Putting an AI next to production servers only works if you can see and stop what it does. This is how the Claude panel is wired:

```mermaid
flowchart LR
    You([You]) -- "asks" --> Claude["Claude Code panel<br/>(your own install)"]
    Claude -- "MCP tool call<br/>127.0.0.1 + token" --> Nubis["Nubis"]
    Nubis -- "approval prompt" --> You
    Nubis -- "only after you approve" --> Servers[("Your servers")]
    Nubis -- "every request" --> Audit["Audit log"]
    Secrets[("Passwords · keys<br/>DPAPI-encrypted")] -- "used to sign in" --> Nubis
    Claude -. "never sees them" .- Secrets
```

- **Claude never gets your passwords or keys.** Nubis signs in to servers itself; tool results and logs never contain a password.
- **Anything that touches a server, an account or your data waits for your approval** and is written to `claude_audit.log`. The only exception is read-only commands, and only if you turn on auto-approval for them in Settings (they are still logged). A command is auto-approved only if it changes nothing on the server, ends on its own (`tail -f`, `top`, `watch` and `kubectl -w` keep running, so they ask), sends no arbitrary traffic outward, and prints no secrets (`/etc/shadow`, SSH private keys, cloud or kube credential files, `.env`, environment variables such as `printenv` or `Env:`, shell history, `systemctl cat` or `systemctl show` without a property or with one that is not a common status property, `pip freeze`, `docker inspect` / `history`, `crontab -l`). **Commands that read file contents are auto-approved only for log locations (`/var/log`, `*.log` files, Windows log folders) and fixed system-information files under `/proc`, `/sys` and `/etc`**; any other file opens the approval window, as do registry queries, WMI classes outside the allowlist, and any command containing characters other than printable ASCII. In cmd, an unquoted `;`, `,` or `=` also asks. For PowerShell only a limited form of lookup cmdlets plus pipeline helpers is auto-approved, and `ping` / `traceroute` only with a count and size limit. So that values Claude has read can't leave inside a command's arguments, commands that resolve names (`ping`, `dig`, `nslookup`, `Resolve-DnsName` and so on) are auto-approved only when the target is an IPv4 address, `localhost`, `::1` or the address of a host saved in Nubis (any other IPv6 address asks), and commands longer than 200 characters, with a lot of argument text (over 100 letters and digits, 140 in PowerShell) or containing a long word that looks encoded (base64, hex or access-key shaped) ask for approval. This limits how much can leave; it does not block it completely.
- **Windows commands run over WinRM.** If HTTPS (5986) fails, Nubis falls back to HTTP (5985) only for private addresses; public addresses use HTTPS (5986) only, so configure a WinRM HTTPS listener or connect via a private address (VPN, etc.).
- **`kubectl` follows the same rules.** Claude's `run_kubectl` asks for approval and is logged; read-only auto-approval covers only commands such as `get`, `describe` and `logs` and `top` (not `-w`, `get -o yaml/json` or `describe pod`), never reading Secrets. The cluster and credentials are fixed to the ones saved in Nubis, so options like `--kubeconfig`, `--server` or `--token` are refused, and so are `kubectl config view`, options that read or write local files, and kubectl plugins.
- **A safety net, not a sandbox.** The panel runs under your Windows account, so Nubis also passes Claude Code deny rules that block reading the account files, DPAPI decryption and editing its own settings. They catch mistakes and prompt injection; the real protection is the encryption and the approval prompt.
- **A changed host key always triggers a warning**, for you and for Claude.

## Get started

1. [Download](https://github.com/windevase/nubis/releases/latest) `Nubis-<version>-portable-win-x64.zip`, extract it and run `Nubis.exe` in the `Nubis` folder — keep the folder together (the app's DLLs sit next to the exe). No installer and no .NET install needed: Windows 10 / 11, 64-bit, with the Microsoft Edge WebView2 Runtime that Windows normally already has.
2. Pick a language, then follow the **Get started** cards: add a server, import a cloud, or ask Claude to walk you through it.
3. For the Claude panel, install the [Claude Code CLI](https://docs.claude.com/claude-code): `npm install -g @anthropic-ai/claude-code`.

Everything else — every feature, every setting and how it behaves — is in the **[User Guide](docs/guide.md)**.

## Built with

WPF on .NET 10 · [SSH.NET](https://github.com/sshnet/SSH.NET) (a small patched build, see `third_party/SSH.NET`) · [xterm.js](https://xtermjs.org/) on WebView2 · the Windows built-in Remote Desktop engine (`mstscax`) · AWS SDK for .NET, Azure.Identity and Google.Apis.Auth for cloud sign-in · the `kubectl` installed on your PC for Kubernetes · YamlDotNet and System.DirectoryServices.Protocols for Ansible and Active Directory import · [Claude Code](https://docs.claude.com/claude-code) through a built-in MCP server.

```powershell
.\build.ps1            # Debug build, then run
.\build.ps1 test       # automated tests
.\build.ps1 publish    # publish\ (Nubis.exe + DLLs, self-contained) + dist\ portable zip
```

## Verifying downloads

Release builds are not code-signed for now (free signing programs are for established projects, and a paid certificate is not worth it yet), so Windows may show a SmartScreen warning the first time you run it. Instead, check the zip you downloaded. Its SHA256 must match the line in `SHA256SUMS.txt` on the [release page](https://github.com/windevase/nubis/releases/latest) — this catches a corrupted or truncated download, but `SHA256SUMS.txt` sits in the same release as the zip, so it does not prove who built the file. To check that, verify the build provenance attestation (GitHub CLI) — it proves the file was built by this repository's GitHub Actions workflow:

```powershell
Get-FileHash .\Nubis-<version>-portable-win-x64.zip -Algorithm SHA256
gh attestation verify .\Nubis-<version>-portable-win-x64.zip -R windevase/nubis
```

If `gh attestation verify` finds no attestation for a release, treat the file as unverified — the attestation step is best-effort in the release workflow, so a release can occasionally lack one.

- Release binaries are built only by [GitHub Actions](.github/workflows/build.yml) from this repository's source (a `v*` tag builds, tests and publishes the release). Locally built files are never published.
- Each release's notes link VirusTotal scans of both `Nubis.exe` and the portable `.zip`.
- Committers and reviewers: [windevase](https://github.com/windevase)

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it, apart from the anonymous new-version check described below, which can be turned off.

Nubis connects only to the places you configure: the servers you connect to, the Kubernetes clusters you add (through the `kubectl` on your PC), the cloud APIs of the profiles you add (using the credential profiles saved on your PC), the OAuth provider you set for the sign-in screen, and — if you open the Claude panel — the Claude Code CLI installed on your PC, which talks to Anthropic under your own account. Once a day Nubis also asks the GitHub API (`api.github.com`) for the latest release number to tell you about a new version — an anonymous request that sends no user information (GitHub sees only your IP address, as with any web request); turn it off in Settings → **New version notice**. There is no telemetry or analytics. All data stays in `%APPDATA%\Nubis`. The files that hold servers, accounts and keys are encrypted with Windows DPAPI; `settings.json` and the logs (`claude_audit.log`, which contains the full text of the commands Claude ran, and `error.log`) are plain text.

## License

[MIT License](LICENSE) — free to use, modify and distribute for personal or commercial purposes (keep the copyright notice and license text).

Open-source components and theme sources are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Accessibility status and known gaps: [ACCESSIBILITY.md](ACCESSIBILITY.md).
