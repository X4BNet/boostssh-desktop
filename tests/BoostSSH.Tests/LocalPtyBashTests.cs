using System.Text;

namespace BoostSSH.Tests;

public sealed class LocalPtyBashTests
{
    [Fact]
    public void BootstrapMustBeAnAbsoluteExistingFile()
    {
        Assert.Throws<ArgumentException>(() => LocalPty.OpenBash("startup.sh"));
        Assert.Throws<ArgumentException>(() => LocalPty.OpenBash(Path.Combine(Path.GetTempPath(), "file\nname")));
        Assert.Throws<FileNotFoundException>(() => LocalPty.OpenBash(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())));
        if (OperatingSystem.IsWindows())
            Assert.Throws<ArgumentException>(() => LocalPty.OpenBash(@"C:\name"" --login"));
    }

    [Fact]
    public void BootstrapEnvironmentUsesOnlyPrivateStateAndSystemTools()
    {
        var home = Path.Combine(Path.GetTempPath(), "isolated state");
        string block = new(LocalPty.BashEnvironment(Path.Combine(home, "startup.sh")));
        Assert.EndsWith("\0\0", block);
        var pairs = block.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(pairs.OrderBy(p => p, StringComparer.OrdinalIgnoreCase), pairs);
        var env = pairs.Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        Assert.Equal(home, env["HOME"]);
        if (OperatingSystem.IsLinux()) Assert.Equal(Path.GetTempPath(), env["TMPDIR"]);
        Assert.DoesNotContain(home, env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"]);
        Assert.Equal(Path.Combine(home, ".kube", "config"), env["KUBECONFIG"]);
        Assert.Equal("/dev/null", env["HISTFILE"]);
        Assert.Equal("/dev/null", env["INPUTRC"]);
        Assert.Equal("false", env["KUBECTL_KUBERC"]);
        Assert.DoesNotContain("BASH_ENV", env.Keys);
        Assert.DoesNotContain("PROMPT_COMMAND", env.Keys);
        Assert.DoesNotContain("KUBECTL_PLUGINS_PATH", env.Keys);
        Assert.DoesNotContain("LD_PRELOAD", env.Keys);
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("BASH_FUNC_", StringComparison.OrdinalIgnoreCase));
        Assert.All(env["PATH"].Split(Path.PathSeparator), p => Assert.True(Path.IsPathFullyQualified(p)));
    }

    [Fact]
    public async Task InteractiveBashUsesTheExactBootstrapWithoutReadingAmbientStartupFiles()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows() || File.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Git\bin\bash.exe")),
            "Git for Windows is required for the Git Bash PTY test.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("BoostSSH Bash $ & ");
        try
        {
            var startup = Path.Combine(root.FullName, "start file $ (test).sh");
            var ambient = Path.Combine(root.FullName, ".bashrc");
            File.WriteAllText(ambient, "printf 'FOREIGN-STARTUP\\n'\n");
            File.WriteAllText(Path.Combine(root.FullName, ".bash_profile"), "printf 'FOREIGN-PROFILE\\n'\n");
            File.WriteAllText(startup, """
                if [[ $- == *i* && -t 0 && -t 1 && -t 2 ]]; then printf 'PTY-INTERACTIVE\n'; fi
                if [[ ! . -ef "$HOME" && -f "$HOME/.bashrc" ]]; then printf 'PTY-ISOLATED\n'; fi
                if [[ -n "$BASH_ENV$ENV$PROMPT_COMMAND$KUBECTL_PLUGINS_PATH" ]]; then printf 'FOREIGN-ENV\n'; fi
                if declare -F foreign_function >/dev/null; then printf 'FOREIGN-FUNCTION\n'; fi
                if [[ "$KUBECONFIG" == *ambient* ]]; then printf 'FOREIGN-CONFIG\n'; fi
                PS1='PTY> '
                fixture_ready() { printf 'SHELL-%s\n' "$1"; }
                printf 'BOOT-COMPLETE\n'
                """.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false));
            await using var shell = OpenWithAmbientSettings(startup, ambient);
            var output = new StringBuilder();
            var bytes = new byte[8192];
            async Task Until(string marker)
            {
                while (output.Length < 65536 && !output.ToString().Contains(marker, StringComparison.Ordinal))
                {
                    int count = await shell.ReadAsync(bytes, token).WaitAsync(token);
                    if (count == 0) break;
                    output.Append(Encoding.UTF8.GetString(bytes, 0, count));
                }
                Assert.Contains(marker, output.ToString());
            }

            // The startup script runs before Bash enters readline. Set the
            // initial size first, then wait for the real prompt so a ConPTY
            // redraw cannot race the first line of interactive input.
            await shell.ResizeAsync(95, 30, token);
            await Until("PTY>");
            Assert.Contains("BOOT-COMPLETE", output.ToString());
            await shell.WriteAsync("fixture_ready ok\r"u8.ToArray(), token);
            await Until("SHELL-ok");
            Assert.Contains("PTY-INTERACTIVE", output.ToString());
            Assert.Contains("PTY-ISOLATED", output.ToString());
            Assert.DoesNotContain("FOREIGN-", output.ToString());
            await shell.WriteAsync("exit\r"u8.ToArray(), token);
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static IShell OpenWithAmbientSettings(string startup, string ambient)
    {
        var settings = new Dictionary<string, string>
        {
            ["BASH_ENV"] = ambient, ["ENV"] = ambient, ["PROMPT_COMMAND"] = "printf 'FOREIGN-PROMPT'",
            ["KUBECONFIG"] = "ambient", ["KUBECTL_PLUGINS_PATH"] = "ambient",
            ["BASH_FUNC_foreign_function%%"] = "() { :; }"
        };
        var previous = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var item in settings) Environment.SetEnvironmentVariable(item.Key, item.Value);
            return LocalPty.OpenBash(startup);
        }
        finally
        {
            foreach (var item in previous) Environment.SetEnvironmentVariable(item.Key, item.Value);
        }
    }
}
