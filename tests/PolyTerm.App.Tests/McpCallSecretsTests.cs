using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.App.McpBridge;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>What the MCP audit log says about a call (issue #831): all of it, but for the secrets.</summary>
public sealed class McpCallSecretsTests
{
    private readonly KnownSecrets _known = new();
    private readonly SessionEntry _session = NewSession();

    private static SessionEntry NewSession() =>
        new(new FakeSession { Profile = new() { Name = "box", ProtocolId = "ssh" } }, new TerminalOutputBuffer(), new FramebufferVersionTracker()) { IsSaved = true };

    private McpCallSecrets Read(string method, object args, SessionEntry? session = null) =>
        new(method, JsonSerializer.SerializeToElement(args), _known, session ?? _session);

    private static string[] Marks(params string[] values) => values;

    private string Command(string command) => Read("terminal_execute", new { command }).Detail["{command=".Length..^1];

    private void Show(string output) => _session.Buffer.Append(Encoding.UTF8.GetBytes(output));

    // ── Marked by the agent ─────────────────────────────────────────────────

    [Fact]
    public void WhatTheAgentMarks_IsLeftOut_AndNothingElse()
    {
        var call = Read("framebuffer_type", new { text = "jo\tmade-up-1", secrets = Marks("made-up-1") });

        call.Problem.Should().BeNull();
        call.Detail.Should().Be("{text=jo\t<hidden: marked by agent>, secrets=<1 marked by agent>}");
    }

    [Theory]
    [InlineData("\"made-up-1\"")]          // not in a list
    [InlineData("\"[\\\"made-up-1\\\"]\"")] // the list as a string
    [InlineData("[\"made-up-1\\r\", \"\"]")] // with the Enter after it, and an empty one
    public void WhatAgentsSendForAList_IsTaken(string secrets)
    {
        var call = Read("terminal_send_keys", new { keys = "made-up-1\r", secrets = JsonSerializer.Deserialize<JsonElement>(secrets) });

        call.Problem.Should().BeNull();
        call.Detail.Should().StartWith("{keys=<hidden: marked by agent>\r, ");
    }

    [Theory]
    [InlineData("echo hi", "made-up-1", "isn't in this call exactly as given")]
    [InlineData("rm -rf /data", "rm -rf /data", "The whole command can't be marked")]
    [InlineData("rm -rf /data", "rm -rf|/data", "The whole command can't be marked")]
    [InlineData("'made-up-1'", "made-up-1", "The whole command can't be marked")]
    [InlineData("a one\ntwo b", "one\ntwo", "has to be on one line")]
    public void MarkingTooMuch_OrWhatIsNotThere_IsAProblem(string command, string secrets, string problem)
    {
        var call = Read("terminal_execute", new { command, secrets = secrets.Split('|') });

        call.Problem.Should().Contain(problem);
        call.Detail.Should().Contain("command=<not logged").And.NotContain(command);
    }

    [Fact]
    public void AVeryLongValue_IsAProblem_UnlessItIsAKey()
    {
        var value = new string('x', 1025);
        Read("terminal_execute", new { command = "echo " + value, secrets = Marks(value) }).Problem.Should().Contain("longer than 1024");

        var key = $"-----BEGIN OPENSSH PRIVATE KEY-----\n{value}\n-----END OPENSSH PRIVATE KEY-----\n";
        Read("sftp_write", new { path = "/k", content = key, secrets = Marks(key) }).Problem.Should().BeNull();
    }

    [Fact]
    public void AMarkedValue_IsLeftOut_LaterInThatSession_ButNotInAnother()
    {
        Read("framebuffer_type", new { text = "made-up-1", secrets = Marks("made-up-1") });

        Command("login made-up-1").Should().Be("login <hidden: hidden earlier in this session>");
        Read("terminal_execute", new { command = "login made-up-1" }, NewSession()).Detail.Should().Contain("login made-up-1");
    }

    // ── Known to PolyTerm, and password prompts ─────────────────────────────

    [Fact]
    public void APasswordPolyTermUses_IsLeftOut_AlsoOfAnError()
    {
        _known.Add("from-the-vault");

        Command("x from-the-vault y").Should().Be("x <hidden: a password PolyTerm uses> y");
        Read("terminal_execute", new { command = "x" }).Hide("bad: from-the-vault").Should().Be("bad: <hidden: a password PolyTerm uses>");
    }

    [Theory]
    [InlineData("Password: ")]
    [InlineData("$ sudo ls\r\n[sudo] password for jo: ")]
    [InlineData("jo@box's password: ")]
    [InlineData("Enter passphrase for key 'C:\\keys\\id': ")]
    [InlineData("Passwort: ")]
    [InlineData("Verification code: ")]
    [InlineData("Password: ****")] // half of it typed already
    [InlineData("\x1b[7;1HPassword: \x1b[7;11H")] // what Windows sends
    public void TheAnswerToAPasswordPrompt_IsLeftOut(string output)
    {
        Show(output);

        Read("terminal_send_keys", new { keys = "correct horse\rls\r" }).Detail
            .Should().Be("{keys=<hidden: typed at a password prompt>\rls\r}");
    }

    [Theory]
    [InlineData("Password: ", "\x03ls /data\r")]           // Ctrl+C leaves the prompt
    [InlineData("Password: \r\n$ ", "ls /data\r")]
    [InlineData("jo@password-server:~$ ", "ls /data\r")]
    [InlineData("PS C:\\passwords> ", "ls /data\r")]
    [InlineData("\x1b[7;1HPassword: \x1b[7;11H\r\n$ ", "ls /data\r")]
    public void KeysSentToAShell_AreLogged(string output, string keys)
    {
        Show(output);

        Read("terminal_send_keys", new { keys }).Detail.Should().Be($"{{keys={keys}}}");
    }

    // ── By their form ───────────────────────────────────────────────────────

    /// <summary>The secret is always <c>S3cr3t!x</c>, and nothing but it goes.</summary>
    [Theory]
    [InlineData("PGPASSWORD=S3cr3t!x psql -h db")]
    [InlineData("export DB_PASSWORD='S3cr3t!x'; run")]
    [InlineData("curl -H \"Authorization: Bearer S3cr3t!x\" https://a.b/c")]
    [InlineData("curl -H 'X-Api-Key: S3cr3t!x' https://a.b/c")]
    [InlineData("curl -u jo:S3cr3t!x https://a.b/c")]
    [InlineData("curl 'https://a.b/c?token=S3cr3t!x&page=2'")]
    [InlineData("curl -d '{\"user\":\"jo\",\"password\":\"S3cr3t!x\"}' https://a.b/c")]
    [InlineData("curl -d \"{\\\"password\\\":\\\"S3cr3t!x\\\"}\" https://a.b/c")]
    [InlineData("git clone https://jo:S3cr3t!x@a.b/c.git")]
    [InlineData("mysql -u root -pS3cr3t!x shop")]
    [InlineData("sshpass -p 'S3cr3t!x' ssh jo@box")]
    [InlineData("docker login -u jo -p S3cr3t!x a.b")]
    [InlineData("tool --user jo --password S3cr3t!x --verbose")]
    [InlineData("xfreerdp /v:box /u:jo /p:S3cr3t!x")]
    [InlineData("net user jo S3cr3t!x /add")]
    [InlineData("ConvertTo-SecureString 'S3cr3t!x' -AsPlainText -Force")]
    [InlineData("echo S3cr3t!x | sudo -S ls /root")]
    [InlineData("printf '%s\\n' 'S3cr3t!x' | sudo -kS ls /root")]
    [InlineData("sudo -S ls <<< 'S3cr3t!x'")]
    [InlineData("document.querySelector('#password').value = 'S3cr3t!x'; go()")]
    [InlineData("password: S3cr3t!x")]
    public void AKnownForm_LosesOnlyItsSecret(string command) =>
        Command(command).Should().Be(command.Replace("S3cr3t!x", "<hidden: looks like a secret>"));

    [Theory]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNz\nAAAA\n-----END OPENSSH PRIVATE KEY-----", "-----BEGIN OPENSSH PRIVATE KEY-----<hidden: looks like a secret>-----END OPENSSH PRIVATE KEY-----")]
    [InlineData("x ghp_0123456789abcdefghijABCDEFGHIJ012345 y", "x <hidden: looks like a secret> y")]
    [InlineData("PASSWORD=\"a b\\\"c\" run", "PASSWORD=\"<hidden: looks like a secret>\" run")]
    public void OtherForms(string command, string logged) => Command(command).Should().Be(logged);

    [Theory]
    [InlineData("ls -la /etc/passwd; cd $HOME")]
    [InlineData("PWD=/home/jo make -p")]
    [InlineData("psql --password=$PGPASSWORD; x --token \"$(cat /run/token)\"")]
    [InlineData("if (token == other) { password = null; }")]
    [InlineData("mkdir -p /srv/a; cp -p a b; ssh -p 2222 jo@box")]
    [InlineData("grep -r password /etc | sort -S 50%")]
    [InlineData("curl https://a.b:8443/c@d")]
    [InlineData("net user jo /delete")]
    [InlineData("docker login --password-stdin a.b < /run/pw")]
    public void AnOrdinaryCommand_IsLoggedInFull(string command) => Command(command).Should().Be(command);

    [Fact]
    public void ASecretFoundByItsForm_IsLeftOutElsewhereToo()
    {
        Command("PGPASSWORD=S3cr3t!x psql; log S3cr3t!x").Should().Be("PGPASSWORD=<hidden: looks like a secret> psql; log <hidden: looks like a secret>");
        Command("log S3cr3t!x").Should().Be("log <hidden: hidden earlier in this session>");

        // but a word that could be anything isn't
        Command("password: required; is required").Should().EndWith("; is required");
        Command("is required").Should().Be("is required");
    }

    // ── The rest ────────────────────────────────────────────────────────────

    [Fact]
    public void FileContent_IsLogged_UpToItsLimit()
    {
        Read("sftp_write", new { path = "/a", content = "port: 1\npassword: S3cr3t!x\n" }).Detail
            .Should().Be("{path=/a, content=port: 1\npassword: <hidden: looks like a secret>\n}");

        var big = new string('é', 40_000);
        Read("sftp_write", new { path = "/a", content = big }).Detail
            .Should().Be($"{{path=/a, content=<80000 bytes, SHA-256 {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(big)))}>}}");
    }

    [Fact]
    public void WhatAPersonTypes_ThroughPolytermAttach_IsNotLogged()
    {
        Read("attach_send_input", new { data = "ls\r" }).Detail.Should().Be("{data=<typed by the user, 3 chars>}");
        Read("attach_framebuffer_send_key", new { keysym = "a", kind = "press" }).Detail.Should().Be("{keysym=<typed by the user>, kind=press}");
    }

    [Fact]
    public void WhatIsNotText_DoesNotStopTheCall()
    {
        using var doc = JsonDocument.Parse("""{"keys":"\ud800","lines":5,"secrets":null}""");

        var call = new McpCallSecrets("terminal_send_keys", doc.RootElement, _known, _session);

        call.Problem.Should().BeNull();
        call.Detail.Should().Be("{keys=<not valid text>, lines=5, secrets=<0 marked by agent>}");
        new McpCallSecrets("session_list", default, _known, entry: null).Detail.Should().Be("{}");
    }

    [Fact]
    public void ALongCommand_IsCheckedQuickly()
    {
        _known.Add("from-the-vault");
        var started = TimeProvider.System.GetTimestamp();

        Command(string.Concat(Enumerable.Repeat("echo \"password mysql -----BEGIN curl sudo ", 5000)));

        TimeProvider.System.GetElapsedTime(started).Should().BeLessThan(TimeSpan.FromSeconds(20), "no text may hold up the bridge");
    }
}
