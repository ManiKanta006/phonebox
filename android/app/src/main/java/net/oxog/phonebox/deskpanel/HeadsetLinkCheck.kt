package net.oxog.phonebox.deskpanel

/**
 * The headset's call link (BluetoothMic) while the panel is in the background. Its page hears nothing from the agent
 * then, so a phone mic stopped or muted on the computer cannot end the link from there: the panel asks the agent's
 * state itself every [EVERY_MS] (MainActivity) and acts on [decide]. The recording itself (the agent's scrcpy-server)
 * goes on with the panel hidden, so the link is kept, or opened again after an unmute, while the agent wants it.
 */
object HeadsetLinkCheck {
    const val EVERY_MS = 15_000L
    /** With no answer this long (computer asleep, cable out) nothing can be recording over adb: the link ends. */
    const val NO_ANSWER_MS = 60_000L

    enum class Verdict {
        /** The link is wanted: keep it, or open it again (after an unmute). */
        KEEP,
        /** Muted: no link now, but the recording goes on, so keep asking. */
        CLOSE_AND_ASK,
        /** The mic is off, records another phone, or nobody answered for a minute: no link, and no more asking. */
        CLOSE_AND_STOP,
    }

    /** The agent's phoneMic as this phone gets it in /api/state; null when no answer came. */
    data class Answer(val bluetooth: Boolean, val state: String?, val muted: Boolean)

    fun decide(answer: Answer?, nowMs: Long, lastAnswerMs: Long): Verdict = when {
        answer == null -> if (nowMs - lastAnswerMs >= NO_ANSWER_MS) Verdict.CLOSE_AND_STOP else Verdict.KEEP
        // the same test as the page's syncBluetoothMic, with the mute apart
        !answer.bluetooth || (answer.state != "live" && answer.state != "connecting") -> Verdict.CLOSE_AND_STOP
        answer.muted -> Verdict.CLOSE_AND_ASK
        else -> Verdict.KEEP
    }
}
