using System.Diagnostics;
using System.Globalization;
using System.Text;
using Xunit;

namespace PolyTerm.Tests.Fuzzing;

/// <summary>
/// Feeds damaged copies of good files to a parser (issue #770). It looks for an exception the parser doesn't document,
/// an input that takes far too long, and one that takes far too much memory.
/// <para>
/// A normal run is the same every time: a fixed number of inputs, each made from the fixed seed and its own number.
/// Nothing in it depends on the clock except the hang limit, which is thousands of times what an input takes. Set
/// <see cref="SecondsVariable"/> for a longer run with new inputs: see "Fuzzing the parsers" in docs/testing.md.
/// </para>
/// </summary>
internal static class Fuzzer
{
    /// <summary>Fuzz each target for this many seconds, with a new seed, instead of its fixed inputs.</summary>
    public const string SecondsVariable = "POLYTERM_FUZZ_SECONDS";

    /// <summary>The seed to use, to run a longer run's inputs again.</summary>
    public const string SeedVariable = "POLYTERM_FUZZ_SEED";

    private const int FixedSeed = 770;

    /// <summary>The most different failures to collect before stopping.</summary>
    private const int MaxFailures = 20;

    /// <summary>How long one input may take before it counts as a hang. They take well under a millisecond, or a few to draw.</summary>
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(60);

    /// <summary>How long to look for a shorter input that fails in the same way.</summary>
    private static readonly TimeSpan ShortenFor = TimeSpan.FromSeconds(10);

    /// <summary>What a parser runs on, so that recursion that is too deep shows up on every platform alike.</summary>
    private const int StackBytes = 1024 * 1024;

    private static readonly byte[] s_bytes =
        [0x00, 0x07, 0x09, 0x0A, 0x0D, 0x1B, 0x20, 0x22, 0x23, 0x25, 0x26, 0x27, 0x28, 0x2C, 0x2D, 0x2E, 0x3B, 0x3C, 0x3E, 0x5B, 0x5C, 0x5D, 0x7B, 0x7D, 0x7F, 0x80, 0x9B, 0x9C, 0xC0, 0xED, 0xF4, 0xFF];

    private static readonly string[] s_numbers =
        ["0", "-1", "1", "255", "256", "65535", "65536", "2147483647", "-2147483648", "4294967295", "9223372036854775807", "99999999999999999999", "1e308", "1e-320", "0.000001", "-0"];

    /// <summary>One way a parser failed, with the shortest input found for it.</summary>
    private sealed record Failure(string What, string Details, byte[] Input, string Where);

