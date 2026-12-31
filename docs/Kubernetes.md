# Kubernetes on Windows and Linux

## Before connecting

1. Install kubectl using the upstream instructions for [Windows](https://kubernetes.io/docs/tasks/tools/install-kubectl-windows/) or [Linux](https://kubernetes.io/docs/tasks/tools/install-kubectl-linux/). Put its containing directory on PATH. Windows also checks the current registered user and system PATH, including WinGet's command links. On Linux, restart BoostSSH, including any background tray instance, if PATH changed.
2. In a new terminal run `kubectl version --client -o json`. Use a client compatible with the server's [version skew policy](https://kubernetes.io/releases/version-skew-policy/). A terminal alias or a command only available inside WSL does not provide a native Windows executable.
3. For **Quick query → Helm releases** and **Helm history**, install the [Helm CLI](https://helm.sh/docs/intro/install/) on PATH too. The workspace's Applications page uses the packaged Helm library.
4. Select **Kubernetes…** beside Saved connections or **Manage… → Kubernetes…**. Choose **Import kubeconfig…** for a trusted file, or **Set up…** for context selection, paste or manual entry. Review the server, credentials, access route and namespace. Choose **Save** to keep the profile in your address book.
5. Select **Open workspace** for the cluster browser. For a text snapshot over the same direct or SSH route, select **Pods → Run query**. Open **Info…** for the installed client and server versions.

If kubectl is missing when you open a connection, BoostSSH shows an installation page with instructions for Windows, Ubuntu Desktop, other Linux and macOS. The operating system is selected automatically; you can change it to view another guide. Use **Copy command** to copy the installation command, or **Open official guide** for alternative installation methods. The macOS instructions cover kubectl; published BoostSSH Desktop builds target Windows and Linux.

After installing, open a new terminal and run `kubectl version --client --output=json`. Choose **Check again** in BoostSSH to verify the local client without contacting the cluster. Once it succeeds, choose **Continue to connection**. **Back** returns to your profile with its unsaved selections intact. On Windows, newly registered PATH folders are checked immediately, and command links are resolved to their installed executable. On Linux, fully exit BoostSSH, including its background tray instance, and reopen it if PATH changed. Installing into a directory already on the inherited PATH can be detected immediately on either platform.

BoostSSH does not download or install CLI tools. It resolves fixed native executable names using absolute PATH directories. A running Windows process's PATH takes precedence over newly registered user and system entries. Use trusted installation directories. Only the selected cluster's settings apply to the operation. Arbitrary kubeconfig credential programs, inherited kubeconfig contexts and Helm plugins are disabled.

## Profiles and access

- Use a bearer token, a client certificate with its key or a configured OpenID Connect provider. An OIDC login requires your provider to allow the desktop redirect. Keep a recoverable copy of your original config.
- The trusted CA and server identity apply on both direct and SSH routes. Leave verification enabled. A manual verification exception removes server authentication and should not be used with a production cluster.
- For an API reachable only through a bastion, first save the SSH connection, including any jump hosts, in BoostSSH. Use the Kubernetes API address as seen from the SSH server. Select that SSH connection under **Access route**. Verify its fingerprint through a trusted channel. The SSH server must allow forwarding. The workspace preserves the upstream API authority through the loopback tunnel. A missing route requires a new selection.
- Auto detects the server using its version endpoint. If access to the endpoint is restricted, select a compatible API version. The packaged API engine and your PATH client are versioned independently.

## Sync and passphrases

Update both clients before syncing Kubernetes profiles. Select the same personal vault under **Sync** on both devices, or transfer an encrypted address book backup. Earlier clients can reject records they do not recognize.

Existing personal profiles move into the encrypted address book with their original IDs. Unlock each older passphrase-protected profile once on its original device to migrate it. Wait for sync to finish before retiring the old installation. Use **Sync** to review conflicting changes. Deleting a synced profile removes it from other devices on their next sync. It leaves the original kubeconfig file and the cluster intact.

BoostSSH saves the usable kubeconfig settings, including the server, CA, client credentials, available contexts, namespace, API version preference, groups and SSH route. Local paths, executable authentication plugins, sign-in sessions and history stay out of the portable configuration. Sign in to OIDC on each device. Install kubectl on each desktop. If a jump host is missing, restore it or explicitly choose another route.

An encrypted private key needs its **private key passphrase**. A separate **profile passphrase** protects credentials and alternate contexts inside the vault. You may need both. The profile passphrase is never synced. The [BoostSSH protection format](../contracts/formats/kubernetes/README.md#passphrase-protection) is specific to BoostSSH. Each client prepares credentials for its own Kubernetes client after unlock.

Select a saved cluster to open its workspace. Right-click for **Edit**, **Connection icon**, **Duplicate** or **Delete**. A duplicate gets a new ID when you save it. To publish a copy, go to **Manage → Shared connections**, select the collection and review the profile and its dependencies. Credentials are excluded by default. Protection binds the encrypted payload to its original profile ID, so a protected payload cannot be published unchanged under a new ID.

## Everyday use

**Overview** groups workloads by the selected namespace. Nodes and namespaces are cluster-wide. Each count opens the matching resource list. A **+** beside a count means that the result is partial. Finished pods are excluded from active readiness. Failed pods still count toward the items to review. Choose a warning to inspect the affected object or **View events** for the full list. CPU and memory readings come from the Kubernetes metrics API. **Open metrics** uses a Prometheus service and requires service proxy access.

**Resources** lists the kinds the API exposes, including custom resources. Use **Pin** for frequently used kinds. Type in the filter to narrow loaded rows by name, namespace or label. To limit the query on the server, open **Selectors**, enter a label or field selector and choose **Apply selectors**. Narrow the selection if the list reaches 2,000 objects.

Choose **Columns** to show readiness, restarts, CPU, memory, node or labels. CPU and memory are snapshots for pods and nodes when the metrics API is accessible. Click a heading to sort and click again to reverse the order. **Save view** keeps the namespace, kind, columns, selectors, text filter and sort order together under **History**. **Watch** follows changes to resources.

Select a row and choose **Details**, press Enter or double-click to inspect YAML, events, related objects and permissions. Expand the ownership tree under **Related resources** to trace owners and dependents. Permissions and scan limits may restrict the tree. Use **History** for bookmarks, recent objects and operation outcomes.

Select **Save view** to keep the current kind, API version, namespace, selectors, filter and sort order together. Open it from **History → Saved views**. To look for a name across kinds, enter at least two characters and select **Find across kinds…**. The search checks metadata for up to 20 pages per kind and displays the first 200 matches. Restricted kinds can produce partial results.

Under **History → Local workspace**, enter a name and select **Save a copy** to keep a separate set of views, drafts and bookmarks for this context and server. If a second window changes the original, use **Load / reload** to read its changes, or save your local state as another copy. Close open tools before switching copies.

**Pods** expose per-container logs, interactive exec and attach, one-shot commands, remote files and TCP forwarding. Some file actions require utilities inside the container. Workloads expose logs across matching pods. Service and pod forwards listen locally. Close a forward to stop it.

### Terminal windows and tabs

**kubectl…**, **Terminal…**, **Attach…**, **Run in terminal…**, **Logs…** and **Workload logs…** open in the same terminal windows as SSH on Windows and Linux. Each opens separately by default. Turn on **Open connections as tabs** in Settings to group sessions automatically. To put the first tool from a new workspace in a particular window, choose **+** in that window, then open the cluster from the launcher.

Drag a tab to reorder it or drop it into another window. **Ctrl+Tab** switches tabs, **Ctrl+Shift+D** detaches the current tab and **Ctrl+Shift+W** closes it. Right-click or press **Shift+F10** for the session menu. **Info…** shows the cluster context, server and route. In a container shell, **Files**, **Ports…** and **Logs…** use that pod. Review a snippet before sending it. The kubectl console accepts one supported command at a time.

Log tabs are read-only. Use **Ctrl+Shift+C** to copy selected output, **Page Up** to read earlier lines and **Latest** to return to the live stream. **Pause display** holds the view while collection continues. **Log options** includes the container selection, timestamps, previous logs, line wrapping, ANSI colors and export. Stop the stream before changing sources.

Closing the workspace leaves its terminal tabs running. Use **Show Kubernetes workspace** in a tab's menu to return. If the workspace is closed, closing its last tab releases the cluster connection. Closing a terminal stops that session. Moving it keeps the stream connected.

Use **Sessions…** to review running tools and transfers, return to a window or stop an operation. Review past activity before starting a transfer again. For pod and node debugging, choose an image preset or enter a trusted image. Check the requested privileges and the target before confirming. Use **Clean up debug pods…** to review and remove tracked temporary pods.

If the desktop window process crashes while the broker stays alive, unlock BoostSSH to resume active container terminals and forwards. BoostSSH restores the most recent window and tab placement received for each running container terminal. Previous terminal output is not replayed. Reopen logs, kubectl consoles, local shells and watches, check any interrupted transfer and verify the state of a pending change before retrying. Locking the app or removing the profile closes the corresponding sessions.

**kubectl…** opens a broker-managed command console. Type `help` for supported commands. Use Tab for completion and the arrow keys for history. It accepts a restricted subset of kubectl commands, including entry into interactive container sessions. The broker runs the installed client. The console never receives the stored kubeconfig.

For local pipelines, right-click in the kubectl console and choose **Open local Bash…**. This needs Git Bash from Git for Windows in its standard installation directory or `/bin/bash` on Linux. Try `kubectl get pods | head`. BoostSSH asks before sharing the result of each supported query with the shell. Check the command, cluster and namespace. Use the main console for interactive exec and attach. Arbitrary kubectl flags, plugins and changes through this bridge are disabled.

Bash runs locally with your operating system permissions. It starts in your user folder with a temporary home directory, a minimal environment and no saved Bash history. It can read local files and write output wherever your account has access. Only run trusted commands. Save files you want to keep outside the temporary home.

### Applications

**Applications** exposes Helm releases and GitOps resources when authorized. Review the exact chart, release and namespace before installing, upgrading, rolling back or uninstalling. Argo CD and Flux require their respective controllers.

**Changes** can affect running services. In the manifest editor, use **Outline** to jump to a particular document in a multi-document YAML file. Inspect the current target and review the preview before confirming a change. If an operation is interrupted, refresh server state and check history before trying again. Never infer success or failure from a lost connection. An interactive command can change the cluster immediately.

## Build and test

Install the .NET SDK from `global.json`, Python 3.11+, Git and Go 1.26+ with the build prerequisites for the target OS. CI uses Go 1.27.4. The desktop build fetches a specific [engine source revision](https://github.com/X4BNet/android-boostssh-kubernetes/tree/68eff8a3df7a2cea54870711f8eee4133fde110a) at build time. Its original code is covered by the [engine GPL license](https://github.com/X4BNet/android-boostssh-kubernetes/blob/196e3f3/README.md#license). Its versioned client-go and Helm libraries are independent of the kubectl executable.

Run from the desktop repository root. Set the RID to `win-x64`, `win-arm64` (build only) or `linux-x64`.

```text
python -B native/kubernetes/package.py win-x64 artifacts/kubernetes/win-x64
dotnet build src/BoostSSH/BoostSSH.csproj -p:KubeEngineDirectory=ABSOLUTE_PATH_TO_ENGINE_DIRECTORY
dotnet test tests/BoostSSH.Kubernetes.Tests
dotnet test tests/BoostSSH.Tests --filter FullyQualifiedName~Kubernetes
```

Use the normal publish scripts to prepare distribution builds. Windows embeds the workers in the standalone executable. MSIX stages them inside the package. Linux archives preserve executable permissions beside the launcher. The broker checks the selected worker against its build-time hash. The [IPC description](../native/kubernetes/PROTOCOL.md) documents the shared engine calls.

Tests use synthetic profiles and loopback fixtures. Install the Python packages used by CI, including Paramiko, before running the SSH tunnel tests. Linux CI runs the [disposable integration suite](../native/kubernetes/integration/README.md) against a fresh Kubernetes 1.37 control plane. It checks the packaged engine's ConfigMap changes, ownership metadata, watch events, stale review handling and Helm lifecycle. Run it locally on Linux x64 or WSL with `python3 -B native/kubernetes/integration/run.py` after publishing the Linux build.

For release qualification, additionally verify all four engine versions against disposable clusters. Include restricted users, an SSH-only API, expiring OIDC credentials, interrupted writes, a replaced pod mid-transfer, controller reconciliation and a Helm release changed after review. Exercise both Windows package types and a Linux desktop. A source build without the engine property can run the PATH-based quick queries only.
