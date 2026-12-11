// PhoneMic for Windows - unit tests (xUnit) for the Windows app.
// Covered: the jitter queue, compressor/limiter/gate, equalizer (against dsp-vectors.json, shared with the
// phone app), datagram and stream encryption, pairing codes and proofs, the audio sequencer, latency
// presets, the WebRTC echo canceller DLL, the echo reference timeline and effect switching.
// Run with: dotnet test PhoneMicTests

using System.Diagnostics;
using System.Text.Json;
using NAudio.Wave;
using PhoneMic;
using Xunit;

namespace PhoneMicTests;

/// <summary>
/// The jitter queue between the network and the speaker/virtual cable: it waits for its starting cushion, plays
/// steadily, jumps over pile-ups and fades out cleanly when it runs dry.
/// </summary>
public class JitterQueueTests
{
    /// <summary>
    /// A queue for 48 kHz 16-bit mono that starts playing once <paramref name="startMs"/> of audio is waiting.
    /// </summary>
    private static JitterQueue Queue(double startMs) => new(new WaveFormat(48000, 16, 1)) { StartMs = startMs };

    /// <summary>16-bit mono, every sample the same value.</summary>
    private static byte[] Steady(int milliseconds, short value = 8000)
    {
        var pcm = new byte[48 * milliseconds * 2];
        for (int i = 0; i < pcm.Length; i += 2)
        {
            pcm[i] = (byte)value;
            pcm[i + 1] = (byte)(value >> 8);
        }
        return pcm;
    }

    /// <summary>
    /// Reads give silence until the start cushion (20 ms here) has been written; then the audio comes out.
    /// </summary>
    [Fact]
    public void StaysSilentUntilTheCushionIsThere()
    {
        var queue = Queue(20);
        var output = new byte[960]; // 10 ms

        queue.Write(Steady(10), 0, 960);
        queue.Read(output, 0, output.Length);
        Assert.All(output, b => Assert.Equal(0, b));

        queue.Write(Steady(10), 0, 960);
        queue.Read(output, 0, output.Length);
        Assert.Contains(output, b => b != 0);
        Assert.Equal(10, queue.QueuedMs, 1);
    }

    /// <summary>
    /// A read that takes exactly what is queued is normal operation: the samples come out unchanged and no underrun
    /// is counted.
    /// </summary>
    [Fact]
    public void AReadThatJustEmptiesTheQueueIsLeftUntouched()
    {
        var queue = Queue(10);
        var output = new byte[960];
        queue.Write(Steady(10), 0, 960);
        queue.Read(output, 0, output.Length); // starts, with a fade-in

        // Writer and reader in step, every read taking all there is: that is normal, not a gap - no fades.
        for (int round = 0; round < 50; round++)
        {
            queue.Write(Steady(10), 0, 960);
            queue.Read(output, 0, output.Length);
            for (int i = 0; i < output.Length; i += 2) Assert.Equal(8000, BitConverter.ToInt16(output, i));
        }
        Assert.Equal(0, queue.Underruns);
    }

    /// <summary>
    /// SkipTo drops the excess of a pile-up (500 ms down to 40 ms) and the next read joins the cut smoothly,
    /// without a step between samples.
    /// </summary>
    [Fact]
    public void APileUpIsJumpedOverWithoutAClick()
    {
        var queue = Queue(20);
        queue.Write(Steady(500), 0, 960 * 50);
        int cut = queue.SkipTo(40);
        Assert.True(cut > 0);
        Assert.Equal(40, queue.QueuedMs, 1);

        var output = new byte[960];
        queue.Read(output, 0, output.Length);
        short previous = 0;
        for (int i = 0; i < output.Length; i += 2)
        {
            short sample = BitConverter.ToInt16(output, i);
            Assert.True(Math.Abs(sample - previous) < 400, "a step of " + (sample - previous));
            previous = sample;
        }
    }

    /// <summary>
    /// Running out of audio fades the last samples, fills the rest with silence and counts one underrun, however
    /// many reads stay dry.
    /// </summary>
    [Fact]
    public void RunningDryCountsOnceAndFadesOut()
    {
        var queue = Queue(10);
        var output = new byte[1920];
        queue.Write(Steady(25), 0, 2400);
        queue.Read(output, 0, 960);            // playing: 15 ms left
        queue.Read(output, 0, output.Length);  // 20 ms asked
        Assert.Equal(1, queue.Underruns);
        Assert.Equal(8000, BitConverter.ToInt16(output, 0));
        Assert.True(Math.Abs(BitConverter.ToInt16(output, 1438)) < 1000); // the end of the audio is faded
        Assert.Equal(0, BitConverter.ToInt16(output, 1918));

        queue.Read(output, 0, output.Length);  // still dry: the same gap
        Assert.Equal(1, queue.Underruns);
    }
}

