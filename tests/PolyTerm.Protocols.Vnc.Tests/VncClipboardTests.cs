using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>The text conversion and echo rules behind VNC clipboard sync (issue #393).</summary>
public sealed class VncClipboardTests
{
    private static ClipboardPayload Local(string text) => new() { Text = text };

    /// <summary>Only an explicit <c>false</c> turns sharing off (issues #390, #393); older profiles have no value at all.</summary>
    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{ "shareClipboard": true }""", true)]
    [InlineData("""{ "shareClipboard": false }""", false)]
    [InlineData("""{ "shareClipboard": null }""", true)]
    public void IsShared_IsOnUnlessTheProfileSaysOtherwise(string settingsJson, bool expected) =>
        VncClipboard.IsShared(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!)
            .Should().Be(expected);

    [Fact]
    public void PrepareToSend_EncodesAsLatin1()
    {
        var data = new VncClipboard("\n").PrepareToSend(Local("héllo café"));

        data.Should().Equal(Encoding.Latin1.GetBytes("héllo café"));
    }

    [Theory]
    [InlineData("one\ntwo", "one\ntwo")]
    [InlineData("one\r\ntwo", "one\ntwo")]
    [InlineData("one\r\ntwo\nthree\r\n", "one\ntwo\nthree\n")]
    [InlineData("one\rtwo", "one\rtwo")]
    public void PrepareToSend_UsesLfLineEndings(string local, string expected)
    {
        var data = new VncClipboard("\r\n").PrepareToSend(Local(local));

        data.Should().Equal(Encoding.Latin1.GetBytes(expected));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Receive_UsesTheLocalLineEnding(string localNewLine)
    {
        var payload = new VncClipboard(localNewLine).Receive("one\ntwo\r\nthree");

        payload!.Text.Should().Be($"one{localNewLine}two{localNewLine}three");
        payload.MimeType.Should().Be("text/plain");
    }

    [Fact]
    public void Receive_IgnoresEmptyText() =>
        new VncClipboard("\n").Receive("").Should().BeNull();

    [Fact]
    public void Receive_AcceptsTextAtTheSizeLimitAndIgnoresAnythingOverIt()
    {
        var atLimit = new string('a', VncClipboard.MaxRemoteBytes);
        var overLimit = new string('a', VncClipboard.MaxRemoteBytes + 1);

        new VncClipboard("\n").Receive(overLimit).Should().BeNull();
        new VncClipboard("\n").Receive(atLimit).Should().NotBeNull();
    }

    [Fact]
    public void PrepareToSend_IgnoresEmptyText() =>
        new VncClipboard("\n").PrepareToSend(Local("")).Should().BeNull();

    [Fact]
    public void PrepareToSend_IgnoresOtherMimeTypes()
    {
        var payload = new ClipboardPayload { Text = "<b>bold</b>", MimeType = "text/html" };

        new VncClipboard("\n").PrepareToSend(payload).Should().BeNull();
    }

    [Fact]
    public void PrepareToSend_SendsUnchangedTextOnlyOnce()
    {
        var clipboard = new VncClipboard("\n");

        clipboard.PrepareToSend(Local("same")).Should().NotBeNull();
        clipboard.PrepareToSend(Local("same")).Should().BeNull();
        clipboard.PrepareToSend(Local("different")).Should().NotBeNull();
        clipboard.PrepareToSend(Local("same")).Should().NotBeNull("it changed back, so the remote has something else");
    }

    [Fact]
    public void Receive_RaisesARepeatedAnnouncementOnlyOnce()
    {
        var clipboard = new VncClipboard("\n");

        clipboard.Receive("copied").Should().NotBeNull();
        clipboard.Receive("copied").Should().BeNull();
        clipboard.Receive("copied again").Should().NotBeNull();
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void PrepareToSend_NeverSendsReceivedTextBack(string localNewLine)
    {
        var clipboard = new VncClipboard(localNewLine);
        var received = clipboard.Receive("one\ntwo");

        clipboard.PrepareToSend(Local(received!.Text)).Should().BeNull();
    }

    [Fact]
    public void Receive_IgnoresTheRemoteEchoingBackWhatWasSent()
    {
        var clipboard = new VncClipboard("\r\n");
        clipboard.PrepareToSend(Local("one\r\ntwo"));

        clipboard.Receive("one\ntwo").Should().BeNull();
    }

    [Fact]
    public void Receive_IgnoresEchoOfLossyLatin1EncodedText()
    {
        var clipboard = new VncClipboard("\n");
        var sent = clipboard.PrepareToSend(Local("hi ✓"));

        sent.Should().Equal(Encoding.Latin1.GetBytes("hi ?"));
        clipboard.Receive("hi ?").Should().BeNull("an echo of our substituted bytes must not clobber the local clipboard");
    }

    [Fact]
    public void PrepareToSend_SendsTextCopiedAfterTheRemoteCopiedSomething()
    {
        var clipboard = new VncClipboard("\n");
        clipboard.PrepareToSend(Local("mine"));
        clipboard.Receive("theirs");

        clipboard.PrepareToSend(Local("mine")).Should().NotBeNull();
    }
}
