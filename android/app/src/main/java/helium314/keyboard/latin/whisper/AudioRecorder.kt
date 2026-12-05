package helium314.keyboard.latin.whisper

import android.annotation.SuppressLint
import android.content.Context
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.SystemClock
import android.util.Log
import org.json.JSONObject
import java.io.File
import java.io.RandomAccessFile
import java.util.UUID
import kotlin.concurrent.thread

private const val TAG = "AudioRecorder"

class AudioRecorder(private val context: Context) {
    private var recorder: AudioRecord? = null
    private var outputFile: File? = null
    private var writerThread: Thread? = null
    @Volatile private var writerRunning = false
    @Volatile private var captureStartedMs = 0L
    @Volatile private var captureError: String? = null
    private var captureInfo: JSONObject? = null
    // Receives each block of PCM as it is captured, for live transcription. The buffer is reused afterwards.
    @Volatile private var pcmListener: ((ByteArray, Int) -> Unit)? = null
    fun captureMetadata(): JSONObject? = captureInfo?.let { JSONObject(it.toString()) }
    val isActive: Boolean get() = recorder != null
    /** Loudness of the latest captured block, 0 (silence) to 1 (loud speech), for the voice animation. */
    @Volatile var level = 0f
        private set
    /** The loudest block of the current or last recording, on the same 0..1 scale; used to skip silent recordings. */
    @Volatile var peakLevel = 0f
        private set

    @SuppressLint("MissingPermission")
    @Synchronized
    fun start(onPcm: ((ByteArray, Int) -> Unit)? = null): Boolean {
        if (isActive) return true
        cancel()
        pcmListener = onPcm
        val minimumBuffer = AudioRecord.getMinBufferSize(
            AudioRecordingSpec.SAMPLE_RATE,
            AudioFormat.CHANNEL_IN_MONO,
            AudioFormat.ENCODING_PCM_16BIT,
        )
        if (minimumBuffer <= 0) return false
        val bufferSize = maxOf(minimumBuffer, AudioRecordingSpec.SAMPLE_RATE / 5 * 2)
        val file = File(context.cacheDir, "dictation-${UUID.randomUUID()}.${AudioRecordingSpec.FILE_EXTENSION}")
        val audioRecord = try {
            AudioRecord(
                MediaRecorder.AudioSource.MIC,
                AudioRecordingSpec.SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
                bufferSize,
            )
        } catch (error: Exception) {
            Log.e(TAG, "Could not create microphone recorder", error)
            return false
        }
        if (audioRecord.state != AudioRecord.STATE_INITIALIZED) {
            audioRecord.release()
            return false
        }

        var pendingOutput: RandomAccessFile? = null
        return try {
            val preferredDevice = MicrophoneInput.configure(context, audioRecord)
            val wavOutput = RandomAccessFile(file, "rw")
            pendingOutput = wavOutput
            wavOutput.setLength(0)
            wavOutput.write(AudioRecordingSpec.wavHeader(0))
            audioRecord.startRecording()
            if (audioRecord.recordingState != AudioRecord.RECORDSTATE_RECORDING) {
                wavOutput.close()
                pendingOutput = null
                audioRecord.release()
                file.delete()
                return false
            }
            recorder = audioRecord
            level = 0f
            peakLevel = 0f
            captureStartedMs = SystemClock.elapsedRealtime()
            captureError = null
            captureInfo = JSONObject().put("source", "MIC").put("requestedSampleRate", AudioRecordingSpec.SAMPLE_RATE)
                .put("reportedSampleRate", audioRecord.sampleRate).put("reportedChannels", audioRecord.channelCount)
                .put("bufferBytes", bufferSize)
                .put("microphoneSelection", if (preferredDevice == null) "normal" else "secondary")
            if (android.os.Build.VERSION.SDK_INT >= 23) {
                preferredDevice?.let {
                    captureInfo?.put("preferredInputDeviceId", it.id)
                    if (android.os.Build.VERSION.SDK_INT >= 28) captureInfo?.put("preferredInputDeviceAddress", it.address)
                }
                updateInputDevice(audioRecord)
            }
            outputFile = file
            writerRunning = true
            writerThread = thread(name = "WhisperWavWriter") {
                writePcm(audioRecord, wavOutput, bufferSize)
            }
            pendingOutput = null
            true
        } catch (error: Exception) {
            Log.e(TAG, "Could not start microphone recorder", error)
            runCatching { pendingOutput?.close() }
            runCatching { audioRecord.release() }
            file.delete()
            false
        }
    }