/// <summary>
/// Compressor, limiter and noise gate.
/// </summary>
public class DynamicsTests
{
    /// <summary>
    /// One channel of a 48 kHz sine tone at the given amplitude.
    /// </summary>
    private static float[][] Tone(int frames, float amplitude, double frequency = 220) =>
        new[] { Enumerable.Range(0, frames).Select(i => amplitude * (float)Math.Sin(2 * Math.PI * frequency * i / 48000)).ToArray() };

    /// <summary>
    /// Whatever the compression amount, a jump from quiet to full scale never gets past the -3 dB ceiling: the
    /// look-ahead limiter acts before the peak comes out.
    /// </summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(1f)]
    public void NothingLeavesLouderThanTheLimiterAllows(float amount)
    {
        var compressor = new Compressor(48000);
        float ceiling = MathF.Pow(10f, -3f / 20f);

        // Quiet, then full scale at once: the hardest case for a limiter.
        var quiet = Tone(4800, 0.05f);
        var loud = Tone(9600, 1f);
        compressor.Process(quiet, 4800, amount, -3);
        compressor.Process(loud, 9600, amount, -3);
        Assert.All(quiet[0], v => Assert.True(Math.Abs(v) <= ceiling));
        Assert.All(loud[0], v => Assert.True(Math.Abs(v) <= ceiling));
        Assert.True(compressor.LastReductionDb > 2);
    }

    /// <summary>
    /// Two peaks close together, the second a touch smaller: the limiter must still be holding back enough
    /// when the second one comes out of its look-ahead, not have started to let go after the first.
    /// </summary>
    [Fact]
    public void ASecondPeakRightBehindTheFirstIsNotForgotten()
    {
        var compressor = new Compressor(48000);
        const int look = 72; // 1.5 ms
        float makeup = MathF.Pow(10f, 2.75f / 20f); // what "amount 0" adds to quiet sound
        float ceiling = MathF.Pow(10f, -6f / 20f) * 0.999f;
        double needed = -20 * Math.Log10(ceiling / (0.995f * makeup));

        var sample = new[] { new float[1] };
        for (int i = 0; i < 1300; i++)
        {
            sample[0][0] = i == 1000 ? 1f : i == 1060 ? 0.995f : 0f;
            compressor.Process(sample, 1, 0f, -6);
            Assert.True(Math.Abs(sample[0][0]) <= ceiling);
            if (i == 1060 + look)
            {
                Assert.True(Math.Abs(sample[0][0]) > ceiling * 0.9, "the second peak comes out here");
                Assert.True(compressor.LastReductionDb >= needed - 0.05,
                    $"holding back {compressor.LastReductionDb:0.00} dB, the peak needs {needed:0.00} dB");
            }
        }
    }

    /// <summary>
    /// At half compression a quiet tone ends up louder and a loud tone quieter once the compressor has settled.
    /// </summary>
    [Fact]
    public void QuietSpeechComesUpAndLoudSpeechComesDown()
    {
        var compressor = new Compressor(48000);
        var quiet = Tone(48000, 0.03f);
        compressor.Process(quiet, 48000, 0.5f, 0);
        Assert.True(quiet[0].Skip(40000).Max() > 0.035f);

        var loud = Tone(48000, 0.9f);
        compressor.Process(loud, 48000, 0.5f, 0);
        Assert.True(loud[0].Skip(40000).Max() < 0.8f);
    }

    /// <summary>
    /// The gate is an expander, not a switch: a tone just under the -40 dB threshold is turned down partly, one 20
    /// dB further down by the full 30 dB, and one above it not at all.
    /// </summary>
    [Fact]
    public void TheGateTurnsDownMoreTheFurtherBelowTheThreshold()
    {
        float Level(float amplitude)
        {
            var tools = new VoiceTools(48000, 1);
            var tone = Tone(48000, amplitude);
            tools.Gate(tone, 48000, -40);
            return tone[0].Skip(43200).Max() / amplitude; // what is left of it once the gate has settled
        }

        Assert.InRange(Level(0.1f), 0.99f, 1.01f);      // -20 dB: above the threshold, untouched
        float justUnder = Level(0.006f);                 // about -44 dB
        float farUnder = Level(0.0006f);                 // about -64 dB
        Assert.InRange(justUnder, 0.3f, 0.75f);
        Assert.InRange(farUnder, 0.025f, 0.04f);         // the full 30 dB
    }
}

/// <summary>
/// The parametric equalizer.
/// </summary>
public class EqualizerTests
{
    /// <summary>
    /// One case of dsp-vectors.json: the bands at a sample rate, the frequencies probed and the response expected
    /// there in dB. Names match the JSON.
    /// </summary>
    private sealed record Case(int rate, double[] frequencies, double[] gains, double[] widths, double[] probe, double[] expected);
    /// <summary>
    /// The whole of dsp-vectors.json.
    /// </summary>
    private sealed record Vectors(Case[] cases);

