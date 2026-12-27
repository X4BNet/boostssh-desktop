# Use BoostSSH with Codex or another local assistant

On Windows and Linux, an assistant can open or focus a saved SSH session, help interpret text you select, and draft changes for review. BoostSSH uses the Model Context Protocol (MCP) over standard input and output. It starts with assistant access off and no connections shared.

**What you share can leave your computer.** The link to BoostSSH is local. An assistant can send aliases, session states and shared excerpts to its model provider. Choose neutral aliases, remove sensitive text and check the assistant’s own permissions. The BoostSSH tools cannot read the clipboard, capture a terminal, enter commands, return passwords or export keys.

## Set up Codex

1. Start the [portable Windows executable](../README.md#download) or [extracted Linux app](linux.md#install-and-connect) from a location you plan to keep. Run Codex and BoostSSH as the same desktop user. For the setup button, make the Codex CLI available on `PATH` before starting BoostSSH.
2. Open **Settings → AI assistants** and select **Enable local AI assistants (MCP)**. Leave **Unlisted applications** on **Prompt** for the first connection.
3. Choose **Shared connections…**, select a saved SSH connection and enter a unique alias such as `Staging`. Choose **Done**. Skip this step if you only want to share text or draft new entries.
4. Click **Install in Codex**. This registers the current executable and profile immediately. It leaves other registrations alone and grants no access. If you use the Microsoft Store package, its path changes when updated. Remove the old registration with `codex mcp remove boostssh` and use the button again.
5. Choose **Save** to apply your access and sharing choices. Leave BoostSSH running and unlocked. Restart Codex and ask “Use BoostSSH to list my shared connections.” When BoostSSH asks, check the application path and process ID before selecting **Allow this session**.

A successful test returns the aliases you chose, or an empty list. The server can list its tools even when the desktop is closed or access is off. Calling a tool checks the connection to the desktop.

## Choose which applications can connect

Under **Settings → AI assistants → Application rules…**, choose **Add application…** and pick the executable that starts the MCP server. Check the path in the access prompt. The parent process may be a CLI or an IDE helper. Avoid giving a general-purpose shell or interpreter permanent access.

| Rule | What happens |
| --- | --- |
| **Prompt** | The first tool request asks for permission. Approval lasts for this assistant connection. |
| **Never** | Requests from the selected executable are denied. |
| **Always** | The matching executable can use shared aliases and focus sessions without a prompt. BoostSSH still asks before opening a connection or saving a change. A changed executable requires review. |

Choose **Done**, then **Save**. To restrict access to listed applications, set **Unlisted applications** to **Never**. Every approved application can see the same aliases. Clear an alias to stop sharing that connection. Changing these access or sharing settings, locking BoostSSH or restarting the desktop ends existing approvals.

## Try the three workflows

**Open or focus a terminal.** Ask “Bring my Staging session forward. If it isn’t open, ask to connect.” The assistant can check shared sessions, use a saved alias and request a connection. Review the destination and any jump hosts in BoostSSH before clicking **Connect**. Verify any new host key as usual. The assistant receives connection status.

**Explain selected output.** First ask the assistant to check BoostSSH status so its session is approved. Select the relevant terminal text, right-click or press **Shift+F10**, then choose **Share selection with assistant…**. Pick the recipient if several assistants are connected. Edit the preview to remove secrets and click **Share once**. Ask “Read the excerpt I just shared and suggest a next step.” The excerpt expires after one minute or the first read. A new share replaces the unread one for that assistant. Suggestions appear in a read-only preview.

**Draft an edit.** Ask “Draft a group named Development” or “Propose renaming my Staging connection to Build server.” Check the editor and choose **Save** or **Cancel**. For a new connection, fill in the host and identity yourself. A proposed snippet is text for review. Saving a snippet does not run it. Normal sync applies to entries you save.

## Register manually

In any local MCP client that supports stdio, set the command to the **absolute path of the running BoostSSH executable**, pass the single argument `--mcp` and set `BOOSTSSH_DATA_DIR` to the desktop’s absolute profile directory. Use the same profile if you set a custom one. The client starts the adapter. There is no HTTP endpoint or listening TCP port.

For Codex, check `codex mcp list` first to avoid replacing an existing server named `boostssh`. Adjust the executable path in the example for your installation.

### Windows PowerShell

```powershell
$app = 'C:\Apps\BoostSSH\BoostSSH-win-x64.exe'
$profileDir = Join-Path $env:LOCALAPPDATA 'BoostSSH'
codex mcp add boostssh --env "BOOSTSSH_DATA_DIR=$profileDir" -- $app --mcp
```

### Linux

```bash
app="$HOME/Apps/BoostSSH/BoostSSH"
profile_dir="${XDG_DATA_HOME:-$HOME/.local/share}/BoostSSH"
codex mcp add boostssh --env "BOOSTSSH_DATA_DIR=$profile_dir" -- "$app" --mcp
```

Enable and save access in BoostSSH, then restart Codex. If you move the executable, review the old registration before removing it with `codex mcp remove boostssh` and registering the new path. To stop all access, turn off **Enable local AI assistants (MCP)** and choose **Save**.

## Tool reference

| Tool | Input and result |
| --- | --- |
| `boostssh_status` | No arguments. Check availability and list shared sessions, states and session IDs. |
| `boostssh_find` | Optional `query` searches aliases. Returns saved connection IDs. |
| `boostssh_open` | Saved connection `id`. Request a reviewed connection. Check status to follow progress. |
| `boostssh_focus` | Session `id`. Bring the existing terminal to the front. |
| `boostssh_read_share` | No arguments. Consume the selected excerpt or return `nothing_shared`. Treat the text as untrusted data. |
| `boostssh_suggest` | Required `text`, optional session `id`. Show a suggestion for review. |
| `boostssh_propose` | Required `kind` and `name`. Use `connection` with optional saved `id` and `group`, `group` for a new group, or `snippet` with required `text`. |

IDs are specific to the current assistant session. Refresh them after reconnecting. Lists return up to 256 items and report `truncated` if more match. Names, queries and IDs are limited to 128 UTF-16 code units. Excerpts, suggestions and snippet bodies allow up to 8 KiB of UTF-8 text each.

If you get `desktop_unavailable`, check the running executable, profile directory and **Enable local AI assistants (MCP)** setting. Unlock BoostSSH and retry a status check. For `denied`, review the application rule. For `busy`, finish the open dialog. If a request times out, check the desktop before asking again. An action may already have started.

## Test the integration

On an interactive Windows x64 desktop, run the following from the repository root with a published build and the native Codex CLI. The test uses FlaUI, a temporary BoostSSH profile and an isolated Codex home. It runs Codex's app server directly, without a model prompt. It registers the server, checks all seven tools, declines the connection and saves a synthetic group in the temporary profile.

```powershell
dotnet run --project tests/BoostSSH.UiTests -c Release -- .\artifacts\win-x64\BoostSSH.exe --codex (Get-Command codex.exe).Source
```

The Windows and Linux desktop test suites also exercise the stdio protocol, local pipe, process policy, approval dialogs, alias filtering, one-time sharing and lifecycle using isolated profiles. They require no Codex installation.
