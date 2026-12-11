// PhoneMic for Android - unit test: the equalizer curve against the vectors shared with the Windows tests.

package com.phonemic.app

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The equalizer curve must be the one the Windows app draws and applies. Both apps are checked against
 * the same file (dsp-vectors.json, also in the Windows tests), so a change on one side cannot drift away
 * from the other unnoticed.
 */
class EqualizerVectorsTest {

    /** A JSON array of numbers as floats. */
    private fun floats(array: JSONArray) = FloatArray(array.length()) { array.getDouble(it).toFloat() }

    /** The curve of every case in dsp-vectors.json, probed at each frequency, is within 0.05 dB of the reference. */
    @Test
    fun curveMatchesTheSharedVectors() {
        val text = javaClass.classLoader!!.getResourceAsStream("dsp-vectors.json")!!.bufferedReader().readText()
        val cases = JSONObject(text).getJSONArray("cases")
        assertTrue(cases.length() > 0)
        for (n in 0 until cases.length()) {
            val case = cases.getJSONObject(n)
            val rate = case.getInt("rate")
            val frequencies = floats(case.getJSONArray("frequencies"))
            val gains = floats(case.getJSONArray("gains"))
            val widths = floats(case.getJSONArray("widths"))
            val probe = case.getJSONArray("probe")
            val expected = case.getJSONArray("expected")
            for (i in 0 until probe.length()) {
                val actual = VoiceEffects.responseDb(rate, frequencies, gains, widths, probe.getDouble(i))
                assertEquals("case $n at ${probe.getDouble(i)} Hz", expected.getDouble(i), actual, 0.05)
            }
        }
    }
}
