package net.oxog.phonebox.deskpanel

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.roundToInt

/** A surface takes one decoder at a time: a player's turn comes once every player before it has let go of it. */
internal class SurfaceTurn(@Volatile private var before: SurfaceTurn?) {
    private val over = CountDownLatch(1)

    fun end() = over.countDown()

    /** False when one before still holds the surface: it then stays in the way of the players after this one too. */
    fun await(millis: Long): Boolean = freeBy(System.nanoTime() + millis * 1_000_000)

    private fun freeBy(until: Long): Boolean {
        val b = before ?: return true
        if (!b.over.await(until - System.nanoTime(), TimeUnit.NANOSECONDS) || !b.freeBy(until)) return false
        before = null
        return true
    }
}

/**
 * The computer's screen from the agent's /api/camera/video (H.264 in FLV, one frame a tag) decoded
 * straight onto a surface, each frame shown as soon as it is out: the WebView's own player kept every frame waiting
 * for a few hundred milliseconds.
 */
internal class ScreenVideoPlayer(
    private val open: () -> InputStream?,
    private val surface: Surface,
    private val onLive: (width: Int, height: Int) -> Unit,
    private val onEnd: (wasLive: Boolean) -> Unit,
    private val onStats: (Stats) -> Unit = {},
    before: ScreenVideoPlayer? = null,
) {
    /**
     * One second of the stream: frames shown and skipped, data received, how long the decoder took per frame, and how
     * much later than the stream's best the frames arrived (the link falling behind the picture).
     */
    class Stats(val fps: Int, val skipped: Int, val kbps: Int, val decodeMs: Int, val lagMs: Int)

    private val bytes = AtomicLong()
    private val lagSum = AtomicLong()
    private val lagCount = AtomicInteger()
    @Volatile private var stopped = false
    @Volatile private var input: InputStream? = null
    @Volatile private var live = false
    private val thread = Thread({ run() }, "screen-video")
    private val turn: SurfaceTurn = SurfaceTurn(before?.turn)

    fun start() = thread.start()

    /**
     * Never blocks the caller (the main thread): closing a TLS stream can wait on the network, so it is closed on a thread
     * of its own, and the decoder ends by itself. A surface that goes away before that only makes the decoder fail, which
     * ends it the same way.
     */
    fun stop() {
        stopped = true
        thread.interrupt()
        Thread({ try { input?.close() } catch (_: Exception) {} }, "screen-video-stop").start()
    }

    private fun run() {
        var codec: MediaCodec? = null
        var drain: Thread? = null
        try {
            val stream = DataInputStream(open()?.also { input = it } ?: return)
            if (stopped) return
            val flv = Flv(stream)
            var lengthSize = 4
            var best = Long.MAX_VALUE
            while (!stopped) {
                when (val tag = flv.next()) {
                    is Flv.Header -> {
                        if (codec != null) continue // the same header again
                        lengthSize = tag.lengthSize
                        if (!turn.await(2_000) || stopped) return
                        codec = decoder(tag)
                        val c = codec
                        drain = Thread({ drain(c, tag.width to tag.height) }, "screen-video-out").also { it.start() }
                    }
                    is Flv.Frame -> {
                        // arrival against the frame's own time: the smallest gap is the link at its best, the rest is lag
                        val gap = System.nanoTime() / 1_000_000 - tag.timeMs
                        if (gap < best) best = gap
                        lagSum.addAndGet(gap - best)
                        lagCount.incrementAndGet()
                        codec?.let { bytes.addAndGet(tag.data.size.toLong()); feed(it, tag.data, lengthSize) }
                    }
                }
            }
        } catch (_: Exception) {
            // the stream closed, the agent stopped it, or this phone's decoder gave up: the panel falls back
        } catch (_: OutOfMemoryError) {
            // a frame this phone has no room for: the view ends, the app goes on
        } finally {
            stopped = true
            drain?.interrupt()
            try { drain?.join(1000) } catch (_: InterruptedException) {}
            codec?.let { c -> try { c.stop() } catch (_: Exception) {}; try { c.release() } catch (_: Exception) {} }
            turn.end()
            try { input?.close() } catch (_: Exception) {}
            onEnd(live)
        }
    }

    private fun decoder(avc: Flv.Header): MediaCodec {
        val codec = MediaCodec.createDecoderByType(MIME)
        fun format(tuned: Boolean) = MediaFormat.createVideoFormat(MIME, avc.width, avc.height).apply {
            setByteBuffer("csd-0", ByteBuffer.wrap(START + avc.sps))
            setByteBuffer("csd-1", ByteBuffer.wrap(START + avc.pps))
            if (!tuned) return@apply
            if (Build.VERSION.SDK_INT >= 30) setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            if (Build.VERSION.SDK_INT >= 23) setInteger(MediaFormat.KEY_PRIORITY, 0)
            // Qualcomm decoders hold frames for reordering unless told the stream has none (it has no B-frames)
            if (codec.name.startsWith("OMX.qcom") || codec.name.startsWith("c2.qti")) {
                setInteger("vendor.qti-ext-dec-picture-order.enable", 1)
                setInteger("vendor.qti-ext-dec-low-latency.enable", 1)
            }
        }
        try {
            try { codec.configure(format(true), surface, null, 0) }
            catch (_: Exception) { codec.reset(); codec.configure(format(false), surface, null, 0) }
            codec.setVideoScalingMode(MediaCodec.VIDEO_SCALING_MODE_SCALE_TO_FIT)
            codec.start()
        } catch (e: Throwable) {
            // nobody else has it yet; an OutOfMemoryError too, which run() now survives, must not leave it allocated
            try { codec.release() } catch (_: Exception) {}
            throw e
        }
        return codec
    }

    // length-prefixed NAL units (FLV) to start codes (what the decoder reads), all of one frame in one buffer
    private fun feed(codec: MediaCodec, nals: ByteArray, lengthSize: Int) {
        val out = java.io.ByteArrayOutputStream(nals.size + 16)
        var pos = 0
        while (pos + lengthSize <= nals.size) {
            var n = 0
            for (i in 0 until lengthSize) n = (n shl 8) or (nals[pos + i].toInt() and 0xff)
            pos += lengthSize
            if (n <= 0 || pos + n > nals.size) break
            out.write(START)
            out.write(nals, pos, n)
            pos += n
        }
        val frame = out.toByteArray()
        while (!stopped) {
            val index = codec.dequeueInputBuffer(20_000)
            if (index < 0) continue
            val buffer = codec.getInputBuffer(index) ?: return
            buffer.clear()
            buffer.put(frame)
            codec.queueInputBuffer(index, 0, frame.size, System.nanoTime() / 1000, 0)
            return
        }
    }

    private fun drain(codec: MediaCodec, size: Pair<Int, Int>) {
        val info = MediaCodec.BufferInfo()
        var shown = 0
        var skipped = 0
        var decodeUs = 0L
        var since = System.nanoTime()
        try {
            while (!stopped) {
                val now = System.nanoTime()
                if (now - since >= 1_000_000_000L) {
                    val seconds = (now - since) / 1e9
                    val arrived = lagCount.getAndSet(0)
                    val lag = lagSum.getAndSet(0)
                    onStats(Stats((shown / seconds).roundToInt(), skipped, (bytes.getAndSet(0) * 8 / 1000 / seconds).roundToInt(),
                        if (shown > 0) (decodeUs / shown / 1000).toInt() else 0, if (arrived > 0) (lag / arrived).toInt() else 0))
                    shown = 0; skipped = 0; decodeUs = 0; since = now
                }
                var index = codec.dequeueOutputBuffer(info, 20_000)
                if (index < 0) continue
                // several frames out at once: only the newest is worth showing
                while (true) {
                    val next = codec.dequeueOutputBuffer(info, 0)
                    if (next < 0) break
                    codec.releaseOutputBuffer(index, false)
                    skipped++
                    index = next
                }
                codec.releaseOutputBuffer(index, true)
                shown++
                decodeUs += (System.nanoTime() / 1000 - info.presentationTimeUs).coerceAtLeast(0) // fed with the time it went in
                if (!live) { live = true; onLive(size.first, size.second) }
            }
        } catch (_: Exception) {
            stopped = true
            try { input?.close() } catch (_: Exception) {}
        } catch (_: OutOfMemoryError) {
            stopped = true
            try { input?.close() } catch (_: Exception) {}
        }
    }

    private companion object {
        const val MIME = "video/avc"
        val START = byteArrayOf(0, 0, 0, 1)
    }
}

