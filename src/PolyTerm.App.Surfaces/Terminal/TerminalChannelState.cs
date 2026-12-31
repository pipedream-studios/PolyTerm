using System.Runtime.CompilerServices;
using System.Threading.Channels;
using PolyTerm.Engine;
using PolyTerm.Terminal;

namespace PolyTerm.App.Surfaces.Terminal;

/// <summary>
/// The emulator for one <see cref="ITerminalChannel"/>, owned by the channel rather than by any
/// <see cref="TerminalSurface"/>. The tab control destroys a tab's surface when another tab is selected, so
/// keeping the emulator here means switching back restores the screen and scrollback, and output that
/// arrives while the tab is in the background is still fed in.
/// </summary>
internal sealed class TerminalChannelState
{
    private static readonly ConditionalWeakTable<ITerminalChannel, TerminalChannelState> s_states = new();

    /// <summary>Guards <see cref="Emulator"/>: it is fed on the channel's read thread but read from the UI thread.</summary>
    public readonly object Lock = new();

    public TerminalEmulator Emulator { get; }

    /// <summary>Raised after output is fed, on the feeding thread and under <see cref="Lock"/>; the argument is how many lines were pushed into scrollback.</summary>
    public event Action<int>? Fed;

    /// <summary>Raised when the screen changed (any thread).</summary>
    public event Action? ScreenUpdated;

    /// <summary>Raised when the remote sets an OSC title (any thread).</summary>
    public event Action<string>? TitleChanged;

    /// <summary>Raised when the program's status changes (any thread).</summary>
    public event Action<ProgramStatus>? StatusChanged;

    /// <summary>The last title the remote set, also while no surface showed it; empty if none.</summary>
    public string Title => _title;

    private volatile string _title = "";

    // The emulator's answers to the program's queries (#859). A program that asks without reading the answers can't
    // use up the memory: once this many wait, more are dropped.
    internal const int MaxWaitingReplies = 64;
    private readonly Channel<byte[]> _replies = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(MaxWaitingReplies) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private bool _sendingReplies;

    private TerminalChannelState(ITerminalChannel channel, int cols, int rows)
    {
        Emulator = new TerminalEmulator(cols, rows, 5000,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TerminalEmulator>.Instance)
        {
            RedrawsItself = channel.RedrawsAfterResize,
        };
        Emulator.ScreenUpdated += (_, _) => ScreenUpdated?.Invoke();
        Emulator.TitleChanged  += (_, title) => { _title = title; TitleChanged?.Invoke(title); };
        Emulator.StatusChanged += (_, status) => StatusChanged?.Invoke(status);
        Emulator.Reply += (_, reply) =>
        {
            _replies.Writer.TryWrite(reply);
            if (_sendingReplies) return; // under Lock, as every Feed is
            _sendingReplies = true;
            _ = Task.Run(() => SendRepliesAsync(channel));
        };
        channel.OutputReceived += OnOutput;
    }

    /// <summary>The state for <paramref name="channel"/>, created at <paramref name="cols"/>×<paramref name="rows"/> on first use.</summary>
    public static TerminalChannelState For(ITerminalChannel channel, int cols, int rows) =>
        s_states.GetValue(channel, c => new TerminalChannelState(c, cols, rows));

    /// <summary>The state for <paramref name="channel"/>, or null if no surface has shown it yet.</summary>
    public static TerminalChannelState? Find(ITerminalChannel channel) =>
        s_states.TryGetValue(channel, out var state) ? state : null;

    // Not on the thread that feeds: a send can block, and over SSH that thread also receives what would unblock it.
    private async Task SendRepliesAsync(ITerminalChannel channel)
    {
        await foreach (var reply in _replies.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await channel.SendInputAsync(reply).ConfigureAwait(false); }
            catch (Exception) { /* the session has ended or is failing, which it reports itself */ }
        }
    }

    private void OnOutput(object? sender, ReadOnlyMemory<byte> data)
    {
        lock (Lock)
        {
            var before = Emulator.ScrollbackLineCount;
            Emulator.Feed(data.Span);
            Fed?.Invoke(Emulator.ScrollbackLineCount - before);
        }
    }
}
