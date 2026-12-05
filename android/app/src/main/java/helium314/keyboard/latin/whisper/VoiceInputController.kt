package helium314.keyboard.latin.whisper

/** What the on-keyboard voice bar needs from the dictation engine. */
interface VoiceInputController {
    /** Microphone loudness from 0 to 1 while recording; 0 otherwise. Safe to read every frame. */
    val inputLevel: Float
    /** The live transcript so far (live MAI only), or null. Safe to read every frame. */
    val liveText: String? get() = null
    /** Finish recording and transcribe what was said. */
    fun stopRecording()
    /** Discard the recording or the transcription in progress. */
    fun cancelRecording()
}
