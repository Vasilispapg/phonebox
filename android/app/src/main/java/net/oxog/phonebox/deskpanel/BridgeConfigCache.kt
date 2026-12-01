package net.oxog.phonebox.deskpanel

/**
 * Whether one of the computer's bridge switches ("Show phone notifications" by default; "clipboard" for the clipboard) is on,
 * asked of the agent (/api/config) at most once a minute.
 * Not knowing counts as on: a notification is tried, the agent refuses it with 403 if the switch is off, and if the computer
 * cannot be reached the short delivery queue holds it. A known "off" stays off through an unreachable agent.
 */
class BridgeConfigCache private constructor(private val flag: String, private val clock: () -> Long) {
    /** The cache of the notification switch. */
    constructor(clock: () -> Long) : this("notifications", clock)

    private var known: Boolean? = null
    private var nextAsk = 0L

    fun notificationsOn(fetch: () -> String?): Boolean = isOn(fetch)

    @Synchronized
    fun isOn(fetch: () -> String?): Boolean {
        val now = clock()
        if (now >= nextAsk) {
            val answer = try { fetch()?.let { BridgeClip.bridgeFlag(it, flag) } } catch (_: Exception) { null }
            if (answer != null) { known = answer; nextAsk = now + ASK_AGAIN_MS } else nextAsk = now + RETRY_MS
        }
        return known ?: true
    }

    /** The agent answered a send with 403: it is off, whatever the last config said; ask again in a minute. */
    @Synchronized
    fun markOff() { known = false; nextAsk = clock() + ASK_AGAIN_MS }

    /** A send went through: it is on. */
    @Synchronized
    fun markOn() { known = true; nextAsk = clock() + ASK_AGAIN_MS }

    companion object {
        /** The cache of the computer's clipboard switch. */
        fun forClipboard(clock: () -> Long) = BridgeConfigCache("clipboard", clock)

        private const val ASK_AGAIN_MS = 60_000L
        private const val RETRY_MS = 10_000L
    }
}
