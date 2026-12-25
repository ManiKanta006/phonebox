package net.oxog.phonebox.deskpanel

/**
 * Small decisions of the power standby, kept free of Android types so they run on a plain JVM
 * (tools/test-bridge-checks.py). [MainActivity] applies them.
 */
object StandbyPolicy {
    const val WIFI_DATA = "wifi-data"

    /** What standby makes of the computer: there, gone, or not known (nothing is changed on that). */
    enum class Presence { PRESENT, ABSENT, UNKNOWN }

    /**
     * The data modes judge the computer by the time since its last answer. Those answers come from what the panel
     * itself asks - the live stream and the page's requests - and a paused panel (another app in front, the screen
     * off) asks nothing, so its silence says nothing about the computer: it is [Presence.UNKNOWN], never gone. Standby
     * then neither releases the screen nor, the computer answering later, pulls the panel back to the front over the
     * app the user opened. After the resume the silence counts again, so a computer that really went is still noticed.
     */
    fun dataPresence(resumed: Boolean, nowMs: Long, lastAnswerMs: Long, silenceMs: Long): Presence = when {
        nowMs - lastAnswerMs < silenceMs -> Presence.PRESENT
        !resumed -> Presence.UNKNOWN
        else -> Presence.ABSENT
    }

    fun modeForConnection(
        configuredMode: String, optedIn: Boolean, lastRoute: AgentLink.Route, hasPairedPc: Boolean,
    ): String = if (configuredMode == "off" && optedIn && lastRoute != AgentLink.Route.USB && hasPairedPc) {
        WIFI_DATA
    } else {
        configuredMode
    }

    fun graceElapsed(nowMs: Long, lostSinceMs: Long, graceMs: Long): Boolean =
        lostSinceMs != 0L && nowMs - lostSinceMs >= graceMs

    /**
     * Whether an answer from the computer should post an immediate standby tick instead of waiting for the next
     * periodic one. Both data standby modes react when the screen hold was released. While the computer
     * is locked, ADB data standby still considers it absent, so an immediate tick would probe again at once
     * and the probes would repeat back to back without the standbyPollMs pause; the unlock edge posts its own tick.
     */
    fun tickOnHostAnswer(mode: String, hostAlive: Boolean, hostLocked: Boolean): Boolean =
        !hostAlive && (mode == WIFI_DATA || (mode == "data" && !hostLocked))
}
