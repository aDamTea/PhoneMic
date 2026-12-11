// PhoneMic for Windows - the PMX2 protocol (protocol version 3) and turning its sound into PCM.
//
//   Frame             frame type numbers and codecs (identical to Protocol.kt in the Android app)
//   SecureChannel     the encrypted, framed byte stream after the handshake (AES-256-GCM)
//   DatagramCipher    the same encryption for single UDP packets (the sound on Wi-Fi)
//   Handshake         ECDH key exchange, pairing (approval on the phone, a code on both screens) and the
//                     proof of a stored pairing key
//   AudioDecoder      Opus or PCM packets to 16-bit PCM, with loss concealment (FEC / PLC)
//   NoiseFilters      noise suppression: RNNoise, or the built-in spectral filter where it cannot run
//
// The connection, in order: phone hello -> PC hello -> both derive the session key (SHA-256 of the ECDH
// secret and both nonces) -> everything after that is encrypted frames. The full description is in README.md.

using System.IO;
using System.Security.Cryptography;
using System.Text;
using Concentus.Structs;

namespace PhoneMic;

/// <summary>Frame types of the PMX2 protocol (must match Protocol.kt in the phone app).</summary>
public static class Frame
{
    /// <summary>
    /// Protocol version. The phone's hello carries it in the upper four bits of its flags byte; this PC's
    /// first frame is <see cref="Version"/>. Both apps must speak the same version.
    /// </summary>
    public const int Protocol = 3;

    /// <summary>
    /// PC -> phone: proofs of the stored pairing keys (one HMAC per key, so the phone can tell which one fits).
    /// </summary>
    public const byte Auth = 0x01;
    /// <summary>
    /// PC -> phone: no key fits (or none is stored): ask the phone's user to allow this PC.
    /// </summary>
    public const byte RequestApproval = 0x02;
    public const byte Version = 0x03;       // PC -> phone, first frame: protocol version (1 byte)
    /// <summary>
    /// Both ways: 1 = muted, 0 = live (the phone mutes, the PC asks it to).
    /// </summary>
    public const byte Mute = 0x10;
    public const byte Status = 0x11; // phone -> PC: battery %, charging, gain % (uint16)
    public const byte Gain = 0x12;   // PC -> phone: gain % (uint16)
    public const byte Ping = 0x13;   // PC -> phone: 8 bytes, echoed back as Pong to time the link
    public const byte Pong = 0x14;   // phone -> PC
    public const byte Delay = 0x15;  // PC -> phone: estimated end-to-end delay in ms (uint16)
    public const byte AudioSettings = 0x16; // both ways: the advanced audio settings as JSON
    public const byte Profile = 0x17;       // phone -> PC: 1 = load, 2 = save; profile number
    public const byte Udp = 0x18;           // PC -> phone: "audio may come as datagrams"; phone -> PC: its UDP port (uint16)
    public const byte UdpHello = 0x19;      // PC -> phone, as a datagram: "still listening" + datagrams received so far (uint32)
    public const byte Link = 0x1A;          // PC -> phone: share of audio packets lost in short holes lately, in 1/1000 (uint16)
    public const byte Call = 0x1B;          // phone -> PC: 1 = paused for a call on the phone, 0 = the call ended
    public const byte Ok = 0x20;            // phone -> PC: codec, rate, channels, key, proof index, phone proof, phone id, name
    public const byte Denied = 0x21;        // phone -> PC: 1 = wrong key, 2 = user declined, 3 = other version (+ phone's),
                                            // 4 = busy (another PC is being asked, or too many questions lately)
    public const byte Audio = 0x30;         // phone -> PC: sequence number (uint64) + sound; as a datagram the
                                            // sequence number is the datagram's counter

    //Sound formats in the OK frame: uncompressed 16-bit PCM (USB), or Opus (Wi-Fi, Bluetooth).
    public const int CodecPcm = 0;
    public const int CodecOpus = 1;
}

/// <summary>The phone no longer accepts the stored pairing key; ask it for approval again.</summary>
public sealed class PairingResetException : Exception
{
}

/// <summary>The user tapped Deny on the phone.</summary>
public sealed class DeclinedException : Exception
{
    /// <summary>
    /// <paramref name="message"/> is shown to the user as it is.
    /// </summary>
    public DeclinedException(string message) : base(message)
    {
    }
}

/// <summary>
/// The sound format the phone announced in its OK frame.
/// </summary>
public sealed record StreamFormat(int Codec, int SampleRate, int Channels);

