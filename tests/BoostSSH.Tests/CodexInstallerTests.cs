using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BoostSSH.Tests;

public sealed class CodexInstallerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Profile = Path.GetFullPath("Profiles/A & B");
    private static readonly string Cli = Path.GetFullPath("Codex Studio/codex.exe");
    private static readonly string App = Path.GetFullPath("SSH & Terminals/BoostSSH.exe");

    [Fact]
    public void LookupSkipsRelativeDirectoriesAndFindsNativeAndNpmBinaries()
    {
        using var temp = new ProfileFixture();
        Assert.Null(CodexInstaller.FindCli(null, true));
        var path = $"relative{Path.PathSeparator}\"{temp.Folder}\"";
        string Create(string file)
        {
            var full = Path.Combine(temp.Folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "");
            return full;
        }
        var script = Create("codex");
        Assert.Equal(script, CodexInstaller.FindCli(path, false));
        Create("codex.cmd");
        Assert.Null(CodexInstaller.FindCli(path, true));
        bool arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        var target = Path.Combine("node_modules", "@openai", "codex", "node_modules", "@openai",
            arm ? "codex-win32-arm64" : "codex-win32-x64", "vendor",
            (arm ? "aarch64" : "x86_64") + "-pc-windows-msvc");
        Assert.Equal(Create(Path.Combine(target, "codex", "codex.exe")), CodexInstaller.FindCli(path, true));
        var current = Create(Path.Combine(target, "bin", "codex.exe"));
        Assert.Equal(current, CodexInstaller.FindCli(path + Path.PathSeparator + temp.Folder, true));
        Assert.Equal(Create("codex.exe"), CodexInstaller.FindCli(path, true));
    }

    private static string Server(string? profile = null, string? command = null, bool enabled = true,
        string type = "stdio", string arg = "--mcp") => JsonSerializer.Serialize(new[]
        {
            new
            {
                name = "boostssh", enabled,
                transport = new { type, command = command ?? App, args = new[] { arg },
                    env = profile == null ? null : new { BOOSTSSH_DATA_DIR = profile } }
            }
        });

    [Fact]
    public async Task RegistersOnlyOnceUsingLiteralArgumentsAndVerifiesTheResult()
    {
        int calls = 0;
        Task<string> Fake(ProcessStartInfo info, CancellationToken token)
        {
            Assert.Equal(Cli, info.FileName);
            Assert.False(info.UseShellExecute);
            Assert.True(info.RedirectStandardError && info.RedirectStandardOutput && info.RedirectStandardInput);
            Assert.True(token.CanBeCanceled);
            if (++calls == 2)
            {
                string[] expected = ["mcp", "add", "boostssh", "--env", "BOOSTSSH_DATA_DIR=" + Profile, "--", App, "--mcp"];
                Assert.Equal(expected, info.ArgumentList);
                return Task.FromResult("Added");
            }
            Assert.Equal(new[] { "mcp", "list", "--json" }, info.ArgumentList);
            return Task.FromResult(calls == 1 ? """[{"name":"other"}]""" : Server(Profile));
        }
        Task<string> Install() => CodexInstaller.Install(Cli, App, Profile, Token, Fake);
        Assert.StartsWith("Installed", await Install());
        Assert.Equal(3, calls);
        Assert.Contains("already", await Install());
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task NeverOverwritesDisabledOrDifferentServersOrMalformedListings()
    {
        foreach (string response in new[] { Server(Profile, enabled: false), Server(), Server(command: Cli), Server(arg: "--other"),
            Server(profile: App), Server(type: "http"), "not JSON", "[{}]" })
        {
            int calls = 0;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CodexInstaller.Install(Cli, App, Profile, Token, (_, _) => { calls++; return Task.FromResult(response); }));
            Assert.Equal(1, calls);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CodexInstaller.Install(Cli, App, Profile, Token, (_, _) => Task.FromResult("[]")));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            CodexInstaller.Install(Cli, App, Profile, Token, (_, _) => throw new OperationCanceledException()));
        await Assert.ThrowsAsync<ArgumentException>(() => CodexInstaller.Install(Cli, "app", Profile, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => CodexInstaller.Install("cli", App, Profile, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => CodexInstaller.Install(Cli, App, "relative", Token));
    }

    [Fact]
    public async Task RunnerDrainsErrorsBoundsOutputAndCancels()
    {
        static ProcessStartInfo Python(string code) => new(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardError = true, RedirectStandardOutput = true, ArgumentList = { "-I", "-B", "-c", code }
        };
        var normal = Python("import sys; sys.stderr.write('x' * 200000); sys.stdout.write('[]')");
        Assert.Equal("[]", await CodexInstaller.Run(normal, Token));
        await Assert.ThrowsAsync<IOException>(() => CodexInstaller.Run(Python("raise SystemExit(1)"), Token));
        await Assert.ThrowsAsync<IOException>(() => CodexInstaller.Run(Python("print('x' * 1100000)"), Token));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var sleeping = CodexInstaller.Run(Python("import time; time.sleep(15)"), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sleeping);
    }
}