    /// <summary>The curve must be the one the phone app draws and applies: both are checked against one file.</summary>
    [Fact]
    public void CurveMatchesTheSharedVectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "dsp-vectors.json");
        var vectors = JsonSerializer.Deserialize<Vectors>(File.ReadAllText(path))!;
        Assert.NotEmpty(vectors.cases);
        foreach (var item in vectors.cases)
        {
            var bands = item.frequencies
                .Select((frequency, i) => new EqBand { Frequency = frequency, Gain = item.gains[i], Width = item.widths[i] })
                .ToArray();
            for (int i = 0; i < item.probe.Length; i++)
                Assert.Equal(item.expected[i], Equalizer.ResponseDb(item.rate, bands, item.probe[i]), 0.05);
        }
    }

    /// <summary>
    /// With every band at 0 dB the equalizer leaves the samples exactly as they were.
    /// </summary>
    [Fact]
    public void AFlatCurveChangesNothing()
    {
        var equalizer = new Equalizer(48000, 1);
        var samples = new[] { Enumerable.Range(0, 480).Select(i => (float)Math.Sin(i * 0.1)).ToArray() };
        var before = (float[])samples[0].Clone();
        equalizer.Process(samples, 480, EqBand.Create());
        Assert.Equal(before, samples[0]);
    }
}

/// <summary>
/// Encryption of datagrams and stream frames, remembered pairing keys and the uncompressed audio path.
/// </summary>
public class ProtocolTests
{
    /// <summary>
    /// A fixed 32-byte session key: 1, 2, ..., 32.
    /// </summary>
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    /// <summary>
    /// A sealed datagram opens with its key and direction and gives back counter, type and payload; the other
    /// direction, a changed byte, a changed counter, another key or a packet too short to hold a tag are all
    /// refused.
    /// </summary>
    [Fact]
    public void ADatagramOpensOnlyWithItsKeyDirectionAndContent()
    {
        using var cipher = new DatagramCipher(Key);
        var packet = cipher.Seal(DatagramCipher.FromPhone, 7, Frame.Audio, new byte[] { 1, 2, 3 });

        Assert.True(cipher.TryOpen(DatagramCipher.FromPhone, packet, out long counter, out byte type, out byte[] payload));
        Assert.Equal(7, counter);
        Assert.Equal(Frame.Audio, type);
        Assert.Equal(new byte[] { 1, 2, 3 }, payload);

        Assert.False(cipher.TryOpen(DatagramCipher.FromPc, packet, out _, out _, out _));

        var changed = (byte[])packet.Clone();
        changed[^1] ^= 1;
        Assert.False(cipher.TryOpen(DatagramCipher.FromPhone, changed, out _, out _, out _));

        var renumbered = (byte[])packet.Clone();
        renumbered[7] ^= 1; // the counter is part of the seal
        Assert.False(cipher.TryOpen(DatagramCipher.FromPhone, renumbered, out _, out _, out _));

        using var other = new DatagramCipher(new byte[32]);
        Assert.False(other.TryOpen(DatagramCipher.FromPhone, packet, out _, out _, out _));
        Assert.False(cipher.TryOpen(DatagramCipher.FromPhone, new byte[10], out _, out _, out _));
    }

