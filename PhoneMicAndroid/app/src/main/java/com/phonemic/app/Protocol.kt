// PhoneMic for Android - the wire protocol: frame types, the encrypted channel, the Opus encoder and the
// pairing proofs. Protocol.cs in the Windows app is the other side and must stay in step with this file.

package com.phonemic.app

import java.io.DataInputStream
import java.io.InputStream
import java.io.OutputStream
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Frame types of the PMX2 protocol (everything after the key exchange is AES-256-GCM encrypted).
 *
 * Protocol version 3: the phone's hello carries the version in the upper four bits of its flags byte, and
 * the PC's first frame is VERSION. Both apps must speak the same version; a mismatch is reported by name.
 */
object Frame {
    /** The protocol version this app speaks; the PC must speak the same. */
    const val PROTOCOL = 3

    const val AUTH = 0x01            // PC -> phone: HMAC proving it knows the pairing key
    const val REQUEST_APPROVAL = 0x02 // PC -> phone: ask the user to allow this PC
    const val VERSION = 0x03         // PC -> phone, first frame: protocol version (1 byte)
    const val MUTE = 0x10            // both ways: 1 byte, 1 = muted
    const val STATUS = 0x11          // phone -> PC: battery %, charging, gain % (uint16), Opus bitrate (uint32)
    const val GAIN = 0x12            // PC -> phone: gain % (uint16)
    const val PING = 0x13            // PC -> phone: echoed back as PONG so the PC can time the link
    const val PONG = 0x14            // phone -> PC
    const val DELAY = 0x15           // PC -> phone: estimated end-to-end delay in ms (uint16)
    const val AUDIO_SETTINGS = 0x16  // both ways: the advanced audio settings as JSON, so both apps show the same
    const val PROFILE = 0x17         // phone -> PC: 1 = load, 2 = save; profile number
    const val UDP = 0x18             // PC -> phone: "audio may come as datagrams"; phone -> PC: its UDP port (uint16)
    const val UDP_HELLO = 0x19       // PC -> phone, as a datagram: "still listening" + datagrams received so far (uint32)
    const val LINK = 0x1A            // PC -> phone: share of audio packets lost lately, in 1/1000 (uint16)
    const val CALL = 0x1B            // phone -> PC: 1 = paused for a call on the phone, 0 = the call ended
    const val OK = 0x20              // phone -> PC: codec, rate, channels, key, proof index, phone proof, phone id, name
    const val DENIED = 0x21          // phone -> PC: 1 = wrong key, 2 = user declined, 3 = other version (+ phone's),
                                     // 4 = busy (another PC is being asked, or too many questions lately)
    const val AUDIO = 0x30           // phone -> PC: sequence number (uint64) + PCM chunk or one Opus packet
                                     // (as a datagram the sequence number is the datagram's counter)

    /** Audio codecs, as named in OK: uncompressed 16-bit PCM, or Opus. */
    const val CODEC_PCM = 0
    const val CODEC_OPUS = 1
}

/**
 * Encrypted, framed channel. Wire format per frame: uint16 length, then ciphertext + 16-byte tag.
 * The plaintext is one type byte followed by the payload. Nonce = direction byte, 3 zero bytes,
 * 64-bit frame counter, so a nonce never repeats under one session key.
 */
class SecureChannel(input: InputStream, private val output: OutputStream, key: ByteArray) {
    /** Reads whole frames from the connection. */
    private val data = DataInputStream(input)
    /** The session key (32 bytes from the handshake). */
    private val keySpec = SecretKeySpec(key, "AES")
    /** Seals the frames this phone sends on the connection (direction 1). */
    private val encryptor = Cipher.getInstance("AES/GCM/NoPadding")
    /** Opens the frames the PC sends on the connection (direction 2). */
    private val decryptor = Cipher.getInstance("AES/GCM/NoPadding")
    /** Counters of frames sent and received on the connection; they are the nonces, so both sides count alike. */
    private var sent = 0L
    private var received = 0L

