// PhoneMic for Android - the sound effects done on the phone (when no PC that applies them is connected),
// and the equalizer curve maths shared with the settings screen.

package com.phonemic.app

import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.sin
import kotlin.math.sqrt

/**
 * Sound effects applied on the phone before the audio is sent, so they work with any PC:
 * rumble filter, noise gate, automatic volume, equalizer, de-esser, compressor with limiter - in that order.
 * The same tools as in the Windows app's "Advanced audio settings". Every switch is read from [MicState]
 * for each block, so changes apply while streaming.
 */
class VoiceEffects(private val sampleRate: Int, private val channels: Int) {

    companion object {
        /** Samples between two updates of the gate, de-esser and compressor curves. */
        private const val CONTROL = 8

        /** Where the six equalizer points sit until they are dragged, in Hz. */
        val EQ_FREQUENCIES = intArrayOf(80, 250, 800, 2500, 6000, 12000)
        /** Their widths (Q): wide shelves at the ends, one octave or so for the peaks. */
        val EQ_WIDTHS = floatArrayOf(0.7f, 1f, 1f, 1f, 1f, 0.7f)

        /** Gains of the ready-made curves, in the order of the preset list (0 = flat). */
        val EQ_PRESETS = arrayOf(
            floatArrayOf(0f, 0f, 0f, 0f, 0f, 0f),
            floatArrayOf(-6f, -2f, 0f, 3f, 2f, 0f),      // voice clarity
            floatArrayOf(3f, 2f, 0f, 0f, -2f, -1f),      // warm
            floatArrayOf(0f, 0f, 0f, 1f, 4f, 4f),        // bright
            floatArrayOf(-12f, -4f, 0f, 0f, 0f, 0f),     // bass cut
            floatArrayOf(-12f, -3f, 3f, 4f, -3f, -12f)   // radio
        )

        /** Filter coefficients (b0 b1 b2 a1 a2, normalised) for one point: shelves at the ends, peaks between. */
        fun design(rate: Int, frequency: Double, gainDb: Double, width: Double, lowShelf: Boolean, highShelf: Boolean): DoubleArray {
            val a = 10.0.pow(gainDb.coerceIn(-12.0, 12.0) / 40)
            val w = 2 * PI * frequency.coerceIn(20.0, rate * 0.45) / rate
            val cs = cos(w)
            val alpha = sin(w) / (2 * width.coerceIn(0.3, 6.0))
            val k = DoubleArray(5)
            val a0: Double
            if (lowShelf || highShelf) {
                val root = 2 * sqrt(a) * alpha
                if (lowShelf) {
                    a0 = (a + 1) + (a - 1) * cs + root
                    k[0] = a * ((a + 1) - (a - 1) * cs + root)
                    k[1] = 2 * a * ((a - 1) - (a + 1) * cs)
                    k[2] = a * ((a + 1) - (a - 1) * cs - root)
                    k[3] = -2 * ((a - 1) + (a + 1) * cs)
                    k[4] = (a + 1) + (a - 1) * cs - root
                } else {
                    a0 = (a + 1) - (a - 1) * cs + root
                    k[0] = a * ((a + 1) + (a - 1) * cs + root)
                    k[1] = -2 * a * ((a - 1) + (a + 1) * cs)
                    k[2] = a * ((a + 1) + (a - 1) * cs - root)
                    k[3] = 2 * ((a - 1) - (a + 1) * cs)
                    k[4] = (a + 1) - (a - 1) * cs - root
                }
            } else {
                a0 = 1 + alpha / a
                k[0] = 1 + alpha * a
                k[1] = -2 * cs
                k[2] = 1 - alpha * a
                k[3] = -2 * cs
                k[4] = 1 - alpha / a
            }
            for (n in 0 until 5) k[n] /= a0
            return k
        }

        /** What a whole curve does at one frequency, in dB. */
        fun responseDb(rate: Int, frequencies: FloatArray, gains: FloatArray, widths: FloatArray, frequency: Double): Double =
            responseDb(coefficients(rate, frequencies, gains, widths), rate, frequency)

        /**
         * The filters of the bands that are not flat, five numbers each (b0 b1 b2 a1 a2): designed once,
         * then evaluated at every point of the drawn curve.
         */
        fun coefficients(rate: Int, frequencies: FloatArray, gains: FloatArray, widths: FloatArray): DoubleArray {
            val bands = gains.indices.filter { gains[it] != 0f }
            val all = DoubleArray(bands.size * 5)
            for ((n, i) in bands.withIndex()) {
                val k = design(rate, frequencies[i].toDouble(), gains[i].toDouble(), widths[i].toDouble(), i == 0, i == gains.size - 1)
                System.arraycopy(k, 0, all, n * 5, 5)
            }
            return all
        }

        /** Gain in dB at one frequency of the filters from [coefficients]. */
        fun responseDb(filters: DoubleArray, rate: Int, frequency: Double): Double {
            val w = 2 * PI * frequency / rate
            val c1 = cos(w); val s1 = sin(w); val c2 = cos(2 * w); val s2 = sin(2 * w)
            var ratio = 1.0
            var k = 0
            while (k + 4 < filters.size) {
                val nr = filters[k] + filters[k + 1] * c1 + filters[k + 2] * c2
                val ni = -(filters[k + 1] * s1 + filters[k + 2] * s2)
                val dr = 1 + filters[k + 3] * c1 + filters[k + 4] * c2
                val di = -(filters[k + 3] * s1 + filters[k + 4] * s2)
                ratio *= max(nr * nr + ni * ni, 1e-12) / max(dr * dr + di * di, 1e-12)
                k += 5
            }
            return 10 * log10(ratio) // one logarithm for all bands
        }
    }

