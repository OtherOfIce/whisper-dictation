package helium314.keyboard.latin.whisper

import android.content.SharedPreferences
import android.util.Log
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

private const val TAG = "Cleanup"

/** The AI cleanup choices, with the same ids as the desktop's cleanupMode setting so they sync unchanged. */
enum class CleanupMode(val id: String, val label: String) {
    OFF("off", "Off"),
    LUNA("luna", "Luna 6"),
    LUNA_FAST("luna-fast", "Luna 6 Fast"),
    DEEPSEEK("deepseek", "DeepSeek V4.1 Flash Fast");

    companion object {
        fun of(id: String?) = entries.firstOrNull { it.id == id }

        // Stored as the original on/off switch plus a variant, so older builds keep reading the switch.
        fun read(prefs: SharedPreferences): CleanupMode {
            if (!prefs.getBoolean(WhisperManager.PREF_LUNA_CLEANUP, false)) return OFF
            return of(prefs.getString(AccountItems.PREF_CLEANUP_VARIANT, LUNA.id))?.takeIf { it != OFF } ?: LUNA
        }

        fun write(editor: SharedPreferences.Editor, mode: CleanupMode) {
            editor.putBoolean(WhisperManager.PREF_LUNA_CLEANUP, mode != OFF)
            if (mode != OFF) editor.putString(AccountItems.PREF_CLEANUP_VARIANT, mode.id)
        }
    }
}

/** Text around the cursor when dictation started, so cleanup can fit casing and punctuation to the insertion point. */
data class InsertionContext(val beforeText: String, val selectedText: String, val afterText: String) {
    val hasText get() = beforeText.isNotEmpty() || selectedText.isNotEmpty() || afterText.isNotEmpty()

    companion object {
        const val LIMIT = 500
        val EMPTY = InsertionContext("", "", "")
    }
}

/** Port of the desktop's InsertionFitter: small, safe fixes the model may miss at the insertion point. */
object InsertionFitter {
    fun fit(text: String, context: InsertionContext?): String {
        if (context == null || !context.hasText || text.isEmpty()) return text
        val fitted = removeConflictingTerminalPunctuation(text, context.afterText)
        context.selectedText.firstOrNull { it.isLetter() }?.let { return matchFirstLetterCase(fitted, it.isUpperCase()) }
        val before = context.beforeText.trimEnd()
        if (before.isEmpty() || before.last() in ".!?") return matchFirstLetterCase(fitted, true)
        return fitted
    }

    private fun removeConflictingTerminalPunctuation(text: String, afterText: String): String {
        val after = afterText.trimStart()
        if (after.isEmpty() || !isJoin(after[0])) return text
        var end = text.length
        while (end > 0 && isJoin(text[end - 1])) end--
        return if (end == text.length) text else text.substring(0, end).trimEnd()
    }

    private fun matchFirstLetterCase(text: String, uppercase: Boolean): String {
        val index = text.indexOfFirst { it.isLetter() }
        if (index < 0) return text
        val replacement = if (uppercase) text[index].uppercaseChar() else text[index].lowercaseChar()
        return if (replacement == text[index]) text else text.substring(0, index) + replacement + text.substring(index + 1)
    }

    private fun isJoin(c: Char) = c in ".,!?:;"
}

/**
 * Chat-completions cleanup, mirroring the desktop's CleanupService. Luna runs on OpenRouter; DeepSeek runs on the Vercel
 * AI Gateway with a hedge to a second provider, and falls back to Luna Fast when both fail.
 */
class CleanupService(private val client: OkHttpClient) {
    suspend fun clean(mode: CleanupMode, text: String, openRouterKey: String?, gatewayKey: String?,
                      vocabulary: List<String>, context: InsertionContext?): String {
        if (mode == CleanupMode.OFF || text.isBlank()) return text
        if (mode == CleanupMode.DEEPSEEK && gatewayKey != null) {
            try {
                return hedged(text, gatewayKey, vocabulary, context)
            } catch (error: Exception) {
                if (error is CancellationException || openRouterKey == null) throw error
                Log.w(TAG, "DeepSeek cleanup failed; using Luna Fast: ${error.message}")
            }
        }
        val key = openRouterKey ?: throw IOException("No OpenRouter API key for cleanup")
        return send(lunaProfile(fast = mode != CleanupMode.LUNA), text, key, vocabulary, context)
    }