    // Single packets beside the stream (audio over UDP) use the same key with directions of their own
    // (3: phone to PC, 4: PC to phone), so their nonces never repeat one of the stream's.
    private val datagramEncryptor = Cipher.getInstance("AES/GCM/NoPadding")
    private val datagramDecryptor = Cipher.getInstance("AES/GCM/NoPadding")

    // Scratch space reused for every packet sent (about a hundred a second while streaming), so sending
    // makes no garbage for the collector: plain text, the sealed frame, the nonce. GCMParameterSpec copies
    // the nonce, so reusing its array is safe.
    private var streamPlain = ByteArray(2048)
    private var streamFrame = ByteArray(2 + 2048 + 16)
    private val streamNonce = ByteArray(12)
    private var datagramPlain = ByteArray(2048)
    private val datagramNonce = ByteArray(12)

    /**
     * Seals one datagram into [datagramOut] (a bigger array replaces it when it is too small): an 8-byte
     * counter, then ciphertext + tag of the type byte and the first [length] bytes of [payload]. Returns its
     * length. The counter must never repeat. Not for several threads at once.
     */
    fun sealDatagram(counter: Long, type: Int, payload: ByteArray, length: Int): Int {
        if (datagramPlain.size < 1 + length) datagramPlain = ByteArray(1 + length)
        val plain = datagramPlain
        plain[0] = type.toByte()
        System.arraycopy(payload, 0, plain, 1, length)
        val total = 8 + 1 + length + 16
        if (datagramOut.size < total) datagramOut = ByteArray(total)
        val packet = datagramOut
        for (i in 0 until 8) packet[i] = (counter ushr (56 - 8 * i)).toByte()
        datagramEncryptor.init(Cipher.ENCRYPT_MODE, keySpec, GCMParameterSpec(128, nonce(datagramNonce, 3, counter)))
        return 8 + datagramEncryptor.doFinal(plain, 0, 1 + length, packet, 8)
    }

    /** Where [sealDatagram] puts the datagram; valid until the next call. */
    var datagramOut = ByteArray(8 + 2048 + 16)
        private set

    /**
     * Opens a datagram from the PC: (counter, type, payload), or null for anything not sealed with this session's
     * key.
     */
    fun openDatagram(packet: ByteArray, length: Int): Triple<Long, Int, ByteArray>? {
        if (length < 8 + 17) return null
        var counter = 0L
        for (i in 0 until 8) counter = (counter shl 8) or (packet[i].toLong() and 0xFF)
        return try {
            datagramDecryptor.init(Cipher.DECRYPT_MODE, keySpec, GCMParameterSpec(128, nonce(ByteArray(12), 4, counter)))
            val plain = datagramDecryptor.doFinal(packet, 8, length - 8)
            Triple(counter, plain[0].toInt() and 0xFF, plain.copyOfRange(1, plain.size))
        } catch (_: Exception) {
            null
        }
    }

    /** Writes the 12-byte nonce into [target]: direction byte, three zero bytes, 64-bit counter big-endian. */
    private fun nonce(target: ByteArray, direction: Int, counter: Long): ByteArray {
        target.fill(0)
        target[0] = direction.toByte()
        for (i in 0 until 8) target[4 + i] = (counter ushr (56 - 8 * i)).toByte()
        return target
    }

    /** Sends one frame: [type], then the first [length] bytes of [payload]. Safe from several threads. */
    @Synchronized
    fun send(type: Int, payload: ByteArray = ByteArray(0), length: Int = payload.size) {
        val plain = plainFor(1 + length)
        plain[0] = type.toByte()
        System.arraycopy(payload, 0, plain, 1, length)
        sendPlain(plain, 1 + length)
    }

