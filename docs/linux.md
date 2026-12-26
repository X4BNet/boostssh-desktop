# Linux x64 preview

The Linux build opens local UTF-8 terminal captures in a read-only Avalonia window. It uses BoostSSH’s terminal engine, scrollback and selection controls. Choose **Open capture…**, select a raw ANSI capture up to 2 MiB, then scroll through the output. Select text and press **Ctrl+Shift+C** to copy it. Capture bytes go directly to the terminal parser. For a line break that also returns to the first column, use CRLF.

The preview never opens a connection or runs a command from the capture. It does not load saved profiles, Google Drive credentials or encrypted BoostSSH transcripts. Live sessions still depend on Windows profile protection, worker supervision, libssh socket integration and ConPTY. Windows and Linux currently have different capabilities.

## Run the CI artifact

On an x86-64 Linux desktop with X11 or XWayland, download the **BoostSSH-linux-x64-preview** artifact from a successful **Linux desktop preview** run. Unzip the GitHub artifact first. The inner archive retains executable permissions and includes the .NET 10.0.16 runtime and its license notices.

```bash
mkdir -p boostssh-preview
tar -xzf BoostSSH-linux-x64-preview.tar.gz -C boostssh-preview
./boostssh-preview/BoostSSH
```

To try it without a personal log, create a short sample and open it from the viewer.

```bash
printf '\033[1;33mBuild complete\033[0m\r\nAll checks passed.\r\n' > example.ansi
```

## Build and verify

Use the .NET 10 SDK, Python 3, Bash, tar and gzip from the repository root. The workflow targets Ubuntu 24.04 x64. The following packages provide the fonts, windowing libraries and virtual display for tests.

```bash
sudo apt-get update
sudo apt-get install -y --no-install-recommends \
  xvfb xauth fonts-dejavu-core libfontconfig1 libice6 libsm6 \
  libx11-6 libx11-xcb1 libxext6 libxi6 libxrandr2 libxrender1 libxcursor1
python3 -B contracts/check.py --pinned
dotnet test tests/BoostSSH.Terminal.Tests -c Release
dotnet test tests/BoostSSH.Sync.Tests -c Release
bash scripts/Publish-Linux.sh
timeout 60s xvfb-run -a ./artifacts/linux-x64/BoostSSH --smoke-test
```

The [workflow](../.github/workflows/linux.yml) runs the smoke test on the extracted archive. It opens the actual Avalonia window, renders the terminal, checks the welcome text and verifies that no profile directory was created. The terminal and sync tests run separately with synthetic data. The archive is written to `artifacts/BoostSSH-linux-x64-preview.tar.gz`.