    @Synchronized
    fun stop(): File? {
        val current = recorder ?: return null
        val file = outputFile
        recorder = null
        outputFile = null
        stopWriter(current)
        return file?.takeIf { it.isFile && it.length() > 44L } ?: run {
            file?.delete()
            null
        }
    }

    @Synchronized
    fun cancel() {
        val current = recorder
        recorder = null
        if (current != null) stopWriter(current)
        outputFile?.delete()
        outputFile = null
    }

    private fun stopWriter(current: AudioRecord) {
        writerRunning = false
        level = 0f
        runCatching { current.stop() }
        val writer = writerThread
        writerThread = null
        if (writer != null && writer !== Thread.currentThread()) runCatching { writer.join(2_000) }
        pcmListener = null
        captureInfo?.put("captureElapsedMs", SystemClock.elapsedRealtime() - captureStartedMs)
            ?.put("writerFinished", writer?.isAlive != true)
        captureError?.let { captureInfo?.put("readErrorType", it) }
        captureInfo?.put("peakLevel", peakLevel.toDouble())
        Log.i(TAG, "Recording peak level ${"%.3f".format(peakLevel)}")
        runCatching { current.release() }
    }

    private fun updateInputDevice(current: AudioRecord) {
        if (android.os.Build.VERSION.SDK_INT >= 23) {
            current.routedDevice?.let {
                captureInfo?.put("inputDeviceType", it.type)?.put("inputDeviceName", it.productName.toString())
                    ?.put("inputDeviceId", it.id)
                if (android.os.Build.VERSION.SDK_INT >= 28) captureInfo?.put("inputDeviceAddress", it.address)
            }
        }
    }

    private fun writePcm(audioRecord: AudioRecord, output: RandomAccessFile, bufferSize: Int) {
        val buffer = ByteArray(bufferSize)
        var pcmBytes = 0
        try {
            while (writerRunning && pcmBytes < AudioRecordingSpec.MAX_PCM_BYTES) {
                // Small reads keep the level meter (and live streaming) responsive; AudioRecord still buffers the rest.
                val requested = minOf(buffer.size, READ_BYTES, AudioRecordingSpec.MAX_PCM_BYTES - pcmBytes)
                val read = audioRecord.read(buffer, 0, requested)
                if (read > 0) {
                    if (pcmBytes == 0) updateInputDevice(audioRecord)
                    output.write(buffer, 0, read)
                    pcmBytes += read
                    level = levelOf(buffer, read)
                    if (level > peakLevel) peakLevel = level
                    pcmListener?.let { listener -> runCatching { listener(buffer, read) } }
                } else if (read != 0 && writerRunning) {
                    throw IllegalStateException("AudioRecord read failed: $read")
                }
            }
        } catch (error: Exception) {
            captureError = error.javaClass.simpleName
            if (writerRunning) Log.e(TAG, "Could not record microphone audio", error)
        } finally {
            writerRunning = false
            runCatching {
                output.seek(0)
                output.write(AudioRecordingSpec.wavHeader(pcmBytes))
            }
            runCatching { output.close() }
        }
    }

    companion object {
        /** 40 ms of 16 kHz mono PCM; also one live-streaming frame. */
        private const val READ_BYTES = 1280

        /** Maps the RMS of 16-bit little-endian PCM to 0..1 across roughly -55 dBFS (room noise) to -12 dBFS (loud speech). */
        fun levelOf(pcm: ByteArray, length: Int): Float {
            val samples = length / 2
            if (samples == 0) return 0f
            var sum = 0.0
            for (i in 0 until samples) {
                val sample = (pcm[2 * i].toInt() and 0xff) or (pcm[2 * i + 1].toInt() shl 8)
                sum += sample.toDouble() * sample
            }
            val rms = kotlin.math.sqrt(sum / samples) / 32768.0
            if (rms <= 0.0) return 0f
            val db = 20 * kotlin.math.log10(rms)
            return ((db + 55) / 43).coerceIn(0.0, 1.0).toFloat()
        }
    }
}