    /** One block of sound on the connection: AUDIO, its sequence number, then the sound. */
    @Synchronized
    fun sendAudio(sequence: Long, payload: ByteArray, length: Int) {
        val plain = plainFor(9 + length)
        plain[0] = Frame.AUDIO.toByte()
        for (i in 0 until 8) plain[1 + i] = (sequence ushr (56 - 8 * i)).toByte()
        System.arraycopy(payload, 0, plain, 9, length)
        sendPlain(plain, 9 + length)
    }

    /** The scratch array for plain text, grown to at least [size] bytes. */
    private fun plainFor(size: Int): ByteArray {
        if (streamPlain.size < size) streamPlain = ByteArray(size)
        return streamPlain
    }

    // Callers hold the lock (send and sendAudio are synchronized).
    private fun sendPlain(plain: ByteArray, length: Int) {
        val sealedSize = length + 16
        if (sealedSize > 0xFFFF) throw java.io.IOException("frame too long")
        if (streamFrame.size < 2 + sealedSize) streamFrame = ByteArray(2 + sealedSize)
        val frame = streamFrame
        encryptor.init(Cipher.ENCRYPT_MODE, keySpec, GCMParameterSpec(128, nonce(streamNonce, 1, sent++)))
        val written = encryptor.doFinal(plain, 0, length, frame, 2)
        frame[0] = (written ushr 8).toByte()
        frame[1] = written.toByte()
        output.write(frame, 0, 2 + written)
        output.flush()
    }

    /** Blocks for the next frame; returns (type, payload). Throws when the peer is gone or tampering is detected. */
    fun receive(): Pair<Int, ByteArray> {
        val length = data.readUnsignedShort()
        val sealed = ByteArray(length)
        data.readFully(sealed)
        decryptor.init(Cipher.DECRYPT_MODE, keySpec, GCMParameterSpec(128, nonce(ByteArray(12), 2, received++)))
        val plain = decryptor.doFinal(sealed)
        if (plain.isEmpty()) throw java.io.IOException("empty frame")
        return (plain[0].toInt() and 0xFF) to plain.copyOfRange(1, plain.size)
    }
}

/**
 * Opus encoder running inside the app (Concentus, a Java port of libopus). Unlike the phone's own codec
 * service it adds no queueing of its own, takes 10 ms blocks, and can put a spare low-quality copy of each
 * block into the next packet, from which the PC rebuilds a packet lost on the way.
 */
class OpusEncoder(sampleRate: Int, private val channels: Int, bitrate: Int, lossy: Boolean) {
    companion object {
        /** Opus works only at these sample rates; other rates are sent uncompressed. */
        fun supports(sampleRate: Int) = sampleRate in intArrayOf(8000, 12000, 16000, 24000, 48000)
    }

    /** The Concentus encoder: tuned for voice in mono, for general audio in stereo. */
    private val encoder = io.github.jaredmdobson.concentus.OpusEncoder(
        sampleRate, channels,
        if (channels == 1) io.github.jaredmdobson.concentus.OpusApplication.OPUS_APPLICATION_VOIP
        else io.github.jaredmdobson.concentus.OpusApplication.OPUS_APPLICATION_AUDIO
    )
    /** The block as 16-bit samples (grown as needed) and the packet it is encoded into. */
    private var samples = ShortArray(0)
    private val packet = ByteArray(1500)

    /** The bitrate chosen in the settings (or automatically), before any adjustment to the network. */
    val baseBitrate: Int
    /** What the encoder is set to now, so [adapt] only passes on changes (-1: not set yet). */
    private var bitrateNow = 0
    private var lossNow = -1
    private var fecNow = false

    /** Spare copies make sense for one voice at a modest bitrate (see [adapt]). */
    private val fecByDefault: Boolean

