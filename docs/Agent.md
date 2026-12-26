# Use BoostSSH keys with OpenSSH

The [Windows app](Windows.md) can sign SSH requests for other applications. Choose the keys separately for Windows, WSL and each remote SSH terminal. All three options start off. Your ordinary BoostSSH connections work with them off.

The broker keeps the private keys. Clients can list public keys and ask for signatures. **A client that can sign can act as you** wherever the key is accepted. The agent cannot verify the destination of a signing request. Give each client the smallest set of keys it needs.

## Set up Windows PowerShell

1. In **Manage… → Identities**, select an identity with a private key. To add one, enter a name and username, choose **Import key…**, enter the **Key passphrase** if encrypted, then **Save**.
2. Open **Settings → SSH agent…** and check **Use the Windows agent**. Check the fingerprints and select the keys this PC may use.
3. Keep **Ask about unknown applications** for the first test. Choose **Apply** and confirm. The setup buttons appear after you apply the changes.
4. Choose **Windows setup…** and copy the command into the PowerShell window where you use OpenSSH. This sets `SSH_AUTH_SOCK` for that shell and its children. It leaves the Windows OpenSSH service and your PowerShell profile unchanged.
5. Run `ssh-add -l` and approve the expected list request. Check the fingerprints against the selected keys. Connect with `ssh username@hostname`, replacing the username and host. Check the server's host key and approve only the signing request you expect.

Keep BoostSSH open and unlocked. To stop serving Windows clients, clear **Use the Windows agent** and choose **Apply**. If an identity changes, including through sync, review the new fingerprint and reapply your choices. Agent permissions stay on this PC.

### Keep the agent available after closing windows

By default, closing the last window exits BoostSSH. To keep the Windows or WSL agent running, check **Keep the agent in the notification area after closing all windows** under **Settings → SSH agent…** and choose **Apply**. Check for the BoostSSH icon near the Windows clock or under hidden icons. If the notification area is unavailable, keep a window open.

Click the icon to reopen BoostSSH. An approval request can also reopen the launcher. If you have an app PIN, right-click the icon and choose **Lock BoostSSH** to suspend access. The usual one-minute background lock still applies. Unlock BoostSSH before retrying a request. To stop the agent and close BoostSSH, use **Exit BoostSSH** on the icon or **Exit** in the launcher. Your disconnect confirmation setting still applies to running sessions.

The agent reads supported OpenSSH and PEM keys, including PKCS#8. It supports Ed25519, ECDSA P-256, P-384 and P-521, and RSA with SHA-256 or SHA-512. Password-only identities cannot sign. Manage keys in BoostSSH. Commands that add, remove or modify keys through the agent are refused.

## Decide which applications can use the agent

A prompt distinguishes **List keys** from **Sign**. For a signature, check the fingerprint. The tree marks the immediate client as **Requester**. BoostSSH suggests the closest recognized AI tool first, then an application above common command wrappers. Select a node to review the executable path and process ID. For example, if a code editor launches PowerShell and then `ssh.exe`, check the editor as well as the SSH client.

- Choose **Allow once** or **Deny** for one request. Closing or ignoring the prompt denies it after at most 90 seconds.
- To save a rule, select the scope in the tree and check **Remember this decision on this PC**. **Allow and remember** covers that client and operation under the chosen group. Signing approvals also match the key fingerprint. An executable update can require a fresh decision.
- **Block and remember** blocks the requester or the selected parent and its children. A block takes precedence over an approval. WSL and incomplete launch histories cannot be remembered.

Open **Application rules…** to change the policy. **Allow app…** and **Block app…** select an executable. Check **Include children when adding an application** only if the rule should cover other programs it starts. Manual allowances are broader than a remembered approval. To revoke a rule, select it and choose **Remove**. Choose **Save**, then **Apply**.

| Mode | What happens to an unknown request |
| --- | --- |
| Ask about unknown applications | Shows the process tree unless the client belongs to a trusted shell. |
| Allow listed applications only | Denies requests without a matching approval. |
| Allow applications except blocked ones | Allows clients with a complete launch history or a trusted shell. Rejects WSL. |
| Skip application checks, keep explicit blocks | Allows any client that passes the enabled restrictions and blocks. This includes WSL if enabled. |

### Trusted shell

Choose **Open trusted shell** and confirm to launch Windows PowerShell with the agent already set up. Windows tracks this shell and its children in a job object. In prompt mode, programs in this job can use the selected keys without another prompt. Explicit blocks still apply. Only run programs you trust in that window.

For tighter access, check **Require a trusted shell opened by BoostSSH** under **Application rules…** and use prompt mode. This excludes WSL. Applying settings or locking BoostSSH revokes the existing shell's trust, even if the PowerShell window remains open. Open a fresh trusted shell to restore access.

### AI tools and sandboxes

**Block Codex and its children** covers recognized Codex processes, including runs outside a sandbox. **Block recognized AI tools and their children** covers a wider set. **Block recognized Codex sandboxes** uses known sandbox process names and restricted Codex clients. **Block restricted and AppContainer clients** applies more broadly. Each restriction excludes WSL.

