package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.Closeable
import java.io.OutputStream
import java.net.Socket
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/** The trackpad socket's state: a close never waits for a writer, and never closes the socket on the caller's thread. */
class TrackpadConnectionTest {
    private val closed = ArrayList<Closeable>()
    private val connection = TrackpadConnection(closeOff = { synchronized(closed) { closed.add(it) } })

    /** A Wi-Fi that stalled with the send buffer full: a write blocks until it is let go. */
    private class StuckStream : OutputStream() {
        val writing = CountDownLatch(1)
        val letGo = CountDownLatch(1)
        override fun write(b: Int) { writing.countDown(); letGo.await(30, TimeUnit.SECONDS) }
        override fun write(b: ByteArray, off: Int, len: Int) { writing.countDown(); letGo.await(30, TimeUnit.SECONDS) }
    }

    @Test
    fun aCloseReturnsAtOnceWhileAWriteIsStuck() {
        val socket = Socket()
        val stream = StuckStream()
        assertTrue(connection.install(socket, stream, connection.generation()) { true })
        val writer = Thread { connection.write(byteArrayOf(1, 2, 3)) }.apply { start() }
        assertTrue(stream.writing.await(5, TimeUnit.SECONDS))
        val started = System.nanoTime()
        connection.close()
        val tookMs = (System.nanoTime() - started) / 1_000_000
        assertTrue("close() waited $tookMs ms for the writer", tookMs < 1_000)
        assertEquals(listOf<Closeable>(socket), synchronized(closed) { closed.toList() }) // handed off, not closed here
        stream.letGo.countDown()
        writer.join(5_000)
    }

    @Test
    fun aConnectThatFinishesAfterACloseDoesNotKeepItsSocket() {
        val gen = connection.generation()
        connection.close() // a pause while the connect was under way
        val late = Socket()
        assertFalse(connection.install(late, OutputStream.nullOutputStream(), gen) { true })
        assertEquals(listOf<Closeable>(late), synchronized(closed) { closed.toList() })
        assertFalse(connection.write(byteArrayOf(1)))
    }

    @Test
    fun aPausedPanelOpensNothingUntilItResumes() {
        connection.pause()
        assertFalse(connection.install(Socket(), OutputStream.nullOutputStream(), connection.generation()) { true }) // a tap's late timer
        connection.resume()
        assertTrue(connection.install(Socket(), OutputStream.nullOutputStream(), connection.generation()) { true })
    }

    @Test
    fun nothingIsKeptAfterTheShutdown() {
        connection.shutdown()
        assertFalse(connection.install(Socket(), OutputStream.nullOutputStream(), connection.generation()) { true })
    }

    @Test
    fun theReadersOwnEndClosesOnlyItsSocket() {
        val first = Socket()
        assertTrue(connection.install(first, OutputStream.nullOutputStream(), connection.generation()) { true })
        connection.close(Socket()) // an older socket's reader ending: not this one
        assertTrue(connection.write(byteArrayOf(1)))
        connection.close(first)
        assertFalse(connection.write(byteArrayOf(1)))
    }
}