    /// <summary>
    /// TryOpenInPlace decrypts inside the packet and returns where the payload lies, without a copy.
    /// </summary>
    [Fact]
    public void ADatagramOpensInPlace()
    {
        using var cipher = new DatagramCipher(Key);
        var packet = cipher.Seal(DatagramCipher.FromPhone, 42, Frame.Audio, new byte[] { 5, 6, 7, 8 });
        Assert.True(cipher.TryOpenInPlace(DatagramCipher.FromPhone, packet, out long counter, out byte type, out int at, out int length));
        Assert.Equal(42, counter);
        Assert.Equal(Frame.Audio, type);
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, packet.AsSpan(at, length).ToArray());
    }

    /// <summary>
    /// The 12-byte AES-GCM nonce of the protocol: direction in byte 0, three zero bytes, then the 64-bit counter
    /// big-endian.
    /// </summary>
    private static byte[] FrameNonce(byte direction, long counter)
    {
        var nonce = new byte[12];
        nonce[0] = direction;
        for (int i = 0; i < 8; i++) nonce[4 + i] = (byte)(counter >> (56 - 8 * i));
        return nonce;
    }

    /// <summary>
    /// SecureChannel against a plain AES-GCM reference: frames sealed as the phone seals them (2-byte length,
    /// ciphertext, tag) are read back intact, and the frames it sends open with the reference.
    /// </summary>
    [Fact]
    public async Task StreamFramesKeepTheirFormat()
    {
        // Frames as the phone seals them (direction 1), one after the other, of different sizes.
        using var reference = new System.Security.Cryptography.AesGcm(Key, 16);
        var incoming = new MemoryStream();
        var sizes = new[] { 0, 3, 3000, 1 };
        for (int n = 0; n < sizes.Length; n++)
        {
            var plain = new byte[1 + sizes[n]];
            plain[0] = (byte)(0x10 + n);
            for (int i = 1; i < plain.Length; i++) plain[i] = (byte)(i * 3 + n);
            var cipherText = new byte[plain.Length];
            var tag = new byte[16];
            reference.Encrypt(FrameNonce(1, n), plain, cipherText, tag);
            int sealedLength = plain.Length + 16;
            incoming.WriteByte((byte)(sealedLength >> 8));
            incoming.WriteByte((byte)sealedLength);
            incoming.Write(cipherText);
            incoming.Write(tag);
        }
        incoming.Position = 0;
        var outgoing = new MemoryStream();
        using var channel = new SecureChannel(incoming, outgoing, Key);
        var kept = new List<byte[]>();
        for (int n = 0; n < sizes.Length; n++)
        {
            var (type, payload) = await channel.ReceiveAsync(CancellationToken.None);
            Assert.Equal((byte)(0x10 + n), type);
            Assert.Equal(sizes[n], payload.Length);
            for (int i = 0; i < payload.Length; i++) Assert.Equal((byte)((i + 1) * 3 + n), payload[i]);
            kept.Add(payload);
        }
        // Payloads handed out stay intact after later frames (the receive buffer is reused).
        Assert.Equal((byte)(1 * 3 + 1), kept[1][0]);

        // What the PC sends (direction 2) opens with the plain AES-GCM of the protocol.
        await channel.SendAsync(Frame.Ping, new byte[] { 9, 8, 7 }, CancellationToken.None);
        await channel.SendAsync(Frame.Ping, Array.Empty<byte>(), CancellationToken.None);
        var sent = outgoing.ToArray();
        int at = 0;
        for (long counter = 0; counter < 2; counter++)
        {
            int length = (sent[at] << 8) | sent[at + 1];
            var opened = new byte[length - 16];
            reference.Decrypt(FrameNonce(2, counter), sent.AsSpan(at + 2, length - 16), sent.AsSpan(at + 2 + length - 16, 16), opened);
            Assert.Equal(Frame.Ping, opened[0]);
            Assert.Equal(counter == 0 ? new byte[] { 9, 8, 7 } : Array.Empty<byte>(), opened[1..]);
            at += 2 + length;
        }
        Assert.Equal(sent.Length, at);
    }

    /// <summary>
    /// Pairing keys are kept most recent first, without duplicates, and at most eight of them.
    /// </summary>
    [Fact]
    public void PairingKeysOfSeveralPhonesAreKept()
    {
        var settings = new Settings();
        settings.RememberPairKey("first");
        settings.RememberPairKey("second");
        settings.RememberPairKey("first"); // used again: moves to the front, no second copy
        Assert.Equal(new[] { "first", "second" }, settings.PairKeys());

        for (int i = 0; i < 20; i++) settings.RememberPairKey("key" + i);
        Assert.Equal(8, settings.PairKeys().Length);
        Assert.Equal("key19", settings.PairKeys()[0]);
    }

    /// <summary>
    /// PCM is passed through as whole frames only, and there is nothing to conceal a lost packet with.
    /// </summary>
    [Fact]
    public void UncompressedAudioPassesStraightThrough()
    {
        var decoder = new AudioDecoder(new StreamFormat(Frame.CodecPcm, 48000, 2));
        var (buffer, count) = decoder.Decode(new byte[] { 1, 2, 3, 4, 5, 6, 7 });
        Assert.Equal(4, count); // whole stereo frames only
        Assert.Equal(1, buffer[0]);
        Assert.Equal(0, decoder.Conceal(null, 0, 0).Count); // nothing to invent without a codec
    }
}

/// <summary>
/// AudioSequencer: puts audio packets back in order when they arrive both as datagrams and over the connection,
/// drops copies and gives up on lost ones.
/// </summary>
public class SequencerTests
{
    /// <summary>
    /// A one-byte payload: the contents do not matter here.
    /// </summary>
    private static readonly byte[] Data = new byte[1];

    /// <summary>
    /// Offers packets as (sequence number, arrival time in ms) and returns what came out, as (sequence number,
    /// packets missing before it).
    /// </summary>
    private static List<(long Sequence, long Missing)> Run(AudioSequencer sequencer, params (long Sequence, long At)[] arrivals)
    {
        var ready = new List<SequencedPacket>();
        foreach (var (sequence, at) in arrivals) sequencer.Offer(sequence, Data, 0, 1, at, ready);
        return ready.Select(p => (p.Sequence, p.MissingBefore)).ToList();
    }

