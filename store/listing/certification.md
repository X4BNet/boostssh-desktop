# Microsoft Store submission for Windows x64

## Restricted capability justification

BoostSSH is a packaged Win32 SSH client. It needs runFullTrust to run the .NET desktop UI, a credential broker and one worker per connection as the signed-in user. Named pipes support authentication and session recovery. Workers use libssh and Windows terminal APIs. Users can open local shells, select files for SFTP, share an SSH agent with Windows or WSL, and run optional kubectl or Helm queries. No administrator privileges or system service are required.

## Notes for certification

BoostSSH is a free SSH client. No BoostSSH login or subscription is required. Users supply their own remote servers. The hostnames in the screenshots are fictional.

1. Launch BoostSSH from Start. To try a local session without a server, select **Local** in Quick connect, type `cmd`, then choose **Connect**. Enter `echo Hello`, then `exit`. A managed device may restrict local shells.
2. For SSH, use a test server you control. Select **SSH**, enter the username and host in the form `user@host:port`, and choose **Connect**. Compare the host fingerprint with your server's fingerprint. Stop on a mismatch. Choose **Connect once** and sign in.
3. In the terminal, run `pwd`. Right-click and choose **Files** to browse the test account's directory over SFTP. Close the terminal and confirm disconnection if prompted.
4. In the launcher, open **Settings**, enable **Open connections as tabs**, then save. Open two connections and switch between tabs. Select **Exit** in the launcher when finished.

Local SSH agent access is optional and off by default. An approved trusted shell opens PowerShell. WSL integration requires a configured Linux distribution. Mosh requires a compatible server.

Open **Kubernetes…** next to Saved connections or use **Manage… → Kubernetes**. A trusted kubeconfig can be imported and reviewed without connecting. Cluster profiles stay on this device. The user must install kubectl on PATH before connecting. A missing client produces instructions. Quick Helm queries require helm on PATH. BoostSSH does not install either client. The signed desktop package includes version-matched BoostSSH Go workers for interactive workspaces. Verify read-only access with a disposable namespace. Changes require appropriate permissions and review.

## Maintainer checks before submission

- Use [the English listing](en-US.json) as Partner Center field values. Keep the base price free. Check that the support, privacy, license and versioned source links work while signed out. Include the corresponding source for the exact submitted package.
- If a reviewer needs a temporary test account, share it only through the **Credentials** section of Partner Center’s **Additional Testing Information**. Keep secrets out of the description, this file, the listing and screenshots.
- For a Drive-enabled build, verify recovery and sync between Windows and Android. Explain in private review notes that Google sign-in is optional and opens in the browser. The base listing makes no Drive claim.
- Complete the age rating and export review, check the publisher identity, and validate the installed package before certification.

## Refresh screenshots

Run this from the repository root in PowerShell on Windows. The [headless test](../../tests/BoostSSH.Tests/StoreListingTests.cs) renders the actual Avalonia controls with a temporary profile, sample terminal output and an offline cluster fixture. It never captures the host desktop or signs in to a server.

```powershell
$env:BOOSTSSH_LISTING_DIR = Join-Path $PWD 'artifacts/store-listing'
try {
    dotnet test tests/BoostSSH.Tests/BoostSSH.Tests.csproj -c Release --filter FullyQualifiedName~StoreListingTests
} finally {
    Remove-Item Env:BOOSTSSH_LISTING_DIR
}
```

Review the four PNGs in `artifacts/store-listing` against the shipping app. Use the order and captions in `en-US.json`. Follow the [Microsoft listing guidance](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/add-and-edit-store-listing-info) and [screenshot requirements](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/screenshots-and-images).