    /**
     * The block being processed, one float array per channel (-1..1), and its band above 5 kHz for the de-esser.
     * Grown when a block is longer.
     */
    private var work = Array(channels) { FloatArray(2048) }
    private var high = Array(channels) { FloatArray(2048) }

    // rumble filter: two high-pass stages at 80 Hz
    private val highPass = highPassCoefficients(80.0)
    private val highPassState = Array(channels) { DoubleArray(4) }

    // de-esser split at 5 kHz
    private val split = highPassCoefficients(min(5000.0, sampleRate * 0.3))
    private val splitState = Array(channels) { DoubleArray(2) }
    /** Level of the band above 5 kHz, followed fast up and slowly down. */
    private var sibilance = 0f

    // Gate. gateEnvelope: the level the gate follows; gateGain: what it applies now, moving towards gateTarget;
    // gateHold: samples left before it may start closing.
    private var gateEnvelope = 0f
    private var gateGain = 1f
    private var gateHold = 0
    private var gateTarget = 1f

    // The level curves (log10, pow) are worked out every CONTROL samples instead of every sample: the gains
    // move over milliseconds, so the difference cannot be heard, and older phones save most of the work.
    private var gatePhase = 0
    private var deEssPhase = 0
    private var deEssGain = 1f
    private var compressPhase = 0
    private var compressReduction = 0f
    private var compressGain = 1f

    // Automatic volume. agcPower: the loudness measured over about 0.3 s; agcGain: the volume applied.
    private var agcPower = 0f
    private var agcGain = 1f

    // Equalizer: one filter per point, whether it is flat (skipped), its state per channel, and the settings
    // the filters were made from (compared by reference: a new array means new filters).
    private val eqCoefficients = Array(EQ_FREQUENCIES.size) { DoubleArray(5) }
    private val eqFlat = BooleanArray(EQ_FREQUENCIES.size) { true }
    private val eqState = Array(channels) { Array(EQ_FREQUENCIES.size) { DoubleArray(2) } }
    private var eqGains: FloatArray? = null
    private var eqFrequencies: FloatArray? = null
    private var eqWidths: FloatArray? = null

    // Compressor + limiter (the limiter sees 1.5 ms ahead).
    // power: the compressor's loudness measure; reductionDb: its gain change now; limiterGain: the limiter's.
    // look: the look-ahead in samples (1.5 ms, at least 4); delay: the audio held back that long, per channel.
    private var power = 0f
    private var reductionDb = 0f
    private var limiterGain = 1f
    private val look = max(4, sampleRate * 15 / 10000)
    private val delay = Array(channels) { FloatArray(look) }
    private var delayAt = 0
    private val needs = FloatArray(look) { 1f } // what each sample inside the look-ahead needs
    private var heldGain = 1f                   // the lowest of those
    private var heldFor = 0

