package com.soundboardking.remote.data

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import okhttp3.OkHttpClient
import okhttp3.Request
import java.io.File
import java.io.IOException
import java.util.concurrent.TimeUnit

/** A GitHub release newer than this app, with the APK attached to it. */
data class AppRelease(val version: String, val apkUrl: String, val notes: String)

/**
 * Finds the latest release of the public repository and downloads its APK. The repository is the
 * same one the Windows app updates from, and both carry the same version number.
 *
 * [releaseFolder] is GitHub's `releases/latest/download/` link, not the REST API: the API allows 60 requests an hour
 * per IP address without a token (shared by every device behind the same router), these file links have no such limit.
 * The version comes from the Velopack feed (`releases.win.json`) the Windows app reads too; the release workflow adds
 * the APK before the release stops being a draft, so the latest release always has one.
 * A folder holding the output of publish.ps1 (artifacts\releases), served over HTTP, works the same way.
 */
class AppUpdater(
    releaseFolder: String = LATEST_RELEASE_FOLDER,
    private val client: OkHttpClient = updateClient,
) {
    private val folder = releaseFolder.trimEnd('/') + "/"

    /** The latest release when it is newer than [currentVersion]; otherwise null. */
    suspend fun findUpdate(currentVersion: String): AppRelease? = withContext(Dispatchers.IO) {
        client.newCall(Request.Builder().url(folder + FEED).build()).execute().use { response ->
            // 404: no release published yet.
            if (response.code == 404) return@withContext null
            if (!response.isSuccessful) throw IOException("GitHub ha risposto ${response.code}.")
            val latest = latestFull(response.body!!.string())
            if (latest == null || !isNewer(latest.version, currentVersion)) null
            else AppRelease(latest.version, folder + APK, latest.notes.orEmpty())
        }
    }

    /** Downloads the APK into [folder] (emptied first), reporting progress from 0 to 1. */
    suspend fun download(release: AppRelease, folder: File, onProgress: (Float) -> Unit): File = withContext(Dispatchers.IO) {
        folder.deleteRecursively()
        folder.mkdirs()
        val target = File(folder, "SoundBoardKing-${release.version}.apk")
        val partial = File(folder, target.name + ".part")
        client.newCall(Request.Builder().url(release.apkUrl).build()).execute().use { response ->
            if (!response.isSuccessful) throw IOException("Download non riuscito (${response.code}).")
            val body = response.body!!
            val total = body.contentLength()
            body.byteStream().use { input ->
                partial.outputStream().use { output ->
                    val buffer = ByteArray(64 * 1024)
                    var done = 0L
                    while (true) {
                        val read = input.read(buffer)
                        if (read < 0) break
                        output.write(buffer, 0, read)
                        done += read
                        if (total > 0) onProgress((done.toFloat() / total).coerceIn(0f, 1f))
                    }
                }
            }
        }
        if (!partial.renameTo(target)) throw IOException("Impossibile salvare l'aggiornamento.")
        target
    }

    @Serializable
    private data class Feed(@SerialName("Assets") val assets: List<FeedAsset> = emptyList())

    @Serializable
    private data class FeedAsset(
        @SerialName("Version") val version: String,
        @SerialName("Type") val type: String = "",
        // Present when vpk pack gets --releaseNotes.
        @SerialName("NotesMarkdown") val notes: String? = null,
    )

    companion object {
        const val REPOSITORY = "LoLler111/SoundBoardKing"
        const val LATEST_RELEASE_FOLDER = "https://github.com/$REPOSITORY/releases/latest/download/"
        const val FEED = "releases.win.json"
        const val APK = "SoundBoardKing-android.apk"

        private val json = Json { ignoreUnknownKeys = true }

        /** Highest version of a full package in a Velopack feed (`releases.win.json`); null when it has none. */
        private fun latestFull(text: String): FeedAsset? =
            json.decodeFromString(Feed.serializer(), text).assets
                .filter { it.type.equals("Full", ignoreCase = true) }
                .reduceOrNull { best, a -> if (isNewer(a.version, best.version)) a else best }

        // Downloads (latest/download/..., then the release's file) redirect to GitHub's file host; okhttp follows
        // redirects by default.
        private val updateClient = OkHttpClient.Builder()
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(60, TimeUnit.SECONDS)
            .build()

        /** Compares dotted versions number by number: "0.10.0" is newer than "0.9.3". */
        fun isNewer(candidate: String, current: String): Boolean {
            val a = parts(candidate)
            val b = parts(current)
            for (i in 0 until maxOf(a.size, b.size)) {
                val diff = a.getOrElse(i) { 0 } - b.getOrElse(i) { 0 }
                if (diff != 0) return diff > 0
            }
            return false
        }

        // "1.2.3-beta" -> [1, 2, 3]; anything after a '-' or '+' is ignored.
        private fun parts(version: String): List<Int> =
            version.substringBefore('-').substringBefore('+').split('.').map { it.toIntOrNull() ?: 0 }
    }
}
