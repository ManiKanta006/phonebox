package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.DataInputStream
import java.io.IOException
import java.nio.ByteBuffer

class FlvTest {
    private val sps = byteArrayOf(0x67, 0x42, 0x00, 0x28)
    private val pps = byteArrayOf(0x68, 0x01)
    private val start = "FLV".toByteArray() + byteArrayOf(1, 1, 0, 0, 0, 9, 0, 0, 0, 0)
    private val config = byteArrayOf(0x17, 0, 0, 0, 0, 1, 0x42, 0, 0x28, -1, -31, 0, 4) + sps + byteArrayOf(1, 0, 2) + pps

    private fun tag(type: Int, time: Long, body: ByteArray) = byteArrayOf(type.toByte(),
        (body.size shr 16).toByte(), (body.size shr 8).toByte(), body.size.toByte(),
        (time shr 16).toByte(), (time shr 8).toByte(), time.toByte(), (time shr 24).toByte(), 0, 0, 0) + body +
        ByteBuffer.allocate(4).putInt(body.size + 11).array()

    private fun value(name: String, v: Double) =
        byteArrayOf(0, name.length.toByte()) + name.toByteArray() + 0 + ByteBuffer.allocate(8).putDouble(v).array()

    private fun script() = tag(18, 0, byteArrayOf(2, 0, 10) + "onMetaData".toByteArray() + value("duration", 0.0) +
        value("width", 1920.0) + value("height", 1080.0) + value("videodatarate", 7812.5))

    private fun read(bytes: ByteArray) = Flv(DataInputStream(ByteArrayInputStream(bytes)))

    @Test fun theHeaderThenEachFrameWithItsTime() {
        // more than 2^24 ms: the time's top byte sits after the other three
        val late = 0x01000021L
        val flv = read(start + script() + tag(9, 0, config) + tag(9, 0, byteArrayOf(0x17, 1, 0, 0, 0, 0, 0, 0, 1, 9)) +
            tag(8, 5, byteArrayOf(1, 2, 3)) + tag(9, late, byteArrayOf(0x27, 1, 0, 0, 0, 0, 0, 0, 2, 7, 8)))
        val header = flv.next() as Flv.Header
        assertEquals(1920 to 1080, header.width to header.height)
        assertEquals(4, header.lengthSize)
        assertArrayEquals(sps, header.sps)
        assertArrayEquals(pps, header.pps)
        assertArrayEquals(byteArrayOf(0, 0, 0, 1, 9), (flv.next() as Flv.Frame).data)
        val second = flv.next() as Flv.Frame
        assertEquals(late, second.timeMs)
        assertArrayEquals(byteArrayOf(0, 0, 0, 2, 7, 8), second.data)
        assertThrows(IOException::class.java) { flv.next() }
    }

    @Test fun anythingElseIsRefused() {
        assertThrows(IOException::class.java) { read(ByteArray(32)).next() }
        assertThrows(IOException::class.java) { read(start + tag(9, 0, byteArrayOf(0x12, 1, 0, 0, 0, 0))).next() }
        assertThrows(IOException::class.java) { read(start + tag(9, 0, config)).next() } // no picture size
    }

    @Test fun aTagLongerThanAnyFrameIsABrokenStreamAndNothingIsAllocatedForIt() {
        val size = Flv.MAX_TAG_BYTES + 1
        // only the tag's header: a reader that allocated and read the body would fail at the end of the stream instead
        val head = byteArrayOf(9, (size shr 16).toByte(), (size shr 8).toByte(), size.toByte(), 0, 0, 0, 0, 0, 0, 0)
        val e = assertThrows(IOException::class.java) { read(start + head).next() }
        assertEquals("FLV tag of $size bytes", e.message)
        // the largest allowed one is still read
        val body = ByteArray(Flv.MAX_TAG_BYTES).also { it[0] = 0x17; it[1] = 2 } // an AVC end-of-sequence tag: skipped
        assertThrows(java.io.EOFException::class.java) { read(start + tag(9, 0, body)).next() }
    }
}