    // Which effects were on in the last block, so one that comes back starts fresh.
    private var gateWasOn = false
    private var autoGainWasOn = false
    private var compressorWasOn = false

    /** The factor of a one-pole smoother with the given time constant at this sample rate. */
    private fun smooth(seconds: Float): Float = exp(-1.0 / (seconds * sampleRate)).toFloat()

    /** A second-order (Butterworth, Q 0.707) high-pass at [frequency]: b0 b1 b2 a1 a2, normalised. */
    private fun highPassCoefficients(frequency: Double): DoubleArray {
        val w = 2 * PI * frequency / sampleRate
        val c = cos(w)
        val alpha = sin(w) / (2 * 0.7071)
        val a0 = 1 + alpha
        return doubleArrayOf((1 + c) / 2 / a0, -(1 + c) / a0, (1 + c) / 2 / a0, -2 * c / a0, (1 - alpha) / a0)
    }

    /** One second-order filter over a channel; the state lives in [state] at [offset]. */
    private fun biquad(samples: FloatArray, target: FloatArray, frames: Int, k: DoubleArray, state: DoubleArray, offset: Int) {
        var z1 = state[offset]
        var z2 = state[offset + 1]
        for (i in 0 until frames) {
            val x = samples[i].toDouble()
            val y = k[0] * x + z1
            z1 = k[1] * x - k[3] * y + z2
            z2 = k[2] * x - k[4] * y
            target[i] = y.toFloat()
        }
        if (z1.isNaN() || z1.isInfinite()) { z1 = 0.0; z2 = 0.0 }
        state[offset] = z1
        state[offset + 1] = z2
    }

    /**
     * Processes 16-bit little-endian interleaved audio in place: the volume first, then the effects that
     * are switched on (none when [effects] is false: a connected PC applies them, never twice). With an
     * effect on, the volume is applied in full precision, so turning the microphone up cannot clip before
     * the limiter has seen it.
     */
    fun process(chunk: ByteArray, length: Int, gain: Float, effects: Boolean) {
        val highPassOn = effects && MicState.fxHighPass.value
        val gateOn = effects && MicState.fxGate.value
        val autoGainOn = effects && MicState.fxAutoGain.value
        val equalizerOn = effects && MicState.fxEqualizer.value
        val deEsserOn = effects && MicState.fxDeEsser.value
        val compressorOn = effects && MicState.fxCompressor.value
        // An effect that was switched off starts from scratch when it comes back, not from where it was.
        if (!gateOn && gateWasOn) { gateEnvelope = 0f; gateGain = 1f; gateHold = 0; gateTarget = 1f }
        if (!autoGainOn && autoGainWasOn) { agcPower = 0f; agcGain = 1f }
        if (!compressorOn && compressorWasOn) {
            for (line in delay) line.fill(0f)
            needs.fill(1f)
            power = 0f; reductionDb = 0f; compressReduction = 0f; compressGain = 1f; limiterGain = 1f; heldGain = 1f; heldFor = 0
        }
        gateWasOn = gateOn
        autoGainWasOn = autoGainOn
        compressorWasOn = compressorOn
        if (!highPassOn && !gateOn && !autoGainOn && !equalizerOn && !deEsserOn && !compressorOn) {
            if (gain != 1f) {
                var g = 0
                while (g + 1 < length) {
                    val louder = (((chunk[g + 1].toInt() shl 8) or (chunk[g].toInt() and 0xFF)) * gain)
                        .toInt().coerceIn(-32768, 32767)
                    chunk[g] = louder.toByte()
                    chunk[g + 1] = (louder shr 8).toByte()
                    g += 2
                }
            }
            return
        }

        val frames = length / (2 * channels)
        if (frames <= 0) return
        if (work[0].size < frames) {
            work = Array(channels) { FloatArray(frames * 2) }
            high = Array(channels) { FloatArray(frames * 2) }
        }
        for (c in 0 until channels) {
            val target = work[c]
            var o = c * 2
            for (i in 0 until frames) {
                val sample = (chunk[o + 1].toInt() shl 8) or (chunk[o].toInt() and 0xFF)
                target[i] = sample / 32768f * gain
                o += channels * 2
            }
        }

        if (highPassOn) {
            for (c in 0 until channels) {
                biquad(work[c], work[c], frames, highPass, highPassState[c], 0)
                biquad(work[c], work[c], frames, highPass, highPassState[c], 2)
            }
        }
        if (gateOn) gate(frames, MicState.fxGateDb.value.toFloat())
        if (autoGainOn) autoGain(frames)
        if (equalizerOn) equalizer(frames)
        if (deEsserOn) deEss(frames, MicState.fxDeEsserAmount.value.coerceIn(0, 100) / 100f)
        if (compressorOn) {
            compress(frames, MicState.fxCompressorAmount.value.coerceIn(0, 100) / 100f, MicState.fxLimiterDb.value.toFloat())
        }

        for (c in 0 until channels) {
            val source = work[c]
            var o = c * 2
            for (i in 0 until frames) {
                val value = (source[i] * 32767f).roundToInt().coerceIn(-32768, 32767)
                chunk[o] = value.toByte()
                chunk[o + 1] = (value shr 8).toByte()
                o += channels * 2
            }
        }
    }