/// <summary>
/// What the handshake learned besides the sound format: the phone's own id and model name (empty if
/// unknown), and a short tag of the pairing key it proved (see <see cref="Settings.KeyTag"/>).
/// </summary>
public sealed record PhoneInfo(string Id, string Name, string KeyTag);

/// <summary>
/// Encrypted, framed channel: uint16 length, then AES-256-GCM ciphertext + 16-byte tag. The plaintext is a
/// type byte plus payload. Nonce = direction byte, 3 zero bytes, 64-bit frame counter.
/// </summary>
public sealed class SecureChannel : IDisposable
{
    //The two directions of the connection, one AES-GCM instance for each direction (same key, different
    //nonces), and the lock that keeps frames from different senders from interleaving.
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly AesGcm _encryptor;
    private readonly AesGcm _decryptor;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    //Frame counters: part of every nonce, so no nonce is ever used twice with the key.
    private long _sent;
    private long _received;

    /// <summary>
    /// A channel over an open connection with the 32-byte session key from the handshake.
    /// </summary>
    public SecureChannel(Stream input, Stream output, byte[] key)
    {
        _input = input;
        _output = output;
        _encryptor = new AesGcm(key, 16);
        _decryptor = new AesGcm(key, 16);
        Datagrams = new DatagramCipher(key);
    }

    /// <summary>The same key for single packets beside the stream (audio over UDP).</summary>
    public DatagramCipher Datagrams { get; }

    /// <summary>
    /// Fills the 12-byte nonce: direction, three zero bytes, the counter (big-endian).
    /// </summary>
    private static void Nonce(Span<byte> nonce, byte direction, long counter)
    {
        nonce.Clear();
        nonce[0] = direction;
        for (int i = 0; i < 8; i++) nonce[4 + i] = (byte)(counter >> (56 - 8 * i));
    }

    /// <summary>
    /// Sends one frame. Safe to call from several tasks at once: frames go out whole, one after another.
    /// </summary>
    public async Task SendAsync(byte type, byte[] payload, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var frame = Seal(type, payload);
            await _output.WriteAsync(frame, ct);
            await _output.FlushAsync(ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // The frame (length, ciphertext, tag) in one array; the plain text is encrypted straight into it.
    // Callers hold the send lock.
    private byte[] Seal(byte type, byte[] payload)
    {
        int plainLength = 1 + payload.Length;
        int sealedLength = plainLength + 16;
        // The length field has 16 bits: a longer frame would be cut and break the stream (the phone checks too).
        if (sealedLength > 0xFFFF) throw new IOException("frame too long");
        var frame = new byte[2 + sealedLength];
        frame[0] = (byte)(sealedLength >> 8);
        frame[1] = (byte)sealedLength;
        var plain = frame.AsSpan(2, plainLength);
        plain[0] = type;
        payload.CopyTo(plain[1..]);
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, 2, _sent++);
        _encryptor.Encrypt(nonce, plain, plain, frame.AsSpan(2 + plainLength, 16)); // in place
        return frame;
    }

    // Reused for every frame received (one reader: the session's receive loop).
    //Receive buffers, reused (only the session's receive loop reads): the length prefix and the sealed frame.
    private readonly byte[] _head = new byte[2];
    private byte[] _sealed = new byte[2048];

    /// <summary>
    /// Reads and decrypts the next frame. Throws if the connection ends, or if anything was changed on the way
    /// (the tag does not match): the session then ends.
    /// </summary>
    public async Task<(byte Type, byte[] Payload)> ReceiveAsync(CancellationToken ct)
    {
        await _input.ReadExactlyAsync(_head, ct);
        int length = (_head[0] << 8) | _head[1];
        if (length < 17) throw new InvalidDataException("Bad frame from the phone.");
        if (_sealed.Length < length) _sealed = new byte[Math.Max(length, _sealed.Length * 2)];
        await _input.ReadExactlyAsync(_sealed.AsMemory(0, length), ct);
        return Open(length);
    }

    // Decrypts in place; only the payload handed out is a new array (the caller may keep it).
    private (byte Type, byte[] Payload) Open(int length)
    {
        var sealedData = _sealed.AsSpan(0, length);
        var plain = sealedData[..(length - 16)];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, 1, _received++);
        _decryptor.Decrypt(nonce, plain, sealedData[(length - 16)..], plain);
        return (plain[0], plain[1..].ToArray());
    }

