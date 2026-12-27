using Xunit;
using static BoostSSH.Kubernetes.KubectlConsoleCommands;

namespace BoostSSH.Kubernetes.Tests;

public sealed class ConsoleGrammarTests
{
    [Theory]
    [InlineData("get pod -l example.net/app_v1=web-2,tier!=db --no-headers --output yaml", "get pod --selector=example.net/app_v1=web-2,tier!=db --no-headers -o yaml --namespace demo")]
    [InlineData("describe nodes -l kubernetes.io/os=linux", "describe nodes --selector=kubernetes.io/os=linux --namespace demo")]
    [InlineData("top node worker-1 --selector pool=primary", "top node worker-1 --selector=pool=primary --namespace demo")]
    [InlineData("top pod --all-namespaces", "top pod --all-namespaces")]
    [InlineData("events --all-namespaces --output name", "events -o name --all-namespaces")]
    [InlineData("logs pod --container api-1", "logs pod -c api-1 --namespace demo")]
    public void PreserveAcceptedFlagsAndSelectorPunctuation(string input, string expected) =>
        Assert.Equal(expected + " --request-timeout=30s", string.Join(' ', Parse(input, "demo")));

    [Fact]
    public void RejectAmbiguousOptionsOutsideTheSelectedCommandAndInvalidLengths()
    {
        foreach (string command in new[]
        {
            "logs pod -l color=green", "logs pod --all-namespaces", "logs pod --output yaml",
            "events -l suite=ci", "version -A", "version -o yaml", "top pods -l --bad", "get pod/",
            "get " + new string('x', 254), new string('x', 2049), string.Join(' ', Enumerable.Repeat("x", 33))
        })
            Assert.Throws<InvalidDataException>(() => Parse(command, "demo"));
        Assert.Equal("/bin/tool_v1.2-x", Interactive(Words("exec -ti app -- /bin/tool_v1.2-x")).Program);
        Assert.Equal("box", Interactive(Words("attach app --container box")).Container);
        foreach (string command in new[] { "exec", "exec app -- --bad", "exec app -- xx@yy", "attach -it" })
            Assert.Throws<InvalidDataException>(() => Interactive(Words(command)));
    }
}
