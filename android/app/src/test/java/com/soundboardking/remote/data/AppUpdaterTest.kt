package com.soundboardking.remote.data

import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okio.Buffer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class AppUpdaterTest {
    @get:Rule
    val temp = TemporaryFolder()

    private val server = MockWebServer()
    private lateinit var updater: AppUpdater

    @Before
    fun start() {
        server.start()
        updater = AppUpdater(server.url("/releases/latest/download").toString())
    }

    @After
    fun stop() {
        server.shutdown()
    }

    // Same shape as the releases.win.json that vpk writes (fields read here plus unknown ones).
    private fun feed(version: String, notes: String? = null, deltaVersion: String = version): String {
        val notesField = notes?.let { ""","NotesMarkdown":"$it"""" }.orEmpty()
        return """{"Assets":[
            {"PackageId":"SoundBoardKing","Version":"$version","Type":"Full","FileName":"SoundBoardKing-$version-full.nupkg","Size":10$notesField},
            {"PackageId":"SoundBoardKing","Version":"$deltaVersion","Type":"Delta","FileName":"SoundBoardKing-$deltaVersion-delta.nupkg","Size":1}
        ]}"""
    }

    @Test
    fun newerReleaseIsOffered() = runBlocking {
        server.enqueue(MockResponse().setBody(feed("0.3.0", notes = "Novità")))
        val update = updater.findUpdate("0.2.0")!!
        assertEquals("0.3.0", update.version)
        assertEquals(server.url("/releases/latest/download/SoundBoardKing-android.apk").toString(), update.apkUrl)
        assertEquals("Novità", update.notes)
        assertEquals("/releases/latest/download/releases.win.json", server.takeRequest().path)
    }

    @Test
    fun notesAreOptional() = runBlocking {
        server.enqueue(MockResponse().setBody(feed("0.3.0")))
        assertEquals("", updater.findUpdate("0.2.0")!!.notes)
    }

    @Test
    fun sameOlderOrMissingReleasesAreIgnored() = runBlocking {
        server.enqueue(MockResponse().setBody(feed("0.2.0")))
        server.enqueue(MockResponse().setBody(feed("0.1.9")))
        // A delta alone is not a release that can be installed.
        server.enqueue(MockResponse().setBody(feed("0.1.9", deltaVersion = "0.3.0")))
        server.enqueue(MockResponse().setResponseCode(404))
        repeat(4) { assertNull(updater.findUpdate("0.2.0")) }
    }

    @Test
    fun downloadWritesTheApk() = runBlocking {
        server.enqueue(MockResponse().setBody(feed("0.3.0")))
        server.enqueue(MockResponse().setBody(Buffer().write(ByteArray(5) { it.toByte() })))
        val update = updater.findUpdate("0.2.0")!!
        var last = 0f
        val apk = updater.download(update, temp.newFolder("updates")) { last = it }
        assertEquals("SoundBoardKing-0.3.0.apk", apk.name)
        assertEquals(5L, apk.length())
        assertEquals(1f, last)
    }

    @Test
    fun versionsCompareNumberByNumber() {
        assertTrue(AppUpdater.isNewer("0.10.0", "0.9.3"))
        assertTrue(AppUpdater.isNewer("1.0", "0.99.99"))
        assertTrue(AppUpdater.isNewer("0.2.1", "0.2.0"))
        assertFalse(AppUpdater.isNewer("0.2.0", "0.2.0"))
        assertFalse(AppUpdater.isNewer("0.2.0-beta", "0.2.0"))
        assertFalse(AppUpdater.isNewer("0.1.9", "0.2.0"))
    }
}
