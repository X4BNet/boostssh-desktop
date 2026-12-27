using System.Globalization;

namespace BoostSSH.Kubernetes;

/// <summary>Parse into known operations, never into a shell command line.</summary>
internal static class KubectlConsoleCommands
{
    internal static string PlainOutput(string value) =>
        new string(value.Where(c => !char.IsControl(c) || c is '\r' or '\n' or '\t').ToArray()).ReplaceLineEndings("\r\n");

    internal static readonly string[] Suggestions =
    [
        "get pods", "get deployments", "get namespaces", "get services", "get events", "get nodes", "get configmaps",
        "describe pod", "describe deployment", "describe service", "describe node", "logs", "top pods", "top nodes",
        "events", "api-resources", "api-versions", "explain", "version", "exec -it", "attach -it", "help", "clear", "exit"
    ];

    internal const string Help = """
        Run kubectl commands in this namespace. Omit the kubectl prefix if you like.
          get TYPE [NAME] [-o wide|yaml|json|name] [-l KEY=VALUE] [-A]
          describe TYPE [NAME]            explain FIELD
          logs POD [-c CONTAINER] [--tail N] [--previous] [--timestamps]
          top pods|nodes [NAME]            events [-A]
          version    api-resources    api-versions
          exec -it POD [-c CONTAINER] -- sh
          attach -it POD [-c CONTAINER]
        Exec and attach open a container terminal. Use the workspace for changes,
        live logs, files and port forwarding. No local shell, plugins or config commands.
        Tab completes. Up and Down recall. Ctrl+C cancels. Type clear, help or exit.
        """;

    internal static string[] Words(string line)
    {
        if (line.Length is 0 or > 2048 || line.Any(char.IsControl)) throw Unsupported();
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.FirstOrDefault() == "kubectl") words = words[1..];
        if (words.Length is 0 or > 32) throw Unsupported();
        return words;
    }

    private static InvalidDataException Unsupported() =>
        new("Unsupported kubectl arguments. Type help to list supported commands.");

    internal static string Identifier(string word)
    {
        if (word.Length is < 1 or > 253 || !char.IsAsciiLetterOrDigit(word[0]) ||
            word.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))) throw Unsupported();
        return word;
    }

    internal static string[] Parse(string line, string ns)
    {
        var words = Words(line);
        int index = 1;
        string Next() => index < words.Length ? words[index++] : throw Unsupported();
        bool HasValue() => index < words.Length && !words[index].StartsWith('-');
        string verb = words[0];
        var args = new List<string> { verb };
        switch (verb)
        {
            case "get": case "describe":
                string[] target = Next().Split('/');
                if (target.Length > 2) throw Unsupported();
                args.Add(Identifier(target[0]));
                if (target.Length == 2) args.Add(Identifier(target[1]));
                else if (HasValue()) args.Add(Identifier(Next()));
                break;
            case "top":
                string kind = Next();
                if (kind is not ("pods" or "nodes" or "pod" or "node")) throw Unsupported();
                args.Add(kind);
                if (HasValue()) args.Add(Identifier(Next()));
                break;
            case "logs": case "explain": args.Add(Identifier(Next())); break;
            case "api-resources": case "api-versions": case "events": case "version": break;
            default: throw Unsupported();
        }

        bool all = false;
        while (index < words.Length)
        {
            var flag = Next();
            switch (flag)
            {
                case "-A" or "--all-namespaces" when verb is "get" or "top" or "events":
                    all = true;
                    break;
                case "-o" or "--output" when verb is "get" or "events":
                    string format = Next();
                    if (format is not ("wide" or "json" or "yaml" or "name")) throw Unsupported();
                    args.Add("-o");
                    args.Add(format);
                    break;
                case "-l" or "--selector" when verb is "get" or "describe" or "top":
                    var selector = Next();
                    if (selector.StartsWith('-') || selector.Any(c => !char.IsAsciiLetterOrDigit(c) &&
                            c is not ('.' or '-' or '_' or '/' or '=' or '!' or ','))) throw Unsupported();
                    args.Add("--selector=" + selector);
                    break;
                case "--no-headers" or "--show-labels" when verb == "get":
                case "--previous" or "--timestamps" when verb == "logs":
                    args.Add(flag);
                    break;
                case "--tail" when verb == "logs":
                    if (!int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
                        count is < 1 or > 10000) throw Unsupported();
                    args.Add("--tail=" + count.ToString(CultureInfo.InvariantCulture));
                    break;
                case "-c" or "--container" when verb == "logs":
                    args.Add("-c");
                    args.Add(Identifier(Next()));
                    break;
                default: throw Unsupported();
            }
        }
        if (all) args.Add("--all-namespaces");
        else { args.Add("--namespace"); args.Add(Identifier(ns)); }
        args.Add("--request-timeout=30s");
        return [.. args];
    }

    internal static (string Pod, string Container, string Program, string Arguments, bool Attach) Interactive(string[] words)
    {
        bool attach = words.FirstOrDefault() == "attach";
        if (!attach && words.FirstOrDefault() != "exec") throw Unsupported();
        int index = 1;
        string Take() => index < words.Length ? words[index++] : throw Unsupported();
        if (index < words.Length && words[index] is "-it" or "-ti") index++;
        var pod = Identifier(Take());
        string container = "";
        if (index < words.Length && words[index] is "-c" or "--container") { index++; container = Identifier(Take()); }
        if (attach && index == words.Length) return (pod, container, "", "", true);
        if (attach || Take() != "--") throw Unsupported();
        string program = Take();
        if (program.StartsWith('-') || program.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '_' or '.')))
            throw Unsupported();
        return (pod, container, program, string.Join('\n', words[index..]), false);
    }
}
