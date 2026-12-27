# BoostSSH Windows design guide

Open [BoostSSH-Windows.html](BoostSSH-Windows.html) locally in a browser. The self-contained guide uses sample profiles and makes no network requests. Download the file to view its interactive examples from GitHub. Changes in the example last until you reload the page. The [Windows preview](../README.md) uses Avalonia controls and stores your preferences on the PC.

## Try the guide

1. Enter `sam@build.example:70000` in Quick connect. Check that the message names the problem and leaves the host editable.
2. Collapse **Development**. Search for `api` and press Enter to open the matching connection. The title shows `ssh://developer@api.example.test`. Press Escape, then **Clear**. The group folds again.
3. Expand the group and select the profile. Choose **Edit**, leave Name blank, change the hostname and save. The row uses the new hostname. Select **Most used** to order each group by saved opens.
4. Click **Connect** on the Build host row. Compare its nonstandard port with the default SSH port omitted from the first row. Test the light and dark themes.
5. Focus the terminal example and press **Shift+F10**, or right-click the terminal or a tab. Choose **Detach**, then **Move back to tabs**. Use **All tabs** to switch sessions and **+** to add a connection to that window.
6. Under **Settings**, enable compact tabs. Add tabs until space runs short. The Application server tab can shrink to its server symbol. Build host has no icon, so its name stays visible. Test both close preferences.
7. Use the final checklist in the Windows app for keyboard navigation, Narrator, display scaling, tab dragging and scrollbar clearance.

## Applying the guide

Keep the short path to a terminal. The launcher starts with SSH, focuses the host field and leaves saving optional. Keep one yellow primary action for the current task. The Android logo uses amber `#FFC107`. Its primary action color is `#FFE24C` with ink `#073642`. A selected row has a leading bar and an accessible selection state. Focus uses an independent outline.

Preserve automation IDs when moving controls. Extend [WindowTests](../tests/BoostSSH.Tests/WindowTests.cs) and the [FlaUI harness](../tests/BoostSSH.UiTests/Program.cs) when changing the launcher or terminal.

| Surface | Windows implementation | What to check |
| --- | --- | --- |
| Quick connect | [Launcher](../src/BoostSSH/Launcher.cs) · `Protocol`, `Host`, `Connect`, `SaveQuick` | Keep the label visible. Yellow emphasis moves from Quick connect to the focused saved row’s Connect button. |
| Groups and search | [Launcher](../src/BoostSSH/Launcher.cs) · `Search`, `ClearSearch`, `Sort`, `Connections`, `Group-<id>`, `Group-ungrouped` | Show group names and counts when at least one connection belongs to a group. Align the title with the hostname and its leading emoji with the connection icon. Center the chevron in both orientations. Left and Right fold and expand a heading. Search across names, groups, login, host and jump routes. Down and Enter skip headers when selecting a match. |
| Saved row | [Row controls](../src/BoostSSH/LauncherControls.cs) · `Profile-<id>`, `Connect-<id>`, `NewProfile`, `Edit`, `More`, `Delete` | Connect opens that row directly. Reserve 16 DIP beyond the button for scrollbar clearance. Right-click or Shift+F10 opens the row menu. Delete stays last. |
| Secondary destinations | [Launcher menus](../src/BoostSSH/LauncherControls.cs) · `Manage`, `Sync`, `Settings`, `Logs` | Manage opens identities, groups, snippets, port forwards, shared connections and Kubernetes. Sync, Settings and Logs are at the upper right in Android order. |
| Terminal | [Terminal context menu](../src/BoostSSH/TerminalCommands.cs) | Keep the terminal directly under the title bar. Right-click the terminal or a tab, or press Shift+F10 for session actions. Ctrl+Shift+N opens the launcher in the Windows app. |
| Tab strip | [Title bar](../src/BoostSSH/SessionTabs.cs) · `TabStrip`, `AllTabs`, `NewTab`, `CompactTabs` | Show the strip only in grouped windows. Shrink inactive tabs only when compact mode is enabled and the saved connection has an icon. Preserve names for assistive technology, tooltips and All tabs. Always keep the active label, close target, window controls and a draggable gap. |
| Disconnect | [Launcher](../src/BoostSSH/Launcher.cs) · `Tabs`, `AskBeforeClosing` | Start in separate windows and ask before disconnecting. Cancel takes default focus in the question. Preserve the immediate-disconnect preference. |

## Connection names and addresses

The [profile editor](../src/BoostSSH/Editors.cs) leaves Name optional. Keep the saved nickname separate from its display fallback. An unnamed connection follows changes to its hostname. A user-entered nickname stays unchanged, even when it matches the old hostname.

Use the [shared address formatter](../src/BoostSSH/ConnectionAddress.cs) in the row and terminal. Examples include `ssh://developer@api.example.test`, `ssh://engineer@builder.example.test:2222` and `telnet://192.0.2.5`. A local shell displays its command. Show jump hosts in route order. Keep the full destination available in tooltips and accessible names when the row is narrow.

Windows remembers collapsed groups and sort order locally. Filtering temporarily expands matching groups. Clearing the search restores the previous folds. **Most used** counts explicit saved opens on this PC. Quick connections and recovered sessions leave those counts alone. See the [grouping tests](../tests/BoostSSH.Tests/LauncherGroupingTests.cs) and [menu tests](../tests/BoostSSH.Tests/LauncherMenuTests.cs).

## Terminal commands

The context menu acts on the terminal or tab you opened it from. It starts with **Copy**, **Select all** and **Paste**. **Run snippet…**, **Files** and **Ports…** follow, with files and port forwarding available for SSH. The last group contains **Detach**, **Move to window…** and **Close session**. Use the arrow keys to navigate and Escape to dismiss the menu.

The Windows app keeps **Ctrl+Shift+N** for the launcher and **Ctrl+Shift+T** for a new tab. Browsers may reserve these shortcuts. Use the example’s **+** button to try adding a tab. Closing a session asks for **Disconnect** or **Cancel** unless immediate disconnect is enabled in Settings.

## Shared groups

SSH and Kubernetes entries share personal group headings, counts and search.
Kubernetes entries use **Open** to show the selected local profile. Its **Groups**
section offers the same catalog as the SSH editor and allows multiple memberships.
Group definitions can sync; kubeconfig, credentials and cluster memberships stay
on the device.

## Connection icons

Use the [default server symbol](../assets/drawable/ic_connection_server.xml) for the default saved profile. The launcher and its tab share the saved artwork. Selecting **None** without a badge leaves the tab labelled at every width. In the guide, try **More → Connection icon…** to switch between the default symbol and None.

In the [editor](../src/BoostSSH/Editors.cs), put the current symbol and **Icon…** beside the connection name. The saved row menu also offers **Connection icon…**. The [builder](../src/BoostSSH/ConnectionIconPicker.cs) pairs every symbol with text. A pale fill and border show the selected tile. Keep solid yellow for Save. Changing the symbol or emoji updates the preview in place.

Verify that typing a word reveals labelled results and disables Save until a badge is chosen or the field is cleared. Check a transparent image on light and dark surfaces. Try **None** with and without a badge, then **Reset** and **Cancel**. The profile must retain its original icon on cancellation. [UI tests](../tests/BoostSSH.Tests/ConnectionIconTests.cs) cover working copies and [search tests](../tests/BoostSSH.Tests/ConnectionIconSearchTests.cs) cover the offline picker.

The visual specimens use suggested controls and strings. See the [feature map](Parity.md) for implementation status and remaining platform checks.
