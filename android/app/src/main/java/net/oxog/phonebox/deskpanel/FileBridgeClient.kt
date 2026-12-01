package net.oxog.phonebox.deskpanel

/**
 * The phone's side of the bridge's file endpoints (/api/bridge/files/...), over whichever route is up. Never throws: a failure is
 * [SendResult.UNREACHABLE] (or null for the list). The rules it uses are in [FileTransferRules], so the JVM checks cover it.
 */
class FileBridgeClient(private val link: AgentLink) {
    /**
     * Streams one file to the Mac (the body is read from [open] while it is sent, never held in memory). [size] is sent when it is
     * known; [onProgress] gets the bytes sent so far; [cancelled] is asked before every chunk. A cancelled upload is whatever the
     * link answered (the caller knows it cancelled).
     */
    fun uploadFile(name: String, size: Long?, open: () -> java.io.InputStream, onProgress: (Long) -> Unit, cancelled: () -> Boolean): SendResult = try {
        val path = FileTransferRules.uploadPath(FileTransferRules.displayName(name), size)
        // Ask first: a refusal (the Mac's switch is off, no room, busy) answered while the body is still being pushed shows up on
        // the phone as a broken connection, and the file would be sent a second time over the other route. 404 and 405 are an agent
        // without this question (it simply gets the file); anything the phone cannot tell goes on to the upload.
        val verdict = try {
            val reply = link.bridgeFileRequest("GET", path)
            try { reply.body.close() } catch (_: Exception) {}
            reply.code
        } catch (_: Exception) { null }
        val refused = if (verdict == null || verdict == 200 || verdict == 404 || verdict == 405) null else BridgeClip.resultFor(verdict)
        if (refused != null && refused != SendResult.UNREACHABLE) refused
        else {
            val reply = link.upload(path, "application/octet-stream", size, open, onProgress, cancelled)
            try { reply.body.close() } catch (_: Exception) {}
            BridgeClip.resultFor(reply.code)
        }
    } catch (_: Exception) {
        SendResult.UNREACHABLE
    }

    /** The files the Mac offers (GET /api/bridge/files/out), or null when it cannot be reached or refuses (its switch is off). */
    fun listOutbox(): List<FileTransferRules.IncomingFile>? = try {
        val reply = link.bridgeFileRequest("GET", "/api/bridge/files/out")
        if (reply.code != 200) { reply.body.close(); null }
        else reply.body.bufferedReader(Charsets.UTF_8).use { FileTransferRules.parseOutboxList(it.readText()) }
    } catch (_: Exception) {
        null
    }

    /** Tells the Mac this phone has the whole file, so it deletes its copy. */
    fun markDone(id: String): SendResult = try {
        val reply = link.bridgeFileRequest("POST", FileTransferRules.donePath(id))
        try { reply.body.close() } catch (_: Exception) {}
        BridgeClip.resultFor(reply.code)
    } catch (_: Exception) {
        SendResult.UNREACHABLE
    }
}
