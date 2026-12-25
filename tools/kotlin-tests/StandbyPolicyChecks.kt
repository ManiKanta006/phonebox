package net.oxog.phonebox.deskpanel

// JVM checks for the power standby's small decisions: StandbyPolicy.kt. Run with: python3 tools/test-bridge-checks.py

private var passed = 0
private fun check(name: String, ok: Boolean) {
    if (!ok) throw AssertionError("FAIL: $name")
    passed++
    println("PASS: $name")
}

fun main() {
    check("data standby, screen released, computer unlocked: an answer posts an immediate tick",
        StandbyPolicy.tickOnHostAnswer("data", hostAlive = false, hostLocked = false))
    check("a locked computer's answer posts no immediate tick (no back-to-back probes)",
        !StandbyPolicy.tickOnHostAnswer("data", hostAlive = false, hostLocked = true))
    check("an answer while the hold is already taken posts no tick",
        !StandbyPolicy.tickOnHostAnswer("data", hostAlive = true, hostLocked = false))
    check("power standby never reacts to an answer", !StandbyPolicy.tickOnHostAnswer("power", hostAlive = false, hostLocked = false))
    check("standby off never reacts to an answer", !StandbyPolicy.tickOnHostAnswer("off", hostAlive = false, hostLocked = false))
    val usb = AgentLink.Route.USB
    val wifi = AgentLink.Route.WIFI
    val none = AgentLink.Route.NONE
    check("direct Wi-Fi standby is opt-in", StandbyPolicy.modeForConnection("off", false, wifi, true) == "off")
    check("an unpaired panel stays off", StandbyPolicy.modeForConnection("off", true, wifi, false) == "off")
    check("opted-in panel on USB waits for a route change", StandbyPolicy.modeForConnection("off", true, usb, true) == "off")
    check("the same opted-in panel uses data standby over Wi-Fi",
        StandbyPolicy.modeForConnection("off", true, wifi, true) == StandbyPolicy.WIFI_DATA)
    check("an opted-in paired panel can start offline",
        StandbyPolicy.modeForConnection("off", true, none, true) == StandbyPolicy.WIFI_DATA)
    check("the configured ADB standby mode wins", StandbyPolicy.modeForConnection("power", true, wifi, true) == "power")
    check("no timeout without an outstanding loss",
        !StandbyPolicy.graceElapsed(nowMs = 121_000, lostSinceMs = 0, graceMs = 30_000))
    check("a brief interruption stays inside the configured grace period",
        !StandbyPolicy.graceElapsed(nowMs = 30_999, lostSinceMs = 1_000, graceMs = 30_000))
    check("the default grace expires after 30 seconds",
        StandbyPolicy.graceElapsed(nowMs = 31_000, lostSinceMs = 1_000, graceMs = 30_000))
    check("a shorter configured grace is honored",
        StandbyPolicy.graceElapsed(nowMs = 6_000, lostSinceMs = 1_000, graceMs = 5_000))
    check("a direct Wi-Fi reply restores the hold even while the computer is locked",
        StandbyPolicy.tickOnHostAnswer(StandbyPolicy.WIFI_DATA, hostAlive = false, hostLocked = true))

    val present = StandbyPolicy.Presence.PRESENT
    val absent = StandbyPolicy.Presence.ABSENT
    val unknown = StandbyPolicy.Presence.UNKNOWN
    check("a recent answer means the computer is there, paused or not",
        StandbyPolicy.dataPresence(resumed = false, nowMs = 20_000, lastAnswerMs = 15_000, silenceMs = 12_000) == present &&
            StandbyPolicy.dataPresence(resumed = true, nowMs = 20_000, lastAnswerMs = 15_000, silenceMs = 12_000) == present)
    check("a paused panel's silence is unknown, never gone: no release, so no wake over the app the user opened",
        StandbyPolicy.dataPresence(resumed = false, nowMs = 600_000, lastAnswerMs = 1_000, silenceMs = 12_000) == unknown)
    check("in front, the same silence means gone",
        StandbyPolicy.dataPresence(resumed = true, nowMs = 600_000, lastAnswerMs = 1_000, silenceMs = 12_000) == absent)
    check("a computer that went while the panel was paused is still noticed after the resume, once the grace is over",
        StandbyPolicy.dataPresence(resumed = true, nowMs = 631_000, lastAnswerMs = 1_000, silenceMs = 12_000) == absent &&
            StandbyPolicy.graceElapsed(nowMs = 631_000, lostSinceMs = 601_000, graceMs = 30_000))
    check("in front, 12 s without an answer is gone and a moment less is not",
        StandbyPolicy.dataPresence(resumed = true, nowMs = 13_000, lastAnswerMs = 1_000, silenceMs = 12_000) == absent &&
            StandbyPolicy.dataPresence(resumed = true, nowMs = 12_999, lastAnswerMs = 1_000, silenceMs = 12_000) == present)

    println("$passed standby policy checks passed")
}