Windows identifies the process connected to the pipe. Parent processes, package identities and executable names help explain how it started. A wrapper can exit, an application can delegate to an existing service, and a sandbox can be unrecognized. These checks cannot prove who initiated a command. AI, Codex and descendant blocks also reject incomplete histories outside a trusted shell. For sensitive keys, keep the agent off or use a dedicated trusted shell and avoid granting access to a general-purpose tool.

## Set up WSL

Use a Linux shell such as Bash with Windows interop, `/usr/bin/python3`, `/usr/bin/wslpath` and the Linux OpenSSH client available. The distro must be able to run the Windows BoostSSH executable. You can enable WSL independently of the Windows agent.

1. In **Settings → SSH agent…**, choose **Allow requests from WSL** and select a separate key set. In **Application rules…**, use **Ask about unknown applications**. If you need trusted-shell, AI or sandbox restrictions, leave WSL off.
2. **Apply**, confirm, then choose **Set up WSL…**. Paste the displayed command into your WSL shell. Repeat for a new shell. Generate a fresh command if you move the Windows executable.
3. Run the following in WSL. Approve the expected request in Windows and compare the fingerprints.

```sh
test -S "$SSH_AUTH_SOCK" && ssh-add -l
```

The [helper](../assets/agent/boostssh-agent.py) creates a temporary Unix socket for your Linux user. It sends requests through Windows interop without opening a TCP port or editing shell startup files. Windows verifies the relay. Treat the Linux user ID, process ID and path reported by WSL as hints. In prompt mode, approve each request separately. Disable **Allow requests from WSL** and **Apply** to revoke access.

**Verification status.** Windows OpenSSH and WSL 1 OpenSSH have authenticated to a local test server through the agent endpoints with a disposable key. WSL 2 is unverified. To check it, run `wsl.exe --list --verbose` in PowerShell and open a distribution listed as version 2. Follow the steps above. Use a test account that accepts only the selected test key. Check that denying the sign request prevents login, then retry and approve it. Clear the WSL option and apply it. A new `ssh-add -l` in the same Linux shell should no longer return the agent's keys.

## Use saved connections as OpenSSH aliases

Choose **Aliases…** for Windows or **WSL aliases…** for WSL. Select direct SSH connections that use enabled identities and choose **Export…**. The list previews the alias for each host. Copy the displayed command for the first selected connection. To use another alias, replace the final word with its name. WSL aliases assume drives are mounted under `/mnt`.

Each export creates a separate OpenSSH config and public key files. It sets `IdentitiesOnly yes` and `ForwardAgent no`. OpenSSH maintains its own host key checks. Existing SSH configuration stays untouched. The exported files contain usernames and hosts. Delete old copies and export again after changes. Jump routes are excluded.

## Forward keys to one remote terminal

Save a username on the connection before enabling forwarding. This permission is independent of the local agent, application rules and the key you use to log in. **Only forward keys to a server you trust.** While the terminal is open, a process with access to its forwarded socket can request signatures without a local application prompt.

1. Edit the SSH connection and choose **Forward SSH keys…**.
2. Choose **Selected keys** and check the fingerprints. **All available private keys** includes eligible personal identities and, for a shared connection, identities from that collection. It can include newly added keys the next time you connect.
3. Choose **Use selection**, save the connection and confirm the destination. Connect to the final SSH server. If its SSH service permits agent forwarding, run `ssh-add -l` there and compare the list with your selection.
4. To revoke forwarding, set the connection to **Off** and save. Reconnect after changing the selection. A running agent cannot gain a newly selected key.

Forwarding applies to the final SSH terminal. It is unavailable on jump-only hops, Mosh sessions and file-only connections. A missing selected key requires review. Changing the destination or login requires a new grant. Forwarding permission stays on this device. Locking BoostSSH or recovering the desktop ends the active forwarding grant. Reconnect to start forwarding again.

## How Windows handles a login

The headless supervisor hosts the credential broker in a separate process from the windows. It owns the protected profile, Drive authorization, shared credentials and saved Kubernetes configurations. The window receives display data, including usernames, hostnames, snippets and indicators for saved fields. New values you type or import pass through the window. The broker never fills the editor with a stored password, private key or key passphrase.

The broker and the desktop establish a private control pipe and check the peer process. A connection request returns a random, single-use ticket. It expires after 30 seconds and is tied to one connection attempt and address book revision. A changed profile, lock or lost desktop invalidates outstanding tickets. The supervisor consumes a ticket before starting a worker and resolves saved destinations and jump hosts from its own profile.

Each trusted worker owns one live transport. After host verification the broker signs login requests for the authorized key and username. If the server uses password authentication, the worker can receive that hop's password once on its private pipe. The window gets connection status and terminal data. Session recovery reattaches the terminal without repeating the login or startup command.

These process boundaries limit normal data flow. The portable app runs under your own Windows account. It offers no isolation from malicious software with access to that account's files or process memory. The SSH agent settings apply to BoostSSH's agent only. Other agents, account credentials and private keys stored elsewhere have their own policies.