    /**
     * Opening a TLS connection costs over 100 ms more than reusing one. A free, unauthenticated HEAD request while the
     * user is still speaking leaves a pooled connection ready for the cleanup request.
     */
    fun warmUp(mode: CleanupMode, hasGatewayKey: Boolean) {
        if (mode == CleanupMode.OFF) return
        val url = if (mode == CleanupMode.DEEPSEEK && hasGatewayKey) VERCEL else OPENROUTER
        client.newBuilder().callTimeout(5, TimeUnit.SECONDS).build()
            .newCall(Request.Builder().url(url).head().build())
            .enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {}
                override fun onResponse(call: Call, response: Response) = response.close()
            })
    }

    /** A request that outlives the hedge delay gets one sibling on another provider; the first success wins. */
    private suspend fun hedged(text: String, key: String, vocabulary: List<String>, context: InsertionContext?): String = coroutineScope {
        val primary = async { attempt { send(deepSeekProfile(text, DEEPSEEK_MODEL), text, key, vocabulary, context) } }
        val early = withTimeoutOrNull(hedgeDelayMs(text)) { primary.await() }
        if (early != null) return@coroutineScope early.getOrThrow()
        val backup = async { attempt { send(deepSeekProfile(text, DEEPSEEK_HEDGE_MODEL), text, key, vocabulary, context) } }
        val pending = mutableListOf(primary, backup)
        var failure: Throwable? = null
        try {
            while (pending.isNotEmpty()) {
                val (finished, result) = select<Pair<Deferred<Result<String>>, Result<String>>> {
                    pending.forEach { request -> request.onAwait { request to it } }
                }
                pending.remove(finished)
                if (result.isSuccess) return@coroutineScope result.getOrThrow()
                if (failure == null) failure = result.exceptionOrNull()
            }
            throw failure ?: IOException("Both cleanup requests failed")
        } finally {
            pending.forEach { it.cancel() }
        }
    }

    private suspend fun attempt(block: suspend () -> String): Result<String> =
        try { Result.success(block()) } catch (error: CancellationException) { throw error } catch (error: Exception) { Result.failure(error) }

    private suspend fun send(profile: Profile, text: String, key: String, vocabulary: List<String>, context: InsertionContext?): String {
        val body = JSONObject().put("model", profile.model)
            .put("reasoning_effort", "none")
            .put("max_completion_tokens", outputTokenBudget(text))
            .put("messages", JSONArray()
                .put(JSONObject().put("role", "system").put("content", profile.prompt))
                .put(JSONObject().put("role", "user").put("content", userContent(text, vocabulary, context))))
        profile.serviceTier?.let { body.put("service_tier", it) }
        val call = client.newBuilder().callTimeout(profile.timeoutMs, TimeUnit.MILLISECONDS).build()
            .newCall(Request.Builder().url(profile.url)
                .header("Authorization", "Bearer $key").header("X-Title", "Local Whisper")
                .post(body.toString().toRequestBody("application/json".toMediaType())).build())
        val output = await(call) { response ->
            if (!response.isSuccessful) throw OpenRouterException(response.code)
            val choices = JSONObject(response.body?.string().orEmpty()).optJSONArray("choices")
            val choice = choices?.optJSONObject(0) ?: throw IOException("The cleanup model returned no cleaned transcript")
            if (choice.optString("finish_reason") in TRUNCATED || choice.optString("native_finish_reason") in TRUNCATED)
                throw IOException("The cleanup model truncated the transcript")
            val content = choice.optJSONObject("message")?.opt("content") as? String
            if (content.isNullOrBlank()) throw IOException("The cleanup model returned no cleaned transcript")
            content.trim()
        }
        validateInsertion(output, context)
        val fitted = InsertionFitter.fit(output, context)
        validateInsertion(fitted, context)
        return fitted
    }

    private class Profile(val model: String, val url: String, val prompt: String, val serviceTier: String?, val timeoutMs: Long)

    private fun lunaProfile(fast: Boolean) =
        Profile(LUNA_MODEL, OPENROUTER, OpenRouterClient.CLEANUP_PROMPT, if (fast) "priority" else "default", DEFAULT_TIMEOUT_MS)

    // DeepSeek usually finishes in about 0.3 s, so a stalled request falls back quickly; longer text needs more time.
    private fun deepSeekProfile(text: String, model: String) =
        Profile(model, VERCEL, DEEPSEEK_PROMPT, null, minOf(DEFAULT_TIMEOUT_MS, 2_500L + 2L * bytes(text)))

    private suspend fun <T> await(call: Call, read: (Response) -> T): T = suspendCancellableCoroutine { continuation ->
        continuation.invokeOnCancellation { call.cancel() }
        call.enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) { if (continuation.isActive) continuation.resumeWithException(e) }
            override fun onResponse(call: Call, response: Response) {
                try { response.use { if (continuation.isActive) continuation.resume(read(it)) } }
                catch (error: Exception) { if (continuation.isActive) continuation.resumeWithException(error) }
            }
        })
    }

    companion object {
        const val LUNA_MODEL = "openai/gpt-6-luna"
        const val DEEPSEEK_MODEL = "deepseek/deepseek-v4.1-flash-fast"
        // Same model family on Fireworks rather than Baseten, so its slow moments rarely coincide with the main route's.
        const val DEEPSEEK_HEDGE_MODEL = "deepseek/deepseek-v4.1-flash-1017-ultrafast"
        const val OPENROUTER = "https://openrouter.ai/api/v1/chat/completions"
        const val VERCEL = "https://ai-gateway.vercel.sh/v1/chat/completions"
        private const val DEFAULT_TIMEOUT_MS = 15_000L
        private val TRUNCATED = setOf("length", "max_tokens")

        // Shared with the desktop engine: shared/cleanup/deepseek-cleanup-prompt.txt.
        val DEEPSEEK_PROMPT: String by lazy {
            (CleanupService::class.java.getResourceAsStream("/deepseek-cleanup-prompt.txt")
                ?: throw IllegalStateException("The DeepSeek cleanup prompt resource is missing"))
                .bufferedReader().use { it.readText().trim() }
        }

        private fun bytes(text: String) = text.toByteArray(Charsets.UTF_8).size
        // Real DeepSeek cleanups: median 0.4 s, p95 0.87 s. A hedge costs a fraction of a cent.
        fun hedgeDelayMs(text: String) = 400L + bytes(text) / 2
        fun outputTokenBudget(text: String) = (bytes(text) + 256).coerceIn(512, 16_384)

        fun userContent(text: String, vocabulary: List<String>, context: InsertionContext?): String {
            val hasContext = context != null && context.hasText
            if (!hasContext && vocabulary.isEmpty()) return text
            val content = JSONObject().put("dictation", text)
            if (vocabulary.isNotEmpty()) content.put("vocabulary", JSONArray(vocabulary))
            if (hasContext) content.put("insertionContext", JSONObject().put("beforeText", context!!.beforeText)
                .put("selectedText", context.selectedText).put("afterText", context.afterText))
            return content.toString()
        }

        /** A model that echoes the surrounding text would duplicate it on insertion. */
        fun validateInsertion(output: String, context: InsertionContext?) {
            if (context == null || !context.hasText) return
            if (context.beforeText.length >= 16 && output.startsWith(context.beforeText)) throw IOException("Cleanup repeated text before the cursor")
            if (context.afterText.length >= 16 && output.endsWith(context.afterText)) throw IOException("Cleanup repeated text after the cursor")
        }
    }
}