/** The H.264 of an FLV stream: its header (picture size, SPS and PPS), then a frame a tag, as length-prefixed NAL units. */
internal class Flv(private val stream: DataInputStream) {
    sealed interface Tag
    class Header(val width: Int, val height: Int, val lengthSize: Int, val sps: ByteArray, val pps: ByteArray) : Tag
    class Frame(val timeMs: Long, val data: ByteArray) : Tag

    private var started = false
    private var width = 0
    private var height = 0

    /** Waits for the next header or frame; throws at the end of the stream, and on one that is not FLV with H.264. */
    fun next(): Tag {
        if (!started) {
            if (stream.readInt() ushr 8 != SIGNATURE) throw IOException("not FLV")
            stream.skipFully(9) // flags, header size, "size of the tag before": none
            started = true
        }
        while (true) {
            val type = stream.readUnsignedByte() and 0x1f
            val size = stream.readUnsignedByte() shl 16 or stream.readUnsignedShort()
            val low = stream.readUnsignedByte() shl 16 or stream.readUnsignedShort()
            val time = stream.readUnsignedByte().toLong() shl 24 or low.toLong()
            stream.skipFully(3) // stream id
            // a frame of the screen is far smaller: a length past this is a broken stream, and allocating it on a phone
            // short of memory would end the whole app (the panel, the clipboard and the notifications with it)
            if (size > MAX_TAG_BYTES) throw IOException("FLV tag of $size bytes")
            val body = ByteArray(size)
            stream.readFully(body)
            stream.skipFully(4) // size of this tag
            if (type == SCRIPT) {
                width = number(body, "width") ?: width
                height = number(body, "height") ?: height
            }
            if (type != VIDEO || size <= 5) continue
            if (body[0].toInt() and 0x0f != AVC) throw IOException("not H.264")
            when (body[1].toInt()) {
                0 -> return header(body)
                1 -> return Frame(time, body.copyOfRange(5, size))
            }
        }
    }

