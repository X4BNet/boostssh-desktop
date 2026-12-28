# Using BoostSSH on Windows

This guide covers Windows 10 from version 1809 and Windows 11 on x64. Download `BoostSSH-win-x64.exe`, `BoostSSH-notices.zip` and `SHA256SUMS` from the same [release](https://github.com/X4BNet/boostssh-desktop/releases) or [build from source](../README.md#build-on-windows).

In the download directory, run this PowerShell command and compare the hash with the line for `BoostSSH-win-x64.exe` in `SHA256SUMS`.

```powershell
Get-FileHash .\BoostSSH-win-x64.exe -Algorithm SHA256
```

To try a new build, finish your sessions and choose **Exit** in the launcher first. The existing process can otherwise reopen the earlier build for the same profile.

## Open a session

1. Launch the EXE. Type `user@host`, `host:2222` or `user@[IPv6]:2222` and press Enter. **Save…** keeps an address. Sessions open in separate windows by default.
2. Compare a new SSH fingerprint with a trusted source. **Save** remembers it in the address book. **Once** applies to this connection. A changed key blocks the connection.
3. The connection log shows progress through the network, host key and authentication steps, including jump hosts. It clears when the shell opens. If connecting fails, choose **Copy log** to keep the diagnostic steps.
4. Minimize a window to keep it running. Closing asks before disconnecting by default. Settings also offers immediate disconnection. **Exit** shuts down the client.
5. Right-click a terminal or its tab to copy, paste, run a snippet, move the session or close it. For SSH, **Files** opens SFTP and **Ports…** manages local listeners. **Local forwards…** in the profile editor saves rules with the connection. Review the checked ports before connecting. Listeners bind to 127.0.0.1 and close with the SSH connection. Sync alone never opens ports.

### SSH agent and saved credentials

Open **Settings → SSH agent…** to choose keys for Windows OpenSSH or WSL, manage application rules and open a trusted PowerShell window. To forward a separate set of keys through a connection, edit it and choose **Forward SSH keys…**. Choose BoostSSH identities, the Windows OpenSSH service or an agent in a specific WSL distribution. All permissions start off. See the [setup and approval guide](Agent.md#forward-keys-to-one-remote-terminal).

When editing a saved identity, leave a saved field alone to keep its value. Use the replacement or removal actions to change it. Windows keeps saved login secrets in a separate process. See [credential handling](Agent.md#how-the-desktop-handles-a-login) for the boundaries.

### Saved connections

Leave the name blank to use the hostname, even after you edit the host. Each row shows the destination, such as `ssh://dev@host` or `ssh://dev@host:2222`. Select **Connect** on that row to start a session. The window title uses the same destination. The window icon follows the active connection, including any emoji.

You can keep editing after a background sync. Saving preserves changes to other connections and to icons or forwards you left alone. If someone changed or removed the same connection, your draft stays open. Choose **Save as copy** to keep both versions, or reopen the connection to review the latest details.

Set **Group** in the editor to organize connections. Click a group heading to collapse or expand its connections. Use Left and Right on a selected heading to close or open it. Collapse and expand preferences stay on this PC. Group assignments travel with the saved connection. Searching reveals matching groups and clearing the search restores the previous view.

Search by name, group, login, host or jump route. Press Enter on a unique search result, Down to focus the list, or Escape to clear the search. Choose **Most used** to sort by how often you open saved connections on this PC. The sort order and counts stay local. With a connection selected, use **More** or Shift+F10 to see its commands. **Manage…** opens identities, groups, snippets, port forwards, shared connections and Kubernetes. **Sync**, **Settings** and **Logs** sit at the top right.

### Session tabs

Choose **Settings → Open connections as tabs** for automatic grouping. To combine existing windows, drag a terminal by its title bar onto the title bar or top edge of another terminal. Release when the yellow hint appears. The tabs move together, with the same session active. Press Escape to cancel, or right-click a tab and choose **Move to window** for a list of destinations.

When a window has multiple sessions, its title bar contains the tabs. Drag a tab to reorder it, onto another window to join it, or outside the window to detach it. Use **All tabs** at the left to select a session by name and destination. The mouse wheel scrolls the strip.

**Settings → Show only icons on inactive tabs when space is tight** is off by default. When on, inactive tabs shrink to the same icon shown in Saved connections. The default server symbol stays the same when you move a tab. Tabs with **None** and no emoji keep their labels. The selected tab keeps its label and close button. Hover for the full name and destination. Widening the window restores labels automatically.

| Shortcut | Action |
| --- | --- |
| Ctrl+Shift+T or **+** | Open the launcher for one new tab in this window. Cancel the target in the launcher footer to return to your default. |
| Ctrl+Tab or Ctrl+Shift+Tab | Cycle forward or backward, including offscreen tabs. |
| Shift+F10 or the Menu key | Open the terminal context menu, including when a remote application captures right-clicks. |
| Ctrl+Shift+D or **Detach** in the context menu | Move the active tab to a separate window. |
| Ctrl+Shift+N | Open the launcher using the normal window preference. |
| Ctrl+Shift+W | Close the active session. You can also middle-click a tab or use its close button. |

On a touchscreen, tap an editable field or the terminal to request the Windows touch keyboard. Windows decides whether to open it based on the device and keyboard settings. The terminal adjusts to the space above a docked keyboard.

For a local terminal choose Local and enter `powershell` or `cmd`. Bash requires Git for Windows at the standard Program Files location. Telnet sends data in clear text. Mosh requires a compatible server and a direct UDP route. See [native dependencies](../native/README.md) for restrictions and third-party sources.

## Build a connection icon

Choose **Icon…** beside **Name** in the connection editor. For a saved connection select **More → Connection icon…**. Kubernetes connections have their own icon action.

1. Choose a symbol or **Add image…**. Pick **None** for just an emoji or to hide the icon.
2. Type a name such as `star` or `test tube` and choose a result. You can also paste one emoji. Search works offline in the current locale and English. The twelve most recently saved emoji stay on this device.
3. Check the preview and select **Save**. In the connection editor, save the connection as well. **Clear** removes the badge. **Reset** restores Server or Kubernetes and clears the badge.

The image picker accepts files up to 8 MiB and 16,384 pixels per side. For formats without native subsampling Windows limits decoded images to 32 megapixels. The saved image fits a transparent 64 × 64 PNG. Only the resulting PNG and badge travel in the personal icon preference. Windows bundles [Noto Color Emoji](../src/BoostSSH/Fonts/README.md) for every badge in the Android catalog. This includes country and subdivision flags, skin tones, keycaps and joined sequences. Windows renders each complete sequence at the font’s native resolution before reducing it to fit the icon. Synced icons use the new rendering automatically. The saved Unicode text stays the same.

## Move between the portable EXE and the Microsoft Store app

The portable EXE uses `%LOCALAPPDATA%\BoostSSH`. A Microsoft Store installation uses its own `LocalState\BoostSSH` directory under the package family. Each has its own address book, local settings, SSH agent permissions and running sessions. Updating the Store app keeps the same profile. Back up anything you want to keep before resetting or uninstalling it.

To move saved connections, choose one of these options.

- **Encrypted file.** In the original app, choose **Settings → Encrypted backup files → Export…**. Save the file outside the app’s data directory and choose a file passphrase. In the other app, use **Settings → Encrypted backup files → Import…**, enter that passphrase and confirm the merge. Keep the original profile until you have checked the result. Importing a file does not turn on Drive sync.
- **Google Drive.** If the original app is already syncing, choose **Sync** there and wait for completion. In the other app, sign in with the same account, select the existing vault and enter its personal recovery key. See [Drive recovery](#sharing-configuration-with-android) below.

Review agent permissions separately in each app. Local recordings and device-specific settings stay in the original profile. [Kubernetes profiles](Kubernetes.md#sync-and-passphrases) travel with the encrypted address book. Unlock older protected profiles in the original installation first. Avoid copying a live profile database between installations. An absolute `BOOSTSSH_DATA_DIR` overrides both defaults, so use separate directories for isolated tests.

## Sharing configuration with Android

You can use local profiles without a Google account. SQLite values use Windows DPAPI protection for the current user. Use an encrypted export to move data between Windows accounts.

Current official Windows releases and previews include Google sign-in. BoostSSH uses your browser to connect to its private Google Drive app data folder. You can leave Drive for desktop uninstalled.

If **Sync paused** says Google Drive sign-in is unavailable in this build, download a [release or preview with Drive support](https://github.com/X4BNet/boostssh-desktop/releases). Finish active sessions and choose **Exit** in the old launcher. Replace the portable EXE, keep your existing profile, then open the new EXE and choose **Sync**.

On Android, open **Google Drive sync**, check the account and choose **Sync now**. Wait for the latest backup to complete before recovering it on Windows. For important data, also keep a separate encrypted file backup.

1. Choose **Sync** or **Settings → Connect Google Drive…** to open Google sign-in. Leave that BoostSSH window open until the browser confirms receipt. If the browser reports a refused connection, close the old tab, cancel the attempt in BoostSSH and start a fresh sign-in.
2. In the browser select the same account as on Android. In **Recover configuration**, select your existing vault. On the phone open **Google Drive sync → Recovery → Personal recovery key**. Enter this key in BoostSSH on Windows. If the vault is missing, cancel and check the account and project before creating anything.
3. For a new vault, retain the recovery code separately. Team operations request additional Drive access. Review dependencies, startup snippets and credentials before publication.
4. Confirm **Synced at** and check your saved connections. Choose **Sync** to review conflicts. A file passphrase, a personal recovery key and the app PIN are separate.

To check the link, change a test connection’s icon on Windows, choose **Sync**, then tap **Sync now** on Android. Restore the old icon on the phone and sync both devices again. You can check this without opening an SSH session.

You can keep opening connections, editing profiles, working with shared collections and transferring encrypted backups while Drive syncs. Windows saves your edits locally first. Edits made during an upload go into the next sync. If two devices changed the same record, choose **Sync** to review the versions. A connection that depends on a disputed login or route stays unavailable until you resolve it.

Recovery waits for the current personal vault transfer to finish. Signing out cancels pending Drive requests and keeps your local records.

### Transfer an encrypted file

For a one-time copy, open **Google Drive sync → Backup settings → Local backup files** on Android. Choose a file passphrase and **Export encrypted file**. Transfer it privately. Saved credentials can be included.

Open **Settings → Encrypted backup files → Import…** on Windows. Select the file, enter its passphrase and check the merged connections. File import leaves Drive sync off if it was off before. Keep the original until you have checked the result.

If the merge would use a login already saved on this PC for a different destination, BoostSSH asks you to approve that destination separately. Declining cancels the entire import. Locking BoostSSH or closing its desktop while approval is pending also cancels the import.

See [sync formats and limitations](../src/BoostSSH.Sync/README.md) for conflict handling, storage and team restrictions.

## Kubernetes

Choose **Kubernetes…** beside Saved connections or **Manage… → Kubernetes**. Install kubectl on PATH before connecting. See [Kubernetes workspaces](Kubernetes.md) for profile setup, access routes and client requirements.

## Where session state lives

The standalone EXE runs a supervisor and an Avalonia desktop. Each independent terminal runs in its own extracted NativeAOT worker. The supervisor verifies the worker's SHA-256 digest from the desktop build while holding the file open. Debug and managed development builds can start the same worker code from the main executable. The supervisor owns process lifetimes and layout metadata. Current-user pipes check process identities. Workers own the authenticated transport, terminal parser, scrollback, two 32 KiB circular byte buffers, SFTP, listeners and recording. Inactive tabs continue parsing without sending every frame. The desktop keeps tab controls for their lifetime and builds the terminal context menu on demand. A replacement desktop attaches to the same workers after a UI crash. Supervisor failure, a network loss, logoff or a worker crash can end sessions.

See the [feature map](../design/Parity.md) for the remaining differences from Android.