    /// <summary>
    /// Releases the ciphers (the connection itself belongs to the caller).
    /// </summary>
    public void Dispose()
    {
        _encryptor.Dispose();
        _decryptor.Dispose();
        _sendLock.Dispose();
        Datagrams.Dispose();
    }
}

/// <summary>
/// Encrypts and opens single packets with the session key. A packet is an 8-byte counter followed by
/// AES-256-GCM ciphertext and tag; the plaintext is a type byte plus payload. The nonce is built like the
/// stream's (direction byte, 3 zero bytes, counter) with directions of its own - 3: phone to PC, 4: PC to
/// phone - so it never repeats one of the stream's. One thread may seal while another opens.
/// </summary>
public sealed class DatagramCipher : IDisposable
{
    //Nonce directions of datagrams (the stream uses 1 phone -> PC and 2 PC -> phone).
    public const byte FromPhone = 3;
    public const byte FromPc = 4;

    //Separate instances, so one thread can seal while another opens.
    private readonly AesGcm _encryptor;
    private readonly AesGcm _decryptor;

    /// <summary>
    /// Datagram encryption with the session key.
    /// </summary>
    public DatagramCipher(byte[] key)
    {
        _encryptor = new AesGcm(key, 16);
        _decryptor = new AesGcm(key, 16);
    }

    /// <summary>
    /// Same nonce layout as <see cref="SecureChannel"/>: direction, three zeros, counter.
    /// </summary>
    private static void Nonce(Span<byte> nonce, byte direction, long counter)
    {
        nonce.Clear();
        nonce[0] = direction;
        for (int i = 0; i < 8; i++) nonce[4 + i] = (byte)(counter >> (56 - 8 * i));
    }

    /// <summary>
    /// One sealed datagram: the counter in clear (the receiver needs it for the nonce), then the encrypted type
    /// and payload with their tag.
    /// </summary>
    public byte[] Seal(byte direction, long counter, byte type, ReadOnlySpan<byte> payload)
    {
        var plain = new byte[1 + payload.Length];
        plain[0] = type;
        payload.CopyTo(plain.AsSpan(1));
        var packet = new byte[8 + plain.Length + 16];
        for (int i = 0; i < 8; i++) packet[i] = (byte)(counter >> (56 - 8 * i));
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, direction, counter);
        _encryptor.Encrypt(nonce, plain, packet.AsSpan(8, plain.Length), packet.AsSpan(8 + plain.Length, 16));
        return packet;
    }

    /// <summary>False for anything that was not sealed with this session's key.</summary>
    public bool TryOpen(byte direction, byte[] packet, out long counter, out byte type, out byte[] payload)
    {
        payload = Array.Empty<byte>();
        var copy = (byte[])packet.Clone();
        if (!TryOpenInPlace(direction, copy, out counter, out type, out int offset, out int length)) return false;
        payload = copy.AsSpan(offset, length).ToArray();
        return true;
    }

    /// <summary>
    /// Opens a packet within its own array (no copy: about a hundred packets a second arrive while
    /// streaming). The payload is then <paramref name="packet"/>[offset .. offset + length]. A packet that
    /// does not open is left unreadable.
    /// </summary>
    public bool TryOpenInPlace(byte direction, byte[] packet, out long counter, out byte type, out int offset, out int length)
    {
        counter = 0;
        type = 0;
        offset = 9;
        length = 0;
        int sealedLength = packet.Length - 8 - 16;
        if (sealedLength < 1) return false;
        for (int i = 0; i < 8; i++) counter = (counter << 8) | packet[i];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, direction, counter);
        var plain = packet.AsSpan(8, sealedLength);
        try
        {
            _decryptor.Decrypt(nonce, plain, packet.AsSpan(8 + sealedLength, 16), plain);
        }
        catch (CryptographicException)
        {
            return false;
        }
        type = plain[0];
        length = sealedLength - 1;
        return true;
    }

    /// <summary>
    /// Releases both ciphers.
    /// </summary>
    public void Dispose()
    {
        _encryptor.Dispose();
        _decryptor.Dispose();
    }
}

/// <summary>
/// Opening a session: key exchange, admission of this PC, and the sound format.
/// </summary>
public static class Handshake
{
    /// <summary>
    /// First four bytes of both hellos: identifies the protocol family.
    /// </summary>
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("PMX2");

