package net.oxog.phonebox.deskpanel

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.media.AudioAttributes
import android.media.AudioDeviceInfo
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.os.Build
import android.os.Handler
import android.os.Looper

/**
 * The phone mic with a Bluetooth headset's microphone (the agent's phoneMic.bluetooth): while on, the phone holds a
 * call-style (SCO) link to the connected headset, so a recording with a voice source ("mic", "mic-voice-communication"),
 * the agent's scrcpy-server among them, comes from the headset instead of the phone's own microphone (a Boox Poke5 has
 * none). Bluetooth cannot carry music and a call at once: while the link is open everything the phone plays, the
 * computer audio included, goes over it at call quality, so the panel opens it only while the phone mic is on and not
 * muted. The call audio mode keeps that sound in the headset rather than on a speaker the phone may not have.
 *
 * [set] can be called again while on: it opens the link again if the headset dropped it (switched off and back on).
 * Android ends the link by itself when this app's process dies.
 */
class BluetoothMic(context: Context, private val onRoute: (linkUp: Boolean) -> Unit) {
    private val app = context.applicationContext
    private val audio = app.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private val main = Handler(Looper.getMainLooper())
    private var on = false
    private var modeBefore = AudioManager.MODE_NORMAL
    /**
     * Set by [release]: a [set] the bridge queued before teardown runs after it, and must not register the receiver
     * again or reopen the link and the silence track, as nothing would release them later.
     */
    private var released = false
    /** The link's last reported state (null before the first broadcast), replayed by [set] to a reloaded panel. */
    private var lastRoute: Boolean? = null

    /**
     * The headset's call link came up or went down: sound already playing stays on the way it was opened on (a
     * WebView's audio output does not follow), so the panel is told to open its output again ([onRoute], with
     * whether the link is up: the panel opens it differently then, see controls.js reopenListenOutput).
     * Registered at the first open, kept until [release]: the "down" comes after close.
     */
    private var watching: BroadcastReceiver? = null

    private fun watchLink() {
        if (watching != null) return
        val r = object : BroadcastReceiver() {
            // the first one is the last state (sticky): it tells the panel where the link stands at once
            override fun onReceive(c: Context, i: Intent) {
                when (i.getIntExtra(AudioManager.EXTRA_SCO_AUDIO_STATE, AudioManager.SCO_AUDIO_STATE_ERROR)) {
                    AudioManager.SCO_AUDIO_STATE_CONNECTED -> { lastRoute = true; onRoute(true) }
                    AudioManager.SCO_AUDIO_STATE_DISCONNECTED -> { lastRoute = false; onRoute(false) }
                }
            }
        }
        val filter = IntentFilter(AudioManager.ACTION_SCO_AUDIO_STATE_UPDATED)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) app.registerReceiver(r, filter, Context.RECEIVER_NOT_EXPORTED)
        else app.registerReceiver(r, filter)
        watching = r
    }

    fun set(want: Boolean) {
        main.post {
            if (released) return@post
            when {
                // Android 11 puts the mode back to normal 6 s after it was set unless the app itself plays or records
                // (the agent records as the shell user); then music leaves the link and the headset goes silent
                want && (!on || !linkUp() || audio.mode != AudioManager.MODE_IN_COMMUNICATION) -> open()
                !want && on -> close()
            }
            // A panel reloaded while the link is up (another computer chosen) starts out assuming no link, and no
            // broadcast comes until the link changes: tell it where the link stands (the panel ignores a repeat). Not a
            // "link up" just after close(): the "down" broadcast is on its way.
            lastRoute?.let { if (on || !it) onRoute(it) }
        }
    }

    /** Whether the link is held (main thread). */
    val isOn: Boolean get() = on

    /** From onDestroy (main thread): lets go of the link and the call mode at once. */
    fun release() {
        released = true
        if (on) close()
        watching?.let { runCatching { app.unregisterReceiver(it) } }
        watching = null
    }

    private fun linkUp(): Boolean =
        if (Build.VERSION.SDK_INT >= 31) audio.communicationDevice?.type == AudioDeviceInfo.TYPE_BLUETOOTH_SCO
        else {
            // isBluetoothScoOn answers an app with the flag it set itself, not the link: the last SCO state broadcast
            // (sticky) says whether the link is up or still coming up
            val last = app.registerReceiver(null, IntentFilter(AudioManager.ACTION_SCO_AUDIO_STATE_UPDATED))
            val state = last?.getIntExtra(AudioManager.EXTRA_SCO_AUDIO_STATE, AudioManager.SCO_AUDIO_STATE_ERROR)
            state == AudioManager.SCO_AUDIO_STATE_CONNECTED || state == AudioManager.SCO_AUDIO_STATE_CONNECTING
        }

    private fun open() {
        watchLink()
        if (!on) modeBefore = audio.mode
        if (Build.VERSION.SDK_INT >= 31) {
            val headset = audio.availableCommunicationDevices.firstOrNull { it.type == AudioDeviceInfo.TYPE_BLUETOOTH_SCO }
            if (headset == null) { if (on) close(); return } // no headset now: the next call tries again
            audio.mode = AudioManager.MODE_IN_COMMUNICATION
            // a retry that fails after an earlier success must also let go of the silence track and the link: once
            // on is false, neither set(false) nor release() would close them
            if (!audio.setCommunicationDevice(headset)) { if (on) close() else audio.mode = modeBefore; return }
        } else {
            if (!audio.isBluetoothScoAvailableOffCall) { if (on) close(); return }
            audio.mode = AudioManager.MODE_IN_COMMUNICATION
            // Android counts the starts of each app and ends the link only when the stops match them
            @Suppress("DEPRECATION") if (on) audio.stopBluetoothSco()
            @Suppress("DEPRECATION") audio.startBluetoothSco()
            @Suppress("DEPRECATION") audio.isBluetoothScoOn = true
        }
        on = true
        holdMode()
    }

    /**
     * A silent voice-call track, looped from a static buffer (no thread): while it plays, this app counts as being in
     * the call and Android keeps the mode it set (see [set]).
     */
    private var silence: AudioTrack? = null

    private fun holdMode() {
        if (silence != null) return
        silence = try {
            val rate = 16_000
            val frames = rate / 10
            val bytes = frames * 2
            // the constructor, not AudioTrack.Builder (API 23): the app runs from API 21
            AudioTrack(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION)
                    .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build(),
                AudioFormat.Builder()
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setSampleRate(rate)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_MONO).build(),
                bytes, AudioTrack.MODE_STATIC, AudioManager.AUDIO_SESSION_ID_GENERATE,
            ).apply {
                write(ByteArray(bytes), 0, bytes)
                setLoopPoints(0, frames, -1)
                play()
            }
        } catch (_: Exception) { null } // without it the mode may drop; set() puts it back on the next call
    }

    private fun dropSilence() {
        silence?.let { runCatching { it.stop() }; it.release() }
        silence = null
    }

    private fun close() {
        dropSilence()
        if (Build.VERSION.SDK_INT >= 31) audio.clearCommunicationDevice()
        else {
            @Suppress("DEPRECATION") audio.isBluetoothScoOn = false
            @Suppress("DEPRECATION") audio.stopBluetoothSco()
        }
        audio.mode = modeBefore
        on = false
    }
}
