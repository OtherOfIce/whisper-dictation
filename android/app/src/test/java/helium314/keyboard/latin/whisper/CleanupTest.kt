package helium314.keyboard.latin.whisper

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.runBlocking
import okhttp3.Interceptor
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import org.json.JSONObject
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

@RunWith(RobolectricTestRunner::class)
class CleanupTest {
    private val requests = CopyOnWriteArrayList<Pair<String, JSONObject>>()

    private fun service(reply: (String, JSONObject) -> Pair<Int, String>) = CleanupService(OkHttpClient.Builder().addInterceptor(Interceptor { chain ->
        val buffer = okio.Buffer()
        chain.request().body!!.writeTo(buffer)
        val body = JSONObject(buffer.readUtf8())
        val url = chain.request().url.toString()
        requests.add(url to body)
        val (code, text) = reply(url, body)
        Response.Builder().request(chain.request()).protocol(Protocol.HTTP_1_1).code(code).message("test")
            .body(text.toResponseBody("application/json".toMediaType())).build()
    }).build())

    private fun content(text: String) = 200 to JSONObject().put("choices", org.json.JSONArray()
        .put(JSONObject().put("message", JSONObject().put("content", text)))).toString()

    @Test fun fitsCasingAndPunctuationToTheCursor() {
        val midSentence = InsertionContext("I think that", "", ", honestly")
        assertEquals("we should go", InsertionFitter.fit("we should go.", midSentence))
        assertEquals("We should go.", InsertionFitter.fit("we should go.", InsertionContext("Done. ", "", "")))
        assertEquals("text", InsertionFitter.fit("Text", InsertionContext("a", "selected", "")))
        assertEquals("unchanged", InsertionFitter.fit("unchanged", null))
    }

    @Test fun lunaFastAsksForPriorityAndSendsTheCursorContext() = runBlocking {
        val cleanup = service { _, _ -> content("hello there.") }
        val context = InsertionContext("Well, ", "", " and more")
        assertEquals("hello there.", cleanup.clean(CleanupMode.LUNA_FAST, "hello there", "sk", null, listOf("Sol"), context))
        val (url, body) = requests.single()
        assertEquals(CleanupService.OPENROUTER, url)
        assertEquals("priority", body.getString("service_tier"))
        val input = JSONObject(body.getJSONArray("messages").getJSONObject(1).getString("content"))
        assertEquals("Well, ", input.getJSONObject("insertionContext").getString("beforeText"))
        assertEquals("Sol", input.getJSONArray("vocabulary").getString(0))
        cleanup.clean(CleanupMode.LUNA, "hello", "sk", null, emptyList(), null)
        assertEquals("default", requests.last().second.getString("service_tier"))
    }

    @Test fun deepSeekHedgesToTheSecondProviderWhenTheFirstIsSlow() = runBlocking {
        val cleanup = service { _, body ->
            if (body.getString("model") == CleanupService.DEEPSEEK_MODEL) { Thread.sleep(2_000); content("slow") } else content("fast")
        }
        assertEquals("fast", cleanup.clean(CleanupMode.DEEPSEEK, "some words", "sk", "vck", emptyList(), null))
        assertEquals(listOf(CleanupService.DEEPSEEK_MODEL, CleanupService.DEEPSEEK_HEDGE_MODEL), requests.map { it.second.getString("model") })
        assertTrue(requests.all { it.first == CleanupService.VERCEL && !it.second.has("service_tier") })
    }

    @Test fun deepSeekFallsBackToLunaFastWhenBothRoutesFail() = runBlocking {
        val cleanup = service { url, _ -> if (url == CleanupService.VERCEL) 503 to "{}" else content("rescued") }
        assertEquals("rescued", cleanup.clean(CleanupMode.DEEPSEEK, "words", "sk", "vck", emptyList(), null))
        assertEquals("priority", requests.last().second.getString("service_tier"))
    }

    @Test fun speculationReusesACleanupOfTheSameWords() = runBlocking {
        val calls = AtomicInteger()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val hit = SpeculativeCleanup(scope) { input -> calls.incrementAndGet(); "clean:$input" }
        hit.offer("hello world")
        hit.offer("Hello, world.")
        assertEquals("clean:hello world", hit.cleanFinal("Hello world!"))
        assertEquals(true, hit.hit)
        assertEquals(1, calls.get())

        val miss = SpeculativeCleanup(scope) { input -> calls.incrementAndGet(); "clean:$input" }
        miss.offer("hello")
        assertEquals("clean:hello world", miss.cleanFinal("hello world"))
        assertEquals(false, miss.hit)
        assertEquals("it's fine", SpeculativeCleanup.words("It’s,   FINE!"))
    }
}