    /// <summary>
    /// A packet that arrives twice (by datagram and on the connection) is played once and counted as a repeat.
    /// </summary>
    [Fact]
    public void EachPacketIsPlayedOnceWhicheverWayItCame()
    {
        var sequencer = new AudioSequencer();
        // 11 as a datagram and on the connection; 12 the other way round
        var played = Run(sequencer, (10, 0), (11, 0), (11, 0), (12, 0), (12, 0));
        Assert.Equal(new[] { (10L, 0L), (11L, 0L), (12L, 0L) }, played);
        Assert.Equal(2, sequencer.Repeats);
    }

    /// <summary>
    /// Two packets that swapped places come out in order, counted as reordered, not as a loss.
    /// </summary>
    [Fact]
    public void APacketThatOvertookTheOneBeforeItIsPutBackInPlace()
    {
        // #101 arrives a millisecond before #100: no hole, nothing patched, nothing reported as lost.
        var sequencer = new AudioSequencer();
        var played = Run(sequencer, (99, 0), (101, 1), (100, 2));
        Assert.Equal(new[] { (99L, 0L), (100L, 0L), (101L, 0L) }, played);
        Assert.Equal(0, sequencer.MissingInShortHoles);
        Assert.Equal(1, sequencer.Reordered);
    }

    /// <summary>
    /// A missing packet is waited for ReorderMs and then reported as one missing; if it turns up after that it is
    /// dropped.
    /// </summary>
    [Fact]
    public void ALostPacketIsGivenUpAfterTheWaitAndALateArrivalIsDropped()
    {
        var sequencer = new AudioSequencer();
        var played = Run(sequencer, (0, 0), (2, 0));
        Assert.Equal(new[] { (0L, 0L) }, played); // 2 waits for 1

        var ready = new List<SequencedPacket>();
        sequencer.Expire(AudioSequencer.ReorderMs - 1, ready);
        Assert.Empty(ready);
        sequencer.Expire(AudioSequencer.ReorderMs, ready);
        Assert.Equal(2, ready.Single().Sequence);
        Assert.Equal(1, ready.Single().MissingBefore); // patched over (from the spare copy 2 may carry)

        sequencer.Offer(1, Data, 0, 1, 50, ready); // 1 turns up after all: its place was already filled
        Assert.Single(ready);
        Assert.Equal(1, sequencer.MissingInShortHoles);
    }

    /// <summary>
    /// Once two packets are queued behind a hole, the third one ends the wait and the hole is given up.
    /// </summary>
    [Fact]
    public void NoMoreThanTwoPacketsWaitForAMissingOne()
    {
        var sequencer = new AudioSequencer();
        var played = Run(sequencer, (99, 0), (101, 10), (102, 11), (103, 12));
        Assert.Equal(new[] { (99L, 0L), (101L, 1L), (102L, 0L), (103L, 0L) }, played);
    }

    /// <summary>
    /// A gap of six packets counts as a stall, not as short holes, so the two kinds of loss are reported apart.
    /// </summary>
    [Fact]
    public void ALongHoleCountsAsAStall()
    {
        var sequencer = new AudioSequencer();
        Run(sequencer, (0, 0), (7, 0));
        var ready = new List<SequencedPacket>();
        sequencer.Expire(100, ready);
        Assert.Equal(6, ready.Single().MissingBefore);
        Assert.Equal(0, sequencer.MissingInShortHoles);
        Assert.Equal(6, sequencer.MissingInStalls);
    }

    /// <summary>
    /// Datagram copies that arrive after the same packets came over the connection are dropped as repeats.
    /// </summary>
    [Fact]
    public void ADatagramThatLagsBehindTheConnectionIsNotPlayedTwice()
    {
        var sequencer = new AudioSequencer();
        var played = Run(sequencer, (100, 0), (101, 0), (102, 0), (100, 1), (101, 1), (103, 2));
        Assert.Equal(new[] { (100L, 0L), (101L, 0L), (102L, 0L), (103L, 0L) }, played);
        Assert.Equal(2, sequencer.Repeats);
    }
}

/// <summary>
/// The pairing code and the phone's proof must come out the same as on the phone; the expected values were also
/// checked with Python's hmac and hashlib.
/// </summary>
public class PairingTests
{
    // The same values come out of the phone's Pairing object (Protocol.kt) and of Python's hmac/hashlib.
    private static readonly byte[] SessionKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Transcript = Enumerable.Range(0, 40).Select(i => (byte)(i * 7)).ToArray();

    /// <summary>
    /// The six-digit code both screens show for a session key.
    /// </summary>
    [Fact]
    public void ThePairingCodeMatchesThePhones()
    {
        Assert.Equal("117 226", Handshake.PairingCode(SessionKey));
    }

    /// <summary>
    /// The HMAC the phone sends to show it holds a remembered pairing key.
    /// </summary>
    [Fact]
    public void ThePhoneProofMatchesThePhones()
    {
        var proof = Handshake.PhoneProof("0123456789abcdef0123456789abcdef", Transcript);
        Assert.Equal("7fe537cb09210f300c9c47b2322de21e31746fae910028184565ad4aaa79eb72", Convert.ToHexString(proof).ToLowerInvariant());
    }
}

