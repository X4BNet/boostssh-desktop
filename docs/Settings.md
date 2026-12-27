# Desktop settings

Open **Settings** from the launcher. The fixed window is wider than a connection editor, with the same tab appearance as the terminal. Each page scrolls independently when the available screen height is small. **Save** and **Cancel** remain at the bottom.

- **General** controls separate windows or tabs, compact tab labels, disconnect confirmation, the app theme and Windows PowerToys search.
- **Terminal** provides six color schemes, the eight fonts bundled with Android plus the system monospace font, font size, margins, SSH terminal type, UTF-8 or ISO-8859-1 encoding, Backspace and bell behavior. The preview updates without changing a connection. Font notices are available on this page.
- **Security** contains the post-quantum SSH requirement and app PIN controls.
- **SSH agent** contains the Windows agent, WSL access, key selections, application rules and setup commands. These permissions are stored on this PC. The page's **Apply agent changes** button applies its changes immediately. The window's **Save** button also saves unapplied agent changes.
- **Sync & backup** contains Google Drive sign-in, recovery and encrypted file import/export.
- **AI assistants** contains the optional local assistant integration.

**Logs** is available directly from the launcher.

Terminal color schemes, font choice, margins, terminal type, encoding, Backspace and bell choice use the same synced preference fields as Android. Font size remains local to this desktop. Desktop **Visual flash** corresponds to Android's vibration bell option.

Saving applies appearance, margins, Backspace and bell changes to open terminals. Terminal type and encoding take effect on new SSH connections. Telnet also supports the encoding choice. Local shells and Mosh retain UTF-8 and their actual PTY terminal type.

Cancel discards appearance and general option drafts. Actions that apply immediately, such as PIN changes, agent application rules, Drive sign-in or file import, retain their existing confirmation flows.