    init {
        val automatic = (if (sampleRate >= 48000) 64000 else 32000) * channels
        baseBitrate = if (bitrate > 0) bitrate else automatic
        encoder.setComplexity(5) // plenty for speech, and light on the battery
        // Wi-Fi, one voice: packets may get lost, so carry the spare copies. Not for stereo or high
        // bitrates - expecting loss would push the encoder out of its full-quality (music) mode, and
        // the PC patches a lost packet there by continuing the sound instead.
        fecByDefault = lossy && channels == 1 && baseBitrate < 96000
        adapt(baseBitrate, 10, fecByDefault)
    }

    /**
     * Follows the network: [bitrate] in bit/s, [lossPercent] the share of packets the PC reports lost,
     * which sets how much of the bitrate goes to spare copies, and [fec] whether to carry them at all.
     * Only what changed is passed on to the encoder.
     */
    fun adapt(bitrate: Int, lossPercent: Int, fec: Boolean) {
        if (bitrate != bitrateNow) {
            encoder.setBitrate(bitrate)
            bitrateNow = bitrate
        }
        if (fec != fecNow) {
            encoder.setUseInbandFEC(fec)
            fecNow = fec
            lossNow = -1
        }
        if (fec && lossPercent != lossNow) {
            encoder.setPacketLossPercent(lossPercent)
            lossNow = lossPercent
        }
    }

    /** Whether spare copies are worth their bits when the network is fine. */
    val fecNormally get() = fecByDefault

    /** Encodes one block of 16-bit little-endian PCM (2.5, 5, 10 or 20 ms) into one packet. */
    fun encode(pcm: ByteArray, length: Int, onPacket: (ByteArray, Int) -> Unit) {
        val count = length / 2
        if (samples.size < count) samples = ShortArray(count)
        for (i in 0 until count) {
            samples[i] = ((pcm[2 * i + 1].toInt() shl 8) or (pcm[2 * i].toInt() and 0xFF)).toShort()
        }
        val size = encoder.encode(samples, 0, count / channels, packet, 0, packet.size)
        if (size > 0) onPacket(packet, size)
    }
}

/**
 * Pairing helpers shared by the handshake. The transcript is everything both sides sent in the clear
 * (magic, both nonces, both public keys), so a proof made for one connection is useless in another.
 */
object Pairing {
    /**
     * Labels mixed into the hashes so a phone proof, a PC proof and the code can never be mistaken for one another.
     * The PC uses the same.
     */
    private val PHONE_LABEL = "PMX3 phone".toByteArray(Charsets.US_ASCII)
    private val CODE_LABEL = "PMX3 code".toByteArray(Charsets.US_ASCII)

    /** What a PC that knows the key sends (one per key it holds). */
    fun pcProof(key: String, transcript: ByteArray): ByteArray = hmac(key, transcript)

    /** What this phone sends back, so the PC knows it is talking to the phone that gave it the key. */
    fun phoneProof(key: String, transcript: ByteArray): ByteArray = hmac(key, PHONE_LABEL + transcript)

    /**
     * Six digits from the session key, shown on both screens while the user decides. Somebody in the middle
     * of the connection would have a different session key on each side, so the two codes would differ.
     */
    fun code(sessionKey: ByteArray): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256").run { update(CODE_LABEL); update(sessionKey); digest() }
        val number = ((digest[0].toLong() and 0xFF) shl 24) or ((digest[1].toLong() and 0xFF) shl 16) or
            ((digest[2].toLong() and 0xFF) shl 8) or (digest[3].toLong() and 0xFF)
        val digits = String.format(java.util.Locale.ROOT, "%06d", number % 1_000_000)
        return digits.substring(0, 3) + " " + digits.substring(3)
    }

    /** HMAC-SHA256 of [data], keyed with the pairing key's text. */
    private fun hmac(key: String, data: ByteArray): ByteArray {
        val mac = javax.crypto.Mac.getInstance("HmacSHA256")
        mac.init(javax.crypto.spec.SecretKeySpec(key.toByteArray(Charsets.US_ASCII), "HmacSHA256"))
        return mac.doFinal(data)
    }
}