    // an AVCDecoderConfigurationRecord after the tag's 5 bytes
    private fun header(b: ByteArray): Header {
        if (width <= 0 || height <= 0) throw IOException("no picture size")
        val lengthSize = (b[9].toInt() and 3) + 1
        var p = 10
        fun sets(count: Int) = List(count) {
            val n = (b[p].toInt() and 0xff shl 8) or (b[p + 1].toInt() and 0xff)
            b.copyOfRange(p + 2, p + 2 + n).also { p += 2 + n }
        }
        val sps = sets(b[p++].toInt() and 31).firstOrNull()
        val pps = sets(b[p++].toInt() and 0xff).firstOrNull()
        return Header(width, height, lengthSize, sps ?: throw IOException("no SPS"), pps ?: throw IOException("no PPS"))
    }

    // the script tag names each value: a two-byte length, the name, 0 for "number", then a double
    private fun number(b: ByteArray, name: String): Int? {
        val key = byteArrayOf(0, name.length.toByte()) + name.toByteArray() + 0
        val at = (0..b.size - key.size - 8).firstOrNull { i -> key.indices.all { b[i + it] == key[it] } } ?: return null
        return ByteBuffer.wrap(b, at + key.size, 8).double.toInt()
    }

    private fun DataInputStream.skipFully(n: Int) = readFully(ByteArray(n))

    internal companion object {
        const val SIGNATURE = 0x464c56 // "FLV"
        /** The largest tag read; a frame of the screen at the agent's bit rates is far smaller. */
        const val MAX_TAG_BYTES = 4 * 1024 * 1024
        const val SCRIPT = 18
        const val VIDEO = 9
        const val AVC = 7
    }
}
