// PhoneMic for Android - unit test: pairing code and proof against the values of the Windows tests.

package com.phonemic.app

import org.junit.Assert.assertEquals
import org.junit.Test

/** The pairing code and the phone's proof must come out the same as on the PC (PhoneMicTests: PairingTests). */
class PairingVectorsTest {
    /** A fixed session key: bytes 0, 1, ..., 31. */
    private val sessionKey = ByteArray(32) { it.toByte() }
    /** A fixed handshake transcript: 40 bytes of i * 7. */
    private val transcript = ByteArray(40) { (it * 7).toByte() }

    /** The six-digit code shown on both screens. */
    @Test
    fun pairingCodeMatchesThePc() {
        assertEquals("117 226", Pairing.code(sessionKey))
    }

    /** The HMAC that shows the PC this phone holds a remembered pairing key. */
    @Test
    fun phoneProofMatchesThePc() {
        val proof = Pairing.phoneProof("0123456789abcdef0123456789abcdef", transcript)
        assertEquals(
            "7fe537cb09210f300c9c47b2322de21e31746fae910028184565ad4aaa79eb72",
            proof.joinToString("") { "%02x".format(it) }
        )
    }
}