    /// <summary>Runs <paramref name="parse"/> on damaged copies of <paramref name="samples"/> and fails if any of them does.</summary>
    /// <param name="target">What is being fuzzed, for the messages.</param>
    /// <param name="samples">Good inputs. Each is also tried as it is.</param>
    /// <param name="inputs">How many inputs a normal run makes.</param>
    /// <param name="parse">
    /// Parses one input, and says whether the parser took it (true) or refused it. It catches the exceptions the parser
    /// documents and checks what it returned. Anything it throws is a failure.
    /// </param>
    /// <param name="words">Pieces of the format to put in, such as keywords and escapes.</param>
    /// <param name="maxLength">The longest input to make, in bytes.</param>
    /// <param name="maxAllocated">The most managed memory one input may allocate, in bytes.</param>
    /// <param name="hangAfter">How long one input may take, if not <see cref="Hang"/>.</param>
    public static void Run(
        string target, IReadOnlyList<byte[]> samples, int inputs, Func<byte[], bool> parse, ITestOutputHelper output,
        IReadOnlyList<string>? words = null, int maxLength = 16 * 1024, long maxAllocated = 64L * 1024 * 1024, TimeSpan? hangAfter = null)
    {
        Assert.NotEmpty(samples);
        var pieces = (words ?? []).Select(Encoding.UTF8.GetBytes).ToArray();
        var limit = Number(SecondsVariable) is { } seconds ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
        var seed = Number(SeedVariable) ?? (limit is null ? FixedSeed : Random.Shared.Next());
        // Only a stack overflow or a native crash needs it: they end the process before anything can be reported.
        var lastInputFile = limit is null ? null : Path.Combine(Path.GetTempPath(), $"polyterm-fuzz-{target.Replace(' ', '-')}.bin");

        var failures = new Dictionary<string, Failure>(StringComparer.Ordinal);
        var done = 0;
        var taken = 0;
        var accepted = false;
        var slowest = TimeSpan.Zero;
        var largest = 0L;
        byte[] current = [];
        var started = Stopwatch.GetTimestamp();
        var currentStarted = started;

        // Never on the test's own thread, even in an [AvaloniaFact]: nothing could then stop a parser that hangs.
        var hang = hangAfter ?? Hang;
        var worker = new Thread(Loop, StackBytes) { IsBackground = true, Name = "Fuzzing " + target };
        worker.Start();
        while (!worker.Join(TimeSpan.FromSeconds(0.5)))
        {
            if (Stopwatch.GetElapsedTime(Volatile.Read(ref currentStarted)) < hang) continue;
            Assert.Fail($"{target}: hung on input {Volatile.Read(ref done)} of seed {seed}, still busy after {hang.TotalSeconds:N0} s.\n{Describe(Volatile.Read(ref current))}");
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{target}: {done:N0} inputs, {taken:N0} taken, from {samples.Count} samples in {Stopwatch.GetElapsedTime(started).TotalSeconds:N1} s, seed {seed}; slowest {slowest.TotalMilliseconds:N1} ms, most memory {largest / 1024:N0} KiB"));
        if (failures.Count == 0)
        {
            // If hardly any get past the first check, the rest of the parser isn't being tested.
            Assert.True(taken > done / 100, $"{target}: the parser refused nearly everything ({taken} of {done} taken).");
            return;
        }

        var message = new StringBuilder($"{target}: {failures.Count} different failure(s) in {done} inputs.");
        foreach (var failure in failures.Values)
            message.Append(CultureInfo.InvariantCulture, $"\n\n{failure.What} ({failure.Where})\n{failure.Details}\n{Describe(failure.Input)}");
        Assert.Fail(message.ToString());

        void Loop()
        {
            for (var i = 0; limit is null ? i < Math.Max(inputs, samples.Count) : Stopwatch.GetElapsedTime(started) < limit; i++)
            {
                var input = i < samples.Count ? samples[i] : Damaged(samples, pieces, maxLength, new Random(unchecked((seed * 1_000_003) + i)));
                if (lastInputFile is not null) File.WriteAllBytes(lastInputFile, input);
                accepted = false;
                if (Try(input) is { } found && !failures.ContainsKey(found.What))
                {
                    failures.Add(found.What, Shorten(found with { Where = $"input {i} of seed {seed}" }));
                    if (failures.Count == MaxFailures) return;
                }
                if (accepted) taken++;
                Volatile.Write(ref done, i + 1);
            }
        }

        Failure? Try(byte[] input)
        {
            Volatile.Write(ref current, input);
            var from = Stopwatch.GetTimestamp();
            Volatile.Write(ref currentStarted, from);
            var before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                accepted = parse(input);
            }
            catch (Exception ex)
            {
                return new Failure($"{ex.GetType().Name} {PlaceOf(ex)}", ex.ToString(), input, "");
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            var took = Stopwatch.GetElapsedTime(from);
            if (took > slowest) slowest = took;
            if (allocated > largest) largest = allocated;
            return allocated > maxAllocated
                ? new Failure("too much memory", $"It allocated {allocated:N0} bytes, and the most is {maxAllocated:N0}.", input, "")
                : null;
        }

        // Takes pieces out for as long as it still fails in the same way, so that what is reported can be read.
        Failure Shorten(Failure failure)
        {
            var tries = 0;
            var from = Stopwatch.GetTimestamp();
            for (var size = failure.Input.Length / 2; size > 0; size /= 2)
            {
                for (var at = 0; at + size <= failure.Input.Length && tries < 2000 && Stopwatch.GetElapsedTime(from) < ShortenFor;)
                {
                    tries++;
                    byte[] shorter = [.. failure.Input.AsSpan(0, at), .. failure.Input.AsSpan(at + size)];
                    if (Try(shorter) is { } still && still.What == failure.What) failure = still with { Where = failure.Where };
                    else at += size;
                }
            }
            return failure;
        }
    }

    /// <summary>A sample with one to eight things wrong with it, or now and then pieces of the format in any order.</summary>
    internal static byte[] Damaged(IReadOnlyList<byte[]> samples, byte[][] pieces, int maxLength, Random random)
    {
        var bytes = new List<byte>(Pick(samples, random));
        if (pieces.Length > 0 && random.Next(8) == 0)
        {
            bytes.Clear();
            for (var n = random.Next(1, 40); n > 0; n--) bytes.AddRange(Pick(pieces, random));
        }

        for (var n = random.Next(2) == 0 ? 1 : random.Next(2, 9); n > 0; n--)
        {
            var at = random.Next(bytes.Count + 1);
            var some = Math.Min(random.Next(4) == 0 ? random.Next(1, 2048) : random.Next(1, 17), bytes.Count - at);
            switch (random.Next(10))
            {
                case 0 when at < bytes.Count:
                    bytes[at] ^= (byte)(1 << random.Next(8));
                    break;
                case 1 when at < bytes.Count:
                    bytes[at] = Pick(s_bytes, random);
                    break;
                case 2:
                    bytes.Insert(at, random.Next(2) == 0 ? Pick(s_bytes, random) : (byte)random.Next(256));
                    break;
                case 3:
                    bytes.RemoveRange(at, some);
                    break;
                case 4:
                    // Again and again: nesting, long lists and long values.
                    var repeated = bytes.GetRange(at, some);
                    for (var times = random.Next(1, 65); times > 0 && bytes.Count < maxLength; times--) bytes.InsertRange(at, repeated);
                    break;
                case 5 or 6 when pieces.Length > 0:
                    InsertPiece(bytes, at, Pick(pieces, random));
                    break;
                case 7:
                    var other = Pick(samples, random);
                    var start = random.Next(other.Length + 1);
                    bytes.InsertRange(at, other.AsSpan(start, Math.Min(random.Next(1, 257), other.Length - start)).ToArray());
                    break;
                case 8 when random.Next(4) == 0:
                    bytes.RemoveRange(at, bytes.Count - at);
                    break;
                default:
                    ChangeNumber(bytes, at, random);
                    break;
            }
        }

        if (bytes.Count > maxLength) bytes.RemoveRange(maxLength, bytes.Count - maxLength);
        return [.. bytes];
    }

    /// <summary>
    /// Puts a piece of the format in. In XML, an attribute (it starts with a space) goes in the next tag and an element
    /// after it, or nearly all of them would only show that the file is no longer XML.
    /// </summary>
    private static void InsertPiece(List<byte> bytes, int at, byte[] piece)
    {
        if (piece is [(byte)' ' or (byte)'<', _, ..] && bytes.IndexOf((byte)'>', at) is var end and > 0)
            at = piece[0] == (byte)'<' ? end + 1 : bytes[end - 1] is (byte)'/' or (byte)'?' ? end - 1 : end;
        bytes.InsertRange(at, piece);
    }

    /// <summary>Puts an awkward number in place of the first one from <paramref name="at"/> on.</summary>
    private static void ChangeNumber(List<byte> bytes, int at, Random random)
    {
        while (at < bytes.Count && !char.IsAsciiDigit((char)bytes[at])) at++;
        var end = at;
        while (end < bytes.Count && char.IsAsciiDigit((char)bytes[end])) end++;
        bytes.RemoveRange(at, end - at);
        bytes.InsertRange(at, Encoding.ASCII.GetBytes(Pick(s_numbers, random)));
    }

    private static T Pick<T>(IReadOnlyList<T> from, Random random) => from[random.Next(from.Count)];

    /// <summary>The first of PolyTerm's own methods in the stack, which is what tells one failure from another.</summary>
    private static string PlaceOf(Exception ex)
    {
        var frame = new StackTrace(ex).GetFrames().Select(f => f.GetMethod())
            .FirstOrDefault(m => m?.DeclaringType?.FullName is { } type && type.StartsWith("PolyTerm.", StringComparison.Ordinal));
        return frame is null ? "outside PolyTerm" : $"in {frame.DeclaringType!.Name}.{frame.Name}";
    }

    private static string Describe(byte[] input) =>
        $"Input, {input.Length} bytes in Base64: {Convert.ToBase64String(input)}\nAs text: {Shown(input)}";

    private static string Shown(byte[] input)
    {
        var text = new StringBuilder();
        foreach (var b in input.AsSpan(0, Math.Min(input.Length, 400)))
        {
            if (b is >= 0x20 and < 0x7F) text.Append((char)b);
            else text.Append(CultureInfo.InvariantCulture, $"\\x{b:X2}");
        }
        return input.Length > 400 ? text.Append('…').ToString() : text.ToString();
    }

    private static int? Number(string variable) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