    /** The loudest channel at frame [i]. */
    private fun peakAt(i: Int, source: Array<FloatArray>): Float {
        var peak = 0f
        for (c in 0 until channels) peak = max(peak, abs(source[c][i]))
        return peak
    }

    /**
     * A downward expander (2.5 : 1): just under the threshold the sound is only a little quieter, further
     * down it falls away, by 30 dB at most. Lets go 0.2 s after the last sound. Same as in the Windows app.
     */
    private fun gate(frames: Int, thresholdDb: Float) {
        val threshold = thresholdDb.coerceIn(-70f, -10f)
        val envelopeRelease = smooth(0.05f)
        val attack = smooth(0.003f)
        val release = smooth(0.15f)
        val hold = sampleRate / 5
        val open = 10f.pow(threshold / 20f) // at or above this envelope the gate is open: no log needed
        for (i in 0 until frames) {
            val peak = peakAt(i, work)
            gateEnvelope = if (peak > gateEnvelope) peak else envelopeRelease * gateEnvelope + (1 - envelopeRelease) * peak
            val level = gateEnvelope + 1e-6f
            if (level >= open) {
                gateHold = hold
                gateTarget = 1f
            } else if (gateHold > 0) {
                gateHold--
                gateTarget = 1f
            } else if (gatePhase == 0) {
                val under = threshold - 20f * log10(level)
                gateTarget = 10f.pow(max(-30f, -1.5f * under) / 20f)
            }
            if (++gatePhase >= CONTROL) gatePhase = 0
            val k = if (gateTarget > gateGain) attack else release
            gateGain = k * gateGain + (1 - k) * gateTarget
            for (c in 0 until channels) work[c][i] *= gateGain
        }
    }

    /** Keeps speech near -20 dB: up slowly, down faster, between -6 and +18 dB. */
    private fun autoGain(frames: Int) {
        val measure = smooth(0.3f)
        val up = smooth(2.5f)
        val down = smooth(0.5f)
        for (i in 0 until frames) {
            var power = 0f
            for (c in 0 until channels) power += work[c][i] * work[c][i]
            power /= channels
            agcPower = measure * agcPower + (1 - measure) * power
            val level = sqrt(agcPower)
            if (level > 0.00316f) {
                val wanted = (0.1f / level).coerceIn(0.5f, 8f)
                val k = if (wanted > agcGain) up else down
                agcGain = k * agcGain + (1 - k) * wanted
            }
            for (c in 0 until channels) work[c][i] *= agcGain
        }
    }

    /** Six points: a bass shelf, four peaks, a treble shelf, each with its own frequency, gain and width. */
    private fun equalizer(frames: Int) {
        val gains = MicState.fxEqGains.value
        val frequencies = MicState.fxEqFrequencies.value
        val widths = MicState.fxEqWidths.value
        // Every change swaps in a new array, so a different reference means new filters.
        if (gains !== eqGains || frequencies !== eqFrequencies || widths !== eqWidths) {
            eqGains = gains
            eqFrequencies = frequencies
            eqWidths = widths
            for (b in EQ_FREQUENCIES.indices) {
                val gain = if (b < gains.size) gains[b] else 0f
                eqFlat[b] = gain == 0f
                val k = design(
                    sampleRate,
                    (if (b < frequencies.size) frequencies[b] else EQ_FREQUENCIES[b].toFloat()).toDouble(),
                    gain.toDouble(),
                    (if (b < widths.size) widths[b] else EQ_WIDTHS[b]).toDouble(),
                    b == 0, b == EQ_FREQUENCIES.size - 1
                )
                for (n in 0 until 5) eqCoefficients[b][n] = k[n]
            }
        }
        for (c in 0 until channels) {
            for (b in EQ_FREQUENCIES.indices) {
                if (!eqFlat[b]) biquad(work[c], work[c], frames, eqCoefficients[b], eqState[c][b], 0)
            }
        }
    }

