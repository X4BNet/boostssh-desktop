using System.Runtime.InteropServices;
using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

public sealed partial class SshShell
{
    private async Task AuthenticateAsync(SshOptions options, ISshPrompts prompts, SshHostKey hostKey, CancellationToken token)
    {
        int result = await AuthAsync(() => ssh_userauth_none(session, 0), token);
        bool useKey = options.LoginAgent != null || options.PrivateKey != null || options.PrivateKeyPath != null;
        int attempted = 0;
        while (result != 0)
        {
            bool passwordAttempt = false;
            int offered = ssh_userauth_list(session, 0) & ~attempted;
            if (useKey && (offered & PublicKey) != 0)
            {
                attempted |= PublicKey;
                result = options.LoginAgent is { } agent
                    ? await AuthenticateAgentAsync(agent, options.Username, hostKey.Base64, token)
                    : await AuthenticateKeyAsync(options, prompts, token);
            }
            else if ((!useKey || result == AuthPartial) && (offered & Password) != 0)
            {
                attempted |= Password;
                passwordAttempt = true;
                using var password = new Secret(await prompts.GetPasswordAsync(token).WaitAsync(token), token);
                result = await AuthAsync(() => ssh_userauth_password(session, 0, password.Pointer), token);
            }
            else if ((!useKey || result == AuthPartial) && (offered & Interactive) != 0)
            {
                attempted |= Interactive;
                result = await AuthenticateInteractiveAsync(prompts, token);
            }
            else
            {
                await prompts.ReportPhaseAsync(SshConnectionPhase.AuthenticationUnavailable, token);
                throw new IOException("The SSH server does not offer a matching authentication method.");
            }
            if (result == AuthDenied)
            {
                await prompts.ReportPhaseAsync(passwordAttempt ? SshConnectionPhase.PasswordRejected :
                    SshConnectionPhase.AuthenticationUnavailable, token);
                throw new IOException("The SSH server rejected authentication.");
            }
        }
    }

    private async Task<int> AuthenticateKeyAsync(SshOptions options, ISshPrompts prompts, CancellationToken token)
    {
        string value = options.PrivateKey ?? await File.ReadAllTextAsync(options.PrivateKeyPath!, token);
        using var pem = new Secret(value, token);
        nint key;
        // Never let a native library read a passphrase from the console.
        using (var empty = new Secret("", token))
        {
            if (ssh_pki_import_privkey_base64(pem.Pointer, empty.Pointer, 0, 0, out key) != 0)
            {
                var answer = await prompts.GetKeyPassphraseAsync(options.PrivateKeyPath ?? "Saved identity", token)
                    .WaitAsync(token);
                using var passphrase = new Secret(answer, token);
                if (ssh_pki_import_privkey_base64(pem.Pointer, passphrase.Pointer, 0, 0, out key) != 0)
                    throw new IOException("The private key cannot be opened. Check its format and passphrase.");
            }
        }
        try
        {
            return await AuthAsync(() => ssh_userauth_publickey(session, 0, key), token);
        }
        finally { ssh_key_free(key); }
    }

    private async Task<int> AuthenticateInteractiveAsync(ISshPrompts prompts, CancellationToken token)
    {
        for (int round = 0; round < 16; round++)
        {
            int result = await AuthAsync(() => ssh_userauth_kbdint(session, 0, 0), token);
            if (result != AuthInfo) return result;
            string name = Text(ssh_userauth_kbdint_getname(session));
            string instruction = Text(ssh_userauth_kbdint_getinstruction(session));
            int count = ssh_userauth_kbdint_getnprompts(session);
            if (count is < 0 or > 32) throw new IOException("Invalid number of authentication prompts.");
            for (uint i = 0; i < count; ++i)
            {
                string prompt = Text(ssh_userauth_kbdint_getprompt(session, i, out byte echo));
                var resultText = await prompts.GetChallengeAsync(name, instruction, prompt, echo != 0, token)
                    .WaitAsync(token);
                using var answer = new Secret(resultText, token);
                Check(ssh_userauth_kbdint_setanswer(session, i, answer.Pointer), "Answer authentication prompt");
            }
        }
        throw new IOException("Too many authentication challenges.");
    }

    private Task<int> AuthAsync(Func<int> method, CancellationToken token) =>
        RetryAsync(method, AuthAgain, "SSH authentication", token);

    private sealed class Secret : IDisposable
    {
        internal nint Pointer { get; }

        public Secret(string? value, CancellationToken token)
        {
            if (value is null) throw new OperationCanceledException("Authentication cancelled.", token);
            if (value.Contains('\0')) throw new ArgumentException("A secret cannot contain NUL.");
            Pointer = Marshal.StringToCoTaskMemUTF8(value);
        }

        public void Dispose() => Marshal.ZeroFreeCoTaskMemUTF8(Pointer);
    }
}
