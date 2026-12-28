<img src="../nubis.png" width="72" align="right"/>

**English** | [한국어](guide.ko.md)

# Nubis User Guide

Nubis is a Windows remote-access client. It gathers your cloud and on-premises servers by profile, connects to them over SSH, RDP and SFTP, and lets the built-in Claude panel check servers and change settings when you ask in plain words. This guide covers everything from installation to how each feature and setting behaves.

## Contents

1. [Getting started](#1-getting-started)
2. [Window layout](#2-window-layout)
3. [Managing hosts](#3-managing-hosts)
4. [SSH terminal](#4-ssh-terminal)
5. [SFTP file transfer](#5-sftp-file-transfer)
6. [RDP remote desktop](#6-rdp-remote-desktop)
7. [Vault — shared accounts](#7-vault--shared-accounts)
8. [Importing cloud servers](#8-importing-cloud-servers)
9. [Importing on-premises servers](#9-importing-on-premises-servers)
10. [Claude panel](#10-claude-panel)
11. [Sign-in screen and per-account profiles](#11-sign-in-screen-and-per-account-profiles)
12. [Settings reference](#12-settings-reference)
13. [Data files and security](#13-data-files-and-security)
14. [Keyboard shortcuts](#14-keyboard-shortcuts)
15. [Troubleshooting](#15-troubleshooting)
16. [Kubernetes](#16-kubernetes)

---

## 1. Getting started

### 1.1 Requirements

| Item | Details |
|---|---|
| OS | Windows 10 / 11 (64-bit) |
| Runtime | None needed — the release folder includes .NET |
| WebView2 | Included with Windows 10/11 (used for the terminal) |
| Claude panel (optional) | [Claude Code CLI](https://docs.claude.com/claude-code) — `npm install -g @anthropic-ai/claude-code` |
| Cloud import (optional) | A credential profile for each cloud you use — the ones created by the `aws`, `tccli`, `gcloud`, `az` and `oci` CLIs |
| Kubernetes (optional) | `kubectl` (`winget install Kubernetes.kubectl`), plus the cloud's CLI or auth plugin for cloud clusters ([16.1](#161-requirements)) |

### 1.2 Installation

1. Extract the release zip (`Nubis-<version>-portable-win-x64.zip`) to any folder.
2. Run `Nubis.exe` from that folder. Keep all the files in the folder together (DLLs and `wwwroot\`); the exe does not run on its own.
3. To build from source, run `.\build.ps1 publish` in the repository. This creates the `publish\` folder.

Nubis is a portable app with no installer. Your data is stored in `%APPDATA%\Nubis`, not in the app folder, so to update you replace the whole app folder with the new one (delete the old folder first rather than extracting over it).

Only one Nubis runs at a time. Starting it again while it is open (including with arguments such as `--connect`) hands over to the open window, so two copies never overwrite each other's data. Each save keeps the previous copy (`.bak`), which is restored automatically if a data file gets corrupted (`settings.json` excluded).

> **Note** Data files are encrypted. After you run a current version once, do not go back to a 0.1.x version. Older versions cannot read the encrypted files and start with an empty list.

### 1.3 First run

1. **Choose a language** — Korean (default) or English. You are asked only once. To change it later, see [Settings → Language](#121-language).
2. **Sign-in screen** — appears only if you have set it up ([chapter 11](#11-sign-in-screen-and-per-account-profiles)).
3. **Getting-started guide** — opens once, automatically, after the main window appears (not when you start with `--connect`, or when you already have hosts or cloud profiles). Each card has two buttons:
   - The left button (for example **New host** or **Open Cloud**) takes you straight to that feature's screen.
   - **Ask Claude** opens the Claude panel on the right and starts a conversation with a guide question. Claude checks your current setup and walks you through it step by step, opening the screens you need.

   You can open the guide again at any time with **Show the getting-started guide** in Settings.

Not sure where to start? If you use a cloud provider, begin with [importing cloud servers](#8-importing-cloud-servers). If your servers are listed in Excel, `~/.ssh/config`, mRemoteNG, Ansible, Active Directory or `.rdp` files, [import them](#9-importing-on-premises-servers). Otherwise, [add a host yourself](#31-adding-a-host).

---

## 2. Window layout

| Area | Description |
|---|---|
| Title-bar tabs | The **Hosts** home tab and your open session tabs. When there are too many tabs, scroll them with the mouse wheel or use the ▾ button (**Show all tabs**). On the right: **+** (local PowerShell), **Claude** (Claude panel) and the window buttons |
| Sidebar | **Hosts** · **Cloud** · **Kubernetes** · **Vault** · **Known Hosts** · **Settings** |
| Hosts page | Search / quick-connect box with **CONNECT**, **NEW HOST**, **IMPORT**, and host cards grouped by name |
| Editor panel | Opens on the right when you add or edit a host |
| Claude panel | Vertical panel on the right. Drag its edge to resize it |

- **Windows 11** — the title bar, sidebar and background use the Mica material, and the window buttons are the native Windows ones (Snap Layouts work). On older Windows the backgrounds are solid.
- **Toasts** — short results, such as bulk host changes, a copied public key, or SFTP warnings and errors, appear briefly at the bottom right. Click one to close it; hover to keep it open.
- **Command palette** — `Ctrl+K` searches hosts, open tabs and actions in one box ([14](#14-keyboard-shortcuts)).
- **Closed-tab history** — `Ctrl+Shift+R` (or right-click a tab → **Reopen closed tab**) reopens the last closed tab. Up to 10 tabs are remembered, newest first. Only saved hosts, local PowerShell and Kubernetes cluster tabs are remembered (quick-connect tabs and pod shell / log tabs are not), and the history is not kept after Nubis closes.
- **Side by side** — right-click a tab → **View side by side on the right** and pick another open tab: the two show next to each other (that tab on the left, the picked one on the right) — two servers' logs, two shells on one server, SSH next to RDP or a Kubernetes tab. Both stay ordinary tabs in the tab strip; choosing either one shows the pair again, and choosing any other tab shows that tab alone. Drag the divider to resize. The side you click gets the keyboard, its header is underlined, and its tab is the current tab for shortcuts (`Ctrl+Shift+W` closes that side) and for the Claude panel, which is also told which tab is visible on the other side. The right pane's header has **Swap sides** (⇄) and **Stop side-by-side view** (✕), also in the tab right-click menu. Closing one of the two tabs lets the other fill the window. Only one pair at a time — pairing a new tab replaces it.

---

## 3. Managing hosts

### 3.1 Adding a host

Click **NEW HOST** (`Ctrl+N`) to open the editor panel.

| Field | Description |
|---|---|
| Protocol | SSH or RDP. Changing it resets the port to the default for that protocol |
| Address · Port | IP address or host name. The default port comes from [Settings → Default ports](#1210-default-ports) |
| Public IP (optional) | An Elastic IP or similar. Turn on "Connect via public IP" to use this address |
| Name | The name shown on the card (the address if left blank) |
| Group | The name cards are grouped under (for example, Production). Use the ▾ button next to it to pick an existing group so typos don't split groups (names that differ only in case are shown as one group) |
| Tags | Free-form `key=value` pairs (for example, `env=prod, role=web`). Cloud sync never overwrites them; tag values appear on cards and full `key=value` pairs appear in tooltips and search |
| Sign-in account | Pick a [Vault](#7-vault--shared-accounts) account to sign in with its username, password and key. If you don't pick one, the [default account](#73-default-accounts-and-group-assignment) is used (the editor shows which one) |
| Username · Password | Entered directly. **When you pick a Vault account these fields are hidden and the Vault account takes priority** (the username field shows only if the Vault account has none). Hidden values are not deleted — clear the Vault account and they reappear and are used again |
| Private key file (SSH) | OpenSSH, PuTTY (.ppk) or PEM key file. The key passphrase is taken from the password field. Without a key, Nubis tries keys in **ssh-agent** (the Windows OpenSSH agent, `SSH_AUTH_SOCK`) and then `id_ed25519` · `id_ecdsa` · `id_rsa` in `~/.ssh`, like OpenSSH (key files with a passphrase are skipped) |
| Jump host (SSH) | The SSH host to go through when this server can't be reached directly (ssh's ProxyJump). The jump host's own account, Vault and OTP settings are used. One hop only. Pick it from a searchable list |
| Port forwarding (SSH) | Local forwards (`ssh -L local:target:targetPort`) opened automatically on `127.0.0.1` while the tab is connected ([4.1](#41-port-forwarding-tunnels)) |
| RD Gateway (RDP) | Only for servers reached through an RD Gateway. Leave blank to connect directly without an RD Gateway (`Default.rdp` gateway is not used). The same account signs in to the gateway |
| Don't use NLA (RDP) | Disables CredSSP/NLA (`enablecredsspsupport:i:0`) for Entra ID (Azure AD) joined PCs when connecting from a PC outside that tenant. Connects directly to the remote sign-in screen without pre-authentication, so turn it on only when needed |

Click **Save** (`Ctrl+S`) or **Save and connect**. Passwords are encrypted with Windows DPAPI before they are stored. If the address or port is invalid, the reason appears at the bottom of the editor. If you close the editor with unsaved changes (`Esc`, clicking outside, or X), Nubis asks before discarding them. **Duplicate** on the card menu adds the copy only when you click Save.

To add many servers at once, use **IMPORT** ([chapter 9](#9-importing-on-premises-servers)) or [cloud import](#8-importing-cloud-servers).

### 3.2 Connecting and quick connect

- **Double-click a card** to connect. Right-click for: Connect · Connect via public/private IP · Favorite · Edit · Duplicate · Delete.
- **Favorites and Recent** — favorite hosts and hosts you connected to in the last 30 days also appear in groups at the top of the list (Recent can be turned off in Settings).
- **OS logo** — cards, tabs and the command palette show the server's OS logo instead of the SSH/RDP icon when Nubis knows it: Ubuntu, Debian, Red Hat, CentOS, Rocky Linux, AlmaLinux, Fedora, Amazon Linux, SUSE, openSUSE, Arch, Alpine, other Linux (Tux) and Windows. It comes from the cloud image or imported OS (for example Active Directory), the SSH banner (Windows), and — when an SSH tab connects — `/etc/os-release` read once over the tab's own connection (an SFTP read of that file only; no command is run and nothing is changed). Servers whose SFTP is blocked, or that are not Linux (FreeBSD, network devices), keep the protocol icon. The result is saved, so the logo shows before you connect next time; changing the host's address clears it. The OS also appears in the card tooltip, and the search box finds hosts by distribution (`ubuntu`, `rocky` …).
- **Search** — `Ctrl+F` jumps to the search box on the Hosts page (not while a terminal has focus — there `Ctrl+F` goes to the shell). It matches name, private/public IP, user, group, instance ID, region, OS, role and profile name; several words separated by spaces must all match. `vault:name` shows hosts that sign in with that Vault account.
- **Keyboard selection** — in the search box, move the outline with `↑` `↓` (one row) or `Tab` (one card), press `Enter` to connect, `F2` to edit, and `Esc` to clear the search.
- **Command palette** — `Ctrl+K` (`Ctrl+Shift+K` in a terminal) finds hosts, open tabs and actions from anywhere ([14](#14-keyboard-shortcuts)).
- **Quick connect** — type `user@host[:port]` (SSH) or `rdp host[:port]` in the search box and press Enter or **CONNECT**. IPv6 works too — with a port, put the address in brackets: `[2001:db8::10]:2222`. The host is not saved to the list. If the text matches a host's name or address (private or public IP) exactly, or doesn't look like an address, Nubis connects to that host (or the outlined one) instead.
- **Command line** — `Nubis.exe --connect "host name"` connects at startup (you can repeat the option). `--claude` starts with the Claude panel open.
- If a host has no account, Nubis asks when you connect. If you tick "Save", only an account that signs in successfully is saved.

### 3.3 Private and public IPs

A host can have both a private IP (the default address) and a public IP. Nubis connects to the private IP by default. To switch, use "Connect via public IP" in the host editor, right-click the card (this time only), or right-click the group (the whole group, see [3.4](#34-group-right-click--bulk-actions)). The SSH terminal and Claude's multi-server commands retry once on the public IP **when the private IP can't be reached**; an authentication failure is never retried.

### 3.4 Group right-click — bulk actions

Right-click a group name in the host list to apply a change to the whole group, so hundreds of synced cloud servers don't need editing one by one.

| Menu | Behavior |
|---|---|
| Connect all | Connects to every running host in the group (asks first for 9 or more) |
| Select all hosts | Selects every host in the group for [bulk editing](#35-selecting-several-hosts-and-bulk-editing) |
| Set Vault account for SSH / RDP hosts | Assigns the chosen account to all SSH (or RDP) hosts in the group. For hosts with their own credentials, you choose to clear or keep them. **For a cloud group it becomes the profile's default account**, so servers added by later syncs use it too |
| Clear Vault account | Removes the group assignment so the hosts follow the defaults |
| Connect via public / private IP for all | All hosts that have a public IP. For a cloud group the profile default changes too, so new servers follow it |
| Rename group | Groups you created yourself |
| Sync · CLI login (this profile) · Profile settings | Cloud groups. Login runs for that profile (useful with several SSO portals) |
| Expand / collapse all groups | Collapsed state is remembered across restarts |

### 3.5 Selecting several hosts and bulk editing

Pick exactly the hosts you want, regardless of group, and change them in one go.

- **Selecting** — `Ctrl+click` a card to add or remove it, `Shift+click` for a range, `Ctrl+A` (after clicking an empty spot) for every visible host, or right-click a group → Select all hosts. The selection survives changing the search text, so you can collect hosts over several searches. A plain click or `Esc` clears it.
- **Selection bar** — while hosts are selected, a `N selected` bar appears above the list: Bulk edit · Connect · Delete · More (Vault account, public/private IP, favorites). Right-clicking a selected card opens the same menu. `Delete` deletes (after confirming).
- **Bulk edit window** — only checked items change; everything else stays as it is on each host. Values shared by all selected hosts are filled in for you.

| Item | Behavior |
|---|---|
| Vault account | Assign an account, or clear it (use the default account) |
| Clear entered credentials | Removes usernames, passwords and key files entered on the hosts so the Vault account is used |
| Username · Port | Overwritten as entered (on hosts with a chosen Vault account, the username is used only if that account has none). You are warned when SSH and RDP are mixed |
| Group | Manually added hosts only (cloud hosts are grouped by profile). ▾ picks an existing group |
| Connect via | Private / public IP — hosts that have a public IP only |
| Favorite | Add / remove |
| Tags | One `key=value` per line. Only the keys you write change and other tags stay as they are on each host; an empty value (`key=`) removes that tag |

Accounts, ports and IP choice are not applied to local PowerShell entries. An account assigned to cloud hosts here applies to those hosts only; to set it for the whole profile (including servers synced later), use the group right-click.

---

## 4. SSH terminal

Copy and paste work in one of two styles, set under [Settings → Terminal](#126-terminal). Both switches can be on at the same time.

| Style (setting) | Copy | Paste |
|---|---|---|
| Windows Terminal style — **Ctrl+C to copy · Ctrl+V to paste** (on by default) | Select, then `Ctrl+C` (with nothing selected, `Ctrl+C` interrupts the running command as usual) | `Ctrl+V`. Inside full-screen programs such as vim or htop, `Ctrl+V` goes to the program (vim block selection and so on) — paste with `Ctrl+Shift+V` |
| PuTTY / mRemoteNG style — **Copy on select · right-click pastes** (off by default) | Releasing the mouse after a drag, double-click (word) or triple-click (line) copies at once | Right-click always pastes |
| Always available | `Ctrl+Shift+C`. With copy-on-select off, right-click copies when text is selected | `Ctrl+Shift+V`, `Shift+Insert`. With copy-on-select off, right-click pastes when nothing is selected |

Multi-line text asks first with a preview (not when the server has bracketed paste on). Turn both switches off to send `Ctrl+C` / `Ctrl+V` straight to the shell.

| Action | How |
|---|---|
| Find in output | `Ctrl+Shift+F` (a selected single line is filled in) → type, then `Enter` (next) · `Shift+Enter` (previous) · `Esc` |
| Font size (this tab only) | `Ctrl+wheel`, `Ctrl+=` / `Ctrl+-`, `Ctrl+0` to reset |
| Reconnect | Press Enter in a disconnected tab, or right-click the tab → Reconnect / Reconnect all disconnected tabs. Automatic reconnect (2·4·8·16·32 s, 5 tries) can be turned on in Settings — it does not reconnect after a clean `exit` or a rejected host key |
| Reopen closed tab | `Ctrl+Shift+R` reopens the most recently closed SSH, RDP, local PowerShell, or Kubernetes cluster tab |
| Open link / jump SFTP | `Ctrl+click` an `http(s)` URL to open it in the browser (`Ctrl+Shift+click` copies the URL). Links from OSC 8 escape sequences, URLs with userinfo (`user@host`), IDN/punycode hosts, or loopback addresses ask for confirmation first. `Ctrl+click` a remote path jumps the SFTP panel to that location |
| Switch tabs | `Ctrl+Tab` / `Ctrl+Shift+Tab` (past either end you land on Hosts), `Ctrl+1~8` (that tab), `Ctrl+9` (last) — works even when the terminal has focus |

- **Host keys** — the key of a server you connect to for the first time is saved and trusted (you can turn on a confirmation prompt in Settings). **If the key differs from the saved one, Nubis always warns you.** Nubis also reads OpenSSH's `~/.ssh/known_hosts` (read-only): servers you already trust in `ssh` are not asked about, and a key that differs from the one `ssh` knows is warned about like a changed key (`@revoked` keys are rejected). When a server has several keys, Nubis asks for the key type it already knows first, as `ssh` does. If you reinstalled the server and its key changed, delete the old key in [Known Hosts](#132-known-hosts) and connect again.
- **Theme · font · syntax highlighting** — set these in [Settings → Terminal theme and font](#125-terminal-theme-and-font) and [Syntax highlighting](#127-syntax-highlighting-and-performance). Changes apply to open terminals right away.
- **OTP · additional authentication** — when the server asks for more than a password, such as an OTP (verification code), Nubis shows an input window with the server's own wording. The saved password is sent only to a password question, and only once per connection — if the server asks again, Nubis shows the input window instead of resending the same password (avoids account lockout). Servers that require a key plus an OTP, and servers that require an expired password to be changed, are also handled during sign-in. The server's pre-login notice (banner) is shown in the terminal.
- **Remember answers** — tick "Remember this answer and don't ask again" in the input window and Nubis answers it automatically for that host next time (for example `Choose [1] Push, or [2] TOTP` → `1`). Only answers to visible questions, and empty answers to hidden ones, are remembered — never OTP codes or passwords. Clear them in the host editor.
- **Which account is used** — the terminal's first line shows which account is being tried (`Vault account 'x'`, saved on this host, or entered), and a rejection says whose password it was. Card tooltips show it too. If you change the Vault or host account after opening a tab, reconnecting uses the new values.
- **Authentication failure hints** — Nubis looks at which methods the server allows (for example, keys only) and tells you the likely cause.
- **Claude on OTP servers** — Claude's `run_command` runs over an SSH tab you have already opened and signed in to, so it does not need the OTP again ([10.6](#106-running-commands-on-several-servers-ssh--winrm)). Without an open tab, and for Claude's SFTP tools, it cannot enter an OTP, so it stops and reports the reason.

### 4.1 Port forwarding (tunnels)

Open a database (3306, 5432) or an admin web page that sits behind a server on a port of this PC — the same as `ssh -L localport:targethost:targetport`.

- **Saved rules** — in the host editor (SSH), fill in local port · target host · target port · name (optional) under **Port forwarding**, click **Add**, then **Save**. The target host is the address **as seen from the SSH server**; left empty it is `localhost` (the server itself). Each rule has its own on/off switch. To change a rule, click its pencil, edit the fields and click **Apply**; it stays in the list unchanged until then, and **✕** cancels (clearing the fields does not). Two enabled rules can't share a local port.
- **Opened and closed for you** — when the SSH tab connects, the enabled rules open; they close when the tab closes or the connection drops, and reopen when it reconnects. They use the tab's SSH connection, so there is no second sign-in (OTP servers included).
- **This PC only** — always opened on `127.0.0.1`. Other PCs can't use the tunnel; other programs on this PC can.
- **If a local port is already in use**, only that rule is marked as failed (also noted in the terminal) and the rest still open.
- **The tab's forwarding window** — the ⇄ button in the toolbar left of the terminal (with a count badge; the tab title shows ⇄ and the count too). It shows each forward's state (open · waiting · off · failed with the reason), copies the local address, opens it in the browser when it looks like a web port, and turns forwards on or off for this tab. The fields below add a forward **for this tab only** (not saved; gone when the tab closes).
- If the server blocks forwarding (`AllowTcpForwarding no`), the listener still opens but connections fail, and the reason appears in the forwarding window.
- Claude can see open forwards with `list_port_forwards` and open a temporary one in a tab with `add_port_forward` (it opens a port on this PC, so it **always asks for approval**).

### 4.2 Server monitor (CPU · memory · network)

The chart button in the toolbar left of the terminal shows a thin bar above the terminal with the server's **CPU %**, **memory used / total** and **network receive ↓ / send ↑ per second**, each with a short sparkline. It is off by default and per tab (not saved).

- **Live only** — values are read every 2 seconds and only the last few points of the sparklines are kept in memory. Nothing is recorded or saved.
- **Uses the tab's connection** — a fixed read-only command (`head` of `/proc/uptime`, `/proc/stat`, `/proc/meminfo`, `/proc/net/dev`) runs on the tab's SSH connection, so there is no second sign-in (OTP servers included). Nothing else is sent to the server.
- **Only while visible** — it reads only while the tab is on screen (the current tab or the other side of a side-by-side view) and pauses when the tab is hidden, the window is minimized or the connection drops; it continues when the tab shows again or reconnects.
- CPU is the average of all cores. Memory excludes cache and buffers (`MemAvailable`). Network is the total of the physical NICs — `lo` and virtual interfaces that would count the same traffic twice (containers `docker*`, `veth*`, `cni*`, `cali*`; bridges `br*`, `vmbr*`; bonds `bond*`; VLANs `eth0.100`; VPNs and tunnels `tun*`, `wg*`, …) are left out. A server with only virtual interfaces shows the total of everything except `lo`. After a reboot or a counter reset the values start again from the next sample.
- **OpenSSH/Dropbear Linux servers only.** On Windows OpenSSH servers and restricted shells (no `/proc`) the bar shows the reason instead of values and the terminal is not affected. After 3 consecutive failures the monitor stops polling and shows a **Retry** button.
- Claude can read the values the monitor is showing with `get_server_stats` — it sends no command, so it only has values while you keep the monitor on in that tab.

---

## 5. SFTP file transfer

When an SSH sign-in succeeds, the SFTP panel attaches on the left automatically. It opens an extra SFTP channel on the terminal's SSH connection, so **you don't authenticate again** (an OTP is entered only once). If that isn't possible, for example because the server limits sessions, it opens a separate connection with the same account. Use the folder button on the toolbar to show or hide it, and drag its edge to resize it.

### 5.1 Browsing

- Type a path and press Enter (`~`, `~/x`, relative paths and `..` work), or double-click a folder. `Esc` in the path box puts back the current folder. Backspace goes up, F5 refreshes, the home button goes to your home folder, and `Ctrl+H` shows or hides hidden files (shown by default).
- **Follow the terminal folder** — when you `cd` in the terminal, the panel moves to the same folder. Nubis reads the folder from the prompt after each command, so the default prompts work without any server setup:
  - `user@host:/path$` (Ubuntu, Debian, SUSE) and Kali's two-line prompt — the path is read from the prompt. If something like a git branch follows the path (`~/repo (main)$`), Nubis uses the folder that really exists on the server; if both `repo` and `repo (main)` exist, it does not follow.
  - `[user@host folder]$` (Amazon Linux, RHEL, CentOS), `[user@host: folder]$` and `user@host:folder$` (`\W` in `PS1`) — only the folder name is shown, so Nubis works out the path from the `cd` you ran and follows only when the name matches. `cd -` and paths with variables are not followed.
  - For any other prompt, have the shell report its folder (OSC 7) by adding this to `~/.bashrc` on the server. When OSC 7 is present it is always used:
  ```bash
  PROMPT_COMMAND='printf "\e]7;file://%s%s\a" "$HOSTNAME" "$PWD"'
  ```
  The **terminal icon** button in the panel moves to the terminal folder on demand.
  - The panel never follows into `/net/…` (autofs) or network paths such as `//server/…` by itself, because just opening such a folder makes the server connect to another machine. Type the path in the path box if you need it. If your home folder is under `/net/name`, folders under that same name are followed.
- **Follow user switches** — when you become another user (usually root) in the terminal with `sudo su -`, `sudo -i` and so on, Nubis sees the user in the prompt and reopens the panel with that user's permissions. A red user badge appears next to the panel title, and `exit` switches back to your own account. The panel switches only after you typed such a command yourself, so a fake prompt in server output alone does not change its permissions. If you switch in a way Nubis does not recognise (a shell alias, `sudo !!`), the panel stays on your account and shows a notice — click it to switch the panel too. Until then the panel does not follow that user's home folder (`~`), only folders shown as absolute paths.
- **Other servers are not followed** — if you `ssh` to another server (or `docker exec` into a container) inside the terminal, the panel stays on this tab's server and shows a notice, so you don't edit the same path on the wrong machine. The name of this server is read once, from the first prompt after sign-in. If that prompt shows no host name (the default oh-my-zsh theme, for example), the first name that appears after `ssh` or a command Nubis doesn't know is treated as possibly another server. When you `exit` back to such a server Nubis cannot confirm that you returned, so the panel still does not follow, but `Ctrl+click` on a path opens it on this tab's server with a notice.
  - Nubis runs the server's `sftp-server` through `sudo` on the same SSH connection. With passwordless sudo (NOPASSWD) it opens right away; otherwise it checks once with your sign-in password and asks for the sudo password if that fails or you signed in without a password. A user that failed is not retried during that connection.
  - Switching with `su -` (root password) without sudo rights is not followed, and neither are servers whose sudo configuration uses `requiretty` or doesn't allow running `sftp-server`, or servers that print extra text when they run a command — Nubis tells you why.
  - Files uploaded while the panel runs as root are owned by root.

### 5.2 Upload and download

| Action | How |
|---|---|
| Upload | Drag files or folders in from File Explorer (drop on a folder row to upload into that folder), or use the upload button |
| Download | Drag items out to File Explorer or the desktop, or use the download button and pick a folder |
| Server-to-server copy | Drag into the SFTP panel of another SSH tab (goes through a temporary folder on this PC) |

When you drag out, the download starts the moment you release the mouse button. Progress and a cancel button appear at the bottom of the panel.

- If files with the same names exist on the server (including inside folders), choose **Overwrite / Skip / Cancel**.
- An existing file is uploaded under a temporary name, given the original's permissions (including `setuid`, `setgid`, `sticky` bits, and owner/group when permitted), then swapped in — so if you cancel or the upload fails, **the original file stays intact**. SELinux labels, ACLs, and extended attributes (`xattr`) are not preserved across atomic rename. A new file that stops halfway is removed — unless the server does not answer the request to create it within a minute: the file could then be someone else's, so Nubis leaves it and tells you an empty file may remain (the same goes for the temporary `name.….nubis-upload` file used for the swap; the original stays intact). If the server runs out of disk space or quota and cannot store everything, the original is also left alone and the upload is reported as failed. On slow network storage (NFS, EFS), Nubis waits up to 15 minutes after the last byte for the server to finish saving; the status line shows "The server is finishing the save" (also when saving an edited file), and you can cancel an upload while it waits (cancelling can take a minute or two, because Nubis waits for the server's answer). If you cancel while the original file is being overwritten in place, Nubis waits for the server to close what it has received so far (up to 15 minutes) and then restores the original content.
  - Files owned by someone else, folders where you can write the file but not create new files (such as some config files), and servers that cannot rename over a file are overwritten in place instead. If that stops halfway, Nubis writes the original content back (up to 32 MB); when it can't, it tells you that the file may be empty or only partly overwritten. If you close the tab or the app during such an overwrite, Nubis disconnects only after the original is back; a file over 32 MB, which can't be restored, is uploaded to the end first. If the server stops responding for 2 minutes, Nubis gives up and tells you.
- If the server already has a symbolic link with the same name as a file or folder you upload, that item is skipped and named in the result — Nubis doesn't write through links. Local files another program has locked are skipped the same way.
- When you download a folder, files and subfolders you have no permission to read are skipped and named in the result; the rest is downloaded.
- Downloads are written to `.part` and renamed when complete. Opening File Explorer afterwards can be turned off in Settings.
- Dropping files during another transfer tells you a transfer is in progress. Deleting can also be cancelled (items already deleted can't be restored).

### 5.3 Edit a file and save it back to the server

1. Double-click a file (or right-click → **Edit**).
2. Nubis downloads it to a temporary folder and opens it in [the editor you set](#129-sftp).
3. Each time you save in the editor and the content has changed, Nubis uploads it to the same path ("Saved → uploaded to server").
4. If the file on the server changed while you were editing (modification time or size), Nubis asks whether to overwrite it. If you choose **No**, that save is not uploaded. If the file changes again while you decide, Nubis asks only once more.
5. If the connection drops, saves made meanwhile are uploaded automatically once the terminal reconnects, even if the SFTP panel is hidden. If a file was opened as a user you switched to with `sudo` and the login account cannot write it, it is uploaded when the terminal switches to that user again.
6. Some files are overwritten in place (for example, files owned by another user). If the connection drops during that upload, the file on the server may be cut off. Nubis uploads it again after reconnecting, and if it never succeeds, closing the tab tells you where the copy on this PC is.

Double-clicking a file that is already open checks the server first: if the file changed there, Nubis downloads the new version. An editor window opened earlier still shows the old content, and saving from it asks before overwriting. File types that could run on this PC (scripts, installers, shortcuts and so on) open in Notepad unless you set an editor.

> **Tip** If you set the editor to VS Code, edits made with Claude Code in that VS Code window are also uploaded the moment they are saved. Be careful when you keep production config files open.

Right-click → **Open read-only copy** downloads and opens the file without ever uploading it.

If you close a tab (or Nubis) while files from it are still open for editing, Nubis always asks first: changes saved so far are uploaded, but saves made after closing are not.

When you close Nubis, it waits up to 10 seconds for edits still being uploaded, including those from tabs you just closed. If it is overwriting a file on the server in place, it waits longer so the file is not cut off, and after 2 minutes asks whether to close anyway. Overwrites that have not started yet are not started; Nubis tells you which files were not uploaded and where the copies on this PC are.

---

## 6. RDP remote desktop

Nubis hosts the Windows built-in Remote Desktop engine (`mstscax`, the same one mstsc uses) inside the app.

- Usernames in `DOMAIN\user` form are supported.
- When you resize the window, the remote resolution follows (Windows 8.1 / Server 2012 R2 or later).
- Connection quality, color depth, visual effects, audio, Windows-key passthrough, clipboard redirection, and auto-reconnect follow **mstsc's default settings file, `Documents\Default.rdp`**. Printer, drive, and smart-card redirection are always disabled for security.
- **RD Gateway** — set it in the host editor's RD Gateway field; when blank, Nubis connects directly without an RD Gateway (`Default.rdp` gateway is not used).
- **Entra ID (Azure AD) joined PCs** — use the username `AzureAD\user@domain` and check **Don't use NLA (CredSSP)** under RD Gateway in the host editor (the same as `enablecredsspsupport:i:0` in an .rdp file). This is needed when this PC is not joined to the same Entra tenant. With NLA off, the connection reaches the remote sign-in screen before the account is checked, so turn it on only for the PCs that need it. NLA is controlled per host via this checkbox only (`Default.rdp` does not disable NLA). Claude can set it with `rdp_disable_nla` on `add_host` / `update_host` (approval required).
- Only the server certificate warning follows a Nubis setting ([Settings → RDP](#1213-rdp)).
- **Full screen** — right-click the tab → **Full screen** (available while connected; there is no keyboard shortcut). The remote resolution matches the monitor, and in full screen the Windows key and Alt+Tab go to the remote computer. Use the connection bar at the top to come back; the session then resizes back to the tab.
- **Claude can work the remote screen** — it looks with `capture_screen` and clicks or types with the `rdp_*` tools (not while the tab is in full screen). See **RDP screen** in [10.5](#105-mcp-tools).

---

## 7. Vault — shared accounts

When several servers use the same account, save it in the Vault once and pick it for each host.

### 7.1 Adding an account

Sidebar **Vault** → **Add account**.

| Field | Description |
|---|---|
| Name | The name shown in the list (for example, Production root) |
| Username | Used when the host has no username of its own |
| Password (optional) | SSH and RDP sign-in password |
| SSH private key (optional) | Import from a file or paste the content. OpenSSH, PuTTY (.ppk) or PEM |
| Key passphrase | If the key is protected by a passphrase |

You need at least a password or a key. Nubis actually loads the key when you save it and derives its public key. Use **Copy public key** and paste the result into `~/.ssh/authorized_keys` on the server.

### 7.2 Linking it to hosts

Host editor → **Sign-in account** → **Choose a Vault account**. The card shows what it signs in with, for example "user root · password · ssh-ed25519 key".

| Rule | Behavior |
|---|---|
| Priority | The host's chosen Vault account > values entered on the host > the cloud profile's default Vault account > the profile's default username/password > the default Vault account in Settings > asked when you connect |
| RDP | Uses the username and password only (the key is ignored) |
| Changing values | Applies to every host that uses the account |
| Password changed on the server | Enter and save the new password when connecting; the Vault account is updated |
| Deleting an account | Hosts that used it are unlinked (they are listed before you delete) |

**Show hosts** on the Vault page filters the host list to the hosts that sign in with that account (including hosts that use it as a default). In the account picker, search by name or username and choose with `↑` `↓` · `Enter`.

### 7.3 Default accounts and group assignment

- **Default account** — set one SSH (Linux) and one RDP (Windows) default with the **Default account** button on the Vault page or under Settings → Default Vault account. **Every host** without its own account then signs in with it.
- **Whole group** — right-click the group → Set Vault account ([3.4](#34-group-right-click--bulk-actions)). For a cloud group it becomes the profile's default, so newly synced servers use it too.
- **Selected hosts only** — `Ctrl/Shift+click` cards and use Bulk edit ([3.5](#35-selecting-several-hosts-and-bulk-editing)).
- **Imported hosts** — pick an SSH and an RDP Vault account in the import window ([9.5](#95-options-and-adding)).
- The host editor shows which default account will be used when you don't pick one.

---

## 8. Importing cloud servers

Nubis reuses the **credential profiles** already saved on this PC — the profile and credential files each cloud CLI creates. You do not enter keys into Nubis.

### 8.1 Preparation

| Cloud | Grouped by | Do this first | Read from |
|---|---|---|---|
| AWS | Profile | `aws configure` or `aws sso login` | `~/.aws/config` (`[default]` · `[profile x]`) · `~/.aws/credentials` |
| Tencent | Profile | `tccli configure` | `~/.tccli/<profile>.credential` (including `default`) |
| GCP | Project | `gcloud auth application-default login` | ADC file |
| Azure | Subscription | `az login` | `~/.azure` |
| OCI | Profile | `oci session authenticate` (browser) or an API key via `oci setup config` | `~/.oci/config` (`[DEFAULT]` · `[x]`) |

The **Sign in** button in each section of the Cloud page runs that CLI's sign-in command in a new console window. If your credential files are not in the standard location, set them with **Change path**.

### 8.2 Importing

1. On the Cloud page, click **Add profile** for the cloud (project for GCP, subscription for Azure).
2. Pick from the entries found on this PC. They sync as soon as you add them.
3. They appear on the Hosts page as groups with a cloud badge.

You can also ask Claude to find and add them for you ([10.2](#102-what-you-can-ask-examples)).

### 8.3 Sync rules

| Item | Behavior |
|---|---|
| Name | The `Name` tag (or instance name) is split into `name:role`. If you rename a host in Nubis, later syncs keep your name |
| Address | Both the private and public IP are stored. The default connection uses the private IP (switch to public in the profile settings) |
| Protocol · Port | Windows → RDP, everything else → SSH. The port comes from [Default ports](#1210-default-ports) or a per-profile value |
| State | Terminated servers are excluded; stopped servers are dimmed. "Exclude stopped servers" in the profile settings only hides them from the list — the host's settings (account, port, …) are kept and used again when the server starts |
| Re-sync | Name, address and state are updated. Protocol, port, account and public-IP choices you changed are kept. The Linux distribution Nubis learned by connecting (OS logo) is never overwritten by a sync |
| Removed servers | A server is removed only after it is missing from **two complete syncs in a row**. After the first miss, the profile's status line says it will be removed if it is still missing next time. If a removed server was a jump host for other hosts, the status line tells you to pick a new one |
| Partial failure | If some regions fail to load, **nothing is deleted in that sync** (servers that did load are still added and updated). If regions are only denied by permissions, servers in those regions are kept and the other regions sync normally |
| Account | See the [7.2 priority](#72-linking-it-to-hosts). Right-click the group to set a default account for the whole profile |
| Auto sync | Settings → Cloud auto sync: when the app starts · every N minutes (off by default) |
| Remove from list | The server stays in the cloud and stays hidden in later syncs (undo in the profile settings) |

---

## 9. Importing on-premises servers

**IMPORT** on the Hosts page (also **Import...** on an empty host list, or **Import hosts** in the `Ctrl+K` palette) reads servers from another tool or list, shows a preview, and adds the ones you pick. **Passwords are never imported** — set accounts with Vault.

### 9.1 Sources

| Tab | How to load | What is read |
|---|---|---|
| **Paste Excel·CSV** | Copy a table in Excel and paste it (`Ctrl+V`). Pasting into the empty box, or over the whole previous table, previews right away; otherwise click **Preview** | Name, address, port, type, group, user, OS, note and jump host. Tab, `;` and `,` separators are detected. The header row is looked up in the first 10 rows, so title rows above it are fine. Known column names are Korean or English, such as `이름`/`name`, `주소`/`IP`/`host`, `포트`/`port`, `그룹`/`group`, `사용자`/`user`, and columns that are not imported are listed in the warnings. When a table has both an IP and a `Host` column, the IP column is the address (in a vCenter export, `Host` is the ESXi server); if the only IP column is a public IP and `Host` holds a different IP on each row, `Host` is the address. With both a private and a public IP column, the first one is used to connect (the public IP for a row that lists only an external port) and the other is saved on the host too. With both an external and an internal port column, the one that matches the address used to connect is taken, and the type (SSH or RDP) is guessed from the internal port (without one, from a column name such as `External RDP Port`). When there is a separate SSH or RDP port column, 80 and 443 under a plain `External Port` are taken as a web service: they are not used, and the warnings say so (a column named `SSH External Port` is used as written). An external port on a row whose public IP is unknown is not used, and the warnings say so. If several servers share the same public IP (NAT, load balancer), it is not saved and they are added with their private IP only (a row with an external port is added with the public IP and that port only. If the column name says it is the external port, such as `외부 포트`, `NAT Port`, `Public Port` or `External Port`, this applies to every row that lists one; if it is just `Port`, only when the public column comes first and every server lists a different port, or more than half of them do — tables that only list 22 and 3389 do not count. Servers whose port is blank or repeated, or that are already registered with the private IP and that port (or the internal port), keep the private IP); the preview says why. That public IP is still used to tell sites apart when their private IPs overlap: a host from another site, or one whose site is unknown and whose name differs, is not treated as the same server or used as the jump host, and the preview shows the host with the same private IP. If the jump host named in the table exists at several sites with different public IPs, if servers with that name have different addresses, or if it matches a host in your list whose public IP differs, the site can't be told, so it is left empty with a note. A jump host is first looked up, in the table and in your list, among servers whose public IP also matches the row; if a jump host written as a private IP could belong to another site (for example, the row's own bastion is in neither the table nor your list), it is not linked and a note says so. A jump host written without a port means the server on the default SSH port (22, or the default port in Settings); if there is none and several servers use that address with other ports, it is left empty. If a row lists only a public IP or host name and its name is a private IP, that is taken as the server's private IP. This also covers sites imported one table at a time: the site of a bastion already in your list is taken into account. Servers whose public IP shares the first three numbers (/24) with the bastion's and whose private IPs do not overlap are treated as the same site. When there is no overlap but the site still isn't certain, the jump host is linked, but **the row starts unchecked and says that the jump host may belong to another site** — check it only if it is the right one. This happens when two shared public IPs (NAT) are in the same /24, when the value of a customer or site column (such as `고객사`, `지점`, `Customer`, `Site`) differs from the jump host's, when servers behind a jump host written by name have the same private IP, when a jump host written as a private IP is not in the table and was found only in your list, when the table's jump host matches a host in your list by private IP only — the names differ or the table gives no name (an empty name cell, or an IP written as the name) — and only one of the two has a public IP (that host's name, group and username are not updated either) — or when the jump host's row is skipped as a duplicate of a row with another name or no name and only one of the two has a public IP (if your list has a host with the jump host's own name and address, that host is used). Such rows show **Check** as their status and are counted at the bottom of the window; if you check them (for example with **Select all**) and add them, the app lists each jump host with the rows that would use it and asks once more. Only one jump level is linked (rows that start checked come first), and a jump host the preview says is left empty stays empty even if you change which rows are checked. The customer or site value is used only for this check and is not saved. When one server is listed several times under service names or VIPs, only the rows that can't be told apart are left empty. A row whose name, address and port match an earlier row or a host in your list and only the public IP differs may be the same server, so it starts unchecked (except when a checked row uses it as its jump host). If you check it as a different server, its jump host is left empty unless the public IP matches too. DNS, gateway and subnet columns are never used as the address when a real one exists. Several tables pasted at once are each read with their own header. Cells such as `-`, `N/A` or `없음` count as empty. Without a header, columns are guessed by value shape — IP or host name, a port number after the address, `ssh`/`rdp`, OS words, and the text before the address as the name (text after the address is not used, because it could be a password; the warnings list those rows). A cell like `user@host:port` or `rdp://host` also works. Merged group cells are filled from the row above; merged public IP cells are filled only on rows that list an external port no other row uses (22 and 3389 are left alone), and the warnings list those rows. They are not filled once the value of a customer or site column changes. Where the group changes, or when the table writes the same public IP on several rows, blank cells are filled only if every private IP in that block is in the same range as the rows above (/24, or /16 for role groups such as `WEB`, `DB`, `WEB/WAS` and `DB(운영)`) and none is repeated. Password columns are ignored, and a password written next to the username (`root/…`, `root:…`) or in a note is dropped |
| **`~/.ssh/config`** | The path is filled in (`%USERPROFILE%\.ssh\config`). **Browse** · **Load** (or Enter) | `HostName` · `Port` · `User` · `ProxyJump` of each `Host`. `Include` is followed (UNC paths are blocked). Wildcard (`*`) Hosts are used only as defaults for other Hosts. `ProxyCommand ssh -W %h:%p bastion` counts as a jump host too. For multi-hop ProxyJump only the first jump host is used. `IdentityFile` is not imported (its path goes into the note). Hosts go into the `SSH config` group |
| **mRemoteNG** | `confCons.xml` (default `%APPDATA%\mRemoteNG\confCons.xml`). **Browse** · **Load** | SSH and RDP connections. Folders become groups (`A / B`), and inherited user, port, protocol and RD Gateway are resolved. A fully encrypted file must be re-exported without full-file encryption |
| **Ansible inventory** | An INI or YAML file, or paste the inventory text (pasted text takes priority). For a dynamic inventory, paste the JSON output of `ansible-inventory --list` | Groups, `children`, ranges such as `web[01:10]`, `ansible_host` · `ansible_port` · `ansible_user`, and the jump host in `ansible_ssh_common_args` (`-J` / ProxyJump). When loaded from a file, `group_vars/` and `host_vars/` next to it are read too. `ansible_connection: winrm` hosts come in as RDP. Password variables, `!vault` and Jinja values are skipped with a warning |
| **Active Directory** | Domain and options, then **Import** ([9.2](#92-active-directory)) | Computer accounts: name, DNS name, OS, OU path as the group |
| **.rdp files** | **Choose files** (several at once), or drag `.rdp` files onto this window — or straight onto the host list, which opens this preview | One RDP host per file, named after the file. `full address` (including `host:3390`) and `server port`, `username` as written (`AzureAD\user@example.com`, `DOMAIN\user`; a separate `domain` is prefixed), `enablecredsspsupport:i:0` → **Don't use NLA** on the host, `gatewayhostname` → the host's RD Gateway (skipped when `gatewayusagemethod` is 0 or 4, i.e. not used). Imports that enable **Don't use NLA** or set an **RD Gateway** show a security confirmation warning. Saved passwords (`password 51:b:`) are ignored with a warning. UTF-16 and UTF-8 files are read; files over 1 MB or that aren't text are skipped |

Sources that can't be read completely (unknown protocols, `Match` blocks, password columns and so on) are listed in the warnings panel of the preview.

### 9.2 Active Directory

Works with Active Directory and Microsoft Entra Domain Services (secure LDAP).

| Item | Behavior |
|---|---|
| Domain | For example `corp.example.com`. Filled in when this PC is joined to a domain |
| Domain controller (optional) | Found automatically when blank. `host:port` fixes the port |
| Search base OU (optional) | Limits the search to that OU |
| Sign-in | **Use current Windows sign-in** (on by default). Turn it off to enter `user@domain` and a password, or fill them from **From Vault** (used for this query only, not saved) |
| Connection | LDAPS 636, with normal certificate checks. If 636 can't be reached or the certificate can't be verified, the import stops and tells you what to check — it does not switch to 389 on its own. For a domain without LDAPS, enter the domain controller as `dc:389`: LDAP with signing and sealing, plus a warning that the server is not verified by a certificate. Never a plain-text bind. A failed sign-in is not retried (avoids account lockout) |
| Servers only (Windows Server · Linux) | On by default |
| Exclude disabled computers | On by default |
| Signed in within [N] days | On by default, 90 days (1–3650). Based on `lastLogonTimestamp`, which can lag by up to about 14 days |
| Convert to IP (DNS lookup) | Off by default. Stores the IP instead of the DNS name |

Windows computers come in as RDP and everything else as SSH. The OU path becomes the group (for example `Servers / Web`), and the description becomes the note. **Import** turns into **Cancel query** while it runs.

### 9.3 Preview

| Item | Behavior |
|---|---|
| Filters | **All** · **New host** · **Exists** · **Duplicates·errors** |
| Search | `Ctrl+F` focuses the search box (name, address, group, user, note). `Esc` clears it |
| Picking rows | Click the check box, or press `Space` on a row. **Select all** checks only the rows currently shown (after filter and search); **Clear selection** unchecks all |
| Status | New host · Exists · Duplicate · Error. Rows with the same address, port and type as an earlier row are duplicates and can't be checked (SSH hosts behind different jump hosts are different hosts). Each host in your list is matched to one row only (by jump host, then name). A malformed IP such as `10.0.0.999` is an error |
| Jump host | The note column shows which server (name and address) the host will be reached through. If that server is a new row you did not check, the jump host is left empty and the result says so. A jump host written as an address links to the server on the port you wrote, or on the default SSH port if you wrote none. A name with a port (`bastion:2222`) links to the server with that name and port; if there is none on that port, the server with that name is shown and the row is marked **Check**. A jump host that is the server itself is not linked, and the note says so; the row is treated as a server you reach directly, so if another row or a listed host has the same address but goes through a jump host, the row is marked **Check**. If the address only has several servers on other ports it is left empty; if the table has one but your list has more, the row is marked **Check**. Rows where only the port is uncertain are listed separately from possible other-site rows in the confirmation and in the MCP approval |
| Warnings | The yellow `N warnings` bar expands or collapses the list (click, or `Enter` / `Space`) |

The bottom of the window shows how many new hosts will be added, how many existing hosts will really change (updated) or be skipped, and how many duplicates or errors are excluded.

### 9.4 Existing hosts

A row counts as an existing host when its **address, port and type** match a host you already have (for cloud hosts, the private and public IP are both compared). If only one host matches, the name does not matter. If several do, the one whose public IP, jump host or name also matches is used; when that still doesn't leave a single host, no existing host is changed and the row is shown as **Check** with the reason — check it only if it is a different server from all of them. New rows that use that row as their jump host are shown as **Check** too. A host with another name is not updated when it isn't certain which site the row's jump host belongs to (this includes jump hosts found neither in the table nor in your list, and tables that give the jump host only as a private IP, without a row for the bastion — add the bastion row if renamed servers should be updated). When the table's bastion has the same private IP as one in your list but a public IP that shows it belongs to another site, or your list has several bastions with that private IP, servers with another name are not updated unless they already go through that very bastion in your list. A row whose name cell is empty or holds an IP counts as having no name (a host name or domain is a name). If such a row has the same private IP as a host saved under an IP instead of a name but a different public IP, there is no telling whether they are the same server, so it is shown as **Check**. A host whose public IP also matches is the same server even if the name differs. When the table's bastion matches one in your list by address only and may belong to another site, that bastion is not updated from a row with another name or no name, and servers written as going through it are not updated even if their name is the same. RDP servers don't connect through a jump host, but the one written in the table is used for the same check. Rows that are not updated show the reason and the table's name in the note, and the bottom of the window counts them separately as **unchanged**. SSH hosts with the same private IP behind different jump hosts count as different hosts, unless the name is the same.

| Existing hosts | Behavior |
|---|---|
| **Skip** (default) | Existing hosts are left alone |
| **Update name·group** | Updates the name, group and username where the import has a value. The username is kept when the host has its own saved password or key, and the default groups the importer adds (`SSH config`, `ungrouped`) don't replace your group. Vault and other settings are kept. Cloud-synced hosts are never changed |

### 9.5 Options and adding

| Option | Behavior |
|---|---|
| Group → **Prefix** (default) | Adds the text in front of the imported group (`Imported / web`). Leave it empty to keep the imported groups as they are |
| Group → **All into this group** | Ignores imported groups and puts every host in this group (empty = no group) |
| **SSH Vault account** · **RDP Vault account** | SSH hosts get the SSH account and RDP hosts the RDP account. With an account picked, the imported username is not stored. **Not set (default account)** follows the [default accounts](#73-default-accounts-and-group-assignment) |

Click **Add**. The result window shows `N added · N updated · N skipped` (and any jump hosts that couldn't be linked). **Show imported hosts** clears the search and selects them in the host list. Jump hosts from `~/.ssh/config` and Ansible are linked to the matching SSH host by name or address.

---

## 10. Claude panel

Click **Claude** in the title bar (or press `Ctrl+Shift+A`) to open the official Claude Code CLI on the right. Nubis starts a built-in MCP server (`127.0.0.1`, with a new token on every run) and connects it automatically, so Claude can work with Nubis directly.

### 10.1 First use

1. Install the Claude Code CLI: `npm install -g @anthropic-ai/claude-code`
2. When you first open the panel, Claude asks whether to trust the working folder (`%APPDATA%\Nubis\claude`). Choose **Yes**.
3. If you are not signed in, type `/login`.

`CLAUDE.md` in the working folder is your own note to Claude: write there what it should always know. Claude itself cannot edit it, or the other instructions it loads on its own (`CLAUDE.md` and `.mcp.json` in parent folders, rules, skills, agents, commands and plugins in `~/.claude`, plugin folders set with the environment variables `CLAUDE_CODE_PLUGIN_CACHE_DIR`, `CLAUDE_CODE_PLUGIN_SEED_DIR` and `CLAUDE_CODE_PLUGIN_DIRS` (also when set under `env` in `~/.claude/settings.json`), the original folder of a skill you keep as a link, and so on), so ask-to-remember requests have to be written by you.

Before starting the panel, Nubis checks the working folder so that Claude does not follow instructions or commands planted by other users of the PC (this mostly matters when `NUBIS_DATA_DIR` points outside your user profile).

- **Other users can change it now** (a folder with open permissions, a FAT/exFAT drive, a `CLAUDE.md`, `.mcp.json` or rules, skills, agents or commands under `.claude` in a parent folder anyone can write to, and so on): Nubis warns you. If the data folder is reached through a junction or symbolic link, the parent folders of its real location are checked too. If a skills folder or `CLAUDE.md` is a link, Nubis also checks the permissions of the place it points to and the files inside (including `~/.claude` and plugin folders set with environment variables). If other users can modify that place, as is common under `D:\`, you are warned at every start until you fix its permissions: in the folder's Properties → **Security** → **Advanced**, disable inheritance and keep only your account, SYSTEM and Administrators. A broken link whose target was deleted is reported only if other users could create a folder in its place; delete the link if you no longer need it. A link to a network share, or a plugin folder on one, is reported as unchecked if the server does not answer within 3 seconds (for example, when you are off the VPN). A plugin folder on a network share or network drive that is set under `env` in `~/.claude/settings.json` is always reported without being opened, because someone else may have written it there and just opening it can send your Windows credentials to that server. This notice means the folder was not checked, not that other users were found to be able to modify it. If it is your own share, set it as a Windows environment variable instead. If more than 64 plugin folders are set there, only the first 64 are checked and `settings.json` is reported. With very many files (about 2,000 inside skills, and separately about 2,000 files placed directly under rules, commands and agents) only some are checked, spread evenly across skills. Inside folders such as `node_modules`, `.git` and `venv` in a `~/.claude` skill, only links (`npm link` and the like), folders, instruction files and executable files in the first two levels are checked. Names that Explorer cannot open, such as a folder name ending in a dot or space, are shown with `\\?\` in front of the path. If you continue, Claude starts without reading the settings, hooks, MCP servers and `CLAUDE.md` in the working folder.
- **Other users may have changed it earlier** (the folder was open before Nubis restricted it, or the data folder was moved from somewhere else): if the working folder or the data folder above it (for a sign-in profile, up to the shared data folder) holds a `CLAUDE.md` note, rules that allow shell or write tools, hooks, MCP servers, or rules, skills, commands or agents under `.claude`, Nubis lists the files (those in the data folder come first, and a long list must be scrolled to the end before you can choose to read them). Instructions you keep in parent folders outside the data folder are not part of this question. Choose **I wrote them all — read and start** if they are all yours, or **Start without reading them** if you are not sure. Once confirmed, you are not asked again unless the folder becomes open again or another data folder is newly found to have been open. An unchanged `CLAUDE.md` created by the app, deny rules and view-only allow rules never trigger the question.

### 10.2 What you can ask (examples)

| Goal | Say |
|---|---|
| Connect | "Connect to web-01" |
| Bring in servers | "Bring in all our servers" — Claude looks for cloud profiles, `~/.ssh/config`, mRemoteNG and the AD domain on this PC and suggests what to add |
| Import | "Import my ~/.ssh/config" · "Import the servers in AD domain corp.example.com, servers only" |
| Cloud | "Add all AWS profiles" · "Sign in to the prod profile" · "Re-sync the AWS profile" |
| Check several servers | "Check disk usage on the Production group" |
| Analyze the current screen | (while looking at a tab) "What is this error?" — the tab you are viewing is sent with every question |
| Read logs | "Show the end of /var/log/nginx/error.log on web-01" |
| Diagnose connection problems | "I can't connect to web-02, find out why" |
| Manage hosts | "Add 10.0.1.5 as web-02 in Production and link the ops account" · "Star db-replica" |
| Groups | "Rename the On-prem / Web group to Web" · "Set the default SSH account for PRODUCTION to ops" |
| Tabs | "Reconnect all disconnected tabs" |
| Remote files | "Create a folder /tmp/x on demo-sftp" |
| RDP screen | (on an RDP tab) "Open PowerShell and check the status of the Spooler service" |
| App settings | "Set the terminal theme to dracula and the font size to 16" · "Turn on copy-on-select" |
| Setup help | "Walk me through setting up GitHub sign-in" |

While Claude runs commands on servers, a **Running · Cancel** bar appears at the top of the panel. Cancelling returns immediately and skips servers that haven't started (commands already started may run to completion). With many servers the output per server is reduced, and long output keeps the beginning and **the end (where errors usually are)**. `capture_screen` switches back to the tab you were viewing after capturing.

### 10.3 Approval and logging

| Action | Approval |
|---|---|
| Lookups (host, group, tab, closed-tab, cloud-profile and Vault lists, reading the screen, terminal state (current folder, user), screen capture, connection diagnosis, reading settings, finding import sources), cloud re-sync | None |
| Showing a Vault account's public key (`vault_get_public_key`) or the stored host keys (`list_known_hosts`) | None (written to the audit log) |
| Screen and tab actions: opening, switching, renaming, reconnecting and reopening tabs (`open_session`, `select_session`, `rename_session`, `reconnect_session`, `reopen_closed_tab`), a new local PowerShell tab, showing the SFTP panel, collapsing groups, opening app screens (`open_app_page`), connecting up to 8 hosts at once (`connect_hosts`), moving a tab (`move_session`), a terminal tab's font size (`set_terminal_zoom`), the main window state (`set_window_state`), Claude giving back RDP screen control (`rdp_release_control`), starring a host, cancelling a cloud sync | None (written to the audit log) |
| Display and convenience settings (theme, font, copy-on-select, auto reconnect and so on) | None (written to the audit log) |
| Confirm multi-line paste (`ConfirmMultilinePaste`) | **Approval prompt** when turning it off or changing it |
| Listing an SSH tab's port forwards (`list_port_forwards`) | None |
| Closing an SSH tab's port forward (`close_port_forward`) | None (written to the audit log) |
| Opening a temporary port forward in an SSH tab (`add_port_forward`, opens a 127.0.0.1 port on this PC) | **Always an approval prompt** |
| Kubernetes: listing clusters (`list_k8s_clusters`, no credentials included) | None |
| Kubernetes: opening a cluster tab, a pod shell tab or a log tab (`open_k8s_session`) | None for a cluster tab (written to the audit log). A log tab asks (skipped when read-only auto-approve is on), and a pod shell tab is **always an approval prompt** |
| Kubernetes: opening a port forward on this PC (`k8s_port_forward start`) | Every time (stopping is only logged) |
| Kubernetes: finding clusters in the cloud (`find_k8s_clusters`) | None (written to the audit log); turning cluster sync on or off for a profile, or removing the clusters of unselected profiles, asks first |
| Kubernetes: testing a cluster connection (`test_k8s_cluster`) | Approval prompt (skipped when read-only auto-approve is on) |
| Kubernetes: changing or deleting a cluster, importing from a kubeconfig (`update_k8s_cluster`, `delete_k8s_cluster`, `import_k8s_clusters`) | **Always an approval prompt** (imports are previewed first) |
| Running `kubectl` on a cluster (`run_kubectl`) | Approval prompt (with read-only auto-approve on, only read-only commands such as `get`, `describe`, `logs` and `top` skip it; reading Secrets always asks and the prompt warns that the output may contain passwords or tokens) |
| Closing connected tabs (`close_session`, `close_sessions`) | Approval prompt (disconnected tabs close right away unless files from them are open for SFTP editing; closing several tabs takes one approval) |
| Connecting more than 8 hosts at once (`connect_hosts`) | Approval prompt |
| Reading remote files (`sftp_list`, `sftp_read`), moving the SFTP panel to a folder (`sftp_panel_navigate`) | Approval prompt (skipped when read-only auto-approve is on — but `sftp_read` follows the same rule as `cat` in `run_command`: only logs and listed system information files are read automatically. Other files such as app configuration, sensitive files such as private keys, `/etc/shadow` or `.env`, paths that look like a network share (`//server/share`), and reading with the tab's sudo rights always ask) |
| Running commands on several servers (`run_command`) | Approval prompt (with read-only auto-approve on, only read-only commands skip it; SSH servers that look like Windows or whose OS is unknown always ask) |
| Typing into a terminal (`send_to_terminal`) | Approval prompt (with read-only auto-approve on, a one-line read-only command skips it while the screen shows a shell prompt — password prompts, vim, prompts whose server name cannot be read (such as `root@(none):/#`), local PowerShell tabs and Windows or unknown-OS servers always ask) |
| RDP screen: clicking, dragging, scrolling and key combinations (`rdp_click`, `rdp_drag`, `rdp_scroll`, `rdp_key`) | Approval prompt the first time on each tab, then allowed on that connection for 10 minutes — reconnecting asks again (written to the audit log) |
| RDP screen: typing text (`rdp_type`) | **Always an approval prompt** (shows the text to be typed) |
| Hosts and groups: adding, changing, duplicating or deleting hosts, bulk edits (`bulk_update_hosts`), group defaults (`set_group_defaults`), renaming a group (`rename_group`) | **Always an approval prompt** |
| Quick connect to an address that is not in the list (`open_session` with `target_address`) | **Always an approval prompt** (the default Vault account may be sent to that address) |
| Remote files: uploading, downloading, creating folders, renaming, deleting and saving (`sftp_upload`, `sftp_download`, `sftp_mkdir`, `sftp_rename`, `sftp_delete`, `sftp_write`) | **Always an approval prompt** (if the files to upload are on a network share (`\\server\share`) or below a link that leads to one, Nubis asks once more before connecting to it; deletes show the item count; saving shows every changed line and is refused when there are too many to show; the audit log keeps only line numbers, sizes and hashes, never the file content) |
| Cloud: adding, changing or removing profiles, cloud CLI sign-in | **Always an approval prompt** |
| Vault and known hosts: setting or clearing the default Vault account, changing a Vault account's name, username or note (`vault_update`), deleting a Vault account, deleting a stored host key | **Always an approval prompt** (the prompt lists what is affected) |
| Reading a file for an import preview (`import_hosts` with `path`, or `Include` in a pasted SSH config) | Approval prompt, because part of the file goes into the conversation (not asked for the default `~/.ssh/config` and mRemoteNG locations; the same file is not asked again for 10 minutes) |
| Adding imported hosts | **Always an approval prompt** (previewed first and added with one approval; lists every host and, for existing hosts, what changes) |
| Querying Active Directory for an import with a Vault account, another domain or a named domain controller | Approval prompt before the query (with a warning when the port, such as 389, does not verify the server by certificate) |
| Changing security settings (RDP certificate warning, host-key prompt, auto-approve), a default-port change that moves cloud hosts, or the app language (`set_language`, applied after restarting Nubis) | **Approval prompt.** Claude can never turn auto-approve on, only off |
| Passwords, keys and key passphrases; sign-in screen settings (owner only); the SFTP editor path; cloud credential paths; turning read-only auto-approve on | **Claude can never do these.** For passwords, keys and sign-in, Claude only opens the right dialog or page (`open_app_page`) and you fill it in yourself |

The approval prompt shows the target servers and the full command. It flags risky commands (`rm -rf`, `reboot`, `Stop-Service`, piping a download into a shell, changing `authorized_keys` and so on), and the run button stays locked for 1.5 seconds after the prompt appears (counted from when the prompt comes to the front if you were using another program). When the request is too long to fit, a **More below** bar shows how many lines are left and the run button stays locked until you scroll to the end. Only one prompt is shown at a time, and if Claude cancels the request the prompt closes as rejected. Esc rejects. Every request is written to the audit log (the document icon in the panel header).

- A renamed tab is shown by its original name first, followed by the new name and whether Claude changed it.
- If a terminal reconnects while its prompt is open, the approved input is not sent, because the new shell may be in another folder or signed in as another user.
- If a server asks for an account, a one-time code or a host key check while an approval prompt is open, that window appears on top of it. Answer it first; the approval prompt then comes back to the front. If instead an approval prompt appears while you are answering such a window, keyboard input returns to that window once you have answered the prompt (or to the main window if it has closed in the meantime).
- If the `claude` process ends or drops its connection, its open prompts close as rejected.
- Terminal or RDP text that Claude marks as `secret` is written to the audit log as a character count instead of the text. Such input is never auto-approved, and the prompt says the log will not contain it while still showing the text. Reject it if it is a command rather than a password.
- A password prompt on the screen does not hide anything from the log by itself, because the server can fake one. If a prompt is showing and Claude does not say whether the input is secret, the app sends nothing and asks Claude to say so. If Claude says it is not secret, the approval prompt warns that the text will be logged as is.
- If you have moved into another server or container inside the terminal, its name appears in the prompt and the audit log, and read-only commands ask too.

### 10.4 What Claude cannot do

- Read or decrypt saved passwords and keys. The account files (`hosts.json`, `vault.json` and others) are blocked from Claude's read tools and shell commands.
- Put a password or key on a host, a Vault account or a cloud profile. Accounts are attached only by linking a Vault account, and imports never carry passwords. When a secret is needed, Claude opens the dialog and you type it in.
- Upload the Nubis data folder, `~/.ssh` or private key files to a server, or import from them (`~/.ssh/config` excepted).
- Change the sign-in screen settings, the SFTP editor path or cloud credential paths, turn on read-only auto-approve, or edit `settings.json` directly.
- Edit the `CLAUDE.md` instruction files (the panel's working folder and `~/.claude`) or the Claude Code settings.
- Delete a host key you rejected.

### 10.5 MCP tools

Claude has 84 tools. Anything you can do by hand in the app, Claude can do too. The exceptions are secrets (passwords, keys) and a few protected settings; see 10.3 and 10.4.

**Hosts and groups**

| Tool | Purpose |
|---|---|
| `list_groups` · `list_hosts` | Search groups (with whether each is collapsed) and hosts. Each host row shows the Vault account actually used and where it comes from (the host, the profile default or the settings default). `vault` keeps only hosts that sign in with that account; `selected_only` returns only the cards you selected. The OS column carries the Linux distribution learned by connecting, in `[ ]` |
| `get_host` | One host's full settings: address, cloud details, OS distribution and logo, account and its source, jump host, RD Gateway, tags, open tabs and so on (only whether a password or key path is saved, never the values) |
| `add_host` · `update_host` · `delete_host` | Add, change (name, tags, address, account and so on) and delete hosts (starring a host needs no approval). A cloud host's protocol can be changed too. `clear_password` · `clear_key_path` remove a password or key path saved on the host — Claude can never set them |
| `duplicate_host` | Copy a host as a new one, account settings included. Takes the same fields as `update_host` to change the copy, saved with one approval |
| `bulk_update_hosts` | Change several hosts at once, with the same rules as bulk edit |
| `set_group_defaults` | A group's SSH/RDP Vault account and public-IP choice, like the group right-click menu |
| `rename_group` | Rename a group you created (merges into a group of the same name; cloud groups are renamed in the profile) |
| `set_group_collapsed` | Collapse or expand groups in the host list |
| `connect_hosts` | Open tabs to several hosts at once, like **Connect all** |

**Sessions and tabs**

| Tool | Purpose |
|---|---|
| `list_sessions` · `open_session` · `close_session` | List, open and close tabs. `open_session` can also quick-connect to an address that is not in the list (`target_address`, `protocol`, `port`, `username`; always approved, nothing is saved) |
| `select_session` | Show a tab, or the host list (home) |
| `rename_session` | Rename a tab |
| `reconnect_session` | Reconnect one tab or all disconnected tabs |
| `close_sessions` | Close other tabs, tabs to the right, or all disconnected tabs |
| `move_session` | Move a tab to a position or before another tab, like dragging it |
| `set_terminal_zoom` | One terminal tab's font size, like `Ctrl+=` · `Ctrl+-` · `Ctrl+0` |
| `list_closed_tabs` · `reopen_closed_tab` | Closed-tab history (Kubernetes cluster tabs included) and reopening (`Ctrl+Shift+R`) |
| `open_local_terminal` | Open a local PowerShell tab |
| `toggle_sftp_panel` | Show or hide an SSH tab's SFTP panel |
| `list_port_forwards` · `add_port_forward` · `close_port_forward` | An SSH tab's port forwards: list · open a temporary one in that tab (approval) · close (a temporary one is removed, a saved rule is turned off in that tab only). See [4.1](#41-port-forwarding-tunnels) |

**Terminal**

| Tool | Purpose |
|---|---|
| `read_terminal` · `get_selection` · `capture_screen` | Terminal content, selected text, screen image |
| `get_terminal_info` | The terminal's current folder, sign-in account and sudo switch (answers instantly, no command sent) |
| `get_server_stats` | The SSH tab's current CPU · memory · network from the server monitor (no command sent; only while the monitor is on in that tab) |
| `wait_for_output` | Wait until some text appears, the prompt returns or output goes quiet |
| `send_to_terminal` | Type into a terminal |

**RDP screen**

| Tool | Purpose |
|---|---|
| `rdp_click` | Click at (x, y) on the last `capture_screen` image (left, right or middle button; double-click) |
| `rdp_drag` | Drag from one point on the image to another (moving or resizing windows) |
| `rdp_scroll` | Scroll the wheel at a point |
| `rdp_key` | Key combinations in order (`win+r`, `alt+f4`, `ctrl+shift+esc`, `enter`, `tab`, `f5`, `hangul` and so on). A letter key on its own is refused (use `rdp_type`), and so is pasting (`ctrl+v`, `shift+insert`, `win+v`), which would send your clipboard to the server. `win`+letter works only for `r e d x l i s m` and digits |
| `rdp_type` | Type text, optionally followed by Enter (`press_enter`) |
| `rdp_release_control` | Give back the screen-control permission when done (the same as ending it from the tab menu); the next action asks again |

Claude looks at the screen with `capture_screen` and works it like a person would, for example Win+R → `powershell` → a command → a new capture to read the result. Each tool captures the screen again afterwards and returns it with the result (`capture_after`, on by default). This is useful on servers where only 3389 is open (WinRM blocked) or for GUI work that needs the signed-in desktop session. When WinRM is reachable, `run_command` is more accurate because it returns the output as text.

- **Approval** — clicks, drags, scrolls and key combinations ask once per tab and are then allowed on that connection for 10 minutes; after that, or once the tab reconnects, Claude asks again. To end it early, right-click the tab → **End Claude screen control**; while Claude is typing, **Stop Claude's input** stops just the input in progress. Typing (`rdp_type`) asks every time and shows the text. Everything is written to the audit log.
- **Your mouse cursor stays put** — clicks go to the RDP control as messages and keys through its own key-sending interface, so your real cursor doesn't move. The RDP control only forwards input while it has keyboard focus, so while Claude is sending input, focus moves to it and **your own key presses are blocked** (so they can't leak into the remote window) — press **Esc** to stop Claude's input (after a stop, Claude must ask you before it continues on that tab — inputs it had already queued are refused); only the physical keyboard is blocked (on-screen keyboards and auto-typing tools are not). If Ctrl/Shift/Alt/Win is held down when input starts, Claude waits briefly and won't type while they're held; typing text is refused while this PC's CapsLock is on (it would flip the case). Other approval windows wait until the input finishes. Focus goes back to where it was afterwards (unless you moved it), and a notice tells you if any keys were blocked. The target tab is brought to the front so you can watch.
- **Limits** — text is English letters, digits and symbols only (US keyboard layout). If the remote input method is in Korean mode, the text comes out in Korean, so Claude switches with the `hangul` key. Claude sees results only on screen, not as text. Capturing and controlling don't work while the Nubis window is minimized or the RDP tab is in full screen.

**Remote commands**

| Tool | Purpose |
|---|---|
| `run_command` | Run on several servers in parallel (SSH / WinRM) |
| `test_connection` | DNS, port, SSH-banner and WinRM diagnosis (does not sign in) |

**SFTP**

| Tool | Purpose |
|---|---|
| `sftp_list` · `sftp_read` | Browse folders and read text files |
| `sftp_download` · `sftp_upload` | Transfer files and folders (downloads go to `Downloads\Nubis\<host>`). Several items at once with `paths` / `local_paths` (one approval). An uploaded folder merges into a folder of the same name; files of the same name follow `on_conflict`: `overwrite`, `skip` or `fail` (default — nothing is uploaded if any file name already exists) |
| `sftp_mkdir` · `sftp_rename` · `sftp_delete` | Create a folder; rename or delete a file, folder or symbolic link (only the link itself, never its target). `sftp_delete` takes several items with `paths` (one approval) |
| `sftp_write` | Save a text file (refused if the file changed on the server after Claude read it, or if the existing file is not UTF-8 (e.g. EUC-KR) or is larger than 1 MB) |
| `sftp_panel_navigate` | Show a folder in an SSH tab's SFTP panel (on your screen only; Claude reads lists with `sftp_list`) |

**Cloud**

| Tool | Purpose |
|---|---|
| `discover_sources` | Find what can be imported: cloud profiles on this PC (and whether sign-in is needed), `~/.ssh/config`, mRemoteNG and the AD domain |
| `cloud_list_profiles` | Cloud profiles and their settings, including Kubernetes cluster sync (`sync_clusters`) and the cluster count (a default password only shows as set or unset) |
| `cloud_add_profile` · `cloud_login` | Add cloud profiles (synced right away), run a CLI sign-in in a new console window |
| `cloud_update_profile` · `cloud_remove_profile` | Change profile settings (ports, public IP, stopped servers, default Vault accounts, cluster sync `sync_clusters`); remove a profile with its hosts and Kubernetes clusters from Nubis (the cloud servers and clusters are untouched) |
| `cloud_sync` · `cloud_sync_cancel` | Re-sync, cancel a running sync |

**Vault and known hosts**

| Tool | Purpose |
|---|---|
| `list_vault` | Vault accounts (never passwords or keys) |
| `vault_set_default` | Set or clear the default SSH/RDP account in Settings |
| `vault_update` | Change a Vault account's name, username or note (never its password or key) |
| `vault_get_public_key` | The public-key line of an SSH-key account, for `authorized_keys` |
| `vault_delete` | Delete a Vault account (hosts, profiles and settings that use it are unlinked) |
| `list_known_hosts` · `delete_known_host` | Stored host keys; delete one after a server is reinstalled (rejected keys cannot be deleted) |

**Settings and app screens**

| Tool | Purpose |
|---|---|
| `get_settings` · `update_settings` | App settings. With `move_cloud_hosts=false`, a default-port change leaves cloud hosts' ports as they are |
| `set_language` | Change the app language (takes effect after a restart) |
| `set_window_state` | Restore, maximize or minimize the main window |
| `get_setup_status` · `open_app_page` | Setup status; open screens (including the Kubernetes page, its kubeconfig import window, and Settings sections such as `settings_language`, `settings_vault`, `settings_ports` or `settings_rdp`) and dialogs, including the Vault, host and cloud-profile dialogs where you type passwords yourself |
| `diagnostics` | App memory and handles |

**Import**

| Tool | Purpose |
|---|---|
| `import_hosts` | Import from Excel/CSV, `~/.ssh/config`, mRemoteNG, Ansible, AD or an `.rdp` file — preview first, then add with one approval (reading a file outside the default locations asks first; `.env`, private keys and shell history files are never read) |

**Kubernetes**

| Tool | Purpose |
|---|---|
| `list_k8s_clusters` | Registered clusters (never credentials), and the path of the `kubectl` found on this PC |
| `run_kubectl` | Run `kubectl` on a named cluster with this PC's `kubectl`, no shell in between. The cluster and credentials are fixed to the saved ones (`--kubeconfig`, `--context`, `--server`, `--token`, `--as` and similar are refused). Interactive or never-ending commands (`exec -it`, `logs -f`, `-w`, `port-forward`, `attach`, `edit`, `proxy`) are refused — use `open_k8s_session` instead (`k8s_port_forward` for port forwarding). Also refused: `kubectl config view` in any form, options that read or write local files (`-o *-file`, `--profile-output`, `--log-file`, `--kuberc` and so on), wildcards (`[`, `*`, `?`) in `-f` paths, even if the file name really contains `[`, and kubectl plugins |
| `open_k8s_session` | Open a cluster tab, a pod shell tab or a pod log tab ([16.6](#166-cluster-tab)) |
| `k8s_port_forward` | List, start or stop port forwards on cluster tabs (`kubectl port-forward` to 127.0.0.1 only; `start` needs approval) ([16.6](#166-cluster-tab)) |
| `update_k8s_cluster` · `delete_k8s_cluster` | Change a cluster's name, default namespace or group; delete it from Nubis (the cluster itself is untouched) |
| `test_k8s_cluster` | Connection test, like **Test connection** on the page |
| `find_k8s_clusters` | **Find in cloud** with the profiles you name ([16.3](#163-finding-clusters-in-the-cloud)) |
| `import_k8s_clusters` | Import contexts from a kubeconfig file — preview first, then add with one approval |

### 10.6 Running commands on several servers (SSH / WinRM)

`run_command` runs a command on several servers at once: over SSH for Linux servers and over WinRM (PowerShell · cmd) for Windows servers. (cmd takes single-line commands only; use PowerShell for several lines.) You can target a whole group, such as `group:Production`, and stopped servers are skipped automatically.

| Item | Behavior |
|---|---|
| Address order | Private IP → public IP (when **Use public IP** is enabled on the host, public IP is tried first). SSH: primary → alternate. WinRM: HTTPS 5986 (plus HTTP 5985 fallback on private, loopback, and link-local addresses only; public addresses use HTTPS 5986 only) |
| Retries | Moves to the next address or port **only when the connection fails**. An authentication failure stops immediately to avoid account lockouts, and errors after the shell is created are not retried so a command never runs twice |
| OTP / MFA servers | If an SSH tab to that server is open and signed in, the command runs over that tab's connection with no new sign-in. The approval prompt says so, and warns if the tab signed in with a different account than the host's. Without an open tab, Claude stops and asks you to open one (or opens it with `open_session`) so you can enter the OTP |
| WinRM 5986 | HTTPS + NTLM/Negotiate (self-signed certificates allowed) |
| WinRM 5985 | HTTP + NTLM message encryption (works with the default server policy `AllowUnencrypted=false`). Used as fallback **only for private, loopback, and link-local addresses** — public addresses always require HTTPS 5986. No TrustedHosts setup is needed on this PC |
| Account | The same host or cloud-profile account as RDP (`DOMAIN\user`, `user@domain`, local accounts) |
| Server setup (Windows) | A WinRM listener (`winrm quickconfig`, plus a certificate binding for HTTPS) and firewall rules for 5986/5985 |

**What read-only auto-approve covers** — when auto-approve is on in [Settings → Claude](#1212-claude), only read-only commands like the ones below run without an approval prompt. It is an allow list: commands must contain printable ASCII only, must not include non-terminating/mutating flags, file reads are limited to allowlisted log locations, options of Linux tools must be known read-only options written with their exact names (abbreviations and rare options ask), only filters such as `grep` or `head` may follow a `|` (`echo y | dnf check-update` asks), and anything ambiguous brings the prompt back.

| Kind | Runs without approval (examples) | Asks for approval (examples) |
|---|---|---|
| Linux | `ls` `cat` (log locations) `grep` `df` `ps` `ss` `journalctl` `systemctl status nginx` `docker ps` `kubectl get` | `systemctl restart`, `find -delete`, file redirection `>`, command substitution `$( )` or backticks, non-printable/non-ASCII characters, reading Secrets (`kubectl get secret -o yaml`), `kubectl config view --raw`, `kubectl -v=7` and above (prints response bodies), `test -v` / `[ -v ]`, `ss -i` / `-m`, `systemctl status` without a unit name, `ps -aux` (use `ps aux`) and `ps -u account`, `--format json` on container lists (`docker ps`, `podman volume ls` and so on), and `ps -e` / `ps -ef` / `hostname -I` / `iostat -x 1 3` and similar on a server not confirmed as Linux (see below). Lookups that locate a command, such as `command -v` and `type`, may ask too |
| PowerShell | Query cmdlets such as `Get-Service`, `Get-Process`, `Get-EventLog`, `Test-Path`, then `Select-/Where-/Sort-/Format-*` after a pipe | `Invoke-*`, method or .NET calls, unknown commands — and also `Test-NetConnection`, `Test-Connection`, reading files (`Get-Content`), the registry (`HKLM:`), `Env:` and `Get-Credential`, and property names that are not on the known-safe list (such as `CommandLine`, `Actions`, `PSObject`) |
| cmd · common | `ipconfig` `sc query` `netstat` `tasklist` | `reg query` (registry reads always require approval), write options such as `ipconfig /release` |

**Servers confirmed as Linux** — some options mean different things on different systems (on BSD, `ps -e` and `ps -ef` also print environment variables), so they are automatic only on servers the app has confirmed as Linux. Because a server can be reinstalled with another OS, the saved distribution is not trusted: the app confirms it again **each time it is started**. Servers that name themselves in the SSH greeting, such as Ubuntu and Debian, are confirmed as soon as you run one command or open a tab; the RHEL family, Fedora, Amazon Linux, SUSE, Arch, Alpine and others need one terminal tab connection (servers whose distribution name came from cloud sync need no connection). A changed greeting or a changed trusted host key makes the app confirm again, and on a distribution the app does not know the approval dialog keeps appearing even after connecting. `ps aux` and `ps -A` are automatic without confirmation.

**Values leaving through arguments** — a command's arguments are data sent to that server (or to DNS). `ping`, `traceroute`, `dig`, `nslookup`, `host`, `getent hosts`, `arp`, `ss` filters (`ss dst …`), `lsof -i @…` and `Resolve-DnsName` are therefore auto-approved only when the target is an IPv4 address, `localhost`, `::1` or the address of a saved host. Any other domain name or IPv6 address asks (the last part of an IPv6 address can carry data), and `dig` is automatic only with a single lookup target. The automount folder `/net/…`, where just opening a name connects to that server, asks as well, and so does reading devices and files that never end (`/dev/…`, `/proc/kmsg`, `trace_pipe`), including paths written with wildcards or `..`; `sftp_read` follows the same rule. Reading the contents of a path that goes up with `..` inside `/sys` or `/proc` (`cat /sys/class/net/lo/../eth0/mtu`) asks too, because links there can lead to other folders. So does reading the contents of a path with a wildcard that may expand to `..` (`.?`, `.*`, `.[.]`), such as `cat /var/log/.?/../syslog`. Paths after a `cd` are judged by the shell's default `cd`: if the server's shell is set to resolve links when changing folders (`set -P`, `alias cd='cd -P'`, tcsh), a relative path after `cd link/..` can point to a different folder than the one judged, so turn read-only auto-approval off for such servers (commands that change this setting always ask). Linux commands are judged as if the server's login shell is sh-like (bash, dash and so on). The app cannot tell when it is a shell that reads quotes and symbols differently, such as fish or csh: `'…\'` (a backslash right before the closing single quote), which means something else in fish, asks, but not every difference is covered, so turn auto-approval off for servers whose login shell is not sh-like as well. `awk` is automatic only in simple forms: a `/pattern/` or a comparison, `print` and `printf`, counts and sums (`c[$1]++`, `s+=$2`), and `for (k in c)` going over an array once. Anything else asks even when harmless, such as `if`, counting `for` loops, `while`, `gsub`, `split` and user functions. `printf` widths may have up to three digits (`%-10s`, `%.2f`), and any argument starting with `-` after the program asks. `jq` is automatic only for lookups such as fields, `select`, `map` and building arrays or objects; `as` variables, `reduce`, `foreach`, `walk`, assignments (`.a = 1`, `|=`) and expressions that keep multiplying the size of a value ask. So does mixing something that yields many values with another part of the input in one expression, string or object (`{name: .name, image: .containers[].image}`; `.containers[] | {image}` and `select(any(.tags[]; . == "web"))` are automatic), a regular expression with lookaround, a `gsub` that can match an empty string (`gsub(" *"; "")`) or whose replacement is anything but literal text and named groups (`gsub("x"; now | todate)`), and any argument starting with `-` that is not a known option. Multiplication is automatic only when one side is a number of at most four digits (`.a*100`). The growth check is an estimate, so it cannot rule out high memory use on very large files. Output widths over three digits in `printf`, `date`, `stat`, `numfmt`, `nl`, `diff --line-format` and similar commands ask as well (`printf '%9999d'`). `docker` and `podman` `--format` templates are automatic only in simple forms such as `{{.Names}}`, `{{json .}}` and `{{range .IPAM.Config}}…{{end}}`; anything that can blow up the output, such as `pad`, variable assignments, nested `print` or a `printf` format taken from a label (`{{printf (.Label "x") 1}}`), `printf` widths adding up to more than 200 (number formats such as `%5d` count 16 times), `.MarshalJSON`, `range` or `join` in a `table` format, a `range` over a name list split by anything but a comma (or any width inside it) and an outer variable used in an inner `range`, asks. `du` only looks at sizes, so `du -sh /proc/*` is automatic, but `file /proc/kcore` asks. These commands also ask:

- commands longer than 200 characters, and multi-line commands (join several lookups with `;` or `&&`)
- commands whose arguments, not counting command names, add up to more than 100 letters and digits (140 in PowerShell)
- words longer than 80 characters, words with 24 or more letters and digits in a row, words that look encoded (full container IDs and UUIDs included), and addresses containing `user:password@`

**These checks only reduce how much can leave at once; they do not block it completely.** A value cut into short pieces or re-encoded with letters only can still carry a few dozen bytes per command, and sending it over several commands, or a little at a time in the numbers of a public IPv4 address, a port or a packet size, is not detected. Secrets printed in logs (for example an initial password in `/var/log/cloud-init-output.log`) are readable as logs — a file in `/var/log` whose name does not look like a log (`*.log`, `*_log`, `syslog`, `messages`, `secure`, `eve.json` and so on, also with a number, date or compression suffix) asks, but a search of the whole folder (`grep -r error /var/log`, `cat /var/log/app/*`) can still read such files. Under `/etc`, only files that do not hold secrets (`os-release`, `hosts`, `resolv.conf`, `sshd_config` and so on) are automatic; `/etc/apt/sources.list`, nginx and httpd settings, `logrotate.d`, `sysctl.conf` and `ssh_config` ask, because passwords or tokens can be written in their addresses and settings (the same goes for `sftp_read`). In PowerShell, the results of `Get-Command`, `Get-Module`, `Get-Website` and `Get-IISSite` can contain script bodies or IIS passwords, so expanding them with `ConvertTo-Csv` or `Format-List` is automatic only when you name the properties, as in `Select-Object Name, Source`. Turn auto-approve off when you work with an untrusted server and important ones at the same time.

These lookups ask too, because stored secrets can appear in their output: `docker` and `podman` lists whose `--format` uses `json` or the label, option or command-line columns (picking columns such as `{{.Name}}`, or leaving `--format` out, is automatic); the contents of files in `/etc/ssl/certs`, where some servers keep a certificate and its private key in one file (`ls` is automatic); `kubectl describe` of an ingress or a PV, which prints annotations and options as they are (`kubectl get` is automatic); `kubectl get` of anything but the built-in kinds (`pods`, `deploy`, `svc`, `ing.networking.k8s.io` and so on), because the server decides the columns of other kinds (OpenShift `oauthclients` shows the client secret); `dnf` and `yum` lookups that contact the repositories (`check-update`, `list`, `info`, `search`, `provides`, `yum repolist`), because an error prints the repository address together with any account in it (with `-C`, and for `list installed`, they are automatic); and `which` and `command -v` in a terminal tab, which can print the text of aliases and functions (they are automatic in `run_command`, and as `/usr/bin/which`).

Two common lookups stay automatic although a secret can appear in them: `kubectl describe` of a service, node or namespace prints its annotations as they are, and `docker compose ps`, `images` and `logs` print part or all of a value in the compose file when it holds an unescaped `$` (write `$$`). Do not put passwords there.

Dangerous commands always ask, whatever the setting, and commands that run automatically are still written to the audit log as "auto-approved (read-only)". Command runs and remote file reads get separate entries for the start and the end (completed, failed, cancelled or timed out), each with how it was approved.

---

## 11. Sign-in screen and per-account profiles

### 11.1 Setup (GitHub example)

1. Go to github.com/settings/developers → **OAuth Apps** → **New OAuth App**.
   - Application name: `Nubis` (any name works)
   - Homepage URL and Authorization callback URL: any address (for example `http://localhost`). Device Flow does not use them.
2. In the new app's settings, tick **Enable Device Flow** and copy the **Client ID**. You do not need a client secret.
3. In Nubis, open Settings → **Sign-in screen** → **GitHub**.
4. Enter the Client ID and the **allowed accounts** (GitHub login names, separated by commas). To allow a whole organization, enter its name under **GitHub Organization**.
5. Click **Test sign-in and save**. Enter the code shown on screen in your browser and approve it; the settings are then saved. They are saved only after a successful test sign-in, so a wrong setting cannot lock you out.
6. The sign-in screen appears the next time you start Nubis.

| Provider | Where to register | Values needed |
|---|---|---|
| GitHub | github.com/settings/developers → OAuth App, tick **Enable Device Flow** | Client ID |
| Google | Google Cloud console → Credentials → OAuth client ID, type **TVs and Limited Input devices** | Client ID · Client secret |
| Microsoft | Entra admin center → App registrations → Authentication → **Allow public client flows** | Application (client) ID, tenant (`organizations` or your company tenant) |

> **Tip** Click **Ask Claude** on the "Sign-in screen (SSO)" card of the getting-started guide, and Claude walks you through these steps, opening each screen as you go. You enter and save the values yourself.

### 11.2 How sign-in works

| Item | Behavior |
|---|---|
| Method | OAuth Device Flow: approve the on-screen code in your browser. You type your password only in the browser; Nubis never receives it |
| Token | Used only to identify the account and never stored |
| Allowed | Account names (case-insensitive), `@company.com` (a whole domain), GitHub Organization members |
| Stay signed in | In hours. 0 = sign in on every start (maximum 720) |
| Offline grace | In days. When the sign-in server cannot be reached, you can get in if your last sign-in is within this period (0 = blocked, maximum 30) |
| Records | The last sign-in is stored encrypted in `login.json`. Successful and failed sign-ins go to the audit log |

### 11.3 Per-account profiles

With sign-in turned on, each account keeps its own data in `%APPDATA%\Nubis\users\<provider>_<account ID>\`.

| Stored per account | Shared |
|---|---|
| Hosts, Vault, cloud profiles, Kubernetes clusters, known_hosts, Claude working folder, audit log, display settings (theme, font, SFTP and so on) | Language, sign-in screen settings, new-version notice settings (on/off, last check, skipped version), last sign-in record |

- When a different account signs in, it starts empty, and no account can see another's data.
- The account ID never changes (GitHub user number, Google `sub`, Microsoft `oid`), so renaming your account still opens the same profile.
- **Owner** = the account that set up sign-in. Data from before sign-in was turned on is handed over to the owner on their first sign-in. Only the owner can change the sign-in settings. If you turn sign-in off, Nubis keeps using the owner's profile.

### 11.4 Signing out, turning sign-in off, or getting locked out

- To sign out: Settings → Sign-in screen → **Sign out (sign in on next launch)** (shown while sign-in is on; any account can use it). Nubis deletes the sign-in record, closes all tabs and restarts. The next start needs an online sign-in, and offline grace is unavailable until you sign in again.
- To turn it off: Settings → Sign-in screen → **Off** → **Save (turn off sign-in)** (owner only).
- If a wrong setting keeps you out, open `%APPDATA%\Nubis\settings.json` in Notepad, change `"Provider"` inside `"Login"` to `"None"`, and save.

---

## 12. Settings reference

Settings are saved as soon as you change them. The buttons at the top of the page jump to a section. The **Claude** column shows whether the Claude panel can change the setting with `update_settings`.

### 12.1 Language

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Language | Chosen on first run | 한국어 / English. Takes effect after a restart (Nubis asks whether to restart). The Claude panel answers in the same language | No |
| Getting started → **Show the getting-started guide** | — | Opens the getting-started window again | — |
| New version notice | On | Once a day, after the window opens, asks GitHub for the latest release (anonymous, no user information sent). If it is newer, a toast appears and **New version x.y.z** shows under the version number at the bottom of the sidebar — click it to open the release notes or skip that version. Pre-releases are ignored, failures are silent. Applies to every account on this PC | No |

### 12.2 Default Vault account

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| SSH (Linux) · RDP (Windows) | Not set | **Select** / **Clear**. Used by every host without its own account ([7.3](#73-default-accounts-and-group-assignment)) | No |

### 12.3 Host list and tabs

Section name in the app: **Host list · Tabs**.

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Show Recent group | On | Hosts connected in the last 30 days at the top (favorites are always at the top) | Yes |
| Confirm before closing a connected tab | On | Prevents accidental closing with X, middle-click or `Ctrl+Shift+W`. Tabs with files still being edited over SFTP always ask | Yes |

### 12.4 Cloud auto sync

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Sync all when the app starts | Off | Syncs every cloud profile at startup | Yes |
| Sync periodically (minutes, 0 = off, min 5) | 0 | 5–1440 minutes. If some regions fail, nothing is removed in that run | Yes |

### 12.5 Terminal theme and font

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Terminal theme | Remote Dark | 9 dark and 2 light themes. Applies to open terminals immediately | Yes |
| Auto-adjust text contrast | On | Adjusts text colors that are too close to the background so they stay readable | Yes |
| Terminal font | Cascadia Mono | Shows the installed ones of Cascadia Mono/Code, D2Coding, JetBrains Mono, Fira Code, NanumGothicCoding, Consolas and Lucida Console. **Other font...** takes the name of any installed font | Yes (installed fonts only) |
| Font size | 14 | 9–28. `Ctrl+wheel` · `Ctrl+=` · `Ctrl+-` change one tab only (`Ctrl+0` resets) | Yes |

### 12.6 Terminal

Section name in the app: **Terminal** (the third terminal section). See [4](#4-ssh-terminal) for how the copy styles behave.

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Ctrl+C to copy · Ctrl+V to paste | On | Ctrl+C copies only when text is selected (otherwise it interrupts the running command). Same as Windows Terminal | Yes |
| Copy on select · right-click pastes | Off | Selecting text with the mouse copies it right away, and right-click always pastes. Same as PuTTY · mRemoteNG | Yes |
| Confirm multi-line paste | On | Prevents each pasted line from running immediately (right-click paste included) | With approval |

### 12.7 Syntax highlighting and performance

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Syntax highlighting: IP addresses · Numbers · Status keywords | All on | Adds color to output (status keywords: error·failed·denied red, warning·timeout yellow, ok·success·running green). Skips text the server already colored and full-screen programs such as vim and htop | Yes |
| Performance → Terminal GPU acceleration | Off | Turn on only for frequent heavy output; off saves about 70 MB of memory. Takes effect after a restart | Yes |

### 12.8 SSH

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Reconnect automatically when disconnected | Off | When the connection drops with an error: up to 5 tries at 2·4·8·16·32 s. Authentication failures, a clean exit such as `exit`, and rejected host keys are not retried | Yes |
| Confirm host key on first connection | Off | When on, the key of a server you have not seen before is shown in a confirmation prompt. When off, it is saved and you connect. **A changed key always triggers a warning, whatever this setting** | With approval |

### 12.9 SFTP

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Open SFTP panel automatically on SSH connect | On | Attaches the SFTP panel on the left after a successful sign-in | Yes |
| Follow terminal folder | On | Moves the panel to the terminal's current folder (read from the prompt, or OSC 7) | Yes |
| Open the folder in Explorer after downloading | On | Turn off to stop opening the folder after downloads | Yes |
| File editor | Windows default program | The program that opens files you double-click. **VS Code** finds Code.exe in one click; **Browse** picks any program | No |

### 12.10 Default ports

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| SSH · RDP | 22 · 3389 | The port for new hosts and cloud-synced hosts. If cloud hosts still use the old default, Nubis asks: **Change them too** or **Change default only** (ports set per host or per profile are kept) | Yes (with approval when it moves cloud hosts) |

### 12.11 Sign-in screen

See [chapter 11](#11-sign-in-screen-and-per-account-profiles). Settings are saved only after a successful test sign-in, only the owner can change them, and Claude cannot change them. **Sign out (sign in on next launch)** is here too.

### 12.12 Claude

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Run read-only commands without approval | Off | Skips the approval prompt only for read-only requests in `run_command`, `send_to_terminal` (at a shell prompt), `sftp_list`, `sftp_read`, `run_kubectl`, and `test_k8s_cluster` (an allow list; anything ambiguous still asks). The audit log is still written | Off only |

### 12.13 RDP

| Setting | Default | Behavior | Claude |
|---|---|---|---|
| Show server certificate warnings | On | When off, Nubis connects without a warning even to servers whose certificate cannot be verified (self-signed). Applies from the next connection | With approval |

### 12.14 Cloud credential file paths

These are not on the Settings page. Set them with **Change path** in each section of the Cloud page (the standard location is the default). They are applied as `AWS_CONFIG_FILE` for AWS, `GOOGLE_APPLICATION_CREDENTIALS` for GCP, `AZURE_CONFIG_DIR` for Azure and `OCI_CLI_CONFIG_FILE` for OCI. The CLI started by the Sign in button uses the same path, except that GCP, Tencent and OCI sign-in always save to the CLI's default location (the path applies to adding profiles and syncing only). Claude cannot change them.

### 12.15 kubectl path

Not on the Settings page either. The Kubernetes page shows where `kubectl` was found; if it is not found, copy the install command (`winget install Kubernetes.kubectl`) or pick `kubectl.exe` with **Set path...** ([16.1](#161-requirements)). Claude cannot change it.

---

## 13. Data files and security

### 13.1 Data locations

| Location | Contents |
|---|---|
| `%APPDATA%\Nubis\settings.json` | Language, sign-in screen and new-version notice settings (all settings when sign-in is not used). Plain text |
| `%APPDATA%\Nubis\login.json` | Last sign-in record (encrypted) |
| `%APPDATA%\Nubis\users\<account>\` | Per-account profiles (when sign-in is used) |
| `hosts.json` · `vault.json` · `cloud_profiles.json` · `known_hosts.json` | Hosts, Vault, cloud profiles, host keys (**whole file encrypted**) |
| `k8s_clusters.json` | Kubernetes clusters (**whole file encrypted**; each cluster's kubeconfig is encrypted once more inside) |
| `k8s-run\` (under `%LOCALAPPDATA%\Nubis\`, not the roaming data folder) | Decrypted kubeconfigs, only while a cluster tab or `kubectl` is running (readable only by your Windows account, deleted when closed) |
| `claude\` · `claude_audit.log` | Claude panel working folder and audit log (plain text, including the full commands; up to five rotated files `.1`–`.5` are kept) |
| `error.log` | Unexpected errors, and audit entries while `claude_audit.log` cannot be written (plain text) |
| `%LOCALAPPDATA%\Nubis\WebView2\` | Terminal view cache |

Set the `NUBIS_DATA_DIR` environment variable to use a different folder (for portable use or testing). Outside your user profile (for example `D:\Nubis`), Windows usually lets other users of the PC modify new folders, so Nubis protects that folder:

- A folder Nubis creates, or an existing one that holds nothing but Nubis files, is restricted to your Windows account (plus SYSTEM and Administrators). If other users could change it before that, Nubis records this in `%LOCALAPPDATA%\Nubis\data-dir-trust\` and distrusts the settings in the folder until the checks below are done. So that this carries over when you move the data folder, Nubis also checks once a `NUBIS_DATA_DIR` folder that already has contents when first used, and any other data folder (including the default location) opened after one that was open. Profiles of other sign-in accounts inside the same open data folder do not count as another folder. If another program has this record locked so Nubis cannot read it, that run treats the folder as not yet checked, and Nubis decides again at the next start. Another folder's record that Nubis has no permission to read is checked for only once; after that you are not asked again.
- A folder that also holds other files, a drive without permissions (FAT/exFAT USB), a removable drive or a network folder keeps its permissions; if other users can modify it, Nubis warns you at startup.
- Even without `NUBIS_DATA_DIR`, if you moved `%APPDATA%\Nubis` or a folder above it to a local disk outside your profile with a junction, Nubis leaves its permissions alone but gives the same startup warning and makes the settings check below. Folders redirected to the network are not affected.
- If other users could have changed `settings.json` (including the one in a sign-in profile), Nubis checks that the settings that start programs or skip confirmations (SFTP editor, kubectl path, cloud credential paths, read-only auto-approve, RDP certificate warning, host-key prompt, multi-line paste confirmation, default Vault accounts, sign-in settings) were saved by Nubis under your Windows account. Values it cannot confirm are shown in full at startup (with the real path when a path contains `..` and the like), and you are asked whether you chose them. Values too long to read are reverted without asking. **No** goes back to the values you last saved, or to the defaults if there are none. Files saved by older versions carry no mark, so you may be asked once; in that case the sign-in settings and default Vault accounts cannot be judged and are left as they are. If the mark is removed in a folder this version has already saved to, these values are also compared with the ones you last saved. If it is missing in a folder that was moved, there is nothing to compare with, so Nubis asks about all of them, and **No** gives the defaults, with sign-in turned off.
- Limits: Nubis cannot tell when another user put back a whole `settings.json` that you saved earlier before you moved the folder, or when you copy files from another folder into one that Nubis has already been started with while it had contents, even just files Nubis made (unless yet another folder is found to have been open after that). Starting with an empty folder does not count: if you start Nubis with a new folder and then copy your files in, they are checked at the next start. But if the folder you copied from was only ever used by older versions, which kept no such record, Nubis cannot tell in the default location. When you move, copy the files before you start Nubis with the new folder, and use a folder only you can write to rather than one that stays open.
- If you move a restricted folder to another PC or reinstall Windows, your new account cannot open it and Nubis reports an error at startup. Open the folder's Properties → **Security** and give your current account Full control (the encrypted server list still cannot be decrypted).

If `settings.json` cannot be read (for example after a mistake while editing it by hand), Nubis starts with default settings and keeps the last good copy as `settings.json.last-good`. Comments and trailing commas are accepted.

### 13.2 Known Hosts

The **Known Hosts** sidebar page lists the host-key fingerprints of SSH servers you trust. If you reinstalled a server and its key changed, delete it here and connect again (Nubis asks first, because the key seen on the next connection is trusted as new). Keys you rejected stay marked `REJECTED` and are never trusted automatically.

### 13.3 Security model

| Protection | Details |
|---|---|
| Encryption at rest | Whole data files are encrypted with Windows DPAPI (current user, AES-256). Server names, IPs and account names are hidden too, and the files open only on this PC under this Windows account. Passwords and keys are encrypted once more inside |
| Copying to another PC | Cannot be decrypted. The original is kept as `*.corrupt-<date>` and Nubis starts empty |
| Sign-in screen | Only allowed accounts can open the app, and each account's data is kept separate |
| Claude panel | Account-file reads, DPAPI decryption commands and settings-file edits are blocked; remote changes require approval and are audit-logged |
| Import | Passwords and keys are never imported from any source |
| Host keys | A changed key always triggers a warning |
| Kubernetes | Each cluster's credentials are encrypted separately, and decrypted only into a temporary file while in use ([16.7](#167-security)) |

**Limits** — the sign-in screen and per-account profiles are a door into the app and a separation inside the app's screens. Encryption works per Windows account, so it cannot stop another program running under the same Windows account from decrypting the files directly. If several people share one PC, give each of them their own Windows account.

### 13.4 Backup and moving

- Same PC, same Windows account: copy the whole `%APPDATA%\Nubis` folder.
- Another PC: encrypted files cannot be decrypted there. On the new PC, add your cloud profiles again and sync, and re-enter your Vault accounts.

---

## 14. Keyboard shortcuts

**Anywhere** (these also work while a terminal has focus unless noted)

| Shortcut | Action |
|---|---|
| `Ctrl+K` (`Ctrl+Shift+K` in a terminal) | Command palette — hosts, open tabs and actions |
| `Ctrl+F` | Host search box (not in a terminal, where it goes to the shell) |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Next / previous tab (past either end: Hosts) |
| `Ctrl+1~8` · `Ctrl+9` | That tab · last tab |
| `Ctrl+Shift+W` · middle-click (tab) | Close the tab (asks if connected) |
| `Ctrl+Shift+R` | Reopen the last closed tab (up to 10 remembered) |
| `Ctrl+Shift+T` | New local PowerShell tab |
| `Ctrl+Shift+A` | Open or close the Claude panel |

**Command palette**

| Key | Action |
|---|---|
| Type | Space-separated words must all match. With nothing typed: recent hosts, open tabs, actions, favorites |
| `↑` `↓` · `PageUp` `PageDown` | Move |
| `Enter` | Connect to the host · switch to the tab · run the action |
| `Shift+Enter` (or `Alt+Enter`) | Connect via public IP |
| `Ctrl+Enter` | Edit the host |
| `Esc` | Close |

Actions: New host · Import hosts · New PowerShell tab · Reopen closed tab · Open/Close Claude panel · Sync all clouds · Cloud / Kubernetes / Vault / Known Hosts / Settings page. Kubernetes clusters are listed too; `Enter` opens the cluster tab.

**Host list**

| Shortcut | Action |
|---|---|
| `↑` `↓` · `Tab` / `Shift+Tab` (search box) | Move the outline one row · one card |
| `Enter` · `F2` | Connect · edit the outlined host |
| `Esc` (search box) | Clear the search (when it is empty, clear the host selection) |
| `Tab` to a group header · `Enter` / `←` `→` · `↑` `↓` | Collapse or expand the group · move between headers |
| `Ctrl+N` | New host |
| `Ctrl+click` · `Shift+click` (card) · `Ctrl+A` | Select several hosts · a range · every visible host → bulk edit |
| `Delete` | Delete the selected hosts (after confirming) |
| `Ctrl+S` · `Esc` | Save · close the host editor |

**Terminal**

| Shortcut | Action |
|---|---|
| `Ctrl+C` / `Ctrl+V` | Copy (when selected) / paste — Windows Terminal style, on by default |
| `Ctrl+Shift+C` / `Ctrl+Shift+V` · `Shift+Insert` | Copy / paste (always) |
| Right-click | Copy if selected, otherwise paste. With **Copy on select** on: selecting copies, right-click always pastes |
| `Ctrl+Shift+F` | Find in output → `Enter` · `Shift+Enter` · `Esc` |
| `Ctrl+wheel` · `Ctrl+=` · `Ctrl+-` · `Ctrl+0` | Font size (this tab only) |
| `Enter` (disconnected tab) | Reconnect |

**SFTP panel**

| Shortcut | Action |
|---|---|
| `Enter` | Open a folder · edit a file (path box: go to the typed path) |
| `Esc` (path box) | Put back the current folder |
| `Backspace` · `F5` | Up · refresh |
| `F2` · `Delete` | Rename · delete |
| `Ctrl+H` | Show or hide hidden files |

**Import window** — `Ctrl+F` search, `Space` check or uncheck a row ([9.3](#93-preview)).

**Approval prompt** — `Esc` rejects. `PageUp` `PageDown` · `Home` `End` scroll a long request.

**Tab right-click menu** — Reconnect · New tab to same host · New PowerShell tab (local tabs) · Full screen (RDP) · End Claude screen control (RDP, while allowed) · Stop Claude's input (RDP, while Claude is typing) · Rename tab... · Edit Host · View side by side on the right (or Swap sides · Stop side-by-side view on a paired tab) · Close · Close other tabs · Close tabs to the right · Reconnect all disconnected tabs · Close all disconnected tabs · Reopen closed tab. Drag tabs to reorder them; when they overflow, scroll with the wheel or use ▾ (**Show all tabs**) for the full list.

---

## 15. Troubleshooting

| Symptom | What to check |
|---|---|
| The host list is empty | Whether you signed in with a different account (per-account profiles; the sign-in section of Settings shows the current profile). Whether you ran an older version |
| `Ctrl+K` no longer jumps to the search box | `Ctrl+K` now opens the command palette, where you can search hosts too. `Ctrl+F` goes to the host search box |
| "Could not read the settings file" | The file was copied from another PC or is damaged. The original is kept as `*.corrupt-<date>` |
| Warning that the host key changed | If you reinstalled the server, delete the key in Known Hosts and connect again. If not, it may be a man-in-the-middle attack — do not connect |
| The SFTP panel does not follow the terminal folder | Customized prompts that show neither the path nor `[user@host folder]`, or that shorten the path (fish, powerline, starship), cannot be read — enable OSC 7 ([5.1](#51-browsing)). Use the terminal icon button in the panel |
| Files starting with `.` are missing in SFTP | Hidden files were turned off — press `Ctrl+H` in the panel |
| An edited file is not uploaded | Check the status line at the bottom of the panel. You may have chosen "No" because the server file changed, or you may lack permission. Save again to retry |
| An import finds fewer servers than expected | Open the warnings panel in the preview. Check the filters, and for AD the options (servers only, disabled computers, recent sign-in days) |
| Claude's `run_command` says the server needs additional authentication | The server asks for an OTP. Open an SSH tab to it, finish signing in, and ask again — the command then runs over that tab |
| Claude panel says "claude not found" | Run `npm install -g @anthropic-ai/claude-code`, then press Enter in the panel (it looks again) |
| Claude looks at the wrong tab | The tab you are viewing is sent with each question. Switch tabs, then send a new message |
| Cloud sync fails | Sign in again with that CLI (the section's Sign in button) and check the credential file path. Ask Claude "cloud sync isn't working" and it will check the status |
| A server deleted in the cloud is still listed | It is removed after it is missing from two complete syncs in a row ([8.3](#83-sync-rules)) |
| Sign-in screen says no OAuth app matches the Client ID | Check the Client ID for typos and that Enable Device Flow is ticked in the GitHub app |
| A wrong sign-in setting locks you out | See [11.4](#114-signing-out-turning-sign-in-off-or-getting-locked-out) |
| Certificate warning right after an RDP connection | In environments with self-signed certificates, turn off the certificate warning in Settings → RDP |

---

## 16. Kubernetes

The **Kubernetes** page in the sidebar (between Cloud and Vault) keeps your Kubernetes clusters. Each cluster's credentials (kubeconfig) are stored separately: Nubis cuts the kubeconfig down to a standalone one that contains only that cluster, encrypts it with Windows DPAPI and saves it in `k8s_clusters.json` (the whole file is encrypted as well). One cluster's token never mixes with another's.

### 16.1 Requirements

| Item | Details |
|---|---|
| kubectl | Required. The page shows the path where `kubectl` was found. If it is not found, **Copy install command** copies `winget install Kubernetes.kubectl`, or pick `kubectl.exe` with **Set path...** |
| EKS (AWS) | AWS CLI (`winget install Amazon.AWSCLI`) |
| GKE (GCP) | `gke-gcloud-auth-plugin` (`gcloud components install gke-gcloud-auth-plugin`) and Application Default Credentials (`gcloud auth application-default login` or `GOOGLE_APPLICATION_CREDENTIALS`) — the `gcloud auth login` account is not used |
| AKS (Azure) | `kubelogin` (`winget install Microsoft.Azure.Kubelogin`) for clusters that use Microsoft Entra (AAD) sign-in; it signs in to the profile's tenant. Clusters with local accounts need nothing more |
| OKE (OCI) | OCI CLI (`pip install oci-cli`) |
| TKE (Tencent) | Nothing more |

If a cluster needs a command that is not on this PC, its row shows a warning badge with install instructions.

### 16.2 Importing a kubeconfig

**Import kubeconfig** reads contexts from one of these:

- `~/.kube/config` — or the files in the `KUBECONFIG` environment variable when it is set (several files are merged the way kubectl does: when names clash, the earlier file wins)
- **File...** — a kubeconfig file you choose
- **Paste** — kubeconfig YAML pasted into the box

Pick the contexts to import (optionally with a group). Each selected context is saved separately with only that cluster's credentials. Certificates and tokens (including `tokenFile`) that the kubeconfig points to by file path are read and stored inline, so the cluster keeps working if those files move; a pasted kubeconfig that points to files must be imported from a file instead. Security-sensitive settings such as `tokenFile`, `proxy-url`, and `insecure-skip-tls-verify` trigger a confirmation prompt during import. The original file is never changed. Contexts you have already imported are marked **Exists**; when the same context and API server was imported directly (not from a cloud profile), it is marked **Exists · credentials can be refreshed** and can be ticked to replace only its credentials (token / certificates) with the new kubeconfig — the name, group, default namespace and favorite stay. Exec / auth-provider commands, files, and environment variables are confirmed as usual. Variables that can change which program or code runs (such as `PATH`, `PYTHON*`, `CLOUDSDK_PYTHON_ARGS`, `NODE_OPTIONS` or `AWS_PAGER`) are rejected, and so are values with characters that a batch file such as `gcloud.cmd` could expand into a command; the others are shown with their values, and only values that look secret are hidden. Variables that point to an authentication tool's config file or folder (such as `AWS_CONFIG_FILE` or `AZURE_CONFIG_DIR`) come with a warning that those settings can run other commands. A user name and password inside an API server or proxy address (including a proxy in an exec environment variable) are shown as `***`, and they are also masked in kubectl output and error messages that Nubis shows or returns to Claude; the saved kubeconfig is not changed. If it is unclear which part of an address is the host (for example a `\` before the `@`), a server or proxy address is shown as `***` altogether. kubectl that you run yourself in a cluster tab's terminal prints its output and errors unmasked. A context's namespace becomes the cluster's default namespace.

### 16.3 Finding clusters in the cloud

**Find in cloud** looks for clusters with the cloud profiles you added on the Cloud page ([8](#8-importing-cloud-servers)), using read-only lookup APIs. It first opens a list of your profiles so you choose which ones to search:

- Each row shows the provider, the profile, whether cluster sync is on and how many clusters it has. Profiles that already have cluster sync on are checked; the first time (none on yet) every profile is checked, since you don't know yet which accounts have clusters. **Select all** / **Clear all** are above the list.
- You never pick a region: every region where the account can have clusters is checked automatically (AWS and Tencent: all available regions; GCP: all locations of the project; Azure: the whole subscription; OCI: all subscribed regions and compartments).
- Checked profiles are searched and get cluster sync turned on, so their clusters update with every sync from then on. Unchecked profiles get cluster sync turned off; their existing cluster cards stay unless you tick **Remove the clusters of unselected profiles from the list** — then you are asked to confirm with the number of clusters before they are removed (only from Nubis; the clusters themselves are not affected).

| Cloud | Clusters | Authentication |
|---|---|---|
| AWS | EKS | exec plugin `aws eks get-token`, with `AWS_PROFILE` set to the profile |
| GCP | GKE | exec plugin `gke-gcloud-auth-plugin --use_application_default_credentials` (ADC, the same credentials the sync uses). Clusters reachable only through the DNS endpoint are supported |
| Azure | AKS | Microsoft Entra (AAD) clusters: exec plugin `kubelogin` (Azure CLI sign-in, pinned to the profile's tenant). Local-account clusters: the kubeconfig Azure returns (certificates and token included) is stored encrypted |
| OCI | OKE | exec plugin `oci ce cluster generate-token` with `--profile` (and `--auth security_token` for session profiles) |
| Tencent | TKE | The kubeconfig Tencent Cloud returns (certificates and token included) is stored encrypted |

If a cluster you imported yourself has the same API server address, no separate cloud entry is created for it.

### 16.4 Sync rules

Profiles picked in **Find in cloud** update their clusters together with that profile's server sync from then on (on demand, at startup or periodically — [12.4](#124-cloud-auto-sync)).

| Item | Behavior |
|---|---|
| Partial failure | If some lookups fail, **nothing is removed in that sync** |
| Permission denied | Clusters in regions denied by permissions are kept |
| One cluster fails | If one cluster's kubeconfig cannot be fetched, only that cluster is kept as it was; the rest of the sync is applied |
| Removed clusters | A cluster is removed only after it is missing from **two syncs in a row** |
| Your changes | A name or default namespace you changed is kept |

### 16.5 The Kubernetes page

Clusters are grouped as **Added manually** and one group per cloud profile (`[AWS] <profile>` and so on). Each row shows an authentication badge (`kubeconfig` · `aws` · `gcloud` · `azure` · `oci` · `exec`), the server version and, when something is missing, a warning badge.

| Action | Behavior |
|---|---|
| Open (double-click · `Enter`) | Opens the cluster tab ([16.6](#166-cluster-tab)) |
| Test connection | Shows the server version and checks `kubectl auth can-i list pods` |
| More → Rename (`F2`) | Renames the cluster in Nubis |
| More → Default namespace | The namespace the tab starts in (empty = the kubeconfig's value, or `default`) |
| More → Group | Moves the cluster to a group |
| More → Export kubeconfig... | Saves this cluster's kubeconfig to a file. The file is **not encrypted** (it holds tokens and client keys), and Nubis warns you before saving |
| More → Delete (`Delete`) | Removes the cluster and its saved credentials from Nubis (after confirming). The cluster itself is not affected. A cluster found in the cloud may come back on the next sync |

### 16.6 Cluster tab

Opening a cluster opens a tab with two parts.

- **Left: resource panel** — **Pods** · **Deploy** · **Svc** · **Nodes**, a namespace picker (including **All namespaces**), **Find by name**, auto refresh every 5 seconds (click to turn it off or on; it pauses while the window is minimized or the tab is hidden) and `F5` to refresh. If a list is too large to load, the panel says so and stops auto refresh — pick a namespace to narrow it.
- **Right: kubectl terminal** — a PowerShell whose `KUBECONFIG` is this cluster, so `kubectl`, `k9s` and `helm` all point at it.

| Resource | Actions |
|---|---|
| Pod | Double-click or `Enter`: shell tab (`kubectl exec -it`, bash or sh when bash is missing). Right-click: **Open shell** · **View logs** (`logs -f --tail=500`; a submenu when the pod has several containers) · **Previous container logs** (also a submenu when there are several containers) · **Port forward...** · describe · **View YAML** · **Copy name** · **Delete** (after confirming; a pod managed by a controller is created again) |
| Deployment | **Port forward...** · describe · **View YAML** · **Restart** (`rollout restart`, after confirming) |
| Service | **Port forward...** · describe · **View YAML** |
| Node | describe · **View YAML** |

describe and YAML run in the terminal on the right, but only while it shows a prompt; otherwise the command is copied to the clipboard instead. Closing a shell or log tab ends `kubectl` and its child processes. A closed cluster tab can be reopened with `Ctrl+Shift+R`, and clusters and the **Kubernetes page** also appear in the command palette (`Ctrl+K`).

**Port forwarding** — right-click a pod, deployment or service and choose **Port forward...**. The window lists the ports the resource declares (container ports, or the service's ports with their target port); pick one or type a remote port. The local port starts as the same number, or the next free one if it is taken (ports of enabled SSH forwards in open SSH tabs are skipped too), and you can change it. SSH port forwarding will not open a port that a running Kubernetes forward holds. Nubis runs `kubectl port-forward --address 127.0.0.1` without a shell, so the port opens on **127.0.0.1 only** — other PCs on your network cannot use it. Open forwards appear above the terminal as `127.0.0.1:8080 → svc/web:80` with a status dot (connecting · connected · ended), and buttons to **copy the local address**, **open in browser** (shown for web-looking ports such as 80, 8080 or a port named `http`), **stop**, and — once a forward has ended, for example because the pod restarted — **restart** or **remove from list**. Closing the cluster tab stops every forward and deletes their temporary kubeconfigs, and `kubectl` cannot outlive Nubis even if it crashes. Claude can open one with `k8s_port_forward` (`list` · `start` · `stop`); `start` opens a port on your PC, so it needs your approval and is audit-logged.

### 16.7 Security

| Protection | Details |
|---|---|
| Storage | Each cluster's kubeconfig is encrypted separately with DPAPI, inside `k8s_clusters.json`, which is encrypted as a whole |
| While in use | The decrypted kubeconfig is a temporary file under `k8s-run\` in `%LOCALAPPDATA%\Nubis\` (this PC only — never the roaming `%APPDATA%` folder), readable only by your Windows account, and exists only while a cluster tab is open or `kubectl` is running. It is deleted when they close; files left behind by a crash are cleaned up at the next start |
| Running kubectl | Nubis starts `kubectl` directly, without a shell. Claude's `run_kubectl` refuses `--kubeconfig`, `--context`, `--cluster`, `--user`, `-s`/`--server`, `--token`, `--as` and similar options, so saved credentials cannot be sent to another server or swapped for another kubeconfig |
| Port forwarding | Binds only to 127.0.0.1. Each forward has its own temporary kubeconfig that is deleted when it stops, and its `kubectl` is in a kill-on-close job object, so it ends with Nubis even after a crash |
| Claude panel | Reading `k8s_clusters.json` and `k8s-run` is blocked by the deny rules (a second safety net). `run_kubectl` and `k8s_port_forward start` need approval and are audit-logged ([10.3](#103-approval-and-logging)) |
| Export | An exported kubeconfig is a plain, unencrypted file — keep it somewhere safe |
