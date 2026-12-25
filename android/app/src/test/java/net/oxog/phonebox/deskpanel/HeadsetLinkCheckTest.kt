package net.oxog.phonebox.deskpanel

import net.oxog.phonebox.deskpanel.HeadsetLinkCheck.Answer
import net.oxog.phonebox.deskpanel.HeadsetLinkCheck.Verdict
import org.junit.Assert.assertEquals
import org.junit.Test

/** The headset's call link while the panel is in the background: kept while the agent wants it, ended otherwise. */
class HeadsetLinkCheckTest {
    private fun decide(a: Answer?, now: Long = 15_000, last: Long = 15_000) = HeadsetLinkCheck.decide(a, now, last)

    @Test
    fun thisPhonesLiveUnmutedMicKeepsTheLink() {
        assertEquals(Verdict.KEEP, decide(Answer(bluetooth = true, state = "live", muted = false)))
        assertEquals(Verdict.KEEP, decide(Answer(bluetooth = true, state = "connecting", muted = false)))
    }

    @Test
    fun aMuteThenAnUnmuteClosesTheLinkAndOpensItAgain() {
        val live = Answer(bluetooth = true, state = "live", muted = false)
        assertEquals(Verdict.KEEP, decide(live, now = 15_000))
        assertEquals(Verdict.CLOSE_AND_ASK, decide(live.copy(muted = true), now = 30_000)) // muted: closed, still asking
        assertEquals(Verdict.CLOSE_AND_ASK, decide(live.copy(muted = true), now = 300_000, last = 300_000))
        assertEquals(Verdict.KEEP, decide(live, now = 315_000, last = 315_000)) // unmuted: opened again
    }

    @Test
    fun aMicOffOrAnotherPhoneStopsTheChecks() {
        assertEquals(Verdict.CLOSE_AND_STOP, decide(Answer(bluetooth = true, state = "off", muted = false)))
        assertEquals(Verdict.CLOSE_AND_STOP, decide(Answer(bluetooth = true, state = null, muted = false))) // switched off
        assertEquals(Verdict.CLOSE_AND_STOP, decide(Answer(bluetooth = false, state = "live", muted = false))) // another phone
        assertEquals(Verdict.CLOSE_AND_STOP, decide(Answer(bluetooth = false, state = "live", muted = true)))
    }

    @Test
    fun noAnswerEndsTheLinkOnlyAfterAboutAMinute() {
        assertEquals(Verdict.KEEP, decide(null, now = 59_999, last = 0)) // a moment without the computer
        assertEquals(Verdict.CLOSE_AND_STOP, decide(null, now = 60_000, last = 0)) // nothing can record over adb now
    }
}
