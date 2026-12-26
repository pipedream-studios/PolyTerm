using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>Runs the real <c>polyterm-mcp</c> over stdin and stdout, for what depends on the process's own console.</summary>
public sealed class ProgramTests
{
    [Fact]
    public async Task NonAsciiInput_IsReadAsUtf8_WhateverTheConsolesCodePage()
    {
        var ct = TestContext.Current.CancellationToken;
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "polyterm-mcp.dll") },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        try
        {
            // An unknown method is answered with its name, and without PolyTerm running.
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"Zoë 日本語 🎉"}""".AsMemory(), ct);
            process.StandardInput.Close();

            var line = await process.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);

            using var doc = JsonDocument.Parse(line!);
            doc.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be("Method not found: Zoë 日本語 🎉");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