/**
 * Cleans MAI's interim transcript while the final one is still on its way, like the desktop's SpeculativeCleanup.
 * A speculative result is used only when its input has the same words as the final transcript, so the inserted text is
 * always a cleanup of the final words.
 */
class SpeculativeCleanup(private val scope: CoroutineScope, private val clean: suspend (String) -> String) {
    private val lock = Any()
    private val guesses = LinkedHashMap<String, Deferred<String>>()
    private var closed = false
    var hit: Boolean? = null
        private set

    /** Called from the streaming thread whenever the interim text changes. */
    fun offer(text: String?) {
        val words = words(text)
        if (words.isEmpty()) return
        synchronized(lock) {
            if (closed || guesses.size >= LIMIT || words in guesses) return
            guesses[words] = scope.async(Dispatchers.IO, start = CoroutineStart.DEFAULT) { clean(text!!) }
        }
    }

    /** Uses a matching speculative cleanup if one was started, otherwise cleans the final transcript now. */
    suspend fun cleanFinal(final: String): String {
        val match = close(words(final))
        hit = match != null
        if (match != null) {
            try { return match.await() }
            catch (error: CancellationException) { throw error }
            catch (error: Exception) { Log.w(TAG, "Speculative cleanup failed; cleaning the final transcript: ${error.message}") }
        }
        return clean(final)
    }

    /** Stops further requests and cancels every request still running. */
    fun cancel() { close(null) }

    private fun close(words: String?): Deferred<String>? {
        val started = synchronized(lock) { if (closed) return null; closed = true; guesses.toMap() }
        val match = words?.let { started[it] }
        started.values.filter { it !== match }.forEach { it.cancel() }
        return match
    }

    companion object {
        const val LIMIT = 3

        /** Cleanup rewrites casing and punctuation anyway, so only the words have to agree. */
        fun words(text: String?): String {
            if (text.isNullOrBlank()) return ""
            val out = StringBuilder(text.length)
            for (raw in text.lowercase()) {
                val c = if (raw == '‘' || raw == '’') '\'' else raw
                if (c.isLetterOrDigit() || c == '\'') out.append(c)
                else if (c.isWhitespace() && out.isNotEmpty() && out.last() != ' ') out.append(' ')
            }
            return out.toString().trimEnd()
        }
    }
}
