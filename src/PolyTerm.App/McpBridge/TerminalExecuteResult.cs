using System.Text.Json.Serialization;

namespace PolyTerm.App.McpBridge;

/// <summary>What <c>terminal_execute</c> answers.</summary>
internal sealed record TerminalExecuteResult
{
    /// <summary>The most characters of output a finished task keeps. A direct answer isn't kept, so it has no limit of its own.</summary>
    internal const int MaxKeptText = 256 * 1024;

    [JsonPropertyName("text")]      public required string Text { get; init; }
    [JsonPropertyName("exit_code")] public int? ExitCode { get; init; }
    [JsonPropertyName("timed_out")] public bool TimedOut { get; init; }

    /// <summary>
    /// <c>session_closed</c>, <c>connection_lost</c> or <c>ctrl_c</c> (a client sent it as keys) if that ended the
    /// wait. Only for calls that may become tasks, which can wait for an hour. Others run to their timeout, as they
    /// always have.
    /// </summary>
    [JsonPropertyName("interrupted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Interrupted { get; init; }

    [JsonPropertyName("shell")]    public required string Shell { get; init; }
    [JsonPropertyName("approval")] public required object Approval { get; init; }

    /// <summary>
    /// This result with only the end of a long text, which is where a command says how it went. A first line says
    /// how much is missing.
    /// </summary>
    public TerminalExecuteResult ForKeeping(int max = MaxKeptText)
    {
        if (Text.Length <= max) return this;

        var start = Text.Length - max;
        if (char.IsLowSurrogate(Text[start])) start++;
        return this with { Text = $"[the first {start} characters of the output were left out]\n{Text[start..]}" };
    }
}
