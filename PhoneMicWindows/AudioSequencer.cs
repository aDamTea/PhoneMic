// PhoneMic for Windows - puts the phone's sound packets back into order (protocol version 3 sequence numbers).

namespace PhoneMic;

/// <summary>One packet let through by <see cref="AudioSequencer"/>, with how many are missing right before it.</summary>
public readonly record struct SequencedPacket(long Sequence, long MissingBefore, byte[] Data, int Offset, int Length);

/// <summary>
/// Puts the phone's sound packets into one order, whichever way each came (on the connection or as a
/// datagram). Every packet carries a sequence number that only ever grows; the phone may send the same
/// packet both ways while it is not yet sure the datagrams arrive.
///
///  - The first copy of a packet is played, a second copy is dropped, and so is anything older than what
///    was already played (it came too late: the hole it belonged to has been patched over).
///  - Datagrams can overtake each other on Wi-Fi: #101 may arrive a millisecond before #100. A packet that
///    comes early is therefore held back briefly (at most <see cref="ReorderPackets"/> packets and
///    <see cref="ReorderMs"/> ms) in case the one before it is only late; only then is the gap a hole.
///  - A hole is reported with the packet after it: short ones are patched by the decoder (from the spare
///    copy that packet may carry), longer ones are a stall the playback queue deals with.
///
/// Not thread-safe: the caller holds one lock around everything that plays sound.
/// </summary>
public sealed class AudioSequencer
{
    /// <summary>Holes up to this many packets are patched over by the decoder; longer ones count as a stall.</summary>
    public const int MaxPatched = 5;

    /// <summary>At most this many early packets wait for one that is late.</summary>
    public const int ReorderPackets = 2;

    /// <summary>And for at most this long.</summary>
    public const int ReorderMs = 15;

    /// <summary>
    /// Sequence number the next packet to be played should have; -1 before the first packet.
    /// </summary>
    private long _expected = -1;
    /// <summary>
    /// Packets that came early, by sequence number, with when they arrived (ms).
    /// </summary>
    private readonly SortedList<long, (byte[] Data, int Offset, int Length, long At)> _held = new();

    /// <summary>Packets let through for playing.</summary>
    public long Accepted { get; private set; }

    /// <summary>Copies dropped because the packet had already been played, or came after its hole was patched.</summary>
    public long Repeats { get; private set; }

    /// <summary>Packets that came out of order and were put back in place (no hole after all).</summary>
    public long Reordered { get; private set; }

    /// <summary>Packets missing in short holes - the kind spare copies (Opus FEC) can fill.</summary>
    public long MissingInShortHoles { get; private set; }

    /// <summary>Packets missing in longer holes (stalls).</summary>
    public long MissingInStalls { get; private set; }

    /// <summary>True while early packets are held back; <see cref="Expire"/> must then be called now and then.</summary>
    public bool Holding => _held.Count > 0;

    /// <summary>
    /// Offers one packet (the data is kept by reference while it waits). Packets ready for playing are added
    /// to <paramref name="ready"/> in order.
    /// </summary>
    public void Offer(long sequence, byte[] data, int offset, int length, long nowMs, List<SequencedPacket> ready)
    {
        Expire(nowMs, ready);
        if (sequence < 0) return;
        if ((_expected >= 0 && sequence < _expected) || _held.ContainsKey(sequence))
        {
            Repeats++;
            return;
        }
        if (_expected < 0 || sequence == _expected)
        {
            Release(sequence, data, offset, length, ready);
            Drain(ready, reordered: true);
            return;
        }

        // Early: wait a moment for what is missing before it.
        _held.Add(sequence, (data, offset, length, nowMs));
        while (_held.Count > ReorderPackets) ReleaseFirstHeld(ready);
    }

    /// <summary>Gives up waiting for packets that are late by more than <see cref="ReorderMs"/>.</summary>
    public void Expire(long nowMs, List<SequencedPacket> ready)
    {
        while (_held.Count > 0 && nowMs - _held.Values[0].At >= ReorderMs) ReleaseFirstHeld(ready);
    }

    /// <summary>
    /// Plays the oldest held packet now, accepting the hole before it, then whatever follows on from it.
    /// </summary>
    private void ReleaseFirstHeld(List<SequencedPacket> ready)
    {
        long sequence = _held.Keys[0];
        var (data, offset, length, _) = _held.Values[0];
        _held.RemoveAt(0);
        Release(sequence, data, offset, length, ready);
        Drain(ready, reordered: false);
    }

    /// <summary>Lets through the held packets that now follow on without a hole.</summary>
    private void Drain(List<SequencedPacket> ready, bool reordered)
    {
        while (_held.Count > 0 && _held.Keys[0] == _expected)
        {
            var (data, offset, length, _) = _held.Values[0];
            long sequence = _held.Keys[0];
            _held.RemoveAt(0);
            if (reordered) Reordered++;
            Release(sequence, data, offset, length, ready);
        }
    }

    /// <summary>
    /// Hands one packet to <paramref name="ready"/> with the size of the hole before it, and counts the hole as
    /// short (patched) or a stall.
    /// </summary>
    private void Release(long sequence, byte[] data, int offset, int length, List<SequencedPacket> ready)
    {
        long missing = _expected < 0 ? 0 : Math.Max(0, sequence - _expected);
        _expected = sequence + 1;
        Accepted++;
        if (missing > MaxPatched) MissingInStalls += missing;
        else MissingInShortHoles += missing;
        ready.Add(new SequencedPacket(sequence, missing, data, offset, length));
    }
}