/// <summary>
/// The latency presets for each connection.
/// </summary>
public class LatencyPresetTests
{
    /// <summary>
    /// For every connection, Low has less headroom, less extra buffering and less slack than Balanced, and Balanced
    /// less than Steady.
    /// </summary>
    [Theory]
    [InlineData(ConnectionMode.Usb, false)]
    [InlineData(ConnectionMode.Wifi, false)]
    [InlineData(ConnectionMode.Wifi, true)]
    [InlineData(ConnectionMode.Bluetooth, false)]
    public void SteadyWaitsLongerThanBalancedAndBalancedLongerThanLow(ConnectionMode mode, bool datagrams)
    {
        var low = LatencyPresets.For(LatencyPresets.Low, mode, datagrams);
        var balanced = LatencyPresets.For(LatencyPresets.Balanced, mode, datagrams);
        var steady = LatencyPresets.For(LatencyPresets.Steady, mode, datagrams);
        Assert.True(low.Headroom < balanced.Headroom && balanced.Headroom < steady.Headroom);
        Assert.True(low.MaxExtra < balanced.MaxExtra && balanced.MaxExtra < steady.MaxExtra);
        Assert.True(low.Slack < balanced.Slack && balanced.Slack < steady.Slack);
    }
}

/// <summary>
/// The WebRTC AEC3 echo canceller in PhoneMicAec.dll. These tests need the DLL next to the test assembly.
/// </summary>
public class WebRtcAecTests
{
    /// <summary>
    /// Gaussian noise with the given RMS level, repeatable through the seed.
    /// </summary>
    private static float[] Noise(int count, double level, int seed)
    {
        var random = new Random(seed);
        var samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            // Box-Muller: Gaussian noise, like the simulation the bridge was checked with
            double u = 1.0 - random.NextDouble(), v = random.NextDouble();
            samples[i] = (float)(level * Math.Sqrt(-2.0 * Math.Log(u)) * Math.Cos(2.0 * Math.PI * v));
        }
        return samples;
    }

    /// <summary>
    /// Power of the samples from <paramref name="from"/> to the end, in dB.
    /// </summary>
    private static double Db(float[] samples, int from)
    {
        double sum = 0;
        for (int i = from; i < samples.Length; i++) sum += (double)samples[i] * samples[i];
        return 10 * Math.Log10(sum / (samples.Length - from) + 1e-20);
    }

    /// <summary>
    /// The bundled DLL loads and makes a 48 kHz stereo canceller working in 10 ms frames.
    /// </summary>
    [Fact]
    public void BundledDllLoads()
    {
        Assert.True(WebRtcAec.Available, "PhoneMicAec.dll did not load: see the log");
        using var aec = WebRtcAec.TryCreate(48000, 2);
        Assert.NotNull(aec);
        Assert.Equal(480, aec!.FrameSize);
        Assert.Equal(2, aec.Channels);
    }

    [Theory]
    [InlineData(150)]
    [InlineData(900)] // beyond AEC3's usual 0.4 s reach: needs the DLL's longer delay search
    /// <summary>
    /// Noise played back reaches the microphone half as loud after a delay, under quiet room noise; after the
    /// canceller has learned the echo path the echo must be at least 10 dB lower.
    /// </summary>
    public void RemovesDelayedEcho(int delayMs)
    {
        const int rate = 48000, seconds = 12;
        int delay = rate * delayMs / 1000;
        using var aec = WebRtcAec.TryCreate(rate, 1);
        Assert.NotNull(aec);
        int frame = aec!.FrameSize;

        var playback = Noise(rate * seconds, 0.1, 1);
        var room = Noise(rate * seconds, 0.001, 2);
        var mic = new float[playback.Length];
        for (int i = 0; i < mic.Length; i++) mic[i] = (i >= delay ? 0.5f * playback[i - delay] : 0f) + room[i];

        var cleaned = new float[mic.Length];
        var reference = new float[frame];
        var block = new float[frame];
        for (int at = 0; at + frame <= mic.Length; at += frame)
        {
            Array.Copy(playback, at, reference, 0, frame);
            Array.Copy(mic, at, block, 0, frame);
            aec.Render(reference);
            aec.Capture(block);
            Array.Copy(block, 0, cleaned, at, frame);
        }

        int tail = mic.Length - rate * 3; // after it has learned the echo path
        double removed = Db(mic, tail) - Db(cleaned, tail);
        Assert.True(removed > 10, $"echo lowered by only {removed:0.0} dB");
    }

    /// <summary>
    /// The effects stage around the canceller buffers blocks of any size into 10 ms frames and gives back the same
    /// number of frames, with the voice kept when there is no playback.
    /// </summary>
    [Fact]
    public void StageKeepsLengthWithUnevenBlocks()
    {
        // Without a playback reference AEC3 has nothing to remove: the voice must come through, block sizes
        // that are not 10 ms must still give back exactly as many frames as they take.
        var stage = WebRtcEchoStage.TryCreate(48000, 2);
        Assert.NotNull(stage);
        using (stage)
        {
            var voice = Noise(48000 * 2, 0.1, 3);
            double kept = 0, given = 0;
            int at = 0;
            foreach (int size in Enumerable.Repeat(new[] { 336, 960, 144, 480 }, 30).SelectMany(x => x))
            {
                var work = new[] { new float[size], new float[size] };
                for (int i = 0; i < size; i++) work[0][i] = work[1][i] = voice[(at + i) % voice.Length];
                at += size;
                for (int i = 0; i < size; i++) given += (double)work[0][i] * work[0][i];
                stage!.Process(work, size, null);
                for (int i = 0; i < size; i++) kept += (double)work[0][i] * work[0][i];
            }
            Assert.InRange(10 * Math.Log10(kept / given), -3, 1);
        }
    }
}

