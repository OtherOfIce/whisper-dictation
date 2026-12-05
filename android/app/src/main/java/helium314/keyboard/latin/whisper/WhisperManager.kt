package helium314.keyboard.latin.whisper

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.SystemClock
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.util.Log
import android.widget.Toast
import androidx.core.content.ContextCompat
import helium314.keyboard.latin.settings.Defaults
import helium314.keyboard.latin.settings.Settings
import helium314.keyboard.latin.utils.prefs
import kotlinx.coroutines.*
import java.io.File
import java.io.IOException
import org.json.JSONObject

private const val TAG = "WhisperManager"
data class TranscriptionResult(val text: String, val editorSessionToken: Long)

class WhisperManager @JvmOverloads constructor(
    private val context: Context,
    private val recorder: AudioRecorder = AudioRecorder(context),
    private val client: OpenRouterClient = OpenRouterClient(),
    private val credentials: SecureCredentialStore = SecureCredentialStore(context),
    private val gatewayCredentials: SecureCredentialStore = SecureCredentialStore(context, "gateway"),
    private val streamingFactory: (String, String) -> GatewayStreamingSession = { key, language -> GatewayStreamingSession(key, language) },
) : VoiceInputController {
    private val scope = CoroutineScope(Dispatchers.Main + SupervisorJob())
    init {
        scope.launch {
            while (isActive) { Account.syncAll(context.applicationContext); delay(60_000) }
        }
    }
    private var job: Job? = null
    private var recordingFile: File? = null
    private var liveSession: GatewayStreamingSession? = null
    // The session whose live text the voice bar shows, from recording start until its transcript is inserted.
    @Volatile private var shownSession: GatewayStreamingSession? = null
    private val cleanupService = CleanupService(client.http)
    private var insertionContext: InsertionContext? = null
    /** Reads the text around the cursor; set by the IME. Returns null when it cannot be read. */
    var contextProvider: (() -> InsertionContext?)? = null
    private val failedRecording = File(context.noBackupFilesDir, "failed-dictation.wav")
    private var operationId = 0L
    private var editorSessionToken = -1L
    private var secureInput = true
    private var transcribing = false
    private var cleaning = false
    private val vibrator: Vibrator = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
        (context.getSystemService(Context.VIBRATOR_MANAGER_SERVICE) as VibratorManager).defaultVibrator
    } else {
        @Suppress("DEPRECATION")
        context.getSystemService(Context.VIBRATOR_SERVICE) as Vibrator
    }

    val isRecording get() = recorder.isActive
    val recordingState get() = when {
        recorder.isActive -> RecordingState.RECORDING
        cleaning -> RecordingState.CLEANING
        transcribing -> RecordingState.TRANSCRIBING
        failedRecording.isFile -> RecordingState.RETRY_READY
        else -> RecordingState.IDLE
    }
    override val inputLevel: Float get() = if (recorder.isActive) recorder.level else 0f
    override fun stopRecording() = releaseRecord()
    override fun cancelRecording() = cancelCurrent()
    override val liveText: String? get() = shownSession?.interim
    /** Shows a short message to the user, normally in the voice bar. Returns false when it could not be shown. */
    var onMessage: ((String) -> Boolean)? = null
    var onTranscriptionResult: ((TranscriptionResult) -> Unit)? = null
    var onStateChanged: ((RecordingState) -> Unit)? = null
    enum class RecordingState { IDLE, RECORDING, TRANSCRIBING, CLEANING, RETRY_READY }

    fun onEditorSessionChanged(token: Long, isSecureInput: Boolean) { cancelCurrent(); editorSessionToken = token; secureInput = isSecureInput }
    fun toggleRecording() {
        when {
            recorder.isActive -> releaseRecord()
            transcribing -> cancelCurrent(true)
            failedRecording.isFile -> retryFailed()
            else -> pressRecord()
        }
    }

    fun pressRecord() {
        if (transcribing) { cancelCurrent(true); return }
        if (recorder.isActive) return
        val message = when {
            secureInput -> "Voice input is disabled for secure fields"
            ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED -> "Grant microphone access in Local Whisper Keyboard settings"
            !credentials.isAvailable() -> "Unlock the device before using voice input"
            !credentials.hasKey() && streamingKey() == null -> "Add an OpenRouter API key in keyboard settings"
            else -> null
        }
        if (message != null) { notice(message); return }
        operationId++
        // Live MAI starts streaming as soon as recording does; the recording is still kept for fallback and retry.
        val session = streamingKey()?.let { key -> runCatching { streamingFactory(key, language()) }.getOrNull() }
        if (!recorder.start(session?.let { it::send })) {
            session?.cancel()
            notice("Microphone unavailable"); return
        }
        liveSession = session
        shownSession = session
        val cleanupMode = CleanupMode.read(context.prefs())
        insertionContext = null
        if (cleanupMode != CleanupMode.OFF) {
            // The cursor rarely moves while speaking, so read it now and have it ready the moment recording stops.
            insertionContext = runCatching { contextProvider?.invoke() }.getOrNull()
            cleanupService.warmUp(cleanupMode, gatewayCredentials.load()?.isNotBlank() == true)
        }
        // Show the voice bar first: the media pause below can take a moment and the bar should feel instant.
        tick(); onStateChanged?.invoke(RecordingState.RECORDING)
        if (context.prefs().getBoolean(DictationAudioService.PREF_PAUSE_MEDIA, true)) DictationAudioService.start(context)
    }

    fun releaseRecord() {
        if (!recorder.isActive) return
        tick()
        val file = recorder.stop()
        if (file == null) { DictationAudioService.stop(context); onStateChanged?.invoke(RecordingState.IDLE); return }
        if (recorder.peakLevel < SILENCE_LEVEL) {
            // Nothing above room noise: skip the requests (and their cost) and say so straight away.
            file.delete(); liveSession?.cancel(); liveSession = null; shownSession = null; insertionContext = null
            DictationAudioService.stop(context)
            onStateChanged?.invoke(RecordingState.IDLE)
            notice("Didn't hear anything. Check the microphone isn't muted or blocked.")
            return
        }
        recordingFile = file
        val session = liveSession; liveSession = null
        startTranscription(file, false, session)
    }

    private fun language() = context.prefs().getString(Settings.PREF_WHISPER_LANGUAGE, Defaults.PREF_WHISPER_LANGUAGE) ?: "auto"
    private fun selectedModel() = context.prefs().getString(Settings.PREF_WHISPER_TRANSCRIPTION_MODEL, Defaults.PREF_WHISPER_TRANSCRIPTION_MODEL)
        ?: Defaults.PREF_WHISPER_TRANSCRIPTION_MODEL
    /** The Vercel AI Gateway key, when live MAI is selected and one is saved. */
    private fun streamingKey(): String? =
        if (selectedModel() == GatewayStreamingSession.MODEL) gatewayCredentials.load()?.takeIf { it.isNotBlank() } else null

    private fun retryFailed() {
        if (secureInput) {
            notice("Voice input is disabled for secure fields")
            return
        }
        operationId++
        startTranscription(failedRecording, true)
    }

    private fun startTranscription(file: File, retry: Boolean, live: GatewayStreamingSession? = null) {
        val requestOperation = operationId
        val requestSession = editorSessionToken
        val apiKey = credentials.load()?.takeIf { it.isNotBlank() }
        val gatewayKey = streamingKey()
        if (apiKey == null && gatewayKey == null) {
            live?.cancel()
            if (retry) {
                failedRecording.delete()
            } else {
                retainFailed(file)
                file.delete()
                recordingFile = null
            }
            DictationAudioService.stop(context)
            notice("Add an OpenRouter API key to retry")
            onStateChanged?.invoke(recordingState)
            return
        }
        val prefs = context.prefs()
        val language = language()
        val transcriptionModel = selectedModel()
        val dictionary = DictionaryLimits.validate(prefs.getString(Settings.PREF_WHISPER_DICTIONARY, "").orEmpty())
        if (dictionary.error != null) notice("Preferred terms are invalid; continuing without hints")
        val keywords = dictionary.keywords
        val raceMai = prefs.getBoolean(PREF_RACE_MAI, true)
        val cleanupGatewayKey = gatewayCredentials.load()?.takeIf { it.isNotBlank() }
        val cleanupMode = when (val chosen = CleanupMode.read(prefs)) {
            CleanupMode.OFF -> CleanupMode.OFF
            CleanupMode.DEEPSEEK -> if (cleanupGatewayKey != null) chosen else if (apiKey != null) CleanupMode.LUNA_FAST else CleanupMode.OFF
            else -> if (apiKey != null) chosen else CleanupMode.OFF
        }
        val cleanup = cleanupMode != CleanupMode.OFF
        val insertion = if (retry) runCatching { contextProvider?.invoke() }.getOrNull() else insertionContext
        insertionContext = null
        val cleanText: suspend (String) -> String = { input -> cleanupService.clean(cleanupMode, input, apiKey, cleanupGatewayKey, keywords, insertion) }
        // Like the desktop: clean MAI's live text from the moment you stop, so the cleanup is often done by the
        // time the final transcript arrives. It is used only when the words match the final ones.
        val speculation = if (cleanupMode == CleanupMode.DEEPSEEK && live != null) SpeculativeCleanup(scope, cleanText).also { spec ->
            live.onInterim = spec::offer
            spec.offer(live.interim)
        } else null
        val logStore = if (RecordingLogStore.enabled(context)) RecordingLogStore.forContext(context) else null
        val capture = if (retry) null else recorder.captureMetadata()
        transcribing = true; onStateChanged?.invoke(RecordingState.TRANSCRIBING)
        job = scope.launch(start = CoroutineStart.UNDISPATCHED) {
            var succeeded = false
            var logId: String? = null
            var rawTranscript: String? = null
            var finalTranscript: String? = null
            var outcome = "Cancelled"
            var errorType: String? = null
            val route = JSONObject()
            val started = SystemClock.elapsedRealtime()
            try {
                if (logStore != null) withContext(NonCancellable + Dispatchers.IO) {
                    runCatching {
                        val metadata = JSONObject().put("requestedModel", transcriptionModel).put("language", language)
                            .put("dictionaryTermCount", keywords.size).put("raceMai", raceMai).put("cleanupEnabled", cleanup).put("cleanupMode", cleanupMode.id).put("manualRetry", retry)
                        if (capture != null) metadata.put("capture", capture)
                        logId = logStore.begin(file, metadata)
                    }.onFailure { Log.w(TAG, "[DEBUG-audio] Could not save recording diagnostics") }
                }
                ensureActive()
                val raw = transcribe(file, apiKey, gatewayKey, live, language, keywords, transcriptionModel, raceMai, route)
                rawTranscript = raw
                if (raw.isBlank()) {
                    // The provider heard no words. Nothing to insert or retry.
                    outcome = "Nothing heard"; succeeded = true
                    if (operationId == requestOperation) notice("Didn't catch any words")
                    return@launch
                }
                if (cleanup) {
                    cleaning = true
                    onStateChanged?.invoke(RecordingState.CLEANING)
                }
                val text = if (cleanup) try {
                    if (speculation != null) speculation.cleanFinal(raw).also { route.put("speculativeCleanupHit", speculation.hit) }
                    else cleanText(raw)
                } catch (error: Exception) {
                    if (error is CancellationException) throw error
                    Log.w(TAG, "Cleanup failed; inserting original transcript", error)
                    withContext(Dispatchers.Main) {
                        notice("Cleanup failed; using original transcript")
                    }
                    raw
                } else raw
                finalTranscript = text
                if (operationId == requestOperation && editorSessionToken == requestSession) {
                    onTranscriptionResult?.invoke(TranscriptionResult(text, requestSession))
                    succeeded = true
                    outcome = "Transcribed"
                } else outcome = "Editor changed"
            } catch (_: CancellationException) {
            } catch (error: Exception) {
                outcome = "Failed"
                errorType = error.javaClass.simpleName
                Log.e(TAG, "Transcription request failed: ${error.javaClass.simpleName}: ${error.message}")
                if (operationId == requestOperation) {
                    if (retry) failedRecording.delete() else retainFailed(file)
                    val message = if (failedRecording.isFile)
                        "Transcription failed. Tap to retry; tap again to cancel and record again."
                    else "Transcription failed. Tap the microphone to record again."
                    notice(message)
                }
            } finally {
                speculation?.cancel()
                live?.onInterim = null
                withContext(NonCancellable + Dispatchers.IO) {
                    logId?.let { id -> runCatching { logStore?.finish(id, outcome, rawTranscript, finalTranscript, SystemClock.elapsedRealtime() - started, errorType, route) }
                        .onFailure { Log.w(TAG, "[DEBUG-audio] Could not finish recording diagnostics") } }
                }
                live?.cancel()
                if (succeeded) failedRecording.delete()
                if (!retry) file.delete()
                if (operationId == requestOperation) {
                    DictationAudioService.stop(context)
                    recordingFile = null; job = null; transcribing = false; cleaning = false
                    shownSession = null
                    onStateChanged?.invoke(recordingState)
                }
            }
        }
    }

    /**
     * Live MAI uses the session that streamed during recording (or streams a saved recording on retry). If it fails,
     * the recording goes to MAI Clean and then GPT-Transcribe through OpenRouter, as on the desktop.
     */
    private suspend fun transcribe(file: File, apiKey: String?, gatewayKey: String?, live: GatewayStreamingSession?, language: String,
                                   keywords: List<String>, model: String, raceMai: Boolean, route: JSONObject): String {
        if (model != GatewayStreamingSession.MODEL) {
            route.put("usedModel", model)
            return client.transcribeWithFallback(file, apiKey ?: throw IOException("No OpenRouter API key"), language, keywords, model, raceMai)
        }
        if (gatewayKey != null) {
            try {
                val session = live ?: withContext(Dispatchers.IO) { streamingFactory(gatewayKey, language).also { it.replay(file) } }
                route.put("usedModel", model).put("live", live != null)
                return session.finish()
            } catch (error: Exception) {
                if (error is CancellationException) throw error
                Log.w(TAG, "Live MAI failed; using the recording instead: ${error.message}")
                route.put("streamingError", error.message ?: error.javaClass.simpleName)
            }
        } else route.put("streamingError", "No Vercel AI Gateway key")
        route.put("usedModel", "mai-transcribe-2-clean")
        return client.transcribeWithFallback(file, apiKey ?: throw IOException("No OpenRouter API key for the fallback"), language, keywords, "mai-transcribe-2-clean", raceMai)
    }

    private fun retainFailed(file: File) {
        try {
            if (file != failedRecording) file.copyTo(failedRecording, overwrite = true)
        } catch (error: Exception) {
            Log.e(TAG, "Could not retain failed recording", error)
            notice("Could not save the failed recording")
        }
    }

    fun cancelCurrent(showMessage: Boolean = false) {
        val wasActive = recorder.isActive || transcribing
        operationId++; recorder.cancel()
        DictationAudioService.stop(context)
        liveSession?.cancel(); liveSession = null
        shownSession = null; insertionContext = null
        val activeJob = job
        activeJob?.cancel(); job = null
        if (activeJob == null) recordingFile?.delete()
        recordingFile = null; transcribing = false; cleaning = false
        // An explicit microphone tap cancels the saved retry too. Lifecycle changes keep it.
        if (showMessage) failedRecording.delete()
        onStateChanged?.invoke(recordingState)
        if (showMessage && wasActive) notice("Voice input cancelled")
    }

    // Toasts are easy to miss and can be blocked per app, so messages go to the voice bar whenever it is on screen.
    private fun notice(message: String) {
        if (onMessage?.invoke(message) != true) Toast.makeText(context, message, Toast.LENGTH_LONG).show()
    }

    /** A short, crisp click like a key press, rather than a buzz. */
    private fun tick() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            vibrator.vibrate(VibrationEffect.createPredefined(VibrationEffect.EFFECT_CLICK))
        } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            vibrator.vibrate(VibrationEffect.createOneShot(15, VibrationEffect.DEFAULT_AMPLITUDE))
        } else {
            @Suppress("DEPRECATION")
            vibrator.vibrate(15)
        }
    }
    fun release() { cancelCurrent(); scope.cancel() }

    companion object {
        const val PREF_RACE_MAI = "whisper_race_mai"
        const val PREF_LUNA_CLEANUP = "whisper_luna_cleanup"
        /** Peak level below which the microphone is treated as muted or blocked (about -50 dBFS); a quiet room peaks far higher. */
        const val SILENCE_LEVEL = 0.12f
        fun failedRecording(context: Context) = File(context.noBackupFilesDir, "failed-dictation.wav")
    }
}