    /// <summary>
    /// Key exchange (ECDH P-256) and admission. With a stored pairing key the PC proves it knows the key;
    /// without one it asks the phone's user for approval and receives the key on success.
    /// </summary>
    /// <remarks>
    /// Every phone hands out a key of its own, so the PC keeps several and proves each of them; the phone
    /// lets it in when one fits. <paramref name="askAgain"/> skips the keys: the phone turned them all down.
    /// </remarks>
    public static async Task<(SecureChannel Channel, StreamFormat Format, PhoneInfo Phone)> RunAsync(
        MicConnection connection, Settings settings, bool askAgain, Action<string> status, CancellationToken ct)
    {
        var input = connection.Stream;
        var output = connection.Output;

        // Phone hello: "PMX2", flags, nonce(16), key length(2), public key
        var magic = connection.Header;
        if (magic == null)
        {
            magic = new byte[4];
            await input.ReadExactlyAsync(magic, ct);
        }
        if (!magic.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException(L.T("S_NotPhoneMic"));

        var fixedPart = new byte[19];
        await input.ReadExactlyAsync(fixedPart, ct);
        bool authRequired = (fixedPart[0] & 1) != 0;
        // Upper four bits: the phone's protocol version (0 before version 3).
        int phoneVersion = fixedPart[0] >> 4;
        if (phoneVersion < 3) phoneVersion = 2;
        if (phoneVersion != Frame.Protocol) throw VersionMismatch(phoneVersion);
        var phoneNonce = fixedPart.AsSpan(1, 16).ToArray();
        int phoneKeyLength = (fixedPart[17] << 8) | fixedPart[18];
        if (phoneKeyLength is < 32 or > 256) throw new InvalidDataException(L.T("S_NotPhoneMic"));
        var phonePublic = new byte[phoneKeyLength];
        await input.ReadExactlyAsync(phonePublic, ct);

        // PC hello: "PMX2", nonce(16), key length(2), public key, name length(1), name
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var pcPublic = ecdh.ExportSubjectPublicKeyInfo();
        var pcNonce = RandomNumberGenerator.GetBytes(16);
        var name = Encoding.UTF8.GetBytes(Environment.MachineName);
        if (name.Length > 40) name = name[..40];

        using (var hello = new MemoryStream())
        {
            hello.Write(Magic);
            hello.Write(pcNonce);
            hello.WriteByte((byte)(pcPublic.Length >> 8));
            hello.WriteByte((byte)pcPublic.Length);
            hello.Write(pcPublic);
            hello.WriteByte((byte)name.Length);
            hello.Write(name);
            await output.WriteAsync(hello.ToArray(), ct);
            await output.FlushAsync(ct);
        }

        byte[] sessionKey;
        using (var phoneKey = ECDiffieHellman.Create())
        {
            phoneKey.ImportSubjectPublicKeyInfo(phonePublic, out _);
            var shared = ecdh.DeriveRawSecretAgreement(phoneKey.PublicKey);
            sessionKey = SHA256.HashData(Concat(shared, phoneNonce, pcNonce));
        }
        var channel = new SecureChannel(input, output, sessionKey);
        try
        {
            await channel.SendAsync(Frame.Version, new[] { (byte)Frame.Protocol }, ct);
            var transcript = Concat(Magic, phoneNonce, pcNonce, phonePublic, pcPublic);
            var keys = settings.PairKeys();
            bool proving = authRequired && keys.Length > 0 && !askAgain;
            if (proving)
            {
                var proofs = keys.Select(key => HMACSHA256.HashData(Encoding.ASCII.GetBytes(key), transcript)).ToArray();
                await channel.SendAsync(Frame.Auth, Concat(proofs), ct);
            }
            else
            {
                await channel.SendAsync(Frame.RequestApproval, Array.Empty<byte>(), ct);
                // The phone shows the same six digits. Somebody in the middle of the connection would have a
                // different session key on each side, and the two codes would differ.
                if (authRequired) status(L.F("S_AllowOnPhoneCode", PairingCode(sessionKey)));
            }

            while (true)
            {
                var (type, payload) = await channel.ReceiveAsync(ct);
                if (type == Frame.Denied)
                {
                    if (payload.Length >= 2 && payload[0] == 3) throw VersionMismatch(payload[1]);
                    if (payload.Length > 0 && payload[0] == 4) throw new DeclinedException(L.T("S_PhoneBusy"));
                    // None of the keys fits this phone. They stay: they belong to other phones.
                    if (payload.Length > 0 && payload[0] == 1) throw new PairingResetException();
                    throw new DeclinedException(L.T("S_Declined"));
                }
                if (type != Frame.Ok || payload.Length < 7) continue;

                // codec, rate (4), channels, key length, key, proof index, phone proof (32), id length, id,
                // name length, name
                int codec = payload[0];
                int sampleRate = (payload[1] << 24) | (payload[2] << 16) | (payload[3] << 8) | payload[4];
                int channels = payload[5];
                int keyLength = payload[6];
                int at = 7 + keyLength;
                if (payload.Length < at + 1 + 32 + 1) throw new InvalidDataException(L.T("S_NotPhoneMic"));
                string? newKey = keyLength > 0 ? Encoding.ASCII.GetString(payload, 7, keyLength) : null;
                int index = payload[at];
                byte[] phoneProof = payload[(at + 1)..(at + 33)]; // a copy: no Span in an async method
                int idLength = payload[at + 33];
                string phoneId = payload.Length >= at + 34 + idLength
                    ? Encoding.ASCII.GetString(payload, at + 34, idLength)
                    : "";
                int nameAt = at + 34 + idLength;
                string phoneName = payload.Length > nameAt && payload.Length >= nameAt + 1 + payload[nameAt]
                    ? Encoding.UTF8.GetString(payload, nameAt + 1, payload[nameAt])
                    : "";

                // The phone proves the key back: whoever answered the search or sits at the saved address
                // cannot stream into this PC's microphone without it.
                string? provingKey = proving ? (index < keys.Length ? keys[index] : null) : newKey;
                if (provingKey == null || !CryptographicOperations.FixedTimeEquals(
                        PhoneProof(provingKey, transcript), phoneProof))
                    throw new DeclinedException(L.T("S_PhoneProof"));

                if (newKey != null)
                {
                    settings.RememberPairKey(newKey);
                    settings.Save();
                }
                if (channels is < 1 or > 2 || sampleRate is < 8000 or > 192000 || codec is < 0 or > 1)
                    throw new InvalidDataException(L.T("S_NotPhoneMic"));
                return (channel, new StreamFormat(codec, sampleRate, channels),
                    new PhoneInfo(phoneId, phoneName, Settings.KeyTag(provingKey)));
            }
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    //Domain labels: keep the phone's proof and the pairing code from ever equalling another hash of the same data.
    private static readonly byte[] PhoneLabel = Encoding.ASCII.GetBytes("PMX3 phone");
    private static readonly byte[] CodeLabel = Encoding.ASCII.GetBytes("PMX3 code");

    /// <summary>What the phone sends back to show it holds the key (must match Pairing.phoneProof).</summary>
    public static byte[] PhoneProof(string key, byte[] transcript) =>
        HMACSHA256.HashData(Encoding.ASCII.GetBytes(key), Concat(PhoneLabel, transcript));

    /// <summary>Six digits from the session key, "123 456" (must match Pairing.code on the phone).</summary>
    public static string PairingCode(byte[] sessionKey)
    {
        var digest = SHA256.HashData(Concat(CodeLabel, sessionKey));
        long number = ((long)digest[0] << 24) | ((long)digest[1] << 16) | ((long)digest[2] << 8) | digest[3];
        string digits = (number % 1_000_000).ToString("D6");
        return digits[..3] + " " + digits[3..];
    }

    /// <summary>The phone runs another protocol version: say which app needs the update.</summary>
    private static DeclinedException VersionMismatch(int phoneVersion) =>
        new(L.T(phoneVersion < Frame.Protocol ? "S_PhoneOlder" : "S_PhoneNewer"));

    /// <summary>
    /// The byte arrays one after another, in a new array.
    /// </summary>
    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        int offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }
}

/// <summary>Turns incoming audio frames (PCM or Opus) into 16-bit PCM bytes.</summary>
public sealed class AudioDecoder
{
    /// <summary>
    /// Opus decoder (Concentus, managed); null for PCM streams.
    /// </summary>
    private readonly OpusDecoder? _opus;
    //Decoding buffers, reused: 5760 samples is the longest Opus frame (120 ms at 48 kHz), times two channels.
    private readonly short[] _samples = new short[5760 * 2];
    private byte[] _bytes = new byte[5760 * 4];
    private readonly int _channels;
    private int _frameSamples; // samples per channel in the last Opus packet

    /// <summary>
    /// A decoder for the format the phone announced.
    /// </summary>
    public AudioDecoder(StreamFormat format)
    {
        _channels = format.Channels;
        if (format.Codec == Frame.CodecOpus) _opus = new OpusDecoder(format.SampleRate, format.Channels);
    }

    /// <summary>Bytes of PCM one packet turns into (0 until the first packet was decoded).</summary>
    public int FrameBytes => _frameSamples * _channels * 2;

    /// <summary>Returns the buffer holding the decoded PCM and how many bytes of it are valid.</summary>
    public (byte[] Buffer, int Count) Decode(byte[] payload) => Decode(payload, 0, payload.Length);

    public (byte[] Buffer, int Count) Decode(byte[] payload, int offset, int length)
    {
        if (_opus == null)
        {
            int usable = length - length % (2 * _channels);
            _frameSamples = usable / (2 * _channels); // what a missing block of this size would have held
            if (offset == 0) return (payload, usable);
            if (_bytes.Length < usable) _bytes = new byte[usable];
            Buffer.BlockCopy(payload, offset, _bytes, 0, usable);
            return (_bytes, usable);
        }

        int frames = _opus.Decode(payload, offset, length, _samples, 0, _samples.Length / _channels, false);
        _frameSamples = frames;
        return Pcm(frames);
    }

    /// <summary>
    /// Fills in one packet that never arrived. With the packet after it at hand, Opus first looks for the
    /// spare copy of the lost sound that packet may carry; otherwise (or without one) it continues the voice
    /// from what it heard last, which bridges a short hole without a click.
    /// </summary>
    public (byte[] Buffer, int Count) Conceal(byte[]? next, int offset, int length)
    {
        if (_opus == null || _frameSamples <= 0) return (_bytes, 0);
        try
        {
            int frames = next != null
                ? _opus.Decode(next, offset, length, _samples, 0, _frameSamples, true)
                : _opus.Decode(null!, 0, 0, _samples, 0, _frameSamples, false);
            return Pcm(frames);
        }
        catch (Exception)
        {
            return (_bytes, 0);
        }
    }

    /// <summary>
    /// The first <paramref name="frames"/> decoded frames as 16-bit little-endian bytes (in a reused buffer).
    /// </summary>
    private (byte[] Buffer, int Count) Pcm(int frames)
    {
        int count = Math.Max(0, frames) * _channels * 2;
        if (_bytes.Length < count) _bytes = new byte[count];
        Buffer.BlockCopy(_samples, 0, _bytes, 0, count);
        return (_bytes, count);
    }
}

/// <summary>Noise suppression for one audio channel, applied in place to interleaved 16-bit PCM.</summary>
public interface INoiseFilter : IDisposable
{
    /// <summary>Processes the samples at buffer[offset], buffer[offset + stride], … up to count bytes.</summary>
    void Process(byte[] buffer, int count, int offset, int stride);

    /// <summary>
    /// 1 = the cleaned sound only; lower values mix some of the untouched sound back in (0.85: 15 %), which
    /// keeps soft endings, breath and laughter that full suppression sometimes swallows.
    /// </summary>
    float Strength { get; set; }

    /// <summary>Forgets the sound still inside (after the filter was switched off for a while).</summary>
    void Reset();
}

/// <summary>
/// Picks the noise suppression engine for a stream.
/// </summary>
public static class NoiseFilters
{
    /// <summary>
    /// One filter per channel. RNNoise is used when the stream is 48 kHz (the only rate it supports) and its
    /// native library loads; otherwise the built-in spectral filter takes over.
    /// </summary>
    public static INoiseFilter[] Create(StreamFormat format)
    {
        var filters = new INoiseFilter[format.Channels];
        string engine = "RNNoise";
        for (int c = 0; c < filters.Length; c++)
        {
            INoiseFilter? filter = null;
            if (format.SampleRate == 48000)
            {
                try
                {
                    filter = new RnnoiseFilter();
                }
                catch (Exception ex)
                {
                    Log.Write("RNNoise unavailable: " + ex.Message);
                }
            }
            if (filter == null)
            {
                filter = new NoiseSuppressor();
                engine = "built-in spectral filter";
            }
            filters[c] = filter;
        }
        Log.Write("noise suppression engine: " + engine);
        return filters;
    }
}

/// <summary>RNNoise: a recurrent neural network trained to separate speech from noise (48 kHz mono).</summary>
public sealed class RnnoiseFilter : INoiseFilter
{
    //The network (native RNNoise), and the cleaned and untouched samples waiting to be mixed and handed back.
    private RNNoise.NET.Denoiser _denoiser = new();
    private readonly Queue<float> _ready = new();
    private readonly Queue<float> _dry = new(); // the untouched samples, in step with _ready

    /// <summary>
    /// How much of the cleaned sound is used (see <see cref="INoiseFilter.Strength"/>).
    /// </summary>
    public float Strength { get; set; } = 1f;
    /// <summary>
    /// One channel's samples of the current block, as floats (grows if a block is longer).
    /// </summary>
    private float[] _work = new float[1920];

    // RNNoise works in 480-sample frames. Chunks that are a multiple of 480 samples (Opus frames, 10 ms
    // PCM) come back complete, so no extra delay is added; odd sizes are evened out through the queue.

    public void Process(byte[] buffer, int count, int offset, int stride)
    {
        int samples = 0;
        for (int i = offset; i + 1 < count; i += stride) samples++;
        if (samples == 0) return;
        if (_work.Length < samples) _work = new float[samples];

        int k = 0;
        for (int i = offset; i + 1 < count; i += stride)
            _work[k++] = (short)(buffer[i] | (buffer[i + 1] << 8)) / 32768f;

        for (int n = 0; n < samples; n++) _dry.Enqueue(_work[n]);
        int written = _denoiser.Denoise(_work.AsSpan(0, samples), false);
        for (int n = 0; n < written; n++) _ready.Enqueue(_work[n]);

        float wet = Math.Clamp(Strength, 0f, 1f);
        for (int i = offset; i + 1 < count; i += stride)
        {
            // Cleaned and untouched samples leave their queues together, so they always belong together.
            float value = 0f;
            if (_ready.Count > 0 && _dry.Count > 0)
                value = (_ready.Dequeue() * wet + _dry.Dequeue() * (1f - wet)) * 32768f;
            int clipped = (int)MathF.Round(Math.Clamp(value, -32768f, 32767f));
            buffer[i] = (byte)clipped;
            buffer[i + 1] = (byte)(clipped >> 8);
        }
    }

    /// <summary>
    /// Starts afresh: the network's memory of the old sound and any part-frame it still holds go too, so
    /// the cleaned and the untouched samples stay in step when the filter is switched back on.
    /// </summary>
    public void Reset()
    {
        _ready.Clear();
        _dry.Clear();
        _denoiser.Dispose();
        _denoiser = new RNNoise.NET.Denoiser();
    }

    /// <summary>
    /// Frees the native network.
    /// </summary>
    public void Dispose() => _denoiser.Dispose();
}

/// <summary>
/// Fallback noise suppression by spectral subtraction: the steady background (fan, hum, hiss) is estimated per
/// frequency band from the quietest moments and removed, while speech passes. Works on one channel;
/// 512-sample frames with 50 % overlap, adding 512 samples of delay (about 11 ms at 48 kHz).
/// </summary>
public sealed class NoiseSuppressor : INoiseFilter
{
    /// <summary>
    /// Nothing to free: the spectral filter is plain managed arrays.
    /// </summary>
    public void Dispose()
    {
    }

    //Frame of 512 samples, moved on by half a frame; noise is over-subtracted 4 times, but a band is never cut
    //below 12 % of its level.
    private const int Size = 512;
    private const int Hop = Size / 2;
    private const float OverSubtraction = 4f;
    private const float Floor = 0.12f; // never cut a band by more than about 18 dB

    //Analysis/synthesis window (square-rooted Hann), the last frame, the half-frame being gathered, the second
    //half of the previous output, the noise estimate and the gains per band, and the FFT's work arrays.
    private readonly float[] _window = new float[Size];
    private readonly float[] _history = new float[Size];
    private readonly float[] _pending = new float[Hop];
    private readonly float[] _overlap = new float[Hop];
    private readonly float[] _noise = new float[Hop + 1];
    private readonly float[] _gain = new float[Hop + 1];
    private readonly float[] _re = new float[Size];
    private readonly float[] _im = new float[Size];
    private readonly Queue<float> _ready = new();
    private readonly Queue<float> _dry = new(); // the untouched samples, delayed like the cleaned ones
    //Samples gathered in the current half-frame; whether the noise estimate has its first values.
    private int _fill;
    private bool _primed;

    /// <summary>
    /// How much of the cleaned sound is used (see <see cref="INoiseFilter.Strength"/>).
    /// </summary>
    public float Strength { get; set; } = 1f;

    /// <summary>
    /// Prepares the window and starts empty.
    /// </summary>
    public NoiseSuppressor()
    {
        for (int n = 0; n < Size; n++)
            _window[n] = MathF.Sqrt(0.5f - 0.5f * MathF.Cos(2f * MathF.PI * n / Size));
        Reset();
    }

    public void Reset()
    {
        Array.Clear(_history);
        Array.Clear(_pending);
        Array.Clear(_overlap);
        _fill = 0;
        _primed = false;
        for (int k = 0; k <= Hop; k++) _gain[k] = 1f;
        _ready.Clear();
        _dry.Clear();
        for (int n = 0; n < Hop; n++) _ready.Enqueue(0f); // one hop of delay keeps output always available
        for (int n = 0; n < Size; n++) _dry.Enqueue(0f);  // a sample comes back cleaned two hops later
    }

    /// <summary>Processes one channel in place: 16-bit samples at buffer[offset], [offset + stride], …</summary>
    public void Process(byte[] buffer, int count, int offset, int stride)
    {
        for (int i = offset; i + 1 < count; i += stride)
        {
            short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            _pending[_fill++] = sample / 32768f;
            _dry.Enqueue(sample / 32768f);
            if (_fill == Hop)
            {
                ProcessHop();
                _fill = 0;
            }

            float wet = Math.Clamp(Strength, 0f, 1f);
            float value = (_ready.Dequeue() * wet + _dry.Dequeue() * (1f - wet)) * 32768f;
            int clipped = (int)MathF.Round(Math.Clamp(value, -32768f, 32767f));
            buffer[i] = (byte)clipped;
            buffer[i + 1] = (byte)(clipped >> 8);
        }
    }

    /// <summary>
    /// One half-frame step: transform the last 512 samples, update the noise estimate per band, compute and
    /// smooth the gains, transform back and overlap-add into the output queue.
    /// </summary>
    private void ProcessHop()
    {
        Array.Copy(_history, Hop, _history, 0, Hop);
        Array.Copy(_pending, 0, _history, Hop, Hop);
        for (int n = 0; n < Size; n++)
        {
            _re[n] = _history[n] * _window[n];
            _im[n] = 0f;
        }
        Transform(_re, _im, inverse: false);

        for (int k = 0; k <= Hop; k++)
        {
            float power = _re[k] * _re[k] + _im[k] * _im[k];
            if (!_primed) _noise[k] = power;
            else if (power < _noise[k]) _noise[k] = 0.8f * _noise[k] + 0.2f * power; // follow quiet moments quickly
            else _noise[k] *= 1.003f;                                                 // creep up slowly otherwise

            float kept = 1f - OverSubtraction * _noise[k] / (power + 1e-12f);
            float target = MathF.Sqrt(MathF.Max(kept, Floor * Floor));
            // Open at once for speech, close gradually: avoids chopped syllables and "musical" artefacts.
            _gain[k] = target > _gain[k] ? target : 0.7f * _gain[k] + 0.3f * target;

            _re[k] *= _gain[k];
            _im[k] *= _gain[k];
            if (k > 0 && k < Hop)
            {
                _re[Size - k] *= _gain[k];
                _im[Size - k] *= _gain[k];
            }
        }
        _primed = true;

        Transform(_re, _im, inverse: true);
        for (int n = 0; n < Hop; n++)
        {
            _ready.Enqueue(_re[n] * _window[n] + _overlap[n]);
            _overlap[n] = _re[n + Hop] * _window[n + Hop];
        }
    }

    /// <summary>In-place radix-2 FFT.</summary>
    private static void Transform(float[] re, float[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int length = 2; length <= n; length <<= 1)
        {
            double angle = 2 * Math.PI / length * (inverse ? 1 : -1);
            float stepRe = (float)Math.Cos(angle), stepIm = (float)Math.Sin(angle);
            for (int start = 0; start < n; start += length)
            {
                float wRe = 1f, wIm = 0f;
                for (int k = 0; k < length / 2; k++)
                {
                    int a = start + k, b = a + length / 2;
                    float tRe = re[b] * wRe - im[b] * wIm;
                    float tIm = re[b] * wIm + im[b] * wRe;
                    re[b] = re[a] - tRe;
                    im[b] = im[a] - tIm;
                    re[a] += tRe;
                    im[a] += tIm;
                    float next = wRe * stepRe - wIm * stepIm;
                    wIm = wRe * stepIm + wIm * stepRe;
                    wRe = next;
                }
            }
        }
        if (inverse)
        {
            for (int i = 0; i < n; i++)
            {
                re[i] /= n;
                im[i] /= n;
            }
        }
    }
}