/// <summary>
/// ReferenceTimeline: the PC's playback kept as the echo reference and lined up with the phone's microphone blocks.
/// The alignment must hold through jitter, mute gaps, Wi-Fi stalls and clock drift.
/// </summary>
public class ReferenceTimelineTests
{
    /// <summary>
    /// 48 kHz, read and written in 10 ms blocks.
    /// </summary>
    private const int Rate = 48000, Block = 480;

    /// <summary>
    /// Plays the PC's timeline in 10 ms periods (each sample's value is its own position) and reads it for
    /// the phone's 10 ms blocks as they arrive. Returns, per block read, (capture time, alignment in samples):
    /// the alignment must stay the same for the echo canceller to keep its match.
    /// </summary>
    private static (List<(double Time, double Offset)> Offsets, ReferenceTimeline Timeline) Run(
        double seconds, Func<double, bool>? sent = null, Func<double, double>? arrival = null, double phonePpm = 0)
    {
        var timeline = new ReferenceTimeline(Rate);
        var period = new float[Block];
        var read = new float[Block];
        var offsets = new List<(double, double)>();
        var random = new Random(7);

        var packets = new List<(double Arrive, double Captured)>();
        double lastArrive = 0;
        for (double t = 0; t < seconds; t += 0.01 * (1 + phonePpm * 1e-6))
        {
            if (sent != null && !sent(t)) continue; // muted: nothing sent, nothing numbered
            double arrive = arrival?.Invoke(t) ?? t + 0.03 + random.NextDouble() * 0.015;
            lastArrive = Math.Max(lastArrive, arrive); // the sequencer hands them over in order
            packets.Add((lastArrive, t));
        }

        long written = 0;
        int next = 0;
        for (double now = 0; now < seconds + 1; now += 0.001)
        {
            while (written + Block <= (long)(now * Rate) / Block * Block)
            {
                for (int i = 0; i < Block; i++) period[i] = written + i;
                timeline.Write(period, Block);
                written += Block;
            }
            while (next < packets.Count && packets[next].Arrive <= now)
            {
                var captured = packets[next++].Captured;
                timeline.Read(read, Block, (long)(now * Stopwatch.Frequency));
                if (read[0] != 0) offsets.Add((captured, captured * Rate - read[0]));
            }
        }
        return (offsets, timeline);
    }

    /// <summary>
    /// Mean and spread of the alignment for blocks captured between two times (seconds).
    /// </summary>
    private static (double Mean, double Spread) Between(List<(double Time, double Offset)> offsets, double from, double to)
    {
        var values = offsets.Where(o => o.Time >= from && o.Time < to).Select(o => o.Offset).ToList();
        Assert.NotEmpty(values);
        return (values.Average(), values.Max() - values.Min());
    }

    /// <summary>
    /// With normal network jitter the alignment is set once and stays within 2 ms for 30 seconds.
    /// </summary>
    [Fact]
    public void SteadyStreamStaysAligned()
    {
        var (offsets, timeline) = Run(30);
        Assert.Equal(1, timeline.Jumps); // only the first alignment
        var early = Between(offsets, 2, 10);
        var late = Between(offsets, 20, 30);
        // Within 2 ms: small slips of a sample or so are allowed, steps are not.
        Assert.True(early.Spread < Rate * 0.002 && late.Spread < Rate * 0.002);
        Assert.True(Math.Abs(early.Mean - late.Mean) < Rate * 0.002);
    }