    /** Turns the band above 5 kHz down (4:1) while it is louder than the threshold. */
    private fun deEss(frames: Int, amount: Float) {
        for (c in 0 until channels) biquad(work[c], high[c], frames, split, splitState[c], 0)
        val threshold = 10f.pow((-18f - 22f * amount) / 20f)
        val attack = smooth(0.001f)
        val release = smooth(0.06f)
        for (i in 0 until frames) {
            val peak = peakAt(i, high)
            val k = if (peak > sibilance) attack else release
            sibilance = k * sibilance + (1 - k) * peak
            val phase = deEssPhase
            if (++deEssPhase >= CONTROL) deEssPhase = 0
            if (sibilance <= threshold) {
                deEssGain = 1f
                continue
            }
            if (phase == 0 || deEssGain >= 1f) deEssGain = (threshold / sibilance).pow(0.75f)
            for (c in 0 until channels) work[c][i] += high[c][i] * (deEssGain - 1f)
        }
    }

    /**
     * Compressor (threshold and ratio follow one amount) with a limiter behind it. The compressor listens
     * to loudness (RMS over 10 ms), not to single peaks; the limiter sees 1.5 ms ahead and has turned down
     * by the time a peak arrives. Same as in the Windows app.
     */
    private fun compress(frames: Int, amount: Float, limiterDb: Float) {
        val threshold = -10f - 20f * amount
        val ratio = 2f + 4f * amount
        val knee = 6f
        val slope = 1f - 1f / ratio
        val makeup = -threshold * slope * 0.55f
        val ceiling = 10f.pow(limiterDb.coerceIn(-12f, 0f) / 20f) * 0.999f
        val attack = smooth(0.005f)
        val release = smooth(0.15f)
        val detector = smooth(0.01f)
        val limiterAttack = exp(-5.5 / look).toFloat()
        val limiterRelease = smooth(0.08f)
        for (i in 0 until frames) {
            val peak = peakAt(i, work)
            power = detector * power + (1 - detector) * peak * peak
            val update = compressPhase == 0
            if (++compressPhase >= CONTROL) compressPhase = 0
            if (update) {
                val level = 10f * log10(2f * power + 1e-12f)
                val over = level - threshold
                compressReduction = when {
                    over <= -knee / 2 -> 0f
                    over >= knee / 2 -> -slope * over
                    else -> -slope * (over + knee / 2) * (over + knee / 2) / (2 * knee)
                }
            }
            val k = if (compressReduction < reductionDb) attack else release
            reductionDb = k * reductionDb + (1 - k) * compressReduction
            if (update) compressGain = 10f.pow((reductionDb + makeup) / 20f)
            val gain = compressGain

            val after = peak * gain
            val needed = if (after > ceiling) ceiling / after else 1f
            if (needed <= heldGain) {
                heldGain = needed
                heldFor = look + 1
            } else {
                heldFor--
                if (heldFor <= 0) {
                    // The sample that set the mark has left; a smaller peak may still be inside the delay.
                    heldGain = 1f
                    for (k in 0 until look) if (needs[k] < heldGain) heldGain = needs[k]
                    if (needed < heldGain) heldGain = needed
                    heldFor = 1
                }
            }
            limiterGain = if (heldGain < limiterGain) limiterAttack * limiterGain + (1 - limiterAttack) * heldGain
            else limiterRelease * limiterGain + (1 - limiterRelease) * heldGain
            for (c in 0 until channels) {
                val line = delay[c]
                val value = line[delayAt] * limiterGain
                line[delayAt] = work[c][i] * gain
                work[c][i] = value.coerceIn(-ceiling, ceiling)
            }
            needs[delayAt] = needed // in step with the delay line
            delayAt++
            if (delayAt >= look) delayAt = 0
        }
    }
}