    /// <summary>
    /// Two seconds of mute (nothing sent) cause one jump, after which the alignment is back where it was.
    /// </summary>
    [Fact]
    public void MuteGapIsJumpedOnceAndAlignmentReturns()
    {
        var (offsets, timeline) = Run(30, sent: t => t < 10 || t >= 12);
        Assert.Equal(2, timeline.Jumps);
        var before = Between(offsets, 2, 10);
        var after = Between(offsets, 13, 30);
        Assert.True(Math.Abs(before.Mean - after.Mean) < Rate * 0.003, $"{before.Mean} vs {after.Mean}");
    }

    /// <summary>
    /// A 300 ms stall followed by everything at once (TCP after a Wi-Fi stall) does not move the alignment.
    /// </summary>
    [Fact]
    public void StallBacklogDoesNotMoveTheTimeline()
    {
        // 300 ms without anything arriving, then all of it at once (TCP after a Wi-Fi stall).
        var (offsets, timeline) = Run(30, arrival: t => t >= 10 && t < 10.3 ? 10.33 + (t - 10) * 0.01 : t + 0.03);
        Assert.Equal(1, timeline.Jumps);
        var before = Between(offsets, 2, 10);
        var after = Between(offsets, 11, 30);
        Assert.True(Math.Abs(before.Mean - after.Mean) < Rate * 0.002, $"{before.Mean} vs {after.Mean}");
    }

    /// <summary>
    /// Skip moves past audio that is known lost, and never further than the usual lead.
    /// </summary>
    [Fact]
    public void LostStallIsSkipped()
    {
        var timeline = new ReferenceTimeline(Rate);
        var period = new float[Block];
        for (int i = 0; i < Block * 10; i += Block) timeline.Write(period, Block);
        var read = new float[Block];
        timeline.Read(read, Block, 1);
        // The stall: nothing read while the PC played on, then three packets known lost.
        for (int i = 0; i < 10; i++) timeline.Write(period, Block);
        long before = timeline.Ahead;
        timeline.Skip(Block * 3);
        Assert.Equal(before - Block * 3, timeline.Ahead);
        // Skipping more than has been played stops at the usual lead instead of running ahead.
        timeline.Skip(Rate);
        Assert.Equal(timeline.Target, timeline.Ahead);
    }

    /// <summary>
    /// The phone's clock running up to 300 ppm fast or slow keeps the alignment within 20 ms over 200 seconds,
    /// without a jump.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(-100)]
    [InlineData(300)]
    public void ClockDriftStaysWithinAFewMilliseconds(double ppm)
    {
        var (offsets, timeline) = Run(200, phonePpm: ppm);
        Assert.Equal(1, timeline.Jumps);
        var start = Between(offsets, 2, 10).Mean;
        foreach (var (time, offset) in offsets.Where(o => o.Time > 10))
            Assert.True(Math.Abs(offset - start) < Rate * 0.02, $"{offset - start} samples off at {time:0.0} s");
    }
}

/// <summary>
/// Switching effects on and off while sound flows.
/// </summary>
public class EffectsToggleTests
{
    /// <summary>
    /// 16-bit mono white noise of the given peak level.
    /// </summary>
    private static byte[] Block(Random random, double level, int frames)
    {
        var pcm = new byte[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            short value = (short)Math.Clamp((random.NextDouble() * 2 - 1) * level * 32767, short.MinValue, short.MaxValue);
            pcm[2 * i] = (byte)value;
            pcm[2 * i + 1] = (byte)(value >> 8);
        }
        return pcm;
    }

    /// <summary>
    /// Highest absolute sample of 16-bit mono PCM, from 0 to 1.
    /// </summary>
    private static double Peak(byte[] pcm)
    {
        double peak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2) peak = Math.Max(peak, Math.Abs((short)(pcm[i] | (pcm[i + 1] << 8)) / 32768.0));
        return peak;
    }

    [Fact]
    public void ReverbReductionStartsCleanAfterBeingSwitchedOffBesideWebRtc()
    {
        // Echo cancellation on (WebRTC, if this PC can listen to its playback) with reverb reduction: loud
        // sound, then reverb reduction off, then silence, then on again. Nothing of the old sound may come out.
        var settings = new Settings { EchoCancel = true, EchoWebRtc = true, Dereverb = true, DereverbAmount = 80 };
        using var effects = new AudioEffects(settings, 48000, 1);
        var random = new Random(5);
        for (int i = 0; i < 100; i++) effects.ProcessBefore(Block(random, 0.5, 480), 960);
        settings.Dereverb = false;
        for (int i = 0; i < 20; i++) effects.ProcessBefore(Block(random, 0.5, 480), 960);
        for (int i = 0; i < 30; i++) effects.ProcessBefore(new byte[960], 960);
        settings.Dereverb = true;
        double peak = 0;
        for (int i = 0; i < 30; i++)
        {
            var silence = new byte[960];
            effects.ProcessBefore(silence, 960);
            peak = Math.Max(peak, Peak(silence));
        }
        Assert.True(peak < 0.01, $"old sound came out at {peak:0.000}");
    }
}
